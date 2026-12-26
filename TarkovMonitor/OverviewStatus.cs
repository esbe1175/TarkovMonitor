using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;

namespace TarkovMonitor;

internal enum GameLogConnection
{
    Starting,
    Watching,
    Unavailable,
}

internal enum GamePhase
{
    WaitingForGame,
    WaitingForProfile,
    InMenus,
    LoadingMap,
    Matching,
    PreparingRaid,
    Reconnecting,
    Transiting,
    InRaid,
    LeavingRaid,
    PostRaid,
}

internal sealed record OverviewSnapshot
{
    public GameLogConnection LogConnection { get; init; }
    public bool IsGameRunning { get; init; }
    public GamePhase Phase { get; init; }
    public EftSessionMode SessionMode { get; init; }
    public string? MapName { get; init; }
    public string? RaidId { get; init; }
    public RaidType RaidType { get; init; }
    public bool RaidRecovered { get; init; }
    public DateTimeOffset? PhaseStartedAt { get; init; }
    public DateTimeOffset? RaidStartedAt { get; init; }
    public OverviewRaidEnd? LastRaidEnd { get; init; }
    public OverviewRaidEnd? LastScavRaidEnd { get; init; }
    public bool IsTransiting => Phase == GamePhase.Transiting;
    public DateTimeOffset? TransitStartedAt { get; init; }
    public string? TransitSourceRaidId { get; init; }
    public string? TransitSourceMapId { get; init; }
    public DateTimeOffset? TransitSourceRaidStartedAt { get; init; }
    public RaidType TransitRaidType { get; init; }
    public ImmutableArray<OverviewRaidLeg> RaidRoute { get; init; } = [];
    public RaidClockSample? RaidClock { get; init; }
}

internal sealed record OverviewRaidLeg(string? MapName, DateTimeOffset StartedAt, DateTimeOffset? EndedAt, RaidType RaidType);

internal sealed record OverviewRaidEnd(string? RaidId, DateTimeOffset StartedAt, DateTimeOffset EndedAt, RaidType RaidType, string? MapId = null);

internal sealed class OverviewStatus
{
    private static readonly Regex TransitReconnect = new(@"(?:^|\|)application\|Transit reconnect status:(?:Busy|MatchWait) raidMode:\w+ location:(?<map>[\w-]+)(?=\s|$)", RegexOptions.CultureInvariant);
    private static readonly Regex TransitProfileId = new(@"\[Transit\]\s+`(?<value>\w+)`", RegexOptions.CultureInvariant);
    private static readonly TimeSpan RaidClockAssociationWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ConnectionCloseWindow = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ProcessStartSkewTolerance = TimeSpan.FromSeconds(5);
    private readonly object gate = new();
    private OverviewSnapshot snapshot = new();
    private DateTimeOffset? processStartedAt;
    private DateTimeOffset? lastTransitionAt;
    private string? profileId;
    private string? selectedProfileId;
    private string? raidProfileId;
    private string? scenePath;
    private string? mapId;
    private string? selectedMap;
    private string? currentRaidId;
    private DateTimeOffset? deployingAt;
    private bool sawMapLoad;
    private bool mapLoaded;
    private KnownRaid? knownRaid;
    private bool transitDestinationLoading;
    private ImmutableArray<TrackedRaidLeg> raidRoute = [];
    private RaidClockSample? pendingRaidClock;

    private sealed record KnownRaid(string Id, string? MapId, DateTimeOffset StartedAt, RaidType CharacterType);
    private sealed record TrackedRaidLeg(string? RaidId, string? MapId, string? ScenePath, string? SelectedMap,
        DateTimeOffset StartedAt, DateTimeOffset LatestEntryAt, DateTimeOffset? ConfirmedEndedAt, RaidType RaidType)
    {
        public ImmutableArray<DateTimeOffset> ConnectionCloses { get; init; } = [];

        public DateTimeOffset? EndedAt
        {
            get
            {
                if (ConfirmedEndedAt is not { } end)
                    return null;

                DateTimeOffset? latestClose = null;
                foreach (var close in ConnectionCloses)
                {
                    if (close <= end && end - close <= ConnectionCloseWindow && (latestClose == null || close > latestClose))
                        latestClose = close;
                }
                return latestClose ?? end;
            }
        }
    }

