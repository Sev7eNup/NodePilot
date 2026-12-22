using FluentAssertions;
using NodePilot.Engine.Activities;
using Xunit;

namespace NodePilot.Engine.Tests.Activities;

public class KeyedGateTests
{
    [Fact]
    public async Task TryEnterAsync_AbandonedWaits_LeaveNoEntryBehind()
    {
        var gate = new KeyedGate();
        var holder = await gate.TryEnterAsync("file", timeout: null, CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        var cancelled = gate.TryEnterAsync("FILE", timeout: null, cancel.Token);

        (await gate.TryEnterAsync("file", TimeSpan.FromMilliseconds(20), CancellationToken.None))
            .Should().BeNull("the key is taken");
        await cancel.CancelAsync();
        await ((Func<Task>)(() => cancelled)).Should().ThrowAsync<OperationCanceledException>();
        gate.Count.Should().Be(1, "the holder is still there");

        holder!.Dispose();
        holder.Dispose();

        gate.Count.Should().Be(0);
        using var next = await gate.TryEnterAsync("file", TimeSpan.FromDays(60), CancellationToken.None);
        next.Should().NotBeNull();
        (await gate.TryEnterAsync("file", TimeSpan.FromMilliseconds(20), CancellationToken.None))
            .Should().BeNull("disposing a turn twice must not admit a second caller");
    }
}
