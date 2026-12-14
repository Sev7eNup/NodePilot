using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using ModelContextProtocol;
using NodePilot.Mcp.Mapping;
using NodePilot.Mcp.Tests.Infra;
using NodePilot.Mcp.Tools;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using Xunit;

namespace NodePilot.Mcp.Tests.Tools;

/// <summary>text2sql read-only MCP tools: schema discovery + read-only SQL execution.</summary>
public sealed class DbAdminMcpToolsTests
{
    private static readonly object[] SampleTables =
    {
        new
        {
            name = "Workflow",
            displayName = "Workflow",
            dbTableName = "Workflows",
            pkColumns = new[] { "Id" },
            capabilities = new { canUpdate = true, canDelete = false },
            columns = new object[]
            {
                new { name = "Id", clrType = "Guid", isNullable = false, maxLength = (int?)null, isPrimaryKey = true, isMasked = false, isReadOnly = true },
                new { name = "Name", clrType = "string", isNullable = false, maxLength = (int?)200, isPrimaryKey = false, isMasked = false, isReadOnly = false },
            },
            rowCount = 12L,
            cascadeDeletesTo = Array.Empty<string>(),
        },
        new
        {
            name = "GlobalVariable",
            displayName = "Global Variable",
            dbTableName = "GlobalVariables",
            pkColumns = new[] { "Id" },
            capabilities = new { canUpdate = true, canDelete = true },
            columns = new object[]
            {
                new { name = "Id", clrType = "Guid", isNullable = false, maxLength = (int?)null, isPrimaryKey = true, isMasked = false, isReadOnly = true },
                new { name = "Value", clrType = "string", isNullable = true, maxLength = (int?)null, isPrimaryKey = false, isMasked = true, isReadOnly = false },
            },
            rowCount = 3L,
            cascadeDeletesTo = Array.Empty<string>(),
        },
    };

    [Fact]
    public async Task ListDbTables_ReturnsCompactSchema_WithoutSecretColumns()
    {
        using var api = new TestApi();
        api.Server.Given(Request.Create().WithPath("/api/dbadmin/tables").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(SampleTables));

        var tools = new DbAdminMcpTools(api.Client());
        var json = JsonSerializer.Serialize(await tools.ListDbTables());

        json.Should().Contain("\"name\":\"Workflow\"");
        json.Should().Contain("\"isMasked\":true");          // GlobalVariable.Value masked flag carried through
        json.Should().NotContain("capabilities");            // capabilities/cascade dropped for token efficiency
        json.Should().NotContain("cascadeDeletesTo");
        json.Should().NotContain("PasswordHash");            // hidden columns never present from API
    }

    [Fact]
    public async Task ListDbTables_NameFilter_IsCaseInsensitiveSubstring()
    {
        using var api = new TestApi();
        api.Server.Given(Request.Create().WithPath("/api/dbadmin/tables").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(SampleTables));

        var tools = new DbAdminMcpTools(api.Client());
        var json = JsonSerializer.Serialize(await tools.ListDbTables(name: "global"));

        json.Should().Contain("GlobalVariable");
        json.Should().NotContain("\"name\":\"Workflow\"");
    }

    [Fact]
    public async Task GetDbInfo_ReturnsProviderAndLimits()
    {
        using var api = new TestApi();
        api.Server.Given(Request.Create().WithPath("/api/dbadmin/info").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(new
            {
                provider = "postgres", allowWriteQueries = false, queryTimeoutSeconds = 30, queryMaxRows = 10000,
            }));

        var tools = new DbAdminMcpTools(api.Client());
        var json = JsonSerializer.Serialize(await tools.GetDbInfo());

        json.Should().Contain("\"provider\":\"postgres\"");
        json.Should().Contain("\"queryMaxRows\":10000");
        json.Should().Contain("run_readonly_sql only accepts read statements");
    }

