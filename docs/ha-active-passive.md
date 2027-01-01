# Active/passive HA for NodePilot

As of 2026-09-15. The setup for two NodePilot nodes behind a load balancer with automatic failover
(RTO ~40–60 s).

## When do you need this?

- **A customer requires "a standby takes over on a server crash" as a compliance point.**
- Planned maintenance (Windows Update, a .NET patch) should be possible without a service interruption.
- Single node at 99.9 % is not enough for you (8 h of downtime per year).

If **none of that applies**, leave it alone. Single node is simpler to operate and your SLA is
probably good enough.

## What you get — and what you do not

| Feature | A/P | Not included |
|---|---|---|
| A trigger singleton guarantee across two nodes | ✓ | — |
| Automatic failover on a node crash, RTO 40–60 s | ✓ | — |
| Automatic failover on database loss at the leader | ✓ | — |
| Crash-recoverable webhooks (a pending row + a reaper) | ✓ | — |
| Sessions survive a failover (the same `Jwt:Key`+`Issuer`+`Audience`) | ✓ | — |
| Workflows continue running through a failover | ✗ | They are marked `Cancelled`; the operator clicks retry |
| Horizontal load scaling (two nodes working in parallel) | ✗ | That would be active/active — its own stage, a separate plan |
| Database HA itself | ✗ | AlwaysOn AG / Patroni / cloud-managed RDS — the operator's responsibility |
| File-watcher events during the failover window | ✗ | They are process-local and are lost — if you need an atomic guarantee, use a webhook trigger |

## Architecture

```
                     [HAProxy / NLB]   probe: GET /healthz/leader → 200
                            │
            ┌───────────────┼───────────────┐
            ▼                               ▼
     ┌──────────────┐                ┌──────────────┐
     │ nodepilot-a  │                │ nodepilot-b  │
     │ Leader       │                │ Follower     │
     │ Lease: HELD  │                │ Lease: idle  │
     │ Triggers: ON │                │ Triggers: -  │
     │ /leader→200  │                │ /leader→503  │
     └──────┬───────┘                └──────┬───────┘
            │       DB lease (atomic UPDATE WHERE)
            └───────────────┬───────────────┘
                            ▼
              Shared SQL Server / PostgreSQL
              (the HA layer is separate: AlwaysOn AG / Patroni / RDS)
              Table ClusterLeaders
```

**The failover sequence** (after leader A crashes):
1. A's `ClusterLeaderService` can no longer renew its lease (the database is unreachable, or the process is dead).
2. B's `ClusterLeaderService` runs every 10 s and sees `ExpiresAt < db_now` → an atomic `UPDATE … WHERE Resource='primary' AND ExpiresAt < db_now`.
3. B increments `LeaseEpoch` (+1) and is the new leader. The `OnLeadershipAcquired` event fires.
4. B's `TriggerOrchestrator` starts all trigger sources (Quartz, file watcher, etc.) and takes over its health heartbeat, which only the leader writes.
5. B's `ClusterFailoverRecoveryHost` cancels foreign `Running`/`Paused` executions and orphaned `Pending` executions without a dispatch-outbox entry, with audit entries. The same applies to its own `Running`/`Paused` rows that no run in the current process executes, which is the case when a node regains leadership after a service restart. Durable `Pending` requests with an outbox entry are retained, assigned to B and have their dispatch leases released so the worker can start them.
6. B's `/healthz/leader` answers **200** with the new `leaseEpoch`.
7. The load balancer notices on the next 5-second probe and routes traffic to B.

Engine terminal states are written by database compare-and-set out of `Running`/`Paused` only. In HA
mode the same `UPDATE` additionally checks `OwnerNodeId`, `LeaseEpoch` and that the `ClusterLeaders`
lease has not expired. An old leader resuming after a GC pause can therefore neither overwrite a
`Cancelled` already set by SSO offboarding nor commit `Succeeded`/`Failed` after an epoch change.

**Expected RTO: 40–60 s** (a 30 s TTL + a 10 s renew interval + a 5 s load-balancer probe).

### Recovery does not hold the lease for the whole backlog

Recovery reads at most 100 candidate execution IDs before locking the lease row. Each batch checks
owner, epoch and expiry again, then commits execution/step changes, reservation cleanup and audit
entries together. It releases the lease lock between batches; log forwarding runs after commit.
The default two-second batch budget stays below the lease-query timeout. A timed-out batch rolls
back and shrinks. If even one execution cannot complete within budget, the sweep resumes after
five seconds while the same epoch is still owned. Leadership loss cancels the recovery task.

Committed batches remain complete across retries. An uncertain commit is verified before replay;
recovery must not emit duplicate audit entries or report completion before durable progress is known.
Traffic takeover and backlog cleanup are separate: the RTO estimate above is not a promise that
every orphan has been cleaned up within that period.

