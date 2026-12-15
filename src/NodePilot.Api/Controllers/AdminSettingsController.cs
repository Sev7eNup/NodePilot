using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using PerfKeys = NodePilot.Core.Configuration.PerformanceSizing.ConfigKeys;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using NodePilot.Ai;
using NodePilot.Core.Audit;
using NodePilot.Api.Configuration;
using NodePilot.Api.Dtos.Settings;
using NodePilot.Api.Hosting;
using NodePilot.Api.Security.Ldap;
using NodePilot.Api.Services;
using NodePilot.Core.Interfaces;
using NodePilot.Engine.Options;
using NodePilot.Scheduler.Options;
using NodePilot.Telemetry;

namespace NodePilot.Api.Controllers;

/// <summary>
/// Admin-only API for runtime settings overrides. The controller owns cross-section
/// orchestration: ETag checks, env-lock stripping, boot validation, audit, and atomic
/// writes. Each editable Settings Section is handled by an explicit Settings Section
/// Adapter.
/// </summary>
[ApiController]
[Route("api/admin/settings")]
[Authorize(Roles = "Admin")]
public sealed class AdminSettingsController : ControllerBase
{
    private readonly RuntimeOverridesWriter _writer;
    private readonly IConfigurationRoot _configRoot;
    private readonly ISecretProtector _protector;
    private readonly IAuditWriter _audit;
    private readonly SettingsTestProbe _testProbe;
    private readonly IOptionsMonitor<SmtpOptions> _smtpOptions;
    private readonly IOptionsMonitor<LlmOptions> _llmOptions;
    private readonly IClusterStateProvider _clusterState;
    private readonly ISettingsSectionAdapterRegistry _sectionAdapters;
    private readonly bool _clusterEnabled;

    public AdminSettingsController(
        RuntimeOverridesWriter writer,
        IConfiguration configuration,
        ISecretProtector protector,
        IAuditWriter audit,
        SettingsTestProbe testProbe,
        IOptionsMonitor<SmtpOptions> smtpOptions,
        IOptionsMonitor<LlmOptions> llmOptions,
        IOptionsMonitor<RetentionOptions> retentionOptions,
        IOptionsMonitor<LdapOptions> ldapOptions,
        IOptionsMonitor<WindowsAuthOptions> windowsAuthOptions,
        IOptionsMonitor<NodePilotTelemetryOptions> telemetryOptions,
        IOptionsMonitor<AiKnowledgeOptions> aiKnowledgeOptions,
        IClusterStateProvider clusterState,
        ISettingsSectionAdapterRegistry? sectionAdapters = null)
    {
        _writer = writer;
        _configRoot = configuration as IConfigurationRoot
            ?? throw new InvalidOperationException("Expected IConfigurationRoot for source detection.");
        _protector = protector;
        _audit = audit;
        _testProbe = testProbe;
        _smtpOptions = smtpOptions;
        _llmOptions = llmOptions;
        _clusterState = clusterState;
        _clusterEnabled = configuration.GetValue<bool>("Cluster:Enabled");
        _sectionAdapters = sectionAdapters ?? SettingsSectionAdapters.CreateDefault(
            _configRoot,
            protector,
            smtpOptions,
            llmOptions,
            retentionOptions,
            ldapOptions,
            windowsAuthOptions,
            telemetryOptions,
            aiKnowledgeOptions);
    }

    [HttpGet("status")]
    public ActionResult<SettingsStatusResponse> GetStatus([FromServices] ServiceRestartCoordinator? restart = null)
    {
        var status = _writer.ReadStatus();
        var capability = restart?.Capability ?? ServiceRestartCapability.No("NOT_A_WINDOWS_SERVICE");
        return Ok(new SettingsStatusResponse(
            OverridesPath: status.OverridesPath,
            RestartRequired: status.RestartRequired,
            RestartRequiredSince: status.RestartRequiredSince,
            RestartRequiredFor: status.RestartRequiredFor,
            LastSavedAt: status.LastSavedAt,
            LastSavedBy: status.LastSavedBy,
            CanRestartService: capability.Available,
            RestartUnavailableReason: capability.UnavailableReason));
    }