    public event EventHandler? Changed;

    public OverviewSnapshot Snapshot
    {
        get
        {
            lock (gate)
            {
                return snapshot with
                {
                    MapName = ResolveMapName(mapId, scenePath, selectedMap),
                    RaidId = currentRaidId,
                    RaidRoute = raidRoute.Select(leg => new OverviewRaidLeg(
                        ResolveMapName(leg.MapId, leg.ScenePath, leg.SelectedMap), leg.StartedAt, leg.EndedAt, leg.RaidType)).ToImmutableArray(),
                };
            }
        }
    }

    internal void SetLogConnection(GameLogConnection connection)
    {
        Update(() => snapshot = snapshot with { LogConnection = connection });
    }

    internal void SetGameProcess(bool isRunning, DateTimeOffset? startedAt = null)
    {
        Update(() =>
        {
            processStartedAt = startedAt;
            snapshot = snapshot with { IsGameRunning = isRunning };
            ResetSession();
        });
    }

    internal void ResetLogSession() => Update(ResetSession);

    internal void ObserveLogs(GameLogType type, MatchCollection messages, bool initialRead)
    {
        Update(() =>
        {
            if (!snapshot.IsGameRunning || (initialRead && processStartedAt == null))
                return;

            // Apply the full read before publishing so startup does not surface
            // the sequence of earlier phases from the current client's log.
            foreach (Match message in messages)
            {
                var line = message.Groups["message"].Value;
                if (!TryReadTime(message, out var time) || (processStartedAt is { } started && time < started - ProcessStartSkewTolerance))
                    continue;

                if (type == GameLogType.Application && (lastTransitionAt == null || time >= lastTransitionAt) && ObserveApplicationLine(line, time, initialRead))
                    lastTransitionAt = time;
                else if (type == GameLogType.Notifications && line.Contains("Got notification | UserMatchOver", StringComparison.Ordinal))
                    ObserveRaidExit(message.Groups["json"].Value, time);
            }
        });
    }

    internal void ObserveRaidStopping() => ObserveRaidStopping(null);

    internal void ObserveRaidStopping(DateTimeOffset? observedAt)
    {
        Update(() =>
        {
            var time = observedAt ?? DateTimeOffset.Now;
            if (snapshot.Phase is GamePhase.InRaid or GamePhase.LeavingRaid or GamePhase.PostRaid && IsCurrentRaidObservation(time))
            {
                EndRouteLeg(raidRoute.Length - 1, time);
                if (snapshot.Phase == GamePhase.InRaid)
                    SetPhase(GamePhase.LeavingRaid, time);
            }
            else if (snapshot.IsTransiting || time < snapshot.RaidStartedAt)
                EndTransitSourceRouteLeg(time);
        });
    }

    internal void ObserveTransitSave() => ObserveTransitSave(null);

    internal void ObserveTransitSave(DateTimeOffset? observedAt)
    {
        Update(() =>
        {
            var time = observedAt ?? DateTimeOffset.Now;
            if ((snapshot.IsTransiting && IsTransitSourceObservation(time))
                || (snapshot.Phase is GamePhase.InRaid or GamePhase.LeavingRaid or GamePhase.PostRaid && IsCurrentRaidObservation(time)))
                BeginTransit(time);
            else if (time < snapshot.RaidStartedAt)
                EndTransitSourceRouteLeg(time);
        });
    }

    internal void ObserveRaidConnectionClosed(DateTimeOffset observedAt)
    {
        Update(() =>
        {
            var index = FindRouteLeg(leg => observedAt >= leg.LatestEntryAt
                && (leg.ConfirmedEndedAt == null || (observedAt <= leg.ConfirmedEndedAt && leg.ConfirmedEndedAt - observedAt <= ConnectionCloseWindow)));
            if (index < 0)
                return;

            var leg = raidRoute[index];
            if (!leg.ConnectionCloses.Contains(observedAt))
                raidRoute = raidRoute.SetItem(index, leg with { ConnectionCloses = leg.ConnectionCloses.Add(observedAt) });
        });
    }

