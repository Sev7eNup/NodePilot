using System.Text.Json;
using Microsoft.Extensions.Configuration;
using NodePilot.Core.Interfaces;
using NodePilot.Engine.PowerShell;
using NodePilot.Engine.Security;

namespace NodePilot.Engine.Activities;

/// <summary>
/// Polls a condition until it is met or a timeout elapses — equivalent to the SCOrch
/// "Monitor" pattern. Hybrid execution (like <see cref="RunScriptActivity"/>): without a
/// target machine, or with a loopback host and no credential, polling runs locally in the
/// API process; with a real target machine a WinRM session opens for each poll. Inherits
/// <see cref="BaseRemoteActivity"/> for machine/credential resolution and the localhost
/// bypass, but overrides <see cref="ExecuteAsync"/> directly because BuildScript only
/// models a single one-shot run.
///
/// <para>
/// <c>conditionType</c> chooses between free-form script mode and four typed sub-modes,
/// for cases where a dynamic value cannot be plugged into the <c>script</c> field:
/// <list type="bullet">
///   <item><c>script</c> (default) — any PowerShell expression in the <c>script</c> field,
///     boolean-cast. <c>{{...}}</c> templates are forbidden in this field (injection
///     protection).</item>
///   <item><c>pathExists</c> — <c>path</c> (string). Resolves to <c>Test-Path</c>.</item>
///   <item><c>serviceRunning</c> — <c>serviceName</c> (string). Checks
///     <c>(Get-Service).Status -eq 'Running'</c>.</item>
///   <item><c>portOpen</c> — <c>host</c> (string) + <c>port</c> (int). Checks a bounded
///     <c>TcpClient</c> connect.</item>
///   <item><c>httpOk</c> — <c>url</c> (string). Checks for an HTTP 2xx via
///     <c>Invoke-WebRequest</c>.</item>
/// </list>
/// Sub-mode fields may contain <c>{{step.param.x}}</c> templates — the engine's resolver
/// substitutes those before the PowerShell expression is assembled. Values pass through
/// <see cref="PowerShellQuoter.Literal"/> as a single-quoted PowerShell literal in the
/// test call, so they are injection-safe.
/// </para>
///
/// Config:
///   conditionType     string, optional — see above (default "script")
///   script            string, required iff conditionType=script — PowerShell boolean expression
///   engine            string, optional, conditionType=script only — auto (default) | powershell |
///                     pwsh | runspace, as on runScript; ignored remotely
///   path              string, required iff conditionType=pathExists — same path policy as the
///                     file activities (PathGuard plus the target-side check)
///   serviceName       string, required iff conditionType=serviceRunning
///   host              string, required iff conditionType=portOpen
///   port              int,    required iff conditionType=portOpen — 1..65535
///   url               string, required iff conditionType=httpOk
///   intervalSeconds   int, default 5    — gap between two polls (minimum 1)
///   timeoutSeconds    int, default 300  — overall time budget; Success=false once exceeded
/// </summary>
public class WaitForConditionActivity : BaseRemoteActivity
{
    public override string ActivityType => "waitForCondition";
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    public WaitForConditionActivity(
        IRemoteSessionFactory sessionFactory,
        ICredentialStore credentialStore,
        NodePilot.Data.NodePilotDbContext db,
        PowerShellEngineFactory engineFactory,
        IConfiguration configuration)
        : base(sessionFactory, credentialStore, db, engineFactory, configuration) { }