    [Fact]
    public async Task RunReadonlySql_SendsReadMode_AndReturnsRows()
    {
        using var api = new TestApi();
        api.Server.Given(Request.Create().WithPath("/api/dbadmin/query").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(new
            {
                columns = new[] { new { name = "x", type = "int" } },
                rows = new object[] { new object[] { 1 }, new object[] { 2 } },
                rowsAffected = (int?)null,
                durationMs = 7L,
                truncated = false,
                mode = "read",
            }));

        var tools = new DbAdminMcpTools(api.Client());
        var json = JsonSerializer.Serialize(await tools.RunReadonlySql("SELECT 1 AS x"));

        // The body sent to the API forced mode=read.
        var body = api.Server.LogEntries.Last().RequestMessage!.Body;
        body.Should().Contain("\"mode\":\"read\"");
        body.Should().Contain("SELECT 1 AS x");

        json.Should().Contain("\"rowCount\":2");
        json.Should().Contain("\"truncated\":false");
        json.Should().NotContain("\"note\":null"); // success path omits a note
    }

    [Fact]
    public async Task RunReadonlySql_CapsRowsAt200_AndSetsTruncated()
    {
        using var api = new TestApi();
        var bigRows = Enumerable.Range(0, 250).Select(i => (object)new object[] { i }).ToArray();
        api.Server.Given(Request.Create().WithPath("/api/dbadmin/query").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(new
            {
                columns = new[] { new { name = "n", type = "int" } },
                rows = bigRows,
                rowsAffected = (int?)null,
                durationMs = 10L,
                truncated = false,
                mode = "read",
            }));

        var tools = new DbAdminMcpTools(api.Client());
        var json = JsonSerializer.Serialize(await tools.RunReadonlySql("SELECT n FROM t"));

        json.Should().Contain("\"rowCount\":200");
        json.Should().Contain("\"truncated\":true");
    }

    [Fact]
    public async Task RunReadonlySql_PassesServerTruncatedFlagThrough()
    {
        using var api = new TestApi();
        api.Server.Given(Request.Create().WithPath("/api/dbadmin/query").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(new
            {
                columns = new[] { new { name = "x", type = "int" } },
                rows = new object[] { new object[] { 1 } },
                rowsAffected = (int?)null,
                durationMs = 1L,
                truncated = true,
                mode = "read",
            }));

        var tools = new DbAdminMcpTools(api.Client());
        var json = JsonSerializer.Serialize(await tools.RunReadonlySql("SELECT x FROM t"));

        json.Should().Contain("\"truncated\":true");
    }

    // Workflows.DefinitionJson holds the current definition raw, inline secrets included.
    private const string StoredDefinition = """{"nodes":[{"id":"n1","type":"activity","data":{"activityType":"webhookTrigger","config":{"secret":"super-secret-value","method":"POST"}}},{"id":"n2","type":"activity","data":{"activityType":"restApi","config":{"apiKey":"sk-live-123","url":"https://example.com/hook","password":"hunter2"}}},{"id":"n3","type":"activity","data":{"activityType":"runScript","config":{"script":"Get-PSDrive C"}}}],"edges":[{"id":"e1","source":"n1","target":"n2","data":{"conditionExpression":{"type":"comparison","left":{"kind":"variable","value":"n1.output"},"operator":"==","right":{"kind":"literal","value":"literal-operand"}}}}]}""";

    private static readonly string[] DefinitionSecrets =
        ["super-secret-value", "sk-live-123", "hunter2", "Get-PSDrive C", "https://example.com/hook", "literal-operand"];

    private static void RespondWithQuery(TestApi api, object[] columns, object[] rows)
        => api.Server.Given(Request.Create().WithPath("/api/dbadmin/query").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(new
            {
                columns, rows, rowsAffected = (int?)null, durationMs = 1L, truncated = false, mode = "read",
            }));

    [Fact]
    public async Task RunReadonlySql_CurrentWorkflowDefinition_IsRedactedLikeGetWorkflowDefinition()
    {
        using var api = new TestApi();
        RespondWithQuery(api,
            [new { name = "Name", type = "string" }, new { name = "DefinitionJson", type = "string" }],
            [new object[] { "Hook", StoredDefinition }]);

        var tools = new DbAdminMcpTools(api.Client());
        var json = JsonSerializer.Serialize(
            await tools.RunReadonlySql("SELECT \"Name\", \"DefinitionJson\" FROM \"Workflows\""));

        foreach (var secret in DefinitionSecrets)
            json.Should().NotContain(secret);
        using var output = JsonDocument.Parse(json);
        var row = output.RootElement.GetProperty("rows")[0];
        row[0].GetString().Should().Be("Hook");
        using var stored = JsonDocument.Parse(StoredDefinition);
        JsonNode.DeepEquals(JsonNode.Parse(row[1].GetString() ?? ""), DefinitionRedactor.Redact(stored.RootElement))
            .Should().BeTrue("the SQL projection must apply the workflow tools' redaction");
    }

