using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NodePilot.Core.Interfaces;
using NodePilot.Engine.PowerShell;

namespace NodePilot.Engine.Activities;

public abstract class BaseRemoteActivity : IActivityExecutor
{
    // Protected rather than private, so subclasses with special flows (e.g. the poll loop in
    // WaitForConditionActivity) can reuse the shared session/credential infrastructure without
    // going through the base class's standard ExecuteAsync path.
    protected readonly IRemoteSessionFactory _sessionFactory;
    protected readonly ICredentialStore _credentialStore;
    protected readonly NodePilot.Data.NodePilotDbContext _db;
    protected readonly PowerShellEngineFactory _engineFactory;
    protected readonly IConfiguration _configuration;

    public abstract string ActivityType { get; }

    protected BaseRemoteActivity(
        IRemoteSessionFactory sessionFactory,
        ICredentialStore credentialStore,
        NodePilot.Data.NodePilotDbContext db,
        PowerShellEngineFactory engineFactory,
        IConfiguration configuration)
    {
        _sessionFactory = sessionFactory;
        _credentialStore = credentialStore;
        _db = db;
        _engineFactory = engineFactory;
        _configuration = configuration;
    }

    public virtual async Task<ActivityResult> ExecuteAsync(StepExecutionContext context, JsonElement config, CancellationToken ct)
    {
        // Credential is optional. If none applies, WinRM uses the NodePilot process identity.
        var target = await ActivityTargetResolver.ResolveAsync(context, _db, _credentialStore, ct);
        if (target.Machine is not { } machine)
            return new ActivityResult { Success = false, ErrorOutput = "No target machine specified" };

        ValidateTarget(config, target);
        var script = BuildScript(config, context);
        var timeoutSeconds = TransportTimeoutSeconds(config);

        // Localhost bypass: WinRM with implicit credentials fails on localhost (error 0x8009030e).
        // When targeting localhost without explicit credentials, run the script directly via the
        // built-in engine (in-process pool): these scripts are NodePilot's own, not user code.
        //
        // Localhost execution is intentional: NodePilot also acts as a self-service
        // orchestrator for the host it runs on, so localhost targets must always work, even
        // though in-process PowerShell then runs as the service account and can read local
        // secrets. Do not add a guard here.
        //
        // Detection covers every loopback address and hostname form, including DNS names that
        // resolve to loopback and IPv6 zone-ids, so a creatively named machine cannot bypass
        // this check and run over real WinRM with the service-account Kerberos ticket instead.
        if (target.RunsLocally)
        {
            // Cluster-mode warning: a localhost step runs in-process on whichever node is
            // leader at fire time, so after failover it can land on a different host with a
            // different filesystem, env vars, or installed software. Emitted via the engine's
            // ActivitySource so it reaches OpenTelemetry without needing an ILogger reference
            // inside NodePilot.Core (which is zero-deps by convention, see CLAUDE.md).
            if (_configuration.GetValue<bool>("Cluster:Enabled"))
            {
                var nodeId = _configuration["Cluster:NodeId"] ?? Environment.MachineName;
                Activity.Current?.AddEvent(new ActivityEvent("cluster.localhost_step",
                    tags: new ActivityTagsCollection
                    {
                        ["nodepilot.cluster.node_id"] = nodeId,
                        ["nodepilot.warning"] = "Localhost step output may differ after failover."
                    }));
            }

            var localEngine = SelectLocalEngine(config);
            var psRequest = new PowerShellExecutionRequest
            {
                ScriptText = script,
                Timeout = PowerShellOperation.ToTimeSpan(timeoutSeconds),
            };
            var psResult = await localEngine.ExecuteAsync(psRequest, ct);
            // Both local engines wrap the script via PowerShellScriptWrapper, so stdout ends with
            // the ###NODEPILOT_*### marker block (exit code, params, error). The WinRM path has no
            // markers, so strip them here to keep the input identical for PostProcess
            // implementations that parse Output (e.g. serviceManagement status as JSON). The
            // wrapper's captured params are dropped for the same reason.
            var (cleanOutput, _, _) = PowerShellActivitySupport.ExtractMarkers(
                psResult.Output, context.StepId, NullLogger.Instance);
            return PostProcess(new ActivityResult
            {
                Success = psResult.Success,
                Output = cleanOutput,
                ErrorOutput = psResult.Error,
                Duration = psResult.Duration,
            }, config);
        }

        // Remote path via WinRM
        var sw = Stopwatch.StartNew();
        await using var session = await _sessionFactory.CreateSessionAsync(machine, target.Credential, ct);
        var result = await session.ExecuteScriptAsync(script, timeoutSeconds, ct);
        sw.Stop();

        return PostProcess(new ActivityResult
        {
            Success = result.Success,
            Output = result.Output,
            ErrorOutput = result.ErrorOutput,
            Duration = sw.Elapsed
        }, config);
    }

    protected abstract string BuildScript(JsonElement config, StepExecutionContext context);

    /// <summary>
    /// Hook that sees the resolved target before the script is built; throws to refuse the step.
    /// Default accepts every target.
    /// </summary>
    private protected virtual void ValidateTarget(JsonElement config, ActivityTarget target) { }

    /// <summary>
    /// Wall-clock budget for the whole script run, local or over WinRM. An activity whose script
    /// enforces its own timeout overrides this so the script can report that timeout itself.
    /// </summary>
    protected virtual int? TransportTimeoutSeconds(JsonElement config)
        => PowerShellOperation.TimeoutSecondsFromConfig(config);

