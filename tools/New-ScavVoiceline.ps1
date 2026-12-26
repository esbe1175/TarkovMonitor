<#
.SYNOPSIS
Creates a uniquely named MP3 from an OpenRouter text-to-speech prompt.
.EXAMPLE
.\tools\New-ScavVoiceline.ps1 -Prompt 'Ready to go.'
.EXAMPLE
.\tools\New-ScavVoiceline.ps1 -Prompt 'Ready to go.' -ReferencePath C:\Audio\scav.wav
.EXAMPLE
.\tools\New-ScavVoiceline.ps1 -Prompt 'Ready to go.' -Model elevenlabs/eleven-v4-turbo -Voice adam
#>
[CmdletBinding(DefaultParameterSetName = 'Generate')]
param(
    [Parameter(Mandatory, Position = 0, ParameterSetName = 'Generate')]
    [ValidateNotNullOrEmpty()]
    [string] $Prompt,

    [Parameter(ParameterSetName = 'Generate')]
    [ValidateSet('fish-audio/s3-pro:free', 'fish-audio/s2.1-pro', 'elevenlabs/eleven-v4-turbo')]
    [string] $Model = 'fish-audio/s3-pro:free',

    [Parameter(ParameterSetName = 'Generate')]
    [string] $ReferencePath,

    [Parameter(ParameterSetName = 'Generate')]
    [string] $ReferenceTranscript,

    [Parameter(ParameterSetName = 'Generate')]
    [string] $Voice,

    [Parameter(ParameterSetName = 'Generate')]
    [string] $OutputDirectory,

    [Parameter(Mandatory, ParameterSetName = 'ConfigureKey')]
    [switch] $ConfigureKey,

    [Parameter(ParameterSetName = 'ConfigureKey')]
    [string] $KeyFromFile
)

$ErrorActionPreference = 'Stop'

$voiceDirectory = Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts\voicelines'
$keyDirectory = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'TarkovMonitor\VoiceCli'
$keyPath = Join-Path $keyDirectory 'openrouter-key.dpapi'

if ($ConfigureKey) {
    if ($KeyFromFile) {
        $keyText = [IO.File]::ReadAllText((Get-Item -LiteralPath $KeyFromFile).FullName).Trim()
        if ([string]::IsNullOrWhiteSpace($keyText) -or $keyText -match '\s') {
            throw 'The secret file must contain one OpenRouter API key.'
        }
        $secureKey = ConvertTo-SecureString -String $keyText -AsPlainText -Force
        $keyText = $null
    } else {
        $secureKey = Read-Host -Prompt 'OpenRouter API key' -AsSecureString
    }
    if ($secureKey.Length -eq 0) { throw 'Enter a nonempty OpenRouter API key.' }
    [void] [IO.Directory]::CreateDirectory($keyDirectory)
    [IO.File]::WriteAllText($keyPath, (ConvertFrom-SecureString -SecureString $secureKey))
    $secureKey.Dispose()
    Write-Output 'Saved the OpenRouter key for the current Windows user.'
    return
}

if ([string]::IsNullOrWhiteSpace($Prompt)) { throw 'Enter the text you want spoken.' }

$request = @{ model = $Model; input = $Prompt; response_format = 'mp3' }
if ($Model -eq 'elevenlabs/eleven-v4-turbo') {
    if ($ReferencePath -or $ReferenceTranscript) {
        throw 'Eleven v4 Turbo accepts a voice ID. Use a Fish Audio model to send a reference clip.'
    }
    $request.voice = if ($Voice) { $Voice } else { 'adam' }
} else {
    if ($Voice) { throw 'Use -ReferencePath for reference speech or select Eleven v4 Turbo to use -Voice.' }
    if (!$ReferencePath) { $ReferencePath = Join-Path $voiceDirectory 'scav-reference.wav' }
    if (!(Test-Path -LiteralPath $ReferencePath -PathType Leaf)) {
        throw "Reference audio is missing at '$ReferencePath'. Pass a WAV or MP3 file with -ReferencePath."
    }
    $reference = Get-Item -LiteralPath $ReferencePath
    $mediaType = switch ($reference.Extension.ToLowerInvariant()) {
        '.wav' { 'audio/wav' }
        '.mp3' { 'audio/mpeg' }
        default { throw 'Reference audio must be a WAV or MP3 file.' }
    }
    if ($reference.Length -eq 0 -or $reference.Length -gt 15MB) {
        throw 'Reference audio must be nonempty and at most 15 MiB.'
    }
    $encoded = [Convert]::ToBase64String([IO.File]::ReadAllBytes($reference.FullName))
    $request.input_references = @(@{ type = 'input_audio'; input_audio = @{ data = "data:${mediaType};base64,$encoded" } })
    if ($ReferenceTranscript) { $request.input_references += @{ type = 'text'; text = $ReferenceTranscript } }
}