    public override async Task<ActivityResult> ExecuteAsync(
        StepExecutionContext context, JsonElement config, CancellationToken ct)
    {
        string conditionExpression;
        string pathGuard;
        try
        {
            conditionExpression = BuildConditionExpression(config);
            ValidateNetworkTarget(config);
            pathGuard = BuildPathGuard(config);
        }
        catch (InvalidOperationException ex)
        {
            // Validation errors produce a clean Failed result instead of an exception,
            // so the step shows up as Failed (not Error) in the timeline.
            return new ActivityResult { Success = false, ErrorOutput = ex.Message };
        }

        // "Missing or <= 0 means the default", the convention every other activity follows via
        // GetOptionalPositiveInt. The shared Timeout field writes a literal 0 for an emptied input
        // and labels it "no timeout", and Math.Max(1, 0) turned that into a ONE-second deadline —
        // a single probe, then a failed step on every run.
        var interval = config.GetOptionalPositiveInt("intervalSeconds") ?? 5;
        var timeout = config.GetOptionalPositiveInt("timeoutSeconds") ?? 300;

        // Wrapper that casts the expression to a boolean and writes it out behind a marker.
        // The script may also produce diagnostic output on the side; that output is carried
        // along as a `lastResult` hint in the timeout error message.
        var wrapped = $@"
{pathGuard}
$__npResult = $null
try {{
    $__npResult = [bool]({conditionExpression})
}} catch {{
    Write-Error $_.Exception.Message
    $__npResult = $false
}}
Write-Output ('###NODEPILOT_COND:' + $__npResult + '###')";

        // Hybrid resolution (shared with RunScript): no target machine -> local; a machine with a
        // loopback host and no credential -> local; otherwise remote via WinRM.
        var runTarget = await ActivityTargetResolver.ResolveAsync(context, _db, _credentialStore, ct);
        // A "script" condition is user code and runs like a local runScript; the typed probes
        // are NodePilot's own expressions and stay in the in-process pool.
        var isUserScript = string.Equals(
            (config.GetStringOrNull("conditionType") ?? "script").Trim(), "script", StringComparison.OrdinalIgnoreCase);
        var engineType = config.GetString("engine", "auto");
        var deadline = Clock.GetUtcNow().AddSeconds(timeout);
        int attempts = 0;
        string? lastOutput = null;
        string? lastError = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // A fresh session per poll instead of one held for the whole wait: WinRM servers cap
        // shells per user (default MaxShellsPerUser = 30, often lowered via GPO). Holding a
        // session for the whole wait (up to 300s) would occupy a shell slot the whole time —
        // several parallel waitForCondition steps against the same host would exhaust that
        // quota and block every other step targeting that host. The connection pool reuses
        // sessions between polls (idle TTL 120s), so the authentication cost is normally
        // paid only on the first poll.
        while (!ct.IsCancellationRequested && Clock.GetUtcNow() < deadline)
        {
            attempts++;
            RemoteExecutionResult result;
            var checkTimedOut = false;
            // A check never runs past the step's own deadline.
            var checkSeconds = (int)Math.Clamp(
                Math.Ceiling((deadline - Clock.GetUtcNow()).TotalSeconds), 1, Math.Max(5, interval * 2));
            if (runTarget.RunsLocally)
            {
                IPowerShellExecutionEngine localEngine;
                try
                {
                    localEngine = isUserScript
                        ? _engineFactory.GetEngine(engineType)
                        : _engineFactory.GetBuiltInEngine();
                }
                catch (InvalidOperationException ex)
                {
                    // e.g. engine "pwsh" without PowerShell 7 installed.
                    return new ActivityResult { Success = false, ErrorOutput = ex.Message };
                }
                // The wait for a script process before the first check is not part of this step's
                // timeout, as for a script step. A later check waits only as long as the timeout
                // allows.
                TimeSpan? processWait = null;
                if (attempts > 1)
                {
                    var left = deadline - Clock.GetUtcNow();
                    processWait = left > TimeSpan.Zero ? left : TimeSpan.Zero;
                }
                PowerShellExecutionResult psRes;
                try
                {
                    psRes = await localEngine.ExecuteAsync(new PowerShellExecutionRequest
                    {
                        ScriptText = wrapped,
                        Timeout = TimeSpan.FromSeconds(checkSeconds),
                        ProcessWaitTimeout = processWait,
                    }, ct);
                }
                catch (ScriptProcessWaitTimeoutException ex)
                {
                    attempts--;
                    lastError = ex.Message;
                    break;
                }
                if (attempts == 1) deadline += psRes.ProcessWait;
                checkTimedOut = psRes.TimedOut;
                result = new RemoteExecutionResult
                {
                    Success = psRes.Success,
                    Output = psRes.Output,
                    ErrorOutput = psRes.Error,
                    Duration = psRes.Duration,
                };
            }
            else
            {
                await using var session = await _sessionFactory.CreateSessionAsync(runTarget.Machine, runTarget.Credential, ct);
                result = await session.ExecuteScriptAsync(wrapped, checkSeconds, ct);
            }
            lastOutput = result.Output;
            lastError = string.IsNullOrWhiteSpace(result.ErrorOutput) ? lastError : result.ErrorOutput;

            // Locally, a missing marker with an error means the condition cannot run at all
            // (parse error, missing engine), so waiting longer changes nothing. A check that ran
            // out of its own time is different: the machine was busy, so the loop polls again.
            // Remotely the same shape can be a passing connection problem, so it keeps polling too.
            if (runTarget.RunsLocally && !checkTimedOut && !HasConditionMarker(result.Output) && !string.IsNullOrWhiteSpace(result.ErrorOutput))
            {
                sw.Stop();
                return new ActivityResult
                {
                    Success = false,
                    ErrorOutput = $"The condition could not be evaluated: {Trim(result.ErrorOutput)}",
                    Duration = sw.Elapsed,
                    OutputParameters = new Dictionary<string, string>
                    {
                        ["attempts"] = attempts.ToString(),
                        ["elapsedSeconds"] = sw.Elapsed.TotalSeconds.ToString("F1"),
                        ["lastResult"] = "false",
                    },
                };
            }

            if (ExtractBoolean(result.Output))
            {
                // A result that arrives after the deadline does not count as success.
                if (Clock.GetUtcNow() > deadline)
                {
                    lastError = "The condition was met only after the timeout had passed.";
                    break;
                }

                sw.Stop();
                return new ActivityResult
                {
                    Success = true,
                    Output = $"Condition met after {attempts} attempt(s) in {sw.Elapsed.TotalSeconds:F1}s",
                    Duration = sw.Elapsed,
                    OutputParameters = new Dictionary<string, string>
                    {
                        ["attempts"] = attempts.ToString(),
                        ["elapsedSeconds"] = sw.Elapsed.TotalSeconds.ToString("F1"),
                        ["lastResult"] = "true",
                    },
                };
            }

            var remaining = deadline - Clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero) break;
            var sleep = TimeSpan.FromSeconds(interval);
            if (sleep > remaining) sleep = remaining;
            await Task.Delay(sleep, ct);
        }

