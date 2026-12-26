using System.ComponentModel;
using System.Diagnostics;

namespace TarkovMonitor
{
    internal sealed class TimersManager
    {
        private readonly object timerGate = new();
        private readonly Stopwatch raidStopwatch = new();
        private readonly System.Threading.Timer raidTimer;
        private readonly System.Threading.Timer scavTimer;
        private readonly GameWatcher eft;
        private readonly MessageLog messageLog;
        private ActiveRaid? activeRaid;
        private TimeSpan? lastRaidDuration;
        private TimeSpan elapsedBeforeTracking;
        private TimeSpan? runThroughDuration;
        private bool notifyRunThrough;
        private ScavCooldown? scavCooldown;
        private ScavTransit? scavTransit;
        private Profile? lastRecoveredScavProfile;
        private bool notifyScavCooldown;

        private sealed record ActiveRaid(string Id, RaidType CharacterType, Profile Profile, DateTimeOffset StartedAt);
        private sealed record ScavCooldown(
            Profile Profile,
            DateTimeOffset EndedAt,
            DateTimeOffset AvailableAt,
            TimeSpan Duration,
            bool IsImmediateAvailability = false);
        private sealed record ScavTransit(Profile Profile, DateTimeOffset StartedAt, string? SourceRaidId, DateTimeOffset? SourceRaidStartedAt);

        public event EventHandler<TimerChangedEventArgs>? RaidTimerChanged;
        public event EventHandler<TimerChangedEventArgs>? RunThroughTimerChanged;
        public event EventHandler<TimerChangedEventArgs>? ScavCooldownTimerChanged;
        public event EventHandler? RaidActiveChanged;
        public event EventHandler? RunThroughCompleted;
        public event EventHandler? ScavCooldownCompleted;
        public event EventHandler? FloatingPanelSettingChanged;

        public bool IsRaidActive
        {
            get { lock (timerGate) return activeRaid is not null; }
        }

        public bool IsScavRaidActive
        {
            get { lock (timerGate) return activeRaid?.CharacterType == RaidType.Scav; }
        }

        public bool HasCompletedRaid
        {
            get { lock (timerGate) return lastRaidDuration.HasValue; }
        }

        public bool IsRunThroughApplicable
        {
            get { lock (timerGate) return runThroughDuration.HasValue; }
        }

        public TimeSpan TimeInRaid
        {
            get { lock (timerGate) return activeRaid is null ? lastRaidDuration.GetValueOrDefault() : RaidElapsed; }
        }

        public TimeSpan RunThroughRemaining
        {
            get { lock (timerGate) return runThroughDuration is TimeSpan duration ? AtLeastZero(duration - RaidElapsed) : TimeSpan.Zero; }
        }

        public DateTimeOffset? ScavAvailableAt
        {
            get { lock (timerGate) return scavCooldown?.AvailableAt; }
        }

        public TimeSpan? ScavCooldownDuration
        {
            get { lock (timerGate) return scavCooldown?.Duration; }
        }

        public TimeSpan ScavCooldownRemaining
        {
            get
            {
                var availableAt = ScavAvailableAt;
                return availableAt is DateTimeOffset deadline ? AtLeastZero(deadline - DateTimeOffset.UtcNow) : TimeSpan.Zero;
            }
        }

        public bool FloatingPanelEnabled
        {
            get => Properties.Settings.Default.floatingTimerPanelEnabled;
            set => SaveFloatingPanelSetting(nameof(Properties.Settings.Default.floatingTimerPanelEnabled), value);
        }

        public bool FloatingPanelShowTimeInRaid
        {
            get => Properties.Settings.Default.floatingTimerPanelShowTimeInRaid;
            set
            {
                if (value || FloatingPanelShowRunThrough)
                    SaveFloatingPanelSetting(nameof(Properties.Settings.Default.floatingTimerPanelShowTimeInRaid), value);
            }
        }

        public bool FloatingPanelShowRunThrough
        {
            get => Properties.Settings.Default.floatingTimerPanelShowRunThrough;
            set
            {
                if (value || FloatingPanelShowTimeInRaid)
                    SaveFloatingPanelSetting(nameof(Properties.Settings.Default.floatingTimerPanelShowRunThrough), value);
            }
        }

