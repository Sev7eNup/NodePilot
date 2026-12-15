using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NodePilot.Core.Enums;
using NodePilot.Core.Interfaces;
using NodePilot.Core.Models;
using NodePilot.Data;
using NodePilot.Engine.Tests.Helpers;
using NodePilot.Core.Activities;
using NodePilot.Engine.Activities;
using NodePilot.Engine.PowerShell;
using Xunit;

namespace NodePilot.Engine.Tests.Execution;

/// <summary>
/// End-to-end smoke for <c>{{globals.NAME}}</c> resolution: populate the DB via
/// <see cref="GlobalVariableStore"/>, run a workflow whose activity config references
/// a global, and assert the executor saw the resolved value.
/// </summary>
[Collection("SerialEngineTests")]
public class GlobalVariableResolutionTests
{
    [Theory]
    [InlineData(false, "resolved")]
    [InlineData(true, "resolved")]
    [InlineData(false, "missing")]
    [InlineData(true, "missing")]
    [InlineData(false, "undecryptable")]
    [InlineData(true, "undecryptable")]
    [InlineData(false, "unreachable")]
    [InlineData(true, "unreachable")]
    public async Task CustomDefinitionGlobals_ResolveOrFailBeforePowerShell(bool inDefault, string state)
    {
        var (triggerRegistry, _) = CountingRegistry("restApi");
        var (db, _, conn) = TestDbContext.CreateWithScopedServices(triggerRegistry);
        using (conn)
        {
            var definitions = new CustomActivityDefinitionStore(db);
            var definition = await definitions.CreateAsync(new CustomActivityDefinitionInput
            {
                Key = "global_greeting", Name = "Global greeting",
                ScriptTemplate = inDefault ? "Write-Output $Greeting" : "Write-Output \"{{globals.GREETING}}\"",
                InputParametersJson = inDefault
                    ? """[{"name":"Greeting","type":"string","default":"{{globals.GREETING}}"}]"""
                    : "[]",
            }, "test", CancellationToken.None);
            await definitions.SetEnabledAsync(definition.Id, true, definition.ConcurrencyToken, "test", CancellationToken.None);

            PowerShellExecutionRequest? captured = null;
            var powershell = new Mock<IPowerShellExecutionEngine>();
            powershell.SetupGet(p => p.IsAvailable).Returns(true);
            powershell.Setup(p => p.ExecuteAsync(It.IsAny<PowerShellExecutionRequest>(), It.IsAny<CancellationToken>()))
                .Callback<PowerShellExecutionRequest, CancellationToken>((request, _) => captured = request)
                .ReturnsAsync(new PowerShellExecutionResult { Success = true, Output = "ok" });
            var custom = new CustomActivityExecutor(definitions,
                new PowerShellEngineFactory(powershell.Object, powershell.Object, powershell.Object),
                NullLogger<CustomActivityExecutor>.Instance);
            var registry = new ActivityRegistry(new[] { triggerRegistry.GetExecutor("manualTrigger"), custom });
            var globals = new Mock<IGlobalVariableStore>();
            if (state == "unreachable")
                globals.Setup(g => g.GetAllResolvedDetailedAsync(It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new InvalidOperationException("variables table unreachable"));
            else
                globals.Setup(g => g.GetAllResolvedDetailedAsync(It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new GlobalVariableResolutionResult(
                        state == "resolved" ? new Dictionary<string, string> { ["GREETING"] = "Grüße von client1" } : new(),
                        state == "undecryptable" ? new HashSet<string> { "GREETING" } : new(),
                        new HashSet<string>()));
            var services = new ServiceCollection();
            services.AddDbContext<NodePilotDbContext>(options => options.UseSqlite(conn));
            services.AddScoped(_ => registry);
            services.AddScoped(_ => globals.Object);
            using var provider = services.BuildServiceProvider();
            var workflow = WorkflowWithStep(db, "custom:global_greeting",
                JsonSerializer.Serialize(new { __customDefinitionId = definition.Id, __customKey = definition.Key }));
            workflow.DefinitionJson.Should().NotContain("{{globals.");
            var engine = new WorkflowEngine(db, NullLogger<WorkflowEngine>.Instance, provider, Mock.Of<IExecutionNotifier>());

            var execution = await engine.ExecuteAsync(workflow, "test", CancellationToken.None);

            if (state == "resolved")
            {
                execution.Status.Should().Be(ExecutionStatus.Succeeded);
                captured.Should().NotBeNull();
                if (inDefault) captured!.Parameters!["Greeting"].Should().Be("Grüße von client1");
                else captured!.ScriptText.Should().Contain("Grüße von client1").And.NotContain("{{globals.");
            }
            else
            {
                execution.Status.Should().Be(ExecutionStatus.Failed);
                captured.Should().BeNull("unavailable globals must never reach PowerShell as literal placeholders");
                if (state == "unreachable") execution.ErrorMessage.Should().Contain("Global variables could not be loaded");
                else db.StepExecutions.Single(s => s.WorkflowExecutionId == execution.Id && s.StepId == "s1")
                    .ErrorOutput.Should().Contain("GREETING");
            }
            globals.Verify(g => g.GetAllResolvedDetailedAsync(It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Fact]
    public async Task EngineInjectsGlobalsIntoActivityConfig()
    {
        // Arrange: one-shared-connection test harness with the ActivityRegistry wired up.
        var capturedConfig = (JsonElement?)null;
        var mockExecutor = new Mock<IActivityExecutor>();
        mockExecutor.Setup(e => e.ActivityType).Returns("restApi");
        mockExecutor.Setup(e => e.ExecuteAsync(
                It.IsAny<StepExecutionContext>(),
                It.IsAny<JsonElement>(),
                It.IsAny<CancellationToken>()))
            .Callback<StepExecutionContext, JsonElement, CancellationToken>((_, cfg, __) => capturedConfig = cfg.Clone())
            .ReturnsAsync(new ActivityResult { Success = true, Output = "ok" });

        var manualTriggerExecutor = new Mock<IActivityExecutor>();
        manualTriggerExecutor.Setup(e => e.ActivityType).Returns("manualTrigger");
        manualTriggerExecutor.Setup(e => e.ExecuteAsync(
                It.IsAny<StepExecutionContext>(),
                It.IsAny<JsonElement>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActivityResult { Success = true, Output = "{}" });

        var registry = new ActivityRegistry(new[] { mockExecutor.Object, manualTriggerExecutor.Object });
        var (db, sp, conn) = TestDbContext.CreateWithScopedServices(registry);
        try
        {
            // Seed a plain (non-secret) global via the real store so the engine's resolve
            // path exercises the same code the controller would.
            var store = new GlobalVariableStore(db, new NodePilot.Data.Security.DpapiSecretProtector(System.Security.Cryptography.DataProtectionScope.CurrentUser));
            await store.CreateAsync("API_BASE", "https://api.example.com", isSecret: false, description: null,
                folderId: GlobalVariableFolder.RootFolderId, updatedBy: "test", ct: CancellationToken.None);

            // IMPORTANT: GlobalVariableStore also has to be resolvable in the per-execution
            // scope the engine creates. Register it in the shared-SP so the scope's child
            // container picks it up.
            var sp2 = WireGlobalStoreInto(conn, registry);

            var def = """
                {"nodes":[{"id":"trigger-1","type":"activity","position":{"x":0,"y":0},"data":{"activityType":"manualTrigger","config":{}}},
                  {"id":"s1","type":"activity","position":{"x":0,"y":0},
                  "data":{"activityType":"restApi","config":{"url":"{{globals.API_BASE}}/v2/status","method":"GET"}}}],
                 "edges":[{"id":"te","source":"trigger-1","target":"s1"}]}
                """;
            var workflow = new Workflow { Id = Guid.NewGuid(), Name = "Test", DefinitionJson = def };
            db.Workflows.Add(workflow);
            await db.SaveChangesAsync();

            var engine = new WorkflowEngine(db, NullLogger<WorkflowEngine>.Instance, sp2, Mock.Of<IExecutionNotifier>());

            // Act
            var execution = await engine.ExecuteAsync(workflow, "test", CancellationToken.None);

            // Assert
            execution.Status.Should().Be(ExecutionStatus.Succeeded);
            capturedConfig.Should().NotBeNull();
            capturedConfig!.Value.GetProperty("url").GetString()
                .Should().Be("https://api.example.com/v2/status",
                    "engine must substitute {{globals.API_BASE}} before handing config to the executor");
        }
        finally { conn.Dispose(); }
    }

    /// <summary>
    /// Regression test for a secret-resolution fix: when a workflow references a global that
    /// exists in the DB but cannot be decrypted on this host (DPAPI scope mismatch / clustered
    /// HA with DPAPI / wrong AES key), the engine must FAIL the run loudly. The previous behaviour
    /// left the literal
    /// "{{globals.X}}" in the resolved config, so the activity ran with that literal in
    /// place of the secret — silent corruption of every downstream call.
    /// </summary>
    [Fact]
    public async Task UnresolvableGlobalReference_FailsRun_WithActionableErrorMessage()
    {
        var manualTriggerExecutor = new Mock<IActivityExecutor>();
        manualTriggerExecutor.Setup(e => e.ActivityType).Returns("manualTrigger");
        manualTriggerExecutor.Setup(e => e.ExecuteAsync(
                It.IsAny<StepExecutionContext>(),
                It.IsAny<JsonElement>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActivityResult { Success = true, Output = "{}" });

        var registry = new ActivityRegistry(new[] { Mock.Of<IActivityExecutor>(e => e.ActivityType == "restApi"), manualTriggerExecutor.Object });
        var (db, _, conn) = TestDbContext.CreateWithScopedServices(registry);
        try
        {
            // Seed a secret global with valid Base64 wrapping ciphertext that won't
            // decrypt under the active protector — i.e. the row is "exists but broken".
            // We do this by writing the row directly via raw bytes that look like a
            // DPAPI blob to GlobalVariableStore (Base64-decoded), but use a different
            // protector at read time so Unprotect throws CryptographicException.
            var dpapiStore = new GlobalVariableStore(db,
                new NodePilot.Data.Security.DpapiSecretProtector(System.Security.Cryptography.DataProtectionScope.CurrentUser));
            await dpapiStore.CreateAsync("STRIPE_KEY", "sk_test_real_value", isSecret: true,
                description: null, folderId: GlobalVariableFolder.RootFolderId, updatedBy: "test", ct: CancellationToken.None);

            // Switch to AES-GCM at engine-resolve time -> DPAPI rows decrypt-fail and land
            // in the Unresolvable set.
            var aesKey = new byte[32];
            for (var i = 0; i < aesKey.Length; i++) aesKey[i] = (byte)(i + 1);
            var sp2 = BuildScopedSpWithProtector(conn, registry,
                new NodePilot.Data.Security.AesGcmSecretProtector(aesKey));

            var def = """
                {"nodes":[{"id":"trigger-1","type":"activity","position":{"x":0,"y":0},"data":{"activityType":"manualTrigger","config":{}}},
                  {"id":"s1","type":"activity","position":{"x":0,"y":0},
                  "data":{"activityType":"restApi","config":{"url":"https://api.com","headers":{"Authorization":"Bearer {{globals.STRIPE_KEY}}"}}}}],
                 "edges":[{"id":"te","source":"trigger-1","target":"s1"}]}
                """;
            var workflow = new Workflow { Id = Guid.NewGuid(), Name = "WithBrokenSecret", DefinitionJson = def };
            db.Workflows.Add(workflow);
            await db.SaveChangesAsync();

            var engine = new WorkflowEngine(db, NullLogger<WorkflowEngine>.Instance, sp2, Mock.Of<IExecutionNotifier>());
            var execution = await engine.ExecuteAsync(workflow, "test", CancellationToken.None);

            execution.Status.Should().Be(ExecutionStatus.Failed,
                "a workflow that references an unresolvable secret must fail loudly, not run with the literal placeholder leaking into HTTP headers");
            execution.ErrorMessage.Should().NotBeNull();
            execution.ErrorMessage!.Should().Contain("STRIPE_KEY",
                "the error message must name which global is broken so the operator knows what to re-enter");
            execution.ErrorMessage!.Should().Contain("AesGcm",
                "and should suggest the portable provider as the fix");
        }
        finally { conn.Dispose(); }
    }

    /// <summary>
    /// A global that simply does not exist (typo, renamed, not yet created after an import) must
    /// fail the step with its own diagnostic. Before, the literal stayed in the config and the
    /// activity ran with "{{globals.X}}" where the value belonged, reporting success.
    /// </summary>
    [Theory]
    [InlineData("restApi", """{"url":"https://api.example.com","headers":{"Authorization":"Bearer {{globals.API_TOKEN}}"}}""")]
    [InlineData("runScript", """{"script":"$token = {{globals.API_TOKEN}}; Invoke-Thing $token"}""")]
    public async Task MissingGlobalReference_FailsTheStep_WithItsOwnDiagnostic(string activityType, string config)
    {
        var (registry, executorCalls) = CountingRegistry(activityType);
        var (db, _, conn) = TestDbContext.CreateWithScopedServices(registry);
        try
        {
            var store = new GlobalVariableStore(db,
                new NodePilot.Data.Security.DpapiSecretProtector(System.Security.Cryptography.DataProtectionScope.CurrentUser));
            await store.CreateAsync("OTHER", "value", isSecret: false, description: null,
                folderId: GlobalVariableFolder.RootFolderId, updatedBy: "test", ct: CancellationToken.None);
            var sp2 = WireGlobalStoreInto(conn, registry);

            var workflow = WorkflowWithStep(db, activityType, config);
            var engine = new WorkflowEngine(db, NullLogger<WorkflowEngine>.Instance, sp2, Mock.Of<IExecutionNotifier>());

            var execution = await engine.ExecuteAsync(workflow, "test", CancellationToken.None);

            execution.Status.Should().Be(ExecutionStatus.Failed);
            executorCalls.Value.Should().Be(0, "the activity must not run with a placeholder in place of the value");
            var step = db.StepExecutions.First(s => s.WorkflowExecutionId == execution.Id && s.StepId == "s1");
            step.ErrorOutput.Should().Contain("Unknown global variable(s)");
            step.ErrorOutput.Should().Contain("{{globals.API_TOKEN}}");
        }
        finally { conn.Dispose(); }
    }

    /// <summary>
    /// If the store cannot be read at all, a workflow that references globals must not start:
    /// running it with an empty dict would put the placeholder text everywhere a value belongs.
    /// </summary>
    [Fact]
    public async Task GlobalStoreFailure_FailsTheRun_BeforeAnyStep()
    {
        var (registry, executorCalls) = CountingRegistry("restApi");
        var (db, _, conn) = TestDbContext.CreateWithScopedServices(registry);
        try
        {
            var brokenStore = new Mock<IGlobalVariableStore>();
            brokenStore.Setup(s => s.GetAllResolvedDetailedAsync(It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("variables table unreachable"));
            var services = new ServiceCollection();
            services.AddDbContext<NodePilotDbContext>(opts => opts.UseSqlite(conn));
            services.AddScoped(_ => registry);
            services.AddScoped(_ => brokenStore.Object);
            var sp2 = services.BuildServiceProvider();

            var workflow = WorkflowWithStep(db, "restApi",
                """{"url":"https://api.example.com","headers":{"Authorization":"Bearer {{globals.API_TOKEN}}"}}""");
            var engine = new WorkflowEngine(db, NullLogger<WorkflowEngine>.Instance, sp2, Mock.Of<IExecutionNotifier>());

            var execution = await engine.ExecuteAsync(workflow, "test", CancellationToken.None);

            execution.Status.Should().Be(ExecutionStatus.Failed);
            execution.ErrorMessage.Should().Contain("Global variables could not be loaded")
                .And.Contain("variables table unreachable");
            executorCalls.Value.Should().Be(0);
            db.StepExecutions.Where(s => s.WorkflowExecutionId == execution.Id && s.StepId == "s1")
                .Should().BeEmpty("the run fails before the first step");
        }
        finally { conn.Dispose(); }
    }

    private static (ActivityRegistry Registry, Box<int> ExecutorCalls) CountingRegistry(string activityType)
    {
        var calls = new Box<int>();
        var executor = new Mock<IActivityExecutor>();
        executor.Setup(e => e.ActivityType).Returns(activityType);
        executor.Setup(e => e.ExecuteAsync(
                It.IsAny<StepExecutionContext>(), It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Value++)
            .ReturnsAsync(new ActivityResult { Success = true, Output = "ok" });

        var trigger = new Mock<IActivityExecutor>();
        trigger.Setup(e => e.ActivityType).Returns("manualTrigger");
        trigger.Setup(e => e.ExecuteAsync(
                It.IsAny<StepExecutionContext>(), It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActivityResult { Success = true, Output = "{}" });

        return (new ActivityRegistry(new[] { executor.Object, trigger.Object }), calls);
    }

    private static Workflow WorkflowWithStep(NodePilotDbContext db, string activityType, string config)
    {
        var def = "{\"nodes\":[{\"id\":\"trigger-1\",\"type\":\"activity\",\"position\":{\"x\":0,\"y\":0},\"data\":{\"activityType\":\"manualTrigger\",\"config\":{}}},"
                + "{\"id\":\"s1\",\"type\":\"activity\",\"position\":{\"x\":0,\"y\":0},\"data\":{\"activityType\":\"" + activityType + "\",\"config\":" + config + "}}],"
                + "\"edges\":[{\"id\":\"te\",\"source\":\"trigger-1\",\"target\":\"s1\"}]}";
        var workflow = new Workflow { Id = Guid.NewGuid(), Name = "MissingGlobal", DefinitionJson = def };
        db.Workflows.Add(workflow);
        db.SaveChanges();
        return workflow;
    }

    private sealed class Box<T> { public T? Value { get; set; } }

    private static IServiceProvider BuildScopedSpWithProtector(SqliteConnection conn, ActivityRegistry registry, ISecretProtector protector)
    {
        var services = new ServiceCollection();
        services.AddDbContext<NodePilotDbContext>(opts => opts.UseSqlite(conn));
        services.AddScoped(_ => registry);
        services.AddSingleton(protector);
        services.AddScoped<IGlobalVariableStore, GlobalVariableStore>();
        return services.BuildServiceProvider();
    }

    // Rebuilds a ServiceProvider on the same SQLite connection but with BOTH ActivityRegistry
    // and IGlobalVariableStore wired up — so the engine's per-run CreateAsyncScope finds
    // the store and doesn't silently skip globals resolution.
    private static IServiceProvider WireGlobalStoreInto(SqliteConnection conn, ActivityRegistry registry)
    {
        var services = new ServiceCollection();
        services.AddDbContext<NodePilotDbContext>(opts => opts.UseSqlite(conn));
        services.AddScoped(_ => registry);
        // ISecretProtector is required by GlobalVariableStore's only public ctor (added when
        // secret handling was refactored) — register a DPAPI-CurrentUser default for tests.
        services.AddSingleton<ISecretProtector>(_ => new NodePilot.Data.Security.DpapiSecretProtector(System.Security.Cryptography.DataProtectionScope.CurrentUser));
        services.AddScoped<IGlobalVariableStore, GlobalVariableStore>();
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// The condition builder's "Globals" dropdown writes a structured operand
    /// ({"kind":"variable","source":"global","name":"ENV"}), not a template. The per-run globals
    /// load was armed by a scan for the literal "{{globals." only, so such a workflow ran with an
    /// empty dict: the operand resolved to "", the comparison was false on arrival and the branch
    /// never fired — while the identical reference typed as a literal template worked.
    /// </summary>
    [Fact]
    public async Task StructuredGlobalOperand_OnEdgeCondition_ResolvesWithoutATemplateElsewhere()
    {
        var branchRan = false;
        var passThrough = new Mock<IActivityExecutor>();
        passThrough.Setup(e => e.ActivityType).Returns("restApi");
        passThrough.Setup(e => e.ExecuteAsync(
                It.IsAny<StepExecutionContext>(), It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActivityResult { Success = true, Output = "ok" });

        var branch = new Mock<IActivityExecutor>();
        branch.Setup(e => e.ActivityType).Returns("log");
        branch.Setup(e => e.ExecuteAsync(
                It.IsAny<StepExecutionContext>(), It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .Callback(() => branchRan = true)
            .ReturnsAsync(new ActivityResult { Success = true, Output = "logged" });

        var manualTriggerExecutor = new Mock<IActivityExecutor>();
        manualTriggerExecutor.Setup(e => e.ActivityType).Returns("manualTrigger");
        manualTriggerExecutor.Setup(e => e.ExecuteAsync(
                It.IsAny<StepExecutionContext>(), It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActivityResult { Success = true, Output = "{}" });

        var registry = new ActivityRegistry(new[] { passThrough.Object, branch.Object, manualTriggerExecutor.Object });
        var (db, _, conn) = TestDbContext.CreateWithScopedServices(registry);
        try
        {
            var store = new GlobalVariableStore(db,
                new NodePilot.Data.Security.DpapiSecretProtector(System.Security.Cryptography.DataProtectionScope.CurrentUser));
            await store.CreateAsync("ENV", "production", isSecret: false, description: null,
                folderId: GlobalVariableFolder.RootFolderId, updatedBy: "test", ct: CancellationToken.None);

            var sp2 = WireGlobalStoreInto(conn, registry);

            // Deliberately no "{{globals." anywhere in the definition — the structured operand is
            // the only reference to a global.
            var def = """
                {"nodes":[{"id":"trigger-1","type":"activity","position":{"x":0,"y":0},"data":{"activityType":"manualTrigger","config":{}}},
                  {"id":"s1","type":"activity","position":{"x":0,"y":0},"data":{"activityType":"restApi","config":{"url":"https://api.example.com","method":"GET"}}},
                  {"id":"s2","type":"activity","position":{"x":0,"y":0},"data":{"activityType":"log","config":{"message":"prod only"}}}],
                 "edges":[{"id":"te","source":"trigger-1","target":"s1"},
                  {"id":"e1","source":"s1","target":"s2","data":{"conditionExpression":
                    {"type":"comparison","left":{"kind":"variable","source":"global","name":"ENV"},
                     "op":"==","right":{"kind":"literal","value":"production"}}}}]}
                """;
            var workflow = new Workflow { Id = Guid.NewGuid(), Name = "StructuredGlobal", DefinitionJson = def };
            db.Workflows.Add(workflow);
            await db.SaveChangesAsync();

            var engine = new WorkflowEngine(db, NullLogger<WorkflowEngine>.Instance, sp2, Mock.Of<IExecutionNotifier>());
            var execution = await engine.ExecuteAsync(workflow, "test", CancellationToken.None);

            execution.Status.Should().Be(ExecutionStatus.Succeeded);
            branchRan.Should().BeTrue(
                "the globals dict must be loaded for a structured operand too, not only for a {{globals.}} template");
        }
        finally { conn.Dispose(); }
    }

    /// <summary>
    /// An unreadable secret in a designer condition makes the comparison undecidable. A decision
    /// would take its default branch and the run would end green, so the run must not start.
    /// </summary>
    [Fact]
    public async Task UnresolvableGlobal_InStructuredOperandOnly_FailsTheRunBeforeAnyStep()
    {
        var (registry, executorCalls) = CountingRegistry("log");
        var (db, _, conn) = TestDbContext.CreateWithScopedServices(registry);
        try
        {
            var dpapiStore = new GlobalVariableStore(db,
                new NodePilot.Data.Security.DpapiSecretProtector(System.Security.Cryptography.DataProtectionScope.CurrentUser));
            await dpapiStore.CreateAsync("DEPLOY_STAGE", "production", isSecret: true,
                description: null, folderId: GlobalVariableFolder.RootFolderId, updatedBy: "test", ct: CancellationToken.None);
            var aesKey = new byte[32];
            for (var i = 0; i < aesKey.Length; i++) aesKey[i] = (byte)(i + 1);
            var sp2 = BuildScopedSpWithProtector(conn, registry,
                new NodePilot.Data.Security.AesGcmSecretProtector(aesKey));

            // No "{{globals." anywhere: the structured operand is the only reference.
            var def = """
                {"nodes":[{"id":"trigger-1","type":"activity","position":{"x":0,"y":0},"data":{"activityType":"manualTrigger","config":{}}},
                  {"id":"s1","type":"activity","position":{"x":0,"y":0},"data":{"activityType":"log","config":{"message":"deploy"}}}],
                 "edges":[{"id":"e1","source":"trigger-1","target":"s1","data":{"conditionExpression":
                    {"type":"comparison","left":{"kind":"variable","source":"global","name":"DEPLOY_STAGE"},
                     "op":"==","right":{"kind":"literal","value":"production"}}}}]}
                """;
            var workflow = new Workflow { Id = Guid.NewGuid(), Name = "StructuredBrokenSecret", DefinitionJson = def };
            db.Workflows.Add(workflow);
            await db.SaveChangesAsync();

            var engine = new WorkflowEngine(db, NullLogger<WorkflowEngine>.Instance, sp2, Mock.Of<IExecutionNotifier>());
            var execution = await engine.ExecuteAsync(workflow, "test", CancellationToken.None);

            execution.Status.Should().Be(ExecutionStatus.Failed);
            execution.ErrorMessage.Should().Contain("DEPLOY_STAGE").And.Contain("could not be decrypted");
            executorCalls.Value.Should().Be(0);
            db.StepExecutions.Where(s => s.WorkflowExecutionId == execution.Id)
                .Should().BeEmpty("the run fails before the first step");
        }
        finally { conn.Dispose(); }
    }
}