## Prerequisites

- 2× Windows Server 2022 — with an identical `dotnet --version`. (NodePilot is `net10.0-windows`/Windows-only — WinRM + gMSA Kerberos; a Linux node is not possible.)
- An external SQL Server 2022 or Postgres 16+ — with its own HA layer
  (AlwaysOn AG / Patroni / Aurora). That **has to** exist before NodePilot; A/P only solves the
  application-layer problem, not the database-layer problem.
- A load balancer with an HTTP health probe (HAProxy, NLB, F5, AWS ALB, …).
- One shared FQDN (a VIP) pointing at the load balancer.
- An identical gMSA service account on both nodes (for WinRM Kerberos).
- An AES-GCM secret master key generated (and shared across both nodes) — DPAPI is not permitted in a cluster (see the section below).

## Configuration

```jsonc
// appsettings.Production.json — on node A
{
  "Cluster": {
    "Enabled": true,
    "NodeId": "nodepilot-a",          // node B: "nodepilot-b"
    "LeaseTtlSeconds": 30,
    "LeaseRenewSeconds": 10,
    "LeaseDbTimeoutSeconds": 3
  },
  "Jwt": {
    "Key": "<base64-32-bytes-shared>", // MANDATORY — an auto-generated jwt-secret.key would diverge
    "Issuer": "NodePilot-Prod",        // MANDATORY — both nodes have to set the same string
    "Audience": "NodePilot-Prod"       // MANDATORY — likewise
  },
  "Database": { "Provider": "sqlserver" },
  "ConnectionStrings": {
    "DefaultConnection": "Server=sql-cluster.example.com;Database=NodePilot;Trusted_Connection=True;Encrypt=Strict;TrustServerCertificate=False"
  },
  "Secrets": {
    "Provider": "AesGcm",                 // MANDATORY in a cluster — DPAPI is rejected at boot
    "MasterKeyFile": "C:\\ProgramData\\NodePilot\\secrets\\aesgcm-masterkey.txt" // identical on both nodes (or deliver the key through the Secrets__MasterKey env var)
  }
}
```

**Boot validation:** with `Cluster:Enabled=true`, the service fails to start if `Jwt:Key`,
`Jwt:Issuer` or `Jwt:Audience` are missing or empty — **and** if `Secrets:Provider` is `Dpapi` (or
absent): DPAPI ciphertexts are host-bound, a standby could not decrypt them after a failover, so
`SecretProtectorBootstrapFactory` enforces `Secrets:Provider=AesGcm` with `Secrets:MasterKeyFile` or
`Secrets:MasterKey` here. With OIDC sign-in enabled, a cluster also needs a shared data-protection
key ring: `DataProtection:KeyRingPath` (the same path for every node), `DataProtection:CertificateThumbprint`
and `DataProtection:SharedKeyRing=true`, otherwise a callback that lands on the other node cannot read
the correlation and nonce cookies. A clear error message names the missing or incompatible key.

## Configuration options in detail

| Key | Default | Effect |
|---|---|---|
| `Cluster:Enabled` | `false` | The master switch. False = single node (a no-op state provider). |
| `Cluster:NodeId` | `Environment.MachineName` | Identification for the lease, audit and recovery. Mandatory with container hashes. |
| `Cluster:LeaseTtlSeconds` | `30` | How long a lease stays valid. Lower = faster failover, but more sensitive to database hiccups. |
| `Cluster:LeaseRenewSeconds` | `10` | The renew interval. It should be ≤ TTL/3. |
| `Cluster:LeaseDbTimeoutSeconds` | `3` | The command timeout for lease queries. Kept low so that a hanging database renew does not block the background service. |
| `Jwt:Key` | (auto-generated) | **Mandatory in a cluster.** Base64-encoded, ≥32 bytes. |
| `Jwt:Issuer` | `"NodePilot"` | **Mandatory in a cluster.** Both nodes have to set the same string. |
| `Jwt:Audience` | `"NodePilot"` | **Mandatory in a cluster.** Likewise. |

## Secret encryption in a cluster

DPAPI `LocalMachine` is **machine-bound**. Node B cannot decrypt a credential encrypted by node A.
That affects both `Credentials` and **secret global variables** (both run through the same active
`ISecretProtector`).

That is why **the code enforces AES-GCM in a cluster**: `SecretProtectorBootstrapFactory` rejects
`Cluster:Enabled=true` + `Secrets:Provider=Dpapi` (or a missing `Secrets:Provider`, which defaults to
`Dpapi`) at boot. There is only one supported route in a cluster:

