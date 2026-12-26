using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TarkovMonitor;

internal sealed record TrackerSquadPlanScope(EftSessionMode Mode, string ProfileKey)
{
    public ProfileType CatalogType => Mode switch
    {
        EftSessionMode.PVE => ProfileType.PVE,
        EftSessionMode.Seasonal => ProfileType.PvpSeason,
        _ => ProfileType.Regular
    };

    public static TrackerSquadPlanScope FromProfile(Profile? profile)
    {
        if (profile is not { HasIdentity: true })
            return new(EftSessionMode.Regular, "local");

        var identity = Encoding.UTF8.GetBytes($"{profile.AccountId}/{profile.Id}");
        return new(profile.SessionMode, Convert.ToHexString(SHA256.HashData(identity)));
    }
}

internal static class TrackerSquadPlanStore
{
    private const string CodePrefix = "TMPLAN1.";
    private const int MaxPlanLength = 128;
    private const int MaxCodeLength = 24000;
    private static readonly object FileGate = new();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private sealed record PlanData(string Mode, string[] TaskIds);

    private static string PlanPath(TrackerSquadPlanScope scope) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TarkovMonitor", "SquadPlans", $"{scope.CatalogType.ToApiString()}-{scope.ProfileKey}.json");

    public static string[] Load(TrackerSquadPlanScope scope)
    {
        var path = PlanPath(scope);
        lock (FileGate)
        {
            if (!File.Exists(path))
                return [];

            var file = new FileInfo(path);
            if (file.Length > MaxCodeLength)
                throw new InvalidDataException("This plan file is too large.");

            var plan = JsonSerializer.Deserialize<PlanData>(File.ReadAllText(path), JsonOptions);
            return Validate(plan, scope.Mode);
        }
    }

    public static void Save(TrackerSquadPlanScope scope, IReadOnlyList<string> taskIds)
    {
        var path = PlanPath(scope);
        var plan = new PlanData(ModeName(scope.Mode), taskIds.ToArray());
        Validate(plan, scope.Mode);

        lock (FileGate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(plan, JsonOptions));
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }

    public static string Export(EftSessionMode mode, IReadOnlyList<string> taskIds)
    {
        var plan = new PlanData(ModeName(mode), taskIds.ToArray());
        Validate(plan, mode);
        return CodePrefix + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(plan, JsonOptions));
    }

    public static string[] Import(EftSessionMode mode, string code)
    {
        code = code.Trim();
        if (code.Length > MaxCodeLength || !code.StartsWith(CodePrefix, StringComparison.Ordinal))
            throw new InvalidDataException("Enter a Tarkov Monitor plan code.");

        try
        {
            var bytes = Convert.FromBase64String(code[CodePrefix.Length..]);
            return Validate(JsonSerializer.Deserialize<PlanData>(bytes, JsonOptions), mode);
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            throw new InvalidDataException("This plan code could not be read.", exception);
        }
    }

    private static string[] Validate(PlanData? plan, EftSessionMode mode)
    {
        if (plan?.TaskIds is null || plan.TaskIds.Length > MaxPlanLength || plan.TaskIds.Any(id => !IsTaskId(id)))
            throw new InvalidDataException("This plan has invalid tasks or exceeds 128 tasks.");
        if (plan.Mode != ModeName(mode))
            throw new InvalidDataException("This plan is for another game mode.");

        return plan.TaskIds.Distinct(StringComparer.Ordinal).ToArray();
    }

    internal static bool IsTaskId(string? id) => id is { Length: > 0 and <= 96 }
        && id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    private static string ModeName(EftSessionMode mode) => mode switch
    {
        EftSessionMode.PVE => "pve",
        EftSessionMode.Seasonal => "pvp-season",
        _ => "regular"
    };
}
