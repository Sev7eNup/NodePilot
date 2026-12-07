using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Logging;
using NodePilot.Core.Execution;
using NodePilot.Engine.Security;

namespace NodePilot.Engine.PowerShell;

/// <summary>
/// Executes PowerShell scripts via an external process (pwsh.exe or powershell.exe).
/// This gives full access to all system-installed modules (AD, Exchange, SCCM, etc.)
/// and behaves identically to running a .ps1 file from the command line or ISE.
/// </summary>
public class ProcessExecutionEngine : IPowerShellExecutionEngine
{
    private readonly string _executable;
    private readonly ILogger _logger;
    private readonly int _maxCapturedOutputChars;

    // Bounds how many script processes exist at once, shared by every process engine. Null means
    // no bound: experimental mode is off, or a test or tool built the engine directly.
    private readonly SemaphoreSlim? _processSlots;

    // Experimental mode (Engine:ExperimentalMode): the same command line for every script. Off,
    // a script starts as it did up to 1.5.4.
    private readonly bool _experimentalMode;

    // Grace period for the stdout/stderr drain AFTER the script process has exited (isolated: and
    // its job tree has been terminated). A read still open then is held by an inherited pipe
    // handle: a background program the script started, or a leak in an unrelated process (see
    // ProcessSpawnCoordinator). Bounding the drain turns that wait into an at-most-grace wait, so
    // the step always returns. Configurable via Engine:IsolatedDrainGraceSeconds.
    private readonly TimeSpan _isolatedDrainGrace;

    public string EngineType { get; }
    public bool IsAvailable { get; }

    /// <summary>
    /// Environment variable that names the script file for the bootstrap. The bootstrap removes it
    /// before the script runs, so neither the script nor its child processes see it.
    /// </summary>
    internal const string ScriptPathVariable = "NODEPILOT_SCRIPT_PATH";

    /// <summary>
    /// Command-line arguments that run the wrapped script the way a remote step runs over WinRM.
    /// In experimental mode the line is the same for every script and the script file is named by
    /// <see cref="ScriptPathVariable"/>: antivirus products judge a process start by its command
    /// line and look up each new one, which delays every start. Otherwise the line carries the
    /// path of the script file, as it did up to 1.5.4. The bootstrap:
    /// <list type="bullet">
    /// <item>reads the script as text and deletes the file at once, so injected values stay on disk
    /// only for that moment;</item>
    /// <item>runs it as a scriptblock, not as a script file, so a machine execution policy
    /// (AllSigned) does not block it;</item>
    /// <item>writes every output object as its ToString(), leaves Write-Host, warnings and progress out, and
    /// turns every error record into a failure plus its message on stderr (the `!HadErrors`
    /// rule);</item>
    /// <item>switches the console to UTF-8, since this engine reads UTF-8 and Windows PowerShell
    /// otherwise writes in the OEM code page.</item>
    /// </list>
    /// `exit N` still ends the process with N.
    /// </summary>
    internal static readonly string ConstantBootstrapArguments = BuildBootstrapArguments(
        $"$__npPath = $env:{ScriptPathVariable}\n$env:{ScriptPathVariable} = $null");

    /// <summary>The arguments for one script file, with its path on the command line.</summary>
    internal static string BootstrapArgumentsFor(string scriptPath)
        => BuildBootstrapArguments($"$__npPath = {PowerShellQuoter.Literal(scriptPath)}");