- **AES-GCM with a shared master key** (`Secrets:Provider=AesGcm`, 32 base64-encoded bytes,
  **identical on both nodes**, delivered through `Secrets:MasterKeyFile` (a file only the service
  account can read, checked first) or the `Secrets__MasterKey` environment variable). Both stores (credentials + secret globals) are then readable and writable on
  every node; no manual re-entry is needed. Key generation and the operator runbook:
  `docs/secrets-providers.md`.

Existing single-node instances with DPAPI-encrypted secrets have to be re-encrypted to AES-GCM once
before the cluster switch (`POST /api/secrets/reencrypt`, see `docs/secrets-providers.md`).

## Installation

Identical to single node, except:
1. Provide SQL Server / Postgres and enable the HA layer (AlwaysOn AG / Patroni).
2. Install node A via `Install-NodePilot.ps1`. Add the cluster block to `appsettings.Production.json`.
3. Generate `Jwt:Key` once with a CSPRNG (`$r=[Security.Cryptography.RandomNumberGenerator]::Create();$b=New-Object byte[] 32;try{$r.GetBytes($b);[Convert]::ToBase64String($b)}finally{$r.Dispose();[Array]::Clear($b,0,$b.Length)}`).
4. Install node B identically — the same `Jwt:Key`, a **different** `Cluster:NodeId`.
5. Configure the load balancer (HAProxy example below).
6. Smoke test: `curl http://nodepilot-a/healthz/leader` → 200, `curl http://nodepilot-b/healthz/leader` → 503 (or the other way round — whichever starts first becomes the leader).
7. Run `deploy/Test-Failover.ps1`.

The failover drill restores the original leader service in `finally`, including takeover
timeouts and probe failures. A failed restart is an error requiring manual recovery.
`-SkipServiceStop` leaves both stopping and restarting to the operator.

## HAProxy example

```haproxy
defaults
    mode http
    timeout connect 5s
    timeout client 60s
    timeout server 60s
    timeout http-keep-alive 60s
    option http-keep-alive

frontend nodepilot_frontend
    bind *:443 ssl crt /etc/ssl/nodepilot.pem alpn http/1.1
    http-request del-header Forwarded
    http-request del-header X-Forwarded-For
    http-request del-header X-Forwarded-Proto
    option forwardfor header X-Forwarded-For
    http-request set-header X-Forwarded-Proto https
    default_backend nodepilot_active

backend nodepilot_active
    # Negotiate needs a persistent backend connection that is never shared
    # with a different frontend session.
    http-reuse never
    balance source
    hash-type consistent
    option httpchk
    http-check send meth GET uri /healthz/leader hdr Host nodepilot.contoso.local
    http-check expect status 200
    default-server inter 5s fall 2 rise 1 ssl verify required ca-file /etc/haproxy/ca/nodepilot-backend-ca.pem alpn http/1.1
    server node-a 10.0.1.10:443 check sni str(nodepilot.contoso.local) check-sni nodepilot.contoso.local verifyhost nodepilot.contoso.local
    server node-b 10.0.1.11:443 check backup sni str(nodepilot.contoso.local) check-sni nodepilot.contoso.local verifyhost nodepilot.contoso.local
```

`backup` on node B ensures HAProxy only uses B when A loses the health check. Without `backup` the
two would be round-robined and the follower would receive regular requests that it rejects with 503
(legitimate, but unnecessary logging).

Before starting:

- Place the CA chain of the backend certificates as a PEM file readable only by HAProxy at
  `/etc/haproxy/ca/nodepilot-backend-ca.pem`. Both certificates have to contain the name configured
  with `sni`/`verifyhost` as a SAN; the same name has to be in NodePilot's `AllowedHosts`. The public
  service host name is the simplest choice for that. `verify none` is not permissible even on
  internal networks.
- Configure the direct HAProxy IP on both NodePilot nodes, for example with
  `Install-NodePilot.ps1 -KnownProxyIps '10.0.1.5'`. With a redundant HAProxy pair, give both
  transport IPs. An empty trust block ignores the headers safely, but means all clients share the
  same proxy-IP rate-limit bucket.
- Validate the rendered template with `haproxy -c -f /etc/haproxy/haproxy.cfg`. The bundled static
  repository check runs through `deploy/Test-DeploymentTemplates.ps1`.

The connection settings are not just performance tuning: behind a proxy, ASP.NET Core Negotiate needs
a persistent 1:1 connection. `http-keep-alive` preserves it and `http-reuse never` prevents reuse by
a different client session. The complete template is at `deploy/templates/haproxy.cfg.template`;
further Kerberos notes are in `docs/ldap-windows-sso.md`.

## Operator runbook

### Which node is active?

