using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using NodePilot.Core.Enums;
using NodePilot.Core.Interfaces;
using NodePilot.Core.Models;
using NodePilot.Engine.Debug;
using NodePilot.Engine.Security;
using NodePilot.Engine.Tests.Helpers;
using Xunit;

namespace NodePilot.Engine.Tests.Debug;

public class DebugCoordinatorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pause_IsResumableAsSoonAsItBecomesVisible(bool resumeFromPersistence)
    {
        await using var db = TestDbContext.Create();
        using var cancellation = new CancellationTokenSource();
        var (execution, step, node) = await SeedAsync(db);
        var handle = new DebugHandle();
        var notifier = new Mock<IExecutionNotifier>();
        bool? accepted = null;
        void Resume()
        {
            accepted = handle.Resume(node.Id, new ResumeRequest(ResumeCommand.Continue, null));
            // Baseline must finish deterministically even when the early command is lost.
            if (accepted == false) cancellation.Cancel();
        }
        if (resumeFromPersistence)
            db.SavedChanges += (_, _) => { if (step.Status == ExecutionStatus.Paused) Resume(); };
        else
            notifier.Setup(n => n.StepPausedAsync(execution.Id, execution.WorkflowId, node.Id,
                    It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<DateTime>(), It.IsAny<string>()))
                .Callback(Resume).Returns(Task.CompletedTask);
        var coordinator = new DebugCoordinator(new OutputRedactor(null), notifier.Object);
        try
        {
            await coordinator.HandlePauseAsync(execution, node, step, db, new(), handle,
                cancellation, cancellation.Token);
        }
        catch (OperationCanceledException) when (accepted == false) { }

        accepted.Should().BeTrue("a persisted or announced pause must already accept its resume command");
        step.Status.Should().Be(ExecutionStatus.Running);
        handle.PendingSteps.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pause_NotificationFailureOrCancellation_RemovesPendingContinuation(bool cancel)
    {
        await using var db = TestDbContext.Create();
        using var cancellation = new CancellationTokenSource();
        var (execution, step, node) = await SeedAsync(db);
        var handle = new DebugHandle();
        var notifier = new Mock<IExecutionNotifier>();
        notifier.Setup(n => n.StepPausedAsync(execution.Id, execution.WorkflowId, node.Id,
                It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<DateTime>(), It.IsAny<string>()))
            .Returns(() =>
            {
                if (!cancel) throw new InvalidOperationException("notification unavailable");
                cancellation.Cancel();
                return Task.CompletedTask;
            });
        var coordinator = new DebugCoordinator(new OutputRedactor(null), notifier.Object);
        var work = () => coordinator.HandlePauseAsync(execution, node, step, db, new(), handle,
            cancellation, cancellation.Token);
        if (cancel) await work.Should().ThrowAsync<OperationCanceledException>();
        else await work.Should().ThrowAsync<InvalidOperationException>();
        handle.PendingSteps.Should().BeEmpty();
    }

    [Theory]
    [InlineData("config")]
    [InlineData("operand")]
    [InlineData("target")]
    [InlineData("credential")]
    [InlineData("breakpointCondition")]
    public async Task HandlePauseAsync_GlobalsInSnapshot_KeepsOnlyReferencedOnesAndMasksSecrets(string referenceSite)
    {
        await using var db = TestDbContext.Create();
        using var cancellation = new CancellationTokenSource();
        var (execution, step, node) = await SeedAsync(db);
        // Lower case on purpose: the step variables dict and runScript resolution ignore case.
        const string templates = "{{globals.region}} {{globals.billing}}";
        switch (referenceSite)
        {
            case "config":
                node.Data.Config = JsonDocument.Parse($$"""{"script":"{{templates}}"}""").RootElement.Clone();
                break;
            case "operand":
                node.Data.Config = JsonDocument.Parse("""
                    {"rules":[{"left":{"kind":"variable","source":"global","name":"region"}},
                              {"left":{"kind":"variable","source":"global","name":"billing"}}]}
                    """).RootElement.Clone();
                break;
            case "target": node.Data.TargetMachineRaw = templates; break;
            case "credential": node.Data.CredentialRaw = templates; break;
            case "breakpointCondition": node.Data.BreakpointCondition = templates; break;
        }
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["globals.Region"] = "eu-west",
            // Opaque values no redaction pattern recognizes: only the classification masks them.
            ["globals.Billing"] = "opaque-billing-value",
            ["globals.Unrelated"] = "opaque-unrelated-value",
            ["globals.UnrelatedPlain"] = "unreferenced-plain-value",
            ["manual.server"] = "web01",
        };
        var handle = new DebugHandle
        {
            SecretGlobalNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Billing", "Unrelated" },
        };
        IReadOnlyDictionary<string, string>? live = null, polled = null, persisted = null;
        var notifier = new Mock<IExecutionNotifier>();
        notifier.Setup(n => n.StepPausedAsync(execution.Id, execution.WorkflowId, node.Id,
                It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<DateTime>(), It.IsAny<string>()))
            .Callback<Guid, Guid, string, string?, IReadOnlyDictionary<string, string>, DateTime, string>(
                (_, _, _, _, values, _, _) =>
                {
                    live = new Dictionary<string, string>(values);
                    polled = handle.PausedSnapshots.Single().Variables;
                    var row = db.StepExecutions.AsNoTracking().Single(s => s.Id == step.Id);
                    persisted = JsonSerializer.Deserialize<Dictionary<string, string>>(row.VariablesSnapshot!);
                    handle.Resume(node.Id, new ResumeRequest(ResumeCommand.Continue, null));
                })
            .Returns(Task.CompletedTask);
        var coordinator = new DebugCoordinator(new OutputRedactor(null), notifier.Object);

        await coordinator.HandlePauseAsync(execution, node, step, db, variables, handle,
            cancellation, cancellation.Token);

        var expected = new Dictionary<string, string>
        {
            ["globals.Region"] = "eu-west",
            ["globals.Billing"] = OutputRedactor.Placeholder,
            ["manual.server"] = "web01",
        };
        persisted.Should().BeEquivalentTo(expected, "the execution history must not hold other globals or secret values");
        live.Should().BeEquivalentTo(expected, "the SignalR pause event must match the stored snapshot");
        polled.Should().BeEquivalentTo(expected, "the paused-steps endpoint must match the stored snapshot");
        variables["globals.Billing"].Should().Be("opaque-billing-value", "the step itself still runs with the real value");
        (await db.StepExecutions.AsNoTracking().SingleAsync(s => s.Id == step.Id, TestContext.Current.CancellationToken)).VariablesSnapshot
            .Should().BeNull("the snapshot only serves the live pause");
    }

    private static async Task<(WorkflowExecution, StepExecution, WorkflowNode)> SeedAsync(NodePilot.Data.NodePilotDbContext db)
    {
        var workflow = new Workflow { Id = Guid.NewGuid(), Name = "Debug lifecycle", DefinitionJson = "{}" };
        var execution = new WorkflowExecution
        {
            Id = Guid.NewGuid(), WorkflowId = workflow.Id, Status = ExecutionStatus.Running,
            StartedAt = DateTime.UtcNow, TriggeredBy = "debug",
        };
        var step = new StepExecution
        {
            Id = Guid.NewGuid(), WorkflowExecutionId = execution.Id, StepId = "script",
            StepType = "runScript", Status = ExecutionStatus.Running, StartedAt = DateTime.UtcNow,
        };
        db.AddRange(workflow, execution, step);
        await db.SaveChangesAsync();
        return (execution, step, new WorkflowNode { Id = step.StepId, Type = step.StepType, Data = new() });
    }
}
