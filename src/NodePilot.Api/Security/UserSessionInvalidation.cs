using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NodePilot.Core.Enums;
using NodePilot.Core.Interfaces;
using NodePilot.Core.Models;
using NodePilot.Data;

namespace NodePilot.Api.Security;

internal static class UserSessionInvalidation
{
    internal static string UserStateCacheKey(Guid userId) => "tv:user-state:" + userId;

    internal static void BumpSecurityStamp(User user)
    {
        user.SecurityStamp++;
    }

    internal static void InvalidateUserStateCache(IMemoryCache cache, Guid userId)
    {
        cache.Remove(UserStateCacheKey(userId));
    }

    /// <summary>
    /// True when an account change takes access away: the account stops being usable
    /// (deactivated or tombstoned) or its role is lowered.
    /// </summary>
    internal static bool ReducesAuthorization(
        UserRole roleBefore, bool usableBefore, UserRole roleAfter, bool usableAfter)
        => (usableBefore && !usableAfter) || roleAfter < roleBefore;

    /// <summary>
    /// Revokes the user's open sessions and durably cancels the work they started, inside the
    /// caller's transaction. Signal the returned executions with
    /// <see cref="SignalCommittedCancellationsAsync"/> only after that transaction committed.
    /// </summary>
    internal static async Task<IReadOnlyList<Guid>> RevokeSessionsAndCancelExecutionsAsync(
        NodePilotDbContext db,
        Guid userId,
        string reason,
        CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var sessions = await db.AuthSessions
            .Where(session => session.UserId == userId && session.RevokedAt == null)
            .ToListAsync(ct);
        foreach (var session in sessions)
            session.RevokedAt = now;

        return await ExternalExecutionCancellation.CancelAsync(
            db,
            [userId],
            now,
            reason,
            "Execution cancelled because its effective principal was offboarded.",
            ct);
    }

    /// <summary>
    /// Stops committed cancellations in the local engine. Bounded to five seconds because the
    /// execution rows are already terminal and the caller's response must not hang on it.
    /// </summary>
    internal static async Task SignalCommittedCancellationsAsync(
        IWorkflowEngine? engine,
        IReadOnlyCollection<Guid> executionIds,
        string reason,
        ILogger? logger)
    {
        if (engine is null || executionIds.Count == 0) return;
        using var signalTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await ExternalExecutionCancellation.SignalAfterCommitAsync(
                engine, executionIds, reason, signalTimeout.Token, logger);
        }
        catch (OperationCanceledException) when (signalTimeout.IsCancellationRequested)
        {
            logger?.LogError(
                "Post-commit execution cancellation signal timed out for {Count} execution(s)",
                executionIds.Count);
        }
    }
}
