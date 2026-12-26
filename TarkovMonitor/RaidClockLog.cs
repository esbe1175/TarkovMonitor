using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace TarkovMonitor;

internal sealed record RaidClockSample(DateTimeOffset LoggedAt, DateTimeOffset EscapeAt, TimeSpan? SessionDuration = null);

internal static class RaidClockLog
{
    internal const string Marker = "|output|GameTimer utcNow:";
    private static readonly Regex ClockLine = new(
        @"\A(?<loggedAt>[^|\r\n]+)\|(?:[^|\r\n]+\|){1,2}output\|GameTimer utcNow:(?<utcNow>[^|\r\n]+) start:(?<start>[^|\r\n]+) escape:(?<escape>[^|\r\n]+) PastTime:(?<past>[^|\r\n]+) stop:(?<stop>[^|(\r\n]+)(?: \(startTime:(?<sessionStart>[^|\r\n]+), sessionTime:(?<duration>[^|)\r\n]+)\))?\s*\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly string[] LogFormats = ["yyyy-MM-dd HH:mm:ss.FFFFFFF zzz", "yyyy-MM-dd HH:mm:ss.FFFFFFF"];
    private static readonly string[][] ClockFormats =
    [
        TimestampFormats("M/d/yyyy", "M.d.yyyy", "M-d-yyyy"),
        TimestampFormats("d/M/yyyy", "d.M.yyyy", "d-M-yyyy"),
        TimestampFormats("yyyy/M/d", "yyyy.M.d", "yyyy-M-d"),
    ];
    private static readonly string[] DurationFormats = ["c", "g"];
    private static readonly TimeSpan LogClockTolerance = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ClockPrecision = TimeSpan.FromSeconds(2);
    private const DateTimeStyles UtcClock = DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal
        | DateTimeStyles.AdjustToUniversal;

    internal static bool TryParse(string line, [NotNullWhen(true)] out RaidClockSample? sample)
    {
        sample = null;
        if (!line.Contains(Marker, StringComparison.Ordinal))
            return false;

        var fields = ClockLine.Match(line);
        if (!fields.Success
            || !DateTimeOffset.TryParseExact(fields.Groups["loggedAt"].Value, LogFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out var loggedAt)
            || !TryReadDuration(fields.Groups["past"].Value, out var elapsed) || elapsed < TimeSpan.Zero)
            return false;

        TimeSpan? sessionDuration = null;
        if (fields.Groups["duration"].Success)
        {
            if (!TryReadDuration(fields.Groups["duration"].Value, out var duration) || duration <= TimeSpan.Zero)
                return false;
            sessionDuration = duration;
        }

        // The output log header retains its offset. The GameTimer fields are
        // UTC with localized dates, so use the header to identify their order.
        foreach (var formats in ClockFormats)
        {
            if (!TryReadTimestamp(fields, "utcNow", formats, out var utcNow)
                || (utcNow - loggedAt).Duration() > LogClockTolerance
                || !TryReadTimestamp(fields, "start", formats, out var start)
                || !TryReadTimestamp(fields, "escape", formats, out var escape)
                || !TryReadTimestamp(fields, "stop", formats, out var stop)
                || stop != DateTimeOffset.MinValue || utcNow < start || escape <= loggedAt || escape <= utcNow
                || ((utcNow - start) - elapsed).Duration() > ClockPrecision)
                continue;

            if (sessionDuration is { } fullDuration
                && (!TryReadTimestamp(fields, "sessionStart", formats, out var sessionStart)
                    || (sessionStart - start).Duration() > ClockPrecision
                    || ((escape - start) - fullDuration).Duration() > ClockPrecision))
                continue;

            // A date like 11/11 is valid in both orders. Elapsed and session
            // duration resolve most rollovers. Conflicting deadlines stay unknown.
            if (sample is not null && sample.EscapeAt != escape)
            {
                sample = null;
                return false;
            }

            sample = new RaidClockSample(loggedAt, escape, sessionDuration);
        }

        return sample is not null;
    }

    private static bool TryReadTimestamp(Match fields, string name, string[] formats, out DateTimeOffset timestamp) =>
        DateTimeOffset.TryParseExact(fields.Groups[name].Value.Replace(',', '.'), formats, CultureInfo.InvariantCulture, UtcClock, out timestamp);

    private static bool TryReadDuration(string text, out TimeSpan duration) =>
        TimeSpan.TryParseExact(text.Replace(',', '.').Trim(), DurationFormats, CultureInfo.InvariantCulture, out duration);

    private static string[] TimestampFormats(params string[] dates) => dates
        .SelectMany(date => new[] { $"{date} H:mm:ss.FFFFFFF", $"{date} h:mm:ss.FFFFFFF tt", $"{date}'T'H:mm:ss.FFFFFFF" })
        .ToArray();
}