    /// <summary>
    /// Restarts the Windows service so restart-required settings take effect. Answers 202 and
    /// ends the process shortly after; the SCM recovery actions start it again.
    /// </summary>
    [HttpPost("restart-service")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RestartService([FromServices] ServiceRestartCoordinator restart)
    {
        var capability = restart.Capability;
        if (!capability.Available)
        {
            return Conflict(new
            {
                code = "SERVICE_RESTART_UNAVAILABLE",
                reason = capability.UnavailableReason,
                message = "This process cannot restart itself: it must run as a Windows service with restart recovery actions.",
            });
        }

        var username = User.Identity?.Name ?? "unknown";
        // Audit before the restart is scheduled: the process ends right after the response.
        await _audit.LogAsync(AuditActions.SettingsServiceRestartRequested, "Settings", null,
            AuditDetails.Json(("requestedBy", username), ("node", _clusterState.NodeId)), CancellationToken.None);

        restart.TryScheduleRestart(username);
        return Accepted(new { code = "SERVICE_RESTART_SCHEDULED" });
    }

    [HttpGet]
    public ActionResult<IReadOnlyList<object>> GetSnapshot()
    {
        var responses = _sectionAdapters.All.Select(a => (object)BuildSectionResponse(a)).ToList();
        return Ok(responses);
    }

    [HttpGet("{section}")]
    [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetSection(string section)
    {
        var adapter = _sectionAdapters.Find(section);
        if (adapter is null) return NotFound(new { code = "SETTINGS_SECTION_UNKNOWN", section });

        var response = BuildSectionResponse(adapter);
        Response.Headers.ETag = response.Etag;
        return Ok(response);
    }

    [HttpPut("{section}")]
    public async Task<IActionResult> PutSection(string section, [FromBody] JsonElement payload, CancellationToken ct)
    {
        using var snapshot = SettingsConfigurationSnapshot.Capture(_configRoot, _writer, _protector);
        var adapter = snapshot.Adapters.Find(section);
        if (adapter is null) return NotFound(new { code = "SETTINGS_SECTION_UNKNOWN", section });
        var descriptor = adapter.Descriptor;
        if (_clusterEnabled
            && string.Equals(descriptor.SectionPath, "Authentication", StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(new
            {
                code = "CLUSTER_CONFIG_AS_CODE_REQUIRED",
                message = "Authentication settings are read-only in HA. Deploy identical bootstrap configuration and secrets to every node, then restart the cluster.",
            });
        }

        var ifMatch = Request.Headers.IfMatch.ToString();
        if (string.IsNullOrWhiteSpace(ifMatch))
        {
            return StatusCode(StatusCodes.Status428PreconditionRequired,
                new { code = "ETAG_REQUIRED", message = "Provide the section's current ETag in the If-Match header. GET the section first to obtain it." });
        }

        var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        jsonOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());

        object dto;
        try
        {
            dto = adapter.Deserialize(payload, jsonOptions);
        }
        catch (JsonException ex)
        {
            return BadRequest(new { code = "SETTINGS_BODY_INVALID", message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { code = "SETTINGS_BODY_INVALID", message = ex.Message });
        }

        var validationResults = adapter.Validate(dto);
        if (validationResults.Count > 0)
        {
            return BadRequest(new
            {
                code = "SETTINGS_VALIDATION_FAILED",
                errors = validationResults.Select(r => new { fields = r.MemberNames, message = r.ErrorMessage }),
            });
        }

        if (adapter.CheckWriteAllowed(dto) is { } rejection)
            return BadRequest(new { code = rejection.Code, message = rejection.Message });

        var oldSnapshot = snapshot.ReadSection(descriptor.SectionPath);
        var newSection = adapter.BuildSectionObject(dto, oldSnapshot);
        // A form writes only its own fields; options it does not manage stay as they are.
        SettingsSectionOwnership.PreserveUnmanaged(newSection, oldSnapshot, descriptor.SectionPath, adapter.ConfigKeys);

        using var candidate = snapshot.WithSection(descriptor.SectionPath, newSection);
        var issues = BootValidatorRunner.RunAllSafely(candidate.Configuration);
        var errorIssues = issues.Where(i => i.Severity == BootValidationSeverity.Error).ToList();
        if (errorIssues.Count > 0)
        {
            return BadRequest(new
            {
                code = "SETTINGS_VALIDATION_FAILED",
                message = "Saving these values would prevent the service from booting.",
                errors = errorIssues.Select(e => new { e.ValidatorName, e.ConfigKey, e.Message }),
            });
        }

        StripEnvLockedKeys(newSection, descriptor.SectionPath, adapter.ConfigKeys);

        var username = User.Identity?.Name ?? "unknown";
        var now = DateTimeOffset.UtcNow;
        var restartFor = descriptor.IsHotReloadable ? null : new[] { descriptor.SectionPath };

        var atomic = _writer.TryUpdateSectionAtomic(
            descriptor.SectionPath,
            ifMatch.Trim(),
            newSection,
            restartFor,
            username,
            now);

        if (!atomic.Success)
        {
            var freshResponse = BuildSectionResponseFromJson(adapter, atomic.CurrentSection, atomic.CurrentEtag);
            return StatusCode(StatusCodes.Status412PreconditionFailed, new
            {
                code = "ETAG_MISMATCH",
                message = "The section was modified after you loaded it. Reload and merge your changes.",
                current = freshResponse,
            });
        }

        var diff = ComputeAuditDiff(descriptor, oldSnapshot, atomic.PersistedSection!);
        await _audit.LogAsync(descriptor.AuditCode, "Settings", null, diff, ct);

        return Ok(BuildSectionResponseFromJson(adapter, atomic.PersistedSection, atomic.CurrentEtag));
    }

    /// <summary>
    /// The sizing actually in force, with the constraint that produced each value. Needed because
    /// under automatic tuning the numbers in the Engine/Threading/ExecutionDispatch sections are
    /// inert — showing those would tell the operator something untrue about their process.
    /// </summary>
    [HttpGet("effective-sizing")]
    public ActionResult<EffectiveSizingDto> GetEffectiveSizing(
        [FromServices] NodePilot.Core.Configuration.PerformancePlan plan)
    {
        static SizedValueDto V(string key, NodePilot.Core.Configuration.SizedValue v) =>
            new() { Key = key, Value = v.Value, Bound = v.Bound.ToString() };

        return Ok(new EffectiveSizingDto
        {
            ManualTuning = plan.ManualTuning,
            // Read live, not from the plan: after a save the desired mode differs from the booted
            // one until the operator restarts, and that difference is what the UI must surface.
            DesiredManualTuning = _configRoot.GetValue(PerfKeys.ManualTuning, false),
            ExperimentalMode = plan.ExperimentalMode,
            DesiredExperimentalMode = _configRoot.GetValue(PerfKeys.ExperimentalMode, false),
            ProcessorCount = plan.Resources.ProcessorCount,
            UsableMemoryBytes = plan.Resources.UsableMemoryBytes,
            IsDesktop = plan.Resources.IsDesktop,
            Values =
            [
                V(PerfKeys.MinRunspaces, plan.MinRunspaces),
                V(PerfKeys.MaxRunspaces, plan.MaxRunspaces),
                new()
                {
                    Key = PerfKeys.MaxConcurrentSteps,
                    Value = plan.MaxConcurrentSteps.Value,
                    Bound = plan.MaxConcurrentSteps.Bound.ToString(),
                    Automatic = plan.AutomaticMaxConcurrentSteps,
                    WarnAbove = plan.AutomaticMaxConcurrentSteps * NodePilot.Core.Configuration.PerformanceSizing.ManualStepWarningFactor,
                },
                V(PerfKeys.MaxScriptProcesses, plan.MaxScriptProcesses),
                V(PerfKeys.MinWorkerThreads, plan.MinWorkerThreads),
                V(PerfKeys.MinIoCompletionThreads, plan.MinIoCompletionThreads),
                V(PerfKeys.DispatchWorkerCount, plan.DispatchWorkerCount),
            ],
        });
    }

    [HttpGet("system-info")]
    public ActionResult<SystemInfoResponse> GetSystemInfo()
    {
        var dbProvider = (_configRoot["Database:Provider"] ?? "postgres").Trim().ToLowerInvariant();
        var connKey = dbProvider switch
        {
            "sqlserver" => "ConnectionStrings:DefaultConnection",
            _ => "ConnectionStrings:Postgres",
        };
        var host = TryExtractHost(_configRoot[connKey]);
        var version = typeof(AdminSettingsController).Assembly.GetName().Version?.ToString() ?? "unknown";

        return Ok(new SystemInfoResponse(
            AppVersion: version,
            OverridesPath: _writer.OverridesPath,
            DatabaseProvider: dbProvider,
            DatabaseHost: host,
            SecretsProvider: _protector.ProviderName,
            ClusterEnabled: bool.TryParse(_configRoot["Cluster:Enabled"], out var ce) && ce,
            ClusterNodeId: _clusterState.NodeId,
            ClusterIsLeader: _clusterState.IsLeader,
            JwtIssuer: _configRoot["Jwt:Issuer"] ?? "NodePilot",
            JwtAudience: _configRoot["Jwt:Audience"] ?? "NodePilot"));
    }

    internal static string? TryExtractHost(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString)) return null;
        foreach (var token in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = token.IndexOf('=');
            if (eq <= 0) continue;
            var key = token[..eq].Trim();
            var value = token[(eq + 1)..].Trim();
            if (key.Equals("Host", StringComparison.OrdinalIgnoreCase)
                || key.Equals("Server", StringComparison.OrdinalIgnoreCase)
                || key.Equals("Data Source", StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }
        return null;
    }

    [HttpPost("test/smtp")]
    public async Task<ActionResult<SettingsTestProbeResult>> TestSmtp([FromBody] SmtpTestProbeRequest request, CancellationToken ct)
    {
        if (request?.Settings is null) return BadRequest(new { code = "SETTINGS_BODY_INVALID" });

        if (SettingsSchema.IsUnchangedSecretValue(request.Settings.Password))
        {
            // The stored password is only sent to the saved server; another server needs its own.
            var stored = _smtpOptions.CurrentValue;
            if (!SameDestination(stored.Host, request.Settings.Host) || stored.Port != request.Settings.Port)
            {
                return BadRequest(new
                {
                    code = "STORED_SECRET_DESTINATION_CHANGED",
                    message = "The stored SMTP password is only sent to the saved host and port. "
                              + "Enter the password to test a different server.",
                });
            }

            request = new SmtpTestProbeRequest(
                new SmtpSettingsDto
                {
                    Host = request.Settings.Host,
                    Port = request.Settings.Port,
                    Username = request.Settings.Username,
                    Password = stored.Password,
                    From = request.Settings.From,
                    // Deliberate: the draft's TLS choice applies to the stored password. An admin
                    // could save EnableSsl=false and every real mail would send it the same way.
                    EnableSsl = request.Settings.EnableSsl,
                },
                request.ToAddress);
        }

        var result = await _testProbe.TestSmtpAsync(request, ct);
        await _audit.LogAsync(AuditActions.SettingsSmtpTested, "Settings", null,
            AuditDetails.Json(("success", result.Ok), ("host", request.Settings.Host), ("port", request.Settings.Port)),
            ct);
        return Ok(result);
    }

    [HttpPost("test/llm")]
    public async Task<ActionResult<SettingsTestProbeResult>> TestLlm([FromBody] LlmTestProbeRequest request, CancellationToken ct)
    {
        if (request?.Settings is null) return BadRequest(new { code = "SETTINGS_BODY_INVALID" });

        // "Use the stored key" needs a stored key to point at: ProfileId is the single
        // authoritative
        // id here (the probe DTO deliberately carries none), and it must name an existing profile.
        if (SettingsSchema.IsUnchangedSecretValue(request.Settings.ApiKey))
        {
            if (string.IsNullOrWhiteSpace(request.ProfileId)
                || !_llmOptions.CurrentValue.Profiles.TryGetValue(request.ProfileId.Trim(), out var stored))
            {
                return BadRequest(new
                {
                    code = "LLM_PROFILE_UNKNOWN",
                    message = "Testing with the stored API key requires an existing profile id. "
                              + "Send the plaintext key instead when testing an unsaved profile.",
                });
            }

            // The stored key is only sent to the profile's saved endpoint; another endpoint needs its own.
            if (!SameDestination(stored.BaseUrl, request.Settings.BaseUrl))
            {
                return BadRequest(new
                {
                    code = "STORED_SECRET_DESTINATION_CHANGED",
                    message = "The stored API key is only sent to the profile's saved base URL. "
                              + "Enter the key to test a different endpoint.",
                });
            }

            request = request with
            {
                Settings = new LlmProfileProbeDto
                {
                    BaseUrl = request.Settings.BaseUrl,
                    ApiKey = stored.ApiKey,
                    Model = request.Settings.Model,
                    TimeoutSeconds = request.Settings.TimeoutSeconds,
                },
            };
        }

        var result = await _testProbe.TestLlmAsync(request, ct);
        await _audit.LogAsync(AuditActions.SettingsLlmTested, "Settings", null,
            AuditDetails.Json(("success", result.Ok), ("profileId", request.ProfileId), ("baseUrl", request.Settings.BaseUrl)),
            ct);
        return Ok(result);
    }

    [HttpPost("test/ldap")]
    public async Task<ActionResult<SettingsTestProbeResult>> TestLdap(
        [FromBody] LdapTestProbeRequest request,
        CancellationToken ct)
    {
        if (request?.Settings is null) return BadRequest(new { code = "SETTINGS_BODY_INVALID" });

        var result = await _testProbe.TestLdapAsync(request, ct);
        await _audit.LogAsync(AuditActions.SettingsAuthenticationTested, "Settings", null,
            AuditDetails.Json(
                ("success", result.Ok),
                ("endpointCount", request.Settings.Endpoints.Count),
                ("legacyServerConfigured", !string.IsNullOrWhiteSpace(request.Settings.Server))),
            ct);
        return Ok(result);
    }

    /// <summary>Host names and URLs compare case-insensitively, ignoring surrounding whitespace.</summary>
    private static bool SameDestination(string? saved, string? requested)
        => string.Equals(saved?.Trim(), requested?.Trim(), StringComparison.OrdinalIgnoreCase);

    private SettingsSectionResponse<object> BuildSectionResponse(ISettingsSectionAdapter adapter)
    {
        using var snapshot = SettingsConfigurationSnapshot.Capture(_configRoot, _writer, _protector);
        var currentAdapter = snapshot.Adapters.Find(adapter.Descriptor.SectionPath)
            ?? throw new InvalidOperationException("Settings section is missing from the snapshot.");
        return new SettingsSectionResponse<object>
        {
            SectionPath = adapter.Descriptor.SectionPath,
            Payload = currentAdapter.BuildCurrentPayload(),
            Etag = RuntimeOverridesWriter.ComputeEtag(snapshot.ReadSection(adapter.Descriptor.SectionPath)),
            IsHotReloadable = adapter.Descriptor.IsHotReloadable,
            EffectiveSource = EffectiveSourceDetector.DetectMany(snapshot.Configuration, currentAdapter.ConfigKeys),
        };
    }

    private SettingsSectionResponse<object> BuildSectionResponseFromJson(
        ISettingsSectionAdapter adapter,
        JsonObject? sectionJson,
        string etag)
    {
        using var snapshot = SettingsConfigurationSnapshot.Capture(_configRoot, _writer, _protector);
        using var selected = snapshot.WithSection(adapter.Descriptor.SectionPath, sectionJson ?? new JsonObject());
        var currentAdapter = selected.Adapters.Find(adapter.Descriptor.SectionPath)
            ?? throw new InvalidOperationException("Settings section is missing from the snapshot.");
        return new SettingsSectionResponse<object>
        {
            SectionPath = adapter.Descriptor.SectionPath,
            Payload = currentAdapter.BuildCurrentPayload(),
            Etag = etag,
            IsHotReloadable = adapter.Descriptor.IsHotReloadable,
            EffectiveSource = EffectiveSourceDetector.DetectMany(selected.Configuration, currentAdapter.ConfigKeys),
        };
    }

    private void StripEnvLockedKeys(JsonObject section, string sectionPath, IReadOnlyList<string> managedKeys)
    {
        var toRemove = new List<string>();
        foreach (var kvp in section)
        {
            var fullPath = PersistedConfigKey(sectionPath, kvp.Key);
            // Options the form does not manage were kept from the stored section and stay as stored.
            if (!SettingsSectionOwnership.IsFormKey(fullPath, managedKeys)) continue;
            if (kvp.Value is JsonObject child)
            {
                StripEnvLockedKeys(child, fullPath, managedKeys);
                if (child.Count == 0) toRemove.Add(kvp.Key);
            }
            else
            {
                var src = EffectiveSourceDetector.Detect(_configRoot, fullPath);
                if (src == EffectiveSourceDetector.SourceEnv || src == EffectiveSourceDetector.SourceCli)
                    toRemove.Add(kvp.Key);
            }
        }
        foreach (var k in toRemove) section.Remove(k);
    }

    private static string PersistedConfigKey(string sectionPath, string key)
        => sectionPath.Equals("Security", StringComparison.OrdinalIgnoreCase)
           && key.Equals("AllowedHosts", StringComparison.OrdinalIgnoreCase)
            ? "AllowedHosts"
            : $"{sectionPath}:{key}";

    private static string ComputeAuditDiff(
        SettingsSectionDescriptor descriptor,
        JsonObject? oldSection,
        JsonObject newSection)
    {
        var diff = new JsonObject
        {
            ["section"] = descriptor.SectionPath,
            ["before"] = RedactSecrets(oldSection ?? new JsonObject(), descriptor.SecretFieldPaths),
            ["after"] = RedactSecrets(newSection, descriptor.SecretFieldPaths),
        };
        return diff.ToJsonString();
    }

    private static JsonNode RedactSecrets(JsonObject section, System.Collections.Immutable.ImmutableArray<string> secretPaths)
    {
        var copy = JsonNode.Parse(section.ToJsonString())!.AsObject();
        foreach (var path in secretPaths)
        {
            var parts = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                if (copy[path] is not null) copy[path] = "***";
                continue;
            }

            // A '*' segment stands for "every child object here" — needed for sections whose keys
            // are operator-defined (e.g. Llm's Profiles.*.ApiKey), where no literal path exists.
            var parents = new List<JsonObject> { copy };
            for (var i = 0; i < parts.Length - 1; i++)
            {
                var next = new List<JsonObject>();
                foreach (var parent in parents)
                {
                    if (parts[i] == "*")
                        next.AddRange(parent.Select(kv => kv.Value).OfType<JsonObject>());
                    else if (parent[parts[i]] is JsonObject child)
                        next.Add(child);
                }
                parents = next;
            }

            var leaf = parts[^1];
            foreach (var parent in parents)
            {
                if (parent[leaf] is not null) parent[leaf] = "***";
            }
        }
        return copy;
    }
}
