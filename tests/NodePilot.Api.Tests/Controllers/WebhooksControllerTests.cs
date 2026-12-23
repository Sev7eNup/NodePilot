using System.Data.Common;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NodePilot.Core.Audit;
using NodePilot.Api.Controllers;
using NodePilot.Api.ExecutionDispatch;
using NodePilot.Api.Security;
using NodePilot.Core.Models;
using NodePilot.Data;
using NodePilot.Engine.Security;
using NodePilot.Api.Tests.TestSupport;
using Xunit;

namespace NodePilot.Api.Tests.Controllers;

public class WebhooksControllerTests
{
    private static NodePilotDbContext CreateContext() => NodePilot.TestCommons.TestDbFactory.Create();

    private static WebhooksController CreateController(
        NodePilotDbContext db,
        string method = "POST",
        string body = "",
        IDictionary<string, string>? headers = null,
        IDictionary<string, string?>? configValues = null,
        byte[]? bodyBytes = null,
        IAuditWriter? audit = null,
        NodePilot.Core.Interfaces.IMaintenanceWindowEvaluator? maintenance = null,
        string requestPath = "/api/webhooks/Signed/hook",
        string queryString = "")
    {
        var scopeFactory = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var configBuilder = new ConfigurationBuilder();
        if (configValues is not null) configBuilder.AddInMemoryCollection(configValues);
        var config = configBuilder.Build();

        // Since the execution-dispatch redesign, WebhooksController routes through
        // ExecutionDispatchService (persists a Pending row and durable intent atomically). Tests exercise
        // the same admission path without running a background worker, so only persistence
        // and auditing are verified.
        var dispatchService = new ExecutionDispatchService(
            db,
            scopeFactory,
            new OutputRedactor(config),
            new NodePilot.Engine.Cluster.SingleNodeClusterStateProvider(),
            NodePilot.TestCommons.StubMaintenanceWindowEvaluator.AllowAll,
            new NodePilot.Engine.Activities.InMemoryWorkflowConcurrencyGate(),
            NullLogger<ExecutionDispatchService>.Instance);

        var controller = new WebhooksController(
            db, dispatchService, NullLogger<WebhooksController>.Instance, config,
            audit ?? NoopAuditWriter.Instance,
            maintenance ?? NodePilot.TestCommons.StubMaintenanceWindowEvaluator.AllowAll);

        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Method = method;
        httpCtx.Request.Path = requestPath;
        httpCtx.Request.QueryString = new QueryString(queryString);
        httpCtx.Request.Body = new MemoryStream(bodyBytes ?? Encoding.UTF8.GetBytes(body));
        if (headers is not null)
        {
            foreach (var (k, v) in headers) httpCtx.Request.Headers[k] = v;
        }

        controller.ControllerContext = new ControllerContext { HttpContext = httpCtx };
        return controller;
    }

    private const string WebhookDefinition = """
    {
      "nodes": [
        { "id": "t1", "data": { "activityType": "webhookTrigger", "config": { "path": "hook", "method": "POST", "secret": "s3cret" } } }
      ]
    }
    """;

    [Fact]
    public async Task Hit_SharedSecret_DropsUnknownHeadersAndRedactsCredentialQueryInHistory()
    {
        await using var db = CreateContext();
        var workflow = new Workflow { Id = Guid.NewGuid(), Name = "Safe", DefinitionJson = WebhookDefinition };
        db.Workflows.Add(workflow);
        await db.SaveChangesAsync();

        var controller = CreateController(db,
            headers: new Dictionary<string, string>
            {
                ["X-Webhook-Secret"] = "s3cret",
                ["X-Auth"] = "synthetic-opaque-credential",
                ["X-Vendor-Key"] = "synthetic-opaque-credential",
                ["X-Event-Type"] = "issue.opened",
            },
            queryString: "?sig=synthetic-opaque-credential&role=admin");

        (await controller.Hit("Safe", "hook", CancellationToken.None)).Should().BeOfType<AcceptedResult>();

        var row = await db.WorkflowExecutions.SingleAsync();
        var inputs = JsonSerializer.Deserialize<Dictionary<string, string>>(row.InputParametersJson!)!;
        inputs.Should().NotContainKey("webhookHeader_X-Auth").And.NotContainKey("webhookHeader_X-Vendor-Key");
        inputs["webhookHeader_X-Event-Type"].Should().Be("issue.opened");
        inputs["webhookQuery_sig"].Should().Be(OutputRedactor.Placeholder);
        inputs["webhookQuery_role"].Should().Be("admin");
        row.InputParametersJson.Should().NotContain("synthetic-opaque-credential");

        // The protected dispatch intent still carries the original query value to runtime steps.
        var pending = await db.ExecutionDispatchOutbox.SingleAsync();
        var raw = new NodePilot.Data.Security.DpapiSecretProtector(
            System.Security.Cryptography.DataProtectionScope.CurrentUser)
            .Unprotect(pending.ProtectedParameters!);
        JsonSerializer.Deserialize<Dictionary<string, string>>(raw)!["webhookQuery_sig"]
            .Should().Be("synthetic-opaque-credential");
    }

