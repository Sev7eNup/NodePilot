using System.Security.Cryptography;
using System.Text;
using NodePilot.Core.Models;

namespace NodePilot.Data;

/// <summary>
/// Database-backed, cluster-wide replay guard for authenticated webhook deliveries.
/// Reuses the existing idempotency-key table so all API nodes contend on the same unique
/// index and the existing leader-only cleanup service removes expired claims.
/// </summary>
public sealed class WebhookReplayStore
{
    private const string KeyPrefix = "webhook-replay:v1:";
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(15);

    private readonly NodePilotDbContext _db;

    public WebhookReplayStore(NodePilotDbContext db)
    {
        _db = db;
    }

    /// <summary>
    /// Adds the claim for an opaque, key-derived delivery token to the context without saving.
    /// The caller saves it together with the dispatch request, so both exist or neither does. A
    /// delivery that was already claimed fails that save with a unique constraint violation.
    /// </summary>
    public void AddClaim(Guid workflowId, string claimToken, DateTime nowUtc)
        => _db.IdempotencyKeys.Add(new IdempotencyKey
        {
            Id = Guid.NewGuid(),
            Key = BuildStorageKey(claimToken),
            WorkflowId = workflowId,
            // Replay claims do not represent an execution. Guid.Empty also prevents the
            // dispatch maintenance-window cleanup from mistaking them for trigger response
            // cache entries, which carry a real execution ID.
            ExecutionId = Guid.Empty,
            FirstSeenAt = nowUtc,
            // Five minutes of allowed clock skew means a future-dated request can remain
            // cryptographically fresh for almost ten minutes. Fifteen minutes keeps the
            // unique claim alive beyond that entire window, with cleanup margin.
            ExpiresAt = nowUtc.Add(Retention),
        });

    /// <summary>
    /// Derives an opaque claim token from the webhook key and delivery ID. Keying this digest
    /// prevents a holder of the unrelated external-trigger API key from pre-claiming the
    /// reserved idempotency-table namespace to deny a webhook delivery.
    /// </summary>
    public static string CreateClaimToken(ReadOnlySpan<byte> webhookKey, string deliveryId)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, webhookKey);
        hmac.AppendData("NodePilot.WebhookReplay.v1\0"u8);
        hmac.AppendData(Encoding.UTF8.GetBytes(deliveryId));
        return Convert.ToHexString(hmac.GetHashAndReset());
    }

    internal static string BuildStorageKey(string claimToken) => KeyPrefix + claimToken;
}