        public TimersManager(GameWatcher eft, MessageLog messageLog)
        {
            this.eft = eft;
            this.messageLog = messageLog;
            raidTimer = new System.Threading.Timer(OnRaidTick);
            scavTimer = new System.Threading.Timer(OnScavTick);

            eft.RaidStarted += OnRaidStarted;
            eft.RaidEnded += OnRaidEnded;
            eft.RaidExited += OnRaidExited;
            eft.GameStopped += OnGameStopped;
            eft.ProfileChanged += OnProfileChanged;
            eft.ProfileReady += OnProfileReady;
            eft.InitialReadComplete += OnProfileReady;
            eft.OverviewStatus.Changed += OnOverviewStatusChanged;
            TarkovDev.ApiDataLoaded += OnCooldownParametersChanged;
            TarkovTracker.ProgressRetrieved += OnCooldownParametersChanged;
            Properties.Settings.Default.PropertyChanged += OnSettingsPropertyChanged;
        }

        private TimeSpan RaidElapsed => elapsedBeforeTracking + raidStopwatch.Elapsed;

        private void SaveFloatingPanelSetting(string settingName, bool value)
        {
            if ((bool)Properties.Settings.Default[settingName] == value)
                return;

            Properties.Settings.Default[settingName] = value;
            Properties.Settings.Default.Save();
            FloatingPanelSettingChanged?.Invoke(this, EventArgs.Empty);
        }

        private void OnRaidStarted(object? sender, RaidInfoEventArgs e)
        {
            if (GameWatcher.ReadingPastLogs)
                return;

            var raid = e.RaidInfo;
            StartRaid(raid.RaidId, raid.CharacterType, e.Profile, LogTime(raid.StartedTime), notify: !raid.Reconnected);
        }

        private void StartRaid(string id, RaidType characterType, Profile profile, DateTimeOffset? startedAt, bool notify)
        {
            var now = DateTimeOffset.UtcNow;
            lock (timerGate)
            {
                var started = startedAt ?? now;
                if (scavTransit is { } transit && SameProfile(transit.Profile, profile)
                    && (startedAt.HasValue ? startedAt.Value <= transit.StartedAt : id == transit.SourceRaidId))
                    return;

                if (activeRaid is not null && activeRaid.Id == id && SameProfile(activeRaid.Profile, profile)
                    && (startedAt is null || activeRaid.StartedAt == started))
                    return;

                activeRaid = new ActiveRaid(id, characterType, profile, started);
                elapsedBeforeTracking = now - ObservedTime(started, now);
                raidStopwatch.Restart();
                runThroughDuration = characterType == RaidType.PMC
                    ? AtLeastZero(Properties.Settings.Default.runthroughTime)
                    : null;
                var runThroughRemaining = RunThroughRemaining;
                notifyRunThrough = notify && runThroughRemaining > TimeSpan.Zero;
                raidTimer.Change(NextTick(runThroughRemaining), Timeout.InfiniteTimeSpan);

                if (characterType == RaidType.Scav)
                    ClearScavCooldown();
            }

            PublishRaidTimers();
            ScavCooldownTimerChanged?.Invoke(this, new() { TimerValue = ScavCooldownRemaining });
            RaidActiveChanged?.Invoke(this, EventArgs.Empty);
        }

        private void OnRaidEnded(object? sender, RaidInfoEventArgs e)
        {
            if (GameWatcher.ReadingPastLogs)
                return;

            var endedAt = LogTime(e.RaidInfo.EndedTime);
            var startedAt = LogTime(e.RaidInfo.StartedTime);
            if (eft.OverviewStatus.Snapshot.LastRaidEnd is { } observedEnd
                && !string.IsNullOrEmpty(e.RaidInfo.RaidId)
                && observedEnd.RaidId == e.RaidInfo.RaidId
                && (endedAt is null || observedEnd.EndedAt < endedAt.Value))
            {
                endedAt = observedEnd.EndedAt;
            }
            CompleteRaid(e.RaidInfo.RaidId, endedAt, startedAt);
        }

        private void OnRaidExited(object? sender, RaidExitedEventArgs e)
        {
            // UserMatchOver can arrive before profile selection. Its raid ID
            // lets it end the same timer without ending a newly started raid.
            if (GameWatcher.ReadingPastLogs || string.IsNullOrWhiteSpace(e.RaidId))
                return;

            var endedAt = e.OccurredAt;
            if (endedAt is null && eft.OverviewStatus.Snapshot.LastRaidEnd is { } observedEnd && observedEnd.RaidId == e.RaidId)
                endedAt = observedEnd.EndedAt;
            CompleteRaid(e.RaidId, endedAt);
        }