if ([IO.File]::Exists($keyPath)) {
    $secureKey = ConvertTo-SecureString -String ([IO.File]::ReadAllText($keyPath))
    try { $apiKey = [Net.NetworkCredential]::new('', $secureKey).Password }
    finally { $secureKey.Dispose() }
} else {
    $apiKey = $env:OPENROUTER_API_KEY
}
if ([string]::IsNullOrWhiteSpace($apiKey)) {
    throw 'Set OPENROUTER_API_KEY or run this script with -ConfigureKey.'
}
$apiKey = $apiKey.Trim()
if ($apiKey -match '\s') { throw 'The OpenRouter API key must be a single value without spaces.' }

if (!$OutputDirectory) { $OutputDirectory = $voiceDirectory }
$outputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
[void] [IO.Directory]::CreateDirectory($outputPath)
$slug = [regex]::Replace($Prompt.Normalize().ToLowerInvariant(), '[^\p{L}\p{M}\p{Nd}]+', '-').Trim('-')
$slug = $slug.Substring(0, [Math]::Min(64, $slug.Length)).TrimEnd('-')
if (!$slug) { $slug = 'voiceline' }
$id = [Guid]::NewGuid().ToString('N').Substring(0, 12)
$timestamp = [DateTime]::UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", [Globalization.CultureInfo]::InvariantCulture)
$destination = Join-Path $outputPath "${id}_${timestamp}_${slug}.mp3"
$temporary = Join-Path $outputPath ".${id}.part"

Add-Type -AssemblyName System.Net.Http
$handler = [Net.Http.HttpClientHandler]::new()
$handler.AllowAutoRedirect = $false
$client = [Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromSeconds(120)
$client.DefaultRequestHeaders.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $apiKey)
$content = [Net.Http.StringContent]::new((ConvertTo-Json -InputObject $request -Depth 6 -Compress), [Text.Encoding]::UTF8, 'application/json')
try {
    $response = $client.PostAsync('https://openrouter.ai/api/v1/audio/speech', $content).GetAwaiter().GetResult()
    try {
        if (!$response.IsSuccessStatusCode) {
            $status = [int] $response.StatusCode
            $detail = $null
            try { $detail = ($response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json).error.message }
            catch { }
            if ($detail) {
                $detail = [regex]::Replace($detail.Replace($apiKey, '[key removed]'), 'data:audio/[^;]+;base64,[A-Za-z0-9+/=]+', '[reference removed]')
                $detail = $detail.Substring(0, [Math]::Min(300, $detail.Length))
            }
            throw "OpenRouter returned HTTP $status for $Model. $detail"
        }
        $bytes = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
        $isMp3 = $bytes.Length -ge 4 -and (
            ($bytes[0] -eq 73 -and $bytes[1] -eq 68 -and $bytes[2] -eq 51) -or
            ($bytes[0] -eq 255 -and ($bytes[1] -band 224) -eq 224))
        if (!$isMp3) { throw 'OpenRouter returned data that is not an MP3.' }

        [IO.File]::WriteAllBytes($temporary, $bytes)
        [IO.File]::Move($temporary, $destination)
        Write-Output $destination
    } finally {
        $response.Dispose()
    }
} finally {
    $content.Dispose()
    $client.Dispose()
    if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
}
