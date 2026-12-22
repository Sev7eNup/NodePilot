using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NodePilot.Core.Enums;
using NodePilot.Core.Interfaces;
using NodePilot.Core.Models;
using NodePilot.Data;
using NodePilot.Engine.Activities;
using NodePilot.Engine.Tests.Helpers;
using Xunit;

namespace NodePilot.Engine.Tests;

/// <summary>
/// End-to-end integration tests for the step debugger. Pattern: start a workflow that has
/// a breakpointed step (as a fire-and-forget task), poll until the execution is paused,
/// trigger resume, then wait for completion. Verifies that the engine's pause/resume
/// machinery correctly interoperates with the external resume-command interface.
/// </summary>
[Collection("SerialEngineTests")]
public class WorkflowEngineDebugTests
{
    private readonly NodePilotDbContext _db;
    private readonly IServiceProvider _serviceProvider;
    private readonly Mock<IActivityExecutor> _mockExecutor;
    private readonly Mock<IExecutionNotifier> _notifier;
    private Dictionary<string, string>? _capturedVariables;
    private readonly WorkflowEngine _engine;

    public WorkflowEngineDebugTests()
    {
        _mockExecutor = new Mock<IActivityExecutor>();
        _mockExecutor.Setup(e => e.ActivityType).Returns("runScript");
        _mockExecutor.Setup(e => e.ExecuteAsync(
                It.IsAny<StepExecutionContext>(),
                It.IsAny<JsonElement>(),
                It.IsAny<CancellationToken>()))
            .Callback<StepExecutionContext, JsonElement, CancellationToken>((ctx, _, _) =>
            {
                // Snapshot the variables at execute time so we can verify that resume
                // overrides were actually merged in.
                _capturedVariables = new Dictionary<string, string>(ctx.Variables);
            })
            .ReturnsAsync(new ActivityResult { Success = true, Output = "OK" });

        // Plain manualTrigger root stub — MUST NOT share the runScript capture callback,
        // otherwise the trigger would clobber _capturedVariables before the breakpointed step runs.
        var manualTriggerExecutor = new Mock<IActivityExecutor>();
        manualTriggerExecutor.Setup(e => e.ActivityType).Returns("manualTrigger");
        manualTriggerExecutor.Setup(e => e.ExecuteAsync(
                It.IsAny<StepExecutionContext>(),
                It.IsAny<JsonElement>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActivityResult { Success = true, Output = "{}" });

        var registry = new ActivityRegistry(new[] { _mockExecutor.Object, manualTriggerExecutor.Object });
        (_db, var sp, _) = TestDbContext.CreateWithScopedServices(registry);
        _serviceProvider = sp;
        _notifier = new Mock<IExecutionNotifier>();
        _engine = new WorkflowEngine(_db, NullLogger<WorkflowEngine>.Instance, _serviceProvider, _notifier.Object);
    }

    /// <summary>Builds a two-node workflow with a breakpoint on the second step. The engine
    /// runs step 1 immediately (no breakpoint), reaches step 2, and pauses there. The test
    /// can then inspect the paused state and trigger resume.</summary>
    private static string BuildBreakpointWorkflow(bool breakpointOnFirstStep = false, bool breakpointOnSecondStep = true)
    {
        var bp1 = breakpointOnFirstStep ? ",\"breakpoint\":true" : "";
        var bp2 = breakpointOnSecondStep ? ",\"breakpoint\":true" : "";
        return "{\"nodes\":[" +
               "{\"id\":\"trigger-1\",\"type\":\"activity\",\"position\":{\"x\":0,\"y\":0},\"data\":{\"activityType\":\"manualTrigger\",\"config\":{}}}," +
               "{\"id\":\"step-1\",\"type\":\"activity\",\"position\":{\"x\":0,\"y\":0},\"data\":{\"activityType\":\"runScript\",\"config\":{}" + bp1 + "}}," +
               "{\"id\":\"step-2\",\"type\":\"activity\",\"position\":{\"x\":0,\"y\":0},\"data\":{\"activityType\":\"runScript\",\"config\":{}" + bp2 + "}}" +
               "],\"edges\":[{\"id\":\"te\",\"source\":\"trigger-1\",\"target\":\"step-1\"},{\"id\":\"e1\",\"source\":\"step-1\",\"target\":\"step-2\"}]}";
    }

    private Workflow CreateWorkflow(string definitionJson) => new Workflow
    {
        Id = Guid.NewGuid(),
        Name = "TestWF",
        DefinitionJson = definitionJson,
    };

    /// <summary>Poll helper — waits until <paramref name="predicate"/> becomes true or times out.
    /// The debug flow inherently has async phases with no SignalR receiver in tests, so
    /// polling is the most pragmatic approach here rather than wiring up TaskCompletionSources
    /// in the test code.</summary>
    private static async Task WaitFor(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(20);
        }
        throw new TimeoutException($"Predicate didn't become true within {timeoutMs}ms");
    }