    [Fact]
    public async Task Hit_WorkflowNotFound_Returns404()
    {
        var db = CreateContext();
        var controller = CreateController(db);

        var result = await controller.Hit("unknown-workflow", null, CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Hit_WorkflowDisabled_ReturnsNotFound()
    {
        var db = CreateContext();
        var wf = new Workflow { Id = Guid.NewGuid(), Name = "Disabled", DefinitionJson = WebhookDefinition, IsEnabled = false };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var controller = CreateController(db);
        var result = await controller.Hit("Disabled", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Hit_BlockedByMaintenanceWindow_HiddenReject()
    {
        var db = CreateContext();
        var wf = new Workflow { Id = Guid.NewGuid(), Name = "Gated", DefinitionJson = WebhookDefinition, IsEnabled = true };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        // Valid secret so we pass the secret + enabled checks and actually reach the maintenance
        // gate; the window then blocks and we expect the uniform hidden 404 (anti-enumeration).
        var controller = CreateController(db, body: "{}",
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "s3cret" },
            maintenance: NodePilot.TestCommons.StubMaintenanceWindowEvaluator.Blocking("PatchWindow"));

        var result = await controller.Hit("Gated", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
        (await db.WorkflowExecutions.CountAsync()).Should().Be(0, "a blocked webhook must not create an execution row");
    }

    [Fact]
    public async Task Hit_NoWebhookTriggerNode_ReturnsNotFound()
    {
        var db = CreateContext();
        var wf = new Workflow
        {
            Id = Guid.NewGuid(),
            Name = "NoTrigger",
            DefinitionJson = "{\"nodes\":[{\"id\":\"s1\",\"data\":{\"activityType\":\"runScript\"}}]}",
        };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var controller = CreateController(db);
        var result = await controller.Hit("NoTrigger", null, CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Hit_DisabledWebhookTriggerNode_ReturnsNotFound()
    {
        const string disabledWebhookDefinition = """
        {
          "nodes": [
            { "id": "t1", "data": { "activityType": "webhookTrigger", "disabled": true, "config": { "path": "hook", "method": "POST", "secret": "s3cret" } } }
          ]
        }
        """;
        var db = CreateContext();
        var wf = new Workflow { Id = Guid.NewGuid(), Name = "DisabledTrigger", DefinitionJson = disabledWebhookDefinition };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var controller = CreateController(db,
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "s3cret" });
        var result = await controller.Hit("DisabledTrigger", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Hit_PathMismatch_Returns404()
    {
        var db = CreateContext();
        var wf = new Workflow { Id = Guid.NewGuid(), Name = "Wf", DefinitionJson = WebhookDefinition };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var controller = CreateController(db, headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "s3cret" });

        var result = await controller.Hit("Wf", "wrong-path", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Hit_MethodMismatch_ReturnsNotFound()
    {
        var db = CreateContext();
        var wf = new Workflow { Id = Guid.NewGuid(), Name = "Wf", DefinitionJson = WebhookDefinition };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var controller = CreateController(db, method: "GET",
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "s3cret" });

        var result = await controller.Hit("Wf", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Hit_MissingSecret_ReturnsNotFound()
    {
        var db = CreateContext();
        var wf = new Workflow { Id = Guid.NewGuid(), Name = "Wf", DefinitionJson = WebhookDefinition };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var controller = CreateController(db);
        var result = await controller.Hit("Wf", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Hit_WrongSecret_ReturnsNotFound()
    {
        var db = CreateContext();
        var wf = new Workflow { Id = Guid.NewGuid(), Name = "Wf", DefinitionJson = WebhookDefinition };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var controller = CreateController(db,
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "wrong" });

        var result = await controller.Hit("Wf", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"signatureMode\": \"header\",")]
    public async Task Hit_SecretIsTheExportMask_IsRejectedEvenWhenTheMaskIsPresented(string mode)
    {
        var db = CreateContext();
        var wf = new Workflow
        {
            Id = Guid.NewGuid(), Name = "Wf", IsEnabled = true,
            DefinitionJson = WebhookDefinition.Replace("\"secret\": \"s3cret\"", mode + " \"secret\": \"***\""),
        };
        wf.DefinitionJson.Should().Contain("\"***\"");
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var controller = CreateController(db,
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "***" });

        var result = await controller.Hit("Wf", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
        (await db.WorkflowExecutions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Hit_WrongSecretOfDifferentLength_ReturnsNotFound()
    {
        // Regression: FixedTimeEquals returns false for length-mismatch without throwing.
        var db = CreateContext();
        var wf = new Workflow { Id = Guid.NewGuid(), Name = "Wf", DefinitionJson = WebhookDefinition };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var controller = CreateController(db,
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "x" });

        var result = await controller.Hit("Wf", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Hit_HappyPath_Returns202Accepted()
    {
        // Happy-path coverage gap: prior tests only exercise rejection branches. This pins
        // the success path so a regression in routing/secret/method matching surfaces here
        // before it ships.
        var db = CreateContext();
        var wfId = Guid.NewGuid();
        var wf = new Workflow { Id = wfId, Name = "Wf", DefinitionJson = WebhookDefinition };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var controller = CreateController(db,
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "s3cret" });

        var result = await controller.Hit("Wf", "hook", CancellationToken.None);

        var accepted = result.Should().BeOfType<AcceptedResult>().Subject;
        accepted.StatusCode.Should().Be(StatusCodes.Status202Accepted);
    }

    [Fact]
    public async Task Hit_WorkflowFoundByGuid_Returns202()
    {
        var db = CreateContext();
        var wfId = Guid.NewGuid();
        var wf = new Workflow { Id = wfId, Name = "ByGuid", DefinitionJson = WebhookDefinition };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var controller = CreateController(db,
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "s3cret" });

        // Lookup-by-Guid path is a separate code branch from name-lookup and was uncovered.
        var result = await controller.Hit(wfId.ToString(), "hook", CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>();
    }

    private const string WebhookDefinitionNoSecret = """
    {
      "nodes": [
        { "id": "t1", "data": { "activityType": "webhookTrigger", "config": { "path": "hook", "method": "POST" } } }
      ]
    }
    """;

    [Fact]
    public async Task Hit_NoSecretConfigured_RequireSecretExplicitlyFalse_StillFires()
    {
        // Dev-mode escape hatch (mirrors appsettings.Development.json): an explicit
        // Webhook:RequireSecret=false lets secret-less webhooks fire so workflow authors
        // can iterate locally without standing up a secret. The warning log still emits.
        var db = CreateContext();
        var wf = new Workflow { Id = Guid.NewGuid(), Name = "OpenWf", DefinitionJson = WebhookDefinitionNoSecret };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var controller = CreateController(db,
            configValues: new Dictionary<string, string?> { ["Webhook:RequireSecret"] = "false" });

        var result = await controller.Hit("OpenWf", "hook", CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>();
    }

    [Fact]
    public async Task Hit_NoSecretConfigured_DefaultPolicy_Returns403()
    {
        // A missing Webhook:RequireSecret setting defaults to true. Operators must
        // explicitly disable it to allow webhook nodes without a secret.
        var db = CreateContext();
        var wf = new Workflow { Id = Guid.NewGuid(), Name = "OpenWf", DefinitionJson = WebhookDefinitionNoSecret };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var controller = CreateController(db);

        var result = await controller.Hit("OpenWf", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Hit_NoSecretConfigured_RequireSecretTrue_Returns403()
    {
        // Explicit strict mode rejects secretless webhooks across the deployment.
        var db = CreateContext();
        var wf = new Workflow { Id = Guid.NewGuid(), Name = "OpenWf", DefinitionJson = WebhookDefinitionNoSecret };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var controller = CreateController(db,
            configValues: new Dictionary<string, string?> { ["Webhook:RequireSecret"] = "true" });

        var result = await controller.Hit("OpenWf", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Hit_InvalidUtf8Body_Returns400BadRequest()
    {
        // Security-audit finding M-13: the controller reads the body with
        // throwOnInvalidBytes=true so an attacker cannot smuggle malformed multi-byte
        // sequences into workflow variables. Invalid UTF-8 must surface as a clean 400, not a 5xx.
        var db = CreateContext();
        var wf = new Workflow { Id = Guid.NewGuid(), Name = "Wf", DefinitionJson = WebhookDefinition };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        // 0xFF is invalid as a UTF-8 lead byte.
        var invalidUtf8 = new byte[] { 0xFF, 0xFE, 0xFD };
        var controller = CreateController(db,
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "s3cret" },
            bodyBytes: invalidUtf8);

        var result = await controller.Hit("Wf", "hook", CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Hit_GetMethod_DoesNotReadBody_StillFires()
    {
        // Security-audit finding M-13: GET/HEAD/DELETE skip the body read entirely. A
        // controller that always reads the body would burn a worker on a zero-byte read for
        // these methods. We verify GET still goes through to 202 even with no body present.
        const string getDefinition = """
        {
          "nodes": [
            { "id": "t1", "data": { "activityType": "webhookTrigger", "config": { "path": "hook", "method": "GET", "secret": "s3cret" } } }
          ]
        }
        """;
        var db = CreateContext();
        var wf = new Workflow { Id = Guid.NewGuid(), Name = "GetWf", DefinitionJson = getDefinition };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var controller = CreateController(db, method: "GET",
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "s3cret" });

        var result = await controller.Hit("GetWf", "hook", CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>();
    }

    [Fact]
    public async Task Hit_HappyPath_WritesWebhookTriggeredAudit()
    {
        // Anonymous webhook fires must leave an audit trail. The audit row carries the
        // workflow id, path, method and body size so post-incident forensics can map a
        // suspicious run back to its triggering request even though the caller is anonymous.
        var db = CreateContext();
        var wfId = Guid.NewGuid();
        var wf = new Workflow { Id = wfId, Name = "AuditedWebhook", DefinitionJson = WebhookDefinition };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var audit = new CapturingAuditWriter();
        var controller = CreateController(db, body: "payload",
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "s3cret" },
            audit: audit);

        var result = await controller.Hit("AuditedWebhook", "hook", CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>();
        var call = audit.Calls.Should().ContainSingle(c => c.Action == "WEBHOOK_TRIGGERED").Subject;
        call.ResourceType.Should().Be("Workflow");
        call.ResourceId.Should().Be(wfId);
        call.Details.Should().Contain("\"workflowName\":\"AuditedWebhook\"");
        call.Details.Should().Contain("\"path\":\"hook\"");
        call.Details.Should().Contain("\"method\":\"POST\"");
        call.Details.Should().Contain("\"hasSecret\":true");
        call.Details.Should().Contain("\"bodyChars\":7");
    }

    [Fact]
    public async Task Hit_RejectedRequest_DoesNotEmitAudit()
    {
        // Path/method probing must NOT inflate the audit log — only successful fires get
        // an audit row. Rejection paths still record metrics for monitoring.
        var db = CreateContext();
        var wf = new Workflow { Id = Guid.NewGuid(), Name = "Wf", DefinitionJson = WebhookDefinition };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var audit = new CapturingAuditWriter();
        var controller = CreateController(db,
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "wrong" },
            audit: audit);

        var result = await controller.Hit("Wf", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
        audit.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Hit_PathWithLeadingSlash_StillMatches()
    {
        // The controller normalises both expected and actual paths via TrimStart('/'), so
        // a definition saying "/hook" must match an incoming "hook" and vice versa.
        const string slashDefinition = """
        {
          "nodes": [
            { "id": "t1", "data": { "activityType": "webhookTrigger", "config": { "path": "/hook", "method": "POST", "secret": "s3cret" } } }
          ]
        }
        """;
        var db = CreateContext();
        var wf = new Workflow { Id = Guid.NewGuid(), Name = "Wf", DefinitionJson = slashDefinition };
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var controller = CreateController(db,
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "s3cret" });

        var result = await controller.Hit("Wf", "hook", CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>();
    }

    [Fact]
    public async Task Hit_AcceptedResponse_PersistsPendingExecutionRow_BeforeReturning()
    {
        // Contract from the execution-dispatch redesign: webhook returns 202 only after a
        // Pending WorkflowExecution row has been persisted. This is what makes the trigger
        // crash-recoverable: if the
        // leader dies between the 202 and the engine actually starting the run, the
        // failover-recovery sweep can promote the orphan Pending row to Cancelled and the
        // external caller sees the failure mode via GET /executions/{id}.
        var db = CreateContext();
        var wfId = Guid.NewGuid();
        db.Workflows.Add(new Workflow { Id = wfId, Name = "Persist", DefinitionJson = WebhookDefinition });
        await db.SaveChangesAsync();

        var controller = CreateController(db,
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "s3cret" });

        var result = await controller.Hit("Persist", "hook", CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>();
        var row = await db.WorkflowExecutions.SingleAsync(e => e.WorkflowId == wfId);
        row.TriggeredBy.Should().Be("webhook");
        row.Status.Should().BeOneOf(NodePilot.Core.Enums.ExecutionStatus.Pending,
            NodePilot.Core.Enums.ExecutionStatus.Running,
            NodePilot.Core.Enums.ExecutionStatus.Succeeded,
            NodePilot.Core.Enums.ExecutionStatus.Failed,
            NodePilot.Core.Enums.ExecutionStatus.Cancelled);

        // Body of the AcceptedResult should also expose the executionId so callers can poll.
        var accepted = (AcceptedResult)result;
        accepted.Value.Should().NotBeNull();
        var bodyType = accepted.Value!.GetType();
        var executionIdProp = bodyType.GetProperty("executionId");
        executionIdProp.Should().NotBeNull("Step-5b adds executionId to the accepted response body");
        executionIdProp!.GetValue(accepted.Value).Should().Be(row.Id);
    }

    // ---- Several webhook nodes in one workflow ---------------------------------

    private const string SecondHmacSecret = "fedcba9876543210fedcba9876543210";

    private const string SeveralWebhooksDefinition = """
    {
      "nodes": [
        { "id": "off", "data": { "activityType": "webhookTrigger", "disabled": true, "config": { "path": "off", "secret": "s-off" } } },
        { "id": "t1", "data": { "activityType": "webhookTrigger", "config": { "path": "orders", "method": "POST", "secret": "s-orders",
            "fieldMappings": [ { "name": "id", "path": "$.orderId" } ] } } },
        { "id": "t2", "data": { "activityType": "webhookTrigger", "config": { "path": "tickets", "method": "POST", "secret": "s-tickets",
            "fieldMappings": [ { "name": "id", "path": "$.ticketId" } ] } } },
        { "id": "t3", "data": { "activityType": "webhookTrigger", "config": { "path": "orders", "method": "GET", "secret": "s-get" } } },
        { "id": "t4", "data": { "activityType": "webhookTrigger", "config": { "path": "orders", "method": "POST", "secret": "s-second" } } },
        { "id": "t5", "data": { "activityType": "webhookTrigger", "config": { "path": "signed", "method": "POST",
            "secret": "0123456789abcdef0123456789abcdef", "signatureMode": "nodepilot-hmac-v2" } } },
        { "id": "t6", "data": { "activityType": "webhookTrigger", "config": { "path": "signed", "method": "POST",
            "secret": "fedcba9876543210fedcba9876543210", "signatureMode": "nodepilot-hmac-v2" } } }
      ]
    }
    """;

    [Theory]
    [InlineData("orders", "POST", "s-orders", true)]
    [InlineData("tickets", "POST", "s-tickets", true)]
    [InlineData("orders", "GET", "s-get", true)]
    [InlineData("orders", "POST", "s-second", true)]
    // The secret of one node must not open another one.
    [InlineData("tickets", "POST", "s-orders", false)]
    [InlineData("orders", "GET", "s-orders", false)]
    [InlineData("orders", "POST", "s-tickets", false)]
    [InlineData("unknown", "POST", "s-orders", false)]
    [InlineData("tickets", "PUT", "s-tickets", false)]
    [InlineData("off", "POST", "s-off", false)]
    public async Task Hit_SeveralWebhookNodes_UsesTheNodeWhosePathMethodAndSecretMatch(
        string path, string method, string secret, bool accepted)
    {
        var db = CreateContext();
        db.Workflows.Add(new Workflow { Id = Guid.NewGuid(), Name = "Several", DefinitionJson = SeveralWebhooksDefinition });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var controller = CreateController(db, method: method,
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = secret });

        var result = await controller.Hit("Several", path, TestContext.Current.CancellationToken);

        if (accepted) result.Should().BeOfType<AcceptedResult>();
        else result.Should().NotBeOfType<AcceptedResult>();
        (await db.WorkflowExecutions.CountAsync(TestContext.Current.CancellationToken)).Should().Be(accepted ? 1 : 0);
    }

    [Theory]
    [InlineData("s-first", true)]
    [InlineData("wrong", false)]
    public async Task Hit_SecondNodeWithoutSecret_DoesNotAcceptWhatTheFirstNodeRejected(string secret, bool accepted)
    {
        var db = CreateContext();
        db.Workflows.Add(new Workflow { Id = Guid.NewGuid(), Name = "Open", DefinitionJson = """
        {
          "nodes": [
            { "id": "t1", "data": { "activityType": "webhookTrigger", "config": { "path": "hook", "secret": "s-first" } } },
            { "id": "t2", "data": { "activityType": "webhookTrigger", "config": { "path": "hook" } } }
          ]
        }
        """ });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var controller = CreateController(db,
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = secret },
            configValues: new Dictionary<string, string?> { ["Webhook:RequireSecret"] = "false" });

        var result = await controller.Hit("Open", "hook", TestContext.Current.CancellationToken);

        (result is AcceptedResult).Should().Be(accepted);
    }

    [Fact]
    public async Task Hit_SeveralWebhookNodes_AppliesTheFieldMappingsOfTheMatchingNode()
    {
        var db = CreateContext();
        db.Workflows.Add(new Workflow { Id = Guid.NewGuid(), Name = "Several", DefinitionJson = SeveralWebhooksDefinition });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var controller = CreateController(db, body: """{"orderId":"O-1","ticketId":"T-1"}""",
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "s-tickets" });

        await controller.Hit("Several", "tickets", TestContext.Current.CancellationToken);

        var execution = await db.WorkflowExecutions.SingleAsync(TestContext.Current.CancellationToken);
        JsonSerializer.Deserialize<Dictionary<string, string>>(execution.InputParametersJson!)!["id"].Should().Be("T-1");
    }

    [Fact]
    public async Task Hit_SecondHmacNodeOnTheSamePath_VerifiesTheSignatureOverTheWholeBody()
    {
        var db = CreateContext();
        db.Workflows.Add(new Workflow { Id = Guid.NewGuid(), Name = "Several", DefinitionJson = SeveralWebhooksDefinition });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        const string requestPath = "/api/webhooks/Several/signed";
        var body = Encoding.UTF8.GetBytes("""{"action":"opened"}""");
        var headers = SignedHeaders(body, secret: SecondHmacSecret, canonicalPath: requestPath);
        var controller = CreateController(db, bodyBytes: body, headers: headers, requestPath: requestPath);

        var result = await controller.Hit("Several", "signed", TestContext.Current.CancellationToken);

        result.Should().BeOfType<AcceptedResult>();
        var execution = await db.WorkflowExecutions.SingleAsync(TestContext.Current.CancellationToken);
        JsonSerializer.Deserialize<Dictionary<string, string>>(execution.InputParametersJson!)!["webhookBody"]
            .Should().Be("""{"action":"opened"}""");
    }

    // ---- NodePilot HMAC v2 verification ---------------------------------------

    private const string HmacSecret = "0123456789abcdef0123456789abcdef";

    private const string HmacWebhookDefinition = """
    {
      "nodes": [
        { "id": "t1", "data": { "activityType": "webhookTrigger", "config": {
            "path": "hook", "method": "POST", "secret": "0123456789abcdef0123456789abcdef",
            "signatureMode": "nodepilot-hmac-v2" } } }
      ]
    }
    """;

    private static string Sign(
        string secret,
        string timestamp,
        string deliveryId,
        byte[] body,
        string method = "POST",
        string canonicalPath = "/api/webhooks/Signed/hook",
        string canonicalQuery = "",
        string prefix = "sha256=")
    {
        var mac = WebhookHmacSecurity.ComputeMac(
            Encoding.UTF8.GetBytes(secret), timestamp, deliveryId,
            method, canonicalPath, canonicalQuery, body);
        return prefix + Convert.ToHexString(mac).ToLowerInvariant();
    }

    private static Dictionary<string, string> SignedHeaders(
        byte[] signedBody,
        string secret = HmacSecret,
        string signatureHeader = "X-NodePilot-Signature",
        string prefix = "sha256=",
        string? timestamp = null,
        string? deliveryId = null,
        string method = "POST",
        string canonicalPath = "/api/webhooks/Signed/hook",
        string canonicalQuery = "")
    {
        timestamp ??= DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        deliveryId ??= Guid.NewGuid().ToString("D");
        return new Dictionary<string, string>
        {
            [WebhookHmacSecurity.TimestampHeader] = timestamp,
            [WebhookHmacSecurity.DeliveryIdHeader] = deliveryId,
            [signatureHeader] = Sign(
                secret, timestamp, deliveryId, signedBody,
                method, canonicalPath, canonicalQuery, prefix),
        };
    }

    [Fact]
    public async Task Hit_ValidHmacSignature_Returns202()
    {
        var db = CreateContext();
        var workflowId = Guid.NewGuid();
        db.Workflows.Add(new Workflow { Id = workflowId, Name = "Signed", DefinitionJson = HmacWebhookDefinition });
        await db.SaveChangesAsync();

        var body = Encoding.UTF8.GetBytes("""{"action":"opened"}""");
        var headers = SignedHeaders(body);
        headers["X-Correlation-Id"] = "safe-operational-header";
        var controller = CreateController(db, bodyBytes: body, headers: headers);

        var result = await controller.Hit("Signed", "hook", CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>();
        var execution = await db.WorkflowExecutions.SingleAsync(x => x.WorkflowId == workflowId);
        var parameters = JsonSerializer.Deserialize<Dictionary<string, string>>(
            execution.InputParametersJson!)!;
        parameters.Should().NotContainKey("webhookHeader_X-Correlation-Id",
            "v2 does not authenticate arbitrary headers, so they cannot become workflow inputs");
        parameters.Should().NotContainKey("webhookHeader_X-NodePilot-Signature");
        parameters.Should().NotContainKey("webhookHeader_X-NodePilot-Timestamp");
        parameters.Should().NotContainKey("webhookHeader_X-NodePilot-Delivery-Id");
    }

    [Fact]
    public async Task Hit_InvalidHmacSignature_ReturnsHidden404()
    {
        var db = CreateContext();
        db.Workflows.Add(new Workflow { Id = Guid.NewGuid(), Name = "Signed", DefinitionJson = HmacWebhookDefinition });
        await db.SaveChangesAsync();

        var body = Encoding.UTF8.GetBytes("""{"action":"opened"}""");
        var controller = CreateController(db, bodyBytes: body,
            headers: SignedHeaders(body, secret: "wrong-key-wrong-key-wrong-key-xx"));

        var result = await controller.Hit("Signed", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>("bad signatures collapse into the uniform hidden 404");
        (await db.WorkflowExecutions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Hit_MissingSignatureHeader_ReturnsHidden404()
    {
        var db = CreateContext();
        db.Workflows.Add(new Workflow { Id = Guid.NewGuid(), Name = "Signed", DefinitionJson = HmacWebhookDefinition });
        await db.SaveChangesAsync();

        var body = Encoding.UTF8.GetBytes("{}");
        var headers = SignedHeaders(body);
        headers.Remove("X-NodePilot-Signature");
        var controller = CreateController(db, bodyBytes: body, headers: headers);

        var result = await controller.Hit("Signed", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Theory]
    [InlineData("X-NodePilot-Timestamp")]
    [InlineData("X-NodePilot-Delivery-Id")]
    public async Task Hit_MissingHmacFreshnessHeader_ReturnsHidden404(string missingHeader)
    {
        var db = CreateContext();
        db.Workflows.Add(new Workflow { Id = Guid.NewGuid(), Name = "Signed", DefinitionJson = HmacWebhookDefinition });
        await db.SaveChangesAsync();

        var body = Encoding.UTF8.GetBytes("{}");
        var headers = SignedHeaders(body);
        headers.Remove(missingHeader);

        var result = await CreateController(db, bodyBytes: body, headers: headers)
            .Hit("Signed", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
        (await db.IdempotencyKeys.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Hit_HmacTamperedBody_ReturnsHidden404()
    {
        // The signature is over the RAW bytes — flipping one body byte after signing must fail.
        var db = CreateContext();
        db.Workflows.Add(new Workflow { Id = Guid.NewGuid(), Name = "Signed", DefinitionJson = HmacWebhookDefinition });
        await db.SaveChangesAsync();

        var signedBody = Encoding.UTF8.GetBytes("""{"amount":100}""");
        var tampered = Encoding.UTF8.GetBytes("""{"amount":900}""");
        var controller = CreateController(db, bodyBytes: tampered,
            headers: SignedHeaders(signedBody));

        var result = await controller.Hit("Signed", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Hit_HmacSignedCanonicalQuery_IsForwarded()
    {
        var db = CreateContext();
        var workflowId = Guid.NewGuid();
        db.Workflows.Add(new Workflow { Id = workflowId, Name = "Signed", DefinitionJson = HmacWebhookDefinition });
        await db.SaveChangesAsync();

        var body = Encoding.UTF8.GetBytes("{}");
        var headers = SignedHeaders(
            body,
            canonicalQuery: "role=admin&tag=b&tag=a");
        var result = await CreateController(
                db,
                bodyBytes: body,
                headers: headers,
                queryString: "?tag=b&role=admin&tag=a")
            .Hit("Signed", "hook", CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>();
        var execution = await db.WorkflowExecutions.SingleAsync(x => x.WorkflowId == workflowId);
        var parameters = JsonSerializer.Deserialize<Dictionary<string, string>>(
            execution.InputParametersJson!)!;
        parameters["webhookQuery_role"].Should().Be("admin");
        parameters["webhookQuery_tag"].Should().Be("b,a");
    }

    [Fact]
    public async Task Hit_HmacSignatureDoesNotAuthenticateChangedQuery()
    {
        var db = CreateContext();
        db.Workflows.Add(new Workflow { Id = Guid.NewGuid(), Name = "Signed", DefinitionJson = HmacWebhookDefinition });
        await db.SaveChangesAsync();

        var body = Encoding.UTF8.GetBytes("{}");
        var headers = SignedHeaders(body, canonicalQuery: "role=viewer");
        var result = await CreateController(
                db,
                bodyBytes: body,
                headers: headers,
                queryString: "?role=admin")
            .Hit("Signed", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
        (await db.WorkflowExecutions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Hit_HmacSignatureBindsDuplicateQueryValueOrder()
    {
        var db = CreateContext();
        db.Workflows.Add(new Workflow { Id = Guid.NewGuid(), Name = "Signed", DefinitionJson = HmacWebhookDefinition });
        await db.SaveChangesAsync();

        var body = Encoding.UTF8.GetBytes("{}");
        var headers = SignedHeaders(body, canonicalQuery: "tag=a&tag=b");
        var result = await CreateController(
                db,
                bodyBytes: body,
                headers: headers,
                queryString: "?tag=b&tag=a")
            .Hit("Signed", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
        (await db.WorkflowExecutions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Hit_HmacQueryForwarding_IsStableForSanitizedKeyCollisions()
    {
        var db = CreateContext();
        var workflowId = Guid.NewGuid();
        db.Workflows.Add(new Workflow { Id = workflowId, Name = "Signed", DefinitionJson = HmacWebhookDefinition });
        await db.SaveChangesAsync();

        var body = Encoding.UTF8.GetBytes("{}");
        const string canonicalQuery = "a.b=dot&a_b=underscore";
        var result = await CreateController(
                db,
                bodyBytes: body,
                headers: SignedHeaders(body, canonicalQuery: canonicalQuery),
                queryString: "?a_b=underscore&a.b=dot")
            .Hit("Signed", "hook", CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>();
        var execution = await db.WorkflowExecutions.SingleAsync(x => x.WorkflowId == workflowId);
        var parameters = JsonSerializer.Deserialize<Dictionary<string, string>>(
            execution.InputParametersJson!)!;
        parameters["webhookQuery_a_b"].Should().Be("underscore",
            "v2 forwards query keys in deterministic order independent of their wire order");
    }

    [Fact]
    public async Task Hit_HmacSignatureDoesNotAuthenticateChangedMethodOrPath()
    {
        var body = Encoding.UTF8.GetBytes("{}");

        await using (var methodDb = CreateContext())
        {
            methodDb.Workflows.Add(new Workflow { Id = Guid.NewGuid(), Name = "Signed", DefinitionJson = HmacWebhookDefinition });
            await methodDb.SaveChangesAsync();
            var methodResult = await CreateController(
                    methodDb,
                    bodyBytes: body,
                    headers: SignedHeaders(body, method: "GET"))
                .Hit("Signed", "hook", CancellationToken.None);
            methodResult.Should().BeOfType<NotFoundObjectResult>();
        }

        await using (var pathDb = CreateContext())
        {
            pathDb.Workflows.Add(new Workflow { Id = Guid.NewGuid(), Name = "Signed", DefinitionJson = HmacWebhookDefinition });
            await pathDb.SaveChangesAsync();
            var pathResult = await CreateController(
                    pathDb,
                    bodyBytes: body,
                    headers: SignedHeaders(body, canonicalPath: "/api/webhooks/Other/hook"))
                .Hit("Signed", "hook", CancellationToken.None);
            pathResult.Should().BeOfType<NotFoundObjectResult>();
        }
    }

    [Fact]
    public async Task Hit_UppercaseHexSignature_Returns202()
    {
        // Hex casing carries no entropy — a PowerShell sender using BitConverter emits
        // uppercase digests and must not be rejected.
        var db = CreateContext();
        db.Workflows.Add(new Workflow { Id = Guid.NewGuid(), Name = "Signed", DefinitionJson = HmacWebhookDefinition });
        await db.SaveChangesAsync();

        var body = Encoding.UTF8.GetBytes("""{"action":"opened"}""");
        var headers = SignedHeaders(body);
        headers["X-NodePilot-Signature"] = headers["X-NodePilot-Signature"].ToUpperInvariant();
        var controller = CreateController(db, bodyBytes: body,
            headers: headers);

        var result = await controller.Hit("Signed", "hook", CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>();
    }

    [Fact]
    public async Task Hit_CustomSignatureHeaderAndPrefix_Returns202()
    {
        var db = CreateContext();
        const string def = """
        {
          "nodes": [
            { "id": "t1", "data": { "activityType": "webhookTrigger", "config": {
                "path": "hook", "method": "POST", "secret": "0123456789abcdef0123456789abcdef",
                "signatureMode": "nodepilot-hmac-v2",
                "signatureHeader": "X-Partner-Signature-256",
                "signaturePrefix": "sha256=" } } }
          ]
        }
        """;
        db.Workflows.Add(new Workflow { Id = Guid.NewGuid(), Name = "Partner", DefinitionJson = def });
        await db.SaveChangesAsync();

        var body = Encoding.UTF8.GetBytes("""{"ref":"refs/heads/main"}""");
        var controller = CreateController(db, bodyBytes: body,
            headers: SignedHeaders(
                body,
                signatureHeader: "X-Partner-Signature-256",
                canonicalPath: "/api/webhooks/Partner/hook"),
            requestPath: "/api/webhooks/Partner/hook");

        var result = await controller.Hit("Partner", "hook", CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>();
        var execution = await db.WorkflowExecutions.SingleAsync();
        var parameters = JsonSerializer.Deserialize<Dictionary<string, string>>(
            execution.InputParametersJson!)!;
        parameters.Should().NotContainKey("webhookHeader_X-Partner-Signature-256",
            "the configured signature header is credential material too");
    }

    [Fact]
    public async Task Hit_ReusedHmacDeliveryId_IsAtomicallyRejectedWithoutSecondExecution()
    {
        var db = CreateContext();
        var workflowId = Guid.NewGuid();
        db.Workflows.Add(new Workflow { Id = workflowId, Name = "Signed", DefinitionJson = HmacWebhookDefinition });
        await db.SaveChangesAsync();

        var body = Encoding.UTF8.GetBytes("""{"action":"opened"}""");
        var headers = SignedHeaders(body, deliveryId: "ef72c8bd-e863-4f6d-9b43-3f28d83c75f5");

        var first = await CreateController(db, bodyBytes: body, headers: headers)
            .Hit("Signed", "hook", CancellationToken.None);
        var replay = await CreateController(db, bodyBytes: body, headers: headers)
            .Hit("Signed", "hook", CancellationToken.None);

        first.Should().BeOfType<AcceptedResult>();
        replay.Should().BeOfType<NotFoundObjectResult>();
        (await db.WorkflowExecutions.CountAsync(x => x.WorkflowId == workflowId)).Should().Be(1);
        (await db.IdempotencyKeys.CountAsync(x => x.WorkflowId == workflowId
                                                  && x.ExecutionId == Guid.Empty)).Should().Be(1);
    }

    // Fails the first dispatch request while its transaction is open, as a short database problem would.
    private sealed class FailFirstDispatchInsert : DbCommandInterceptor
    {
        private bool _failed;

        private void Check(DbCommand command)
        {
            if (_failed || !command.CommandText.Contains("INSERT INTO \"ExecutionDispatchOutbox\"", StringComparison.Ordinal))
                return;
            _failed = true;
            throw new TimeoutException("synthetic admission failure");
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }
    }

    // Lets the first commit through, but reports a broken connection for it.
    private sealed class LoseFirstCommitAnswer : DbTransactionInterceptor
    {
        private bool _lost;

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (_lost) return Task.CompletedTask;
            _lost = true;
            throw new TimeoutException("synthetic lost commit answer");
        }
    }

    // SQLite has no retrying strategy of its own; PostgreSQL and SQL Server run with one.
    private sealed class RetryOnTimeout(Microsoft.EntityFrameworkCore.Storage.ExecutionStrategyDependencies dependencies)
        : Microsoft.EntityFrameworkCore.Storage.ExecutionStrategy(dependencies, maxRetryCount: 1, TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TimeoutException;
    }

    [Fact]
    public async Task Hit_CommitAnswerIsLost_ReportsTheAdmittedRunInsteadOfAReplay()
    {
        var (connection, seed) = NodePilot.TestCommons.TestDbFactory.CreateWithConnection();
        await using var ownedConnection = connection;
        await using var ownedSeed = seed;
        var workflowId = Guid.NewGuid();
        seed.Workflows.Add(new Workflow { Id = workflowId, Name = "Signed", DefinitionJson = HmacWebhookDefinition });
        await seed.SaveChangesAsync();

        var body = Encoding.UTF8.GetBytes("""{"action":"opened"}""");
        var headers = SignedHeaders(body, deliveryId: "0d0f3a52-0d7b-4a63-8a4c-5f7f7c1f1a10");
        await using var db = new NodePilotDbContext(new DbContextOptionsBuilder<NodePilotDbContext>()
            .UseSqlite(connection, sqlite => sqlite.ExecutionStrategy(d => new RetryOnTimeout(d)))
            .AddInterceptors(new LoseFirstCommitAnswer()).Options);

        var result = await CreateController(db, bodyBytes: body, headers: headers)
            .Hit("Signed", "hook", CancellationToken.None);

        var execution = await seed.WorkflowExecutions.SingleAsync(x => x.WorkflowId == workflowId);
        System.Text.Json.JsonSerializer.Serialize(result.Should().BeOfType<AcceptedResult>().Subject.Value)
            .Should().Contain(execution.Id.ToString());
        (await seed.ExecutionDispatchOutbox.CountAsync(x => x.WorkflowId == workflowId)).Should().Be(1);
        db.ChangeTracker.HasChanges().Should().BeFalse("a later save must not insert the same rows again");
        (await CreateController(seed, bodyBytes: body, headers: headers).Hit("Signed", "hook", CancellationToken.None))
            .Should().BeOfType<NotFoundObjectResult>("the delivery is used up");
    }

    [Fact]
    public async Task Hit_AdmissionFails_SameDeliveryCanBeSentAgainAndRunsOnce()
    {
        var (connection, seed) = NodePilot.TestCommons.TestDbFactory.CreateWithConnection();
        await using var ownedConnection = connection;
        await using var ownedSeed = seed;
        var workflowId = Guid.NewGuid();
        seed.Workflows.Add(new Workflow { Id = workflowId, Name = "Signed", DefinitionJson = HmacWebhookDefinition });
        await seed.SaveChangesAsync();
        var failure = new FailFirstDispatchInsert();

        var body = Encoding.UTF8.GetBytes("""{"action":"opened"}""");
        var headers = SignedHeaders(body, deliveryId: "b1f6c1a0-6a0e-4c0c-9f7e-7a1d0f0f3c55");
        async Task<IActionResult> SendAsync()
        {
            // Every request has its own context, as in the API.
            await using var db = new NodePilotDbContext(new DbContextOptionsBuilder<NodePilotDbContext>()
                .UseSqlite(connection).AddInterceptors(failure).Options);
            return await CreateController(db, bodyBytes: body, headers: headers)
                .Hit("Signed", "hook", CancellationToken.None);
        }

        (await SendAsync()).Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        (await seed.WorkflowExecutions.CountAsync()).Should().Be(0);
        (await seed.IdempotencyKeys.CountAsync()).Should().Be(0, "nothing was admitted, so nothing is used up");

        (await SendAsync()).Should().BeOfType<AcceptedResult>();
        (await SendAsync()).Should().BeOfType<NotFoundObjectResult>("the delivery was admitted by now");

        (await seed.WorkflowExecutions.CountAsync(x => x.WorkflowId == workflowId)).Should().Be(1);
        (await seed.ExecutionDispatchOutbox.CountAsync(x => x.WorkflowId == workflowId)).Should().Be(1);
    }

    [Fact]
    public async Task Hit_HmacSignatureDoesNotAuthenticateAChangedTimestamp()
    {
        var db = CreateContext();
        db.Workflows.Add(new Workflow { Id = Guid.NewGuid(), Name = "Signed", DefinitionJson = HmacWebhookDefinition });
        await db.SaveChangesAsync();

        var body = Encoding.UTF8.GetBytes("{}");
        var headers = SignedHeaders(body);
        headers[WebhookHmacSecurity.TimestampHeader] =
            (long.Parse(headers[WebhookHmacSecurity.TimestampHeader]) + 1).ToString();

        var result = await CreateController(db, bodyBytes: body, headers: headers)
            .Hit("Signed", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
        (await db.WorkflowExecutions.CountAsync()).Should().Be(0);
        (await db.IdempotencyKeys.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Hit_HmacTimestampOutsideFreshnessWindow_IsRejected()
    {
        var db = CreateContext();
        db.Workflows.Add(new Workflow { Id = Guid.NewGuid(), Name = "Signed", DefinitionJson = HmacWebhookDefinition });
        await db.SaveChangesAsync();

        var body = Encoding.UTF8.GetBytes("{}");
        var staleTimestamp = DateTimeOffset.UtcNow.AddMinutes(-6).ToUnixTimeSeconds().ToString();
        var headers = SignedHeaders(body, timestamp: staleTimestamp);

        var result = await CreateController(db, bodyBytes: body, headers: headers)
            .Hit("Signed", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
        (await db.WorkflowExecutions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Hit_LegacyUnversionedHmacMode_FailsClosedAtRuntime()
    {
        const string weakDefinition = """
        {
          "nodes": [
            { "id": "t1", "data": { "activityType": "webhookTrigger", "config": {
                "path": "hook", "method": "POST", "secret": "0123456789abcdef0123456789abcdef",
                "signatureMode": "hmac" } } }
          ]
        }
        """;
        var db = CreateContext();
        db.Workflows.Add(new Workflow { Id = Guid.NewGuid(), Name = "Legacy", DefinitionJson = weakDefinition });
        await db.SaveChangesAsync();

        var body = Encoding.UTF8.GetBytes("{}");
        var result = await CreateController(db, bodyBytes: body,
                headers: SignedHeaders(body))
            .Hit("Legacy", "hook", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
        (await db.WorkflowExecutions.CountAsync()).Should().Be(0);
    }

    // ---- JSONPath field mapping (fieldMappings) -------------------------------

    private const string MappingWebhookDefinition = """
    {
      "nodes": [
        { "id": "t1", "data": { "activityType": "webhookTrigger", "config": {
            "path": "hook", "method": "POST", "secret": "s3cret",
            "fieldMappings": [
              { "name": "ticketId", "path": "$.ticket.id" },
              { "name": "severity", "path": "$.ticket.severity" },
              { "name": "tags", "path": "$.ticket.tags" },
              { "name": "missing", "path": "$.does.not.exist" },
              { "name": "webhookBody", "path": "$.ticket.id" },
              { "name": "__callDepth", "path": "$.ticket.id" }
            ] } } }
      ]
    }
    """;

    [Fact]
    public async Task Hit_FieldMappings_InjectsMappedParameters()
    {
        var db = CreateContext();
        var wfId = Guid.NewGuid();
        db.Workflows.Add(new Workflow { Id = wfId, Name = "Mapped", DefinitionJson = MappingWebhookDefinition });
        await db.SaveChangesAsync();

        const string body = """{"ticket":{"id":"INC-4711","severity":2,"tags":["p1","db"]}}""";
        var controller = CreateController(db, body: body,
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "s3cret" });

        var result = await controller.Hit("Mapped", "hook", CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>();
        var row = await db.WorkflowExecutions.SingleAsync(e => e.WorkflowId == wfId);
        var parameters = System.Text.Json.JsonSerializer
            .Deserialize<Dictionary<string, string>>(row.InputParametersJson!)!;
        parameters["ticketId"].Should().Be("INC-4711");
        parameters["severity"].Should().Be("2");
        parameters["tags"].Should().Be("""["p1","db"]""", "containers render compact like jsonQuery");
        parameters["missing"].Should().Be("", "a non-matching path degrades to empty, never a reject");
        parameters["webhookBody"].Should().Be(body, "system keys must not be shadowed by a mapping");
        parameters.Should().NotContainKey("__callDepth", "__-prefixed names are engine-reserved");
    }

    private const string ScalarMappingWebhookDefinition = """
    {
      "nodes": [
        { "id": "t1", "data": { "activityType": "webhookTrigger", "config": {
            "path": "hook", "method": "POST", "secret": "s3cret",
            "fieldMappings": [
              { "name": "amount", "path": "$.order.amount" },
              { "name": "paid", "path": "$.order.paid" },
              { "name": "placedAt", "path": "$.order.placedAt" }
            ] } } }
      ]
    }
    """;

    [Fact]
    public void Hit_FieldMappings_RenderScalarsInvariantlyUnderGermanCulture()
    {
        // Mapped values are read back by the invariant condition parser, so a comma decimal
        // separator would be re-read as a group separator ("950,5" -> 9505). The timestamp must
        // also survive as the text the caller sent rather than being date-parsed and re-rendered.
        var parameters = RunInCulture("de-DE", async () =>
        {
            var db = CreateContext();
            var wfId = Guid.NewGuid();
            db.Workflows.Add(new Workflow
            {
                Id = wfId, Name = "Scalars", DefinitionJson = ScalarMappingWebhookDefinition,
            });
            await db.SaveChangesAsync();

            const string body = """{"order":{"amount":950.5,"paid":true,"placedAt":"2026-09-02T10:00:00Z"}}""";
            var controller = CreateController(db, body: body,
                headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "s3cret" });

            var result = await controller.Hit("Scalars", "hook", CancellationToken.None);
            result.Should().BeOfType<AcceptedResult>();

            var row = await db.WorkflowExecutions.SingleAsync(e => e.WorkflowId == wfId);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(row.InputParametersJson!)!;
        });

        parameters["amount"].Should().Be("950.5");
        parameters["paid"].Should().Be("true", "the data bus spells booleans lowercase");
        parameters["placedAt"].Should().Be("2026-09-02T10:00:00Z", "an ISO timestamp is passed through as text");
    }

    /// <summary>
    /// Runs the work on a dedicated thread pinned to <paramref name="culture"/>, so a parallel
    /// test never observes the switch.
    /// </summary>
    private static T RunInCulture<T>(string culture, Func<Task<T>> work)
    {
        T value = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var ci = new System.Globalization.CultureInfo(culture);
            System.Globalization.CultureInfo.CurrentCulture = ci;
            System.Globalization.CultureInfo.CurrentUICulture = ci;
            try { value = work().GetAwaiter().GetResult(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.Start();
        thread.Join();
        if (failure is not null) throw failure;
        return value;
    }

    [Fact]
    public async Task Hit_FieldMappings_NonJsonBody_StillFiresWithoutMappedFields()
    {
        var db = CreateContext();
        var wfId = Guid.NewGuid();
        db.Workflows.Add(new Workflow { Id = wfId, Name = "MappedText", DefinitionJson = MappingWebhookDefinition });
        await db.SaveChangesAsync();

        var controller = CreateController(db, body: "plain text, not json",
            headers: new Dictionary<string, string> { ["X-Webhook-Secret"] = "s3cret" });

        var result = await controller.Hit("MappedText", "hook", CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>("mapping is a convenience layer — a non-JSON body must not reject the hook");
        var row = await db.WorkflowExecutions.SingleAsync(e => e.WorkflowId == wfId);
        var parameters = System.Text.Json.JsonSerializer
            .Deserialize<Dictionary<string, string>>(row.InputParametersJson!)!;
        parameters.Should().NotContainKey("ticketId");
        parameters["webhookBody"].Should().Be("plain text, not json");
    }
}