    internal void ObserveRaidClock(RaidClockSample sample)
    {
        Update(() =>
        {
            if (!snapshot.IsGameRunning || sample.LoggedAt < processStartedAt || sample.EscapeAt <= sample.LoggedAt)
                return;

            if (snapshot.Phase == GamePhase.InRaid && !raidRoute.IsEmpty && raidRoute[^1].ConfirmedEndedAt == null
                && IsRaidClockForEntry(sample, raidRoute[^1].LatestEntryAt))
            {
                if (snapshot.RaidClock == null || sample.LoggedAt >= snapshot.RaidClock.LoggedAt)
                    snapshot = snapshot with { RaidClock = sample };
                return;
            }

            // Output is polled ahead of application logs. Retain a possible
            // future entry sample without applying it to the currently shown raid.
            if (!raidRoute.IsEmpty && sample.LoggedAt - raidRoute[^1].LatestEntryAt <= RaidClockAssociationWindow)
                return;

            if (pendingRaidClock == null || sample.LoggedAt >= pendingRaidClock.LoggedAt)
                pendingRaidClock = sample;
        });
    }

    internal bool IsTransitSourceExit(string? raidId, string? location, DateTimeOffset? time)
    {
        lock (gate)
        {
            if (raidId == null || snapshot.TransitStartedAt == null)
                return false;

            // A notification from an earlier leg can arrive after another handoff.
            if (snapshot.Phase is GamePhase.InRaid or GamePhase.LeavingRaid && currentRaidId != null && raidId != currentRaidId)
                return true;

            if (raidId != snapshot.TransitSourceRaidId)
                return false;

            return snapshot.IsTransiting || currentRaidId != raidId
                || (snapshot.RaidStartedAt is { } activeStart && time < activeStart)
                || (location != null && mapId != null && location.Equals(snapshot.TransitSourceMapId, StringComparison.OrdinalIgnoreCase)
                    && !location.Equals(mapId, StringComparison.OrdinalIgnoreCase));
        }
    }

    private void ObserveRaidExit(string json, DateTimeOffset time)
    {
        var raidId = ReadGroup(json, "\"shortId\"\\s*:\\s*\"(?<value>[A-Z0-9]{6})\"");
        var location = ReadGroup(json, "\"location\"\\s*:\\s*\"(?<value>[\\w-]+)\"");
        if (raidId == null)
            return;

        // The notification stream may arrive after the next map starts. Only
        // shorten the recorded leg identified by the notification's map and ID.
        var index = FindRouteLeg(leg => leg.RaidId == raidId && MapsCompatible(leg.MapId, location) && time >= leg.LatestEntryAt);
        EndRouteLeg(index, time);

        if (index >= 0 && index == raidRoute.Length - 1 && (lastTransitionAt == null || time >= lastTransitionAt)
            && snapshot.Phase is GamePhase.InRaid or GamePhase.LeavingRaid && IsCurrentRaidObservation(time))
        {
            SetPhase(GamePhase.PostRaid, time);
        }
    }

    internal void SetSelectedMap(DateTime? startedAt, TarkovDev.Map? map)
    {
        if (startedAt == null || map == null)
            return;

        Update(() =>
        {
            if (snapshot.Phase is GamePhase.InRaid or GamePhase.LeavingRaid or GamePhase.PostRaid
                && snapshot.RaidStartedAt?.DateTime == startedAt)
                selectedMap = map.name;

            var index = FindRouteLeg(leg => leg.StartedAt.DateTime == startedAt);
            if (index >= 0 && raidRoute[index].SelectedMap != map.name)
                raidRoute = raidRoute.SetItem(index, raidRoute[index] with { SelectedMap = map.name });
        });
    }

    private void ResetSession()
    {
        var phase = snapshot.IsGameRunning ? GamePhase.WaitingForProfile : GamePhase.WaitingForGame;
        lastTransitionAt = null;
        profileId = null;
        selectedProfileId = null;
        raidRoute = [];
        pendingRaidClock = null;
        snapshot = snapshot with { SessionMode = EftSessionMode.Unknown, LastRaidEnd = null, LastScavRaidEnd = null };
        ClearTransit();
        ClearRaid();
        SetPhase(phase);
    }

    private void ClearRaid(bool preserveKnownRaid = false)
    {
        raidProfileId = null;
        scenePath = null;
        mapId = null;
        selectedMap = null;
        currentRaidId = null;
        deployingAt = null;
        sawMapLoad = false;
        mapLoaded = false;
        if (!preserveKnownRaid)
            knownRaid = null;
        snapshot = snapshot with { RaidType = RaidType.Unknown, RaidStartedAt = null, RaidRecovered = false, RaidClock = null };
    }

