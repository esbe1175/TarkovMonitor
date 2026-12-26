using System.Diagnostics;

namespace TarkovMonitor;

internal static class TrackerBrowserLinks
{
    private const string Tracker = "https://tarkovtracker.org";
    private const string TarkovDevOrigin = "https://tarkov.dev";

    public static Uri Team { get; } = new(Tracker + "/team");
    public static Uri Tasks { get; } = new(Tracker + "/tasks");
    public static Uri Settings { get; } = new(Tracker + "/settings#api");

    public static Uri Map(string? mapId = null, string? taskId = null, string? objectiveId = null)
    {
        var query = new List<string>();
        if (IsIdentifier(mapId))
            query.Add($"map={Uri.EscapeDataString(mapId!)}");

        if (IsIdentifier(taskId))
        {
            query.Add($"task={Uri.EscapeDataString(taskId!)}");
            query.Add("focus=map");
            if (IsIdentifier(objectiveId))
                query.Add($"highlightObjective={Uri.EscapeDataString(objectiveId!)}");
        }

        return new Uri(Tracker + "/tasks/maps" + (query.Count == 0 ? "" : "?" + string.Join('&', query)));
    }

    public static Uri Task(string taskId) => IsIdentifier(taskId)
        ? new Uri(Tracker + "/tasks?task=" + Uri.EscapeDataString(taskId))
        : Tasks;

    public static Uri DevMap(TarkovDev.Map? map) => IsIdentifier(map?.normalizedName)
        ? new Uri(TarkovDevOrigin + "/map/" + Uri.EscapeDataString(map!.normalizedName))
        : new Uri(TarkovDevOrigin + "/maps");

    public static TarkovDev.Map? FindMap(string? map) => string.IsNullOrWhiteSpace(map) ? null : TarkovDev.Maps.Find(candidate =>
           string.Equals(candidate.id, map, StringComparison.OrdinalIgnoreCase)
        || string.Equals(candidate.nameId, map, StringComparison.OrdinalIgnoreCase)
        || string.Equals(candidate.name, map, StringComparison.OrdinalIgnoreCase)
        || string.Equals(candidate.normalizedName, map, StringComparison.OrdinalIgnoreCase));

    public static bool TryOpen(Uri address)
    {
        if (!address.IsAbsoluteUri || address.Scheme != Uri.UriSchemeHttps || !address.IsDefaultPort
            || address.UserInfo.Length != 0 || address.IdnHost is not ("tarkovtracker.org" or "tarkov.dev"))
            throw new ArgumentException("An official Tracker or Tarkov.dev HTTPS address is required.", nameof(address));

        try
        {
            using var browser = Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static bool IsIdentifier(string? value) => value is { Length: > 0 and <= 96 }
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');
}