    [Fact]
    public async Task RunReadonlySql_AliasedOrAggregatedDefinitions_AreRedacted()
    {
        using var api = new TestApi();
        RespondWithQuery(api,
            [new { name = "d", type = "string" }, new { name = "defs", type = "string[]" }, new { name = "agg", type = "string" }],
            [new object[] { StoredDefinition, new[] { StoredDefinition }, $"[{StoredDefinition}]" }]);

        var tools = new DbAdminMcpTools(api.Client());
        var json = JsonSerializer.Serialize(await tools.RunReadonlySql(
            "SELECT \"DefinitionJson\" AS d, array_agg(\"DefinitionJson\") AS defs, json_agg(\"DefinitionJson\"::json) AS agg FROM \"Workflows\""));

        foreach (var secret in DefinitionSecrets)
            json.Should().NotContain(secret);
        json.Should().Contain("***");
    }

    [Fact]
    public async Task RunReadonlySql_CutOffDefinition_IsMaskedWhole()
    {
        var prefix = StoredDefinition[..StoredDefinition.IndexOf("\"method\"", StringComparison.Ordinal)];
        using var api = new TestApi();
        RespondWithQuery(api, [new { name = "part", type = "string" }], [new object[] { prefix }]);

        var tools = new DbAdminMcpTools(api.Client());
        var json = JsonSerializer.Serialize(await tools.RunReadonlySql(
            "SELECT left(\"DefinitionJson\", 120) AS part FROM \"Workflows\""));

        json.Should().NotContain("super-secret-value");
        using var output = JsonDocument.Parse(json);
        output.RootElement.GetProperty("rows")[0][0].GetString().Should().Be("***");
    }

    [Fact]
    public async Task RunReadonlySql_OrdinaryResult_IsReturnedUnchanged()
    {
        // JSON that is not a workflow definition (an alert filter with a literal operand, trigger
        // types) and plain text must pass through untouched.
        object[] rows =
        [
            new object?[]
            {
                "8d0c7f5e-2a7b-4c1e-9f4a-1b2c3d4e5f60", "Nightly backup", 42, true, null,
                "[\"scheduleTrigger\"]",
                "{\"type\":\"comparison\",\"left\":{\"kind\":\"variable\",\"value\":\"status\"},\"operator\":\"==\",\"right\":{\"kind\":\"literal\",\"value\":\"Failed\"}}",
                "Rotate the password weekly", new[] { "a", "b" },
            },
        ];
        using var api = new TestApi();
        RespondWithQuery(api, [new { name = "Id", type = "guid" }], rows);

        var tools = new DbAdminMcpTools(api.Client());
        var json = JsonSerializer.Serialize(await tools.RunReadonlySql("SELECT * FROM \"NotificationRules\""));

        JsonNode.DeepEquals(JsonNode.Parse(json)?["rows"], JsonSerializer.SerializeToNode(rows)).Should().BeTrue();
    }

    [Fact]
    public async Task RunReadonlySql_ApiError_MapsToApiException()
    {
        using var api = new TestApi();
        api.Server.Given(Request.Create().WithPath("/api/dbadmin/query").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(403).WithBodyAsJson(new
            {
                title = "Forbidden", detail = "Admin role required",
            }));

        var tools = new DbAdminMcpTools(api.Client());
        var ex = await Assert.ThrowsAsync<McpException>(() => tools.RunReadonlySql("SELECT 1"));
        ex.Message.Should().Contain("Permission denied");
    }

    [Fact]
    public async Task ListDbTables_ApiError_MapsToApiException()
    {
        using var api = new TestApi();
        api.Server.Given(Request.Create().WithPath("/api/dbadmin/tables").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(401).WithBodyAsJson(new { title = "Unauthorized", detail = "token" }));

        var tools = new DbAdminMcpTools(api.Client());
        var ex = await Assert.ThrowsAsync<McpException>(() => tools.ListDbTables());
        ex.Message.Should().Contain("np auth login");
    }
}