    [Fact]
    public async Task BreakpointWithDebugEnabled_Pauses_ThenResumeContinues()
    {
        var wf = CreateWorkflow(BuildBreakpointWorkflow(breakpointOnFirstStep: false, breakpointOnSecondStep: true));
        _db.Workflows.Add(wf);
        await _db.SaveChangesAsync();

        // Fire-and-forget — the task blocks at the pause until we call Resume.
        var runTask = _engine.ExecuteAsync(wf, "debug", CancellationToken.None, debugEnabled: true);

        // Wait for the pause: the engine should pause at step-2.
        await WaitFor(() => _engine.GetPausedSnapshots(wf.Executions.Select(e => e.Id).FirstOrDefault()) is var _ &&
                             _db.WorkflowExecutions.AsNoTracking().FirstOrDefault() is { } exec &&
                             _engine.GetPausedSnapshots(exec.Id).Any(p => p.StepId == "step-2"));

        var execution = _db.WorkflowExecutions.AsNoTracking().First();
        _engine.GetPausedSnapshots(execution.Id).Should().Contain(p => p.StepId == "step-2");

        // step-1 should be terminal (Succeeded) by now; step-2 is Paused.
        var step2Row = _db.StepExecutions.AsNoTracking().First(s => s.StepId == "step-2");
        step2Row.Status.Should().Be(ExecutionStatus.Paused);
        step2Row.VariablesSnapshot.Should().NotBeNull();
        step2Row.PausedAt.Should().NotBeNull();

        // Resume with Continue.
        _engine.Resume(execution.Id, "step-2", DebugResumeCommand.Continue, null).Should().BeTrue();

        var final = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        final.Status.Should().Be(ExecutionStatus.Succeeded);
        _capturedVariables.Should().NotBeNull();
    }

