using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NodePilot.Api.Audit;
using NodePilot.Api.Controllers;
using NodePilot.Api.Dtos;
using NodePilot.Api.Security;
using NodePilot.Core.Audit;
using NodePilot.Core.Models;
using NodePilot.Data;
using NodePilot.Engine;
using NodePilot.TestCommons;
using Xunit;

namespace NodePilot.Api.Tests.Controllers;

/// <summary>A step test has no execution record, so its audit rows are the only trace of it.</summary>
public sealed class WorkflowStepTestAuditTests : IDisposable
{
    private const string PersistedTarget = "srv-persisted";

    private readonly Microsoft.Data.Sqlite.SqliteConnection _connection;
    private readonly NodePilotDbContext _db;
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Workflow _workflow;
    private readonly Mock<IStepTester> _stepTester = new();
    private List<string> _actionsWhenStepRan = [];

    public WorkflowStepTestAuditTests()
    {
        (_connection, _db) = TestDbFactory.CreateWithConnection();
        _workflow = new Workflow
        {
            Id = Guid.NewGuid(),
            Name = "nightly",
            DefinitionJson = JsonSerializer.Serialize(new
            {
                nodes = new[]
                {
                    new
                    {
                        id = "step-a",
                        type = "activity",
                        data = new
                        {
                            activityType = "runScript",
                            targetMachineId = PersistedTarget,
                            config = new { script = "Get-Date" },
                        },
                    },
                },
                edges = Array.Empty<object>(),
            }),
            CheckedOutByUserId = _userId,
            CheckedOutAt = DateTime.UtcNow,
        };
        _db.Workflows.Add(_workflow);
        _db.SaveChanges();
    }

    [Fact]
    public async Task TestStep_StepOverride_RecordsWhatRunsBeforeItRuns()
    {
        StepTesterReturnsSuccess();
        var credentialId = Guid.NewGuid();
        var request = new StepTestRequest(StepOverride: JsonSerializer.SerializeToElement(new
        {
            activityType = "serviceManagement",
            targetMachineId = "srv-override",
            credentialId = credentialId.ToString(),
            config = new { serviceName = "Spooler", action = "stop" },
        }));

        await NewController().TestStep(_workflow.Id, "step-a", request, TestContext.Current.CancellationToken);

        _actionsWhenStepRan.Should().Equal(AuditActions.WorkflowStepTestAttempted);
        var row = await AttemptedRowAsync();
        row.UserId.Should().Be(_userId);
        row.ResourceId.Should().Be(_workflow.Id);
        var details = JsonDocument.Parse(row.Details!).RootElement;
        details.GetProperty("stepId").GetString().Should().Be("step-a");
        details.GetProperty("override").GetBoolean().Should().BeTrue();
        details.GetProperty("activityType").GetString().Should().Be("serviceManagement");
        details.GetProperty("target").GetString().Should().Be("srv-override");
        details.GetProperty("credentialId").GetString().Should().Be(credentialId.ToString());
        details.GetProperty("configSha256").GetString().Should().MatchRegex("^[0-9a-f]{64}$");
        row.Details.Should().NotContain("Spooler", "the config is recorded as a hash only");
    }

    [Fact]
    public async Task TestStep_PersistedStep_RecordsStoredTargetAndKeepsOutcomeRow()
    {
        StepTesterReturnsSuccess();

        await NewController().TestStep(_workflow.Id, "step-a", null, TestContext.Current.CancellationToken);

        var details = JsonDocument.Parse((await AttemptedRowAsync()).Details!).RootElement;
        details.GetProperty("override").GetBoolean().Should().BeFalse();
        details.GetProperty("activityType").GetString().Should().Be("runScript");
        details.GetProperty("target").GetString().Should().Be(PersistedTarget);

        var outcome = await _db.AuditLog.AsNoTracking()
            .SingleAsync(a => a.Action == AuditActions.WorkflowStepTested, TestContext.Current.CancellationToken);
        JsonDocument.Parse(outcome.Details!).RootElement.EnumerateObject().Select(p => p.Name)
            .Should().Equal("stepId", "success", "durationMs");
    }

    [Fact]
    public async Task TestStep_ClientDisconnectsWhileStepRuns_KeepsBothRows()
    {
        using var request = new CancellationTokenSource();
        SetupStepTester(() =>
        {
            request.Cancel();
            return new StepTestResult(false, null, "Step test timed out after 60 seconds.", [], 1, "Timeout");
        });

        await NewController().TestStep(_workflow.Id, "step-a", null, request.Token);

        (await RecordedActionsAsync()).Should().BeEquivalentTo(
            AuditActions.WorkflowStepTestAttempted, AuditActions.WorkflowStepTested);
    }

    [Fact]
    public async Task TestStep_RunIsAborted_KeepsAttemptedRow()
    {
        SetupStepTester(() => throw new OperationCanceledException());

        var act = () => NewController().TestStep(_workflow.Id, "step-a", null, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await RecordedActionsAsync()).Should().Equal(AuditActions.WorkflowStepTestAttempted);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private void StepTesterReturnsSuccess()
        => SetupStepTester(() => new StepTestResult(true, "ok", null, [], 1, null));

    private void SetupStepTester(Func<StepTestResult> run)
        => _stepTester
            .Setup(x => x.TestStepAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<StepTestAuthorizationSnapshot>(),
                It.IsAny<Dictionary<string, string>?>(),
                It.IsAny<JsonElement?>(), It.IsAny<CancellationToken>(), It.IsAny<JsonElement?>()))
            .Returns(async () =>
            {
                _actionsWhenStepRan = await RecordedActionsAsync();
                return run();
            });

    private Task<List<string>> RecordedActionsAsync()
        => _db.AuditLog.AsNoTracking().Select(a => a.Action).ToListAsync(CancellationToken.None);

    private Task<AuditLogEntry> AttemptedRowAsync()
        => _db.AuditLog.AsNoTracking().SingleAsync(
            a => a.Action == AuditActions.WorkflowStepTestAttempted, CancellationToken.None);

    private WorkflowEditingController NewController()
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, _userId.ToString()),
                new Claim(ClaimTypes.Name, "admin"),
                new Claim(ClaimTypes.Role, "Admin"),
            ], "test")),
        };
        return new WorkflowEditingController(
            _db,
            NullLogger<WorkflowEditingController>.Instance,
            new AuditWriter(_db, new HttpContextAccessor { HttpContext = httpContext }, NullLogger<AuditWriter>.Instance),
            new ResourceAuthorizationService(_db),
            _stepTester.Object,
            Mock.Of<IStepTestContextProvider>(),
            WorkflowControllerHarnessFactory.VersionDefinitions())
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}