```bash
curl http://nodepilot-a/healthz/leader   # 200 = active, 503 = follower
curl http://nodepilot-b/healthz/leader
```

The body on 200:
```json
{ "status": "leader", "nodeId": "nodepilot-a", "leaseExpiresAt": "...", "leaseEpoch": 7, "lastRenewAt": "..." }
```

`leaseEpoch` increases by 1 on every failover — useful for seeing how often the cluster has flipped.
`leaseExpiresAt` and `lastRenewAt` are on the node's own clock: the lease itself is decided on the
database clock, and the node's leader check counts the TTL locally from just before that clock read,
so clock skew between a node and the database does not fence a leader that keeps renewing.

### A planned failover (for example for Windows Updates on A)

```powershell
# On node A:
Stop-Service NodePilot
# Watch on node B:
curl http://nodepilot-b/healthz/leader   # answers 200 within ~10 s
# Patch A and restart it:
Start-Service NodePilot
# A becomes a follower, B stays the leader until B itself is stopped.
```

### Manually failing back to A

```powershell
Stop-Service NodePilot       # on B
# B releases its lease on a graceful stop, so A acquires it on its next renew tick (~10 s).
# If that release fails, A takes over once B's lease expires (30 s TTL).
```

### Debugging "both nodes are followers"

Both nodes answer `503`? → the database is unreachable from both.
- Test `psql -h sql-cluster.example.com` from both nodes
- Check the database HA layer's status (the AlwaysOn dashboard, `pg_isready`, etc.)

### "The failover takes 5+ minutes"

- Check the load-balancer probe interval (it should be 5 s)
- `Cluster:LeaseTtlSeconds` is configured too high
- Database latency: if the lease UPDATE takes 30+ s, the database itself is the problem

### "Recovery is repeatedly deferred"

`Cluster recovery batch committed` reports completed batches. `Cluster recovery deferred` means
the remaining work will be retried; completed batches are preserved. Check database lock waits and
query latency when deferral persists. Keep the lease-query timeout short and investigate the blocking
work before changing the lease TTL. A row with a very large step history can need several attempts
even when leadership itself is healthy.

### "Sign-in fails with 401 after a failover"

→ `Jwt:Key`, `Jwt:Issuer` or `Jwt:Audience` diverge. Open both `appsettings.Production.json` files
and make sure all three keys are exactly identical. The pre-boot validator should have caught that —
if it did not, cluster mode is accidentally off on one node.

## Backup & restore

- **The database backup is primary.** Nothing node-local is authoritative — the whole point of A/P is
  that the application database is the source of truth.
- **Do not use** the `jwt-secret.key` file on disk in a cluster — `Jwt:Key` has to be in the configuration.
- `admin-setup.token` is one-off (it only applies to an initially empty database).
- In a disaster-recovery case (the database is gone entirely, a fresh restore), both nodes have to be
  stopped before the backup is restored.

## Deliberately accepted residual risks

1. **Running or paused executions caught mid-failover are cancelled.** There is no auto-retry;
   the operator clicks retry. Durable Pending dispatch requests survive and are taken over.
   A genuinely resumable engine would be several extra person-days (persisting step state mid-execution).
2. **File changes during an interruption are skipped.** Startup writes a fresh snapshot as the
   baseline, including lasting create/change/delete state; it does not replay the missed window.
   Use an external queue/journal when every event matters.
3. **Missed cron times are skipped.** `MisfireHandlingInstructionDoNothing` disables Quartz
   catch-up; NodePilot fast-forwards its durable cursor. Depending on schedule frequency and
   outage duration, multiple occurrences can be skipped.
4. **The database is a single point of failure.** Database HA is the operator's responsibility.
5. **No STONITH fencing.** A stale leader can still observe a source signal after a long GC pause,
   but the admission path checks the lease epoch immediately before the transactional dispatch.
   Duplicate observations converge on the unique event receipt.
6. **SignalR reconnect after a failover.** The browser SDK reconnects to the VIP automatically. The
   JWT stays valid (a shared `Jwt:Key`+`Issuer`+`Audience`).

## Cluster-mode verification checklist

- [ ] `dotnet build` succeeds on both nodes
- [ ] The database is reachable from both nodes (`psql … -c "SELECT 1"` / `sqlcmd … -Q "SELECT 1"`)
- [ ] `Jwt:Key`+`Issuer`+`Audience` are exactly identical in both `appsettings` files
- [ ] `Cluster:NodeId` differs between the nodes
- [ ] On the first start, one of the two answers `/healthz/leader` with 200 and the other with 503
- [ ] The load-balancer probe sees that within 5 s
- [ ] `Test-Failover.ps1` runs through successfully
- [ ] The audit entry `EXECUTION_RECOVERED_FAILOVER` appears after a simulated crash
