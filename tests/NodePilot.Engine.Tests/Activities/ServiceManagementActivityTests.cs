using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NodePilot.Core.Interfaces;
using NodePilot.Core.Models;
using NodePilot.Engine.Activities;
using NodePilot.Engine.PowerShell;
using NodePilot.Engine.Tests.Helpers;
using Xunit;

namespace NodePilot.Engine.Tests.Activities;

/// <summary>
/// Tests for ServiceManagementActivity error cases and edge cases.
/// Happy-path script generation (start/stop/restart/status) is covered in BuildScriptTests.
/// </summary>
public sealed class ServiceManagementActivityTests : IDisposable
{
    private readonly Data.NodePilotDbContext _db;
    private readonly Mock<ICredentialStore> _credentialStore;
    private readonly Mock<IRemoteSessionFactory> _sessionFactory;
    private readonly PowerShellEngineFactory _engineFactory = new(NullLoggerFactory.Instance);
    private readonly Guid _machineId = Guid.NewGuid();
    private readonly Guid _credentialId = Guid.NewGuid();
    private string? _capturedScript;

    public ServiceManagementActivityTests()
    {
        _db = TestDbContext.Create();
        _credentialStore = new Mock<ICredentialStore>();

        var mockSession = new Mock<IRemoteSession>();
        mockSession
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback<string, int?, CancellationToken>((script, _, _) => _capturedScript = script)
            .ReturnsAsync(new RemoteExecutionResult { Success = true, Output = "Running" });
        mockSession.Setup(s => s.DisposeAsync()).Returns(ValueTask.CompletedTask);

        _sessionFactory = new Mock<IRemoteSessionFactory>();
        _sessionFactory
            .Setup(f => f.CreateSessionAsync(It.IsAny<ManagedMachine>(), It.IsAny<Credential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockSession.Object);

        _db.Credentials.Add(new Credential { Id = _credentialId, Name = "C", Username = "u", EncryptedPassword = new byte[] { 1 } });
        _db.ManagedMachines.Add(new ManagedMachine
        {
            Id = _machineId, Name = "S", Hostname = "host.local",
            WinRmPort = 5985, DefaultCredentialId = _credentialId, IsReachable = true
        });
        _db.SaveChanges();

        _credentialStore
            .Setup(cs => cs.GetAsync(_credentialId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Credential { Id = _credentialId, Name = "C", Username = "u", EncryptedPassword = new byte[] { 1 } });
    }

    public void Dispose() => _db.Dispose();

    private ServiceManagementActivity CreateActivity()
        => new(_sessionFactory.Object, _credentialStore.Object, _db, _engineFactory,
               new ConfigurationBuilder().Build());

    private StepExecutionContext Ctx()
        => new() { WorkflowExecutionId = Guid.NewGuid(), StepId = "step-1", TargetMachineId = _machineId, CredentialId = _credentialId };

    private static JsonElement Cfg(string json) => JsonDocument.Parse(json).RootElement;

    // ---- Error cases ----

    [Fact]
    public async Task MissingServiceName_Throws()
    {
        var activity = CreateActivity();
        Func<Task> act = () => activity.ExecuteAsync(Ctx(),
            Cfg("{\"action\": \"start\"}"),
            CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*serviceName*");
    }

    [Fact]
    public async Task EmptyServiceName_Throws()
    {
        var activity = CreateActivity();
        Func<Task> act = () => activity.ExecuteAsync(Ctx(),
            Cfg("{\"serviceName\": \"\", \"action\": \"start\"}"),
            CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task UnknownAction_Throws()
    {
        var activity = CreateActivity();
        Func<Task> act = () => activity.ExecuteAsync(Ctx(),
            Cfg("{\"serviceName\": \"Spooler\", \"action\": \"kill\"}"),
            CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*kill*");
    }

    // ---- Default action behavior ----

    [Fact]
    public async Task NoActionField_DefaultsToStatus()
    {
        var activity = CreateActivity();
        _capturedScript = null;
        await activity.ExecuteAsync(Ctx(),
            Cfg("{\"serviceName\": \"Spooler\"}"),
            CancellationToken.None);
        _capturedScript.Should().Contain("Get-Service");
    }

    [Fact]
    public async Task NoActionField_StillPostProcessesAndExposesOutputParameters()
    {
        // Regression: BuildScript defaults action to "status", PostProcess must do the same.
        // If it doesn't, downstream edges checking {{x.param.status}} get "" and == fails.
        var activity = CreateActivity();
        var jsonOutput = "{\"Name\": \"Spooler\", \"Status\": \"Running\", \"StartType\": \"Automatic\"}";

        var mockSession = new Mock<IRemoteSession>();
        mockSession
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteExecutionResult { Success = true, Output = jsonOutput });
        mockSession.Setup(s => s.DisposeAsync()).Returns(ValueTask.CompletedTask);

        _sessionFactory
            .Setup(f => f.CreateSessionAsync(It.IsAny<ManagedMachine>(), It.IsAny<Credential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockSession.Object);

        var result = await activity.ExecuteAsync(Ctx(),
            Cfg("{\"serviceName\": \"Spooler\"}"),  // no action field
            CancellationToken.None);

        result.OutputParameters["status"].Should().Be("Running");
        result.OutputParameters["name"].Should().Be("Spooler");
    }

    // ---- Security: apostrophe injection defense ----

    [Fact]
    public async Task ServiceNameWithApostrophe_IsEscapedInScript()
    {
        var activity = CreateActivity();
        _capturedScript = null;
        await activity.ExecuteAsync(Ctx(),
            Cfg("{\"serviceName\": \"O'Brian Service\", \"action\": \"status\"}"),
            CancellationToken.None);
        _capturedScript.Should().Contain("'O''Brian Service'");
        _capturedScript.Should().NotContain("O'Brian Service'");
    }

    // ---- Security: sc.exe native-argument injection defense ----

    [Theory]
    [InlineData("setStartType", "Agent\" start= auto binPath= \"C:\\evil.exe")]
    [InlineData("delete", "Agent\" obj= \"LocalSystem")]
    [InlineData("start", "a/b")]
    [InlineData("start", "a\\b")]
    [InlineData("start", "Agent\nStop-Computer")]
    public async Task ServiceNameOutsideWindowsRules_IsRejectedBeforeAnyScriptRuns(string action, string serviceName)
    {
        var config = JsonSerializer.SerializeToElement(new
        {
            action, serviceName, startupType = "AutomaticDelayedStart",
        });
        _capturedScript = null;

        Func<Task> act = () => CreateActivity().ExecuteAsync(Ctx(), config, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not a valid Windows service name*");
        _capturedScript.Should().BeNull("nothing may reach the target when the name is rejected");
    }

    [Theory]
    [InlineData("start", "Spool*")]
    [InlineData("stop", "*")]
    [InlineData("restart", "Spoole?")]
    [InlineData("delete", "Spool[e]r")]
    [InlineData("setStartType", "SQL*")]
    [InlineData("create", "New]Service")]
    public async Task WildcardInServiceName_ForAStateChange_IsRejectedBeforeAnyScriptRuns(string action, string serviceName)
    {
        var config = JsonSerializer.SerializeToElement(new
        {
            action, serviceName, startupType = "Manual", binaryPath = "C:\\svc.exe",
        });
        _capturedScript = null;

        Func<Task> act = () => CreateActivity().ExecuteAsync(Ctx(), config, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*exactly one service*");
        _capturedScript.Should().BeNull("a wildcard would let the cmdlet act on every matching service");
    }

    [Fact]
    public async Task WildcardInServiceName_ForStatus_IsStillAllowed()
    {
        var config = JsonSerializer.SerializeToElement(new { action = "status", serviceName = "SQL*" });

        await CreateActivity().ExecuteAsync(Ctx(), config, CancellationToken.None);

        _capturedScript.Should().Contain("Get-Service -Name 'SQL*'");
    }

    [Fact]
    public async Task ServiceNameLongerThan256Characters_IsRejected()
    {
        var config = JsonSerializer.SerializeToElement(new { action = "status", serviceName = new string('a', 257) });

        Func<Task> act = () => CreateActivity().ExecuteAsync(Ctx(), config, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not a valid Windows service name*");
    }

    [Fact]
    public async Task ServiceNameWithSpacesAndDollar_IsAccepted()
    {
        // Real service names such as "Bonjour Service" or "MSSQL$SQLEXPRESS" stay valid.
        var config = JsonSerializer.SerializeToElement(new { action = "delete", serviceName = "MSSQL$SQL EXPRESS" });

        await CreateActivity().ExecuteAsync(Ctx(), config, CancellationToken.None);

        _capturedScript.Should().Contain("sc.exe delete 'MSSQL$SQL EXPRESS'");
    }

    // ---- sc.exe failures must fail the step ----

    [Theory]
    [InlineData("delete")]
    [InlineData("create")]
    [InlineData("setStartType")]
    public async Task ScOperation_GeneratesParsablePowerShell(string action)
    {
        var config = JsonSerializer.SerializeToElement(new
        {
            action, serviceName = "Agent", binaryPath = @"C:\svc\agent.exe",
            startupType = "AutomaticDelayedStart",
        });
        await CreateActivity().ExecuteAsync(Ctx(), config, CancellationToken.None);
        _capturedScript.Should().NotBeNullOrWhiteSpace();
        var ast = System.Management.Automation.Language.Parser.ParseInput(_capturedScript!, out _, out var errors);
        errors.Should().BeEmpty("the generated script must parse before any service operation runs");
        var guardThrow = ast.Find(node => node is System.Management.Automation.Language.ThrowStatementAst, true);
        guardThrow.Should().NotBeNull();
        // Execute only the error expression captured at the remote-session boundary.
        // No service command is invoked. Parsing alone would not prove that the
        // diagnostic retains the native exit code and captured output at runtime.
        using var shell = System.Management.Automation.PowerShell.Create();
        shell.AddScript("$LASTEXITCODE = 5; $__npSc = @('Access denied'); " + guardThrow!.Extent.Text);
        Action runGuard = () => shell.Invoke();
        runGuard.Should().Throw<System.Management.Automation.RuntimeException>()
            .WithMessage("*exit code 5: Access denied");
    }

    [Fact]
    public async Task Delete_GuardsScExeExitCode()
    {
        // sc.exe reports failures on stdout and leaves the error stream empty, so without an
        // explicit exit-code check the step's !HadErrors verdict stays true and a refused delete
        // reports success while the On-Success edge fires.
        var activity = CreateActivity();
        _capturedScript = null;
        await activity.ExecuteAsync(Ctx(),
            Cfg("{\"serviceName\": \"Spooler\", \"action\": \"delete\"}"),
            CancellationToken.None);

        _capturedScript.Should().Contain("sc.exe delete");
        _capturedScript.Should().Contain("$LASTEXITCODE -ne 0");
        _capturedScript.Should().Contain("throw");
    }

    [Fact]
    public async Task SetStartType_DelayedAuto_GuardsScExeExitCodeAndDoesNotSwallowOutput()
    {
        var activity = CreateActivity();
        _capturedScript = null;
        await activity.ExecuteAsync(Ctx(),
            Cfg("{\"serviceName\": \"Spooler\", \"action\": \"setStartType\", \"startupType\": \"AutomaticDelayedStart\"}"),
            CancellationToken.None);

        _capturedScript.Should().Contain("start= delayed-auto");
        _capturedScript.Should().Contain("$LASTEXITCODE -ne 0");
        _capturedScript.Should().NotContain("| Out-Null",
            "swallowing the output hid sc.exe's own error text as well as its exit code");
    }

    [Fact]
    public async Task Create_DelayedAuto_GuardsScExeExitCode()
    {
        var activity = CreateActivity();
        _capturedScript = null;
        await activity.ExecuteAsync(Ctx(),
            Cfg("{\"serviceName\": \"Agent\", \"action\": \"create\", \"binaryPath\": \"C:\\\\svc\\\\a.exe\", \"startupType\": \"AutomaticDelayedStart\"}"),
            CancellationToken.None);

        _capturedScript.Should().Contain("New-Service");
        _capturedScript.Should().Contain("start= delayed-auto");
        _capturedScript.Should().Contain("$LASTEXITCODE -ne 0");
    }

    // ---- PostProcess: status action OutputParameters ----

    [Fact]
    public async Task ExecuteStatus_ReturnsOutputParameters_WithStateNameStartType()
    {
        var activity = CreateActivity();
        var jsonOutput = "{\"Name\": \"Spooler\", \"Status\": \"Running\", \"StartType\": \"Automatic\"}";

        var mockSession = new Mock<IRemoteSession>();
        mockSession
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteExecutionResult { Success = true, Output = jsonOutput });
        mockSession.Setup(s => s.DisposeAsync()).Returns(ValueTask.CompletedTask);

        _sessionFactory
            .Setup(f => f.CreateSessionAsync(It.IsAny<ManagedMachine>(), It.IsAny<Credential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockSession.Object);

        var result = await activity.ExecuteAsync(Ctx(),
            Cfg("{\"serviceName\": \"Spooler\", \"action\": \"status\"}"),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.OutputParameters["status"].Should().Be("Running");
        result.OutputParameters["name"].Should().Be("Spooler");
        result.OutputParameters["startType"].Should().Be("Automatic");
    }

    [Fact]
    public async Task ExecuteStatus_StoppedService_ParsesState()
    {
        var activity = CreateActivity();
        var jsonOutput = "{\"Name\": \"Spooler\", \"Status\": \"Stopped\", \"StartType\": \"Manual\"}";

        var mockSession = new Mock<IRemoteSession>();
        mockSession
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteExecutionResult { Success = true, Output = jsonOutput });
        mockSession.Setup(s => s.DisposeAsync()).Returns(ValueTask.CompletedTask);

        _sessionFactory
            .Setup(f => f.CreateSessionAsync(It.IsAny<ManagedMachine>(), It.IsAny<Credential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockSession.Object);

        var result = await activity.ExecuteAsync(Ctx(),
            Cfg("{\"serviceName\": \"Spooler\", \"action\": \"status\"}"),
            CancellationToken.None);

        result.OutputParameters["status"].Should().Be("Stopped");
    }

    [Fact]
    public async Task ExecuteStatus_InvalidJson_ReturnsRawResultWithoutOutputParameters()
    {
        var activity = CreateActivity();
        var invalidOutput = "Status   Name\n------   ----\nRunning  Spooler";  // plain text, not JSON

        var mockSession = new Mock<IRemoteSession>();
        mockSession
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteExecutionResult { Success = true, Output = invalidOutput });
        mockSession.Setup(s => s.DisposeAsync()).Returns(ValueTask.CompletedTask);

        _sessionFactory
            .Setup(f => f.CreateSessionAsync(It.IsAny<ManagedMachine>(), It.IsAny<Credential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockSession.Object);

        var result = await activity.ExecuteAsync(Ctx(),
            Cfg("{\"serviceName\": \"Spooler\", \"action\": \"status\"}"),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Output.Should().Be(invalidOutput);
        result.OutputParameters.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteStatus_EmptyOutput_ReturnsRawResultWithoutOutputParameters()
    {
        var activity = CreateActivity();

        var mockSession = new Mock<IRemoteSession>();
        mockSession
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteExecutionResult { Success = false, Output = "" });
        mockSession.Setup(s => s.DisposeAsync()).Returns(ValueTask.CompletedTask);

        _sessionFactory
            .Setup(f => f.CreateSessionAsync(It.IsAny<ManagedMachine>(), It.IsAny<Credential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockSession.Object);

        var result = await activity.ExecuteAsync(Ctx(),
            Cfg("{\"serviceName\": \"Spooler\", \"action\": \"status\"}"),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.OutputParameters.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteStart_DoesNotPostProcess()
    {
        var activity = CreateActivity();
        var output = "Some output";

        var mockSession = new Mock<IRemoteSession>();
        mockSession
            .Setup(s => s.ExecuteScriptAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteExecutionResult { Success = true, Output = output });
        mockSession.Setup(s => s.DisposeAsync()).Returns(ValueTask.CompletedTask);

        _sessionFactory
            .Setup(f => f.CreateSessionAsync(It.IsAny<ManagedMachine>(), It.IsAny<Credential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockSession.Object);

        var result = await activity.ExecuteAsync(Ctx(),
            Cfg("{\"serviceName\": \"Spooler\", \"action\": \"start\"}"),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Output.Should().Be(output);
        result.OutputParameters.Should().BeEmpty();
    }
}
