using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NodePilot.Core.Enums;
using NodePilot.Core.Interfaces;
using NodePilot.Core.Models;
using NodePilot.Data;
using NodePilot.Engine.Notifications;
using NodePilot.Scheduler.Notifications;
using NodePilot.Scheduler.SystemAlerts;
using NodePilot.Data.Availability;

namespace NodePilot.Scheduler;

/// <summary>
/// Leader-gated alerting dispatcher. Each pass: (1) re-sends any Pending delivery attempts left
/// over from a crashed pass or due for a backoff retry, then (2) runs the execution-family <see
/// cref="INotificationCollector"/>s
/// (uncollected terminal executions, long-running, queued-long) for CUSTOM rules,
/// AND the <see cref="NodePilot.Scheduler.SystemAlerts.SystemAlertEvaluator"/> for SYSTEM policies
/// —
/// both through the SHARED match -> suppress -> persist-Pending -> send pipeline: a Pending
/// <see cref="NotificationDeliveryAttempt"/> per route (idempotent on (rule,route,eventKey))
/// persisted
/// BEFORE any network I/O, and only then send. Delivery is intentionally at-least-once: a crash
/// after the receiver accepted a request but before the Sent update committed leaves a Pending
/// attempt which the next leader sends again. Receivers use EventKey to deduplicate.
///
/// <para>Infra/signal alerts (backlog, machine health, credential expiry, schedule health, …) are
/// no
/// longer a legacy gauge collector: they are modular <c>ISystemAlertSource</c>s evaluated per
/// system
/// policy (ADR 0008). The collectors own their EventKey shapes (collection AND crash recovery);
/// this
/// class owns the pass loop and pipeline. Visible terminal history is marked collected on first run,
/// and
/// system policies stamp an activation watermark, so existing history is never back-alerted.</para>
/// </summary>
public class NotificationDispatcher : BackgroundService
{
    private const int RecoverBatchSize = 100;
    private const int MaxAttempts = 5;

    // Limits for draining a backlog of completed executions within one pass. No further page
    // starts once either is reached; the next pass continues.
    private const int MaxPagesPerPass = 10;
    private static readonly TimeSpan DrainBudget = TimeSpan.FromSeconds(30);