    private void ClearTransit()
    {
        transitDestinationLoading = false;
        snapshot = snapshot with
        {
            TransitStartedAt = null,
            TransitSourceRaidId = null,
            TransitSourceMapId = null,
            TransitSourceRaidStartedAt = null,
            TransitRaidType = RaidType.Unknown,
        };
    }

    private void BeginTransit(DateTimeOffset time, string? destination = null)
    {
        if (!snapshot.IsTransiting)
        {
            var ended = snapshot.LastRaidEnd;
            var sourceId = currentRaidId ?? knownRaid?.Id ?? ended?.RaidId;
            var sourceMap = mapId ?? knownRaid?.MapId ?? ended?.MapId;
            var startedAt = snapshot.RaidStartedAt ?? knownRaid?.StartedAt ?? ended?.StartedAt;
            var character = snapshot.RaidStartedAt != null ? snapshot.RaidType
                : knownRaid?.CharacterType ?? ended?.RaidType ?? RaidType.Unknown;

            EndRouteLeg(FindRouteLeg(leg => leg.StartedAt == startedAt), time);
            ClearRaid();
            var lastScavRaidEnd = snapshot.LastScavRaidEnd is { } lastScav && lastScav.StartedAt == startedAt
                ? null
                : snapshot.LastScavRaidEnd;
            snapshot = snapshot with
            {
                TransitStartedAt = time,
                TransitSourceRaidId = sourceId,
                TransitSourceMapId = sourceMap,
                TransitSourceRaidStartedAt = startedAt,
                TransitRaidType = character,
                RaidType = character,
                LastScavRaidEnd = lastScavRaidEnd,
            };
            SetPhase(GamePhase.Transiting, time);
        }

        if (time < snapshot.TransitStartedAt)
        {
            snapshot = snapshot with { TransitStartedAt = time, PhaseStartedAt = time };
            EndTransitSourceRouteLeg(time);
        }

        if (destination != null)
        {
            transitDestinationLoading = true;
            mapId = destination;
        }
    }

    private void ReturnToMenus(DateTimeOffset time)
    {
        transitDestinationLoading = false;
        ClearRaid();
        SetPhase(profileId == null ? GamePhase.WaitingForProfile : GamePhase.InMenus, time);
    }

