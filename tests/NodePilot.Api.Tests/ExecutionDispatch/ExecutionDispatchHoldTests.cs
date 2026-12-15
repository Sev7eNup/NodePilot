using System.Text.RegularExpressions;
using FluentAssertions;
using NodePilot.Api.ExecutionDispatch;
using Xunit;

namespace NodePilot.Api.Tests.ExecutionDispatch;

public class ExecutionDispatchHoldTests
{
    [Fact]
    public void New_WithoutHold_IsNotHeld()
    {
        var hold = new ExecutionDispatchHold(new ManualClock());

        hold.IsHeld.Should().BeFalse();
        hold.Lapsed.Should().BeFalse();
    }

    [Theory]
    [InlineData(new[] { "--hold-dispatch" }, true)]
    [InlineData(new[] { "--HOLD-DISPATCH" }, true)]
    [InlineData(new[] { "other", "--hold-dispatch" }, true)]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "--hold-dispatch=1" }, false)]
    public void IsRequested_StartArguments_MatchesOnlyTheHoldArgument(string[] arguments, bool expected)
    {
        ExecutionDispatchHold.IsRequested(arguments).Should().Be(expected);
    }

    [Fact]
    public void Hold_WithoutExtension_LapsesAfterTheLease()
    {
        var clock = new ManualClock();
        var hold = new ExecutionDispatchHold(clock);

        hold.Hold();
        hold.IsHeld.Should().BeTrue();
        clock.Advance(ExecutionDispatchHold.Lease);

        hold.IsHeld.Should().BeFalse();
        hold.Lapsed.Should().BeTrue();
    }

    [Fact]
    public void ExtendCommand_BeforeTheLeaseEnds_KeepsTheHold()
    {
        var clock = new ManualClock();
        var hold = new ExecutionDispatchHold(clock);
        hold.Hold();

        clock.Advance(ExecutionDispatchHold.Lease - TimeSpan.FromSeconds(1));
        hold.HandleCommand(ExecutionDispatchHold.ExtendCommand);
        clock.Advance(ExecutionDispatchHold.Lease - TimeSpan.FromSeconds(1));

        hold.IsHeld.Should().BeTrue();
    }

    [Fact]
    public void ExtendCommand_AfterTheLeaseEnded_DoesNotHoldAgain()
    {
        var clock = new ManualClock();
        var hold = new ExecutionDispatchHold(clock);
        hold.Hold();

        clock.Advance(ExecutionDispatchHold.Lease);
        hold.HandleCommand(ExecutionDispatchHold.ExtendCommand);

        hold.IsHeld.Should().BeFalse();
    }

    [Fact]
    public void ExtendCommand_WithoutHold_DoesNotHold()
    {
        var hold = new ExecutionDispatchHold(new ManualClock());

        hold.HandleCommand(ExecutionDispatchHold.ExtendCommand);

        hold.IsHeld.Should().BeFalse();
    }

    [Fact]
    public void ExtendCommand_Repeated_NeverOutlastsTheMaximum()
    {
        var clock = new ManualClock();
        var hold = new ExecutionDispatchHold(clock);
        hold.Hold();

        var step = TimeSpan.FromSeconds(10);
        for (var elapsed = TimeSpan.Zero; elapsed < ExecutionDispatchHold.MaxHold; elapsed += step)
        {
            hold.HandleCommand(ExecutionDispatchHold.ExtendCommand);
            clock.Advance(step);
        }

        hold.IsHeld.Should().BeFalse();
        hold.Lapsed.Should().BeTrue();
    }

    [Fact]
    public void ReleaseCommand_EndsTheHoldWithoutLapse()
    {
        var hold = new ExecutionDispatchHold(new ManualClock());
        hold.Hold();

        hold.HandleCommand(ExecutionDispatchHold.ReleaseCommand);

        hold.IsHeld.Should().BeFalse();
        hold.Lapsed.Should().BeFalse();
    }

    [Fact]
    public void HandleCommand_UnknownCode_IsIgnored()
    {
        var hold = new ExecutionDispatchHold(new ManualClock());
        hold.Hold();

        hold.HandleCommand(128);

        hold.IsHeld.Should().BeTrue();
    }

    // The Switcher has no reference to the API and keeps its own copy of the contract.
    [Fact]
    public void SwitcherContract_MatchesTheService()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepoRoot(), "src", "NodePilot.Switcher", "Services", "NodePilotDispatchHold.cs"));

        Match(source, @"StartArgument\s*=\s*""([^""]+)""").Should().Be(ExecutionDispatchHold.StartArgument);
        Match(source, @"ExtendCommand\s*=\s*(\d+)").Should().Be(ExecutionDispatchHold.ExtendCommand.ToString());
        Match(source, @"ReleaseCommand\s*=\s*(\d+)").Should().Be(ExecutionDispatchHold.ReleaseCommand.ToString());
        Match(source, @"Lease\s*=\s*TimeSpan\.FromSeconds\((\d+)\)")
            .Should().Be(ExecutionDispatchHold.Lease.TotalSeconds.ToString());
    }

    private static string Match(string source, string pattern)
    {
        var match = Regex.Match(source, pattern);
        match.Success.Should().BeTrue($"the Switcher declares {pattern}");
        return match.Groups[1].Value;
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "NodePilot.slnx")))
            directory = directory.Parent;
        if (directory is null)
            throw new InvalidOperationException($"Could not locate NodePilot.slnx walking up from {AppContext.BaseDirectory}");
        return directory.FullName;
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