    [Fact]
    public async Task ManualFalseBreakpointCondition_DoesNotPause()
    {
        var definition = BuildBreakpointWorkflow().Replace("\"breakpoint\":true",
            "\"breakpoint\":true,\"breakpointCondition\":\"{{manual.flag}}\"");
        var workflow = CreateWorkflow(definition);
        _db.Workflows.Add(workflow);
        await _db.SaveChangesAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await _engine.ExecuteAsync(workflow, "debug", timeout.Token,
            new Dictionary<string, string> { ["flag"] = "false" }, debugEnabled: true);
        result.Status.Should().Be(ExecutionStatus.Succeeded);
        _notifier.Verify(n => n.StepPausedAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<DateTime>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task BreakpointSnapshot_RedactsSensitiveVariableNamesInStorageAndLiveEvent()
    {
        var wf = CreateWorkflow(BuildBreakpointWorkflow(breakpointOnFirstStep: false, breakpointOnSecondStep: true));
        _db.Workflows.Add(wf);
        await _db.SaveChangesAsync();

        var runTask = _engine.ExecuteAsync(
            wf,
            "debug",
            CancellationToken.None,
            inputParameters: new Dictionary<string, string>
            {
                ["dbPassword"] = "opaque-secret-value",
                ["serverName"] = "web01",
            },
            debugEnabled: true);

        await WaitFor(() => _db.WorkflowExecutions.AsNoTracking().FirstOrDefault() is { } exec
                            && _engine.GetPausedSnapshots(exec.Id).Any(p => p.StepId == "step-2"));

        var execution = _db.WorkflowExecutions.AsNoTracking().First();
        var step = _db.StepExecutions.AsNoTracking().Single(row => row.StepId == "step-2");
        using var snapshot = JsonDocument.Parse(step.VariablesSnapshot!);
        snapshot.RootElement.GetProperty("manual.dbPassword").GetString()
            .Should().Be(NodePilot.Engine.Security.OutputRedactor.Placeholder);
        snapshot.RootElement.GetProperty("manual.serverName").GetString().Should().Be("web01");
        step.VariablesSnapshot.Should().NotContain("opaque-secret-value");

        _notifier.Verify(notifier => notifier.StepPausedAsync(
            execution.Id,
            wf.Id,
            "step-2",
            It.IsAny<string?>(),
            It.Is<IReadOnlyDictionary<string, string>>(values =>
                values["manual.dbPassword"] == NodePilot.Engine.Security.OutputRedactor.Placeholder
                && values["manual.serverName"] == "web01"),
            It.IsAny<DateTime>(),
            It.IsAny<string>()), Times.Once);

        _engine.Resume(execution.Id, "step-2", DebugResumeCommand.Continue, null).Should().BeTrue();
        (await runTask.WaitAsync(TimeSpan.FromSeconds(5))).Status.Should().Be(ExecutionStatus.Succeeded);
    }

    [Fact]
    public async Task DebugDisabled_BreakpointIgnored_RunsToCompletion()
    {
        // Breakpoint is present in the JSON, but debugEnabled=false -> the engine should ignore it.
        var wf = CreateWorkflow(BuildBreakpointWorkflow(breakpointOnFirstStep: true, breakpointOnSecondStep: true));
        _db.Workflows.Add(wf);
        await _db.SaveChangesAsync();

        var final = await _engine.ExecuteAsync(wf, "manual", CancellationToken.None, debugEnabled: false)
            .WaitAsync(TimeSpan.FromSeconds(3));

        final.Status.Should().Be(ExecutionStatus.Succeeded);
    }

    [Fact]
    public async Task Resume_WithOverrides_InjectsIntoExecutorVariables()
    {
        var wf = CreateWorkflow(BuildBreakpointWorkflow(breakpointOnFirstStep: false, breakpointOnSecondStep: true));
        _db.Workflows.Add(wf);
        await _db.SaveChangesAsync();

        var runTask = _engine.ExecuteAsync(wf, "debug", CancellationToken.None, debugEnabled: true);

        await WaitFor(() => _db.WorkflowExecutions.AsNoTracking().FirstOrDefault() is { } exec &&
                             _engine.GetPausedSnapshots(exec.Id).Any(p => p.StepId == "step-2"));

        var execution = _db.WorkflowExecutions.AsNoTracking().First();
        _capturedVariables = null; // reset — only step-2's variables matter here
        _engine.Resume(execution.Id, "step-2", DebugResumeCommand.Continue,
            new Dictionary<string, string> { ["manual.injected"] = "hello" }).Should().BeTrue();

        var final = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        final.Status.Should().Be(ExecutionStatus.Succeeded);
        _capturedVariables.Should().NotBeNull();
        _capturedVariables!.Should().ContainKey("manual.injected").WhoseValue.Should().Be("hello");
    }

    [Fact]
    public async Task StopCommand_CancelsExecution()
    {
        var wf = CreateWorkflow(BuildBreakpointWorkflow(breakpointOnFirstStep: false, breakpointOnSecondStep: true));
        _db.Workflows.Add(wf);
        await _db.SaveChangesAsync();

        var runTask = _engine.ExecuteAsync(wf, "debug", CancellationToken.None, debugEnabled: true);

        await WaitFor(() => _db.WorkflowExecutions.AsNoTracking().FirstOrDefault() is { } exec &&
                             _engine.GetPausedSnapshots(exec.Id).Any(p => p.StepId == "step-2"));

        var execution = _db.WorkflowExecutions.AsNoTracking().First();
        _engine.Resume(execution.Id, "step-2", DebugResumeCommand.Stop, null).Should().BeTrue();

        var final = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        final.Status.Should().Be(ExecutionStatus.Cancelled);
    }

    /// <summary>Builds a two-node workflow whose second step has a literal breakpointCondition.
    /// Use this to verify the parser actually populates BreakpointCondition AND the engine's
    /// truthy/falsy gate honors it. A literal value isolates the gate logic from variable
    /// resolution.</summary>
    private static string BuildConditionalBreakpointWorkflow(string condition) =>
        "{\"nodes\":[" +
        "{\"id\":\"trigger-1\",\"type\":\"activity\",\"position\":{\"x\":0,\"y\":0},\"data\":{\"activityType\":\"manualTrigger\",\"config\":{}}}," +
        "{\"id\":\"step-1\",\"type\":\"activity\",\"position\":{\"x\":0,\"y\":0},\"data\":{\"activityType\":\"runScript\",\"config\":{}}}," +
        "{\"id\":\"step-2\",\"type\":\"activity\",\"position\":{\"x\":0,\"y\":0},\"data\":{\"activityType\":\"runScript\",\"breakpoint\":true,\"breakpointCondition\":\"" + condition + "\",\"config\":{}}}" +
        "],\"edges\":[{\"id\":\"te\",\"source\":\"trigger-1\",\"target\":\"step-1\"},{\"id\":\"e1\",\"source\":\"step-1\",\"target\":\"step-2\"}]}";

    [Fact]
    public async Task BreakpointCondition_TruthyValue_PausesAtBreakpoint()
    {
        // Regression: the parser must populate `breakpointCondition`, otherwise the gate
        // branch in WorkflowEngine.cs never fires and the feature silently stops working.
        var wf = CreateWorkflow(BuildConditionalBreakpointWorkflow("true"));
        _db.Workflows.Add(wf);
        await _db.SaveChangesAsync();

        var runTask = _engine.ExecuteAsync(wf, "debug", CancellationToken.None, debugEnabled: true);

        await WaitFor(() => _db.WorkflowExecutions.AsNoTracking().FirstOrDefault() is { } exec &&
                             _engine.GetPausedSnapshots(exec.Id).Any(p => p.StepId == "step-2"));

        var execution = _db.WorkflowExecutions.AsNoTracking().First();
        _engine.GetPausedSnapshots(execution.Id).Should().Contain(p => p.StepId == "step-2");

        _engine.Resume(execution.Id, "step-2", DebugResumeCommand.Continue, null).Should().BeTrue();
        var final = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        final.Status.Should().Be(ExecutionStatus.Succeeded);
    }

    [Fact]
    public async Task BreakpointCondition_FalsyValue_DoesNotPause()
    {
        // breakpoint:true + breakpointCondition resolved to "false" -> engine skips the pause.
        // Without the parser fix, this test would still pass by accident (BreakpointCondition
        // =null means "always pause", so the test would wait for a pause and time out).
        // Combined with the truthy test above, this covers both code paths.
        var wf = CreateWorkflow(BuildConditionalBreakpointWorkflow("false"));
        _db.Workflows.Add(wf);
        await _db.SaveChangesAsync();

        var final = await _engine.ExecuteAsync(wf, "debug", CancellationToken.None, debugEnabled: true)
            .WaitAsync(TimeSpan.FromSeconds(3));

        final.Status.Should().Be(ExecutionStatus.Succeeded);
    }

    [Fact]
    public async Task CancelDuringPause_UnblocksEngineCleanly()
    {
        // Regression: the cancel endpoint must not have to wait for the pause guard — it
        // has to actively release the pending TaskCompletionSource. Otherwise /cancel would
        // appear to hang forever.
        var wf = CreateWorkflow(BuildBreakpointWorkflow(breakpointOnFirstStep: false, breakpointOnSecondStep: true));
        _db.Workflows.Add(wf);
        await _db.SaveChangesAsync();

        var runTask = _engine.ExecuteAsync(wf, "debug", CancellationToken.None, debugEnabled: true);

        await WaitFor(() => _db.WorkflowExecutions.AsNoTracking().FirstOrDefault() is { } exec &&
                             _engine.GetPausedSnapshots(exec.Id).Any(p => p.StepId == "step-2"));

        var execution = _db.WorkflowExecutions.AsNoTracking().First();
        (await _engine.CancelAsync(execution.Id)).Should().BeTrue();

        var final = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        final.Status.Should().Be(ExecutionStatus.Cancelled);
    }
}

/// <summary>
/// A pause snapshot carries only the globals the paused step references, masks secret globals by
/// their classification, and is gone from the execution history once the pause ends.
/// </summary>
[Collection("SerialEngineTests")]
public class WorkflowEngineDebugSnapshotTests
{
    private const string Definition =
        "{\"nodes\":[" +
        "{\"id\":\"trigger-1\",\"type\":\"activity\",\"position\":{\"x\":0,\"y\":0},\"data\":{\"activityType\":\"manualTrigger\",\"config\":{}}}," +
        "{\"id\":\"step-2\",\"type\":\"activity\",\"position\":{\"x\":0,\"y\":0},\"data\":{\"activityType\":\"runScript\",\"breakpoint\":true," +
        "\"config\":{\"script\":\"Invoke-Thing {{globals.REGION}} {{globals.BILLING_KEY}}\"}}}" +
        "],\"edges\":[{\"id\":\"te\",\"source\":\"trigger-1\",\"target\":\"step-2\"}]}";

    [Theory]
    [InlineData("continue")]
    [InlineData("stop")]
    [InlineData("cancel")]
    [InlineData("expiry")]
    public async Task DebugPause_UnrelatedAndSecretGlobals_StayOutOfLiveViewAndHistory(string outcome)
    {
        var script = new Mock<IActivityExecutor>();
        script.Setup(e => e.ActivityType).Returns("runScript");
        script.Setup(e => e.ExecuteAsync(It.IsAny<StepExecutionContext>(), It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActivityResult { Success = true, Output = "OK" });
        var trigger = new Mock<IActivityExecutor>();
        trigger.Setup(e => e.ActivityType).Returns("manualTrigger");
        trigger.Setup(e => e.ExecuteAsync(It.IsAny<StepExecutionContext>(), It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActivityResult { Success = true, Output = "{}" });
        var registry = new ActivityRegistry(new[] { script.Object, trigger.Object });

        var globals = new StubGlobalVariableStore(
            ("REGION", "eu-west"),
            ("BILLING_KEY", "opaque-billing-value"),
            ("UNRELATED", "opaque-unrelated-value"));
        globals.SetSecret("BILLING_KEY", true);
        globals.SetSecret("UNRELATED", true);

        var (db, _, connection) = TestDbContext.CreateWithScopedServices(registry);
        using var connectionLifetime = connection;
        await using var dbLifetime = db;
        // The default test provider has no globals store; this one adds it on the same connection.
        var services = new ServiceCollection();
        services.AddDbContext<NodePilotDbContext>(options => options.UseSqlite(connection));
        services.AddScoped(_ => registry);
        services.AddSingleton<IGlobalVariableStore>(globals);
        await using var provider = services.BuildServiceProvider();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Engine:Debug:MaxPauseMinutes"] = outcome == "expiry" ? "0" : "10",
            })
            .Build();

        WorkflowEngine? engine = null;
        IReadOnlyDictionary<string, string>? live = null, polled = null, persisted = null;
        var notifier = new Mock<IExecutionNotifier>();
        notifier.Setup(n => n.StepPausedAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), "step-2",
                It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<DateTime>(), It.IsAny<string>()))
            .Returns<Guid, Guid, string, string?, IReadOnlyDictionary<string, string>, DateTime, string>(
                async (executionId, _, stepId, _, values, _, _) =>
                {
                    live = new Dictionary<string, string>(values);
                    // An expiring guard can already have removed the pending pause.
                    polled = engine!.GetPausedSnapshots(executionId).SingleOrDefault()?.Variables;
                    var row = db.StepExecutions.AsNoTracking().Single(s => s.WorkflowExecutionId == executionId && s.StepId == stepId);
                    persisted = JsonSerializer.Deserialize<Dictionary<string, string>>(row.VariablesSnapshot!);
                    switch (outcome)
                    {
                        case "continue": engine.Resume(executionId, stepId, DebugResumeCommand.Continue, null).Should().BeTrue(); break;
                        case "stop": engine.Resume(executionId, stepId, DebugResumeCommand.Stop, null).Should().BeTrue(); break;
                        case "cancel": (await engine.CancelAsync(executionId)).Should().BeTrue(); break;
                    }
                });
        engine = new WorkflowEngine(db, NullLogger<WorkflowEngine>.Instance, provider, notifier.Object, configuration);

        var workflow = new Workflow { Id = Guid.NewGuid(), Name = "SnapshotWF", DefinitionJson = Definition };
        db.Workflows.Add(workflow);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var final = await engine.ExecuteAsync(workflow, "debug", CancellationToken.None, debugEnabled: true)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        var expectedGlobals = new Dictionary<string, string>
        {
            ["globals.REGION"] = "eu-west",
            ["globals.BILLING_KEY"] = NodePilot.Engine.Security.OutputRedactor.Placeholder,
        };
        AssertGlobals(persisted, expectedGlobals);
        AssertGlobals(live, expectedGlobals);
        // An expiring guard can end the pause before the paused-steps view is read.
        if (outcome != "expiry") AssertGlobals(polled, expectedGlobals);

        if (outcome == "continue") final.Status.Should().Be(ExecutionStatus.Succeeded);
        else if (outcome != "expiry") final.Status.Should().Be(ExecutionStatus.Cancelled);
        var stepRow = await db.StepExecutions.AsNoTracking().SingleAsync(
            s => s.WorkflowExecutionId == final.Id && s.StepId == "step-2", TestContext.Current.CancellationToken);
        stepRow.VariablesSnapshot.Should().BeNull("the execution history must not keep the pause snapshot");
        engine.GetPausedSnapshots(final.Id).Should().BeEmpty();
    }

