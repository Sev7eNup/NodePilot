using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NodePilot.Core.Interfaces;
using NodePilot.Core.Models;
using NodePilot.Data;
using NodePilot.Engine.Activities;
using NodePilot.Engine.Execution;
using NodePilot.Engine.PowerShell;
using NodePilot.Engine.Tests.Helpers;
using Xunit;

namespace NodePilot.Engine.Tests.Activities;

/// <summary>
/// Unit tests for the polling loop in <see cref="WaitForConditionActivity"/>. We mock the
/// remote session and have it return deterministic marker output so the test runs without
/// a real PowerShell engine. Goal: pin down the loop logic end-to-end (first match -> success,
/// timeout -> failure with an "attempts" count) without needing to restart the API process.
/// </summary>
public sealed class WaitForConditionActivityTests : IDisposable
{
    private readonly NodePilotDbContext _db;
    private readonly Mock<ICredentialStore> _credentialStore;
    private readonly Mock<IRemoteSessionFactory> _sessionFactory;
    private readonly Mock<IRemoteSession> _session;
    private readonly PowerShellEngineFactory _engineFactory = new(NullLoggerFactory.Instance);
    private readonly IConfiguration _configuration = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            // Probe admission reads WaitForCondition:AllowedHosts — a deliberately separate
            // list from RestApi:AllowedHosts, so that allowing a local probe does not also
            // open restApi's loopback/private-network exception.
            ["WaitForCondition:AllowedHosts:0"] = "db.internal",
            ["WaitForCondition:AllowedHosts:1"] = "api",
            ["WaitForCondition:AllowedHosts:2"] = "x",
            ["WaitForCondition:AllowedHosts:3"] = "localhost",
            // Use production posture to verify that the dedicated probe allowlist controls httpOk.
            ["RestApi:BlockPrivateNetworks"] = "true",
        })
        .Build();
    private readonly ManagedMachine _machine;
    private int _invocationCount;
    private readonly List<string> _capturedScripts = new();

    public WaitForConditionActivityTests()
    {
        _db = TestDbContext.Create();
        _credentialStore = new Mock<ICredentialStore>();

        _session = new Mock<IRemoteSession>();
        _session
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback<string, int?, CancellationToken>((script, _, _) => { _invocationCount++; _capturedScripts.Add(script); })
            .ReturnsAsync(() => new RemoteExecutionResult { Success = true, Output = "noop" });
        _session.Setup(s => s.DisposeAsync()).Returns(ValueTask.CompletedTask);

        _sessionFactory = new Mock<IRemoteSessionFactory>();
        _sessionFactory
            .Setup(f => f.CreateSessionAsync(It.IsAny<ManagedMachine>(), It.IsAny<Credential?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_session.Object);

        // A real, non-loopback machine -> the activity picks the remote path (session) instead
        // of the localhost bypass. The hostname is deliberately "example.net" so that
        // IsLoopbackHostname doesn't trigger the in-process fallback.
        _machine = new ManagedMachine
        {
            Id = Guid.NewGuid(),
            Name = "TestHost",
            Hostname = "host.example.net",
            WinRmPort = 5985,
            UseSsl = false,
            IsReachable = true,
        };
        _db.ManagedMachines.Add(_machine);
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private WaitForConditionActivity CreateActivity()
        => new(_sessionFactory.Object, _credentialStore.Object, _db, _engineFactory, _configuration);

    private StepExecutionContext CreateContext() => new()
    {
        WorkflowExecutionId = Guid.NewGuid(),
        StepId = "wait-step",
        TargetMachineId = _machine.Id,
        ResolvedMachine = _machine,
    };

    private static JsonElement ParseConfig(string json) => JsonDocument.Parse(json).RootElement;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_CancelledBeforeOrDuringPollDelay_PropagatesCancellation(bool beforeStart)
    {
        using var cancellation = new CancellationTokenSource();
        if (beforeStart) cancellation.Cancel();
        var execution = CreateActivity().ExecuteAsync(CreateContext(),
            ParseConfig("""{"script":"$false","intervalSeconds":60,"timeoutSeconds":120}"""), cancellation.Token);
        if (!beforeStart)
        {
            _invocationCount.Should().Be(1, "the synchronous mock completed the first poll before the delay");
            execution.IsCompleted.Should().BeFalse();
            cancellation.Cancel();
        }
        Func<Task> run = () => execution;
        await run.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ExecuteAsync_OnlyMachineIdKnown_PollsTheRegisteredRemoteMachine()
    {
        // Same resolution as every other remote activity: a target given only by id is looked up,
        // not silently replaced by a local run on the NodePilot host.
        _session
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new RemoteExecutionResult { Success = true, Output = "###NODEPILOT_COND:True###" });
        var context = new StepExecutionContext
        {
            WorkflowExecutionId = Guid.NewGuid(), StepId = "wait-step", TargetMachineId = _machine.Id,
        };

        var result = await CreateActivity().ExecuteAsync(context,
            ParseConfig("{\"script\":\"$true\",\"intervalSeconds\":1,\"timeoutSeconds\":10}"), CancellationToken.None);

        result.Success.Should().BeTrue(result.ErrorOutput);
        _sessionFactory.Verify(f => f.CreateSessionAsync(
            It.Is<ManagedMachine>(m => m.Id == _machine.Id), It.IsAny<Credential?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_FirstPollReturnsTrue_SucceedsAfterOneAttempt()
    {
        _session
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback<string, int?, CancellationToken>((script, _, _) => { _invocationCount++; _capturedScripts.Add(script); })
            .ReturnsAsync(() => new RemoteExecutionResult
            {
                Success = true,
                Output = "###NODEPILOT_COND:True###",
            });

        var activity = CreateActivity();
        var config = ParseConfig("{\"script\":\"$true\",\"intervalSeconds\":1,\"timeoutSeconds\":10}");

        var result = await activity.ExecuteAsync(CreateContext(), config, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Output.Should().Contain("Condition met after 1 attempt");
        result.OutputParameters["attempts"].Should().Be("1");
        result.OutputParameters["lastResult"].Should().Be("true");
        _invocationCount.Should().Be(1);
    }

    [Fact]
    public async Task ExecuteAsync_ConditionFlipsAfterThreePolls_SucceedsAtAttemptThree()
    {
        int call = 0;
        _session
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback<string, int?, CancellationToken>((script, _, _) => { _invocationCount++; _capturedScripts.Add(script); call++; })
            .ReturnsAsync(() => new RemoteExecutionResult
            {
                Success = true,
                // Three false polls, then true -> success on attempt 4.
                Output = call >= 4 ? "###NODEPILOT_COND:True###" : "###NODEPILOT_COND:False###",
            });

        var activity = CreateActivity();
        var config = ParseConfig("{\"script\":\"$x -eq 1\",\"intervalSeconds\":1,\"timeoutSeconds\":20}");

        var result = await activity.ExecuteAsync(CreateContext(), config, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.OutputParameters["attempts"].Should().Be("4");
    }

    [Fact]
    public async Task ExecuteAsync_AlwaysFalse_TimesOutWithAttemptCount()
    {
        var clock = new PollClock(DateTimeOffset.UtcNow);
        _session
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback<string, int?, CancellationToken>((script, _, _) =>
            {
                _invocationCount++;
                _capturedScripts.Add(script);
                if (_invocationCount == 2) clock.Advance(TimeSpan.FromSeconds(3));
            })
            .ReturnsAsync(() => new RemoteExecutionResult
            {
                Success = true,
                Output = "###NODEPILOT_COND:False###",
            });

        var activity = CreateActivity();
        activity.Clock = clock;
        // Only the mock advances the deadline clock: thread-pool contention cannot consume the
        // polling budget before the second attempt. The real delay/cancellation path still runs.
        var config = ParseConfig("{\"script\":\"$false\",\"intervalSeconds\":1,\"timeoutSeconds\":3}");

        var result = await activity.ExecuteAsync(CreateContext(), config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorOutput.Should().Contain("Timeout after 3s");
        _invocationCount.Should().Be(2);
        result.OutputParameters["attempts"].Should().Be("2");
        result.OutputParameters["lastResult"].Should().Be("false");
    }

    [Fact]
    public async Task ExecuteAsync_CheckSucceedsAfterTheDeadline_FailsAsATimeout()
    {
        var clock = new PollClock(DateTimeOffset.UtcNow);
        int? checkTimeoutSeconds = null;
        _session
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback<string, int?, CancellationToken>((_, seconds, _) =>
            {
                checkTimeoutSeconds = seconds;
                clock.Advance(TimeSpan.FromSeconds(90));
            })
            .ReturnsAsync(() => new RemoteExecutionResult { Success = true, Output = "###NODEPILOT_COND:True###" });

        var activity = CreateActivity();
        activity.Clock = clock;
        var config = ParseConfig("{\"script\":\"$true\",\"intervalSeconds\":1,\"timeoutSeconds\":30}");

        var result = await activity.ExecuteAsync(CreateContext(), config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorOutput.Should().Contain("Timeout after 30s").And.Contain("only after the timeout");
        result.OutputParameters!["attempts"].Should().Be("1");
        checkTimeoutSeconds.Should().Be(5, "the check is bounded by its own limit, which is below the remaining 30s");
    }

    [Fact]
    public async Task ExecuteAsync_LastCheckIsCappedAtTheRemainingBudget()
    {
        var clock = new PollClock(DateTimeOffset.UtcNow);
        var seen = new List<int?>();
        _session
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback<string, int?, CancellationToken>((_, seconds, _) =>
            {
                seen.Add(seconds);
                clock.Advance(TimeSpan.FromSeconds(1));
            })
            .ReturnsAsync(() => new RemoteExecutionResult { Success = true, Output = "###NODEPILOT_COND:False###" });

        var activity = CreateActivity();
        activity.Clock = clock;
        var config = ParseConfig("{\"script\":\"$false\",\"intervalSeconds\":1,\"timeoutSeconds\":3}");

        await activity.ExecuteAsync(CreateContext(), config, CancellationToken.None);

        seen.Should().NotBeEmpty();
        seen.Should().OnlyContain(s => s <= 3, "no check may be given more time than the step has left");
    }

    private sealed class PollClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan elapsed) => now += elapsed;
    }

    [Fact]
    public async Task ExecuteAsync_MissingScript_FailsImmediately()
    {
        var activity = CreateActivity();
        var config = ParseConfig("{\"intervalSeconds\":1,\"timeoutSeconds\":5}");

        var result = await activity.ExecuteAsync(CreateContext(), config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorOutput.Should().Contain("'script' is required");
        _invocationCount.Should().Be(0);
    }

    [Fact]
    public async Task ExecuteAsync_NoTargetMachine_RunsLocally()
    {
        // Hybrid behavior (matches RunScriptActivity): without a target machine the polling
        // runs locally in the API process instead of failing with "No target machine". We
        // verify that the remote-session mock was NEVER called — the local PowerShell engine
        // evaluates the trivial `$true` expression and reports back via the marker.
        var activity = CreateActivity();
        var ctx = new StepExecutionContext
        {
            WorkflowExecutionId = Guid.NewGuid(),
            StepId = "wait-step",
            // Deliberately no ResolvedMachine
        };
        var config = ParseConfig("{\"script\":\"$true\",\"intervalSeconds\":1,\"timeoutSeconds\":10}");

        var result = await activity.ExecuteAsync(ctx, config, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.OutputParameters.Should().ContainKey("attempts");
        _invocationCount.Should().Be(0);
    }

    [Fact]
    public async Task ExecuteAsync_LocalScriptCondition_RunsInWindowsPowerShellLikeARemoteStep()
    {
        // A free-form condition is user code: it must see the same modules as on a target machine.
        var activity = CreateActivity();
        var ctx = new StepExecutionContext { WorkflowExecutionId = Guid.NewGuid(), StepId = "wait-step" };
        var config = ParseConfig("{\"script\":\"$PSVersionTable.PSEdition -eq 'Desktop'\",\"intervalSeconds\":1,\"timeoutSeconds\":10}");

        var result = await activity.ExecuteAsync(ctx, config, CancellationToken.None);

        result.Success.Should().BeTrue(result.ErrorOutput);
    }

    [Theory]
    [InlineData("{\"script\":\"$true\",\"intervalSeconds\":1,\"timeoutSeconds\":5}", "powershell")]
    [InlineData("{\"conditionType\":\"script\",\"script\":\"$true\",\"intervalSeconds\":1,\"timeoutSeconds\":5}", "powershell")]
    [InlineData("{\"script\":\"$true\",\"engine\":\"runspace\",\"intervalSeconds\":1,\"timeoutSeconds\":5}", "runspace")]
    [InlineData("{\"script\":\"$true\",\"engine\":\"pwsh\",\"intervalSeconds\":1,\"timeoutSeconds\":5}", "pwsh")]
    [InlineData("{\"conditionType\":\"pathExists\",\"path\":\"C:\\\\\",\"engine\":\"pwsh\",\"intervalSeconds\":1,\"timeoutSeconds\":5}", "runspace")]
    [InlineData("{\"conditionType\":\"pathExists\",\"path\":\"C:\\\\\",\"intervalSeconds\":1,\"timeoutSeconds\":5}", "runspace")]
    [InlineData("{\"conditionType\":\"serviceRunning\",\"serviceName\":\"W32Time\",\"intervalSeconds\":1,\"timeoutSeconds\":5}", "runspace")]
    public async Task ExecuteAsync_Local_ScriptConditionsUseTheUserEngineTypedProbesThePool(string json, string expectedEngine)
    {
        var used = new List<string>();
        var factory = new PowerShellEngineFactory(
            new RecordingEngine("pwsh", used), new RecordingEngine("powershell", used), new RecordingEngine("runspace", used));
        var activity = new WaitForConditionActivity(_sessionFactory.Object, _credentialStore.Object, _db, factory, _configuration);
        var ctx = new StepExecutionContext { WorkflowExecutionId = Guid.NewGuid(), StepId = "wait-step" };

        var result = await activity.ExecuteAsync(ctx, ParseConfig(json), CancellationToken.None);

        result.Success.Should().BeTrue(result.ErrorOutput);
        used.Should().Equal(expectedEngine);
    }

    [Fact]
    public async Task ExecuteAsync_Local_WaitForAProcessBeforeTheFirstCheck_IsNotPartOfTheTimeout()
    {
        // The first check waited ten minutes for a script process and found the condition false.
        // The step's five seconds start after that wait, so a second check still happens.
        var engine = new QueueingEngine(firstWait: TimeSpan.FromMinutes(10), noProcessFromCall: int.MaxValue);
        var result = await RunScriptCondition(engine, timeoutSeconds: 5);

        result.Success.Should().BeTrue(result.ErrorOutput);
        engine.Requests.Should().HaveCount(2);
        engine.Requests[0].ProcessWaitTimeout.Should().BeNull("the first check waits for a process without a limit");
        engine.Requests[1].ProcessWaitTimeout!.Value.Should().BeGreaterThan(TimeSpan.FromMinutes(9));
    }

    [Fact]
    public async Task ExecuteAsync_Local_LaterCheckThatGetsNoProcessInTime_EndsAsTheStepsTimeout()
    {
        var engine = new QueueingEngine(firstWait: TimeSpan.Zero, noProcessFromCall: 2);
        var result = await RunScriptCondition(engine, timeoutSeconds: 30);

        result.Success.Should().BeFalse();
        result.ErrorOutput.Should().Contain("No script process became free").And.NotContain("could not be evaluated");
        result.OutputParameters!["attempts"].Should().Be("1", "the check that got no process is not an attempt");
        engine.Requests[1].ProcessWaitTimeout!.Value.Should().BePositive().And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task ExecuteAsync_Local_CheckThatRunsOutOfItsOwnTime_IsPolledAgain()
    {
        // Under load one check needed longer than its own limit. The step has 30 seconds, so the
        // next check decides, not the slow one.
        var engine = new SlowCheckEngine(slowChecks: 1);
        var result = await RunScriptCondition(engine, timeoutSeconds: 30);

        result.Success.Should().BeTrue(result.ErrorOutput);
        result.OutputParameters!["attempts"].Should().Be("2");
    }

    [Fact]
    public async Task ExecuteAsync_Local_EveryCheckRunsOutOfItsOwnTime_EndsAsTheStepsTimeout()
    {
        var engine = new SlowCheckEngine(slowChecks: int.MaxValue);
        var result = await RunScriptCondition(engine, timeoutSeconds: 1);

        result.Success.Should().BeFalse();
        result.ErrorOutput.Should().Contain("Timeout after 1s").And.Contain("Last error: Script execution timed out after 5s")
            .And.NotContain("could not be evaluated");
    }

    /// <summary>The first <c>slowChecks</c> checks run into their time limit, later ones find the condition true.</summary>
    private sealed class SlowCheckEngine(int slowChecks) : IPowerShellExecutionEngine
    {
        private int _calls;
        public string EngineType => "powershell";
        public bool IsAvailable => true;

        public Task<PowerShellExecutionResult> ExecuteAsync(PowerShellExecutionRequest request, CancellationToken ct)
            => Task.FromResult(++_calls <= slowChecks
                ? new PowerShellExecutionResult { Success = false, TimedOut = true, Error = "Script execution timed out after 5s" }
                : new PowerShellExecutionResult { Success = true, Output = "###NODEPILOT_COND:True###" });
    }

    private Task<ActivityResult> RunScriptCondition(IPowerShellExecutionEngine engine, int timeoutSeconds)
    {
        var factory = new PowerShellEngineFactory(engine, engine, engine);
        var activity = new WaitForConditionActivity(_sessionFactory.Object, _credentialStore.Object, _db, factory, _configuration);
        var ctx = new StepExecutionContext { WorkflowExecutionId = Guid.NewGuid(), StepId = "wait-step" };
        return activity.ExecuteAsync(
            ctx, ParseConfig("{\"script\":\"$x\",\"intervalSeconds\":1,\"timeoutSeconds\":" + timeoutSeconds + "}"), CancellationToken.None);
    }

    /// <summary>
    /// First check: condition false after <c>firstWait</c> in the process queue. Later checks:
    /// condition true, or no process in time from call <c>noProcessFromCall</c> on.
    /// </summary>
    private sealed class QueueingEngine(TimeSpan firstWait, int noProcessFromCall) : IPowerShellExecutionEngine
    {
        public string EngineType => "powershell";
        public bool IsAvailable => true;
        public List<PowerShellExecutionRequest> Requests { get; } = [];

        public Task<PowerShellExecutionResult> ExecuteAsync(PowerShellExecutionRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            if (Requests.Count >= noProcessFromCall)
                throw new ScriptProcessWaitTimeoutException(request.ProcessWaitTimeout!.Value);
            return Task.FromResult(Requests.Count == 1
                ? new PowerShellExecutionResult { Success = true, Output = "###NODEPILOT_COND:False###", ProcessWait = firstWait }
                : new PowerShellExecutionResult { Success = true, Output = "###NODEPILOT_COND:True###" });
        }
    }

    private sealed class RecordingEngine(string engineType, List<string> used) : IPowerShellExecutionEngine
    {
        public string EngineType => engineType;
        public bool IsAvailable => true;

        public Task<PowerShellExecutionResult> ExecuteAsync(PowerShellExecutionRequest request, CancellationToken ct)
        {
            used.Add(engineType);
            return Task.FromResult(new PowerShellExecutionResult { Success = true, Output = "###NODEPILOT_COND:True###" });
        }
    }

    [Fact]
    public async Task ExecuteAsync_WrapsUserScriptWithMarkerEmission()
    {
        // The script-wrapping logic matters: the wrapper must emit the ###NODEPILOT_COND:<bool>###
        // output marker, and the user's expression must be wrapped in try/catch — otherwise a
        // syntax error in the user's script would break the whole step.
        var activity = CreateActivity();
        var config = ParseConfig("{\"script\":\"Test-Path 'C:/foo'\",\"intervalSeconds\":1,\"timeoutSeconds\":2}");

        await activity.ExecuteAsync(CreateContext(), config, CancellationToken.None);

        _capturedScripts.Should().NotBeEmpty();
        var wrapped = _capturedScripts[0];
        wrapped.Should().Contain("###NODEPILOT_COND:");
        wrapped.Should().Contain("Test-Path 'C:/foo'");
        wrapped.Should().Contain("try {");
        wrapped.Should().Contain("[bool]");
    }

    [Fact]
    public async Task ExecuteAsync_LocalConditionThatCannotParse_FailsAtOnceWithTheError()
    {
        // The ternary operator does not exist in Windows PowerShell 5.1.
        var activity = CreateActivity();
        var ctx = new StepExecutionContext { WorkflowExecutionId = Guid.NewGuid(), StepId = "wait-step" };
        var config = ParseConfig("{\"script\":\"$true ? 1 : 0\",\"intervalSeconds\":1,\"timeoutSeconds\":30}");

        var result = await activity.ExecuteAsync(ctx, config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorOutput.Should().StartWith("The condition could not be evaluated:");
        result.OutputParameters["attempts"].Should().Be("1");
    }

    [Fact]
    public async Task ExecuteAsync_RemoteErrorWithoutMarker_KeepsPollingAndNamesTheErrorOnTimeout()
    {
        _session
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback<string, int?, CancellationToken>((_, _, _) => _invocationCount++)
            .ReturnsAsync(() => new RemoteExecutionResult { Success = false, Output = "", ErrorOutput = "connection reset" });

        var result = await CreateActivity().ExecuteAsync(
            CreateContext(), ParseConfig("{\"script\":\"$true\",\"intervalSeconds\":1,\"timeoutSeconds\":3}"), CancellationToken.None);

        result.Success.Should().BeFalse();
        _invocationCount.Should().BeGreaterThanOrEqualTo(2);
        result.ErrorOutput.Should().Contain("Timeout after 3s").And.Contain("Last error: connection reset");
    }

    [Fact]
    public async Task ExecuteAsync_RemotePolls_LeasesAndDisposesSessionPerPoll()
    {
        // Quota hardening (closes an enterprise-scale gap): each poll iteration leases its own
        // session and disposes it before the next poll starts. If we went back to holding a
        // single session for the entire wait duration (the old code), every waitForCondition
        // step would tie up a WinRM shell slot on the target machine for the full timeout (up
        // to 300s) — with MaxShellsPerUser=10, just 10 parallel waits would be enough to lock
        // out all other steps against that host.
        int call = 0;
        _session
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback<string, int?, CancellationToken>((_, _, _) => { _invocationCount++; call++; })
            .ReturnsAsync(() => new RemoteExecutionResult
            {
                Success = true,
                Output = call >= 3 ? "###NODEPILOT_COND:True###" : "###NODEPILOT_COND:False###",
            });

        var activity = CreateActivity();
        var config = ParseConfig("{\"script\":\"$true\",\"intervalSeconds\":1,\"timeoutSeconds\":10}");

        var result = await activity.ExecuteAsync(CreateContext(), config, CancellationToken.None);

        result.Success.Should().BeTrue();
        _invocationCount.Should().Be(3);
        _sessionFactory.Verify(
            f => f.CreateSessionAsync(It.IsAny<ManagedMachine>(), It.IsAny<Credential?>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3),
            "Per-Poll-Session: jede Iteration leased eine eigene Session statt eine über die ganze Dauer zu halten");
        _session.Verify(s => s.DisposeAsync(), Times.Exactly(3),
            "Per-Poll-Session: jede Iteration disposed die Session vor dem Sleep, sonst bleibt der Shell-Slot belegt");
    }

    [Fact]
    public async Task ExecuteAsync_CancelledMidPoll_PropagatesCancellation()
    {
        // Preserve the scheduler's cancellation classification, including waitAny losers.
        _session
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new RemoteExecutionResult { Success = true, Output = "###NODEPILOT_COND:False###" });

        var activity = CreateActivity();
        var config = ParseConfig("{\"script\":\"$false\",\"intervalSeconds\":2,\"timeoutSeconds\":30}");
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(300));

        var run = () => activity.ExecuteAsync(CreateContext(), config, cts.Token);
        await run.Should().ThrowAsync<OperationCanceledException>();
    }

    // ---- Typed sub-modes (added 2026-05-17 — closes the "dynamic path doesn't work in the
    //      script field" gap). The script-field stays protected from {{...}} resolution, but the
    //      sub-mode fields (path/serviceName/host/port/url) are normal config and can be
    //      driven by upstream outputs safely because we PowerShell-quote the values
    //      ourselves. The unit tests pin the expression shape so an accidental refactor
    //      can't silently break the contract these fixtures rely on.

    [Fact]
    public void BuildConditionExpression_Default_TreatsAsScriptMode()
    {
        var expr = WaitForConditionActivity.BuildConditionExpression(
            ParseConfig("{\"script\":\"$true\"}"));
        expr.Should().Be("$true");
    }

    [Fact]
    public void BuildConditionExpression_ScriptMode_RejectsTemplateResidue()
    {
        // The original guard moves into the builder. Authors who try to slip a
        // {{...}} into `script` must be pointed at the typed sub-modes instead of
        // getting silent injection.
        Action act = () => WaitForConditionActivity.BuildConditionExpression(
            ParseConfig("{\"script\":\"Test-Path {{prep.param.flagPath}}\"}"));
        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*must not contain {{...}} templates*pathExists*");
    }

    [Fact]
    public void BuildConditionExpression_PathExists_QuotesPathLiteral()
    {
        // Real fixture scenario: an upstream runScript step emits a flag path, the
        // engine resolves {{prep.param.flagPath}} to "C:\\Temp\\flag.txt", and we
        // build a safe Test-Path call. -LiteralPath so wildcard chars in the value
        // don't trigger glob behaviour.
        var expr = WaitForConditionActivity.BuildConditionExpression(
            ParseConfig("{\"conditionType\":\"pathExists\",\"path\":\"C:\\\\Temp\\\\flag.txt\"}"));
        expr.Should().Be("Test-Path -LiteralPath 'C:\\Temp\\flag.txt'");
    }

    [Fact]
    public void BuildConditionExpression_PathExists_ApostropheInPath_Escaped()
    {
        // Defence-in-depth: even if the upstream output had an apostrophe in it,
        // PowerShellQuoter doubles it so the single-quoted literal stays intact.
        var expr = WaitForConditionActivity.BuildConditionExpression(
            ParseConfig("{\"conditionType\":\"pathExists\",\"path\":\"C:\\\\Users\\\\o'brian\\\\flag\"}"));
        expr.Should().Be("Test-Path -LiteralPath 'C:\\Users\\o''brian\\flag'");
    }

    [Fact]
    public void BuildConditionExpression_PathExists_MissingPath_Throws()
    {
        Action act = () => WaitForConditionActivity.BuildConditionExpression(
            ParseConfig("{\"conditionType\":\"pathExists\"}"));
        act.Should().Throw<InvalidOperationException>().WithMessage("*'path' is required*");
    }

    [Fact]
    public void BuildConditionExpression_ServiceRunning_QuotesServiceName()
    {
        var expr = WaitForConditionActivity.BuildConditionExpression(
            ParseConfig("{\"conditionType\":\"serviceRunning\",\"serviceName\":\"Spooler\"}"));
        expr.Should().Contain("Get-Service -Name 'Spooler'");
        expr.Should().Contain(".Status -eq 'Running'");
    }

    [Fact]
    public void BuildConditionExpression_ServiceRunning_MissingServiceName_Throws()
    {
        Action act = () => WaitForConditionActivity.BuildConditionExpression(
            ParseConfig("{\"conditionType\":\"serviceRunning\"}"));
        act.Should().Throw<InvalidOperationException>().WithMessage("*'serviceName' is required*");
    }

    [Fact]
    public void BuildConditionExpression_PortOpen_BuildsBoundedTcpClientProbe()
    {
        var expr = WaitForConditionActivity.BuildConditionExpression(
            ParseConfig("{\"conditionType\":\"portOpen\",\"host\":\"db.internal\",\"port\":5432}"));
        expr.Should().Contain("System.Net.Sockets.TcpClient");
        expr.Should().Contain("ConnectAsync('db.internal', 5432)");
        expr.Should().Contain(".Wait(1500)");
        expr.Should().Contain("$__c.Close()");
    }

    [Fact]
    public void BuildConditionExpression_PortOpen_AcceptsTemplatedPortAsNumericString()
    {
        // The resolver substitutes {{...}} textually inside the raw config JSON, so a templated
        // port always arrives quoted. Rejecting it would make `port` the one typed sub-mode
        // field that silently cannot be templated, contrary to what the class doc promises.
        var expr = WaitForConditionActivity.BuildConditionExpression(
            ParseConfig("{\"conditionType\":\"portOpen\",\"host\":\"db.internal\",\"port\":\"5432\"}"));
        expr.Should().Contain("ConnectAsync('db.internal', 5432)");
    }

    [Fact]
    public void BuildConditionExpression_PortOpen_NonNumericPortString_Throws()
    {
        // An unresolved template or a typo must still fail closed, not land in the PS script.
        Action act = () => WaitForConditionActivity.BuildConditionExpression(
            ParseConfig("{\"conditionType\":\"portOpen\",\"host\":\"db.internal\",\"port\":\"{{manual.probePort}}\"}"));
        act.Should().Throw<InvalidOperationException>().WithMessage("*'port'*required*");
    }

    [Fact]
    public void BuildConditionExpression_PortOpen_MissingHost_Throws()
    {
        Action act = () => WaitForConditionActivity.BuildConditionExpression(
            ParseConfig("{\"conditionType\":\"portOpen\",\"port\":443}"));
        act.Should().Throw<InvalidOperationException>().WithMessage("*'host' is required*");
    }

    [Fact]
    public void BuildConditionExpression_PortOpen_MissingPort_Throws()
    {
        Action act = () => WaitForConditionActivity.BuildConditionExpression(
            ParseConfig("{\"conditionType\":\"portOpen\",\"host\":\"db.internal\"}"));
        act.Should().Throw<InvalidOperationException>().WithMessage("*'port'*required*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    [InlineData(99999)]
    public void BuildConditionExpression_PortOpen_OutOfRange_Throws(int port)
    {
        Action act = () => WaitForConditionActivity.BuildConditionExpression(
            ParseConfig($"{{\"conditionType\":\"portOpen\",\"host\":\"x\",\"port\":{port}}}"));
        act.Should().Throw<InvalidOperationException>().WithMessage("*'port' must be 1..65535*");
    }

    [Fact]
    public void BuildConditionExpression_HttpOk_BuildsTryCatchAroundInvokeWebRequest()
    {
        // The try/catch is important: a connection refused / TLS error must surface as
        // $false (keep polling) rather than bubble up and crash the [bool] cast.
        var expr = WaitForConditionActivity.BuildConditionExpression(
            ParseConfig("{\"conditionType\":\"httpOk\",\"url\":\"https://api/health\"}"));
        expr.Should().Contain("Invoke-WebRequest -Uri 'https://api/health'");
        expr.Should().Contain("StatusCode -ge 200");
        expr.Should().Contain("StatusCode -lt 300");
        expr.Should().Contain("try {");
        expr.Should().Contain("catch {");
        expr.Should().Contain("$false");
        expr.Should().Contain("-MaximumRedirection 0");
    }

    [Theory]
    [InlineData("{\"conditionType\":\"portOpen\",\"host\":\"127.0.0.1\",\"port\":80}")]
    [InlineData("{\"conditionType\":\"httpOk\",\"url\":\"https://8.8.8.8/health\"}")]
    public async Task ExecuteAsync_NetworkTargetOutsideStaticAllowlist_FailsClosed(string json)
    {
        var result = await CreateActivity().ExecuteAsync(CreateContext(), ParseConfig(json), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorOutput.Should().Contain("explicitly allowed");
        _invocationCount.Should().Be(0);
    }

    [Fact]
    public async Task ExecuteAsync_HttpOkToAllowlistedLoopback_ReachesThePollLoop()
    {
        // The regression this suite missed: httpOk ran through NetworkGuard.ValidateUrl — the
        // restApi SSRF guard — before its own probe check. With RestApi:BlockPrivateNetworks
        // on (the production default, set in the fixture) that rejected the probe outright,
        // so WaitForCondition:AllowedHosts=["localhost"] never got a say and the operator was
        // told to edit a restart-required restApi key that governs something else entirely.
        var config = ParseConfig(
            "{\"conditionType\":\"httpOk\",\"url\":\"http://localhost:5000/healthz/live\",\"intervalSeconds\":1,\"timeoutSeconds\":2}");

        var result = await CreateActivity().ExecuteAsync(CreateContext(), config, CancellationToken.None);

        _invocationCount.Should().BeGreaterThan(0, "the probe must actually run, not fail validation");
        result.ErrorOutput.Should().NotContain("REST API");
        result.ErrorOutput.Should().NotContain("BlockPrivateNetworks");
    }

    [Fact]
    public async Task ExecuteAsync_PortOpenTimeout_NamesTargetAndExecutionPath()
    {
        // Every typed sub-mode collapses its failure modes into the same opaque
        // ###NODEPILOT_COND:False###, and "localhost" means the *remote* box on the WinRM path.
        // Without the target in the message, a probe pointed at the wrong port is
        // indistinguishable from a broken product.
        var config = ParseConfig(
            "{\"conditionType\":\"portOpen\",\"host\":\"localhost\",\"port\":5000,\"intervalSeconds\":1,\"timeoutSeconds\":2}");

        var result = await CreateActivity().ExecuteAsync(CreateContext(), config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorOutput.Should().Contain("probing localhost:5000");
        result.ErrorOutput.Should().Contain("host.example.net", "the probe ran over WinRM, not on the API host");
    }

    [Fact]
    public void BuildConditionExpression_HttpOk_WrapsTryCatchInScriptBlockCall()
    {
        // PS regression guard: try/catch is a STATEMENT, not an expression — embedding
        // it bare into `[bool](...)` is a parser error. The fix wraps in `& { ... }`,
        // turning the script-block call into an expression whose last-evaluated value
        // is the bool we want. This test pins that wrap so a refactor can't silently
        // re-introduce the broken `(try { ... } catch { ... })` form.
        var expr = WaitForConditionActivity.BuildConditionExpression(
            ParseConfig("{\"conditionType\":\"httpOk\",\"url\":\"https://x\"}"));
        expr.Should().Contain("& {",
            "try/catch must be invoked via the call operator so the outer [bool](...) cast sees an expression");
        expr.Should().NotMatchRegex(@"\(\s*try\s*\{",
            "the bare `(try { ... }` form is a PS parser error and must never reappear");
    }

    [Fact]
    public void BuildConditionExpression_AllTypedModes_ParseAsValidPowerShellExpressions()
    {
        // End-to-end syntax guard: build every typed sub-mode's expression, wrap it in
        // the same `[bool](...)` shell the activity uses at runtime, and ask the real
        // PS parser if the result is syntactically valid. This catches BOTH the httpOk
        // try/catch regression AND any future variant where someone embeds a statement
        // in an expression context. Pure parser check — no execution — so it runs fast
        // and doesn't need WinRM / a remote target.
        var configs = new[]
        {
            "{\"conditionType\":\"script\",\"script\":\"$true\"}",
            "{\"conditionType\":\"pathExists\",\"path\":\"C:\\\\flag\"}",
            "{\"conditionType\":\"serviceRunning\",\"serviceName\":\"Spooler\"}",
            "{\"conditionType\":\"portOpen\",\"host\":\"db\",\"port\":5432}",
            "{\"conditionType\":\"httpOk\",\"url\":\"https://api/h\"}",
        };

        foreach (var raw in configs)
        {
            var expr = WaitForConditionActivity.BuildConditionExpression(ParseConfig(raw));
            // Mirror the runtime wrap: outer wrapper casts to bool.
            var wrapped = $"[bool]({expr})";

            System.Management.Automation.Language.Token[] _;
            System.Management.Automation.Language.ParseError[] errors;
            System.Management.Automation.Language.Parser.ParseInput(wrapped, out _, out errors);

            errors.Should().BeEmpty(
                $"sub-mode `{raw}` produced expression `{expr}` which the PS parser rejected: " +
                string.Join("; ", errors.Select(e => e.Message)));
        }
    }

    [Fact]
    public void BuildConditionExpression_HttpOk_MissingUrl_Throws()
    {
        Action act = () => WaitForConditionActivity.BuildConditionExpression(
            ParseConfig("{\"conditionType\":\"httpOk\"}"));
        act.Should().Throw<InvalidOperationException>().WithMessage("*'url' is required*");
    }

    [Fact]
    public void BuildConditionExpression_UnknownConditionType_Throws()
    {
        // Typo guard — a `conditionType: "patHexists"` (one character off) shouldn't
        // silently fall back to script mode and then complain about a missing `script`.
        Action act = () => WaitForConditionActivity.BuildConditionExpression(
            ParseConfig("{\"conditionType\":\"bogusMode\",\"path\":\"x\"}"));
        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*unknown conditionType 'bogusMode'*");
    }

    [Fact]
    public async Task ExecuteAsync_PathExistsMode_RemotePollUsesTestPathScript()
    {
        // End-to-end smoke: the pathExists sub-mode flows through ExecuteAsync, gets
        // wrapped in the [bool] cast + marker emission, and emits Test-Path on the
        // remote session — proving the new mode is wired all the way through.
        _session
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback<string, int?, CancellationToken>((script, _, _) => { _invocationCount++; _capturedScripts.Add(script); })
            .ReturnsAsync(() => new RemoteExecutionResult { Success = true, Output = "###NODEPILOT_COND:True###" });

        var activity = CreateActivity();
        var config = ParseConfig("{\"conditionType\":\"pathExists\",\"path\":\"C:\\\\flag.txt\",\"intervalSeconds\":1,\"timeoutSeconds\":5}");

        var result = await activity.ExecuteAsync(CreateContext(), config, CancellationToken.None);

        result.Success.Should().BeTrue();
        _capturedScripts.Should().NotBeEmpty();
        _capturedScripts[0].Should().Contain("Test-Path -LiteralPath 'C:\\flag.txt'");
        _capturedScripts[0].Should().Contain("###NODEPILOT_COND:");
    }

    // ---- pathExists follows the path policy of the file activities (PathGuard).

    private static IConfiguration AllowedRootConfiguration(string root) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["FileSystemOperation:AllowedRoots:0"] = root })
        .Build();

    private WaitForConditionActivity CreateLocalActivity(List<string> usedEngines) => new(
        _sessionFactory.Object, _credentialStore.Object, _db,
        new PowerShellEngineFactory(
            new RecordingEngine("pwsh", usedEngines),
            new RecordingEngine("powershell", usedEngines),
            new RecordingEngine("runspace", usedEngines)),
        _configuration);

    private static StepExecutionContext LocalContext() => new() { WorkflowExecutionId = Guid.NewGuid(), StepId = "wait-step" };

    private static JsonElement PathExistsConfig(string path, int timeoutSeconds = 1) => ParseConfig(JsonSerializer.Serialize(new
    {
        conditionType = "pathExists", path, intervalSeconds = 1, timeoutSeconds,
    }));

    [Theory]
    [InlineData("\\\\attacker.example\\share\\flag.txt", "UNC path")]
    [InlineData("/\\attacker.example\\share\\flag.txt", "UNC path")]
    [InlineData("C:\\data\\..\\Windows\\flag.txt", "traversal")]
    [InlineData("C:\\data\\*.txt", "wildcard")]
    [InlineData("C:\\other\\flag.txt", "AllowedRoots")]
    public async Task ExecuteAsync_PathExistsOutsideTheFilePathPolicy_FailsBeforeAnyProbe(string path, string expectedError)
    {
        var activity = new WaitForConditionActivity(
            _sessionFactory.Object, _credentialStore.Object, _db, _engineFactory, AllowedRootConfiguration("C:\\data"));

        var result = await activity.ExecuteAsync(CreateContext(), PathExistsConfig(path), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorOutput.Should().Contain(expectedError);
        _sessionFactory.Verify(
            f => f.CreateSessionAsync(It.IsAny<ManagedMachine>(), It.IsAny<Credential?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_LocalPathExistsResolvedFromAnInput_IsRejectedBeforeTheCheckRuns()
    {
        // The path comes from {{manual.flagPath}}, e.g. a trigger payload. The resolved value
        // meets the same policy as a literal one, before the local engine runs Test-Path.
        var config = StepRunner.ResolveConfigForExecution(
            "waitForCondition",
            ParseConfig("""{"conditionType":"pathExists","path":"{{manual.flagPath}}","intervalSeconds":1,"timeoutSeconds":1}"""),
            new Dictionary<string, ActivityResult>(),
            new Dictionary<string, string>(),
            new Dictionary<string, string>(),
            new Dictionary<string, string> { ["flagPath"] = @"\\attacker.example\share\flag.txt" });
        config.GetProperty("path").GetString().Should().Be(@"\\attacker.example\share\flag.txt");
        var used = new List<string>();

        var result = await CreateLocalActivity(used).ExecuteAsync(LocalContext(), config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorOutput.Should().Contain("UNC path");
        used.Should().BeEmpty("Test-Path must not run for a rejected path");
    }

    [WindowsFact]
    public async Task ExecuteAsync_LocalPathExistsThroughALink_IsRejectedBeforeTheCheckRuns()
    {
        var stage = Path.Combine(Path.GetTempPath(), "nodepilot-wait-link-" + Guid.NewGuid().ToString("N"));
        var outside = Path.Combine(stage, "outside");
        var link = Path.Combine(stage, "link");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "flag.txt"), "ready", TestContext.Current.CancellationToken);
        try
        {
            try
            {
                Directory.CreateSymbolicLink(link, outside);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                return; // Windows host without the symlink-development privilege.
            }
            var used = new List<string>();

            var result = await CreateLocalActivity(used).ExecuteAsync(
                LocalContext(), PathExistsConfig(Path.Combine(link, "flag.txt")), CancellationToken.None);

            result.Success.Should().BeFalse();
            result.ErrorOutput.Should().Contain("reparse point");
            used.Should().BeEmpty("Test-Path must not follow the link");
        }
        finally
        {
            try { if (Directory.Exists(link)) Directory.Delete(link); } catch { }
            try { Directory.Delete(stage, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ExecuteAsync_RemotePathExists_ChecksThePathOnTheTargetBeforeTestPath()
    {
        // As for the file activities, the target re-checks roots and reparse points itself. The
        // check sits outside the condition's try/catch, so a rejection never reaches Test-Path.
        _session
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback<string, int?, CancellationToken>((script, _, _) => _capturedScripts.Add(script))
            .ReturnsAsync(() => new RemoteExecutionResult { Success = true, Output = "###NODEPILOT_COND:True###" });
        var activity = new WaitForConditionActivity(
            _sessionFactory.Object, _credentialStore.Object, _db, _engineFactory, AllowedRootConfiguration("C:\\data"));

        var result = await activity.ExecuteAsync(CreateContext(), PathExistsConfig("C:\\data\\flag.txt"), CancellationToken.None);

        result.Success.Should().BeTrue(result.ErrorOutput);
        var script = _capturedScripts.Should().ContainSingle().Subject;
        script.Should().Contain("$__npPath = 'C:\\data\\flag.txt'");
        script.Should().Contain("$__npEnforceAllowedRoots = $true");
        var guard = script.IndexOf("Assert-NodePilotAllowedPath -Candidate ($__npPath)", StringComparison.Ordinal);
        guard.Should().BeGreaterThan(0);
        guard.Should().BeLessThan(script.IndexOf("$__npResult = $null", StringComparison.Ordinal));
        guard.Should().BeLessThan(script.IndexOf("Test-Path -LiteralPath 'C:\\data\\flag.txt'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_LocalPathExistsOnAnExistingFile_Succeeds()
    {
        var stage = Path.Combine(Path.GetTempPath(), "nodepilot-wait-path-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        var flag = Path.Combine(stage, "flag.txt");
        await File.WriteAllTextAsync(flag, "ready", TestContext.Current.CancellationToken);
        try
        {
            var result = await CreateActivity().ExecuteAsync(LocalContext(), PathExistsConfig(flag, timeoutSeconds: 10), CancellationToken.None);

            result.Success.Should().BeTrue(result.ErrorOutput);
            result.OutputParameters["lastResult"].Should().Be("true");
        }
        finally
        {
            try { Directory.Delete(stage, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ExecuteAsync_LocalPathExistsOnAMissingFile_TimesOutWithoutAnError()
    {
        var missing = Path.Combine(Path.GetTempPath(), "nodepilot-wait-missing-" + Guid.NewGuid().ToString("N"), "flag.txt");

        var result = await CreateActivity().ExecuteAsync(LocalContext(), PathExistsConfig(missing), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorOutput.Should().StartWith("Timeout after 1s").And.NotContain("Last error");
        result.OutputParameters["lastResult"].Should().Be("false");
    }
}
