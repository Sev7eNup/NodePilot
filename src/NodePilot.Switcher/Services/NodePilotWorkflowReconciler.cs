using System.Diagnostics;
using System.IO;
using System.Text.Json;
using NodePilot.Switcher.Configuration;
using NodePilot.Switcher.Models;

namespace NodePilot.Switcher.Services;

internal sealed record NodePilotWorkflow(Guid Id, string Name, bool IsEnabled);
internal sealed record NodePilotOperationsGraph(IReadOnlyList<NodePilotOperationsNode> Nodes);
internal sealed record NodePilotOperationsNode(Guid WorkflowId, string Name, bool IsEnabled, int RunningCount);
internal sealed record CommandResult(int ExitCode, string StandardOutput, string StandardError);
internal sealed record NodePilotCredentials(string Username, string Password);

internal interface INodePilotCredentialPrompt
{
    Task<NodePilotCredentials?> PromptAsync(
        string profile,
        string? previousError,
        CancellationToken cancellationToken);
}

internal interface ICommandRunner
{
    Task<CommandResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string? standardInput = null,
        IReadOnlyDictionary<string, string>? environment = null);
}

internal sealed class ProcessCommandRunner : ICommandRunner
{
    public async Task<CommandResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string? standardInput = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null,
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        if (environment is not null)
            foreach (var (name, value) in environment) startInfo.Environment[name] = value;

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start()) throw new InvalidOperationException($"Could not start '{executable}'.");
        if (standardInput is not null)
        {
            await process.StandardInput.WriteLineAsync(
                standardInput.AsMemory(), cancellationToken).ConfigureAwait(false);
            process.StandardInput.Close();
        }
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKill(process);
            throw new TimeoutException($"Command '{Path.GetFileName(executable)}' exceeded {timeout.TotalSeconds:0} seconds.");
        }
        catch
        {
            TryKill(process);
            throw;
        }

        return new CommandResult(
            process.ExitCode,
            await outputTask.ConfigureAwait(false),
            await errorTask.ConfigureAwait(false));
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch { }
    }
}

internal sealed class NodePilotWorkflowReconciler
{
    // GET /api/workflows returns at most this many rows.
    private const int WorkflowListLimit = 500;

    private readonly ICommandRunner _runner;
    private readonly IActivityLogger _logger;
    private readonly INodePilotCredentialPrompt? _credentialPrompt;

    public NodePilotWorkflowReconciler(
        ICommandRunner runner,
        IActivityLogger logger,
        INodePilotCredentialPrompt? credentialPrompt = null)
    {
        _runner = runner;
        _logger = logger;
        _credentialPrompt = credentialPrompt;
    }

    public async Task ReconcileAsync(
        NodePilotWorkloadConfiguration configuration,
        IReadOnlyList<string> allowList,
        IProgress<SwitchProgress>? progress,
        CancellationToken cancellationToken)
    {
        progress?.Report(new SwitchProgress(SwitchProgressKind.ReconcilingWorkloads, "NodePilot workflows"));
        var workflows = await ListAsync(configuration, cancellationToken, waitForStartup: true).ConfigureAwait(false);

        var allowed = ResolveAllowList(workflows, allowList, "NodePilot workflow");
        var allowedIds = allowed.Select(workflow => workflow.Id).ToHashSet();
        var unlisted = workflows.Where(workflow => !allowedIds.Contains(workflow.Id)).ToArray();

        foreach (var workflow in unlisted)
        {
            if (workflow.IsEnabled)
            {
                await RunWorkflowCommandAsync(configuration, "disable", workflow.Id, cancellationToken).ConfigureAwait(false);
                _logger.Info($"Unlisted workflow disabled: {workflow.Name} ({workflow.Id}).");
            }
        }

        await CancelAndVerifyActiveUnlistedAsync(configuration, workflows, unlisted, cancellationToken)
            .ConfigureAwait(false);

        foreach (var workflow in allowed.Where(workflow => !workflow.IsEnabled))
        {
            await RunWorkflowCommandAsync(configuration, "enable", workflow.Id, cancellationToken).ConfigureAwait(false);
            _logger.Info($"Allowed workflow permanently enabled: {workflow.Name} ({workflow.Id}).");
        }

        var verified = await ListAsync(configuration, cancellationToken).ConfigureAwait(false);
        var actualEnabled = verified.Where(workflow => workflow.IsEnabled).Select(workflow => workflow.Id).ToHashSet();
        if (!actualEnabled.SetEquals(allowedIds))
            throw new InvalidOperationException("NodePilot workflow verification failed: the enabled set does not exactly match the allowlist.");
        _logger.Info($"NodePilot workflow allowlist verified: {allowedIds.Count} enabled, all others disabled.");
    }

