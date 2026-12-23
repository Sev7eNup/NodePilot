using System.Text.Json;
using FluentAssertions;
using NodePilot.Switcher.Configuration;
using NodePilot.Switcher.Services;
using Xunit;

namespace NodePilot.Switcher.Tests;

public sealed class NodePilotWorkflowReconcilerTests
{
    [Fact]
    public async Task Reconcile_StartupNeverReady_StopsAtSharedDeadlineWithoutMutation()
    {
        var runner = new StartupRunner(initialFailures: int.MaxValue);
        var action = () => new NodePilotWorkflowReconciler(runner, new RecordingLogger())
            .ReconcileAsync(Configuration() with { CommandTimeoutSeconds = 1 }, ["Allowed"], null,
                TestContext.Current.CancellationToken);

        await action.Should().ThrowAsync<TimeoutException>().WithMessage("*did not become available*");
        runner.Calls.Should().OnlyContain(call => call == "list");
    }

    [Fact]
    public async Task Reconcile_StartupUnavailable_RetriesOnlyInitialReadBeforeMutating()
    {
        var runner = new StartupRunner(initialFailures: 2);
        await new NodePilotWorkflowReconciler(runner, new RecordingLogger())
            .ReconcileAsync(Configuration(), ["Allowed"], null, TestContext.Current.CancellationToken);

        runner.Calls.Should().Equal("list", "list", "list", "graph", "enable", "list");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Reconcile_PermanentInitialFailure_DoesNotRetryOrMutate(int exitCode)
    {
        var runner = new StartupRunner(initialFailures: 1, initialExitCode: exitCode);
        var action = () => new NodePilotWorkflowReconciler(runner, new RecordingLogger())
            .ReconcileAsync(Configuration(), ["Allowed"], null, TestContext.Current.CancellationToken);

        await action.Should().ThrowAsync<InvalidOperationException>();
        runner.Calls.Count(call => call == "list").Should().Be(1);
        runner.Calls.Should().NotContain("enable");
    }

    [Theory]
    [InlineData("enable")]
    [InlineData("verification")]
    public async Task Reconcile_UnavailableAfterInitialRead_DoesNotReplay(string failedStage)
    {
        var runner = new StartupRunner(failedStage: failedStage);
        var action = () => new NodePilotWorkflowReconciler(runner, new RecordingLogger())
            .ReconcileAsync(Configuration(), ["Allowed"], null, TestContext.Current.CancellationToken);

        await action.Should().ThrowAsync<InvalidOperationException>();
        runner.Calls.Count(call => call == "enable").Should().Be(1);
        runner.Calls.Count(call => call == "list").Should().Be(failedStage == "verification" ? 2 : 1);
    }

    private sealed class StartupRunner(int initialFailures = 0, int initialExitCode = 5, string? failedStage = null) : ICommandRunner
    {
        private readonly Guid _workflowId = Guid.NewGuid();
        private bool _enabled;
        public List<string> Calls { get; } = [];

        public Task<CommandResult> RunAsync(string executable, IReadOnlyList<string> arguments,
            TimeSpan timeout, CancellationToken cancellationToken, string? standardInput = null,
            IReadOnlyDictionary<string, string>? environment = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var operation = arguments[1];
            Calls.Add(operation);
            if (operation == "list")
            {
                if (initialFailures-- > 0)
                    return Task.FromResult(new CommandResult(initialExitCode, "", "API starting"));
                if (_enabled && failedStage == "verification")
                    return Task.FromResult(new CommandResult(5, "", "API unavailable"));
                return Task.FromResult(new CommandResult(0,
                    JsonSerializer.Serialize(new[] { new NodePilotWorkflow(_workflowId, "Allowed", _enabled) }), ""));
            }
            if (operation == "graph")
                return Task.FromResult(new CommandResult(0,
                    JsonSerializer.Serialize(new { nodes = new[] { new { workflowId = _workflowId, runningCount = 0 } } }), ""));
            if (operation == "enable")
            {
                if (failedStage == "enable") return Task.FromResult(new CommandResult(5, "", "API unavailable"));
                _enabled = true;
                return Task.FromResult(new CommandResult(0, "", ""));
            }
            return Task.FromResult(new CommandResult(1, "", "Authentication unavailable"));
        }
    }

    [Fact]
    public async Task Reconcile_DisablesAndCancelsUnlistedAndPermanentlyEnablesAllowed()
    {
        var allowedId = Guid.NewGuid();
        var unlistedId = Guid.NewGuid();
        var runner = new StatefulNodePilotRunner([
            new NodePilotWorkflow(allowedId, "Allowed", false),
            new NodePilotWorkflow(unlistedId, "Old", true),
        ], [unlistedId]);
        var reconciler = new NodePilotWorkflowReconciler(runner, new RecordingLogger());

        await reconciler.ReconcileAsync(Configuration(), ["Allowed"], null, CancellationToken.None);

        runner.Operations.Should().ContainInOrder(
            $"disable:{unlistedId}",
            $"cancel-all:{unlistedId}",
            $"enable:{allowedId}");
        runner.Workflows.Single(workflow => workflow.Id == allowedId).IsEnabled.Should().BeTrue();
        runner.Workflows.Single(workflow => workflow.Id == unlistedId).IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task Reconcile_DoesNotCancelInactiveUnlistedWorkflows()
    {
        var allowedId = Guid.NewGuid();
        var inactive = Enumerable.Range(0, 50)
            .Select(index => new NodePilotWorkflow(Guid.NewGuid(), $"Inactive {index}", false))
            .ToArray();
        var runner = new StatefulNodePilotRunner([
            new NodePilotWorkflow(allowedId, "Allowed", true),
            .. inactive,
        ]);

        await new NodePilotWorkflowReconciler(runner, new RecordingLogger())
            .ReconcileAsync(Configuration(), [allowedId.ToString()], null, CancellationToken.None);

        runner.Operations.Should().NotContain(operation => operation.StartsWith("cancel-all:"));
        runner.Operations.Should().Contain("operations:graph");
    }

    [Theory]
    [InlineData(500)]
    [InlineData(750)]
    public async Task Reconcile_WorkflowListAtItsLimit_ReconcilesEveryWorkflow(int count)
    {
        var workflows = Enumerable.Range(0, count)
            .Select(index => new NodePilotWorkflow(Guid.NewGuid(), $"Workflow {index}", index % 2 == 0))
            .ToArray();
        // Both are at the end, where the list of 750 is already cut off.
        var allowed = workflows[^1];
        var running = workflows[^3];
        var runner = new StatefulNodePilotRunner(workflows, [running.Id]);

        await new NodePilotWorkflowReconciler(runner, new RecordingLogger())
            .ReconcileAsync(Configuration(), [allowed.Name], null, TestContext.Current.CancellationToken);

        runner.Workflows.Where(workflow => workflow.IsEnabled).Should().ContainSingle()
            .Which.Id.Should().Be(allowed.Id);
        runner.ActiveWorkflowIds.Should().BeEmpty();
        runner.Operations.Should().Contain($"cancel-all:{running.Id}");
    }

    [Fact]
    public async Task Reconcile_NameIsAmbiguousBeyondTheListLimit_StopsBeforeMutation()
    {
        var workflows = Enumerable.Range(0, 600)
            .Select(index => new NodePilotWorkflow(Guid.NewGuid(), index is 0 or 599 ? "Twice" : $"Workflow {index}", true))
            .ToArray();
        var runner = new StatefulNodePilotRunner(workflows);

        var action = () => new NodePilotWorkflowReconciler(runner, new RecordingLogger())
            .ReconcileAsync(Configuration(), ["Twice"], null, TestContext.Current.CancellationToken);

        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("*ambiguous*");
        runner.Operations.Should().OnlyContain(operation => operation == "operations:graph");
    }

    [Fact]
    public async Task Reconcile_RejectsUnknownAllowlistEntryBeforeMutation()
    {
        var runner = new StatefulNodePilotRunner([
            new NodePilotWorkflow(Guid.NewGuid(), "Known", true),
        ]);

        var action = () => new NodePilotWorkflowReconciler(runner, new RecordingLogger())
            .ReconcileAsync(Configuration(), ["Missing"], null, CancellationToken.None);

        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not found*");
        runner.Operations.Should().BeEmpty();
    }

    [Fact]
    public void ResolveAllowList_RejectsAmbiguousNamesAndAcceptsGuid()
    {
        var first = new NodePilotWorkflow(Guid.NewGuid(), "Duplicate", false);
        var second = new NodePilotWorkflow(Guid.NewGuid(), "Duplicate", false);

        var byName = () => NodePilotWorkflowReconciler.ResolveAllowList([first, second], ["Duplicate"], "workflow");
        byName.Should().Throw<InvalidOperationException>().WithMessage("*ambiguous*");

        NodePilotWorkflowReconciler.ResolveAllowList([first, second], [first.Id.ToString()], "workflow")
            .Should().ContainSingle().Which.Id.Should().Be(first.Id);
    }

    [Fact]
    public async Task Reconcile_ExpiredSessionReauthenticatesAndRetriesTheInterruptedCommand()
    {
        var allowedId = Guid.NewGuid();
        var runner = new ExpiredSessionNodePilotRunner([
            new NodePilotWorkflow(allowedId, "Allowed", true),
        ]);
        var prompt = new RecordingCredentialPrompt(new NodePilotCredentials("switcher-admin", "correct horse"));
        var reconciler = new NodePilotWorkflowReconciler(runner, new RecordingLogger(), prompt);

        await reconciler.ReconcileAsync(Configuration(), [allowedId.ToString()], null, CancellationToken.None);

        runner.WindowsLoginAttempts.Should().Be(1,
            "Windows sign-in is tried once before the password prompt");
        prompt.RequestCount.Should().Be(1);
        runner.LoginAttempts.Should().Be(1);
        runner.LoginUsername.Should().Be("switcher-admin");
        runner.LoginPassword.Should().Be("correct horse");
        runner.LoginArguments.Should().NotContain("correct horse",
            "the password must only be passed through standard input");
        runner.WorkflowListAttempts.Should().BeGreaterThan(1,
            "the command interrupted by the expired session must be retried after login");
    }

    [Fact]
    public async Task Reconcile_ExpiredSessionSignsInWithWindowsIdentityWithoutPrompting()
    {
        var allowedId = Guid.NewGuid();
        var runner = new ExpiredSessionNodePilotRunner([
            new NodePilotWorkflow(allowedId, "Allowed", true),
        ], windowsSignInSucceeds: true);
        var prompt = new RecordingCredentialPrompt(new NodePilotCredentials("switcher-admin", "correct horse"));

        await new NodePilotWorkflowReconciler(runner, new RecordingLogger(), prompt)
            .ReconcileAsync(Configuration(), [allowedId.ToString()], null, CancellationToken.None);

        runner.WindowsLoginAttempts.Should().Be(1);
        runner.WindowsLoginArguments.Should().ContainInOrder("auth", "login", "--windows");
        runner.WindowsLoginArguments.Should().ContainInOrder("--profile", "switcher");
        prompt.RequestCount.Should().Be(0, "Kerberos already produced a session");
        runner.LoginAttempts.Should().Be(0);
        runner.WorkflowListAttempts.Should().BeGreaterThan(1,
            "the command interrupted by the expired session must be retried after login");
    }

    [Fact]
    public async Task Reconcile_WithoutCredentialPromptStillSignsInWithWindowsIdentity()
    {
        var allowedId = Guid.NewGuid();
        var runner = new ExpiredSessionNodePilotRunner([
            new NodePilotWorkflow(allowedId, "Allowed", true),
        ], windowsSignInSucceeds: true);

        await new NodePilotWorkflowReconciler(runner, new RecordingLogger())
            .ReconcileAsync(Configuration(), [allowedId.ToString()], null, CancellationToken.None);

        runner.WindowsLoginAttempts.Should().Be(1);
        runner.WorkflowListAttempts.Should().BeGreaterThan(1);
    }

    [Fact]
    public async Task Reconcile_WithoutCredentialPromptAndWithoutWindowsSignInFails()
    {
        var runner = new ExpiredSessionNodePilotRunner([
            new NodePilotWorkflow(Guid.NewGuid(), "Allowed", true),
        ]);

        var action = () => new NodePilotWorkflowReconciler(runner, new RecordingLogger())
            .ReconcileAsync(Configuration(), ["Allowed"], null, CancellationToken.None);

        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("*exit code 3*");
        runner.WindowsLoginAttempts.Should().Be(1);
    }

    [Fact]
    public async Task Reconcile_InvalidCredentialsPromptsAgainAndThenContinues()
    {
        var allowedId = Guid.NewGuid();
        var runner = new ExpiredSessionNodePilotRunner([
            new NodePilotWorkflow(allowedId, "Allowed", true),
        ], rejectedLoginAttempts: 1);
        var prompt = new RecordingCredentialPrompt(
            new NodePilotCredentials("switcher-admin", "wrong"),
            new NodePilotCredentials("switcher-admin", "correct"));

        await new NodePilotWorkflowReconciler(runner, new RecordingLogger(), prompt)
            .ReconcileAsync(Configuration(), [allowedId.ToString()], null, CancellationToken.None);

        prompt.RequestCount.Should().Be(2);
        prompt.PreviousErrors[1].Should().Contain("ungültige Credentials");
        runner.LoginAttempts.Should().Be(2);
        runner.LoginPassword.Should().Be("correct");
    }

    [Fact]
    public async Task Reconcile_CancelledSignInStopsWithClearFailure()
    {
        var allowedId = Guid.NewGuid();
        var runner = new ExpiredSessionNodePilotRunner([
            new NodePilotWorkflow(allowedId, "Allowed", true),
        ]);
        var prompt = new RecordingCredentialPrompt((NodePilotCredentials?)null);

        var action = () => new NodePilotWorkflowReconciler(runner, new RecordingLogger(), prompt)
            .ReconcileAsync(Configuration(), [allowedId.ToString()], null, CancellationToken.None);

        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("*cancelled*");
        runner.LoginAttempts.Should().Be(0);
    }

    private static NodePilotWorkloadConfiguration Configuration() =>
        new(@"\\server\share\nodepilot.txt", "np.exe", "switcher");

    [Fact]
    public async Task Reconcile_WithMachineKeyFile_PassesItToTheCliAndNeverSignsIn()
    {
        var keyFile = Path.Combine(Path.GetTempPath(), $"switcher-{Guid.NewGuid():N}.key");
        await File.WriteAllTextAsync(keyFile, "x", TestContext.Current.CancellationToken);
        try
        {
            var runner = new KeyModeRunner(exitCode: 0);
            var configuration = Configuration() with { SwitcherKeyPath = keyFile };

            await new NodePilotWorkflowReconciler(runner, new RecordingLogger())
                .ReconcileAsync(configuration, ["Allowed"], null, CancellationToken.None);

            runner.Environments.Should().OnlyContain(environment =>
                environment != null && environment[NodePilotWorkflowReconciler.SwitcherKeyFileVariable] == keyFile);
        }
        finally { File.Delete(keyFile); }
    }

    [Fact]
    public async Task Reconcile_WithMachineKeyFileAndRejectedKey_FailsWithoutFallbackSignIn()
    {
        var keyFile = Path.Combine(Path.GetTempPath(), $"switcher-{Guid.NewGuid():N}.key");
        await File.WriteAllTextAsync(keyFile, "x", TestContext.Current.CancellationToken);
        try
        {
            var runner = new KeyModeRunner(exitCode: 3);
            var configuration = Configuration() with { SwitcherKeyPath = keyFile };

            var action = () => new NodePilotWorkflowReconciler(runner, new RecordingLogger())
                .ReconcileAsync(configuration, ["Allowed"], null, CancellationToken.None);

            await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Switcher key*");
            runner.Arguments.Should().NotContain(arguments => arguments.Contains("login"));
        }
        finally { File.Delete(keyFile); }
    }

    [Theory]
    [InlineData("https://192.0.2.7")]
    [InlineData("http://localhost:5000")]    public void ResolveSwitcherKeyFile_RemoteServer_IgnoresTheKey(string serverUrl)
    {
        var keyFile = Path.Combine(Path.GetTempPath(), $"switcher-{Guid.NewGuid():N}.key");
        File.WriteAllText(keyFile, "x");
        try
        {
            var configuration = Configuration() with { ServerUrl = serverUrl, SwitcherKeyPath = keyFile };

            NodePilotWorkflowReconciler.ResolveSwitcherKeyFile(configuration).Should().BeNull();
        }
        finally { File.Delete(keyFile); }
    }

    [Fact]
    public void ResolveSwitcherKeyFile_MissingFile_ReturnsNull()
    {
        var configuration = Configuration() with
        {
            SwitcherKeyPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.key"),
        };

        NodePilotWorkflowReconciler.ResolveSwitcherKeyFile(configuration).Should().BeNull();
    }

    private sealed class KeyModeRunner(int exitCode) : ICommandRunner
    {
        public List<IReadOnlyDictionary<string, string>?> Environments { get; } = [];
        public List<IReadOnlyList<string>> Arguments { get; } = [];

        public Task<CommandResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken,
            string? standardInput = null,
            IReadOnlyDictionary<string, string>? environment = null)
        {
            Environments.Add(environment);
            Arguments.Add(arguments);
            if (exitCode != 0)
                return Task.FromResult(new CommandResult(exitCode, string.Empty, "rejected"));

            if (arguments[0] == "operations")
                return Task.FromResult(new CommandResult(
                    0, JsonSerializer.Serialize(new { nodes = new[] { new { workflowId = _workflow.Id, runningCount = 0 } } }), string.Empty));
            return Task.FromResult(new CommandResult(0, JsonSerializer.Serialize(new[] { _workflow }), string.Empty));
        }

        private readonly NodePilotWorkflow _workflow = new(Guid.NewGuid(), "Allowed", true);
    }

    private sealed class StatefulNodePilotRunner : ICommandRunner
    {
        public StatefulNodePilotRunner(
            IEnumerable<NodePilotWorkflow> workflows,
            IEnumerable<Guid>? activeWorkflowIds = null)
        {
            Workflows = workflows.ToList();
            ActiveWorkflowIds = activeWorkflowIds?.ToHashSet() ?? [];
        }
        public List<NodePilotWorkflow> Workflows { get; }
        public HashSet<Guid> ActiveWorkflowIds { get; }
        public List<string> Operations { get; } = [];

        public Task<CommandResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken,
            string? standardInput = null,
            IReadOnlyDictionary<string, string>? environment = null)
        {
            if (arguments[0] == "workflow" && arguments[1] == "list")
                // GET /api/workflows returns at most 500 rows.
                return Task.FromResult(new CommandResult(0, JsonSerializer.Serialize(Workflows.Take(500)), string.Empty));

            if (arguments[0] == "operations" && arguments[1] == "graph")
            {
                Operations.Add("operations:graph");
                var graph = new
                {
                    nodes = Workflows.Select(workflow => new
                    {
                        workflowId = workflow.Id,
                        name = workflow.Name,
                        isEnabled = workflow.IsEnabled,
                        runningCount = ActiveWorkflowIds.Contains(workflow.Id) ? 1 : 0,
                    }),
                };
                return Task.FromResult(new CommandResult(0, JsonSerializer.Serialize(graph), string.Empty));
            }

            var operation = arguments[1];
            var id = Guid.Parse(arguments[2]);
            Operations.Add($"{operation}:{id}");
            var index = Workflows.FindIndex(workflow => workflow.Id == id);
            if (operation == "enable") Workflows[index] = Workflows[index] with { IsEnabled = true };
            if (operation == "disable") Workflows[index] = Workflows[index] with { IsEnabled = false };
            if (operation == "cancel-all") ActiveWorkflowIds.Remove(id);
            return Task.FromResult(new CommandResult(0, string.Empty, string.Empty));
        }
    }