        private void CompleteRaid(string? id, DateTimeOffset? endedAt, DateTimeOffset? startedAt = null)
        {
            var now = DateTimeOffset.UtcNow;
            TimeSpan completedDuration;
            lock (timerGate)
            {
                if (activeRaid is null
                    || (!string.IsNullOrEmpty(id) && activeRaid.Id != id)
                    || (startedAt.HasValue && activeRaid.StartedAt != startedAt.Value)
                    || (endedAt.HasValue && endedAt.Value < activeRaid.StartedAt))
                    return;

                var ended = ObservedTime(endedAt, now);
                completedDuration = AtLeastZero(RaidElapsed - (now - ended));
                lastRaidDuration = completedDuration;
                if (activeRaid.CharacterType == RaidType.Scav)
                {
                    var duration = TimeSpan.FromSeconds(Math.Max(0, TarkovDev.ScavCooldownSeconds()));
                    var deadline = ended + duration;
                    scavCooldown = new ScavCooldown(activeRaid.Profile, ended, deadline, duration);
                    var remaining = deadline - now;
                    notifyScavCooldown = remaining > TimeSpan.Zero;
                    scavTimer.Change(notifyScavCooldown ? NextTick(remaining) : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }

                StopRaidTimer();
            }

            PublishRaidTimers();
            ScavCooldownTimerChanged?.Invoke(this, new() { TimerValue = ScavCooldownRemaining });
            RaidActiveChanged?.Invoke(this, EventArgs.Empty);
            messageLog.AddMessage($"Raid completed. Time in raid {completedDuration:hh\\:mm\\:ss}.", "raid");
        }

        private void OnGameStopped(object? sender, EventArgs e)
        {
            lock (timerGate)
            {
                scavTransit = null;
                if (activeRaid is null)
                    return;

                StopRaidTimer();
            }

            PublishRaidTimers();
            RaidActiveChanged?.Invoke(this, EventArgs.Empty);
        }

        private void OnProfileChanged(object? sender, ProfileEventArgs e)
        {
            if (GameWatcher.ReadingPastLogs)
                return;

            HandleProfileChange(e.Profile, allowDiskRecovery: true);
        }

        private void HandleProfileChange(Profile profile, bool allowDiskRecovery)
        {
            var status = eft.OverviewStatus.Snapshot;
            UpdateScavTransit(status, profile);
            // A raid recovered from the active log has no legacy RaidInfo.
            if (status.LastRaidEnd is { } ended)
                CompleteRaid(ended.RaidId, ended.EndedAt, ended.StartedAt);

            var clearedCooldown = false;
            var shouldRecoverFromLogs = false;
            lock (timerGate)
            {
                if (scavTransit is { } transit && !SameProfile(transit.Profile, profile))
                    scavTransit = null;

                if (scavCooldown is not null && !SameProfile(scavCooldown.Profile, profile))
                {
                    ClearScavCooldown();
                    clearedCooldown = true;
                }

                if (allowDiskRecovery
                    && profile.HasIdentity
                    && (scavCooldown is null || !SameProfile(scavCooldown.Profile, profile))
                    && (lastRecoveredScavProfile is null || !SameProfile(lastRecoveredScavProfile, profile)))
                {
                    shouldRecoverFromLogs = true;
                }
            }

            if (clearedCooldown)
                ScavCooldownTimerChanged?.Invoke(this, new() { TimerValue = TimeSpan.Zero });

            if (profile.HasIdentity)
            {
                if (status.IsGameRunning && status.SessionMode == profile.SessionMode && status.LastScavRaidEnd is { } scavEnd)
                {
                    ApplyScavRaidEnd(profile, scavEnd.EndedAt);
                }
                else if (shouldRecoverFromLogs)
                {
                    RecoverScavCooldown(profile);
                }
            }
        }

        private void OnProfileReady(object? sender, ProfileEventArgs e)
        {
            if (GameWatcher.ReadingPastLogs)
                return;

            lock (timerGate)
                lastRecoveredScavProfile = null;

            HandleProfileChange(e.Profile, allowDiskRecovery: false);
            var status = eft.OverviewStatus.Snapshot;
            if (status.RaidRecovered && status.Phase == GamePhase.InRaid && status.RaidStartedAt is not null)
                StartRaid(status.RaidId ?? "", status.RaidType, e.Profile, status.RaidStartedAt, notify: false);

            if (e.Profile.HasIdentity)
                RecoverScavCooldown(e.Profile);
        }

        private void OnOverviewStatusChanged(object? sender, EventArgs e)
        {
            if (GameWatcher.ReadingPastLogs)
                return;

            var status = eft.OverviewStatus.Snapshot;
            var profile = GameWatcher.CurrentProfile.Snapshot();
            if (!profile.HasIdentity)
            {
                lock (timerGate)
                    profile = activeRaid?.Profile ?? scavCooldown?.Profile ?? profile;
            }

            UpdateScavTransit(status, profile);
            if (profile.HasIdentity && status.IsGameRunning && status.SessionMode == profile.SessionMode
                && status.LastScavRaidEnd is { } scavEnd)
            {
                ApplyScavRaidEnd(profile, scavEnd.EndedAt);
            }
        }

        private void RecoverScavCooldown(Profile profile)
        {
            lock (timerGate)
                lastRecoveredScavProfile = profile.Snapshot();

            var recentScavEnd = eft.FindRecentScavRaidEnd(profile);
            if (recentScavEnd is not null)
                ApplyScavRaidEnd(profile, recentScavEnd.EndedAt);
        }

        private void ApplyScavRaidEnd(Profile profile, DateTimeOffset endedAt)
        {
            if (!profile.HasIdentity)
                return;

            var now = DateTimeOffset.UtcNow;
            var ended = ObservedTime(endedAt, now);
            bool updated;
            lock (timerGate)
            {
                if (activeRaid is { CharacterType: RaidType.Scav } raid
                    && SameProfile(raid.Profile, profile)
                    && raid.StartedAt >= ended)
                {
                    return;
                }

                if (scavTransit is { } transit
                    && SameProfile(transit.Profile, profile)
                    && transit.StartedAt >= ended)
                {
                    return;
                }

                if (scavCooldown is { } existing
                    && SameProfile(existing.Profile, profile)
                    && existing.EndedAt >= ended)
                {
                    return;
                }

                var duration = TimeSpan.FromSeconds(Math.Max(0, TarkovDev.ScavCooldownSeconds()));
                var deadline = ended + duration;
                scavCooldown = new ScavCooldown(profile.Snapshot(), ended, deadline, duration);
                var remaining = deadline - now;
                notifyScavCooldown = remaining > TimeSpan.Zero;
                scavTimer.Change(notifyScavCooldown ? NextTick(remaining) : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                updated = true;
            }

            if (updated)
                ScavCooldownTimerChanged?.Invoke(this, new() { TimerValue = ScavCooldownRemaining });
        }

        private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Properties.Settings.Default.scavKarma))
                RecalculateScavCooldown();
        }