    private async Task CancelAndVerifyActiveUnlistedAsync(
        NodePilotWorkloadConfiguration configuration,
        IReadOnlyList<NodePilotWorkflow> workflows,
        IReadOnlyList<NodePilotWorkflow> unlisted,
        CancellationToken cancellationToken)
    {
        var expectedIds = workflows.Select(workflow => workflow.Id).ToHashSet();
        var unlistedById = unlisted.ToDictionary(workflow => workflow.Id);
        var cancellationRequested = new HashSet<Guid>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(configuration.CommandTimeoutSeconds);

        while (true)
        {
            var runningCounts = await ListRunningCountsAsync(configuration, expectedIds, cancellationToken)
                .ConfigureAwait(false);
            var activeUnlisted = runningCounts
                .Where(item => item.Value > 0 && unlistedById.ContainsKey(item.Key))
                .Select(item => item.Key)
                .ToArray();
            if (activeUnlisted.Length == 0)
            {
                _logger.Info(cancellationRequested.Count == 0
                    ? "No running executions found for unlisted workflows."
                    : $"Running executions verified stopped for {cancellationRequested.Count} unlisted workflows.");
                return;
            }

            var newlyActive = activeUnlisted.Where(cancellationRequested.Add).ToArray();
            foreach (var workflowId in newlyActive)
            {
                await RunWorkflowCommandAsync(configuration, "cancel-all", workflowId, cancellationToken)
                    .ConfigureAwait(false);
                var workflow = unlistedById[workflowId];
                _logger.Info($"Running executions cancelled for unlisted workflow: {workflow.Name} ({workflow.Id}).");
            }

            if (DateTime.UtcNow >= deadline)
            {
                var names = activeUnlisted.Select(id => unlistedById[id].Name);
                throw new TimeoutException(
                    $"Running executions for unlisted workflows did not stop within {configuration.CommandTimeoutSeconds} seconds: {string.Join(", ", names)}.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyDictionary<Guid, int>> ListRunningCountsAsync(
        NodePilotWorkloadConfiguration configuration,
        IReadOnlySet<Guid> expectedWorkflowIds,
        CancellationToken cancellationToken)
    {
        var graph = await ReadOperationsGraphAsync(configuration, cancellationToken).ConfigureAwait(false);
        var counts = graph.Nodes.ToDictionary(node => node.WorkflowId, node => node.RunningCount);
        if (!expectedWorkflowIds.SetEquals(counts.Keys))
            throw new InvalidOperationException("NodePilot operations graph is incomplete; running executions cannot be reconciled safely.");
        return counts;
    }

    private async Task<NodePilotOperationsGraph> ReadOperationsGraphAsync(
        NodePilotWorkloadConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var result = await RunAsync(
                configuration,
                ["operations", "graph", "-o", "json", "--no-color"],
                cancellationToken)
            .ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize<NodePilotOperationsGraph>(result.StandardOutput,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? throw new InvalidOperationException("NodePilot CLI returned an empty operations graph.");
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"NodePilot CLI returned invalid operations JSON: {exception.Message}", exception);
        }
    }

    internal static IReadOnlyList<NodePilotWorkflow> ResolveAllowList(
        IReadOnlyList<NodePilotWorkflow> workflows,
        IReadOnlyList<string> allowList,
        string label)
    {
        var resolved = new List<NodePilotWorkflow>();
        foreach (var entry in allowList)
        {
            NodePilotWorkflow[] matches;
            if (Guid.TryParse(entry, out var id))
                matches = workflows.Where(workflow => workflow.Id == id).ToArray();
            else
                matches = workflows.Where(workflow => workflow.Name.Equals(entry, StringComparison.OrdinalIgnoreCase)).ToArray();

            if (matches.Length == 0)
                throw new InvalidOperationException($"Allowlisted {label} was not found: '{entry}'.");
            if (matches.Length > 1)
                throw new InvalidOperationException($"Allowlisted {label} name is ambiguous; use its GUID: '{entry}'.");
            if (resolved.All(item => item.Id != matches[0].Id)) resolved.Add(matches[0]);
        }
        return resolved;
    }

    private async Task<IReadOnlyList<NodePilotWorkflow>> ListAsync(
        NodePilotWorkloadConfiguration configuration,
        CancellationToken cancellationToken,
        bool waitForStartup = false)
    {
        var result = await RunAsync(configuration, ["workflow", "list", "-o", "json", "--no-color"], cancellationToken, waitForStartup)
            .ConfigureAwait(false);
        List<NodePilotWorkflow> workflows;
        try
        {
            workflows = JsonSerializer.Deserialize<List<NodePilotWorkflow>>(result.StandardOutput,
                            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                        ?? throw new InvalidOperationException("NodePilot CLI returned an empty JSON document.");
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"NodePilot CLI returned invalid workflow JSON: {exception.Message}", exception);
        }
        if (workflows.Count < WorkflowListLimit) return workflows;

        // The list may be cut off here. The operations graph contains every workflow.
        var graph = await ReadOperationsGraphAsync(configuration, cancellationToken).ConfigureAwait(false);
        return graph.Nodes
            .Select(node => new NodePilotWorkflow(node.WorkflowId, node.Name, node.IsEnabled))
            .ToList();
    }

    private Task<CommandResult> RunWorkflowCommandAsync(
        NodePilotWorkloadConfiguration configuration,
        string operation,
        Guid workflowId,
        CancellationToken cancellationToken) =>
        RunAsync(configuration, ["workflow", operation, workflowId.ToString()], cancellationToken);

    private async Task<CommandResult> RunAsync(
        NodePilotWorkloadConfiguration configuration,
        IReadOnlyList<string> commandArguments,
        CancellationToken cancellationToken,
        bool waitForStartup = false)
    {
        var arguments = WithConnectionArguments(configuration, commandArguments);
        var result = waitForStartup
            ? await RunInitialReadAsync(configuration, arguments, cancellationToken).ConfigureAwait(false)
            : await RunCommandAsync(configuration, arguments, cancellationToken).ConfigureAwait(false);
        // With the machine key there is no sign-in to retry: a rejected key must stop the switch
        // instead of silently continuing under another identity.
        if (result.ExitCode != 0 && ResolveSwitcherKeyFile(configuration) is not null)
            throw CommandFailure(result, "NodePilot CLI failed with the Switcher key (it is used because switcher.key exists; if the service no longer issues it, delete the file)");
        if (result.ExitCode == 3)
        {
            _logger.Info("NodePilot CLI session expired; signing in again.");
            var signedIn = await TrySignInWithWindowsIdentityAsync(configuration, cancellationToken)
                .ConfigureAwait(false);
            if (!signedIn && _credentialPrompt is not null)
            {
                // Throws when the user cancels or the sign-in fails permanently.
                await ReauthenticateAsync(configuration, Detail(result), cancellationToken).ConfigureAwait(false);
                signedIn = true;
            }

            if (signedIn)
                result = await RunCommandAsync(configuration, arguments, cancellationToken).ConfigureAwait(false);
        }

        if (result.ExitCode != 0)
            throw CommandFailure(result);
        return result;
    }

    private async Task<CommandResult> RunInitialReadAsync(
        NodePilotWorkloadConfiguration configuration,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        // SCM Running precedes database boot and Kestrel readiness. Only this first read
        // may retry the CLI's explicit unavailable result; never replay mutations or auth.
        const int serverUnavailable = 5; // NodePilot.Cli.ExitCodes.ServerUnavailable
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(configuration.CommandTimeoutSeconds));
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var result = await RunCommandAsync(configuration, arguments, deadline.Token).ConfigureAwait(false);
                if (result.ExitCode != serverUnavailable) return result;
                _logger.Info("NodePilot API is starting; waiting before reading the workflow inventory again.");
                await Task.Delay(TimeSpan.FromMilliseconds(250), deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"NodePilot API did not become available within {configuration.CommandTimeoutSeconds} seconds.");
        }
    }