    private sealed class RecordingCredentialPrompt : INodePilotCredentialPrompt
    {
        private readonly Queue<NodePilotCredentials?> _responses;

        public RecordingCredentialPrompt(params NodePilotCredentials?[] responses) =>
            _responses = new Queue<NodePilotCredentials?>(responses);

        public int RequestCount { get; private set; }
        public List<string?> PreviousErrors { get; } = [];

        public Task<NodePilotCredentials?> PromptAsync(
            string profile,
            string? previousError,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            PreviousErrors.Add(previousError);
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private sealed class ExpiredSessionNodePilotRunner : ICommandRunner
    {
        private readonly IReadOnlyList<NodePilotWorkflow> _workflows;
        private int _remainingRejectedLogins;
        private bool _authenticated;

        public ExpiredSessionNodePilotRunner(
            IReadOnlyList<NodePilotWorkflow> workflows,
            int rejectedLoginAttempts = 0,
            bool windowsSignInSucceeds = false)
        {
            _workflows = workflows;
            _remainingRejectedLogins = rejectedLoginAttempts;
            WindowsSignInSucceeds = windowsSignInSucceeds;
        }

        /// <summary>Models a server with Windows authentication enabled and a usable Kerberos
        /// ticket. Off by default, which is what a machine without it looks like.</summary>
        public bool WindowsSignInSucceeds { get; }

        public int WorkflowListAttempts { get; private set; }
        public int LoginAttempts { get; private set; }
        public int WindowsLoginAttempts { get; private set; }
        public string? LoginUsername { get; private set; }
        public string? LoginPassword { get; private set; }
        public IReadOnlyList<string> LoginArguments { get; private set; } = [];
        public IReadOnlyList<string> WindowsLoginArguments { get; private set; } = [];

        public Task<CommandResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken,
            string? standardInput = null,
            IReadOnlyDictionary<string, string>? environment = null)
        {
            if (arguments[0] == "auth" && arguments[1] == "login" && arguments.Contains("--windows"))
            {
                WindowsLoginAttempts++;
                WindowsLoginArguments = arguments;
                if (!WindowsSignInSucceeds)
                    return Task.FromResult(new CommandResult(
                        3,
                        string.Empty,
                        "Windows-Anmeldung nicht verfügbar: Der Server hat Authentication:Windows:Enabled nicht gesetzt."));
                _authenticated = true;
                return Task.FromResult(new CommandResult(0, "windows login ok", string.Empty));
            }

            if (arguments[0] == "auth" && arguments[1] == "login")
            {
                LoginAttempts++;
                LoginArguments = arguments;
                LoginUsername = arguments[Array.IndexOf(arguments.ToArray(), "--username") + 1];
                LoginPassword = standardInput;
                if (_remainingRejectedLogins-- > 0)
                    return Task.FromResult(new CommandResult(
                        3,
                        string.Empty,
                        "Login fehlgeschlagen: ungültige Credentials."));
                _authenticated = true;
                return Task.FromResult(new CommandResult(0, "login ok", string.Empty));
            }

            if (arguments[0] == "workflow" && arguments[1] == "list")
            {
                WorkflowListAttempts++;
                return Task.FromResult(_authenticated
                    ? new CommandResult(0, JsonSerializer.Serialize(_workflows), string.Empty)
                    : new CommandResult(3, string.Empty, "Session abgelaufen. Bitte `np auth login` erneut ausführen."));
            }

            if (arguments[0] == "operations" && arguments[1] == "graph")
            {
                var graph = new
                {
                    nodes = _workflows.Select(workflow => new
                    {
                        workflowId = workflow.Id,
                        runningCount = 0,
                    }),
                };
                return Task.FromResult(new CommandResult(0, JsonSerializer.Serialize(graph), string.Empty));
            }

            return Task.FromResult(new CommandResult(0, string.Empty, string.Empty));
        }
    }
}