        private void OnCooldownParametersChanged(object? sender, EventArgs e) => RecalculateScavCooldown();

        private void RecalculateScavCooldown()
        {
            bool changed;
            lock (timerGate)
            {
                if (scavCooldown is null || scavCooldown.IsImmediateAvailability)
                    return;

                var duration = TimeSpan.FromSeconds(Math.Max(0, TarkovDev.ScavCooldownSeconds()));
                if (duration == scavCooldown.Duration)
                    return;

                var now = DateTimeOffset.UtcNow;
                var deadline = scavCooldown.EndedAt + duration;
                scavCooldown = scavCooldown with { AvailableAt = deadline, Duration = duration };
                var remaining = deadline - now;
                notifyScavCooldown = remaining > TimeSpan.Zero;
                scavTimer.Change(notifyScavCooldown ? NextTick(remaining) : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                changed = true;
            }

            if (changed)
                ScavCooldownTimerChanged?.Invoke(this, new() { TimerValue = ScavCooldownRemaining });
        }

        private void UpdateScavTransit(OverviewSnapshot status, Profile profile)
        {
            if (status.TransitRaidType != RaidType.Scav || status.TransitStartedAt is not { } transitStartedAt
                || !profile.HasIdentity || profile.SessionMode != status.SessionMode)
                return;

            var destinationEnd = status.LastRaidEnd is { RaidType: RaidType.Scav } ended && ended.StartedAt > transitStartedAt
                ? ended : null;
            var stoppedSource = false;
            var learnedTransfer = false;
            lock (timerGate)
            {
                var previous = scavTransit;
                var sourceRaidStartedAt = status.TransitSourceRaidStartedAt;
                if (previous is not null && SameProfile(previous.Profile, profile)
                    && sourceRaidStartedAt.HasValue && previous.SourceRaidStartedAt == sourceRaidStartedAt)
                {
                    // The application log can provide an earlier timestamp than
                    // the output marker that first confirmed the same transfer.
                    if (transitStartedAt < previous.StartedAt)
                        scavTransit = previous with { StartedAt = transitStartedAt };
                }
                else if (previous is null || previous.StartedAt < transitStartedAt)
                {
                    scavTransit = new ScavTransit(profile, transitStartedAt, status.TransitSourceRaidId, sourceRaidStartedAt);
                    if (destinationEnd is null && (activeRaid is not { } raid || raid.StartedAt <= transitStartedAt))
                    {
                        ClearScavCooldown();
                        // Failed transfers let the same Scav immediately requeue.
                        // Record the observed availability without an expiry cue.
                        var observedTransit = ObservedTime(transitStartedAt, DateTimeOffset.UtcNow);
                        scavCooldown = new ScavCooldown(profile.Snapshot(), observedTransit, observedTransit, TimeSpan.Zero, IsImmediateAvailability: true);
                        learnedTransfer = true;
                        if (activeRaid is { CharacterType: RaidType.Scav } source && SameProfile(source.Profile, profile))
                        {
                            StopRaidTimer();
                            stoppedSource = true;
                        }
                    }
                }
            }

            if (learnedTransfer)
                ScavCooldownTimerChanged?.Invoke(this, new() { TimerValue = ScavCooldownRemaining });
            if (stoppedSource)
            {
                PublishRaidTimers();
                RaidActiveChanged?.Invoke(this, EventArgs.Empty);
            }

            // Same-ID transfers can leave the legacy parser tied to the source raid.
            if (destinationEnd is not null)
                CompleteRaid(destinationEnd.RaidId, destinationEnd.EndedAt, destinationEnd.StartedAt);
            else if (!status.IsTransiting && status.Phase == GamePhase.InRaid && status.RaidType == RaidType.Scav
                && status.RaidStartedAt is { } startedAt
                && startedAt > transitStartedAt)
                StartRaid(status.RaidId ?? "", RaidType.Scav, profile, startedAt, notify: false);
        }

        private void ClearScavCooldown()
        {
            scavCooldown = null;
            notifyScavCooldown = false;
            scavTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        private void StopRaidTimer()
        {
            activeRaid = null;
            raidStopwatch.Reset();
            runThroughDuration = null;
            notifyRunThrough = false;
            raidTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        private void OnRaidTick(object? state)
        {
            bool completedRunThrough;
            lock (timerGate)
            {
                if (activeRaid is null)
                    return;

                var remaining = RunThroughRemaining;
                completedRunThrough = remaining == TimeSpan.Zero && notifyRunThrough;
                if (completedRunThrough)
                    notifyRunThrough = false;

                raidTimer.Change(NextTick(remaining), Timeout.InfiniteTimeSpan);
            }

            PublishRaidTimers();
            if (completedRunThrough)
                RunThroughCompleted?.Invoke(this, EventArgs.Empty);
        }

        private void PublishRaidTimers()
        {
            RaidTimerChanged?.Invoke(this, new() { TimerValue = TimeInRaid });
            RunThroughTimerChanged?.Invoke(this, new() { TimerValue = RunThroughRemaining });
        }

        private void OnScavTick(object? state)
        {
            ScavCooldown? cooldown;
            TimeSpan remaining;
            lock (timerGate)
            {
                cooldown = scavCooldown;
                if (!notifyScavCooldown || cooldown is null)
                    return;

                remaining = ScavCooldownRemaining;
                notifyScavCooldown = remaining > TimeSpan.Zero;
                if (notifyScavCooldown)
                    scavTimer.Change(NextTick(remaining), Timeout.InfiniteTimeSpan);
            }

            ScavCooldownTimerChanged?.Invoke(this, new() { TimerValue = remaining });
            if (remaining > TimeSpan.Zero)
                return;

            lock (timerGate)
            {
                if (!ReferenceEquals(scavCooldown, cooldown))
                    return;
            }

            ScavCooldownCompleted?.Invoke(this, EventArgs.Empty);
        }

        private static bool SameProfile(Profile first, Profile second) =>
            first.SessionMode == second.SessionMode && first.Id == second.Id && first.AccountId == second.AccountId;

        private static DateTimeOffset? LogTime(DateTime? logTime) =>
            logTime is DateTime time && time != DateTime.MinValue ? new DateTimeOffset(time) : null;

        private static DateTimeOffset ObservedTime(DateTimeOffset? logTime, DateTimeOffset now) =>
            logTime is DateTimeOffset time && time < now ? time : now;

        private static TimeSpan AtLeastZero(TimeSpan value) => value > TimeSpan.Zero ? value : TimeSpan.Zero;

        private static TimeSpan NextTick(TimeSpan remaining) =>
            TimeSpan.FromMilliseconds(remaining > TimeSpan.Zero ? Math.Clamp(Math.Ceiling(remaining.TotalMilliseconds), 1, 1000) : 1000);
    }

    public class TimerChangedEventArgs : EventArgs
    {
        public TimeSpan TimerValue { get; set; }
    }
}
