using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.ServiceProcess;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;
using NodePilot.Api.ExecutionDispatch;
using Serilog;

namespace NodePilot.Api.Hosting;

/// <summary>
/// Connects the process to the Service Control Manager at the start of <c>Main</c> and reports
/// <c>RUNNING</c> before configuration, boot validators and host build. Windows ends a service
/// that has not connected within 30 seconds, and a cold first start can take longer than that.
/// </summary>
[SupportedOSPlatform("windows")]
[ExcludeFromCodeCoverage(Justification = "Needs a live Service Control Manager connection.")]
public sealed class EarlyWindowsService : ServiceBase
{
    /// <summary>
    /// Win32 exit code (<c>ERROR_EXCEPTION_IN_SERVICE</c>) reported when startup fails before the
    /// host runs. The installers read it to tell a boot error from a service that is still starting.
    /// </summary>
    public const int BootFailureExitCode = 1064;

    private static readonly TimeSpan StopHoldInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DispatcherExitWait = TimeSpan.FromSeconds(10);

    private readonly ServiceStartHandover _handover = new();
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _dispatcher;

    private EarlyWindowsService()
    {
        CanShutdown = true;
        _dispatcher = new Thread(RunDispatcher) { IsBackground = true, Name = "NodePilot service dispatcher" };
    }

    /// <summary>Completes once the SCM has started the service; faults when the dispatcher fails.</summary>
    internal Task Started => _started.Task;

    /// <summary>Set by the start parameters, extended and released by custom control codes.</summary>
    internal ExecutionDispatchHold DispatchHold { get; } = new();

    /// <summary>Starts the SCM connection when the process runs as a Windows service; otherwise null.</summary>
    public static EarlyWindowsService? StartIfWindowsService()
    {
        if (!WindowsServiceHelpers.IsWindowsService()) return null;

        var service = new EarlyWindowsService();
        AppDomain.CurrentDomain.UnhandledException += service.OnBootstrapFailure;
        service._dispatcher.Start();
        return service;
    }

    /// <summary>Hands the running host to the service. Later stop requests stop that host.</summary>
    internal void AttachHost(IHostApplicationLifetime lifetime, TimeSpan shutdownTimeout)
    {
        AppDomain.CurrentDomain.UnhandledException -= OnBootstrapFailure;
        _handover.AttachHost(lifetime, shutdownTimeout);
    }

    /// <summary>
    /// True when a stop arrived before the host existed. The stop is then reported to the SCM and
    /// the caller ends the process without starting the host.
    /// </summary>
    public bool CompleteStopRequestedDuringBootstrap()
    {
        if (!_handover.StopRequested) return false;

        AppDomain.CurrentDomain.UnhandledException -= OnBootstrapFailure;
        _handover.Abandon();
        // The dispatcher returns after it reported STOPPED; leaving earlier would look like a crash.
        _dispatcher.Join(DispatcherExitWait);
        return true;
    }

    protected override void OnStart(string[] args)
    {
        // Before Started completes, so the dispatch worker never runs ahead of the hold.
        if (ExecutionDispatchHold.IsRequested(args)) DispatchHold.Hold();
        _started.TrySetResult();
        base.OnStart(args);
    }

    protected override void OnCustomCommand(int command)
    {
        DispatchHold.HandleCommand(command);
        base.OnCustomCommand(command);
    }

    protected override void OnStop()
    {
        _handover.Stop(() => RequestAdditionalTime(StopHoldInterval * 3), StopHoldInterval);
        base.OnStop();
    }

    protected override void OnShutdown()
    {
        _handover.StopIfAttached();
        base.OnShutdown();
    }

    private void RunDispatcher()
    {
        try
        {
            Run(this);
            _started.TrySetException(new InvalidOperationException(
                "The service control dispatcher ended before the service was started."));
        }
        catch (Exception ex)
        {
            _started.TrySetException(ex);
        }
    }

    // A reported stop with an error code keeps the SCM recovery from restarting into the same boot error.
    private void OnBootstrapFailure(object sender, UnhandledExceptionEventArgs e)
    {
        Log.Fatal(e.ExceptionObject as Exception, "Startup failed before the host was running.");
        Log.CloseAndFlush();
        ExitCode = BootFailureExitCode;
        _handover.Abandon();
        Stop();
    }
}

/// <summary>
/// Stop coordination between the SCM and the host. A stop that arrives before the host exists is
/// held until bootstrap hands a host over or gives up.
/// </summary>
internal sealed class ServiceStartHandover
{
    private readonly ManualResetEventSlim _handedOver = new(false);
    private readonly ManualResetEventSlim _hostStopped = new(false);
    private IHostApplicationLifetime? _lifetime;
    private TimeSpan _shutdownTimeout;
    private volatile bool _stopRequested;

    public bool StopRequested => _stopRequested;

    public void AttachHost(IHostApplicationLifetime lifetime, TimeSpan shutdownTimeout)
    {
        _shutdownTimeout = shutdownTimeout;
        lifetime.ApplicationStopped.Register(_hostStopped.Set);
        Volatile.Write(ref _lifetime, lifetime);
        _handedOver.Set();
    }

    /// <summary>Bootstrap ended without a host; a held stop is released.</summary>
    public void Abandon() => _handedOver.Set();

    /// <summary>
    /// Stops the host and waits for it. Before the hand-over it keeps the stop pending and calls
    /// <paramref name="requestMoreTime"/> once per <paramref name="holdInterval"/>.
    /// </summary>
    public void Stop(Action requestMoreTime, TimeSpan holdInterval)
    {
        _stopRequested = true;
        while (!_handedOver.Wait(holdInterval))
            requestMoreTime();
        StopIfAttached();
    }

    public void StopIfAttached()
    {
        var lifetime = Volatile.Read(ref _lifetime);
        if (lifetime is null) return;

        lifetime.StopApplication();
        _hostStopped.Wait(_shutdownTimeout);
    }
}

/// <summary>
/// Host lifetime for a service that <see cref="EarlyWindowsService"/> already connected to the
/// SCM. Replaces the lifetime of <c>UseWindowsService()</c>, which would connect a second time.
/// </summary>
[SupportedOSPlatform("windows")]
[ExcludeFromCodeCoverage(Justification = "Needs a live Service Control Manager connection.")]
public sealed class EarlyWindowsServiceLifetime : IHostLifetime
{
    private readonly EarlyWindowsService _service;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly HostOptions _options;

    public EarlyWindowsServiceLifetime(
        EarlyWindowsService service,
        IHostApplicationLifetime lifetime,
        IOptions<HostOptions> options)
    {
        _service = service;
        _lifetime = lifetime;
        _options = options.Value;
    }

    public Task WaitForStartAsync(CancellationToken cancellationToken)
    {
        _service.AttachHost(_lifetime, _options.ShutdownTimeout);
        return _service.Started.WaitAsync(cancellationToken);
    }

    // Reports STOPPED after the host stopped on its own; a no-op when the SCM asked for the stop.
    public Task StopAsync(CancellationToken cancellationToken) => Task.Run(_service.Stop, cancellationToken);
}
