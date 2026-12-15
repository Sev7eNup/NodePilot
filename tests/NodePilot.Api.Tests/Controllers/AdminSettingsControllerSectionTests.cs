using NodePilot.Ai;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using NodePilot.Api.Configuration;
using NodePilot.Api.Controllers;
using NodePilot.Api.Dtos.Settings;
using NodePilot.Api.Security.Ldap;
using NodePilot.Api.Services;
using NodePilot.Api.Tests.TestSupport;
using NodePilot.Core.Interfaces;
using NodePilot.Engine.Options;
using NodePilot.Scheduler.Options;
using NodePilot.Telemetry;
using Xunit;
using NodePilot.TestCommons;

namespace NodePilot.Api.Tests.Controllers;

/// <summary>
/// Section GET/PUT tests, covering ETag, validation, audit, and the restart-marker.
/// The SMTP probe endpoint is covered separately (it talks to a real SmtpClient and
/// would need a full TCP mock to test).
/// </summary>
public sealed class AdminSettingsControllerSectionTests : IDisposable
{
    private readonly string _tempDir;

    public AdminSettingsControllerSectionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "np-admin-section-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
    }

    private sealed class PassthroughProtector : ISecretProtector
    {
        public string ProviderName => "Test";
        public byte[] Protect(string plaintext) =>
            Encoding.UTF8.GetBytes("ENC:" + plaintext);
        public string Unprotect(byte[] blob) =>
            Encoding.UTF8.GetString(blob).StartsWith("ENC:")
                ? Encoding.UTF8.GetString(blob).Substring(4)
                : throw new InvalidOperationException("Unknown blob.");
    }

    private (AdminSettingsController controller, RuntimeOverridesWriter writer, CapturingAuditWriter audit, IConfigurationRoot cfg) NewController(SmtpOptions? initialSmtp = null, LlmOptions? initialLlm = null, RetentionOptions? initialRetention = null, LdapOptions? initialLdap = null, WindowsAuthOptions? initialWindows = null, NodePilotTelemetryOptions? initialTelemetry = null, Action<IConfigurationBuilder>? configure = null, ILlmClientFactory? llmFactory = null)
    {
        var overridesPath = Path.Combine(_tempDir, "appsettings.runtime.json");
        var writer = new RuntimeOverridesWriter(overridesPath, NullLogger<RuntimeOverridesWriter>.Instance);
        var initial = initialSmtp ?? new SmtpOptions();
        var llm = initialLlm ?? new LlmOptions();
        var ret = initialRetention ?? new RetentionOptions();
        var ldap = initialLdap ?? new LdapOptions();
        var windows = initialWindows ?? new WindowsAuthOptions();
        var telemetry = initialTelemetry ?? new NodePilotTelemetryOptions();

        var initialConfiguration = new
        {
            Smtp = initial,
            Llm = llm,
            Retention = ret,
            Authentication = new { Ldap = ldap, Windows = windows },
            OpenTelemetry = telemetry,
        };
        var configJson = JsonSerializer.SerializeToUtf8Bytes(initialConfiguration,
            new JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });
        var configBuilder = new ConfigurationBuilder().AddJsonStream(new MemoryStream(configJson));
        configure?.Invoke(configBuilder);
        var cfg = configBuilder.Build();
        var audit = new CapturingAuditWriter();
        var probe = new SettingsTestProbe(NullLogger<SettingsTestProbe>.Instance, llmFactory ?? new FakeLlmClientFactory());

        var controller = new AdminSettingsController(
            writer,
            cfg,
            new PassthroughProtector(),
            audit,
            probe,
            new StaticOptionsMonitor<SmtpOptions>(initial),
            new StaticOptionsMonitor<LlmOptions>(llm),
            new StaticOptionsMonitor<RetentionOptions>(ret),
            new StaticOptionsMonitor<LdapOptions>(ldap),
            new StaticOptionsMonitor<WindowsAuthOptions>(windows),
            new StaticOptionsMonitor<NodePilotTelemetryOptions>(telemetry),
            new StaticOptionsMonitor<AiKnowledgeOptions>(new AiKnowledgeOptions()),
            new NoopClusterState());
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return (controller, writer, audit, cfg);
    }

    [Theory]
    [InlineData("__unchanged__")]
    [InlineData("********")]
    public async Task TestLlm_StoredKeyForTheSavedEndpoint_PreservesTheUnsavedModel(string marker)
    {
        var factory = new FakeLlmClientFactory(new FakeLlmClient().EnqueueContent("OK"));
        var options = LlmTestOptions.WithProfile(id: "stored", baseUrl: "http://localhost:1234/v1/responses");
        options.Profiles["stored"].ApiKey = "stored-key";
        var (controller, _, audit, _) = NewController(initialLlm: options, llmFactory: factory);

        var result = await controller.TestLlm(new LlmTestProbeRequest("stored", new LlmProfileProbeDto
        {
            BaseUrl = "http://localhost:1234/v1/responses",
            ApiKey = marker,
            Model = "unsaved-model",
            TimeoutSeconds = 17,
        }), TestContext.Current.CancellationToken);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<SettingsTestProbeResult>()
            .Which.Ok.Should().BeTrue();
        var profile = factory.Profiles.Should().ContainSingle().Subject;
        profile.Model.Should().Be("unsaved-model");
        profile.BaseUrl.Should().Be("http://localhost:1234/v1/responses");
        profile.ApiKey.Should().Be("stored-key");
        profile.TimeoutSeconds.Should().Be(18, "the client timeout sits one second past the probe deadline");
        profile.MaxTokens.Should().Be(16);
        audit.Calls.Should().ContainSingle().Which.Details.Should().NotContain("stored-key");
    }

    [Theory]
    [InlineData("__unchanged__")]
    [InlineData("********")]
    public async Task TestLlm_StoredKeyForAChangedEndpoint_ReturnsBadRequestWithoutCallingIt(string marker)
    {
        var factory = new FakeLlmClientFactory(new FakeLlmClient().EnqueueContent("OK"));
        var options = LlmTestOptions.WithProfile(id: "stored", baseUrl: "https://api.openai.com/v1");
        options.Profiles["stored"].ApiKey = "stored-key";
        var (controller, _, _, _) = NewController(initialLlm: options, llmFactory: factory);

        var result = await controller.TestLlm(new LlmTestProbeRequest("stored", new LlmProfileProbeDto
        {
            BaseUrl = "https://llm.other.test/v1",
            ApiKey = marker,
            Model = "gpt-4o-mini",
        }), TestContext.Current.CancellationToken);

        var bad = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        JsonSerializer.Serialize(bad.Value).Should().Contain("STORED_SECRET_DESTINATION_CHANGED");
        factory.Profiles.Should().BeEmpty("the stored key must never reach an endpoint it was not saved for");
    }

    [Fact]
    public async Task TestLlm_TypedKeyForAChangedEndpoint_RunsTheProbeWithThatKey()
    {
        var factory = new FakeLlmClientFactory(new FakeLlmClient().EnqueueContent("OK"));
        var options = LlmTestOptions.WithProfile(id: "stored", baseUrl: "https://api.openai.com/v1");
        options.Profiles["stored"].ApiKey = "stored-key";
        var (controller, _, _, _) = NewController(initialLlm: options, llmFactory: factory);

        var result = await controller.TestLlm(new LlmTestProbeRequest("stored", new LlmProfileProbeDto
        {
            BaseUrl = "http://localhost:1234/v1",
            ApiKey = "typed-key",
            Model = "gpt-4o-mini",
        }), TestContext.Current.CancellationToken);

        result.Result.Should().BeOfType<OkObjectResult>();
        var profile = factory.Profiles.Should().ContainSingle().Subject;
        profile.BaseUrl.Should().Be("http://localhost:1234/v1");
        profile.ApiKey.Should().Be("typed-key");
    }

    private static JsonElement OpenTelemetryPayload(string headers, string serviceName = "np-test")
        => JsonSerializer.SerializeToElement(new OpenTelemetrySettingsDto
        {
            Enabled = true,
            ServiceName = serviceName,
            Environment = "prod",
            RedactHostnames = true,
            Otlp = new OtlpSettingsDto { Headers = headers },
        });

    [Fact]
    public async Task GetSection_RuntimeReloadPending_PayloadAndEtagDescribeSameSnapshot()
    {
        var path = Path.Combine(_tempDir, "appsettings.runtime.json");
        File.WriteAllText(path, "{\"Stats\":{\"WindowDays\":7,\"RefreshIntervalMinutes\":5}}");
        var (controller, writer, _, config) = NewController(configure: builder => builder.Add(
            new EncryptingJsonConfigurationSource(path, new PassthroughProtector(), true, false)));
        writer.ReplaceAll(JsonNode.Parse("{\"Stats\":{\"WindowDays\":90,\"RefreshIntervalMinutes\":5}}")!.AsObject());
        config["Stats:WindowDays"].Should().Be("7", "the provider has not reloaded");

        var result = (OkObjectResult)controller.GetSection("Stats");
        var response = (SettingsSectionResponse<object>)result.Value!;
        var payload = (StatsSettingsDto)response.Payload;
        payload.WindowDays.Should().Be(90);
        response.Etag.Should().Be(writer.ComputeSectionEtag("Stats"));
        payload.RefreshIntervalMinutes = 6;
        controller.Request.Headers.IfMatch = response.Etag;

        (await controller.PutSection("Stats", JsonSerializer.SerializeToElement(payload), TestContext.Current.CancellationToken))
            .Should().BeOfType<OkObjectResult>();
        writer.ReadSection("Stats")!["WindowDays"]!.GetValue<int>().Should().Be(90);
    }

    [Fact]
    public async Task PutSection_MaskedInheritedLdapPassword_UsesEffectiveProviderChain()
    {
        var (controller, writer, _, _) = NewController(configure: builder => builder.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Authentication:Ldap:Enabled"] = "true",
                ["Authentication:Ldap:Endpoints:0"] = "dc.example.test:636",
                ["Authentication:Ldap:Server"] = "dc.example.test",
                ["Authentication:Ldap:Port"] = "636",
                ["Authentication:Ldap:UseSsl"] = "true",
                ["Authentication:Ldap:BaseDn"] = "DC=example,DC=test",
                ["Authentication:Ldap:UpnSuffix"] = "example.test",
                ["Authentication:Ldap:ServiceBindDn"] = "CN=service,DC=example,DC=test",
                ["Authentication:Ldap:ServicePassword"] = "inherited-only-secret",
                ["Authentication:Ldap:AllowedGroupSids:0"] = "S-1-5-21-1-2-3-4567",
            }));
        var response = (SettingsSectionResponse<object>)((OkObjectResult)controller.GetSection("Authentication")).Value!;
        var payload = (AuthenticationSettingsDto)response.Payload;
        payload.Ldap.ServicePassword.Should().Be(SettingsSchema.MaskedSecretDisplay);
        controller.Request.Headers.IfMatch = response.Etag;

        var result = await controller.PutSection("Authentication", JsonSerializer.SerializeToElement(payload), TestContext.Current.CancellationToken);

        result.Should().BeOfType<OkObjectResult>();
        File.ReadAllText(writer.OverridesPath).Should().NotContain("inherited-only-secret");
        writer.ReadSection("Authentication")!["Ldap"]!["ServicePassword"].Should().BeNull();
    }

    [Fact]
    public async Task PutSection_StrictWildcardHosts_IsRejectedWithoutChangingSettings()
    {
        var (controller, writer, _, _) = NewController();
        var etag = writer.ComputeSectionEtag("Security");
        controller.Request.Headers.IfMatch = etag;

        var result = await controller.PutSection("Security", JsonSerializer.SerializeToElement(new SecuritySettingsDto
        {
            StrictAllowedHosts = true,
            AllowedHosts = "*",
        }), TestContext.Current.CancellationToken);

        result.Should().BeOfType<BadRequestObjectResult>();
        writer.ComputeSectionEtag("Security").Should().Be(etag);
        File.Exists(writer.OverridesPath).Should().BeFalse();
    }

    [Fact]
    public void GetSnapshot_ReturnsAllSchemaSections()
    {
        var (controller, _, _, _) = NewController();
        var result = controller.GetSnapshot();
        var ok = result.Result as OkObjectResult;
        ok.Should().NotBeNull();
        var list = ok!.Value as IReadOnlyList<object>;
        list.Should().NotBeNull();
        list!.Should().HaveCount(SettingsSchema.Sections.Length);
    }

    [Fact]
    public void GetSection_Llm_MasksApiKey_WhenSet()
    {
        var (controller, _, _, _) = NewController(initialLlm: LlmTestOptions.WithProfile(
            baseUrl: "http://localhost:1234/v1", model: "gpt", apiKey: "real-api-key"));
        var result = controller.GetSection("Llm") as OkObjectResult;
        result.Should().NotBeNull();
        var payload = result!.Value!.GetType().GetProperty("Payload")!.GetValue(result.Value) as LlmSettingsDto;
        payload!.Enabled.Should().BeTrue();
        payload.ActiveProfileId.Should().Be("default");
        payload.Profiles.Should().ContainSingle();
        payload.Profiles[0].ApiKey.Should().Be("********");
        payload.Profiles[0].Model.Should().Be("gpt");
        // The profile lives only in the in-memory config here, which classifies as "unknown" —
        // any non-runtime source means "not deletable through the API".
        payload.Profiles[0].ManagedBy.Should().NotBeNull();
    }

    [Fact]
    public void GetSystemInfo_ReturnsBootstrapMetadata()
    {
        var (controller, writer, _, _) = NewController();
        var result = controller.GetSystemInfo();
        var ok = result.Result as OkObjectResult;
        ok.Should().NotBeNull();
        var info = ok!.Value as NodePilot.Api.Dtos.Settings.SystemInfoResponse;
        info.Should().NotBeNull();
        info!.OverridesPath.Should().Be(writer.OverridesPath);
        info.SecretsProvider.Should().Be("Test"); // PassthroughProtector reports "Test"
        info.ClusterNodeId.Should().Be("test-node");
        info.ClusterIsLeader.Should().BeTrue("single-node-mode NoopClusterState reports IsLeader=true");
    }

    [Theory]
    [InlineData("Host=127.0.0.1;Port=5432;Database=np", "127.0.0.1")]
    [InlineData("Server=db.internal;Database=np;Trusted_Connection=True", "db.internal")]
    [InlineData("Data Source=:memory:", ":memory:")]
    [InlineData("Garbage;NoEquals;UrgentMaybe", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void TryExtractHost_FindsCommonTokens(string? cs, string? expected)
    {
        AdminSettingsController.TryExtractHost(cs).Should().Be(expected);
    }

    [Fact]
    public async Task PutSection_Retention_HappyPath_PersistsAllThreeSubsections()
    {
        var (controller, writer, audit, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Retention");

        var body = JsonDocument.Parse(
            "{\"Executions\":{\"Enabled\":true,\"MaxAgeDays\":7,\"IntervalMinutes\":30,\"BatchSize\":1000,\"ArchivePath\":\"\"},"
            + "\"AuditLog\":{\"Enabled\":true,\"MaxAgeDays\":180,\"IntervalMinutes\":720,\"BatchSize\":500,\"ArchivePath\":null},"
            + "\"WorkflowVersions\":{\"Enabled\":false,\"MaxVersionsPerWorkflow\":25,\"IntervalMinutes\":1440,\"BatchSize\":500}}"
        ).RootElement;
        var result = await controller.PutSection("Retention", body, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var fileContent = File.ReadAllText(writer.OverridesPath);
        fileContent.Should().Contain("\"MaxAgeDays\": 7");
        fileContent.Should().Contain("\"MaxVersionsPerWorkflow\": 25");
        // ArchivePath was the empty string, so it must be persisted as an explicit JSON
        // null, not dropped. Without the explicit null an appsettings.json ArchivePath
        // value would silently re-activate after the next reload.
        var fileJson = JsonNode.Parse(fileContent)!.AsObject();
        var execs = fileJson["Retention"]!["Executions"]!.AsObject();
        execs.ContainsKey("ArchivePath").Should().BeTrue();
        execs["ArchivePath"].Should().BeNull();
        audit.Calls.Should().ContainSingle(c => c.Action == "SETTINGS_RETENTION_UPDATED");
    }

    [Fact]
    public async Task PutSection_Retention_OutOfRange_Returns400()
    {
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Retention");

        // MaxAgeDays=0 violates the [Range(1,3650)] guard; without it the sweeper would
        // delete every row on its next tick. The 400 must surface this before writing.
        var body = JsonDocument.Parse(
            "{\"Executions\":{\"Enabled\":true,\"MaxAgeDays\":0,\"IntervalMinutes\":60,\"BatchSize\":500},"
            + "\"AuditLog\":{\"Enabled\":true,\"MaxAgeDays\":365,\"IntervalMinutes\":720,\"BatchSize\":1000},"
            + "\"WorkflowVersions\":{\"Enabled\":true,\"MaxVersionsPerWorkflow\":50,\"IntervalMinutes\":1440,\"BatchSize\":500}}"
        ).RootElement;
        var result = await controller.PutSection("Retention", body, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        File.Exists(writer.OverridesPath).Should().BeFalse(
            "validation must fail before any file is written, otherwise a partially-saved override file could survive");
    }

    /// <summary>
    /// A single-profile LLM PUT body. <paramref name="apiKey"/> is raw JSON (so a caller can pass
    /// null, a string, or the sentinel); <paramref name="proxy"/> is a raw <c>"Proxy": {…},</c>
    /// fragment including its trailing comma, empty by default so the body keeps the shape every
    /// pre-proxy caller sends.
    /// </summary>
    private static string LlmBody(
        string baseUrl = "http://localhost:1234/v1",
        string model = "gpt",
        string apiKey = "null",
        bool enableToolCalling = false,
        int toolCallMaxDepth = 6,
        string profileId = "p1",
        string activeProfileId = "p1",
        string proxy = "",
        int maxTokens = 4096)
        => $$"""
            {
              "Enabled": true,
              "ActiveProfileId": "{{activeProfileId}}",
              {{proxy}}
              "Profiles": [
                {
                  "Id": "{{profileId}}",
                  "Name": "Profile {{profileId}}",
                  "BaseUrl": "{{baseUrl}}",
                  "Model": "{{model}}",
                  "MaxTokens": {{maxTokens}},
                  "TimeoutSeconds": 60,
                  "EnableToolCalling": {{(enableToolCalling ? "true" : "false")}},
                  "ToolCallMaxDepth": {{toolCallMaxDepth}},
                  "ApiKey": {{apiKey}}
                }
              ]
            }
            """;

    [Fact]
    public async Task PutSection_Llm_CloudMetadataBaseUrl_Returns400_NoFileWrite()
    {
        // Regression guard: without the LlmConfigBootValidator, this PUT would persist the
        // override, the service would write `appsettings.runtime.json`, and the next
        // restart would fail with `SECURITY: Llm:BaseUrl …` — wedging the process and
        // forcing the operator to hand-edit the file.
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");

        var body = JsonDocument.Parse(LlmBody(baseUrl: "http://169.254.169.254/v1")).RootElement;
        var result = await controller.PutSection("Llm", body, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        File.Exists(writer.OverridesPath).Should().BeFalse(
            "validation must reject the save before any file is written — otherwise the next restart fails");
    }

    [Fact]
    public async Task PutSection_Llm_PersistsToolCallingFields()
    {
        // Without the wiring in SettingsSections, EnableToolCalling/ToolCallMaxDepth would be
        // lost when saving the LLM section.
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");

        var body = JsonDocument.Parse(LlmBody(enableToolCalling: true, toolCallMaxDepth: 6)).RootElement;
        var result = await controller.PutSection("Llm", body, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var profile = JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!["Llm"]!["Profiles"]!["p1"]!.AsObject();
        profile["EnableToolCalling"]!.GetValue<bool>().Should().BeTrue();
        profile["ToolCallMaxDepth"]!.GetValue<int>().Should().Be(6);
    }

    [Theory]
    [InlineData(256)]
    [InlineData(200_000)]
    [InlineData(1_000_000)]
    public async Task PutSection_Llm_MaxTokensWithinRange_Persists(int maxTokens)
    {
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");

        // Long-context models blow past the old 128k ceiling; the cap only guards against a
        // slipped digit, so anything up to a million output tokens has to round-trip.
        var body = JsonDocument.Parse(LlmBody(maxTokens: maxTokens)).RootElement;
        var result = await controller.PutSection("Llm", body, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var profile = JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!["Llm"]!["Profiles"]!["p1"]!.AsObject();
        profile["MaxTokens"]!.GetValue<int>().Should().Be(maxTokens);
    }

    [Theory]
    [InlineData(255)]
    [InlineData(1_000_001)]
    public async Task PutSection_Llm_MaxTokensOutOfRange_Returns400(int maxTokens)
    {
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");

        var body = JsonDocument.Parse(LlmBody(maxTokens: maxTokens)).RootElement;
        var result = await controller.PutSection("Llm", body, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        File.Exists(writer.OverridesPath).Should().BeFalse();
    }

    [Fact]
    public async Task PutSection_Llm_ToolCallMaxDepthOutOfRange_Returns400()
    {
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");

        // ToolCallMaxDepth 99 > [Range(1,10)] — and it sits on a nested profile object, which
        // Validator.TryValidateObject does not reach on its own (LlmSettingsDto.Validate does).
        var body = JsonDocument.Parse(LlmBody(enableToolCalling: true, toolCallMaxDepth: 99)).RootElement;
        var result = await controller.PutSection("Llm", body, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        File.Exists(writer.OverridesPath).Should().BeFalse();
    }

    [Fact]
    public async Task PutSection_Authentication_HappyPath_PersistsLdapAndWindows()
    {
        var (controller, writer, audit, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Authentication");

        var body = JsonDocument.Parse(@"{
            ""LocalLoginMode"": ""BreakGlassOnly"",
            ""SessionAbsoluteLifetimeHours"": 8,
            ""MaxAuthorizationStalenessMinutes"": 15,
            ""Ldap"": {
                ""Enabled"": true,
                ""Server"": ""dc01.firma.local"",
                ""Endpoints"": [""dc01.firma.local:636"", ""dc02.firma.local:636""],
                ""Port"": 636,
                ""UseSsl"": true,
                ""BaseDn"": ""DC=firma,DC=local"",
                ""UpnSuffix"": ""firma.local"",
                ""BindTimeoutSeconds"": 5,
                ""ServiceBindDn"": ""CN=svc-ldap,OU=Services,DC=firma,DC=local"",
                ""ServicePassword"": ""svc-secret"",
                ""DirectorySyncIntervalMinutes"": 5,
                ""AllowedGroupSids"": [""S-1-5-21-1-2-3-4567""],
                ""GlobalRoleMappings"": [
                    { ""GroupSid"": ""S-1-5-21-1-2-3-4567"", ""Role"": ""Admin"" }
                ],
                ""JitUserDefaultRootRole"": ""FolderViewer""
            },
            ""Windows"": { ""Enabled"": true, ""AllowNtlmFallback"": false, ""NtlmDisabledByPolicy"": true }
        }").RootElement;

        var result = await controller.PutSection("Authentication", body, CancellationToken.None);
        result.Should().BeOfType<OkObjectResult>();

        var fileContent = File.ReadAllText(writer.OverridesPath);
        fileContent.Should().Contain("dc01.firma.local");
        fileContent.Should().Contain("S-1-5-21-1-2-3-4567");
        fileContent.Should().Contain("enc:v1:");
        fileContent.Should().NotContain("svc-secret",
            "service password must never persist as plaintext — the encrypted blob is the only valid representation");
        audit.Calls.Should().ContainSingle(c => c.Action == "SETTINGS_AUTHENTICATION_UPDATED");
    }

    [Fact]
    public async Task PutSection_Authentication_EncryptsBothScimRotationTokens()
    {
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Authentication");
        var current = new string('c', 32);
        var previous = new string('p', 32);
        var body = JsonDocument.Parse($$"""
        {
          "LocalLoginMode": "BreakGlassOnly",
          "Ldap": { "Enabled": false },
          "Windows": { "Enabled": false },
          "Oidc": {
            "Enabled": true,
            "Authority": "https://idp.example.test/tenant",
            "ClientId": "nodepilot",
            "ClientSecret": "oidc-secret",
            "AllowedGroupIds": ["nodepilot-users"]
          },
          "Scim": {
            "Enabled": true,
            "Authority": "https://idp.example.test/tenant",
            "BearerToken": "{{current}}",
            "PreviousBearerToken": "{{previous}}"
          }
        }
        """).RootElement;

        var result = await controller.PutSection("Authentication", body, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var file = File.ReadAllText(writer.OverridesPath);
        file.Should().Contain("PreviousBearerToken");
        file.Should().NotContain(current);
        file.Should().NotContain(previous);
        file.Split("enc:v1:", StringSplitOptions.None).Length.Should().BeGreaterThanOrEqualTo(4,
            "OIDC plus both SCIM tokens must be encrypted");
    }

    [Fact]
    public async Task PutSection_Authentication_LdapEnabled_MissingBaseDn_Returns400()
    {
        // Cross-field IValidatableObject guard: enabling LDAP without the connection
        // essentials must reject before persisting, otherwise the first login attempt
        // would crash on a null BaseDn.
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Authentication");

        var body = JsonDocument.Parse(@"{
            ""Ldap"": {
                ""Enabled"": true,
                ""Server"": ""dc01.firma.local"",
                ""Port"": 636,
                ""UseSsl"": true,
                ""BaseDn"": """",
                ""UpnSuffix"": ""firma.local"",
                ""BindTimeoutSeconds"": 5,
                ""GlobalRoleMappings"": []
            },
            ""Windows"": { ""Enabled"": false, ""AllowNtlmFallback"": false }
        }").RootElement;

        var result = await controller.PutSection("Authentication", body, CancellationToken.None);
        result.Should().BeOfType<BadRequestObjectResult>();
        File.Exists(writer.OverridesPath).Should().BeFalse();
    }

    [Fact]
    public async Task PutSection_Llm_HappyPath_PersistsEncryptedApiKey()
    {
        var (controller, writer, audit, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");

        var body = JsonDocument.Parse(LlmBody(apiKey: "\"sk-real-secret\"")).RootElement;
        var result = await controller.PutSection("Llm", body, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var fileContent = File.ReadAllText(writer.OverridesPath);
        fileContent.Should().Contain("enc:v1:");
        fileContent.Should().NotContain("sk-real-secret",
            "API keys persisted to the override file must always go through the secret protector");
        audit.Calls.Should().ContainSingle(c => c.Action == "SETTINGS_LLM_UPDATED");
    }

    [Fact]
    public async Task PutSection_Llm_TwoProfiles_PersistsBothKeyedById()
    {
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");

        var body = JsonDocument.Parse("""
            {
              "Enabled": true,
              "ActiveProfileId": "ollama",
              "Profiles": [
                { "Id": "openai", "Name": "OpenAI", "BaseUrl": "https://api.openai.com/v1", "Model": "gpt-4o-mini",
                  "MaxTokens": 4096, "TimeoutSeconds": 60, "EnableToolCalling": true, "ToolCallMaxDepth": 4, "ApiKey": "sk-one" },
                { "Id": "ollama", "Name": "Local Ollama", "BaseUrl": "http://localhost:11434/v1", "Model": "llama3",
                  "MaxTokens": 8192, "TimeoutSeconds": 600, "EnableToolCalling": false, "ToolCallMaxDepth": 6, "ApiKey": null }
              ]
            }
            """).RootElement;

        var result = await controller.PutSection("Llm", body, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var llm = JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!["Llm"]!.AsObject();
        llm["ActiveProfileId"]!.GetValue<string>().Should().Be("ollama");
        var profiles = llm["Profiles"]!.AsObject();
        profiles.Count.Should().Be(2);
        profiles["openai"]!["Model"]!.GetValue<string>().Should().Be("gpt-4o-mini");
        profiles["openai"]!["EnableToolCalling"]!.GetValue<bool>().Should().BeTrue();
        profiles["ollama"]!["TimeoutSeconds"]!.GetValue<int>().Should().Be(600);
        // Tool-calling is per profile: the second one keeps its own answer.
        profiles["ollama"]!["EnableToolCalling"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task PutSection_Llm_RenamedProfile_KeepsItsApiKey()
    {
        // The id is what the secret is matched by. Renaming (Name changes, Id doesn't) with the
        // unchanged-sentinel must preserve the stored ciphertext.
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");
        await controller.PutSection("Llm", JsonDocument.Parse(LlmBody(apiKey: "\"sk-original\"")).RootElement, CancellationToken.None);
        var persistedKey = JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!["Llm"]!["Profiles"]!["p1"]!["ApiKey"]!.GetValue<string>();

        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");
        var renamed = JsonDocument.Parse("""
            {
              "Enabled": true,
              "ActiveProfileId": "p1",
              "Profiles": [
                { "Id": "p1", "Name": "Renamed", "BaseUrl": "http://localhost:1234/v1", "Model": "gpt",
                  "MaxTokens": 4096, "TimeoutSeconds": 60, "EnableToolCalling": false, "ToolCallMaxDepth": 6,
                  "ApiKey": "__unchanged__" }
              ]
            }
            """).RootElement;

        var result = await controller.PutSection("Llm", renamed, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var profile = JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!["Llm"]!["Profiles"]!["p1"]!.AsObject();
        profile["Name"]!.GetValue<string>().Should().Be("Renamed");
        profile["ApiKey"]!.GetValue<string>().Should().Be(persistedKey, "the sentinel keeps the stored key across a rename");
    }

    [Fact]
    public async Task PutSection_Llm_ReorderedProfiles_DoNotSwapApiKeys()
    {
        // Regression guard for the reason profiles are keyed by id rather than by array index:
        // with index matching, dropping/reordering an entry would hand a profile someone else's
        // key.
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");
        await controller.PutSection("Llm", JsonDocument.Parse("""
            {
              "Enabled": true, "ActiveProfileId": "a",
              "Profiles": [
                { "Id": "a", "Name": "A", "BaseUrl": "https://a.local/v1", "Model": "m", "MaxTokens": 4096,
                  "TimeoutSeconds": 60, "EnableToolCalling": false, "ToolCallMaxDepth": 6, "ApiKey": "key-a" },
                { "Id": "b", "Name": "B", "BaseUrl": "https://b.local/v1", "Model": "m", "MaxTokens": 4096,
                  "TimeoutSeconds": 60, "EnableToolCalling": false, "ToolCallMaxDepth": 6, "ApiKey": "key-b" }
              ]
            }
            """).RootElement, CancellationToken.None);
        var before = JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!["Llm"]!["Profiles"]!.AsObject();
        var keyA = before["a"]!["ApiKey"]!.GetValue<string>();
        var keyB = before["b"]!["ApiKey"]!.GetValue<string>();
        keyA.Should().NotBe(keyB);

        // Same profiles, opposite order, both with the sentinel.
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");
        await controller.PutSection("Llm", JsonDocument.Parse("""
            {
              "Enabled": true, "ActiveProfileId": "a",
              "Profiles": [
                { "Id": "b", "Name": "B", "BaseUrl": "https://b.local/v1", "Model": "m", "MaxTokens": 4096,
                  "TimeoutSeconds": 60, "EnableToolCalling": false, "ToolCallMaxDepth": 6, "ApiKey": "__unchanged__" },
                { "Id": "a", "Name": "A", "BaseUrl": "https://a.local/v1", "Model": "m", "MaxTokens": 4096,
                  "TimeoutSeconds": 60, "EnableToolCalling": false, "ToolCallMaxDepth": 6, "ApiKey": "__unchanged__" }
              ]
            }
            """).RootElement, CancellationToken.None);

        var after = JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!["Llm"]!["Profiles"]!.AsObject();
        after["a"]!["ApiKey"]!.GetValue<string>().Should().Be(keyA);
        after["b"]!["ApiKey"]!.GetValue<string>().Should().Be(keyB);
    }

    [Fact]
    public async Task PutSection_Llm_MaskLiteralAsApiKey_KeepsStoredKey_DoesNotPersistTheMask()
    {
        // A client that PUTs back what GET returned sends "********". Encrypting that literal as
        // the new key would silently destroy the real one — it must read as "unchanged" instead.
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");
        await controller.PutSection("Llm", JsonDocument.Parse(LlmBody(apiKey: "\"sk-real-secret\"")).RootElement, CancellationToken.None);
        var persistedKey = JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!["Llm"]!["Profiles"]!["p1"]!["ApiKey"]!.GetValue<string>();

        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");
        var result = await controller.PutSection("Llm", JsonDocument.Parse(LlmBody(apiKey: "\"********\"")).RootElement, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var stored = JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!["Llm"]!["Profiles"]!["p1"]!["ApiKey"]!.GetValue<string>();
        stored.Should().Be(persistedKey);
        // The passthrough protector would have produced "ENC:********" had the mask been treated as
        // a value.
        File.ReadAllText(writer.OverridesPath).Should().NotContain("ENC:********");
    }

    [Fact]
    public async Task PutSection_Llm_ClearingApiKey_PersistsNull()
    {
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");
        await controller.PutSection("Llm", JsonDocument.Parse(LlmBody(apiKey: "\"sk-real-secret\"")).RootElement, CancellationToken.None);

        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");
        await controller.PutSection("Llm", JsonDocument.Parse(LlmBody(apiKey: "null")).RootElement, CancellationToken.None);

        JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!["Llm"]!["Profiles"]!["p1"]!["ApiKey"]
            .Should().BeNull();
    }

    [Fact]
    public async Task PutSection_Llm_AuditDiff_RedactsEveryProfileApiKey()
    {
        var (controller, writer, audit, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");

        var body = JsonDocument.Parse("""
            {
              "Enabled": true, "ActiveProfileId": "a",
              "Profiles": [
                { "Id": "a", "Name": "A", "BaseUrl": "https://a.local/v1", "Model": "m", "MaxTokens": 4096,
                  "TimeoutSeconds": 60, "EnableToolCalling": false, "ToolCallMaxDepth": 6, "ApiKey": "sk-alpha" },
                { "Id": "b", "Name": "B", "BaseUrl": "https://b.local/v1", "Model": "m", "MaxTokens": 4096,
                  "TimeoutSeconds": 60, "EnableToolCalling": false, "ToolCallMaxDepth": 6, "ApiKey": "sk-beta" }
              ]
            }
            """).RootElement;
        await controller.PutSection("Llm", body, CancellationToken.None);

        var details = audit.Calls.Single(c => c.Action == "SETTINGS_LLM_UPDATED").Details!;
        details.Should().NotContain("sk-alpha").And.NotContain("sk-beta");
        var after = JsonNode.Parse(details)!["after"]!["Profiles"]!.AsObject();
        after["a"]!["ApiKey"]!.GetValue<string>().Should().Be("***");
        after["b"]!["ApiKey"]!.GetValue<string>().Should().Be("***");
    }

    [Fact]
    public async Task PutSection_Llm_DroppingABaseConfigProfile_Returns400_NotDeletable()
    {
        // The runtime overrides file is one configuration provider among several and the merge is
        // additive: a profile defined in appsettings.json would reappear on the next reload, so the
        // save must reject the delete instead of silently accepting one that doesn't delete.
        var (controller, writer, _, _) = NewController(initialLlm: LlmTestOptions.WithProfile(id: "baked"));
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");

        // The payload omits "baked" entirely.
        var result = await controller.PutSection("Llm", JsonDocument.Parse(LlmBody()).RootElement, CancellationToken.None);

        var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
        bad.Value!.GetType().GetProperty("code")!.GetValue(bad.Value).Should().Be("LLM_PROFILE_NOT_DELETABLE");
        File.Exists(writer.OverridesPath).Should().BeFalse();
    }

    [Fact]
    public async Task PutSection_Llm_DroppingARuntimeOwnedProfile_Succeeds()
    {
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");
        await controller.PutSection("Llm", JsonDocument.Parse("""
            {
              "Enabled": true, "ActiveProfileId": "a",
              "Profiles": [
                { "Id": "a", "Name": "A", "BaseUrl": "https://a.local/v1", "Model": "m", "MaxTokens": 4096,
                  "TimeoutSeconds": 60, "EnableToolCalling": false, "ToolCallMaxDepth": 6, "ApiKey": null },
                { "Id": "b", "Name": "B", "BaseUrl": "https://b.local/v1", "Model": "m", "MaxTokens": 4096,
                  "TimeoutSeconds": 60, "EnableToolCalling": false, "ToolCallMaxDepth": 6, "ApiKey": null }
              ]
            }
            """).RootElement, CancellationToken.None);

        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");
        var result = await controller.PutSection("Llm", JsonDocument.Parse("""
            {
              "Enabled": true, "ActiveProfileId": "a",
              "Profiles": [
                { "Id": "a", "Name": "A", "BaseUrl": "https://a.local/v1", "Model": "m", "MaxTokens": 4096,
                  "TimeoutSeconds": 60, "EnableToolCalling": false, "ToolCallMaxDepth": 6, "ApiKey": "__unchanged__" }
              ]
            }
            """).RootElement, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var remaining = JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!["Llm"]!["Profiles"]!.AsObject();
        remaining.Count.Should().Be(1);
        remaining.ContainsKey("a").Should().BeTrue();
    }

    [Fact]
    public async Task PutSection_Llm_InvalidBaseUrlOnSecondProfile_ReportsIndexedFieldName()
    {
        // Validator.TryValidateObject does not recurse into collection elements — without the
        // explicit per-profile pass in LlmSettingsDto.Validate, [Url] here would be dead metadata.
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");

        var body = JsonDocument.Parse("""
            {
              "Enabled": true, "ActiveProfileId": "a",
              "Profiles": [
                { "Id": "a", "Name": "A", "BaseUrl": "https://a.local/v1", "Model": "m", "MaxTokens": 4096,
                  "TimeoutSeconds": 60, "EnableToolCalling": false, "ToolCallMaxDepth": 6, "ApiKey": null },
                { "Id": "b", "Name": "B", "BaseUrl": "not-a-url", "Model": "m", "MaxTokens": 4096,
                  "TimeoutSeconds": 60, "EnableToolCalling": false, "ToolCallMaxDepth": 6, "ApiKey": null }
              ]
            }
            """).RootElement;
        var result = await controller.PutSection("Llm", body, CancellationToken.None);

        var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
        JsonSerializer.Serialize(bad.Value).Should().Contain("Profiles[1].BaseUrl");
        File.Exists(writer.OverridesPath).Should().BeFalse();
    }

    [Theory]
    [InlineData("Not A Slug")]   // spaces/uppercase aren't valid config key segments
    [InlineData("-leading")]
    [InlineData("")]
    public async Task PutSection_Llm_InvalidProfileId_Returns400(string profileId)
    {
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");

        var body = JsonDocument.Parse(LlmBody(profileId: profileId, activeProfileId: profileId)).RootElement;
        var result = await controller.PutSection("Llm", body, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        File.Exists(writer.OverridesPath).Should().BeFalse();
    }

    [Fact]
    public async Task PutSection_Llm_DuplicateProfileName_Returns400()
    {
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");

        var body = JsonDocument.Parse("""
            {
              "Enabled": true, "ActiveProfileId": "a",
              "Profiles": [
                { "Id": "a", "Name": "Same", "BaseUrl": "https://a.local/v1", "Model": "m", "MaxTokens": 4096,
                  "TimeoutSeconds": 60, "EnableToolCalling": false, "ToolCallMaxDepth": 6, "ApiKey": null },
                { "Id": "b", "Name": "same", "BaseUrl": "https://b.local/v1", "Model": "m", "MaxTokens": 4096,
                  "TimeoutSeconds": 60, "EnableToolCalling": false, "ToolCallMaxDepth": 6, "ApiKey": null }
              ]
            }
            """).RootElement;
        var result = await controller.PutSection("Llm", body, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task PutSection_Llm_EnabledWithUnknownActiveProfile_Returns400()
    {
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");

        var body = JsonDocument.Parse(LlmBody(profileId: "p1", activeProfileId: "gone")).RootElement;
        var result = await controller.PutSection("Llm", body, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        File.Exists(writer.OverridesPath).Should().BeFalse();
    }

    [Fact]
    public async Task PutSection_Llm_DisabledWithNoProfiles_Succeeds()
    {
        // Turning the integration off must always be possible, even from a broken profile state.
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");

        var body = JsonDocument.Parse("""{ "Enabled": false, "ActiveProfileId": "", "Profiles": [] }""").RootElement;
        var result = await controller.PutSection("Llm", body, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!["Llm"]!["Enabled"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public void GetSection_Llm_ConfigKeysCoverEveryProfile()
    {
        // The key set is recomputed per request — it's what feeds the UI's per-field env badges.
        var llm = LlmTestOptions.WithProfile(id: "alpha");
        llm.Profiles["beta"] = new LlmProfileOptions { Name = "Beta", BaseUrl = "http://b/v1", Model = "m" };
        var (controller, _, _, _) = NewController(initialLlm: llm);

        var result = controller.GetSection("Llm") as OkObjectResult;
        var sources = result!.Value!.GetType().GetProperty("EffectiveSource")!
            .GetValue(result.Value) as IReadOnlyDictionary<string, string>;

        sources.Should().ContainKey("Llm:ActiveProfileId");
        sources.Should().ContainKey("Llm:Profiles:alpha:BaseUrl");
        sources.Should().ContainKey("Llm:Profiles:beta:ApiKey");
        // The proxy block is section-level, so its keys are present regardless of the profiles.
        sources.Should().ContainKey("Llm:Proxy:Mode");
        sources.Should().ContainKey("Llm:Proxy:Address");
        sources.Should().ContainKey("Llm:Proxy:Password");
    }

    [Fact]
    public void GetSection_Llm_MasksProxyPassword_AndReportsModeLowerCased()
    {
        var llm = LlmTestOptions.WithProfile();
        llm.Proxy = new LlmProxyOptions
        {
            Mode = LlmProxyMode.Custom,
            Address = "http://proxy.corp.local:8080",
            BypassList = ["localhost"],
            Username = "svc",
            Password = "proxy-secret",
        };
        var (controller, _, _, _) = NewController(initialLlm: llm);

        var result = controller.GetSection("Llm") as OkObjectResult;
        var payload = result!.Value!.GetType().GetProperty("Payload")!.GetValue(result.Value) as LlmSettingsDto;

        // Masking matters twice over: this payload is also what SettingsKnowledgeReader hands the
        // LLM as context.
        payload!.Proxy.Password.Should().Be("********");
        payload.Proxy.Password.Should().NotBe("proxy-secret");
        payload.Proxy.Mode.Should().Be("custom");
        payload.Proxy.Address.Should().Be("http://proxy.corp.local:8080");
        payload.Proxy.BypassList.Should().Equal("localhost");
        payload.Proxy.Username.Should().Be("svc");
    }

    [Fact]
    public void GetSection_Llm_NoProxyConfigured_ReportsOff()
    {
        var (controller, _, _, _) = NewController(initialLlm: LlmTestOptions.WithProfile());

        var result = controller.GetSection("Llm") as OkObjectResult;
        var payload = result!.Value!.GetType().GetProperty("Payload")!.GetValue(result.Value) as LlmSettingsDto;

        payload!.Proxy.Mode.Should().Be("off");
        payload.Proxy.Password.Should().BeNull();
    }

    [Fact]
    public async Task PutSection_Llm_PersistsProxy_AndEncryptsItsPassword()
    {
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");

        var body = JsonDocument.Parse(LlmBody(proxy: """
            "Proxy": { "Mode": "custom", "Address": "http://proxy.corp.local:8080",
                       "BypassList": ["localhost", "*.intern"], "Username": "svc",
                       "Password": "proxy-secret", "UseDefaultCredentials": false },
            """)).RootElement;

        var result = await controller.PutSection("Llm", body, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var fileContent = File.ReadAllText(writer.OverridesPath);
        fileContent.Should().NotContain("proxy-secret",
            "the proxy password must go through the secret protector like every other settings secret");

        var proxy = JsonNode.Parse(fileContent)!["Llm"]!["Proxy"]!.AsObject();
        // Persisted in the enum's own casing so a hand-read config file matches LlmProxyMode.
        proxy["Mode"]!.GetValue<string>().Should().Be("Custom");
        proxy["Address"]!.GetValue<string>().Should().Be("http://proxy.corp.local:8080");
        proxy["BypassList"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal("localhost", "*.intern");
        proxy["Username"]!.GetValue<string>().Should().Be("svc");
        proxy["Password"]!.GetValue<string>().Should().StartWith("enc:v1:");
    }

    [Fact]
    public async Task PutSection_Llm_UnchangedProxyPassword_KeepsTheStoredValue()
    {
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");
        await controller.PutSection("Llm", JsonDocument.Parse(LlmBody(proxy: """
            "Proxy": { "Mode": "custom", "Address": "http://p:8080", "BypassList": [],
                       "Username": "svc", "Password": "original", "UseDefaultCredentials": false },
            """)).RootElement, CancellationToken.None);
        var stored = JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!["Llm"]!["Proxy"]!["Password"]!.GetValue<string>();

        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");
        await controller.PutSection("Llm", JsonDocument.Parse(LlmBody(proxy: """
            "Proxy": { "Mode": "custom", "Address": "http://p:8080", "BypassList": [],
                       "Username": "svc", "Password": "__unchanged__", "UseDefaultCredentials": false },
            """)).RootElement, CancellationToken.None);

        JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!["Llm"]!["Proxy"]!["Password"]!
            .GetValue<string>().Should().Be(stored);
    }

    [Fact]
    public async Task PutSection_Llm_ProxyCustomWithoutAddress_Returns400_NoFileWrite()
    {
        // Two layers reject this — the DTO's own Validate and the boot validator running against
        // the simulated merged config. Either way the operator finds out before the restart does.
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");

        var body = JsonDocument.Parse(LlmBody(proxy: """
            "Proxy": { "Mode": "custom", "Address": "", "BypassList": [],
                       "Username": null, "Password": null, "UseDefaultCredentials": false },
            """)).RootElement;

        var result = await controller.PutSection("Llm", body, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        File.Exists(writer.OverridesPath).Should().BeFalse();
    }

    [Fact]
    public async Task PutSection_Llm_UnknownProxyMode_Returns400()
    {
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");

        var body = JsonDocument.Parse(LlmBody(proxy: """
            "Proxy": { "Mode": "sometimes", "Address": "", "BypassList": [],
                       "Username": null, "Password": null, "UseDefaultCredentials": false },
            """)).RootElement;

        (await controller.PutSection("Llm", body, CancellationToken.None))
            .Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task PutSection_Llm_WithoutProxyBlock_DefaultsToOff()
    {
        // Every pre-existing payload shape omits Proxy entirely; it must stay valid and mean
        // "no proxy" rather than failing the [Required] on the nested object.
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Llm");

        var result = await controller.PutSection("Llm", JsonDocument.Parse(LlmBody()).RootElement, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!["Llm"]!["Proxy"]!["Mode"]!
            .GetValue<string>().Should().Be("Off");
    }

    [Fact]
    public void GetSection_Unknown_ReturnsNotFound()
    {
        var (controller, _, _, _) = NewController();
        var result = controller.GetSection("BogusSection");
        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public void GetSection_Smtp_MasksPassword_WhenSet()
    {
        var (controller, _, _, _) = NewController(new SmtpOptions { Host = "h", Port = 25, From = "a@b.c", Password = "secret123" });
        var result = controller.GetSection("Smtp") as OkObjectResult;
        result.Should().NotBeNull();
        var payload = result!.Value!.GetType().GetProperty("Payload")!.GetValue(result.Value) as SmtpSettingsDto;
        payload!.Password.Should().Be("********",
            "secrets must never leave the server in plaintext — even an admin shouldn't see persisted passwords in the read response");
    }

    [Fact]
    public void GetSection_Smtp_PasswordNull_WhenUnset()
    {
        var (controller, _, _, _) = NewController(new SmtpOptions { Host = "h", From = "a@b.c", Password = null });
        var result = controller.GetSection("Smtp") as OkObjectResult;
        var payload = result!.Value!.GetType().GetProperty("Payload")!.GetValue(result.Value) as SmtpSettingsDto;
        payload!.Password.Should().BeNull("no value configured → respond with null so the UI shows the 'no password' state, not 'asterisks'");
    }

    [Fact]
    public async Task PutSection_MissingIfMatch_Returns428()
    {
        var (controller, _, _, _) = NewController();
        var body = JsonDocument.Parse("{\"Host\":\"new.example.com\",\"Port\":587,\"From\":\"a@b.c\"}").RootElement;
        var result = await controller.PutSection("Smtp", body, CancellationToken.None);
        var status = result as ObjectResult;
        status!.StatusCode.Should().Be(StatusCodes.Status428PreconditionRequired);
    }

    [Fact]
    public async Task PutSection_WrongIfMatch_Returns412_WithCurrentSnapshot()
    {
        var (controller, _, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = "\"definitely-wrong-etag\"";
        var body = JsonDocument.Parse("{\"Host\":\"new.example.com\",\"Port\":587,\"From\":\"a@b.c\"}").RootElement;
        var result = await controller.PutSection("Smtp", body, CancellationToken.None);
        var status = result as ObjectResult;
        status!.StatusCode.Should().Be(StatusCodes.Status412PreconditionFailed);
        var anonymous = status.Value!.GetType().GetProperty("current")!.GetValue(status.Value);
        anonymous.Should().NotBeNull("412 must return the current snapshot so the UI can render a three-way merge");
    }

    [Fact]
    public async Task PutSection_InvalidPayload_Returns400()
    {
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Smtp");
        var body = JsonDocument.Parse("{\"Host\":\"\",\"Port\":99999,\"From\":\"not-an-email\"}").RootElement;
        var result = await controller.PutSection("Smtp", body, CancellationToken.None);
        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task PutSection_HotReloadableSection_PersistsAndAudits_NoRestartMarker()
    {
        var (controller, writer, audit, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Smtp");

        var body = JsonDocument.Parse("{\"Host\":\"new.example.com\",\"Port\":587,\"From\":\"sender@example.com\",\"Username\":\"u\",\"Password\":\"plaintext-secret\"}").RootElement;
        var result = await controller.PutSection("Smtp", body, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        // File contents reflect the new values, with the password encrypted (enc:v1: prefix).
        var fileContent = File.ReadAllText(writer.OverridesPath);
        fileContent.Should().Contain("new.example.com");
        fileContent.Should().Contain("enc:v1:");
        fileContent.Should().NotContain("plaintext-secret",
            "the persisted file must never carry the plaintext secret; the audit log must not either");

        // Audit entry with the right code, redacted diff.
        audit.Calls.Should().ContainSingle()
            .Which.Action.Should().Be("SETTINGS_SMTP_UPDATED");
        audit.Calls[0].Details.Should().NotBeNullOrEmpty().And.NotContain("plaintext-secret");
        audit.Calls[0].Details.Should().Contain("\"***\"",
            "the redacted diff must use *** for secret fields, not the encrypted ciphertext (still sensitive in spirit)");

        // No restart marker — SMTP is hot-reloadable (SmtpNotificationSink + EmailActivity read
        // IOptionsMonitor<SmtpOptions>.CurrentValue per send), so the save takes effect
        // immediately.
        var status = writer.ReadStatus();
        status.RestartRequired.Should().BeFalse();
        status.RestartRequiredFor.Should().NotContain("Smtp");
    }

    [Fact]
    public async Task PutSection_RestartRequiredSection_MarksRestart()
    {
        // Counterpart to the hot-reloadable case: a section whose consumers are boot-frozen
        // (the ExecutionDispatchWorker pool is built once at boot) must still write
        // the restart marker so the UI surfaces the orange banner.
        var (controller, writer, audit, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("ExecutionDispatch");

        var body = JsonDocument.Parse("{\"workerCount\":128}").RootElement;
        var result = await controller.PutSection("ExecutionDispatch", body, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var fileContent = File.ReadAllText(writer.OverridesPath);
        fileContent.Should().Contain("\"WorkerCount\": 128");

        audit.Calls.Should().ContainSingle()
            .Which.Action.Should().Be("SETTINGS_EXECUTIONDISPATCH_UPDATED");

        var status = writer.ReadStatus();
        status.RestartRequired.Should().BeTrue();
        status.RestartRequiredFor.Should().Contain("ExecutionDispatch");
    }

    [Fact]
    public async Task PutSection_ClearPassword_PersistsExplicitJsonNull_ShadowsBaseProvider()
    {
        // A UI Clear must shadow the lower configuration layers, not just remove the
        // override row. Without this, an appsettings.json-defined password would
        // silently become effective again on the next reload.
        var (controller, writer, _, _) = NewController(
            initialSmtp: new SmtpOptions { Host = "h", Port = 25, From = "a@b.c", Password = "base-pass" });

        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Smtp");
        var body = JsonDocument.Parse(
            "{\"Host\":\"h\",\"Port\":25,\"From\":\"a@b.c\",\"Password\":null}"
        ).RootElement;
        var result = await controller.PutSection("Smtp", body, CancellationToken.None);
        result.Should().BeOfType<OkObjectResult>();

        // File must contain an explicit `"Password": null`, not a missing key.
        var fileJson = JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!.AsObject();
        var smtpSection = fileJson["Smtp"]!.AsObject();
        smtpSection.ContainsKey("Password").Should().BeTrue(
            "Clear must persist an explicit null override — without the key, appsettings.json's Password would silently reactivate");
        smtpSection["Password"].Should().BeNull("the explicit null is what shadows the lower-layer config");

        // Response payload renders the cleared field as null (no value), not "********".
        var fresh = ((OkObjectResult)result).Value!.GetType().GetProperty("Payload")!.GetValue(((OkObjectResult)result).Value) as SmtpSettingsDto;
        fresh!.Password.Should().BeNull(
            "the read-side must treat explicit-null and absent identically — both render as 'no value configured'");
    }

    [Fact]
    public async Task PutSection_EnvLockedField_StrippedFromPersistedSection()
    {
        // Even if the UI submits a value for an env/cli-locked field (e.g. because the
        // form re-sends the whole section payload), the server must drop that key
        // before write. Otherwise the runtime file accumulates stale shadow values
        // that re-activate if the env var is later unset.
        var (_, writer, _, cfg) = NewController();

        // Layer an env-source provider over the in-memory config so the EffectiveSource
        // detector classifies Smtp:Host as "env" — without doing this the detector
        // would label everything as "default" and the strip would be a no-op.
        const string envPrefix = "ADMIN_SETTINGS_TEST_";
        const string envKey = envPrefix + "Smtp__Host";
        Environment.SetEnvironmentVariable(envKey, "env-wins.example.com");
        try
        {
            // Rebuild the controller against a config root that observes the env-var.
            var probe = new SettingsTestProbe(NullLogger<SettingsTestProbe>.Instance, new FakeLlmClientFactory());
            var envCfg = new ConfigurationBuilder()
                .AddInMemoryCollection(cfg.AsEnumerable())
                .AddEnvironmentVariables(envPrefix)
                .Build();
            var ctrl = new AdminSettingsController(
                writer, envCfg, new PassthroughProtector(),
                NoopAuditWriter.Instance, probe,
                new StaticOptionsMonitor<SmtpOptions>(new SmtpOptions()),
                new StaticOptionsMonitor<LlmOptions>(new LlmOptions()),
                new StaticOptionsMonitor<RetentionOptions>(new RetentionOptions()),
                new StaticOptionsMonitor<LdapOptions>(new LdapOptions()),
                new StaticOptionsMonitor<WindowsAuthOptions>(new WindowsAuthOptions()),
                new StaticOptionsMonitor<NodePilotTelemetryOptions>(new NodePilotTelemetryOptions()),
                new StaticOptionsMonitor<AiKnowledgeOptions>(new AiKnowledgeOptions()),
                new NoopClusterState());
            ctrl.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            ctrl.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Smtp");

            // Operator submits a host value — env var should win at runtime and the
            // host field should be absent from the persisted file.
            var body = JsonDocument.Parse(
                "{\"Host\":\"ui-shadow\",\"Port\":2525,\"From\":\"a@b.c\",\"Password\":null}"
            ).RootElement;
            var result = await ctrl.PutSection("Smtp", body, CancellationToken.None);
            result.Should().BeOfType<OkObjectResult>();

            var fileJson = JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!.AsObject();
            var smtpSection = fileJson["Smtp"]!.AsObject();
            smtpSection.ContainsKey("Host").Should().BeFalse(
                "env-locked Smtp:Host must NOT be persisted — otherwise a later env-var removal would silently reactivate this stale ui-shadow value");
            // Non-env keys still persist normally.
            smtpSection["Port"]!.GetValue<int>().Should().Be(2525);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envKey, null);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // One regression test per section so a future change that breaks the DTO
    // round-trip surfaces immediately. Validation edges and secret round-trips
    // are covered by the dedicated tests above; these are the "did anyone break
    // the happy path" guards.
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task PutSection_EnvLockedExternalTriggerArray_IsNotPersistedAsDormantScope()
    {
        var (_, writer, _, cfg) = NewController();
        var envPrefix = "ADMIN_SCOPE_TEST_" + Guid.NewGuid().ToString("N") + "_";
        var envKey = envPrefix + "ExternalTrigger__AllowedWorkflowIds__0";
        Environment.SetEnvironmentVariable(envKey, Guid.NewGuid().ToString());
        try
        {
            var envCfg = new ConfigurationBuilder()
                .AddInMemoryCollection(cfg.AsEnumerable())
                .AddEnvironmentVariables(envPrefix)
                .Build();
            var probe = new SettingsTestProbe(NullLogger<SettingsTestProbe>.Instance, new FakeLlmClientFactory());
            var controller = new AdminSettingsController(
                writer, envCfg, new PassthroughProtector(),
                NoopAuditWriter.Instance, probe,
                new StaticOptionsMonitor<SmtpOptions>(new SmtpOptions()),
                new StaticOptionsMonitor<LlmOptions>(new LlmOptions()),
                new StaticOptionsMonitor<RetentionOptions>(new RetentionOptions()),
                new StaticOptionsMonitor<LdapOptions>(new LdapOptions()),
                new StaticOptionsMonitor<WindowsAuthOptions>(new WindowsAuthOptions()),
                new StaticOptionsMonitor<NodePilotTelemetryOptions>(new NodePilotTelemetryOptions()),
                new StaticOptionsMonitor<AiKnowledgeOptions>(new AiKnowledgeOptions()),
                new NoopClusterState());
            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("ExternalTrigger");

            var body = JsonSerializer.SerializeToElement(new ExternalTriggerSettingsDto
            {
                ApiKey = null,
                AllowedWorkflowIds = [Guid.NewGuid()],
            });
            (await controller.PutSection("ExternalTrigger", body, CancellationToken.None))
                .Should().BeOfType<OkObjectResult>();

            var section = JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!
                ["ExternalTrigger"]!.AsObject();
            section.ContainsKey("AllowedWorkflowIds").Should().BeFalse(
                "an env-owned array must not leave a dormant UI scope that activates when the env var is removed");
        }
        finally
        {
            Environment.SetEnvironmentVariable(envKey, null);
        }
    }

    [Fact]
    public async Task PutSection_Logging_HappyPath_PersistsFormatAndLevels()
    {
        var (controller, writer, audit, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Logging");

        var body = JsonDocument.Parse(@"{
            ""Format"": ""ecs-json"",
            ""LogLevel"": {
                ""Default"": ""Information"",
                ""Microsoft.AspNetCore"": ""Warning"",
                ""Microsoft.EntityFrameworkCore.Database.Command"": ""Warning"",
                ""Microsoft.EntityFrameworkCore.Database.Connection"": ""Warning"",
                ""Microsoft.EntityFrameworkCore.Infrastructure"": ""Warning""
            },
            ""StepDetail"": { ""Enabled"": true, ""MaxOutputChars"": 5000 },
            ""File"": { ""RetainedFileCountLimit"": 14, ""FileSizeLimitBytes"": 209715200, ""Async"": true },
            ""Redaction"": { ""Enabled"": true }
        }").RootElement;
        var result = await controller.PutSection("Logging", body, CancellationToken.None);
        result.Should().BeOfType<OkObjectResult>();

        var file = File.ReadAllText(writer.OverridesPath);
        file.Should().Contain("ecs-json");
        file.Should().Contain("Information");
        audit.Calls.Should().ContainSingle(c => c.Action == "SETTINGS_LOGGING_UPDATED");
    }

    [Fact]
    public async Task PutSection_OpenTelemetry_HappyPath_EncryptsAndMasksAllSecrets()
    {
        var (controller, writer, audit, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("OpenTelemetry");

        var body = JsonDocument.Parse(@"{
            ""Enabled"": true,
            ""ServiceName"": ""np-test"",
            ""Environment"": ""prod"",
            ""RedactHostnames"": true,
            ""MetricExportIntervalSeconds"": 60,
            ""Otlp"": { ""Endpoint"": ""https://otlp.example.com:4317"", ""Protocol"": ""grpc"", ""Headers"": ""X-Collector-Credential=otlp-header-plaintext"", ""BrowserEndpoint"": """" },
            ""Sampling"": { ""Mode"": ""ParentBasedTraceIdRatio"", ""Ratio"": 0.5 },
            ""Exporters"": { ""Traces"": true, ""Metrics"": true, ""Logs"": false, ""PrometheusScrape"": true, ""PrometheusScrapeAllowAnonymous"": false },
            ""TraceUi"": { ""UrlTemplate"": ""https://tempo/trace/{traceId}"", ""BackendName"": ""Tempo"" },
            ""Prometheus"": {
                ""QueryEndpoint"": ""https://prom.example.com"",
                ""Username"": ""scraper"",
                ""Password"": ""prom-pass-plaintext"",
                ""BearerToken"": ""bearer-plaintext"",
                ""TimeoutSeconds"": 15
            }
        }").RootElement;
        var result = await controller.PutSection("OpenTelemetry", body, CancellationToken.None);
        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var response = ok.Value.Should().BeOfType<SettingsSectionResponse<object>>().Subject;
        var responsePayload = response.Payload.Should().BeOfType<OpenTelemetrySettingsDto>().Subject;
        responsePayload.Otlp.Headers.Should().Be(SettingsSchema.MaskedSecretDisplay);

        var file = File.ReadAllText(writer.OverridesPath);
        // Both secrets must encrypt — never persist plaintext.
        file.Should().Contain("enc:v1:");
        file.Should().NotContain("otlp-header-plaintext");
        file.Should().NotContain("prom-pass-plaintext");
        file.Should().NotContain("bearer-plaintext");
        var auditCall = audit.Calls.Should().ContainSingle(c => c.Action == "SETTINGS_OPENTELEMETRY_UPDATED").Subject;
        auditCall.Details.Should().NotContain("otlp-header-plaintext");
        auditCall.Details.Should().Contain("\"Headers\":\"***\"");
    }

    [Fact]
    public void GetSection_OpenTelemetry_MasksConfiguredOtlpHeaders()
    {
        var telemetry = new NodePilotTelemetryOptions
        {
            Otlp = new NodePilotTelemetryOptions.OtlpOptions
            {
                Headers = "X-Collector-Credential=never-return-this",
            },
        };
        var (controller, _, _, _) = NewController(initialTelemetry: telemetry);

        var ok = controller.GetSection("OpenTelemetry").Should().BeOfType<OkObjectResult>().Subject;
        var response = ok.Value.Should().BeOfType<SettingsSectionResponse<object>>().Subject;
        var payload = response.Payload.Should().BeOfType<OpenTelemetrySettingsDto>().Subject;

        payload.Otlp.Headers.Should().Be(SettingsSchema.MaskedSecretDisplay);
    }

    [Fact]
    public async Task PutSection_OpenTelemetry_MaskedOtlpHeaders_PreservesCiphertext()
    {
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("OpenTelemetry");
        await controller.PutSection(
            "OpenTelemetry",
            OpenTelemetryPayload("X-Custom-Collector-Token=first-secret"),
            CancellationToken.None);
        var firstCiphertext = writer.ReadOrEmpty()["OpenTelemetry"]!["Otlp"]!["Headers"]!.GetValue<string>();

        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("OpenTelemetry");
        var result = await controller.PutSection(
            "OpenTelemetry",
            OpenTelemetryPayload(SettingsSchema.MaskedSecretDisplay, "np-renamed"),
            CancellationToken.None);
        var secondCiphertext = writer.ReadOrEmpty()["OpenTelemetry"]!["Otlp"]!["Headers"]!.GetValue<string>();

        result.Should().BeOfType<OkObjectResult>();
        secondCiphertext.Should().Be(firstCiphertext);
    }

    [Fact]
    public async Task PutSection_OpenTelemetry_MaskedLegacyPlaintextOtlpHeaders_MigratesToCiphertext()
    {
        const string legacySecret = "X-Legacy-Collector-Key=legacy-plaintext-value";
        var (controller, writer, _, _) = NewController();
        writer.MutateAndWrite(root => root["OpenTelemetry"] = new JsonObject
        {
            ["Otlp"] = new JsonObject { ["Headers"] = legacySecret },
        });
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("OpenTelemetry");

        var result = await controller.PutSection(
            "OpenTelemetry",
            OpenTelemetryPayload(SettingsSchema.MaskedSecretDisplay),
            CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var file = File.ReadAllText(writer.OverridesPath);
        file.Should().Contain(EncryptingJsonConfigurationProvider.EncryptedValuePrefix);
        file.Should().NotContain(legacySecret);
    }

    [Fact]
    public async Task PutSection_OpenTelemetry_EmptyGrafanaBaseUrl_IsAccepted()
    {
        // GrafanaBaseUrl is an optional drill-down link; empty is the canonical "not
        // configured" value and the admin UI posts it on every save. The field must accept
        // an empty string, not just a valid URL, or the section becomes unsavable on a
        // fresh install.
        var (controller, writer, audit, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("OpenTelemetry");

        var body = JsonDocument.Parse(@"{
            ""Enabled"": true,
            ""ServiceName"": ""np-test"",
            ""Environment"": ""prod"",
            ""RedactHostnames"": true,
            ""MetricExportIntervalSeconds"": 60,
            ""Otlp"": { ""Endpoint"": ""https://otlp.example.com:4317"", ""Protocol"": ""grpc"", ""Headers"": """", ""BrowserEndpoint"": """" },
            ""Sampling"": { ""Mode"": ""ParentBasedTraceIdRatio"", ""Ratio"": 0.5 },
            ""Exporters"": { ""Traces"": true, ""Metrics"": true, ""Logs"": false, ""PrometheusScrape"": false, ""PrometheusScrapeAllowAnonymous"": false },
            ""TraceUi"": { ""UrlTemplate"": """", ""BackendName"": ""Tempo"" },
            ""Prometheus"": { ""QueryEndpoint"": """", ""Username"": """", ""TimeoutSeconds"": 10 },
            ""GrafanaBaseUrl"": """"
        }").RootElement;

        var result = await controller.PutSection("OpenTelemetry", body, CancellationToken.None);
        result.Should().BeOfType<OkObjectResult>();
        audit.Calls.Should().ContainSingle(c => c.Action == "SETTINGS_OPENTELEMETRY_UPDATED");
    }

    [Fact]
    public async Task PutSection_Stats_HappyPath_PersistsBothFields()
    {
        var (controller, writer, audit, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Stats");
        var body = JsonDocument.Parse("{\"RefreshIntervalMinutes\":15,\"WindowDays\":14}").RootElement;
        var result = await controller.PutSection("Stats", body, CancellationToken.None);
        result.Should().BeOfType<OkObjectResult>();
        File.ReadAllText(writer.OverridesPath).Should().Contain("\"RefreshIntervalMinutes\": 15");
        audit.Calls.Should().ContainSingle(c => c.Action == "SETTINGS_STATS_UPDATED");
    }

    [Fact]
    public async Task PutSection_DbAdmin_HappyPath_PersistsAllThreeFields()
    {
        var (controller, writer, audit, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("DbAdmin");
        var body = JsonDocument.Parse(
            "{\"AllowWriteQueries\":true,\"QueryTimeoutSeconds\":60,\"QueryMaxRows\":5000}").RootElement;
        var result = await controller.PutSection("DbAdmin", body, CancellationToken.None);
        result.Should().BeOfType<OkObjectResult>();
        var file = File.ReadAllText(writer.OverridesPath);
        file.Should().Contain("\"AllowWriteQueries\": true");
        file.Should().Contain("\"QueryTimeoutSeconds\": 60");
        audit.Calls.Should().ContainSingle(c => c.Action == "SETTINGS_DBADMIN_UPDATED");
    }

    [Fact]
    public async Task PutSection_DbAdmin_Validation_RejectsOutOfRangeTimeout()
    {
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("DbAdmin");
        // QueryTimeoutSeconds is constrained to [1, 600] via [Range(...)]; 9999 must fail
        // validation.
        var body = JsonDocument.Parse(
            "{\"AllowWriteQueries\":false,\"QueryTimeoutSeconds\":9999,\"QueryMaxRows\":10000}").RootElement;
        var result = await controller.PutSection("DbAdmin", body, CancellationToken.None);
        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task PutSection_RestApi_HappyPath_EncryptsProxyPassword()
    {
        var (controller, writer, audit, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("RestApi");
        var body = JsonDocument.Parse(@"{
            ""BlockPrivateNetworks"": true,
            ""AllowedHosts"": [""api.internal.example"", ""10.20.30.40""],
            ""Proxy"": {
                ""Enabled"": true,
                ""Address"": ""http://proxy.firma.local:8080"",
                ""BypassList"": [""*.firma.local"", ""127.0.0.1""],
                ""Username"": ""proxyuser"",
                ""Password"": ""proxy-secret""
            }
        }").RootElement;
        var result = await controller.PutSection("RestApi", body, CancellationToken.None);
        result.Should().BeOfType<OkObjectResult>();
        var file = File.ReadAllText(writer.OverridesPath);
        file.Should().Contain("enc:v1:");
        file.Should().NotContain("proxy-secret");
        file.Should().Contain("*.firma.local");
        file.Should().Contain("api.internal.example");
        audit.Calls.Should().ContainSingle(c => c.Action == "SETTINGS_RESTAPI_UPDATED");
    }

    [Fact]
    public async Task PutSection_RestApi_RejectsNonHostAllowListEntries()
    {
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("RestApi");
        var body = JsonDocument.Parse(@"{
            ""BlockPrivateNetworks"": true,
            ""AllowedHosts"": [""https://api.internal/path""],
            ""Proxy"": { ""Enabled"": false, ""Address"": """", ""BypassList"": [] }
        }").RootElement;

        var result = await controller.PutSection("RestApi", body, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task PutSection_Security_HappyPath_PersistsAllowedHosts()
    {
        var (controller, writer, audit, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Security");
        var body = JsonDocument.Parse(@"{
            ""StrictAllowedHosts"": true,
            ""AllowedHosts"": ""nodepilot.firma.local;localhost""
        }").RootElement;
        var result = await controller.PutSection("Security", body, CancellationToken.None);
        result.Should().BeOfType<OkObjectResult>();
        File.ReadAllText(writer.OverridesPath).Should().Contain("nodepilot.firma.local");
        audit.Calls.Should().ContainSingle(c => c.Action == "SETTINGS_SECURITY_UPDATED");

        // Reload the persisted file through the same configuration/host-filter boundary used
        // at boot. Merely finding the string somewhere in the JSON does not prove it applies.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = _tempDir,
            EnvironmentName = "Testing",
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["AllowedHosts"] = "*" });
        builder.Configuration.AddJsonFile(writer.OverridesPath);
        await using var host = builder.Build();
        builder.Configuration["AllowedHosts"].Should().Be("nodepilot.firma.local;localhost");
        host.Services.GetRequiredService<IOptions<HostFilteringOptions>>().Value.AllowedHosts
            .Should().BeEquivalentTo("nodepilot.firma.local", "localhost");
    }

    [Fact]
    public async Task PutSection_ExternalTrigger_ClearsApiKey_WithExplicitNull()
    {
        // Clearing the legacy key must shadow a base-provider value. The external endpoint then
        // rejects that key with the same 401 as every unknown key.
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("ExternalTrigger");
        var body = JsonDocument.Parse("{\"ApiKey\":null}").RootElement;
        var result = await controller.PutSection("ExternalTrigger", body, CancellationToken.None);
        result.Should().BeOfType<OkObjectResult>();
        var file = JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!.AsObject();
        var section = file["ExternalTrigger"]!.AsObject();
        section.ContainsKey("ApiKey").Should().BeTrue();
        section["ApiKey"].Should().BeNull("explicit JSON null shadows any base-provider ApiKey value");
        section["AllowedWorkflowIds"]!.AsArray().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PutSection_Security_PolicyLockedRootHosts_AreNotPersisted(bool useEnvironment)
    {
        var prefix = "NP_HOSTS_TEST_" + Guid.NewGuid().ToString("N") + "_";
        Environment.SetEnvironmentVariable(prefix + "AllowedHosts", "policy.example");
        try
        {
            var (controller, writer, _, cfg) = NewController(configure: builder =>
            {
                if (useEnvironment) builder.AddEnvironmentVariables(prefix);
                else builder.AddCommandLine(["--AllowedHosts=policy.example"]);
            });
            writer.MutateAndWrite(root => root["AllowedHosts"] = "obsolete.example");
            controller.Request.Headers.IfMatch = writer.ComputeSectionEtag("Security");

            var result = await controller.PutSection("Security", JsonSerializer.SerializeToElement(
                new SecuritySettingsDto { StrictAllowedHosts = true, AllowedHosts = "ui-shadow.example" }), CancellationToken.None);

            result.Should().BeOfType<OkObjectResult>();
            writer.ReadOrEmpty().ContainsKey("AllowedHosts").Should().BeFalse();
            writer.ReadOrEmpty()["Security"]!.AsObject().ContainsKey("AllowedHosts").Should().BeFalse();
            cfg["AllowedHosts"].Should().Be("policy.example");
        }
        finally { Environment.SetEnvironmentVariable(prefix + "AllowedHosts", null); }
    }

    [Fact]
    public async Task PutSection_ExternalTrigger_PersistsLegacyScopeWithoutDeletingHashedKeys()
    {
        var (controller, writer, _, _) = NewController();
        var workflowId = Guid.NewGuid();
        File.WriteAllText(writer.OverridesPath, """
        {
          "ExternalTrigger": {
            "ApiKey": null,
            "AllowedWorkflowIds": [],
            "Keys": {
              "ci": {
                "KeyHash": "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
                "AllowedWorkflowIds": ["11111111-1111-1111-1111-111111111111"]
              }
            }
          }
        }
        """);
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("ExternalTrigger");
        var body = JsonSerializer.SerializeToElement(new ExternalTriggerSettingsDto
        {
            ApiKey = null,
            AllowedWorkflowIds = [workflowId],
        });

        var result = await controller.PutSection("ExternalTrigger", body, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var section = JsonNode.Parse(File.ReadAllText(writer.OverridesPath))!
            .AsObject()["ExternalTrigger"]!.AsObject();
        section["AllowedWorkflowIds"]!.AsArray().Select(node => node!.GetValue<string>())
            .Should().ContainSingle().Which.Should().Be(workflowId.ToString());
        section["Keys"]!["ci"]!["KeyHash"]!.GetValue<string>()
            .Should().Be("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");
    }

    [Fact]
    public async Task PutSection_ExternalTrigger_ShorterAndEmptyRuntimeScopesRevokeLowerProviderEntries()
    {
        var (controller, writer, _, _) = NewController();
        var retained = Guid.NewGuid();
        var revoked = Guid.NewGuid();
        var baseValues = new Dictionary<string, string?>
        {
            ["ExternalTrigger:AllowedWorkflowIds:0"] = retained.ToString(),
            ["ExternalTrigger:AllowedWorkflowIds:1"] = revoked.ToString(),
        };

        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("ExternalTrigger");
        var shorterBody = JsonSerializer.SerializeToElement(new ExternalTriggerSettingsDto
        {
            ApiKey = null,
            AllowedWorkflowIds = [retained],
        });
        (await controller.PutSection("ExternalTrigger", shorterBody, CancellationToken.None))
            .Should().BeOfType<OkObjectResult>();

        IConfigurationRoot LoadLayeredConfiguration() => new ConfigurationBuilder()
            .AddInMemoryCollection(baseValues)
            .AddJsonStream(new MemoryStream(File.ReadAllBytes(writer.OverridesPath)))
            .Build();

        var shorterConfig = LoadLayeredConfiguration();
        shorterConfig.GetSection("ExternalTrigger:AllowedWorkflowIds").GetChildren()
            .Select(child => child.Value).Should().Contain(revoked.ToString(),
                "the stock IConfiguration child view demonstrates the lower-index merge hazard");
        ProviderAtomicGuidList.TryRead(
                shorterConfig, "ExternalTrigger:AllowedWorkflowIds", out var shorterScope)
            .Should().BeTrue();
        shorterScope.Should().BeEquivalentTo([retained],
            "the runtime provider must replace, not extend, the base allow-list");

        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("ExternalTrigger");
        var emptyBody = JsonSerializer.SerializeToElement(new ExternalTriggerSettingsDto
        {
            ApiKey = null,
            AllowedWorkflowIds = [],
        });
        (await controller.PutSection("ExternalTrigger", emptyBody, CancellationToken.None))
            .Should().BeOfType<OkObjectResult>();

        var emptyConfig = LoadLayeredConfiguration();
        emptyConfig.GetSection("ExternalTrigger:AllowedWorkflowIds").GetChildren()
            .Should().NotBeEmpty("ordinary IConfiguration merging still exposes base indices");
        ProviderAtomicGuidList.TryRead(
                emptyConfig, "ExternalTrigger:AllowedWorkflowIds", out var emptyScope)
            .Should().BeTrue();
        emptyScope.Should().BeEmpty(
            "the explicit [] emitted by the runtime writer is a deny-all tombstone");
    }

    [Fact]
    public async Task PutSection_Engine_HappyPath_PersistsNestedConcurrency()
    {
        var (controller, writer, audit, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Engine");
        var body = JsonDocument.Parse(@"{
            ""Debug"": { ""MaxPauseMinutes"": 30 },
            ""MaxConcurrentExecutions"": { ""Global"": 10000, ""PerUser"": 3000 },
            ""MaxConcurrentSteps"": 1200,
            ""MaxScriptProcesses"": 48,
            ""ExperimentalMode"": true,
            ""Runspace"": { ""MinRunspaces"": 512, ""MaxRunspaces"": 1024 }
        }").RootElement;
        var result = await controller.PutSection("Engine", body, CancellationToken.None);
        result.Should().BeOfType<OkObjectResult>();
        var file = File.ReadAllText(writer.OverridesPath);
        file.Should().Contain("\"Global\": 10000");
        file.Should().Contain("\"MaxScriptProcesses\": 48");
        file.Should().Contain("\"ExperimentalMode\": true");
        file.Should().Contain("\"MaxRunspaces\": 1024");
        audit.Calls.Should().ContainSingle(c => c.Action == "SETTINGS_ENGINE_UPDATED");
    }

    [Fact]
    public async Task PutSection_Engine_MinGreaterThanMax_Returns400()
    {
        // IValidatableObject guard: Runspace.MinRunspaces > MaxRunspaces would crash the
        // PowerShell-pool builder at next boot. Catch it server-side as a 400.
        var (controller, writer, _, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Engine");
        var body = JsonDocument.Parse(@"{
            ""Debug"": { ""MaxPauseMinutes"": 10 },
            ""MaxConcurrentExecutions"": { ""Global"": 5000, ""PerUser"": 2000 },
            ""MaxConcurrentSteps"": 600,
            ""Runspace"": { ""MinRunspaces"": 1024, ""MaxRunspaces"": 256 }
        }").RootElement;
        var result = await controller.PutSection("Engine", body, CancellationToken.None);
        result.Should().BeOfType<BadRequestObjectResult>();
        File.Exists(writer.OverridesPath).Should().BeFalse();
    }

    [Fact]
    public async Task PutSection_ExecutionDispatch_HappyPath()
    {
        var (controller, writer, audit, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("ExecutionDispatch");
        var body = JsonDocument.Parse("{\"WorkerCount\":1200}").RootElement;
        var result = await controller.PutSection("ExecutionDispatch", body, CancellationToken.None);
        result.Should().BeOfType<OkObjectResult>();
        File.ReadAllText(writer.OverridesPath).Should().Contain("\"WorkerCount\": 1200");
        audit.Calls.Should().ContainSingle(c => c.Action == "SETTINGS_EXECUTIONDISPATCH_UPDATED");
    }

    [Fact]
    public async Task PutSection_Threading_HappyPath()
    {
        var (controller, writer, audit, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Threading");
        var body = JsonDocument.Parse("{\"MinWorkerThreads\":1024,\"MinIoCompletionThreads\":1024}").RootElement;
        var result = await controller.PutSection("Threading", body, CancellationToken.None);
        result.Should().BeOfType<OkObjectResult>();
        File.ReadAllText(writer.OverridesPath).Should().Contain("\"MinWorkerThreads\": 1024");
        audit.Calls.Should().ContainSingle(c => c.Action == "SETTINGS_THREADING_UPDATED");
    }

    [Fact]
    public async Task PutSection_Remote_HappyPath_PersistsPoolAndWinRm()
    {
        var (controller, writer, audit, _) = NewController();
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Remote");
        var body = JsonDocument.Parse(@"{
            ""RequireWinRmSsl"": true,
            ""WinRm"": { ""OperationTimeoutSeconds"": 600, ""OpenTimeoutSeconds"": 60 },
            ""Pool"": {
                ""Enabled"": true,
                ""MaxConcurrentPerMachine"": 10,
                ""MaxIdlePerKey"": 8,
                ""IdleTtlSeconds"": 300
            }
        }").RootElement;
        var result = await controller.PutSection("Remote", body, CancellationToken.None);
        result.Should().BeOfType<OkObjectResult>();
        var file = File.ReadAllText(writer.OverridesPath);
        file.Should().Contain("\"OperationTimeoutSeconds\": 600");
        file.Should().Contain("\"MaxConcurrentPerMachine\": 10");
        audit.Calls.Should().ContainSingle(c => c.Action == "SETTINGS_REMOTE_UPDATED");
    }

    [Fact]
    public async Task PutSection_UnchangedSentinel_PreservesPersistedCiphertext()
    {
        var (controller, writer, _, _) = NewController();
        // First save sets a secret.
        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Smtp");
        var firstBody = JsonDocument.Parse("{\"Host\":\"h\",\"Port\":25,\"From\":\"a@b.c\",\"Password\":\"orig\"}").RootElement;
        await controller.PutSection("Smtp", firstBody, CancellationToken.None);

        // Second save uses the __unchanged__ sentinel — the file must keep the original
        // ciphertext byte-for-byte, otherwise round-trips through the UI would silently
        // reset secrets when the user only changed Host.
        var beforeContent = File.ReadAllText(writer.OverridesPath);
        var beforeCipher = ExtractFieldValue(beforeContent, "Password");

        controller.HttpContext.Request.Headers.IfMatch = writer.ComputeSectionEtag("Smtp");
        var secondBody = JsonDocument.Parse("{\"Host\":\"new-host\",\"Port\":25,\"From\":\"a@b.c\",\"Password\":\"__unchanged__\"}").RootElement;
        await controller.PutSection("Smtp", secondBody, CancellationToken.None);

        var afterContent = File.ReadAllText(writer.OverridesPath);
        var afterCipher = ExtractFieldValue(afterContent, "Password");
        afterCipher.Should().Be(beforeCipher);
        afterContent.Should().Contain("new-host");
    }

    [Fact]
    public async Task TestSmtp_UnchangedPassword_PreservesSubmittedEnableSsl()
    {
        await using var smtp = await FakeSmtpServer.StartAsync();
        var (controller, _, _, _) = NewController(new SmtpOptions
        {
            Host = IPAddress.Loopback.ToString(),
            Port = smtp.Port,
            From = "sender@example.com",
            Password = "stored-secret",
            EnableSsl = true,
        });

        var response = await controller.TestSmtp(new SmtpTestProbeRequest(
            new SmtpSettingsDto
            {
                Host = IPAddress.Loopback.ToString(),
                Port = smtp.Port,
                From = "sender@example.com",
                Password = SettingsSchema.UnchangedSecretSentinel,
                EnableSsl = false,
            },
            "recipient@example.com"), CancellationToken.None);

        var ok = response.Result as OkObjectResult;
        ok.Should().NotBeNull();
        var result = ok!.Value as SettingsTestProbeResult;
        result.Should().NotBeNull();
        result!.Ok.Should().BeTrue(
            "the probe must use the submitted EnableSsl=false value when replacing the unchanged password sentinel");

        var session = await smtp.AwaitSessionAsync(TimeSpan.FromSeconds(5));
        session.DataReceived.Should().BeTrue();
    }

    [Theory]
    [InlineData("smtp.saved.test", 1)]
    [InlineData("127.0.0.1", 25)]
    public async Task TestSmtp_StoredPasswordForAChangedServer_ReturnsBadRequest(string savedHost, int savedPort)
    {
        var (controller, _, _, _) = NewController(new SmtpOptions
        {
            Host = savedHost,
            Port = savedPort,
            Username = "alerts",
            From = "sender@example.com",
            Password = "stored-secret",
        });

        // Nothing listens on loopback port 1, so a missing guard fails the assertion without leaving the machine.
        var response = await controller.TestSmtp(new SmtpTestProbeRequest(
            new SmtpSettingsDto
            {
                Host = "127.0.0.1",
                Port = 1,
                Username = "alerts",
                From = "sender@example.com",
                Password = SettingsSchema.MaskedSecretDisplay,
            },
            "recipient@example.com"), CancellationToken.None);

        var bad = response.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        JsonSerializer.Serialize(bad.Value).Should().Contain("STORED_SECRET_DESTINATION_CHANGED");
    }

    [Theory]
    [InlineData("Logging", """{"Logging":{"Redaction":{"Enabled":true,"Patterns":["corp-[0-9]{6}"]}}}""")]
    [InlineData("OpenTelemetry", """{"OpenTelemetry":{"AllowedMetricPrefixes":["nodepilot_","corp_"]}}""")]
    [InlineData("SqlActivity", """{"SqlActivity":{"RequireConnectionRef":true,"ConnectionStrings":{"erp":"Server=sql01;Database=erp"}}}""")]
    [InlineData("Retention", """{"Retention":{"SupportEvents":{"Enabled":true,"MaxAgeDays":365,"IntervalMinutes":360}}}""")]
    public async Task PutSection_OrdinarySave_KeepsOptionsTheFormDoesNotManage(string section, string runtimeJson)
    {
        var path = Path.Combine(_tempDir, "appsettings.runtime.json");
        File.WriteAllText(path, runtimeJson);
        var (controller, _, _, _) = NewController(configure: builder => builder.Add(
            new EncryptingJsonConfigurationSource(path, new PassthroughProtector(), true, false)));
        var before = RuntimeFileValues(path, section);

        var response = (SettingsSectionResponse<object>)((OkObjectResult)controller.GetSection(section)).Value!;
        controller.Request.Headers.IfMatch = response.Etag;
        var result = await controller.PutSection(section,
            JsonSerializer.SerializeToElement(response.Payload, response.Payload.GetType()),
            TestContext.Current.CancellationToken);

        result.Should().BeOfType<OkObjectResult>();
        RuntimeFileValues(path, section).Should().Contain(before,
            "saving a form must not drop options outside its fields");
    }

    [Fact]
    public async Task PutSection_Logging_ChangedField_IsWrittenNextToTheKeptOption()
    {
        var path = Path.Combine(_tempDir, "appsettings.runtime.json");
        File.WriteAllText(path, """{"Logging":{"Format":"text","Redaction":{"Enabled":true,"Patterns":["corp-[0-9]{6}"]}}}""");
        var (controller, writer, _, _) = NewController();
        var response = (SettingsSectionResponse<object>)((OkObjectResult)controller.GetSection("Logging")).Value!;
        var payload = (LoggingSettingsDto)response.Payload;
        payload.Format = "json";
        payload.Redaction.Enabled = false;
        controller.Request.Headers.IfMatch = response.Etag;

        (await controller.PutSection("Logging", JsonSerializer.SerializeToElement(payload),
            TestContext.Current.CancellationToken)).Should().BeOfType<OkObjectResult>();

        var logging = writer.ReadSection("Logging")!;
        logging["Format"]!.GetValue<string>().Should().Be("json");
        logging["Redaction"]!["Enabled"]!.GetValue<bool>().Should().BeFalse();
        logging["Redaction"]!["Patterns"]!.AsArray().Select(p => p!.GetValue<string>())
            .Should().Equal("corp-[0-9]{6}");
    }

    [Fact]
    public async Task PutSection_UnmanagedListPartlyOverriddenByEnvironment_KeepsTheWholeList()
    {
        var path = Path.Combine(_tempDir, "appsettings.runtime.json");
        File.WriteAllText(path, """{"OpenTelemetry":{"AllowedMetricPrefixes":["nodepilot_","corp_"]}}""");
        const string envPrefix = "ADMIN_SETTINGS_UNMANAGED_TEST_";
        const string envKey = envPrefix + "OpenTelemetry__AllowedMetricPrefixes__0";
        Environment.SetEnvironmentVariable(envKey, "env_");
        try
        {
            var (controller, writer, _, _) = NewController(configure: builder => builder
                .Add(new EncryptingJsonConfigurationSource(path, new PassthroughProtector(), true, false))
                .AddEnvironmentVariables(envPrefix));
            var response = (SettingsSectionResponse<object>)((OkObjectResult)controller.GetSection("OpenTelemetry")).Value!;
            controller.Request.Headers.IfMatch = response.Etag;

            (await controller.PutSection("OpenTelemetry",
                JsonSerializer.SerializeToElement(response.Payload, response.Payload.GetType()),
                TestContext.Current.CancellationToken)).Should().BeOfType<OkObjectResult>();

            writer.ReadSection("OpenTelemetry")!["AllowedMetricPrefixes"]!.AsArray()
                .Select(p => p!.GetValue<string>()).Should().Equal("nodepilot_", "corp_");
        }
        finally
        {
            Environment.SetEnvironmentVariable(envKey, null);
        }
    }

    [Fact]
    public async Task PutSection_ExternalTrigger_KeepsTheEmptyKeyMapThatRevokesLowerProviders()
    {
        var path = Path.Combine(_tempDir, "appsettings.runtime.json");
        File.WriteAllText(path, """{"ExternalTrigger":{"Keys":{}}}""");
        var (controller, writer, _, _) = NewController();
        var response = (SettingsSectionResponse<object>)((OkObjectResult)controller.GetSection("ExternalTrigger")).Value!;
        controller.Request.Headers.IfMatch = response.Etag;

        (await controller.PutSection("ExternalTrigger",
            JsonSerializer.SerializeToElement(response.Payload, response.Payload.GetType()),
            TestContext.Current.CancellationToken)).Should().BeOfType<OkObjectResult>();

        var keys = writer.ReadSection("ExternalTrigger")!["Keys"];
        keys.Should().BeOfType<JsonObject>().Which.Count.Should().Be(0);
    }

    [Fact]
    public void EveryAdapter_ListsEachOptionItWritesAsAConfigKey()
    {
        // The save keeps and strips options by the adapter's key list, so a written option that
        // is missing from the list would be treated as not belonging to the form.
        var config = new ConfigurationBuilder().Build();
        var gaps = new List<string>();
        foreach (var adapter in SettingsSectionAdapters.CreateSnapshot(config, new PassthroughProtector()).All)
        {
            var section = adapter.BuildSectionObject(adapter.BuildPayloadFromJson(null), null);
            CollectLeaves(section, adapter.Descriptor.SectionPath, adapter, gaps);
        }

        gaps.Should().BeEmpty();
    }

    private static void CollectLeaves(JsonObject node, string path, ISettingsSectionAdapter adapter, List<string> gaps)
    {
        foreach (var (key, value) in node)
        {
            var full = path == "Security" && key == "AllowedHosts" ? "AllowedHosts" : $"{path}:{key}";
            if (value is JsonObject child && child.Count > 0) CollectLeaves(child, full, adapter, gaps);
            else if (!SettingsSectionOwnership.IsFormKey(full, adapter.ConfigKeys)) gaps.Add(full);
        }
    }

    // What the runtime file contributes to the configuration, read the way the host reads it.
    private static Dictionary<string, string?> RuntimeFileValues(string path, string section)
        => new ConfigurationBuilder()
            .Add(new EncryptingJsonConfigurationSource(path, new PassthroughProtector(), true, false))
            .Build()
            .GetSection(section).AsEnumerable()
            .Where(pair => pair.Value is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

    private static string ExtractFieldValue(string json, string key)
    {
        var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("Smtp").GetProperty(key).GetString()!;
    }
}