    private bool ObserveApplicationLine(string line, DateTimeOffset time, bool initialRead)
    {
        if (line.Contains("Session mode: ", StringComparison.Ordinal))
        {
            var mode = GameWatcher.ResolveSessionMode(Regex.Match(line, @"Session mode: (?<mode>[^\s|]+)").Groups["mode"].Value);
            if (mode != snapshot.SessionMode)
            {
                profileId = null;
                selectedProfileId = null;
                raidRoute = [];
                DiscardRaidClockBefore(time);
                ClearTransit();
                ClearRaid();
                snapshot = snapshot with { SessionMode = mode, LastRaidEnd = null, LastScavRaidEnd = null };
                SetPhase(GamePhase.WaitingForProfile, time);
            }
            return true;
        }

        if (line.Contains("ProfileId:", StringComparison.Ordinal))
        {
            var identity = Regex.Match(line, @"(?:Select(?:ed)?Profile|PrepareSelectedProfileLocally|CompleteSelectedProfile) ProfileId:(?<id>\w+) AccountId:(?<account>\d+)");
            if (identity.Success)
            {
                var nextSelectedProfileId = identity.Groups["id"].Value;
                var nextProfileId = identity.Groups["account"].Value + "/" + nextSelectedProfileId;
                if (profileId != nextProfileId)
                {
                    profileId = nextProfileId;
                    selectedProfileId = nextSelectedProfileId;
                    raidRoute = [];
                    DiscardRaidClockBefore(time);
                    ClearTransit();
                    ClearRaid();
                    snapshot = snapshot with { LastRaidEnd = null, LastScavRaidEnd = null };
                    SetPhase(GamePhase.InMenus, time);
                }
                else if (snapshot.IsTransiting && transitDestinationLoading)
                {
                    ReturnToMenus(time);
                }
                else if (snapshot.Phase is GamePhase.InRaid or GamePhase.LeavingRaid)
                {
                    SetPhase(GamePhase.PostRaid, time);
                }
                return true;
            }
        }

        var transit = line.Contains("|Transit reconnect status:", StringComparison.Ordinal) ? TransitReconnect.Match(line) : null;
        if (transit is { Success: true })
        {
            BeginTransit(time, transit.Groups["map"].Value);
        }
        else if (line.Contains("application|Matching with group id", StringComparison.Ordinal))
        {
            if (!snapshot.IsTransiting)
            {
                ClearRaid(preserveKnownRaid: true);
                SetPhase(GamePhase.Matching, time);
            }
        }
        else if (line.Contains("application|scene preset path:", StringComparison.Ordinal))
        {
            if ((!snapshot.IsTransiting || !transitDestinationLoading) && snapshot.Phase != GamePhase.Matching)
            {
                transitDestinationLoading = false;
                ClearRaid(preserveKnownRaid: true);
                SetPhase(GamePhase.LoadingMap, time);
            }
            scenePath = ReadGroup(line, @"scene preset path:(?<value>maps/[a-zA-Z0-9_]+\.bundle)");
            sawMapLoad = true;
        }
        else if (line.Contains("application|MatchingCompleted", StringComparison.Ordinal))
        {
            if (snapshot.Phase == GamePhase.Matching)
                SetPhase(GamePhase.LoadingMap, time);
        }
        else if (line.Contains("application|LocationLoaded", StringComparison.Ordinal))
        {
            mapLoaded = true;
            if (snapshot.Phase is not (GamePhase.Transiting or GamePhase.Reconnecting))
                SetPhase(GamePhase.PreparingRaid, time);
        }
        else if (line.Contains("application|TRACE-NetworkGameCreate profileStatus", StringComparison.Ordinal))
        {
            raidProfileId = ReadGroup(line, @"Profileid:\s*(?<value>\w+)") ?? raidProfileId;
            mapId = ReadGroup(line, @"Location: (?<value>[^,]+)") ?? mapId;
            currentRaidId = ReadGroup(line, @"shortId: (?<value>[A-Z0-9]{6})");
            if (snapshot.IsTransiting)
                return true;

            if (knownRaid != null && knownRaid.Id == currentRaidId && MapsCompatible(knownRaid.MapId, mapId))
            {
                snapshot = snapshot with { RaidStartedAt = knownRaid.StartedAt, RaidType = knownRaid.CharacterType };
                SetPhase(GamePhase.Reconnecting, time);
            }
            else
            {
                var detectedCharacter = RaidInfo.ClassifyCharacter(raidProfileId, selectedProfileId, null, allowTimingFallback: false);
                if (detectedCharacter != RaidType.Unknown)
                    snapshot = snapshot with { RaidType = detectedCharacter };
                SetPhase(mapLoaded ? GamePhase.PreparingRaid : GamePhase.LoadingMap, time);
            }
        }
        else if (line.Contains("application|GameStarting", StringComparison.Ordinal))
        {
            deployingAt = time;
            if (snapshot.Phase is not (GamePhase.Reconnecting or GamePhase.Transiting))
                SetPhase(GamePhase.PreparingRaid, time);
        }
        else if (line.Contains("application|GameStarted", StringComparison.Ordinal))
        {
            if (snapshot.Phase == GamePhase.InRaid)
                return false;

            var character = snapshot.IsTransiting && snapshot.TransitRaidType != RaidType.Unknown
                ? snapshot.TransitRaidType
                : RaidInfo.ClassifyCharacter(
                    raidProfileId,
                    selectedProfileId,
                    deployingAt != null ? time - deployingAt : null,
                    allowTimingFallback: deployingAt != null || sawMapLoad);
            var reconnecting = snapshot.Phase == GamePhase.Reconnecting;
            if (!snapshot.IsTransiting && !reconnecting)
                ClearTransit();
            transitDestinationLoading = false;

            var raidStartedAt = reconnecting ? snapshot.RaidStartedAt ?? time : time;
            var raidType = reconnecting ? snapshot.RaidType : character;
            EnterRouteLeg(raidStartedAt, time, raidType, reconnecting);
            snapshot = snapshot with
            {
                RaidStartedAt = raidStartedAt,
                RaidType = raidType,
                RaidRecovered = initialRead,
                RaidClock = TakeRaidClockForEntry(time),
                LastScavRaidEnd = raidType == RaidType.Scav ? null : snapshot.LastScavRaidEnd,
            };
            if (currentRaidId != null)
                knownRaid = new KnownRaid(currentRaidId, mapId, snapshot.RaidStartedAt.Value, snapshot.RaidType);
            SetPhase(GamePhase.InRaid, time);
        }
        else if (line.Contains("application|[Transit] `", StringComparison.Ordinal))
        {
            var transitProfile = TransitProfileId.Match(line);
            if (!transitProfile.Success || snapshot.Phase != GamePhase.InRaid || raidProfileId != null || selectedProfileId == null)
                return false;

            raidProfileId = transitProfile.Groups["value"].Value;
            var detectedCharacter = RaidInfo.ClassifyCharacter(raidProfileId, selectedProfileId, null, allowTimingFallback: false);
            if (detectedCharacter == RaidType.Unknown || detectedCharacter == snapshot.RaidType)
                return false;

            snapshot = snapshot with
            {
                RaidType = detectedCharacter,
                LastScavRaidEnd = detectedCharacter == RaidType.Scav ? null : snapshot.LastScavRaidEnd,
            };
            if (!raidRoute.IsEmpty)
                raidRoute = raidRoute.SetItem(raidRoute.Length - 1, raidRoute[^1] with { RaidType = detectedCharacter });
            if (currentRaidId != null && snapshot.RaidStartedAt is { } activeStarted)
                knownRaid = new KnownRaid(currentRaidId, mapId, activeStarted, detectedCharacter);
        }
        else if (line.Contains("application|GC mode switched to Enabled", StringComparison.Ordinal))
        {
            if (snapshot.Phase == GamePhase.InRaid && IsCurrentRaidObservation(time))
            {
                EndRouteLeg(raidRoute.Length - 1, time);
                SetPhase(GamePhase.LeavingRaid, time);
            }
            else
            {
                return false;
            }
        }
        else if (line.Contains("application|Network game matching aborted", StringComparison.Ordinal)
                 || line.Contains("application|Network game matching cancelled", StringComparison.Ordinal)
                 || line.Contains("application|Reconnecting aborted", StringComparison.Ordinal)
                 || line.Contains("application|Reconnecting cancelled", StringComparison.Ordinal)
                 || (line.Contains("application|Init: pstrGameVersion: ", StringComparison.Ordinal) && snapshot.Phase == GamePhase.PostRaid))
        {
            ReturnToMenus(time);
        }
        else
        {
            return false;
        }

        return true;
    }

