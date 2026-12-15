using NodePilot.Switcher.Models;

namespace NodePilot.Switcher.Services;

internal interface IServiceControlGateway
{
    ServiceSnapshot? TryGetService(string serviceName);
    Task SetStartModeAsync(string serviceName, ServiceStartMode mode, bool delayedAutoStart, CancellationToken cancellationToken);
    Task StartAsync(string serviceName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken);
    Task SendCommandAsync(string serviceName, int command, CancellationToken cancellationToken);
    Task StopAsync(string serviceName, TimeSpan gracefulTimeout, TimeSpan forcedTimeout, CancellationToken cancellationToken);
    Task ForceStopAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken);
}