        ct.ThrowIfCancellationRequested();
        sw.Stop();
        var lastTrimmed = Trim(lastOutput);
        var errorPart = lastError is null ? "" : $" Last error: {Trim(lastError)}";
        // Names the probe target and where it ran. Every failure mode of the typed sub-modes —
        // closed port, wrong host, a name that does not resolve — collapses into the same
        // opaque `###NODEPILOT_COND:False###`, and "localhost" means the remote machine's
        // loopback on the WinRM path. Without this, a probe pointed at the wrong port is
        // indistinguishable from a broken product.
        var probeContext = DescribeProbeTarget(config) is { } target
            ? $" probing {target} [{(runTarget.RunsLocally ? "local" : runTarget.Machine.Hostname)}]"
            : "";
        return new ActivityResult
        {
            Success = false,
            ErrorOutput = $"Timeout after {timeout}s ({attempts} attempts){probeContext}. Last script output: {lastTrimmed ?? "(none)"}{errorPart}",
            Duration = sw.Elapsed,
            OutputParameters = new Dictionary<string, string>
            {
                ["attempts"] = attempts.ToString(),
                ["elapsedSeconds"] = sw.Elapsed.TotalSeconds.ToString("F1"),
                ["lastResult"] = "false",
            },
        };
    }

    private const int MaxLastOutputChars = 2 * 1024;

    // Caps diagnostics at 2 KB so a chatty polling script does not pump hundreds of KB into
    // ErrorOutput, the SignalR stream and the support log.
    private static string? Trim(string? text)
    {
        var trimmed = text?.Trim();
        return trimmed is { Length: > MaxLastOutputChars } ? trimmed[..MaxLastOutputChars] + "…(truncated)" : trimmed;
    }

    /// <summary>
    /// Human-readable target of a typed sub-mode for the timeout message. Returns null for
    /// <c>script</c>, whose expression is already the diagnostic and may contain secrets that
    /// the wrapper's own output redaction handles but this string would bypass.
    /// </summary>
    private static string? DescribeProbeTarget(JsonElement config)
    {
        var conditionType = (config.GetStringOrNull("conditionType") ?? "script").Trim().ToLowerInvariant();
        return conditionType switch
        {
            "portopen" => config.TryGetIntOrNumericString("port", out var port)
                ? $"{config.GetStringOrNull("host")}:{port}"
                : config.GetStringOrNull("host"),
            "httpok" => config.GetStringOrNull("url"),
            "pathexists" => config.GetStringOrNull("path"),
            "servicerunning" => config.GetStringOrNull("serviceName"),
            _ => null,
        };
    }

    private void ValidateNetworkTarget(JsonElement config)
    {
        var conditionType = (config.GetStringOrNull("conditionType") ?? "script").Trim().ToLowerInvariant();
        if (conditionType == "portopen")
        {
            var host = config.GetStringOrNull("host")!; // presence is validated by the builder first
            NetworkGuard.RequireExplicitlyAllowlistedHost(_configuration, host, "WaitForCondition portOpen");
            return;
        }

        if (conditionType == "httpok")
        {
            var url = config.GetStringOrNull("url")!; // presence is validated by the builder first
            // Probe policy only — NOT NetworkGuard.ValidateUrl. That is the restApi SSRF guard;
            // running httpOk through it made WaitForCondition:AllowedHosts inert for exactly the
            // loopback/RFC1918 targets it ships enabled for. See NetworkGuard.ValidateProbeUrl.
            NetworkGuard.ValidateProbeUrl(_configuration, url, "WaitForCondition httpOk");
        }
    }

    /// <summary>
    /// pathExists follows the path policy of the file activities: <see cref="PathGuard"/> on the
    /// NodePilot host before anything runs, then the target-side check on the machine that runs
    /// Test-Path. The returned script sits outside the condition's try/catch, so a rejected path
    /// ends the check with an error instead of reaching Test-Path. Empty for other condition types.
    /// </summary>
    private string BuildPathGuard(JsonElement config)
    {
        var conditionType = (config.GetStringOrNull("conditionType") ?? "script").Trim().ToLowerInvariant();
        if (conditionType != "pathexists") return string.Empty;

        var path = config.GetStringOrNull("path")!; // presence is validated by the builder first
        PathGuard.Validate(_configuration, path);
        return $"$__npPath = {PowerShellQuoter.Literal(path)}{Environment.NewLine}"
            + TargetPathGuardScript.Build(_configuration, ("$__npPath", "path"));
    }

    // BuildScript is never called; ExecuteAsync is overridden directly instead. The abstract
    // member still needs an implementation, but this code path should never be reached.
    protected override string BuildScript(JsonElement config, StepExecutionContext context)
        => throw new NotSupportedException("WaitForConditionActivity overrides ExecuteAsync and does not use BuildScript.");

    private static bool HasConditionMarker(string? output)
        => output?.Contains("###NODEPILOT_COND:", StringComparison.Ordinal) == true;

    private static bool ExtractBoolean(string? output)
    {
        if (string.IsNullOrEmpty(output)) return false;
        var idx = output.LastIndexOf("###NODEPILOT_COND:", StringComparison.Ordinal);
        if (idx < 0) return false;
        var end = output.IndexOf("###", idx + 18, StringComparison.Ordinal);
        if (end < 0) return false;
        var raw = output.Substring(idx + 18, end - (idx + 18)).Trim();
        return string.Equals(raw, "True", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Builds the PowerShell boolean expression that gets <c>[bool]</c>-cast inside the
    /// polling wrapper. Routes by <c>conditionType</c>:
    /// <list type="bullet">
    ///   <item><c>script</c> — raw expression from <c>script</c> field. <c>{{...}}</c>
    ///     residue is rejected, since it would land unquoted inside the cast.</item>
    ///   <item><c>pathExists</c>, <c>serviceRunning</c>, <c>portOpen</c>, <c>httpOk</c> —
    ///     dedicated typed builders. Each accepts dynamic values, already resolved by the
    ///     engine, and runs them through <see cref="PowerShellQuoter.Literal"/> so the value
    ///     lands as a single-quoted PS literal, immune to injection even when the upstream
    ///     output contains apostrophes or shell metacharacters.</item>
    /// </list>
    /// </summary>
    internal static string BuildConditionExpression(JsonElement config)
    {
        var rawType = config.GetStringOrNull("conditionType");
        var conditionType = string.IsNullOrWhiteSpace(rawType) ? "script" : rawType.Trim().ToLowerInvariant();

        return conditionType switch
        {
            "script" => BuildFreeFormScript(config),
            "pathexists" => BuildPathExistsScript(config),
            "servicerunning" => BuildServiceRunningScript(config),
            "portopen" => BuildPortOpenScript(config),
            "httpok" => BuildHttpOkScript(config),
            _ => throw new InvalidOperationException(
                $"WaitForCondition: unknown conditionType '{rawType}' " +
                "(expected 'script', 'pathExists', 'serviceRunning', 'portOpen', or 'httpOk')."),
        };
    }

    private static string BuildFreeFormScript(JsonElement config)
    {
        var script = config.GetStringOrNull("script");
        if (string.IsNullOrWhiteSpace(script))
            throw new InvalidOperationException(
                "WaitForCondition: 'script' is required when conditionType='script' (or unset).");

        // The engine deliberately keeps `script` out of the template-resolution pass (see
        // StepRunner.FieldsNotToResolve). A residual {{...}} placeholder means a workflow
        // author tried to template a value into the PS expression, which would land
        // unquoted inside a `[bool](...)` cast and let an upstream output close the cast
        // and inject arbitrary PS. Fail closed and point the author at the typed sub-modes
        // (pathExists / serviceRunning / portOpen / httpOk) for dynamic values — those
        // accept {{...}} safely because the script is built with PS-quoted literals.
        if (script.Contains("{{", StringComparison.Ordinal) && script.Contains("}}", StringComparison.Ordinal))
            throw new InvalidOperationException(
                "WaitForCondition: 'script' must not contain {{...}} templates. "
                + "The script body is embedded raw into a PowerShell [bool] cast — template values "
                + "would break out of the cast and become an injection vector. "
                + "Use conditionType='pathExists'/'serviceRunning'/'portOpen'/'httpOk' for dynamic "
                + "values, or assemble the full condition in an upstream runScript step.");

        return script;
    }

    private static string BuildPathExistsScript(JsonElement config)
    {
        var path = config.GetStringOrNull("path");
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException(
                "WaitForCondition: 'path' is required when conditionType='pathExists'.");
        // Test-Path returns $true for both files and directories. -LiteralPath so wildcards
        // in upstream-supplied paths don't get glob-expanded behind the author's back.
        return $"Test-Path -LiteralPath {PowerShellQuoter.Literal(path)}";
    }

    private static string BuildServiceRunningScript(JsonElement config)
    {
        var name = config.GetStringOrNull("serviceName");
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidOperationException(
                "WaitForCondition: 'serviceName' is required when conditionType='serviceRunning'.");
        // Wrapped in try/catch via the outer wrapper, so a missing service raises an error
        // -> caught -> $__npResult=$false -> poll continues.
        return $"((Get-Service -Name {PowerShellQuoter.Literal(name)} -ErrorAction Stop).Status -eq 'Running')";
    }

    private static string BuildPortOpenScript(JsonElement config)
    {
        var host = config.GetStringOrNull("host");
        if (string.IsNullOrWhiteSpace(host))
            throw new InvalidOperationException(
                "WaitForCondition: 'host' is required when conditionType='portOpen'.");
        // Numeric-string tolerant: a templated port ({{manual.probePort}}) arrives quoted
        // because the resolver substitutes inside the raw config JSON. See
        // TryGetIntOrNumericString.
        if (!config.TryGetIntOrNumericString("port", out var port))
            throw new InvalidOperationException(
                "WaitForCondition: 'port' (integer) is required when conditionType='portOpen'.");
        if (port < 1 || port > 65535)
            throw new InvalidOperationException(
                $"WaitForCondition: 'port' must be 1..65535, got {port}.");
        // Direct TcpClient connect with a 1.5s timeout — Test-NetConnection's internal
        // probes can exceed intervalSeconds=1, causing polls to never complete a single
        // attempt before the outer timeout. The script returns $true if the TCP handshake
        // succeeded within 1.5s, $false otherwise (no exceptions leak out).
        return $"(& {{ $__c = New-Object System.Net.Sockets.TcpClient; try {{ $__t = $__c.ConnectAsync({PowerShellQuoter.Literal(host)}, {port}); $__ok = $__t.Wait(1500); if ($__ok -and $__c.Connected) {{ $true }} else {{ $false }} }} catch {{ $false }} finally {{ $__c.Close() }} }})";
    }

    private static string BuildHttpOkScript(JsonElement config)
    {
        var url = config.GetStringOrNull("url");
        if (string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException(
                "WaitForCondition: 'url' is required when conditionType='httpOk'.");
        // PowerShell `try { ... } catch { ... }` is a STATEMENT — it cannot live inside an
        // expression context like `[bool](...)`. The fix is to wrap in `& { ... }`: the
        // call operator invoking a script block IS an expression, and the script block's
        // last-evaluated value (the bool from try OR the $false from catch) becomes the
        // call's output. Status-code lower bound 200 + upper bound 300 covers 2xx OK.
        return $"(& {{ try {{ $__r = Invoke-WebRequest -Uri {PowerShellQuoter.Literal(url)} -UseBasicParsing -MaximumRedirection 0 -TimeoutSec 5 -ErrorAction Stop; ($__r.StatusCode -ge 200 -and $__r.StatusCode -lt 300) }} catch {{ $false }} }})";
    }
}
