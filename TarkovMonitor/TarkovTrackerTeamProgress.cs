using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TarkovMonitor;

internal enum TarkovTrackerTeamStatus
{
    NotConfigured,
    Available,
    MissingPermission,
    Unauthorized,
    RateLimited,
    Unavailable,
    ChangedProfile,
}

internal sealed record TarkovTrackerTeamTask(bool Complete, bool Active, bool Failed, bool Invalid);
internal sealed record TarkovTrackerTeamObjective(bool Complete, double? Count, bool Invalid);

internal sealed record TarkovTrackerTeamMember(
    string Id,
    string DisplayName,
    int Level,
    bool IsSelf,
    IReadOnlyDictionary<string, TarkovTrackerTeamTask> Tasks,
    IReadOnlyDictionary<string, TarkovTrackerTeamObjective> Objectives,
    int CompletedHideoutUpgrades);

internal sealed record TarkovTrackerTeamCompletion(string MemberId, string DisplayName, string TaskId, DateTimeOffset ObservedAt);

internal sealed record TarkovTrackerTeamSnapshot(
    TarkovTrackerTeamStatus Status,
    EftSessionMode Mode,
    string? SelfId,
    IReadOnlyList<TarkovTrackerTeamMember> Members,
    int HiddenMemberCount,
    DateTimeOffset? CheckedAt,
    IReadOnlyList<TarkovTrackerTeamCompletion> Completions)
{
    internal static TarkovTrackerTeamSnapshot Empty(TarkovTrackerTeamStatus status, EftSessionMode mode) =>
        new(status, mode, null, [], 0, null, []);
}

internal sealed class TarkovTrackerTeamProgress(HttpClient httpClient, TimeProvider timeProvider)
{
    private const int CompletionLimit = 100;
    private static readonly Uri TeamProgressUri = new("https://api.tarkovtracker.org/team/progress");
    private static readonly TimeSpan ResponseCacheLifetime = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(60);
    public static TarkovTrackerTeamProgress Shared { get; } = new(CreateHttpClient(), TimeProvider.System);

    private readonly SemaphoreSlim requestGate = new(1, 1);
    private readonly Dictionary<string, CacheEntry> cacheByKey = new(StringComparer.Ordinal);