    // Wait after try n before try n+1, measured from the last try (SentAt). One entry per retry,
    // so MaxAttempts - 1 entries; the last try lands roughly 42 minutes after the first.
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(30),
    ];

    private static readonly JsonSerializerOptions ContextJsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IClusterStateProvider _cluster;
    private readonly IReadOnlyDictionary<NotificationChannel, INotificationSink> _sinks;
    private readonly ILogger<NotificationDispatcher> _logger;
    private readonly TimeSpan _interval;

    // The pass order is deliberate: terminal executions first (the primary source), then the
    // signal/derived collectors. Each collector also answers recovery for its own EventKey shape.
    private readonly ExecutionEventCollector _executionCollector;
    private readonly LongRunningExecutionCollector _longRunningCollector;
    private readonly QueuedLongExecutionCollector _queuedLongCollector;
    private readonly IReadOnlyList<INotificationCollector> _collectors;

    // System-alert policies (ADR 0008) run on their own evaluator (source sampling + per-policy
    // sustain /
    // episode state), then reuse this dispatcher's suppress -> persist-Pending -> send primitives.
    private readonly SystemAlertEvaluator _systemEvaluator;

    internal TimeSpan LongRunningThreshold
    {
        get => _longRunningCollector.Threshold;
        set => _longRunningCollector.Threshold = value;
    }

    internal TimeSpan QueuedLongThreshold
    {
        get => _queuedLongCollector.Threshold;
        set => _queuedLongCollector.Threshold = value;
    }

    // Test seam for the retry backoff. Production never assigns it.
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    private readonly IDatabaseAvailability _availability;

    public NotificationDispatcher(
        IServiceScopeFactory scopeFactory,
        IClusterStateProvider cluster,
        IEnumerable<INotificationSink> sinks,
        ISystemAlertCatalog systemAlertCatalog,
        IConfiguration configuration,
        ILogger<NotificationDispatcher> logger,
        IDatabaseAvailability availability)
    {
        _scopeFactory = scopeFactory;
        _cluster = cluster;
        _systemEvaluator = new SystemAlertEvaluator(systemAlertCatalog, logger);
        // Last-registered-wins per channel (so a deployment can override a sink).
        var map = new Dictionary<NotificationChannel, INotificationSink>();
        foreach (var s in sinks) map[s.Channel] = s;
        _sinks = map;
        _availability = availability;
        _logger = logger;
        _interval = TimeSpan.FromSeconds(30);

        _executionCollector = new ExecutionEventCollector();
        _longRunningCollector = new LongRunningExecutionCollector(configuration);
        _queuedLongCollector = new QueuedLongExecutionCollector(configuration);
        _collectors =
        [
            _executionCollector,
            _longRunningCollector,
            _queuedLongCollector,
        ];
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            // Availability gate, deliberately ABOVE the leader check: during a database outage no
            // node can renew its cluster lease, so every node reads as a follower - gating on
            // IsLeader first would park for the right reason and log the wrong one.
            // Returns false only on shutdown and never throws (BackgroundServiceExceptionBehavior
            // is left at its default StopHost, so an escaping cancellation would stop the host).
            if (!await _availability.WaitUntilServableAsync(stoppingToken)) break;

            if (!_cluster.IsLeader)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            try
            {
                var sent = await DispatchOnceAsync(stoppingToken);
                await HeartbeatAsync($"ok: {sent} sent", stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Notification dispatch pass failed — retrying next interval.");
            }

            try { await Task.Delay(_interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    // Exposed for tests: one full pass (recover leftovers + collect/match/send new).
    internal async Task<int> DispatchOnceAsync(CancellationToken ct)
    {
        if (!_cluster.IsLeader) return 0;
        var leaseEpoch = _cluster.LeaseEpoch;
        if (!StillOwnsLease(leaseEpoch)) return 0;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<NodePilotDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<INotificationRuleStore>();

        var total = await RecoverPendingAsync(db, store, leaseEpoch, ct);
        if (!StillOwnsLease(leaseEpoch)) return total;

        var rules = await store.GetEnabledAsync(ct);
        foreach (var collector in _collectors)
        {
            var started = UtcNow();
            for (var page = 1; ; page++)
            {
                var now = UtcNow();
                var collection = await collector.CollectAsync(db, rules, now, ct);
                if (collection is null) break;

                var suppressionCache = new Dictionary<(Guid, string), NotificationSuppressionState>();
                total += await MatchAndSendAsync(
                    db, store, collection.Rules, collection.Contexts, suppressionCache, now, leaseEpoch, ct);
                if (!StillOwnsLease(leaseEpoch)) return total;

                // Drain a backlog in this pass, but leave time for the other alert sources.
                if (!collection.HasMore || page >= MaxPagesPerPass || UtcNow() - started >= DrainBudget) break;
                // Everything is saved; tracked rows would only slow down the next page.
                db.ChangeTracker.Clear();
            }
        }

        total += await DispatchSystemAlertsAsync(db, store, rules, leaseEpoch, ct);
        return total;
    }

    // System-alert policies: prune state for disabled/removed policies, evaluate the rest (staging
    // match/episode
    // state), then deliver every fire through the shared suppress to persist-Pending to send
    // primitives. The
    // single SaveChanges flushes the evaluator's state mutations together with the Pending
    // attempts.
    private async Task<int> DispatchSystemAlertsAsync(
        NodePilotDbContext db,
        INotificationRuleStore store,
        IReadOnlyList<NotificationRule> rules,
        long leaseEpoch,
        CancellationToken ct)
    {
        var systemPolicies = rules.Where(r => r.Kind == NotificationRuleKind.System).ToList();
        await _systemEvaluator.PruneOrphanedStateAsync(db, systemPolicies.Select(p => p.Id).ToList(), ct);

        var now = UtcNow();
        var fires = await _systemEvaluator.EvaluateAsync(db, systemPolicies, now, ct);

        var toSend = new List<(NotificationDeliveryAttempt attempt, NotificationRoute route, NotificationContext ctx)>();
        var suppressionCache = new Dictionary<(Guid, string), NotificationSuppressionState>();
        foreach (var (policy, ctx) in fires)
        {
            await StageOccurrenceAsync(db, policy, ctx, suppressionCache, toSend, now, ct);
        }

        return await PersistAndSendAsync(db, store, toSend, now, leaseEpoch, ct);
    }

    /// <summary>
    /// Shared match -> suppress -> persist-Pending -> send pipeline for any collector's contexts.
    /// One SaveChanges flushes the Pending attempts together with whatever state the collector has
    /// already staged on the tracked context (execution collection flags / gauge signal-states) —
    /// preserving the persist-before-send crash-safety. Then each attempt is sent and statuses
    /// saved.
    /// </summary>
    private async Task<int> MatchAndSendAsync(
        NodePilotDbContext db, INotificationRuleStore store, IReadOnlyList<NotificationRule> rules,
        IReadOnlyList<NotificationContext> contexts,
        Dictionary<(Guid, string), NotificationSuppressionState> suppressionCache,
        DateTime now,
        long leaseEpoch,
        CancellationToken ct)
    {
        var toSend = new List<(NotificationDeliveryAttempt attempt, NotificationRoute route, NotificationContext ctx)>();
        foreach (var ctx in contexts)
        {
            foreach (var rule in rules)
            {
                if (!NotificationRuleSemantics.RuleMatches(rule, ctx)) continue;

                await StageOccurrenceAsync(db, rule, ctx, suppressionCache, toSend, now, ct);
            }
        }

        return await PersistAndSendAsync(db, store, toSend, now, leaseEpoch, ct);
    }

    // Delivery identity is checked before mutating cooldown/count state in either rule family.
    private async Task StageOccurrenceAsync(
        NodePilotDbContext db, NotificationRule rule, NotificationContext ctx,
        Dictionary<(Guid, string), NotificationSuppressionState> suppressionCache,
        List<(NotificationDeliveryAttempt attempt, NotificationRoute route, NotificationContext ctx)> toSend,
        DateTime now, CancellationToken ct)
    {
        var matchingRoutes = NotificationRuleSemantics.MatchingRoutes(rule, ctx);
        if (matchingRoutes.Count == 0) return;
        var deliveredRouteIds = await db.NotificationDeliveryAttempts
            .Where(a => a.NotificationRuleId == rule.Id && a.EventKey == ctx.EventKey)
            .Select(a => a.NotificationRouteId).ToListAsync(ct);
        var routes = matchingRoutes.Where(r => !deliveredRouteIds.Contains(r.Id)
            && !toSend.Any(s => s.attempt.NotificationRuleId == rule.Id
                && s.attempt.NotificationRouteId == r.Id && s.attempt.EventKey == ctx.EventKey)).ToList();
        if (routes.Count == 0) return;

        var dedupKey = NotificationRuleSemantics.BuildDedupKey(rule, ctx);
        var supp = await GetSuppressionAsync(db, suppressionCache, rule.Id, dedupKey, ct);
        if (!await ShouldFireAsync(db, supp, rule, ctx.EventKey, now, ct)) return;
        supp.LastFiredAt = now;
        foreach (var route in routes)
        {
            var attempt = new NotificationDeliveryAttempt
            {
                Id = Guid.NewGuid(), NotificationRuleId = rule.Id, NotificationRouteId = route.Id,
                EventKey = ctx.EventKey, DedupKey = dedupKey,
                Status = NotificationDeliveryStatus.Pending, CreatedAt = now,
                ContextJson = JsonSerializer.Serialize(ctx, ContextJsonOptions),
            };
            db.NotificationDeliveryAttempts.Add(attempt);
            toSend.Add((attempt, route, ctx));
        }
    }

    /// <summary>
    /// Shared tail of both delivery paths. One unconditional SaveChanges flushes whatever the
    /// caller
    /// staged on the tracked context — the collector's collection flags / signal-states, or the
    /// system-alert
    /// evaluator's match/episode state — together with the Pending attempts, even when nothing
    /// fired
    /// this pass; that ordering is what preserves persist-before-send crash-safety. Then every
    /// attempt
    /// is sent under the lease fence and the resulting statuses are saved.
    /// </summary>
    private async Task<int> PersistAndSendAsync(
        NodePilotDbContext db,
        INotificationRuleStore store,
        List<(NotificationDeliveryAttempt attempt, NotificationRoute route, NotificationContext ctx)> toSend,
        DateTime now,
        long leaseEpoch,
        CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);

        var sent = 0;
        foreach (var (attempt, route, ctx) in toSend)
        {
            if (!StillOwnsLease(leaseEpoch)) break;
            await SendOneAsync(db, store, attempt, route, ctx, now, leaseEpoch, ct);
            if (attempt.Status == NotificationDeliveryStatus.Sent) sent++;
        }
        if (toSend.Count > 0)
        {
            DropFinishedContexts(toSend.Select(s => s.attempt));
            await db.SaveChangesAsync(ct);
        }
        return sent;
    }

    // Re-send Pending attempts: those orphaned by a crash between persist and send, and failed
    // tries whose backoff has elapsed. The source is looked up by the collector that owns the
    // attempt's EventKey shape; if it is gone the attempt is failed out with the reason.
    private async Task<int> RecoverPendingAsync(
        NodePilotDbContext db,
        INotificationRuleStore store,
        long leaseEpoch,
        CancellationToken ct)
    {
        var now = UtcNow();
        // A never-tried attempt (crash before send) is due at once; a failed one only after the
        // delay for its try count has passed since the last try. Cutoffs are parameters, so the
        // predicate translates on every provider.
        var due1 = now - RetryDelays[0];
        var due2 = now - RetryDelays[1];
        var due3 = now - RetryDelays[2];
        var due4 = now - RetryDelays[3];
        var pending = await db.NotificationDeliveryAttempts
            .Where(a => a.Status == NotificationDeliveryStatus.Pending && !a.IsTest && a.Attempt < MaxAttempts)
            .Where(a => a.Attempt == 0
                || (a.Attempt == 1 && (a.SentAt ?? a.CreatedAt) <= due1)
                || (a.Attempt == 2 && (a.SentAt ?? a.CreatedAt) <= due2)
                || (a.Attempt == 3 && (a.SentAt ?? a.CreatedAt) <= due3)
                || (a.Attempt == 4 && (a.SentAt ?? a.CreatedAt) <= due4))
            .OrderBy(a => a.CreatedAt)
            .Take(RecoverBatchSize)
            .ToListAsync(ct);
        if (pending.Count == 0) return 0;

        var routeIds = pending.Select(a => a.NotificationRouteId).Distinct().ToList();
        var routes = await db.NotificationRoutes.AsNoTracking().Include(r => r.Rule)
            .Where(r => routeIds.Contains(r.Id))
            .ToDictionaryAsync(r => r.Id, ct);

        var sent = 0;
        foreach (var attempt in pending)
        {
            if (!StillOwnsLease(leaseEpoch)) break;
            if (!routes.TryGetValue(attempt.NotificationRouteId, out var route))
            {
                attempt.Status = NotificationDeliveryStatus.Failed;
                attempt.Error = "route no longer exists";
                continue;
            }
            if (!route.Rule.IsEnabled)
            {
                attempt.Status = NotificationDeliveryStatus.Failed;
                attempt.Error = "notification rule was disabled before retry";
                continue;
            }
            var reconstruction = await ReconstructContextAsync(db, attempt.EventKey, ct);
            if (reconstruction.Context is not { } ctx)
            {
                attempt.Error = reconstruction.Error;
                if (reconstruction.IsTransient)
                {
                    // A failed source read counts as a try, so it backs off and ends after
                    // MaxAttempts instead of staying Pending forever.
                    attempt.Attempt++;
                    attempt.SentAt = now;
                    attempt.Status = attempt.Attempt >= MaxAttempts
                        ? NotificationDeliveryStatus.Failed
                        : NotificationDeliveryStatus.Pending;
                }
                else
                {
                    attempt.Status = NotificationDeliveryStatus.Failed;
                }
                continue;
            }
            // The reconstruction proves that the source still exists, but it describes the state of
            // now. The stored event is what the alert was about.
            await SendOneAsync(db, store, attempt, route, StoredContext(attempt) ?? ctx, now, leaseEpoch, ct);
            if (attempt.Status == NotificationDeliveryStatus.Sent) sent++;
        }
        DropFinishedContexts(pending);
        await db.SaveChangesAsync(ct);
        return sent;
    }

    private NotificationContext? StoredContext(NotificationDeliveryAttempt attempt)
    {
        if (attempt.ContextJson is null) return null;
        try
        {
            return JsonSerializer.Deserialize<NotificationContext>(attempt.ContextJson, ContextJsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex,
                "Stored event of delivery attempt {AttemptId} is unreadable; the retry uses the current state.", attempt.Id);
            return null;
        }
    }

    // A finished attempt needs no content anymore, and the ledger outlives the execution it names.
    private static void DropFinishedContexts(IEnumerable<NotificationDeliveryAttempt> attempts)
    {
        foreach (var attempt in attempts)
            if (attempt.Status != NotificationDeliveryStatus.Pending) attempt.ContextJson = null;
    }

    private async Task<ContextReconstruction> ReconstructContextAsync(NodePilotDbContext db, string eventKey, CancellationToken ct)
    {
        // EventKey prefixes are disjoint per collector; first non-null answer wins.
        foreach (var collector in _collectors)
        {
            if (await collector.TryReconstructContextAsync(db, eventKey, ct) is { } ctx)
                return ContextReconstruction.Found(ctx);
        }
        // System-alert episodes use the disjoint "system:" prefix.
        return await _systemEvaluator.TryReconstructContextAsync(db, eventKey, ct)
               ?? ContextReconstruction.Gone("source execution no longer available");
    }

    private async Task SendOneAsync(
        NodePilotDbContext db,
        INotificationRuleStore store,
        NotificationDeliveryAttempt attempt,
        NotificationRoute route,
        NotificationContext ctx,
        DateTime now,
        long leaseEpoch,
        CancellationToken ct)
    {
        if (!StillOwnsLease(leaseEpoch)) return;

        if (!_sinks.TryGetValue(route.Channel, out var sink))
        {
            // No sink for this channel is a permanent (non-transient) failure — don't burn retries.
            attempt.Status = NotificationDeliveryStatus.Failed;
            attempt.Error = $"no sink registered for channel {route.Channel}";
            return;
        }

        NotificationSendResult result;
        var attemptStarted = false;
        try
        {
            var secret = string.IsNullOrEmpty(route.Secret) ? null : await store.GetRouteSecretAsync(route.Id, ct);

            // The secret read can outlive a lease. Fence at the last possible point before
            // external side effects; a stale leader leaves the durable Pending row untouched
            // for the current leader to recover.
            if (!StillOwnsLease(leaseEpoch)) return;

            attempt.Attempt++;
            attemptStarted = true;
            attempt.SentAt = now;
            attempt.Summary = $"{ctx.EventType} → {route.Channel}:{route.Target}";
            result = await sink.SendAsync(ctx, route.Target, secret, ct);
        }
        catch (Exception ex)
        {
            // A throwing secret-decrypt (corrupt cipher / key rotation) must not abort the whole
            // pass
            // or wedge the dispatcher — treat it as a bounded-retry failure like any other.
            if (!attemptStarted)
            {
                attempt.Attempt++;
                attempt.SentAt = now;
                attempt.Summary = $"{ctx.EventType} → {route.Channel}:{route.Target}";
            }
            result = NotificationSendResult.Fail(ex.Message);
        }

        attempt.Error = result.Error;
        // Keep the attempt Pending on failure until MaxAttempts so RecoverPendingAsync retries a
        // transient sink or endpoint outage after the RetryDelays backoff; only then give up.
        attempt.Status = result.Success
            ? NotificationDeliveryStatus.Sent
            : attempt.Attempt >= MaxAttempts ? NotificationDeliveryStatus.Failed : NotificationDeliveryStatus.Pending;
        _ = db; // attempt is tracked; caller saves.
    }

    private bool StillOwnsLease(long leaseEpoch)
        => _cluster.IsLeader && _cluster.LeaseEpoch == leaseEpoch;

    private DateTime UtcNow() => Clock.GetUtcNow().UtcDateTime;

    private async Task<NotificationSuppressionState> GetSuppressionAsync(
        NodePilotDbContext db, Dictionary<(Guid, string), NotificationSuppressionState> cache,
        Guid ruleId, string dedupKey, CancellationToken ct)
    {
        if (cache.TryGetValue((ruleId, dedupKey), out var cached)) return cached;
        var state = await db.NotificationSuppressionStates
            .FirstOrDefaultAsync(s => s.NotificationRuleId == ruleId && s.DedupKey == dedupKey, ct);
        if (state is null)
        {
            state = new NotificationSuppressionState { Id = Guid.NewGuid(), NotificationRuleId = ruleId, DedupKey = dedupKey };
            db.NotificationSuppressionStates.Add(state);
        }
        cache[(ruleId, dedupKey)] = state;
        return state;
    }

    // Cooldown + flap suppression. Returns true when the rule may fire for this occurrence.
    private static async Task<bool> ShouldFireAsync(NodePilotDbContext db,
        NotificationSuppressionState supp, NotificationRule rule, string eventKey,
        DateTime now, CancellationToken ct)
    {
        var countsOccurrences = rule.MinOccurrences > 1 && rule.OccurrenceWindowMinutes > 0;
        if (countsOccurrences)
        {
            var counted = db.NotificationOccurrenceStates.Local.FirstOrDefault(s =>
                s.NotificationRuleId == rule.Id && s.EventKey == eventKey)
                ?? await db.NotificationOccurrenceStates.FirstOrDefaultAsync(s =>
                    s.NotificationRuleId == rule.Id && s.EventKey == eventKey, ct);
            if (counted is not null)
            {
                counted.LastObservedAt = now;
                return false;
            }
        }
        if (rule.CooldownMinutes > 0 && supp.LastFiredAt is { } last && now < last.AddMinutes(rule.CooldownMinutes))
            return false;

        if (countsOccurrences)
        {
            // Commit the counted identity together with suppression/episode/cursor state and
            // Pending deliveries. A restart cannot count an unsent, resampled event again.
            db.NotificationOccurrenceStates.Add(new NotificationOccurrenceState
            {
                Id = Guid.NewGuid(), NotificationRuleId = rule.Id, EventKey = eventKey, LastObservedAt = now,
            });
            if (supp.WindowStartedAt is not { } start || now > start.AddMinutes(rule.OccurrenceWindowMinutes))
            {
                supp.WindowStartedAt = now;
                supp.OccurrenceCount = 0;
            }
            supp.OccurrenceCount++;
            if (supp.OccurrenceCount < rule.MinOccurrences) return false;
            supp.OccurrenceCount = 0;
        }
        return true;
    }

    private async Task HeartbeatAsync(string status, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<NodePilotDbContext>();
        await SystemHealthWriter.BeatAsync(db, "NotificationDispatcher",
            expectedIntervalSeconds: (int)_interval.TotalSeconds, status: status, ct: ct);
    }
}