    /// <summary>
    /// Tries the current Windows account (Kerberos) before asking for a password. Where the server
    /// has no Windows authentication the CLI fails immediately and the caller falls back to the
    /// credential prompt, so this costs one np call and never blocks.
    /// </summary>
    private async Task<bool> TrySignInWithWindowsIdentityAsync(
        NodePilotWorkloadConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var arguments = WithConnectionArguments(configuration, ["auth", "login", "--windows"]);
        var login = await RunCommandAsync(configuration, arguments, cancellationToken).ConfigureAwait(false);
        if (login.ExitCode == 0)
        {
            _logger.Success(
                $"NodePilot CLI profile '{configuration.Profile}' signed in with the current Windows account.");
            return true;
        }

        _logger.Info($"Windows sign-in unavailable: {Detail(login)}");
        return false;
    }

    private async Task ReauthenticateAsync(
        NodePilotWorkloadConfiguration configuration,
        string? previousError,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var credentials = await _credentialPrompt!
                .PromptAsync(configuration.Profile, previousError, cancellationToken)
                .ConfigureAwait(false);
            if (credentials is null)
                throw new InvalidOperationException("NodePilot sign-in was cancelled; the switch cannot continue safely.");

            var loginArguments = WithConnectionArguments(configuration,
                ["auth", "login", "--username", credentials.Username, "--password-stdin"]);
            var login = await RunCommandAsync(
                    configuration,
                    loginArguments,
                    cancellationToken,
                    credentials.Password)
                .ConfigureAwait(false);
            if (login.ExitCode == 0)
            {
                _logger.Success($"NodePilot CLI profile '{configuration.Profile}' signed in; continuing the switch.");
                return;
            }

            previousError = Detail(login);
            if (login.ExitCode != 3)
                throw CommandFailure(login, "NodePilot CLI sign-in failed");
        }
    }

    private Task<CommandResult> RunCommandAsync(
        NodePilotWorkloadConfiguration configuration,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        string? standardInput = null)
    {
        var keyFile = ResolveSwitcherKeyFile(configuration);
        return _runner.RunAsync(
            configuration.CliPath,
            arguments,
            TimeSpan.FromSeconds(configuration.CommandTimeoutSeconds),
            cancellationToken,
            standardInput,
            keyFile is null ? null : new Dictionary<string, string> { [SwitcherKeyFileVariable] = keyFile });
    }

    internal const string SwitcherKeyFileVariable = "NODEPILOT_SWITCHER_KEY_FILE";

    private static bool IsThisMachine(string host)
    {
        host = host.Trim('[', ']');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            var addresses = System.Net.IPAddress.TryParse(host, out var literal)
                ? [literal]
                : System.Net.Dns.GetHostAddresses(host);
            if (addresses.Length == 0) return false;
            var local = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
                .Select(unicast => unicast.Address)
                .ToHashSet();
            return addresses.All(address => System.Net.IPAddress.IsLoopback(address) || local.Contains(address));
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// The machine key written by the local NodePilot service, or null when it does not apply:
    /// no key file on this machine, or a server that is not on loopback.
    /// </summary>
    internal static string? ResolveSwitcherKeyFile(NodePilotWorkloadConfiguration configuration)
    {
        // Mirrors the CLI rule: the key only goes to https on an address of this machine.
        if (!string.IsNullOrWhiteSpace(configuration.ServerUrl)
            && !(Uri.TryCreate(configuration.ServerUrl, UriKind.Absolute, out var uri)
                 && uri.Scheme == Uri.UriSchemeHttps
                 && IsThisMachine(uri.Host)))
            return null;

        var path = string.IsNullOrWhiteSpace(configuration.SwitcherKeyPath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "NodePilot", "switcher.key")
            : configuration.SwitcherKeyPath;
        return File.Exists(path) ? path : null;
    }

    private static IReadOnlyList<string> WithConnectionArguments(
        NodePilotWorkloadConfiguration configuration,
        IReadOnlyList<string> commandArguments)
    {
        var arguments = commandArguments.ToList();
        arguments.Add("--profile");
        arguments.Add(configuration.Profile);
        if (string.IsNullOrWhiteSpace(configuration.ServerUrl)) return arguments;

        arguments.Add("--server");
        arguments.Add(configuration.ServerUrl);
        if (Uri.TryCreate(configuration.ServerUrl, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)
            arguments.Add("--allow-insecure");
        return arguments;
    }

    private static InvalidOperationException CommandFailure(
        CommandResult result,
        string prefix = "NodePilot CLI failed") =>
        new($"{prefix} with exit code {result.ExitCode}: {Detail(result)}");

    private static string Detail(CommandResult result) =>
        (string.IsNullOrWhiteSpace(result.StandardError)
            ? result.StandardOutput
            : result.StandardError).Trim();
}
