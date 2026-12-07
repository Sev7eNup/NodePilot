using FluentAssertions;
using Microsoft.Extensions.Hosting;
using NodePilot.Api.Hosting;
using Xunit;

namespace NodePilot.Api.Tests.Hosting;

public sealed class ServiceStartHandoverTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HoldInterval = TimeSpan.FromMilliseconds(20);

    // Far longer than any wait in these tests, so a stop ends because the host stopped and never
    // through its own shutdown timeout on a slow runner.
    private static readonly TimeSpan HostShutdownTimeout = TimeSpan.FromMinutes(5);

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopped = new();
        private readonly TaskCompletionSource _stopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StopRequested => _stopRequested.Task;

        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => _stopped.Token;

        public void StopApplication() => _stopRequested.TrySetResult();

        public void RaiseStopped() => _stopped.Cancel();
    }

    [Fact]
    public async Task Stop_HostAttached_StopsHostAndWaitsUntilItStopped()
    {
        var lifetime = new FakeLifetime();
        var sut = new ServiceStartHandover();
        sut.AttachHost(lifetime, HostShutdownTimeout);

        var stop = Task.Run(() => sut.Stop(() => { }, HoldInterval));
        await lifetime.StopRequested.WaitAsync(TestTimeout);

        stop.IsCompleted.Should().BeFalse("the stop is reported only after the host has stopped");
        lifetime.RaiseStopped();
        await stop.WaitAsync(TestTimeout);
        sut.StopRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Stop_BeforeHostAttached_HoldsTheStopAndRequestsMoreTime()
    {
        var lifetime = new FakeLifetime();
        var sut = new ServiceStartHandover();
        var moreTimeRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var stop = Task.Run(() => sut.Stop(() => moreTimeRequested.TrySetResult(), HoldInterval));
        await moreTimeRequested.Task.WaitAsync(TestTimeout);

        stop.IsCompleted.Should().BeFalse("a stop during bootstrap stays pending");
        lifetime.StopRequested.IsCompleted.Should().BeFalse();

        sut.AttachHost(lifetime, HostShutdownTimeout);
        await lifetime.StopRequested.WaitAsync(TestTimeout);
        lifetime.RaiseStopped();
        await stop.WaitAsync(TestTimeout);
    }

    [Fact]
    public async Task Stop_BootstrapAbandoned_ReturnsWithoutAHost()
    {
        var sut = new ServiceStartHandover();
        var moreTimeRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var stop = Task.Run(() => sut.Stop(() => moreTimeRequested.TrySetResult(), HoldInterval));
        await moreTimeRequested.Task.WaitAsync(TestTimeout);
        sut.StopRequested.Should().BeTrue();

        sut.Abandon();

        await stop.WaitAsync(TestTimeout);
    }

    [Fact]
    public void StopIfAttached_NoHost_ReturnsImmediately()
    {
        var sut = new ServiceStartHandover();

        sut.StopIfAttached();

        sut.StopRequested.Should().BeFalse();
    }

    [Fact]
    public async Task StopIfAttached_HostAlreadyStopped_DoesNotWait()
    {
        var lifetime = new FakeLifetime();
        var sut = new ServiceStartHandover();
        sut.AttachHost(lifetime, HostShutdownTimeout);
        lifetime.RaiseStopped();

        await Task.Run(sut.StopIfAttached).WaitAsync(TestTimeout);

        lifetime.StopRequested.IsCompleted.Should().BeTrue();
    }
}
