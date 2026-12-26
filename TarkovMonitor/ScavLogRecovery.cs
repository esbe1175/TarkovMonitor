using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace TarkovMonitor;

internal enum ScavLogOutcomeKind
{
    None,
    Completed,
    InProgress,
    Transiting,
}

internal sealed record ScavLogOutcome(ScavLogOutcomeKind Kind, OverviewRaidEnd? RaidEnd = null);

internal static class ScavLogRecovery
{
    private const int MaxFoldersToScan = 10;
    private static readonly TimeSpan DefaultMaxLookback = TimeSpan.FromHours(3);

    private static readonly Regex FolderTimestamp = new(
        @"log_(?<timestamp>\d+\.\d+\.\d+_\d+-\d+-\d+)",
        RegexOptions.CultureInvariant);

    private static readonly Regex LogLine = new(
        @"^(?<date>\d{4}-\d{2}-\d{2}) (?<time>\d{2}:\d{2}:\d{2}\.\d{3})(?<tzoffset> [+-]\d{2}:\d{2})?\|(?<message>.+)$",
        RegexOptions.CultureInvariant);

    private static readonly Regex SessionModePattern = new(
        @"Session mode: (?<mode>[^\s|]+)",
        RegexOptions.CultureInvariant);

    private static readonly Regex ProfileIdentityPattern = new(
        @"(?:Select(?:ed)?Profile|PrepareSelectedProfileLocally|CompleteSelectedProfile) ProfileId:(?<id>\w+) AccountId:(?<account>\d+)",
        RegexOptions.CultureInvariant);

    private static readonly Regex NetworkGameProfileIdPattern = new(
        @"Profileid:\s*(?<value>\w+)",
        RegexOptions.CultureInvariant);

    private static readonly Regex NetworkGameLocationPattern = new(
        @"Location:\s*(?<value>[^,]+)",
        RegexOptions.CultureInvariant);

    private static readonly Regex NetworkGameShortIdPattern = new(
        @"shortId:\s*(?<value>[A-Z0-9]{6})",
        RegexOptions.CultureInvariant);

    private static readonly Regex TransitProfileIdPattern = new(
        @"\[Transit\]\s+`(?<value>\w+)`",
        RegexOptions.CultureInvariant);

    private static readonly Regex TransitReconnectPattern = new(
        @"(?:^|\|)application\|Transit reconnect status:(?:Busy|MatchWait) raidMode:\w+ location:(?<map>[\w-]+)(?=\s|$)",
        RegexOptions.CultureInvariant);

    internal static OverviewRaidEnd? FindLatestScavRaidEnd(string logsPath, Profile targetProfile, TimeSpan? maxLookback = null)
    {
        if (string.IsNullOrWhiteSpace(logsPath) || !targetProfile.HasIdentity || !Directory.Exists(logsPath))
            return null;

        var lookback = maxLookback ?? DefaultMaxLookback;
        var cutoffUtc = DateTimeOffset.UtcNow - lookback;

        var folders = GetRecentLogFolders(logsPath);
        var scanned = 0;
        foreach (var folder in folders)
        {
            if (scanned >= MaxFoldersToScan)
                break;

            var appLogs = GetApplicationLogs(folder.Path);
            if (appLogs.Length == 0)
                continue;

            // Always inspect the newest 2 folders because Windows NTFS can report
            // stale LastWriteTime on files held open by a running EFT process.
            if (scanned >= 2)
            {
                var newestWrite = GetNewestWriteTimeUtc(appLogs);
                if (newestWrite.HasValue && newestWrite.Value < cutoffUtc)
                    break;
            }

            scanned++;
            var outcome = AnalyzeApplicationLogFiles(appLogs, targetProfile);
            switch (outcome.Kind)
            {
                case ScavLogOutcomeKind.Completed:
                    return outcome.RaidEnd is { } end && end.EndedAt >= cutoffUtc ? end : null;
                case ScavLogOutcomeKind.InProgress:
                case ScavLogOutcomeKind.Transiting:
                    // A newer Scav raid is active, transiting, or ended without a clean close.
                    // Never fall back to an older raid's timestamp across this boundary.
                    return null;
            }
        }

        return null;
    }

    internal static ScavLogOutcome AnalyzeApplicationLogText(string text, Profile targetProfile) =>
        AnalyzeApplicationLogLines(text.Split('\n'), targetProfile);