    internal static bool TryReadTime(Match message, out DateTimeOffset time)
    {
        var offset = message.Groups["tzoffset"].Value;
        var format = offset.Length == 0 ? "yyyy-MM-dd HH:mm:ss.fff" : "yyyy-MM-dd HH:mm:ss.fff zzz";
        return DateTimeOffset.TryParseExact(message.Groups["date"].Value + " " + message.Groups["time"].Value + offset,
            format, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out time);
    }

    private static string? ReadGroup(string line, string pattern)
    {
        var group = Regex.Match(line, pattern).Groups["value"];
        return group.Success ? group.Value.Trim() : null;
    }

    private static bool MapsCompatible(string? first, string? second) =>
        first == null || second == null || string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private static string? ResolveMapName(string? id, string? scene, string? name) =>
        name ?? TarkovDev.Maps.Find(map =>
            (id != null && string.Equals(map.nameId, id, StringComparison.OrdinalIgnoreCase))
            || (scene != null && string.Equals(map.scenePath, scene, StringComparison.OrdinalIgnoreCase)))?.name ?? id;

    private static bool IsRaidClockForEntry(RaidClockSample sample, DateTimeOffset enteredAt) =>
        (sample.LoggedAt - enteredAt).Duration() <= RaidClockAssociationWindow;

    private RaidClockSample? TakeRaidClockForEntry(DateTimeOffset enteredAt)
    {
        if (pendingRaidClock is { } sample && IsRaidClockForEntry(sample, enteredAt))
        {
            pendingRaidClock = null;
            return sample;
        }

        DiscardRaidClockBefore(enteredAt);
        return null;
    }

