using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NodePilot.Api.Controllers;
using NodePilot.Telemetry;
using NodePilot.TestCommons;
using Xunit;

namespace NodePilot.Api.Tests.Controllers;

/// <summary>
/// Coverage for the PromQL allow-list — the only thing standing between an
/// authenticated operator token and querying the entire shared Prometheus TSDB. Every
/// test here is a security regression guard, not a happy path.
/// </summary>
public class ObservabilityControllerPromQlTests
{
    /// <summary>
    /// Returns a 200 OK with a minimal PromQL response shape regardless of input.
    /// Lets us exercise the Query / QueryRange path without depending on a real
    /// Prometheus instance, while still letting validator-rejection failures show
    /// up as BadRequestObjectResult before the handler runs.
    /// </summary>
    private static StubHttpMessageHandler StubHandler() =>
        new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"status":"success","data":{"resultType":"vector","result":[]}}"""),
        });

    private static ObservabilityController CreateController(string[]? allowedPrefixes = null, HttpMessageHandler? handler = null)
    {
        var options = new NodePilotTelemetryOptions
        {
            Enabled = true,
            Prometheus = new NodePilotTelemetryOptions.PrometheusOptions
            {
                QueryEndpoint = "http://prom.local",
            },
            AllowedMetricPrefixes = allowedPrefixes ?? Array.Empty<string>(),
        };
        var prom = new PrometheusClient(new HttpClient(handler ?? StubHandler()), options);
        return new ObservabilityController(options, prom, NullLogger<ObservabilityController>.Instance);
    }

    [Fact]
    public async Task Query_NoConfig_Returns503()
    {
        var options = new NodePilotTelemetryOptions { Prometheus = new() }; // no endpoint
        var prom = new PrometheusClient(new HttpClient(), options);
        var controller = new ObservabilityController(options, prom, NullLogger<ObservabilityController>.Instance);

        var result = await controller.Query("nodepilot_executions_started", null, CancellationToken.None);

        var status = result.Should().BeOfType<ObjectResult>().Subject;
        status.StatusCode.Should().Be(503);
    }

    [Fact]
    public async Task Query_EmptyQueryString_Returns400()
    {
        var controller = CreateController();
        var result = await controller.Query("", null, CancellationToken.None);
        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Query_TooLong_Returns400()
    {
        var controller = CreateController();
        var huge = new string('a', 8 * 1024 + 1);
        var result = await controller.Query(huge, null, CancellationToken.None);
        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Query_NameLabelSelectorTrick_Rejected()
    {
        // This query bypasses the prefix allow-list (zero metric tokens) and would dump
        // every series in Prometheus, including data from other tenants.
        var controller = CreateController();
        var result = await controller.Query("""{__name__=~".+"}""", null, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Theory]
    [InlineData("up or {le=~\".+\"}")]
    [InlineData("up or {\"job\"=~\".+\"}")]
    [InlineData("up or # an allowed metric elsewhere must not authorize this selector\n{le=~\".+\"}")]
    public async Task Query_MixedNamedAndNamelessSelectors_NeverReachesPrometheus(string query)
    {
        var sent = 0;
        var handler = new StubHttpMessageHandler(_ =>
        {
            sent++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status":"success","data":{"resultType":"vector","result":[{"metric":{"__name__":"other_tenant_latency_bucket","le":"1"},"value":[0,"42"]}]}}""")
            };
        });
        var controller = CreateController(handler: handler);

        var instant = await controller.Query(query, null, CancellationToken.None);
        var range = await controller.QueryRange(query, 0, 1000, "15s", CancellationToken.None);

        sent.Should().Be(0, "every vector selector must be scoped before forwarding to the shared TSDB");
        instant.Should().BeOfType<BadRequestObjectResult>();
        range.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Query_LabelSelectorOnlyNoMetric_Rejected()
    {
        // Pure label-selector queries bypass the metric allow-list and must be rejected.
        var controller = CreateController();
        var result = await controller.Query("""{job="api"}""", null, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Theory]
    [InlineData("sum(rate(nodepilot_executions_completed{status=\"Succeeded\"}[5m]))")]
    [InlineData("up{\"job\"=\"nodepilot\"}")]
    [InlineData("up{job=\"text with {braces} and \\\"quotes\\\"\"}")]
    [InlineData("up{job=`text {braces} # not a comment`}")]
    [InlineData("up # arbitrary comment {le=~\".+\"}\n + nodepilot_executions_active")]
    [InlineData("up # a comment between metric and selector\n {job=\"api\"}")]
    [InlineData("upstream_requests_total")]
    public async Task Query_NamedSelectorsStringsAndComments_PreserveForwardedQuery(string query)
    {
        var sent = new List<string>();
        var handler = new StubHttpMessageHandler(request =>
        {
            sent.Add(Uri.UnescapeDataString(request.RequestUri!.Query));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });
        var controller = CreateController(handler: handler);

        var result = await controller.Query(query, null, CancellationToken.None);

        result.Should().BeOfType<ContentResult>();
        sent.Should().ContainSingle().Which.Should().Contain(query);
    }

    [Fact]
    public async Task Query_DisallowedMetricPrefix_Rejected()
    {
        // "redis_commands_processed_total" doesn't match any default-allowed prefix.
        var controller = CreateController();
        var result = await controller.Query("redis_commands_processed_total", null, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Theory]
    [InlineData("nodepilot_executions_started")]
    [InlineData("http_server_request_duration_count")]
    [InlineData("process_cpu_seconds_total")]
    [InlineData("dotnet_gc_collections_total")]
    [InlineData("up")]
    public async Task Query_AllowedPrefix_PassesValidation(string metric)
    {
        // The validation lets the metric through; the request to a fake Prometheus host then
        // fails at the HTTP layer with a non-400 status. The assertion only checks that the
        // response is not a BadRequestObjectResult from the validator.
        var controller = CreateController();

        var result = await controller.Query(metric, null, CancellationToken.None);

        // Whatever the prom client returns (likely a wrapped ContentResult with the upstream
        // status), it must NOT be the validator's BadRequest. If validation failed, the test
        // would short-circuit to BadRequestObjectResult before any I/O happens.
        result.Should().NotBeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Query_AggregationOnAllowedMetric_PassesValidation()
    {
        // sum/rate/clamp_min are reserved keywords -> not metrics -> must pass validation
        // because the underlying metric is allowed.
        var controller = CreateController();
        var result = await controller.Query(
            "sum(rate(nodepilot_executions_started[5m]))", null, CancellationToken.None);

        result.Should().NotBeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Query_CustomAllowedPrefix_PermitsCustomMetric()
    {
        var controller = CreateController(new[] { "myorg_" });
        var result = await controller.Query("myorg_orders_processed_total", null, CancellationToken.None);

        // Validator passes; downstream HTTP fails harmlessly.
        result.Should().NotBeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task QueryRange_SameValidationAsQuery()
    {
        var controller = CreateController();
        var result = await controller.QueryRange(
            """{__name__=~".+"}""", 0, 1000, "15s", CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task QueryRange_NoConfig_Returns503()
    {
        var options = new NodePilotTelemetryOptions { Prometheus = new() };
        var prom = new PrometheusClient(new HttpClient(), options);
        var controller = new ObservabilityController(options, prom, NullLogger<ObservabilityController>.Instance);

        var result = await controller.QueryRange("nodepilot_x", 0, 1000, "15s", CancellationToken.None);

        var status = result.Should().BeOfType<ObjectResult>().Subject;
        status.StatusCode.Should().Be(503);
    }

    [Fact]
    public async Task Summary_NoPrometheus_ReturnsAvailableFalseEmptyPanels()
    {
        var options = new NodePilotTelemetryOptions { Prometheus = new() };
        var prom = new PrometheusClient(new HttpClient(), options);
        var controller = new ObservabilityController(options, prom, NullLogger<ObservabilityController>.Instance);

        var result = await controller.Summary(CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var resp = ok.Value.Should().BeOfType<NodePilot.Api.Dtos.TelemetrySummaryResponse>().Subject;
        resp.Available.Should().BeFalse();
        resp.Panels.Should().BeEmpty();
    }

    private static StubHttpMessageHandler StatusHandler(HttpStatusCode status, string body = "{}") =>
        new(_ => new HttpResponseMessage(status) { Content = new StringContent(body) });

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Query_PrometheusAuthFailure_Returns502Problem(HttpStatusCode upstream)
    {
        // A Prometheus 401/403 is an upstream credential problem. Returning it as-is makes
        // the CLI and the SPA treat the valid NodePilot session as expired.
        var controller = CreateController(handler: StatusHandler(upstream));

        var result = await controller.Query("nodepilot_executions_started", null, CancellationToken.None);

        var status = result.Should().BeOfType<ObjectResult>().Subject;
        status.StatusCode.Should().Be(502);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(status.Value);
        json.GetProperty("code").GetString().Should().Be("PROMETHEUS_UNAUTHORIZED");
        json.GetProperty("message").GetString().Should().Contain("credentials");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task QueryRange_PrometheusAuthFailure_Returns502Problem(HttpStatusCode upstream)
    {
        var controller = CreateController(handler: StatusHandler(upstream));

        var result = await controller.QueryRange("nodepilot_executions_started", 0, 1000, "15s", CancellationToken.None);

        var status = result.Should().BeOfType<ObjectResult>().Subject;
        status.StatusCode.Should().Be(502);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(status.Value);
        json.GetProperty("code").GetString().Should().Be("PROMETHEUS_UNAUTHORIZED");
        json.GetProperty("message").GetString().Should().Contain("credentials");
    }

    public static TheoryData<Exception, string> UpstreamFailures => new()
    {
        { new HttpRequestException("connection refused"), "PROMETHEUS_UNREACHABLE" },
        // The shape HttpClient throws when its own timeout elapses.
        { new TaskCanceledException("timed out", new TimeoutException()), "PROMETHEUS_TIMEOUT" },
    };

    [Theory]
    [MemberData(nameof(UpstreamFailures))]
    public async Task Query_PrometheusDoesNotAnswer_Returns502Problem(Exception failure, string expectedCode)
    {
        // Unhandled, the timeout is classified as a database timeout by the exception handler.
        var controller = CreateController(handler: new StubHttpMessageHandler(_ => throw failure));

        var result = await controller.Query("nodepilot_executions_started", null, CancellationToken.None);

        AssertBadGateway(result, expectedCode);
    }

    [Theory]
    [MemberData(nameof(UpstreamFailures))]
    public async Task QueryRange_PrometheusDoesNotAnswer_Returns502Problem(Exception failure, string expectedCode)
    {
        var controller = CreateController(handler: new StubHttpMessageHandler(_ => throw failure));

        var result = await controller.QueryRange("nodepilot_executions_started", 0, 1000, "15s", CancellationToken.None);

        AssertBadGateway(result, expectedCode);
    }

    [Fact]
    public async Task Query_CallerCancels_IsNotReportedAsPrometheusTimeout()
    {
        using var cts = new CancellationTokenSource();
        var controller = CreateController(handler: new StubHttpMessageHandler(_ =>
        {
            cts.Cancel();
            throw new TaskCanceledException();
        }));

        var act = () => controller.Query("nodepilot_executions_started", null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static void AssertBadGateway(IActionResult result, string expectedCode)
    {
        var status = result.Should().BeOfType<ObjectResult>().Subject;
        status.StatusCode.Should().Be(502);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(status.Value);
        json.GetProperty("code").GetString().Should().Be(expectedCode);
        json.GetProperty("message").GetString().Should().Contain("Prometheus");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "application/json", """{"status":"error","errorType":"bad_data"}""")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "application/json", """{"status":"error"}""")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "text/plain", "overloaded")]
    public async Task Query_OtherUpstreamStatus_PassesThrough(HttpStatusCode upstream, string contentType, string body)
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(upstream)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, contentType),
        });
        var controller = CreateController(handler: handler);

        var result = await controller.Query("nodepilot_executions_started", null, CancellationToken.None);

        var content = result.Should().BeOfType<ContentResult>().Subject;
        content.StatusCode.Should().Be((int)upstream);
        content.Content.Should().Be(body);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task QueryRange_OtherUpstreamStatus_PassesThrough(HttpStatusCode upstream)
    {
        var controller = CreateController(handler: StatusHandler(upstream, "{}"));

        var result = await controller.QueryRange("nodepilot_executions_started", 0, 1000, "15s", CancellationToken.None);

        var content = result.Should().BeOfType<ContentResult>().Subject;
        content.StatusCode.Should().Be((int)upstream);
    }
}