    private static ScavLogOutcome AnalyzeApplicationLogFiles(string[] files, Profile targetProfile)
    {
        var lines = new List<string>();
        foreach (var file in files)
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                    lines.Add(line);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"Could not read application log for Scav recovery: {ex.GetType().Name}");
            }
        }

        return lines.Count == 0 ? new ScavLogOutcome(ScavLogOutcomeKind.None) : AnalyzeApplicationLogLines(lines, targetProfile);
    }

    private static ScavLogOutcome AnalyzeApplicationLogLines(IEnumerable<string> lines, Profile targetProfile)
    {
        var sessionMode = EftSessionMode.Unknown;
        string? selectedProfileId = null;
        string? selectedAccountId = null;

        bool inRaid = false;
        bool leavingRaid = false;
        bool transiting = false;
        bool transitDestinationLoading = false;
        RaidType transitRaidType = RaidType.Unknown;
        DateTimeOffset? transitSourceStartedAt = null;

        string? raidId = null;
        string? raidMapId = null;
        string? raidProfileId = null;
        bool sawMapLoad = false;
        DateTimeOffset? deployingAt = null;
        DateTimeOffset? raidStartedAt = null;
        DateTimeOffset? leavingAt = null;
        RaidType raidType = RaidType.Unknown;

        var outcome = new ScavLogOutcome(ScavLogOutcomeKind.None);

        bool IsTargetProfile() =>
            sessionMode == targetProfile.SessionMode
            && string.Equals(selectedProfileId, targetProfile.Id, StringComparison.OrdinalIgnoreCase)
            && string.Equals(selectedAccountId, targetProfile.AccountId, StringComparison.OrdinalIgnoreCase);

        void ClearCurrentRaid()
        {
            inRaid = false;
            leavingRaid = false;
            raidId = null;
            raidMapId = null;
            raidProfileId = null;
            sawMapLoad = false;
            deployingAt = null;
            raidStartedAt = null;
            leavingAt = null;
            raidType = RaidType.Unknown;
        }

        void ClearTransit()
        {
            transiting = false;
            transitDestinationLoading = false;
            transitRaidType = RaidType.Unknown;
            transitSourceStartedAt = null;
        }

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.TrimEnd('\r');
            if (trimmed.Length < 25 || !char.IsDigit(trimmed[0]))
                continue;

            var match = LogLine.Match(trimmed);
            if (!match.Success || !OverviewStatus.TryReadTime(match, out var time))
                continue;

            var line = match.Groups["message"].Value;

            if (line.Contains("Session mode: ", StringComparison.Ordinal))
            {
                var modeMatch = SessionModePattern.Match(line);
                if (modeMatch.Success)
                {
                    var nextMode = GameWatcher.ResolveSessionMode(modeMatch.Groups["mode"].Value);
                    if (nextMode != sessionMode)
                    {
                        sessionMode = nextMode;
                        selectedProfileId = null;
                        selectedAccountId = null;
                        ClearCurrentRaid();
                        ClearTransit();
                    }
                }
                continue;
            }

            if (line.Contains("ProfileId:", StringComparison.Ordinal))
            {
                var identity = ProfileIdentityPattern.Match(line);
                if (identity.Success)
                {
                    var nextProfileId = identity.Groups["id"].Value;
                    var nextAccountId = identity.Groups["account"].Value;
                    var sameProfile = string.Equals(selectedProfileId, nextProfileId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(selectedAccountId, nextAccountId, StringComparison.OrdinalIgnoreCase);

                    if (!sameProfile)
                    {
                        selectedProfileId = nextProfileId;
                        selectedAccountId = nextAccountId;
                        ClearCurrentRaid();
                        ClearTransit();
                    }
                    else if (transiting && transitDestinationLoading)
                    {
                        ClearTransit();
                        ClearCurrentRaid();
                    }
                    else if (inRaid || leavingRaid)
                    {
                        if (IsTargetProfile() && raidType == RaidType.Scav && raidStartedAt is { } started)
                        {
                            var endedAt = leavingAt ?? time;
                            outcome = new ScavLogOutcome(
                                ScavLogOutcomeKind.Completed,
                                new OverviewRaidEnd(raidId, started, endedAt, RaidType.Scav, raidMapId));
                        }
                        inRaid = false;
                        leavingRaid = false;
                        leavingAt = null;
                    }
                }
                continue;
            }

            if (line.Contains("|Transit reconnect status:", StringComparison.Ordinal) && TransitReconnectPattern.IsMatch(line))
            {
                var sourceStarted = raidStartedAt ?? outcome.RaidEnd?.StartedAt;
                var sourceType = inRaid || leavingRaid
                    ? raidType
                    : (outcome.Kind == ScavLogOutcomeKind.Completed && outcome.RaidEnd is { } completed && completed.StartedAt == raidStartedAt)
                        ? RaidType.Scav
                        : raidType;

                if (IsTargetProfile() && sourceType == RaidType.Scav)
                {
                    if (outcome.Kind == ScavLogOutcomeKind.Completed && outcome.RaidEnd?.StartedAt == sourceStarted)
                        outcome = new ScavLogOutcome(ScavLogOutcomeKind.Transiting);
                    else if (outcome.Kind == ScavLogOutcomeKind.InProgress)
                        outcome = new ScavLogOutcome(ScavLogOutcomeKind.Transiting);
                }

                ClearCurrentRaid();
                transiting = true;
                transitDestinationLoading = true;
                transitRaidType = sourceType;
                transitSourceStartedAt = sourceStarted;
                continue;
            }

            if (line.Contains("application|Matching with group id", StringComparison.Ordinal))
            {
                if (!transiting)
                    ClearCurrentRaid();
                continue;
            }

            if (line.Contains("application|scene preset path:", StringComparison.Ordinal))
            {
                if (!transiting || !transitDestinationLoading)
                {
                    transitDestinationLoading = false;
                    ClearCurrentRaid();
                }
                sawMapLoad = true;
                continue;
            }

            if (line.Contains("application|TRACE-NetworkGameCreate profileStatus", StringComparison.Ordinal))
            {
                var profileMatch = NetworkGameProfileIdPattern.Match(line);
                if (profileMatch.Success)
                    raidProfileId = profileMatch.Groups["value"].Value;

                var locationMatch = NetworkGameLocationPattern.Match(line);
                if (locationMatch.Success)
                    raidMapId = locationMatch.Groups["value"].Value.Trim();

                var shortIdMatch = NetworkGameShortIdPattern.Match(line);
                if (shortIdMatch.Success)
                    raidId = shortIdMatch.Groups["value"].Value;

                if (raidProfileId != null && selectedProfileId != null)
                    raidType = RaidInfo.ClassifyCharacter(raidProfileId, selectedProfileId, null, allowTimingFallback: false);
                continue;
            }

            if (line.Contains("application|GameStarting", StringComparison.Ordinal))
            {
                deployingAt = time;
                continue;
            }

            if (line.Contains("application|GameStarted", StringComparison.Ordinal))
            {
                if (inRaid)
                    continue;

                var character = transiting && transitRaidType != RaidType.Unknown
                    ? transitRaidType
                    : RaidInfo.ClassifyCharacter(
                        raidProfileId,
                        selectedProfileId,
                        deployingAt != null ? time - deployingAt : null,
                        allowTimingFallback: deployingAt != null || sawMapLoad);

                ClearTransit();

                inRaid = true;
                leavingRaid = false;
                leavingAt = null;
                raidStartedAt = time;
                raidType = character;

                if (IsTargetProfile() && character == RaidType.Scav)
                    outcome = new ScavLogOutcome(ScavLogOutcomeKind.InProgress);
                continue;
            }

            if (inRaid && line.Contains("application|[Transit] `", StringComparison.Ordinal))
            {
                var transitProfile = TransitProfileIdPattern.Match(line);
                if (transitProfile.Success && raidProfileId == null && selectedProfileId != null)
                {
                    raidProfileId = transitProfile.Groups["value"].Value;
                    raidType = RaidInfo.ClassifyCharacter(raidProfileId, selectedProfileId, null, allowTimingFallback: false);
                    if (IsTargetProfile() && raidType == RaidType.Scav)
                        outcome = new ScavLogOutcome(ScavLogOutcomeKind.InProgress);
                }
                continue;
            }

            if (inRaid && line.Contains("application|GC mode switched to Enabled", StringComparison.Ordinal))
            {
                inRaid = false;
                leavingRaid = true;
                leavingAt = time;
                continue;
            }

            if (line.Contains("application|Network game matching aborted", StringComparison.Ordinal)
                || line.Contains("application|Network game matching cancelled", StringComparison.Ordinal)
                || line.Contains("application|Reconnecting aborted", StringComparison.Ordinal)
                || line.Contains("application|Reconnecting cancelled", StringComparison.Ordinal))
            {
                ClearCurrentRaid();
                ClearTransit();
                continue;
            }
        }

        return outcome;
    }

    private static List<(string Path, DateTime Timestamp)> GetRecentLogFolders(string logsPath)
    {
        var results = new List<(string Path, DateTime Timestamp)>();
        try
        {
            foreach (var dir in Directory.GetDirectories(logsPath))
            {
                var match = FolderTimestamp.Match(Path.GetFileName(dir));
                if (match.Success && DateTime.TryParseExact(
                    match.Groups["timestamp"].Value,
                    "yyyy.MM.dd_H-mm-ss",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var parsed))
                {
                    results.Add((dir, parsed));
                }
                else
                {
                    results.Add((dir, Directory.GetLastWriteTime(dir)));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Could not list log folders for Scav recovery: {ex.GetType().Name}");
        }

        results.Sort((a, b) => b.Timestamp.CompareTo(a.Timestamp));
        return results;
    }

    private static string[] GetApplicationLogs(string folderPath)
    {
        try
        {
            return Directory.GetFiles(folderPath, "*application*.log")
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static DateTimeOffset? GetNewestWriteTimeUtc(string[] files)
    {
        DateTimeOffset? newest = null;
        foreach (var file in files)
        {
            try
            {
                var writeTime = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
                if (newest == null || writeTime > newest)
                    newest = writeTime;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return newest;
    }
}