    private void DiscardRaidClockBefore(DateTimeOffset time)
    {
        if (pendingRaidClock?.LoggedAt < time)
            pendingRaidClock = null;
    }

    private bool IsCurrentRaidObservation(DateTimeOffset time) =>
        !raidRoute.IsEmpty && raidRoute[^1].StartedAt == snapshot.RaidStartedAt && time >= raidRoute[^1].LatestEntryAt;

    private bool IsTransitSourceObservation(DateTimeOffset time) =>
        !raidRoute.IsEmpty && raidRoute[^1].StartedAt == snapshot.TransitSourceRaidStartedAt && time >= raidRoute[^1].LatestEntryAt;

    private void EnterRouteLeg(DateTimeOffset startedAt, DateTimeOffset enteredAt, RaidType raidType, bool reconnecting)
    {
        if (reconnecting && !raidRoute.IsEmpty && raidRoute[^1].StartedAt == startedAt)
        {
            var leg = raidRoute[^1];
            selectedMap ??= leg.SelectedMap;
            raidRoute = raidRoute.SetItem(raidRoute.Length - 1, leg with
            {
                MapId = mapId ?? leg.MapId,
                ScenePath = scenePath ?? leg.ScenePath,
                LatestEntryAt = enteredAt,
                ConfirmedEndedAt = null,
                ConnectionCloses = [],
            });
            return;
        }

        var next = new TrackedRaidLeg(currentRaidId, mapId, scenePath, selectedMap, startedAt, enteredAt, null, raidType);
        raidRoute = snapshot.IsTransiting && !raidRoute.IsEmpty && raidRoute[^1].StartedAt == snapshot.TransitSourceRaidStartedAt
            ? raidRoute.Add(next)
            : [next];
    }

    private int FindRouteLeg(Func<TrackedRaidLeg, bool> matches)
    {
        for (var index = raidRoute.Length - 1; index >= 0; index--)
        {
            if (matches(raidRoute[index]))
                return index;
        }

        return -1;
    }

    private void EndRouteLeg(int index, DateTimeOffset time)
    {
        if (index < 0)
            return;

        var leg = raidRoute[index];
        if (time >= leg.LatestEntryAt && (leg.ConfirmedEndedAt == null || time < leg.ConfirmedEndedAt))
            raidRoute = raidRoute.SetItem(index, leg with { ConfirmedEndedAt = time });
    }

    private void EndTransitSourceRouteLeg(DateTimeOffset time) =>
        EndRouteLeg(FindRouteLeg(leg => leg.StartedAt == snapshot.TransitSourceRaidStartedAt), time);

    private void SetPhase(GamePhase phase, DateTimeOffset? startedAt = null)
    {
        if (snapshot.Phase == phase)
            return;

        var lastRaidEnd = snapshot.LastRaidEnd;
        var lastScavRaidEnd = snapshot.LastScavRaidEnd;
        if (phase == GamePhase.PostRaid && snapshot.RaidStartedAt is { } raidStartedAt && startedAt is { } raidEndedAt)
        {
            var legIndex = FindRouteLeg(leg => leg.StartedAt == raidStartedAt);
            EndRouteLeg(legIndex, raidEndedAt);
            var effectiveEnd = legIndex >= 0 && raidRoute[legIndex].EndedAt is { } legEnd ? legEnd : raidEndedAt;
            lastRaidEnd = new OverviewRaidEnd(currentRaidId, raidStartedAt, effectiveEnd, snapshot.RaidType, mapId);
            if (snapshot.RaidType == RaidType.Scav)
                lastScavRaidEnd = lastRaidEnd;
        }

        snapshot = snapshot with
        {
            Phase = phase,
            PhaseStartedAt = startedAt,
            LastRaidEnd = lastRaidEnd,
            LastScavRaidEnd = lastScavRaidEnd,
            RaidClock = phase == GamePhase.InRaid ? snapshot.RaidClock : null,
        };
    }

    private void Update(Action update)
    {
        lock (gate)
        {
            var before = snapshot;
            var beforeMap = (mapId, scenePath, selectedMap);
            var beforeRoute = raidRoute;
            update();
            if (snapshot == before && beforeMap == (mapId, scenePath, selectedMap) && raidRoute == beforeRoute)
                return;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