    /// <summary>
    /// Engine for the localhost bypass: the in-process pool. An activity whose script needs a
    /// process of its own overrides this.
    /// </summary>
    protected virtual IPowerShellExecutionEngine SelectLocalEngine(JsonElement config)
        => _engineFactory.GetBuiltInEngine();

    /// <summary>
    /// Returns true when the given hostname points at the local machine. Covers IPv4/IPv6
    /// spellings (127.0.0.1, 127.0.0.01, 127.1, 2130706433, ::1, [::1], …), DNS names whose
    /// records resolve to a loopback address, and variants with trailing dots or whitespace.
    /// Failed DNS lookups return false: this avoids a network call on every step, and the
    /// WinRM path reports a clearer error if resolution fails there instead.
    /// </summary>
    internal static bool IsLoopbackHostname(string? hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname)) return false;
        var trimmed = NormalizeHostname(hostname);
        if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (IPAddress.TryParse(trimmed, out var direct))
            return IPAddress.IsLoopback(direct);

        // DNS fallback: if the name resolves to an all-loopback answer, treat it as localhost.
        // Wrapped in try/catch because DNS can fail for many reasons (offline host, unknown
        // name); a failure here falls back to the normal remote path instead of crashing the
        // step.
        try
        {
            var addresses = Dns.GetHostAddresses(trimmed);
            return addresses.Length > 0 && addresses.All(IPAddress.IsLoopback);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// True when the hostname names the NodePilot host itself, however it is addressed: a loopback
    /// form, the computer name or its DNS name, one of its own IP addresses, or a DNS name that
    /// resolves to one of them. A name that does not resolve counts as another host.
    /// </summary>
    internal static bool IsThisHost(string? hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname)) return false;
        var name = NormalizeHostname(hostname);
        if (string.Equals(name, "localhost", StringComparison.OrdinalIgnoreCase)) return true;

        var properties = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties();
        var ownNames = new[]
        {
            Environment.MachineName,
            properties.HostName,
            string.IsNullOrEmpty(properties.DomainName) ? null : properties.HostName + "." + properties.DomainName,
        };
        if (ownNames.Any(own => string.Equals(own, name, StringComparison.OrdinalIgnoreCase)))
            return true;

        var ownAddresses = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
            .Select(unicast => WithoutScope(unicast.Address))
            .ToHashSet();
        bool IsOwn(IPAddress address) => IPAddress.IsLoopback(address) || ownAddresses.Contains(WithoutScope(address));
        if (IPAddress.TryParse(name, out var literal))
            return IsOwn(literal);

        try
        {
            return Dns.GetHostAddresses(name).Any(IsOwn);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ArgumentException)
        {
            return false;
        }
    }

    // The zone id is stripped from a host name, so own addresses are compared without it too.
    private static IPAddress WithoutScope(IPAddress address) =>
        address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? new IPAddress(address.GetAddressBytes())
            : address;

    // Trailing dots and whitespace, and the bracketed and zone-id IPv6 forms ("[::1]", "::1%lo0").
    private static string NormalizeHostname(string hostname)
    {
        var trimmed = hostname.Trim().Trim('.');
        if (trimmed.StartsWith('[') && trimmed.EndsWith(']')) trimmed = trimmed[1..^1];
        var percent = trimmed.IndexOf('%');
        return percent >= 0 ? trimmed[..percent] : trimmed;
    }

    /// <summary>
    /// Optional hook for subclasses to transform the raw remote/local PowerShell result —
    /// e.g. parse structured markers from Output into <see cref="ActivityResult.OutputParameters"/>
    /// or adjust Success based on exit codes. Default is pass-through.
    /// </summary>
    protected virtual ActivityResult PostProcess(ActivityResult raw, JsonElement config) => raw;

    /// <summary>
    /// Shared preamble of every marker-envelope PostProcess override: parses the JSON block the
    /// script wrote between the result markers. Returns false when the caller must return
    /// <paramref name="passthrough"/> instead of projecting — either the untouched raw result (no
    /// envelope in the output, e.g. the script died before reaching it) or a failure carrying
    /// "<paramref name="label"/>: could not parse result JSON: …" for a malformed envelope.
    /// </summary>
    private protected static bool TryParseResultEnvelope(
        ActivityResult raw,
        PowerShellOperationMarkers markers,
        string label,
        out JsonDocument? document,
        out ActivityResult? passthrough)
    {
        if (PowerShellOperation.TryParseJsonBlock(raw.Output, markers, out document, out var parseError))
        {
            passthrough = null;
            return true;
        }

        passthrough = parseError is null
            ? raw
            : new ActivityResult
            {
                Success = false,
                Output = raw.Output,
                ErrorOutput = $"{label}: could not parse result JSON: {parseError}",
                Duration = raw.Duration,
            };
        return false;
    }

    /// <summary>
    /// Returns <paramref name="raw"/> unchanged when nothing was projected, otherwise a copy that
    /// carries the parameters. Success/Output/ErrorOutput/Duration are passed through verbatim.
    /// </summary>
    protected static ActivityResult WithOutputParameters(ActivityResult raw, Dictionary<string, string> parameters)
    {
        if (parameters.Count == 0) return raw;

        return new ActivityResult
        {
            Success = raw.Success,
            Output = raw.Output,
            ErrorOutput = raw.ErrorOutput,
            Duration = raw.Duration,
            OutputParameters = parameters,
        };
    }
}