    private static void AssertGlobals(IReadOnlyDictionary<string, string>? snapshot, Dictionary<string, string> expected)
    {
        snapshot.Should().NotBeNull();
        snapshot!.Where(entry => entry.Key.StartsWith("globals.", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(entry => entry.Key, entry => entry.Value)
            .Should().BeEquivalentTo(expected);
        snapshot.Values.Should().NotContain(new[] { "opaque-billing-value", "opaque-unrelated-value" });
    }
}

/// <summary>
/// Debug overrides must reach the activities that consume the RESOLVED config, not only the
/// PowerShell-backed ones that re-resolve their own templates. StepRunner baked the config before
/// the pause, so for every other activity type — restApi, sql, emailNotification, log, … — the
/// edited value was silently discarded: the resume returned 204, the inspector cleared its dirty
/// markers, and the step ran green against the pre-edit value.
/// </summary>
[Collection("SerialEngineTests")]
public class WorkflowEngineDebugOverrideTests
{
    private readonly NodePilotDbContext _db;
    private readonly WorkflowEngine _engine;
    private JsonElement? _capturedConfig;
    private StepExecutionContext? _capturedContext;

    public WorkflowEngineDebugOverrideTests()
    {
        // "log" stands in for every activity that consumes the resolved JsonElement.
        var logExecutor = new Mock<IActivityExecutor>();
        logExecutor.Setup(e => e.ActivityType).Returns("log");
        logExecutor.Setup(e => e.ExecuteAsync(
                It.IsAny<StepExecutionContext>(), It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .Callback<StepExecutionContext, JsonElement, CancellationToken>((ctx, cfg, _) =>
            {
                _capturedContext = ctx;
                _capturedConfig = cfg.Clone();
            })
            .ReturnsAsync(new ActivityResult { Success = true, Output = "logged" });

        var manualTriggerExecutor = new Mock<IActivityExecutor>();
        manualTriggerExecutor.Setup(e => e.ActivityType).Returns("manualTrigger");
        manualTriggerExecutor.Setup(e => e.ExecuteAsync(
                It.IsAny<StepExecutionContext>(), It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActivityResult
            {
                Success = true,
                Output = "{}",
                OutputParameters = new() { ["region"] = "old" },
            });

        var registry = new ActivityRegistry(new[] { logExecutor.Object, manualTriggerExecutor.Object, new DecisionActivity() });
        (_db, var sp, _) = TestDbContext.CreateWithScopedServices(registry);
        _engine = new WorkflowEngine(_db, NullLogger<WorkflowEngine>.Instance, sp, Mock.Of<IExecutionNotifier>());
    }

    private static async Task WaitFor(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(20);
        }
        throw new TimeoutException($"Predicate didn't become true within {timeoutMs}ms");
    }

    [Fact]
    public async Task Resume_WithOverride_ReResolvesTheConfigForAConfigDrivenActivity()
    {
        const string definition =
            "{\"nodes\":[" +
            "{\"id\":\"trigger-1\",\"type\":\"activity\",\"position\":{\"x\":0,\"y\":0},\"data\":{\"activityType\":\"manualTrigger\",\"config\":{}}}," +
            "{\"id\":\"step-2\",\"type\":\"activity\",\"position\":{\"x\":0,\"y\":0}," +
            "\"data\":{\"activityType\":\"log\",\"config\":{\"message\":\"target={{manual.target}}\"},\"breakpoint\":true}}" +
            "],\"edges\":[{\"id\":\"te\",\"source\":\"trigger-1\",\"target\":\"step-2\"}]}";

        var wf = new Workflow { Id = Guid.NewGuid(), Name = "OverrideWF", DefinitionJson = definition };
        _db.Workflows.Add(wf);
        await _db.SaveChangesAsync();

        var runTask = _engine.ExecuteAsync(wf, "debug", CancellationToken.None,
            inputParameters: new Dictionary<string, string> { ["target"] = "BADHOST" },
            debugEnabled: true);

        await WaitFor(() => _db.WorkflowExecutions.AsNoTracking().FirstOrDefault() is { } exec
                            && _engine.GetPausedSnapshots(exec.Id).Any(p => p.StepId == "step-2"));

        var execution = _db.WorkflowExecutions.AsNoTracking().First();
        _engine.Resume(execution.Id, "step-2", DebugResumeCommand.Continue,
            new Dictionary<string, string> { ["manual.target"] = "GOODHOST" }).Should().BeTrue();

        var final = await runTask.WaitAsync(TimeSpan.FromSeconds(10));

        final.Status.Should().Be(ExecutionStatus.Succeeded);
        _capturedConfig.Should().NotBeNull();
        _capturedConfig!.Value.GetProperty("message").GetString()
            .Should().Be("target=GOODHOST",
                "the config is resolved before the pause, so an override has to trigger a re-resolve");
    }

    private async Task<StepExecution> RunWithOverridesAsync(
        string stepData, Dictionary<string, string> inputs, Dictionary<string, string> overrides)
    {
        var definition =
            "{\"nodes\":[" +
            "{\"id\":\"trigger-1\",\"type\":\"activity\",\"position\":{\"x\":0,\"y\":0},\"data\":{\"activityType\":\"manualTrigger\",\"outputVariable\":\"vars\",\"config\":{}}}," +
            "{\"id\":\"step-2\",\"type\":\"activity\",\"position\":{\"x\":0,\"y\":0},\"data\":{\"breakpoint\":true," + stepData + "}}" +
            "],\"edges\":[{\"id\":\"te\",\"source\":\"trigger-1\",\"target\":\"step-2\"}]}";
        var wf = new Workflow { Id = Guid.NewGuid(), Name = "OverrideWF", DefinitionJson = definition };
        _db.Workflows.Add(wf);
        await _db.SaveChangesAsync();

        var runTask = _engine.ExecuteAsync(wf, "debug", CancellationToken.None,
            inputParameters: inputs, debugEnabled: true);
        await WaitFor(() => _db.WorkflowExecutions.AsNoTracking().FirstOrDefault() is { } exec
                            && _engine.GetPausedSnapshots(exec.Id).Any(p => p.StepId == "step-2"));
        var execution = _db.WorkflowExecutions.AsNoTracking().First();
        _engine.Resume(execution.Id, "step-2", DebugResumeCommand.Continue, overrides).Should().BeTrue();
        await runTask.WaitAsync(TimeSpan.FromSeconds(10));

        return await _db.StepExecutions.AsNoTracking().SingleAsync(s => s.StepId == "step-2");
    }

    [Theory]
    [InlineData("vars.param.region", "new", "new", "new")]
    [InlineData("trigger-1.param.region", "new", "new", "new")]
    // The short name is no published value of its own, so editing it changes only itself.
    [InlineData("region", "old", "old", "new")]
    public async Task Resume_WithOverride_ScriptVariablesFollowUnderEveryName(
        string key, string byAlias, string byStepId, string byShortName)
    {
        await RunWithOverridesAsync(
            "\"activityType\":\"log\",\"config\":{\"message\":\"x\"}", new(), new() { [key] = "new" });

        var variables = _capturedContext!.Variables;
        (variables["vars.param.region"], variables["trigger-1.param.region"], variables["region"])
            .Should().Be((byAlias, byStepId, byShortName));
    }

    private const string TargetedStep =
        "\"activityType\":\"log\",\"config\":{\"message\":\"on {{manual.target}}\"}," +
        "\"targetMachineId\":\"{{manual.target}}\",\"credentialId\":\"{{manual.credential}}\"";

    [Fact]
    public async Task Resume_WithOverride_RunsAndRecordsTheStepOnTheNewTarget()
    {
        var oldMachine = new ManagedMachine { Id = Guid.NewGuid(), Name = "Old", Hostname = "old-" + Guid.NewGuid().ToString("N") };
        var newMachine = new ManagedMachine { Id = Guid.NewGuid(), Name = "New", Hostname = "new-" + Guid.NewGuid().ToString("N") };
        _db.ManagedMachines.AddRange(oldMachine, newMachine);
        var newCredential = Guid.NewGuid();

        var step = await RunWithOverridesAsync(TargetedStep,
            new() { ["target"] = oldMachine.Hostname, ["credential"] = Guid.NewGuid().ToString() },
            new() { ["manual.target"] = newMachine.Hostname, ["manual.credential"] = newCredential.ToString() });

        step.Status.Should().Be(ExecutionStatus.Succeeded);
        step.TargetMachine.Should().Be(newMachine.Id.ToString());
        _capturedConfig!.Value.GetProperty("message").GetString().Should().Be("on " + newMachine.Hostname);
        _capturedContext!.ResolvedMachine!.Id.Should().Be(newMachine.Id);
        _capturedContext.TargetMachineId.Should().Be(newMachine.Id);
        _capturedContext.CredentialId.Should().Be(newCredential);
    }

    [Theory]
    [InlineData("manual.target", "", "resolved to an empty value")]
    [InlineData("manual.credential", "not-a-guid", "explicit credential")]
    public async Task Resume_WithUnusableTargetOrCredential_FailsInsteadOfRunningOnTheOldTarget(
        string key, string value, string expectedError)
    {
        var step = await RunWithOverridesAsync(TargetedStep,
            new() { ["target"] = "old-" + Guid.NewGuid().ToString("N"), ["credential"] = Guid.NewGuid().ToString() },
            new() { [key] = value });

        step.Status.Should().Be(ExecutionStatus.Failed);
        step.ErrorOutput.Should().Contain(expectedError);
        _capturedContext.Should().BeNull("the step must not run");
    }

    [Theory]
    [InlineData("{\"kind\":\"variable\",\"source\":\"manual\",\"name\":\"stage\"}", "manual.stage")]
    [InlineData("{\"kind\":\"variable\",\"stepId\":\"trigger-1\",\"field\":\"output\"}", "trigger-1.output")]
    public async Task Resume_WithOverride_DecisionSeesTheNewValue(string operand, string key)
    {
        var step = await RunWithOverridesAsync(
            "\"activityType\":\"decision\",\"config\":{\"cases\":[{\"name\":\"prod\",\"condition\":{\"type\":\"comparison\"," +
            "\"left\":" + operand + ",\"op\":\"==\",\"right\":{\"kind\":\"literal\",\"value\":\"production\"}}}]}",
            new() { ["stage"] = "test" },
            new() { [key] = "production" });

        step.Status.Should().Be(ExecutionStatus.Succeeded);
        step.OutputParametersJson.Should().Contain("\"case\":\"prod\"");
    }
}