    private static string BuildBootstrapArguments(string pathAssignment)
    {
        var bootstrap = $$"""
            try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false } catch { }
            $ProgressPreference = 'SilentlyContinue'
            {{pathAssignment}}
            try { $__npText = [System.IO.File]::ReadAllText($__npPath, [System.Text.Encoding]::UTF8) }
            finally { try { [System.IO.File]::Delete($__npPath) } catch { } }
            $__npErrorSeen = $false
            try {
                $__npBlock = [scriptblock]::Create($__npText)
                & $__npBlock 2>&1 3>$null 6>$null | ForEach-Object {
                    if ($_ -is [System.Management.Automation.ErrorRecord]) {
                        if (-not $__npErrorSeen) { $__npErrorSeen = $true; [Console]::Out.WriteLine('{{PowerShellScriptWrapper.ErrorMarker}}') }
                        [Console]::Error.WriteLine($_.ToString())
                    }
                    elseif ($null -eq $_) { [Console]::Out.WriteLine('') }
                    else { [Console]::Out.WriteLine($_.psobject.ToString()) }
                }
            }
            catch {
                [Console]::Error.WriteLine($_.ToString())
                exit 1
            }
            """;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(bootstrap));
        return $"-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}";
    }

    /// <summary>
    /// Removes the CLIXML blocks Windows PowerShell writes to stderr for progress records when it
    /// runs an encoded command. The bootstrap turns progress off, but a script can turn it back on.
    /// </summary>
    internal static string StripSerializedStreams(string stderr)
        => stderr.Contains("#< CLIXML", StringComparison.Ordinal)
            ? SerializedStreamPattern.Replace(stderr, "")
            : stderr;

    private static readonly System.Text.RegularExpressions.Regex SerializedStreamPattern = new(
        @"#< CLIXML\r?\n?|<Objs Version=""[^""]*"" xmlns=""http://schemas\.microsoft\.com/powershell/2004/04"">.*?</Objs>",
        System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Deletes temp scripts older than an hour that a killed host left behind. The bootstrap
    /// deletes each script as soon as it has read it, so anything this old is an orphan.
    /// </summary>
    internal static void DeleteOrphanedTempScripts(ILogger logger, string? directory = null, TimeSpan? minimumAge = null)
    {
        var cutoff = DateTime.UtcNow - (minimumAge ?? TimeSpan.FromHours(1));
        try
        {
            foreach (var file in new DirectoryInfo(directory ?? Path.GetTempPath()).EnumerateFiles("nodepilot_*.ps1"))
            {
                if (file.LastWriteTimeUtc > cutoff) continue;
                try { file.Delete(); }
                catch (Exception ex) { logger.LogDebug(ex, "Could not delete orphaned temp script {File}", file.FullName); }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not sweep orphaned temp scripts");
        }
    }

    // internal (not private) so tests can construct an engine pointing at a deliberately invalid
    // executable to exercise the isolated native-failure catch path, and inject a tiny drain grace
    // to exercise the leaked-handle drain-timeout path fast. InternalsVisibleTo grants
    // NodePilot.Engine.Tests access; production still uses the CreatePwsh/CreateWindowsPowerShell
    // factory methods.
    internal ProcessExecutionEngine(string engineType, string executable, bool available, ILogger logger,
        TimeSpan? isolatedDrainGrace = null, int maxCapturedOutputChars = ScriptOutputBudget.DefaultLimit,
        SemaphoreSlim? processSlots = null, bool experimentalMode = false)
    {
        _processSlots = processSlots;
        _experimentalMode = experimentalMode;
        EngineType = engineType;
        _executable = executable;
        IsAvailable = available;
        _logger = logger;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCapturedOutputChars);
        _maxCapturedOutputChars = maxCapturedOutputChars;
        _isolatedDrainGrace = isolatedDrainGrace is { } g && g > TimeSpan.Zero ? g : TimeSpan.FromSeconds(5);
    }

    public static ProcessExecutionEngine CreatePwsh(ILogger logger, TimeSpan? isolatedDrainGrace = null,
        int maxCapturedOutputChars = ScriptOutputBudget.DefaultLimit, SemaphoreSlim? processSlots = null,
        bool experimentalMode = false)
    {
        var path = FindExecutable("pwsh.exe", "pwsh");
        return new ProcessExecutionEngine("pwsh", path ?? "pwsh.exe", path is not null, logger, isolatedDrainGrace, maxCapturedOutputChars, processSlots, experimentalMode);
    }

    public static ProcessExecutionEngine CreateWindowsPowerShell(ILogger logger, TimeSpan? isolatedDrainGrace = null,
        int maxCapturedOutputChars = ScriptOutputBudget.DefaultLimit, SemaphoreSlim? processSlots = null,
        bool experimentalMode = false)
    {
        var path = FindExecutable("powershell.exe", "powershell");
        return new ProcessExecutionEngine("powershell", path ?? "powershell.exe", path is not null, logger, isolatedDrainGrace, maxCapturedOutputChars, processSlots, experimentalMode);
    }

    public async Task<PowerShellExecutionResult> ExecuteAsync(PowerShellExecutionRequest request, CancellationToken ct)
    {
        if (_processSlots is null) return await ExecuteWithSlotAsync(request, ct);

        var waited = await AcquireSlotAsync(_processSlots, request.ProcessWaitTimeout, ct);
        try
        {
            var result = await ExecuteWithSlotAsync(request, ct);
            result.ProcessWait = waited;
            return result;
        }
        finally
        {
            _processSlots.Release();
        }
    }

    /// <summary>
    /// Takes a script process slot and returns how long that took. The wait happens before the
    /// script's own timeout starts. The step keeps its place in the global step limit meanwhile:
    /// the waiting steps are what holds the load on everything else back.
    /// </summary>
    private async Task<TimeSpan> AcquireSlotAsync(SemaphoreSlim slots, TimeSpan? waitTimeout, CancellationToken ct)
    {
        if (slots.Wait(0)) return TimeSpan.Zero;

        _logger.LogInformation("{Engine}: every script process is in use; the script waits for a free one", EngineType);
        var sw = Stopwatch.StartNew();
        bool acquired;
        try
        {
            acquired = await slots.WaitAsync(waitTimeout ?? System.Threading.Timeout.InfiniteTimeSpan, ct);
        }
        catch (OperationCanceledException)
        {
            throw new OperationCanceledException(IPowerShellExecutionEngine.CancelledMessage, ct);
        }

        if (!acquired) throw new ScriptProcessWaitTimeoutException(waitTimeout!.Value);
        return sw.Elapsed;
    }

    private async Task<PowerShellExecutionResult> ExecuteWithSlotAsync(PowerShellExecutionRequest request, CancellationToken ct)
    {
        if (request.Isolated)
        {
            // Isolation needs a Windows Job Object; production is always Windows, this guard is
            // only for cross-platform dev/CI compilation.
            if (!OperatingSystem.IsWindows())
                return new PowerShellExecutionResult
                {
                    Success = false,
                    ExitCode = -1,
                    Error = "Process isolation is only available on Windows.",
                };
            return await ExecuteIsolatedWindowsAsync(request, ct);
        }

        var sw = Stopwatch.StartNew();
        string? tempScript = null;

        try
        {
            tempScript = Path.Combine(Path.GetTempPath(), $"nodepilot_{Guid.NewGuid():N}.ps1");
            var wrappedScript = PowerShellScriptWrapper.Wrap(request.ScriptText, request.Parameters, _logger, request.OutputCaptureAllowlist);

            await WritePrivateScriptAsync(tempScript, wrappedScript, ct);

            var psi = new ProcessStartInfo
            {
                FileName = _executable,
                Arguments = _experimentalMode ? ConstantBootstrapArguments : BootstrapArgumentsFor(tempScript),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // The host's directory, as for the in-process pool; TEMP would change what a
                // relative path in a script means.
                WorkingDirectory = request.WorkingDirectory ?? Environment.CurrentDirectory,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            ChildProcessEnvironment.Apply(psi.Environment);
            if (_experimentalMode) psi.Environment[ScriptPathVariable] = tempScript;

            // Waits for the script process itself, not for pipe EOF like WaitForExitAsync does: a
            // background program the script started without a new window (Start-Process
            // -NoNewWindow, cmd /c start) inherits the pipes and would hold the step until it exits.
            using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            using var budget = new ScriptOutputBudget(_maxCapturedOutputChars);
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            process.Exited += (_, _) => exited.TrySetResult();

            _logger.LogDebug("Starting {Engine}: {File}", EngineType, tempScript);
            // Serialize with the isolated launcher's inheritable-handle window: this redirected
            // Process.Start uses bInheritHandles:true with no HANDLE_LIST, so without the gate it
            // could inherit a concurrent isolated launch's pipe write-handles and wedge that run.
            // See ProcessSpawnCoordinator. Only Start() needs the lock — the reads run after.
            lock (ProcessSpawnCoordinator.Gate)
            {
                process.Start();
            }
            var stdout = new OutputCapture(process.StandardOutput, ct, budget.CreateBuffer());
            var stderr = new OutputCapture(process.StandardError, ct, budget.CreateBuffer());

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.LimitReached);
            if (request.Timeout is { } configuredTimeout)
                cts.CancelAfter(configuredTimeout);

            try
            {
                await exited.Task.WaitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* best-effort: process may have exited */ }

                sw.Stop();
                // Caller cancel is not a failure - see IPowerShellExecutionEngine.CancelledMessage.
                // The process is killed either way; only the verdict differs.
                if (ct.IsCancellationRequested)
                    throw new OperationCanceledException(IPowerShellExecutionEngine.CancelledMessage, ct);
                if (budget.Exceeded)
                {
                    await DrainReadsAsync(stdout, stderr, _isolatedDrainGrace, ct);
                    return EngineFailure(budget.Error, sw.Elapsed);
                }
                return new PowerShellExecutionResult
                {
                    Success = false,
                    ExitCode = -1,
                    Output = stdout.Text.TrimEnd(),
                    Error = $"Script execution timed out after {request.Timeout!.Value.TotalSeconds:0}s",
                    TimedOut = true,
                    Duration = sw.Elapsed,
                };
            }

            // The script has exited, so everything it wrote is in the pipes. A read still open
            // after the grace is held by a background program; keep what has been collected.
            var drain = await DrainReadsAsync(stdout, stderr, _isolatedDrainGrace, ct);
            if (drain.DrainTimedOut)
            {
                _logger.LogDebug(
                    "{Engine} (pid {Pid}): output stayed open {Grace:0}s after the script exited; a background " +
                    "program it started holds the pipe. Returned the collected output.",
                    EngineType, process.Id, _isolatedDrainGrace.TotalSeconds);
            }

            sw.Stop();
            if (budget.Exceeded) return EngineFailure(budget.Error, sw.Elapsed);
            var stdoutText = stdout.Text;
            return new PowerShellExecutionResult
            {
                // Error-based success, as over WinRM (!HadErrors): the script failed if it wrote
                // any error record (ErrorMarker from the bootstrap or the wrapper's catch), never
                // started, or its process ended before the script did. `exit N` is not a failure;
                // its code goes to ExitCode.
                Success = Succeeded(stdoutText),
                ExitCode = process.ExitCode,
                Output = stdoutText.TrimEnd(),
                Error = DescribeError(stdoutText, StripSerializedStreams(stderr.Text).TrimEnd(), process.ExitCode),
                TimedOut = false,
                Duration = sw.Elapsed,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Same reason as the isolated path: a caller cancel has to leave as an exception, or
            // it comes back out of here as "Failed to start …: Script execution cancelled" and the
            // junction's losing branch is a Failed step again.
            sw.Stop();
            return EngineFailure($"Failed to start {_executable}: {ex.Message}", sw.Elapsed);
        }
        finally
        {
            if (tempScript is not null)
            {
                try { File.Delete(tempScript); } catch { /* best-effort: temp script may already be gone */ }
            }
        }
    }

    /// <summary>
    /// Isolated execution path: launches the script in a Windows Job Object via
    /// <see cref="IsolatedProcessLauncher"/> (race-free job-at-creation), reads stdout/stderr
    /// concurrently with the exit wait, and reaps the whole tree on step end.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private async Task<PowerShellExecutionResult> ExecuteIsolatedWindowsAsync(PowerShellExecutionRequest request, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        string? tempScript = null;

        try
        {
            tempScript = Path.Combine(Path.GetTempPath(), $"nodepilot_{Guid.NewGuid():N}.ps1");
            var wrappedScript = PowerShellScriptWrapper.Wrap(request.ScriptText, request.Parameters, _logger, request.OutputCaptureAllowlist);
            await WritePrivateScriptAsync(tempScript, wrappedScript, ct);

            _logger.LogDebug("Starting isolated {Engine}: {File}", EngineType, tempScript);
            using var launched = _experimentalMode
                ? IsolatedProcessLauncher.Launch(
                    _executable, ConstantBootstrapArguments, request.WorkingDirectory ?? Environment.CurrentDirectory, request.IsolationLimits,
                    new Dictionary<string, string> { [ScriptPathVariable] = tempScript })
                : IsolatedProcessLauncher.Launch(
                    _executable, BootstrapArgumentsFor(tempScript), request.WorkingDirectory ?? Environment.CurrentDirectory, request.IsolationLimits);

            // Start draining the pipes IMMEDIATELY and concurrently with the wait — a noisy script
            // would otherwise deadlock once the pipe buffers fill (child blocks writing, we block
            // on exit). Both process paths use fixed-size reads, including lines without a newline.
            using var budget = new ScriptOutputBudget(_maxCapturedOutputChars);
            var stdoutCapture = new OutputCapture(launched.StandardOutput, ct, budget.CreateBuffer());
            var stderrCapture = new OutputCapture(launched.StandardError, ct, budget.CreateBuffer());

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.LimitReached);
            if (request.Timeout is { } configuredTimeout)
                cts.CancelAfter(configuredTimeout);

            var timedOut = false;
            var userCancel = false;
            try
            {
                await launched.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                userCancel = ct.IsCancellationRequested;
                timedOut = !userCancel && !budget.Exceeded;
            }

            // Step-end semantics: the step ends when the ROOT process exits (or we time out /
            // cancel). TerminateJobObject reaps any surviving grandchildren — crucially this also
            // closes their inherited pipe write-ends, so the read tasks reach EOF instead of
            // hanging on a child that outlived the root (e.g. a Start-Process background process).
            launched.Terminate();

            string stdout;
            string stderr;
            try
            {
                var drain = await DrainReadsAsync(stdoutCapture, stderrCapture, _isolatedDrainGrace, ct);
                stdout = drain.Stdout;
                stderr = drain.Stderr;
                if (drain.DrainTimedOut)
                {
                    // Leaked inherited pipe handle: the root is long dead and the job tree
                    // terminated,
                    // yet the write-end is still open in some other process (see
                    // ProcessSpawnCoordinator).
                    // We returned captured output and abandoned the drain rather than hang forever.
                    _logger.LogWarning(
                        "Isolated {Engine} (pid {Pid}): stdout/stderr did not reach EOF within {Grace:0}s after the " +
                        "root process exited and its job tree was terminated — a leaked inherited pipe handle in another " +
                        "process is holding the write-end open. Returned captured output and abandoned the drain.",
                        EngineType, launched.ProcessId, _isolatedDrainGrace.TotalSeconds);
                }
            }
            catch (OperationCanceledException)
            {
                // Only happens on a real user-cancel (ct). Surface whatever we have as empty.
                userCancel = true;
                stdout = string.Empty;
                stderr = string.Empty;
            }

            sw.Stop();

            // Caller cancel is not a failure - see IPowerShellExecutionEngine.CancelledMessage.
            // Thrown after the drain above so the job object is already closed and the tree reaped.
            if (userCancel || ct.IsCancellationRequested)
                throw new OperationCanceledException(IPowerShellExecutionEngine.CancelledMessage, ct);

            if (budget.Exceeded) return EngineFailure(budget.Error, sw.Elapsed);

            if (timedOut)
            {
                return new PowerShellExecutionResult
                {
                    Success = false,
                    ExitCode = -1,
                    Output = stdout.TrimEnd(),
                    Error = $"Script execution timed out after {request.Timeout!.Value.TotalSeconds:0}s",
                    TimedOut = true,
                    Duration = sw.Elapsed,
                };
            }

            var exitCode = launched.GetExitCode();
            // Error-based success (see non-isolated path): fail on any error record
            // (ErrorMarker), on a script that never started or did not finish, not on `exit N`.
            var success = Succeeded(stdout);
            var error = DescribeError(stdout, StripSerializedStreams(stderr).TrimEnd(), exitCode);

            // Heuristic-only attribution (no completion-port): if a cap was set and the script
            // actually FAILED (a terminating error — e.g. an OutOfMemory throw under a memory cap),
            // append a HEDGED hint — never claim it as fact, and never on a successful `exit N`.
            if (!success && request.IsolationLimits is { } lim
                && (lim.MemoryLimitMb is > 0 || lim.MaxProcesses is > 0))
            {
                const string hint = "Note: a process-isolation memory/process limit was active — "
                    + "the failure may have been caused by it (or the job tree was terminated by isolation).";
                error = string.IsNullOrEmpty(error) ? hint : error + Environment.NewLine + hint;
            }

            return new PowerShellExecutionResult
            {
                Success = success,
                ExitCode = exitCode,
                Output = stdout.TrimEnd(),
                Error = error,
                TimedOut = false,
                Duration = sw.Elapsed,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A caller cancel is deliberately NOT an engine failure: it is a junction standing
            // down a losing branch, and it has to reach StepRunner as an exception so the step is
            // recorded Cancelled rather than Failed. Without this guard the throw above walked
            // straight into this handler and came back out as
            // "Isolated execution failed: Script execution cancelled" — the same red step under a
            // new name.
            sw.Stop();
            return EngineFailure($"Isolated execution failed: {ex.Message}", sw.Elapsed);
        }
        finally
        {
            if (tempScript is not null)
            {
                try { File.Delete(tempScript); } catch { /* best-effort: temp script may already be gone */ }
            }
        }
    }

    /// <summary>
    /// Drains the isolated stdout/stderr reads with a bounded grace. Call ONLY after the root
    /// process
    /// has exited and its job tree has been terminated: at that point no legitimate writer to the
    /// pipe
    /// remains, so a read that has not reached EOF within <paramref name="grace"/> is blocked by a
    /// leaked inherited pipe handle in an unrelated process and is abandoned (and observed, so its
    /// eventual fault never raises an UnobservedTaskException). <c>DrainTimedOut</c> reports the
    /// leak.
    /// A real user cancel (<paramref name="ct"/>) propagates as <see
    /// cref="OperationCanceledException"/>.
    /// </summary>
    internal static async Task<(string Stdout, string Stderr, bool DrainTimedOut)> DrainReadsAsync(
        OutputCapture stdout, OutputCapture stderr, TimeSpan grace, CancellationToken ct)
    {
        var drain = Task.WhenAll(stdout.Completion, stderr.Completion);
        try
        {
            await drain.WaitAsync(grace, ct).ConfigureAwait(false);
            return (stdout.Text, stderr.Text, false);
        }
        catch (TimeoutException)
        {
            if (stdout.Completion.IsFaulted) await stdout.Completion.ConfigureAwait(false);
            if (stderr.Completion.IsFaulted) await stderr.Completion.ConfigureAwait(false);
            return (stdout.Text, stderr.Text, true);
        }
        finally
        {
            ObserveAbandonedRead(drain);
        }
    }

    internal sealed class OutputCapture
    {
        private readonly ScriptOutputBudget.Buffer _output;
        internal Task Completion { get; }
        internal string Text => _output.Text;

        internal OutputCapture(TextReader reader, CancellationToken ct, ScriptOutputBudget.Buffer? output = null)
        {
            _output = output ?? new ScriptOutputBudget().CreateBuffer();
            Completion = ReadAsync(reader, ct);
            ObserveAbandonedRead(Completion);
        }

        private async Task ReadAsync(TextReader reader, CancellationToken ct)
        {
            var buffer = new char[4096];
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) != 0)
            {
                _output.Append(buffer.AsSpan(0, count));
            }
        }
    }

    /// <summary>
    /// The engine never got far enough to have a script result: no exit code, no output, just
    /// the reason. Callers stop the stopwatch first so the reported duration excludes the
    /// message formatting.
    /// </summary>
    private static PowerShellExecutionResult EngineFailure(string error, TimeSpan duration) => new()
    {
        Success = false,
        ExitCode = -1,
        Error = error,
        Duration = duration,
    };

    /// <summary>
    /// True when the wrapper's start marker reached stdout, i.e. the script actually began
    /// executing. It is absent when PowerShell rejected the file before running a statement — a
    /// syntax error is a terminating error under the runScript contract — or when the host could
    /// not read the temp script at all. The exit code cannot answer this: a deliberate
    /// <c>exit N</c> also skips the completion markers and must stay a success.
    /// </summary>
    private static bool DidExecute(string stdout)
        => stdout.Contains(PowerShellScriptWrapper.StartMarker, StringComparison.Ordinal);

    /// <summary>
    /// True when the wrapper's end marker reached stdout. Without it the process was killed or
    /// ended itself while the script ran, whatever its exit code says.
    /// </summary>
    private static bool DidFinish(string stdout)
        => stdout.Contains(PowerShellScriptWrapper.EndMarker, StringComparison.Ordinal);

    private static bool Succeeded(string stdout)
        => DidExecute(stdout) && DidFinish(stdout)
           && !stdout.Contains(PowerShellScriptWrapper.ErrorMarker, StringComparison.Ordinal);

    private static string DescribeError(string stdout, string stderr, int exitCode)
    {
        if (!DidExecute(stdout)) return DescribeMissingExecution(stderr);
        if (DidFinish(stdout)) return stderr;

        var reason = $"The PowerShell process ended (exit code {exitCode}) before the script finished.";
        return string.IsNullOrWhiteSpace(stderr) ? reason : stderr + Environment.NewLine + reason;
    }

    /// <summary>
    /// Error text for a script that never started. stderr carries the parser error in the common
    /// case; the fallback keeps the step from failing with an empty reason when the process was
    /// killed before writing anything.
    /// </summary>
    private static string DescribeMissingExecution(string stderr) =>
        string.IsNullOrWhiteSpace(stderr)
            ? "Script did not execute: PowerShell produced no output and the wrapper never started. "
              + "The script was likely rejected before its first statement (syntax error) or the process was terminated."
            : stderr;

    /// <summary>
    /// Observes a still-pending read so its eventual fault
    /// (ObjectDisposedException once the reader is disposed) never raises an
    /// UnobservedTaskException.
    /// </summary>
    private static void ObserveAbandonedRead(Task readTask)
    {
        _ = readTask.ContinueWith(static t => { _ = t.Exception; },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static string? FindExecutable(string windowsName, string unixName)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "where" : "which",
                Arguments = OperatingSystem.IsWindows() ? windowsName : unixName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            // Gate the redirected spawn too (see ProcessSpawnCoordinator) — this runs at engine
            // construction, but serializing it keeps the "every inheritable spawn is gated"
            // invariant.
            Process? p;
            lock (ProcessSpawnCoordinator.Gate)
            {
                p = Process.Start(psi);
            }
            using var _p = p;
            var output = p?.StandardOutput.ReadToEnd().Trim();
            p?.WaitForExit(3000);
            if (p?.ExitCode == 0 && !string.IsNullOrEmpty(output))
                return output.Split('\n')[0].Trim();
        }
        catch
        {
            // best-effort discovery: missing 'where'/'which' or non-executable shell falls through
            // to OS-default heuristic below.
        }

        if (OperatingSystem.IsWindows())
        {
            var knownPaths = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe"),
                @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe",
            };
            foreach (var path in knownPaths)
                if (File.Exists(path) && Path.GetFileName(path).Equals(windowsName, StringComparison.OrdinalIgnoreCase))
                    return path;
        }

        return null;
    }

    private static async Task WritePrivateScriptAsync(string path, string content, CancellationToken ct)
    {
        FileStream? stream = null;
        var createdFile = false;
        try
        {
            stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            createdFile = true;
            ApplyRestrictiveAcl(path);

            // With a BOM, so any reader detects UTF-8, not only the bootstrap.
            await stream.WriteAsync(Encoding.UTF8.GetPreamble(), ct);
            var bytes = Encoding.UTF8.GetBytes(content);
            await stream.WriteAsync(bytes, ct);
            await stream.FlushAsync(ct);
        }
        catch
        {
            if (createdFile)
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { /* best-effort: file may be locked or already gone */ }
            }
            throw;
        }
        finally
        {
            if (stream is not null)
            {
                try { await stream.DisposeAsync(); } catch { /* best-effort cleanup */ }
            }
        }
    }

    private static void ApplyRestrictiveAcl(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return;
        }

        var owner = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Could not determine current Windows identity for script ACL owner.");

        var fi = new FileInfo(path);
        var acl = fi.GetAccessControl();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        var existing = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule rule in existing)
            acl.RemoveAccessRuleSpecific(rule);

        acl.AddAccessRule(new FileSystemAccessRule(
            owner,
            FileSystemRights.FullControl,
            AccessControlType.Allow));

        fi.SetAccessControl(acl);
    }
}