    public async Task<TarkovTrackerTeamSnapshot> GetAsync(CancellationToken cancellationToken = default)
    {
        await requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (token, mode) = GetProfileKey();
            if (string.IsNullOrEmpty(token))
                return TarkovTrackerTeamSnapshot.Empty(TarkovTrackerTeamStatus.NotConfigured, mode);

            var key = GetCacheKey(token);
            if (!cacheByKey.TryGetValue(key, out var cache))
            {
                cache = new CacheEntry(TarkovTrackerTeamSnapshot.Empty(TarkovTrackerTeamStatus.Unavailable, mode));
                cacheByKey.Add(key, cache);
            }

            var now = timeProvider.GetUtcNow();
            if (now < cache.NextRequestAt)
                return WithConfirmedSelfCompletions(cache);

            cache.NextRequestAt = now + PollInterval;
            await RefreshAsync(cache, token, mode, now, cancellationToken).ConfigureAwait(false);
            return GetProfileKey() == (token, mode)
                ? WithConfirmedSelfCompletions(cache)
                : TarkovTrackerTeamSnapshot.Empty(TarkovTrackerTeamStatus.ChangedProfile, mode);
        }
        finally
        {
            requestGate.Release();
        }
    }

    public async Task<TarkovTrackerTeamSnapshot?> ApplyConfirmedSelfCompletionAsync(
        Profile expectedProfile, string expectedSelfId, string taskId, CancellationToken cancellationToken = default)
    {
        await requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var activeProfile = GameWatcher.CurrentProfile.Snapshot();
            var (token, mode) = GetProfileKey();
            if (!activeProfile.HasIdentity || activeProfile.Id != expectedProfile.Id || activeProfile.AccountId != expectedProfile.AccountId
                || activeProfile.SessionMode != expectedProfile.SessionMode || mode != expectedProfile.SessionMode
                || string.IsNullOrWhiteSpace(expectedSelfId) || string.IsNullOrWhiteSpace(taskId) || string.IsNullOrEmpty(token)
                || !cacheByKey.TryGetValue(GetCacheKey(token), out var cache) || cache.Snapshot.SelfId != expectedSelfId)
                return null;

            var progress = TarkovTracker.GetActiveProgressSnapshot(expectedProfile);
            if (progress is null || progress.meta?.self != expectedSelfId || progress.data?.tasksProgress?.Find(task => task.id == taskId)?.complete != true
                || GetProfileKey() != (token, mode))
                return null;

            var self = cache.Snapshot.Members.FirstOrDefault(member => member.IsSelf);
            if (self is null)
                return null;

            if (self.Tasks.GetValueOrDefault(taskId)?.Complete != true)
                cache.ConfirmedSelfCompletions[taskId] = timeProvider.GetUtcNow();

            return WithConfirmedSelfCompletions(cache);
        }
        finally
        {
            requestGate.Release();
        }
    }

    private async Task RefreshAsync(CacheEntry cache, string token, EftSessionMode mode, DateTimeOffset requestedAt,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, TeamProgressUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (cache.ETag is not null)
                request.Headers.IfNoneMatch.Add(cache.ETag);

            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var checkedAt = timeProvider.GetUtcNow();
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK:
                    var result = await response.Content.ReadFromJsonAsync<TeamResponse>(cancellationToken).ConfigureAwait(false);
                    if (result is { Success: true, Data: not null, Meta: not null } && !string.IsNullOrWhiteSpace(result.Meta.Self))
                    {
                        if (cache.Snapshot.SelfId != result.Meta.Self)
                            cache.ConfirmedSelfCompletions.Clear();
                        cache.Snapshot = CreateSnapshot(result, mode, checkedAt, cache.Snapshot);
                        cache.ETag = response.Headers.ETag;
                        ReconcileConfirmedSelfCompletions(cache, requestedAt);
                        return;
                    }
                    break;
                case HttpStatusCode.NotModified when cache.ETag is not null:
                    cache.Snapshot = cache.Snapshot with { Status = TarkovTrackerTeamStatus.Available, CheckedAt = checkedAt };
                    cache.ETag = response.Headers.ETag ?? cache.ETag;
                    ReconcileConfirmedSelfCompletions(cache, requestedAt);
                    return;
                case HttpStatusCode.Forbidden:
                case HttpStatusCode.Unauthorized:
                    cache.ETag = null;
                    cache.ConfirmedSelfCompletions.Clear();
                    var status = response.StatusCode == HttpStatusCode.Forbidden
                        ? TarkovTrackerTeamStatus.MissingPermission : TarkovTrackerTeamStatus.Unauthorized;
                    cache.Snapshot = TarkovTrackerTeamSnapshot.Empty(status, mode);
                    return;
                case HttpStatusCode.TooManyRequests:
                    cache.Snapshot = cache.Snapshot with { Status = TarkovTrackerTeamStatus.RateLimited };
                    cache.NextRequestAt = GetRetryTime(response, checkedAt, cache.NextRequestAt);
                    return;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A request timeout, as opposed to closing the view.
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or IOException)
        {
            // Only the status crosses into the UI, never the request or payload.
        }

        cache.Snapshot = cache.Snapshot with { Status = TarkovTrackerTeamStatus.Unavailable };
    }

    private static TarkovTrackerTeamSnapshot WithConfirmedSelfCompletions(CacheEntry cache)
    {
        if (cache.ConfirmedSelfCompletions.Count == 0)
            return cache.Snapshot;

        var members = cache.Snapshot.Members.Select(member =>
        {
            if (!member.IsSelf)
                return member;

            var tasks = member.Tasks.ToImmutableDictionary(StringComparer.Ordinal).ToBuilder();
            foreach (var taskId in cache.ConfirmedSelfCompletions.Keys)
                tasks[taskId] = new TarkovTrackerTeamTask(true, false, false, false);

            return member with { Tasks = tasks.ToImmutable() };
        }).ToImmutableArray();

        // Keep the team response and its observed transitions as the server sent them.
        return cache.Snapshot with { Members = members };
    }

    private static void ReconcileConfirmedSelfCompletions(CacheEntry cache, DateTimeOffset requestedAt)
    {
        if (cache.ConfirmedSelfCompletions.Count == 0)
            return;

        var self = cache.Snapshot.Members.FirstOrDefault(member => member.IsSelf);
        foreach (var (taskId, confirmedAt) in cache.ConfirmedSelfCompletions.ToArray())
        {
            // A successful read may still reflect the pre-write private response cache.
            if (self?.Tasks.GetValueOrDefault(taskId)?.Complete == true || requestedAt - confirmedAt >= ResponseCacheLifetime)
                cache.ConfirmedSelfCompletions.Remove(taskId);
        }
    }

    private static DateTimeOffset GetRetryTime(HttpResponseMessage response, DateTimeOffset now, DateTimeOffset nextRequestAt)
    {
        var retry = response.Headers.RetryAfter;
        var retryAt = retry?.Date ?? now + (retry?.Delta ?? TimeSpan.Zero);
        if (response.Headers.TryGetValues("X-RateLimit-Reset", out var values)
            && long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var unixSeconds)
            && unixSeconds >= 0 && unixSeconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            var resetAt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
            if (resetAt > retryAt)
                retryAt = resetAt;
        }
        return retryAt > nextRequestAt ? retryAt : nextRequestAt;
    }

    private static TarkovTrackerTeamSnapshot CreateSnapshot(
        TeamResponse result, EftSessionMode mode, DateTimeOffset now, TarkovTrackerTeamSnapshot previous)
    {
        var selfId = result.Meta!.Self!;
        var members = new Dictionary<string, TarkovTrackerTeamMember>(StringComparer.Ordinal);
        foreach (var member in result.Data!)
        {
            if (member == null || string.IsNullOrWhiteSpace(member.UserId) || members.ContainsKey(member.UserId))
                continue;

            var tasks = ImmutableDictionary.CreateBuilder<string, TarkovTrackerTeamTask>(StringComparer.Ordinal);
            foreach (var task in member.TasksProgress ?? [])
            {
                if (task != null && !string.IsNullOrWhiteSpace(task.Id))
                    tasks[task.Id] = new TarkovTrackerTeamTask(task.Complete, task.Active, task.Failed, task.Invalid);
            }

            var objectives = ImmutableDictionary.CreateBuilder<string, TarkovTrackerTeamObjective>(StringComparer.Ordinal);
            foreach (var objective in member.TaskObjectivesProgress ?? [])
            {
                if (objective != null && !string.IsNullOrWhiteSpace(objective.Id))
                    objectives[objective.Id] = new TarkovTrackerTeamObjective(objective.Complete, objective.Count, objective.Invalid);
            }

            members.Add(member.UserId, new TarkovTrackerTeamMember(
                member.UserId,
                member.DisplayName ?? string.Empty,
                member.PlayerLevel,
                string.Equals(member.UserId, selfId, StringComparison.Ordinal),
                tasks.ToImmutable(),
                objectives.ToImmutable(),
                member.HideoutModulesProgress?.Count(module => module?.Complete == true) ?? 0));
        }

        var orderedMembers = members.Values.OrderByDescending(member => member.IsSelf)
            .ThenBy(member => member.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToImmutableArray();
        var completions = previous.SelfId == selfId && previous.Mode == mode
            ? DetectCompletions(orderedMembers, previous, now)
            : [];
        return new TarkovTrackerTeamSnapshot(TarkovTrackerTeamStatus.Available, mode, selfId, orderedMembers,
            result.Meta.HiddenTeammates?.Length ?? 0, now, completions);
    }

    private static ImmutableArray<TarkovTrackerTeamCompletion> DetectCompletions(
        ImmutableArray<TarkovTrackerTeamMember> members, TarkovTrackerTeamSnapshot previous, DateTimeOffset now)
    {
        var priorMembers = previous.Members.ToDictionary(member => member.Id, StringComparer.Ordinal);
        var observed = new List<TarkovTrackerTeamCompletion>();
        foreach (var member in members)
        {
            if (!priorMembers.TryGetValue(member.Id, out var priorMember))
                continue;

            foreach (var task in member.Tasks)
            {
                // A missing task or a first read could be existing progress.
                if (task.Value.Complete && priorMember.Tasks.TryGetValue(task.Key, out var priorTask) && !priorTask.Complete)
                    observed.Add(new TarkovTrackerTeamCompletion(member.Id, member.DisplayName, task.Key, now));
            }
        }

        var visibleMemberIds = members.Select(member => member.Id).ToHashSet(StringComparer.Ordinal);
        return observed.Concat(previous.Completions.Where(completion => visibleMemberIds.Contains(completion.MemberId)))
            .Take(CompletionLimit).ToImmutableArray();
    }

    private static (string Token, EftSessionMode Mode) GetProfileKey()
    {
        var profile = GameWatcher.CurrentProfile.Snapshot();
        if (!profile.HasIdentity)
            profile = TarkovTracker.GetLastKnownOrgProfile() ?? profile;

        if (!profile.HasIdentity || !profile.SupportsTarkovTrackerWrites || TarkovTracker.IsLegacyService)
            return (string.Empty, profile.SessionMode);

        var token = TarkovTracker.GetTokenForProfile(profile);
        return (TarkovTracker.IsSupportedOrgToken(token) ? token : string.Empty, profile.SessionMode);
    }

    private static string GetCacheKey(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip,
            UseCookies = false,
        }) { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"TarkovMonitor/{typeof(TarkovTrackerTeamProgress).Assembly.GetName().Version}");
        return client;
    }

    private sealed class CacheEntry(TarkovTrackerTeamSnapshot snapshot)
    {
        public TarkovTrackerTeamSnapshot Snapshot { get; set; } = snapshot;
        public DateTimeOffset NextRequestAt { get; set; }
        public EntityTagHeaderValue? ETag { get; set; }
        public Dictionary<string, DateTimeOffset> ConfirmedSelfCompletions { get; } = new(StringComparer.Ordinal);
    }

    private sealed record TeamResponse(bool Success, MemberProgress?[]? Data, TeamMeta? Meta);
    private sealed record TeamMeta(string? Self, string[]? HiddenTeammates);
    private sealed record MemberProgress(string? UserId, string? DisplayName, int PlayerLevel, TaskProgress?[]? TasksProgress,
        ObjectiveProgress?[]? TaskObjectivesProgress, HideoutProgress?[]? HideoutModulesProgress);
    private sealed record TaskProgress(string? Id, bool Complete, bool Active, bool Failed, bool Invalid);
    private sealed record ObjectiveProgress(string? Id, bool Complete, double? Count, bool Invalid);
    private sealed record HideoutProgress(bool Complete);
}
