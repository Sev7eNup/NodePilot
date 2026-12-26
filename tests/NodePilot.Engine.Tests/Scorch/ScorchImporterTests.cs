using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using NodePilot.Core.Interfaces;
using NodePilot.Engine.Execution;
using NodePilot.Engine.Scorch;
using Xunit;

namespace NodePilot.Engine.Tests.Scorch;

/// <summary>
/// Covers the SCOrch .ois_export importer against the real export format:
/// - Links are <c>Object</c> elements with <c>ObjectTypeName="Link"</c>, not separate
/// <c>&lt;Link&gt;</c>.
///   - Activity properties are direct children of <c>Object</c> (e.g. <c>&lt;ScriptBody&gt;</c>).
///   - Positions live in <c>PositionX</c> / <c>PositionY</c>.
///   - Variable references use the <c>`d.T.~Vb/{GUID}`d.T.~Vb/</c> pattern.
///   - Link filters live in a nested <c>&lt;TRIGGERS&gt;&lt;Entry&gt;</c> block.
///
/// Raw XML strings use <c>$$"""..."""</c> syntax throughout: <c>{</c>/<c>}</c> stay literal
/// (important for GUIDs wrapped in <c>{...}</c>), and <c>{{expr}}</c> is interpolation.
/// </summary>
public class ScorchImporterTests
{
    private static readonly ScorchImporter Importer = new();

    /// <summary>
    /// The imported activities, without the manual trigger the importer synthesizes for a runbook
    /// that brings none of its own. NodePilot roots are exclusively trigger nodes, so a runbook
    /// translated faithfully from SCOrch — where an invoked runbook needs no trigger — would end up
    /// with zero roots and fail on every run. The synthetic trigger is inserted first, which is why
    /// these tests index into this list rather than into <c>nodes</c>.
    /// </summary>
    private static List<JsonElement> ActivityNodes(JsonElement definition) =>
        definition.GetProperty("nodes").EnumerateArray()
            .Where(n => n.GetProperty("data").GetProperty("label").GetString() != "Start (imported)")
            .ToList();

    [Fact]
    public void Parse_NonExportRoot_Errors()
    {
        var result = Importer.Parse("<?xml version=\"1.0\"?><Nope />");
        result.Errors.Should().ContainMatch("*ExportData*");
        result.Workflows.Should().BeEmpty();
    }

    [Fact]
    public void Parse_MalformedXml_Errors()
    {
        var result = Importer.Parse("<ExportData><broken");
        result.Errors.Should().ContainMatch("Failed to parse XML*");
    }

    // ---- XML hardening (M-14): DTDs and entities are refused, the encoding comes from the bytes ----

    [Fact]
    public void Parse_ExternalEntityDtd_IsRejectedWithoutResolvingIt()
    {
        var marker = Path.Combine(Path.GetTempPath(), $"np-xxe-{Guid.NewGuid():N}.txt");
        File.WriteAllText(marker, "SECRET-FROM-DISK");
        try
        {
            var xml = $$"""
                <?xml version="1.0" encoding="utf-8"?>
                <!DOCTYPE ExportData [ <!ENTITY xxe SYSTEM "{{new Uri(marker).AbsoluteUri}}"> ]>
                <ExportData><Policies><Folder><Name>&xxe;</Name></Folder></Policies></ExportData>
                """;

            var result = Importer.Parse(xml);

            result.Errors.Should().ContainSingle().Which.Should().StartWith("Failed to parse XML").And.Contain("DTD");
            result.Workflows.Should().BeEmpty();
            string.Join("\n", result.Errors.Concat(result.Warnings)).Should().NotContain("SECRET-FROM-DISK");
        }
        finally
        {
            File.Delete(marker);
        }
    }

    [Fact]
    public void Parse_BillionLaughs_IsRejectedBeforeAnyExpansion()
    {
        const string xml = """
            <?xml version="1.0"?>
            <!DOCTYPE lolz [
              <!ENTITY lol "lol">
              <!ENTITY lol2 "&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;">
              <!ENTITY lol3 "&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;">
              <!ENTITY lol4 "&lol3;&lol3;&lol3;&lol3;&lol3;&lol3;&lol3;&lol3;&lol3;&lol3;">
              <!ENTITY lol5 "&lol4;&lol4;&lol4;&lol4;&lol4;&lol4;&lol4;&lol4;&lol4;&lol4;">
              <!ENTITY lol6 "&lol5;&lol5;&lol5;&lol5;&lol5;&lol5;&lol5;&lol5;&lol5;&lol5;">
            ]>
            <ExportData>&lol6;</ExportData>
            """;

        var result = Importer.Parse(xml);

        result.Errors.Should().ContainSingle().Which.Should().StartWith("Failed to parse XML").And.Contain("DTD");
        result.Workflows.Should().BeEmpty();
    }

    [Fact]
    public void Parse_DtdOnStreamOverload_IsRejectedToo()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(
            "<?xml version=\"1.0\"?><!DOCTYPE ExportData [ <!ENTITY e \"x\"> ]><ExportData>&e;</ExportData>");
        using var stream = new MemoryStream(bytes);

        var result = Importer.Parse(stream);

        result.Errors.Should().ContainSingle().Which.Should().Contain("DTD");
    }

    [Theory]
    [InlineData("utf-16", true)]
    [InlineData("utf-8", true)]
    [InlineData("utf-8", false)]
    public void Parse_StreamOverload_DecodesFromBomAndDeclaration(string encodingName, bool withBom)
    {
        // The stream overload lets the BOM and the XML declaration pick the encoding, so a
        // UTF-16 export (what SCOrch writes) keeps its non-ASCII characters.
        var id = Guid.NewGuid();
        var xml = BuildExport(PolicyWith("Prüfung Größe",
            objects: new[] { ActivityXml(id, name: "Dienst prüfen", typeName: "Run .Net Script",
                props: new[] { ("ScriptType", "PowerShell"), ("ScriptBody", "Write-Output 'Grüße'") }) }))
            .Replace("encoding=\"utf-8\"", $"encoding=\"{encodingName}\"");
        System.Text.Encoding encoding = encodingName == "utf-16"
            ? new System.Text.UnicodeEncoding(bigEndian: false, byteOrderMark: withBom)
            : new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: withBom);
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(xml)).ToArray();
        using var stream = new MemoryStream(bytes);

        var result = Importer.Parse(stream);

        result.Errors.Should().BeEmpty();
        result.Workflows.Should().ContainSingle().Which.Name.Should().Be("Prüfung Größe");
        var def = JsonSerializer.Deserialize<JsonElement>(result.Workflows[0].DefinitionJson);
        var node = ActivityNodes(def).Single();
        node.GetProperty("data").GetProperty("label").GetString().Should().Be("Dienst prüfen");
        node.GetProperty("data").GetProperty("config").GetProperty("script").GetString()
            .Should().Be("Write-Output 'Grüße'");
    }

    [Fact]
    public void Parse_RunScriptObject_MapsScriptBody()
    {
        var id = Guid.NewGuid();
        var xml = BuildExport(PolicyWith("RB",
            objects: new[]
            {
                ActivityXml(id, name: "Do stuff", typeName: "Run .Net Script",
                    props: new[] { ("ScriptType", "PowerShell"), ("ScriptBody", "Get-Service Spooler") }),
            }));

        var result = Importer.Parse(xml);

        result.Errors.Should().BeEmpty();
        result.Workflows.Should().HaveCount(1);
        var def = JsonSerializer.Deserialize<JsonElement>(result.Workflows[0].DefinitionJson);
        var node = ActivityNodes(def)[0];
        node.GetProperty("data").GetProperty("activityType").GetString().Should().Be("runScript");
        node.GetProperty("data").GetProperty("config").GetProperty("script").GetString()
            .Should().Be("Get-Service Spooler");
    }

    [Fact]
    public void Parse_UnknownActivityTypeName_FallsBackToLogPlaceholder()
    {
        var id = Guid.NewGuid();
        var xml = BuildExport(PolicyWith("RB",
            objects: new[] { ActivityXml(id, "Mystery", typeName: "Extra Custom IP Activity",
                                          props: new[] { ("Foo", "bar") }) }));

        var result = Importer.Parse(xml);
        result.Workflows[0].FallbackCount.Should().Be(1);
        var def = JsonSerializer.Deserialize<JsonElement>(result.Workflows[0].DefinitionJson);
        var placeholder = ActivityNodes(def)[0].GetProperty("data");
        placeholder.GetProperty("activityType").GetString().Should().Be("log");
        // Disabled on purpose: a log node always succeeds, so an enabled placeholder let a
        // half-translated runbook run green from end to end.
        placeholder.GetProperty("disabled").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void Parse_LinkObject_ProducesEdge_NotNode()
    {
        var srcId = Guid.NewGuid();
        var dstId = Guid.NewGuid();
        var xml = BuildExport(PolicyWith("RB",
            objects: new[]
            {
                ActivityXml(srcId, "Src", "Run .Net Script", props: new[] { ("ScriptBody", "x") }),
                ActivityXml(dstId, "Dst", "Run .Net Script", props: new[] { ("ScriptBody", "y") }),
                LinkXml(Guid.NewGuid(), srcId, dstId),
            }));

        var result = Importer.Parse(xml);
        var def = JsonSerializer.Deserialize<JsonElement>(result.Workflows[0].DefinitionJson);

        ActivityNodes(def).Should().HaveCount(2);
        var edge = def.GetProperty("edges").EnumerateArray()
            .Should().ContainSingle(e => e.GetProperty("source").GetString() == srcId.ToString()).Subject;
        edge.GetProperty("target").GetString().Should().Be(dstId.ToString());
    }

    [Fact]
    public void Parse_FanIn_InsertsRequiredJunctionBeforeTarget()
    {
        var sourceA = Guid.NewGuid();
        var sourceB = Guid.NewGuid();
        var target = Guid.NewGuid();
        var xml = BuildExport(PolicyWith("Fan in", objects: new[]
        {
            ActivityXml(sourceA, "A", "Run .Net Script", props: new[] { ("ScriptBody", "a") }),
            ActivityXml(sourceB, "B", "Run .Net Script", props: new[] { ("ScriptBody", "b") }),
            ActivityXml(target, "Target", "Run .Net Script", props: new[] { ("ScriptBody", "target") }),
            LinkXml(Guid.NewGuid(), sourceA, target),
            LinkXml(Guid.NewGuid(), sourceB, target),
        }));

        var result = Importer.Parse(xml);
        var definition = JsonSerializer.Deserialize<JsonElement>(result.Workflows[0].DefinitionJson);
        var nodes = definition.GetProperty("nodes").EnumerateArray().ToList();
        var edges = definition.GetProperty("edges").EnumerateArray().ToList();
        var junction = nodes.Single(n =>
            n.GetProperty("data").GetProperty("activityType").GetString() == "junction");
        var junctionId = junction.GetProperty("id").GetString();

        edges.Count(e => e.GetProperty("target").GetString() == target.ToString()).Should().Be(1);
        edges.Single(e => e.GetProperty("target").GetString() == target.ToString())
            .GetProperty("source").GetString().Should().Be(junctionId);
        edges.Count(e => e.GetProperty("target").GetString() == junctionId).Should().Be(2);
        result.Warnings.Should().Contain(w => w.Contains("Fan in") && w.Contains("junction"));
        result.Warnings.Should().NotContain(w => w.Contains("conditional incoming links"),
            "unconditional fan-in keeps its SCOrch meaning under waitAll");
    }

    [Fact]
    public void Parse_ConditionalFanIn_WarnsThatTheErrorHandlerSemanticsChange()
    {
        var sourceA = Guid.NewGuid();
        var sourceB = Guid.NewGuid();
        var handler = Guid.NewGuid();
        var xml = BuildExport(PolicyWith("Error handling", objects: new[]
        {
            ActivityXml(sourceA, "A", "Run .Net Script", props: new[] { ("ScriptBody", "a") }),
            ActivityXml(sourceB, "B", "Run .Net Script", props: new[] { ("ScriptBody", "b") }),
            ActivityXml(handler, "Notify on failure", "Run .Net Script", props: new[] { ("ScriptBody", "n") }),
            LinkXml(Guid.NewGuid(), sourceA, handler,
                triggerData: "{" + sourceA + "}", triggerCondition: "", triggerValue: "failed"),
            LinkXml(Guid.NewGuid(), sourceB, handler,
                triggerData: "{" + sourceB + "}", triggerCondition: "", triggerValue: "failed"),
        }));

        var result = Importer.Parse(xml);

        result.Warnings.Should().ContainSingle(w =>
            w.Contains("'Notify on failure' had 2 conditional incoming links") && w.Contains("Review the junction"));
    }

    [Fact]
    public void Parse_LinkWithTrigger_EmitsConditionExpression()
    {
        var srcId = Guid.NewGuid();
        var dstId = Guid.NewGuid();
        var triggerData = "{" + srcId + "}.FileExists";
        var xml = BuildExport(PolicyWith("RB",
            objects: new[]
            {
                ActivityXml(srcId, "Src", "Get File Status", props: new[] { ("SourcePath", @"C:\tmp\x.log") }),
                ActivityXml(dstId, "Dst", "Run .Net Script", props: new[] { ("ScriptBody", "y") }),
                LinkXml(Guid.NewGuid(), srcId, dstId, triggerData: triggerData,
                        triggerCondition: "equals", triggerValue: "True"),
            }));

        var result = Importer.Parse(xml);
        var def = JsonSerializer.Deserialize<JsonElement>(result.Workflows[0].DefinitionJson);
        var edgeData = def.GetProperty("edges")[0].GetProperty("data");
        var expr = edgeData.GetProperty("conditionExpression");
        expr.GetProperty("type").GetString().Should().Be("comparison");
        expr.GetProperty("op").GetString().Should().Be("==");
        var left = expr.GetProperty("left");
        left.GetProperty("kind").GetString().Should().Be("variable");
        left.GetProperty("stepId").GetString().Should().Be(srcId.ToString());
        left.GetProperty("field").GetString().Should().Be("param");
        left.GetProperty("paramName").GetString().Should().Be("FileExists");
        expr.GetProperty("right").GetProperty("value").GetString().Should().Be("True");
    }

    /// <summary>
    /// SCOrch coordinates are reproduced, not copied. Its canvas draws activities as small icons on
    /// a 75 px grid and its x is routinely negative; a NodePilot node is a card several times that
    /// size, so copied positions overlapped almost everywhere and started far off-canvas. Scaling
    /// the graph uniformly keeps the arrangement and makes the cards fit.
    /// </summary>
    [Fact]
    public void Parse_ScorchCoordinates_AreReproducedScaledToTheCanvasOrigin()
    {
        var id = Guid.NewGuid();
        var xml = BuildExport(PolicyWith("RB",
            objects: new[] { ActivityXml(id, "A", "Run .Net Script", x: -879, y: 152,
                                          props: new[] { ("ScriptBody", "x") }) }));

        var result = Importer.Parse(xml);
        var def = JsonSerializer.Deserialize<JsonElement>(result.Workflows[0].DefinitionJson);

        // The synthesized trigger is placed one step left of the activity, and the pair is scaled
        // until two node cards fit between them; the graph then starts at the 60 px margin.
        var all = def.GetProperty("nodes").EnumerateArray()
            .Select(n => n.GetProperty("position"))
            .Select(p => (X: p.GetProperty("x").GetDouble(), Y: p.GetProperty("y").GetDouble()))
            .ToList();

        all.Min(p => p.X).Should().Be(60);
        all.Min(p => p.Y).Should().Be(60);

        var activity = ActivityNodes(def)[0].GetProperty("position");
        activity.GetProperty("x").GetDouble().Should().BeGreaterThan(60, "the trigger sits to its left");
        activity.GetProperty("y").GetDouble().Should().Be(60, "both sit on the same row, as in SCOrch");
    }

    [Fact]
    public void Parse_GlobalVariables_ExtractedAndMappedInReferences()
    {
        var varId = Guid.NewGuid();
        var stepId = Guid.NewGuid();
        var scriptBody = "$host = '`d.T.~Vb/{" + varId + "}`d.T.~Vb/'";
        var policyXml = PolicyWith("RB", new[]
        {
            ActivityXml(stepId, "Script using variable", "Run .Net Script",
                props: new[] { ("ScriptBody", scriptBody) }),
        });
        var varObject = $$"""
            <Object>
              <UniqueID datatype="string">{{{varId}}}</UniqueID>
              <Name datatype="string">MyHost</Name>
              <Description datatype="string">Target hostname</Description>
              <ObjectType datatype="string">{2E88BB5A-62F9-482E-84B0-4D963C987231}</ObjectType>
              <ObjectTypeName datatype="string">Variable</ObjectTypeName>
              <Value datatype="string">my-server.example.com</Value>
            </Object>
            """;
        // Note the `{{{varId}}}` above: with $$"""...""", `{` is literal and `{{expr}}` is
        // interpolation, so `{{{varId}}}` = `{` (literal) + `{{varId}}` (interp) + `}` (literal).
        var xml = $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <ExportData>
              <Policies>
                <Folder>
                  <UniqueID>{00000000-0000-0000-0000-000000000000}</UniqueID>
                  <Name>Policies</Name>
                  {{policyXml}}
                </Folder>
              </Policies>
              <GlobalSettings>
                <Variables>
                  <Folder>
                    <UniqueID>{00000000-0000-0000-0000-000000000005}</UniqueID>
                    <Objects>
                      {{varObject}}
                    </Objects>
                  </Folder>
                </Variables>
              </GlobalSettings>
            </ExportData>
            """;

        var result = Importer.Parse(xml);

        result.Variables.Should().HaveCount(1);
        result.Variables[0].Name.Should().Be("MyHost");
        result.Variables[0].Value.Should().Be("my-server.example.com");
        result.Variables[0].Description.Should().Be("Target hostname");

        var def = JsonSerializer.Deserialize<JsonElement>(result.Workflows[0].DefinitionJson);
        var script = ActivityNodes(def)[0].GetProperty("data").GetProperty("config").GetProperty("script").GetString();
        script.Should().Contain("{{globals.MyHost}}");
    }

    [Fact]
    public void Parse_GlobalVariableNamesOutsideTheGrammar_EveryReferenceResolvesToItsOwnValue()
    {
        string[] names =
        [
            "Größe", "Groesse", "Größe", "Straße Süd", "Café", "変数", "データ", "plain_name-1",
            new string('ä', 80), new string('ä', 80) + "x",
        ];
        var variables = names.Select((name, i) => (Id: Guid.NewGuid(), Name: name, Value: $"value-{i}")).ToArray();

        var result = Importer.Parse(ExportWithVariables(variables));

        result.Variables.Should().HaveCount(names.Length);
        result.Variables.Select(v => v.Name).Should().OnlyHaveUniqueItems()
            .And.OnlyContain(name => Regex.IsMatch(name, @"^[A-Za-z0-9_\-]{1,100}$"));

        var stored = result.Variables.ToDictionary(v => v.Name, v => v.Value);
        var definition = JsonSerializer.Deserialize<JsonElement>(result.Workflows[0].DefinitionJson);
        ActivityNodes(definition)
            .Select(n => n.GetProperty("data").GetProperty("config").GetProperty("script").GetString())
            .Select(script => VariableResolver.ResolveStringValue(
                script, new Dictionary<string, ActivityResult>(), new Dictionary<string, string>(), stored))
            .Should().Equal(variables.Select(v => v.Value));
    }

    [Theory]
    [InlineData("Größe", "Groesse")]
    [InlineData("ÄÖÜ äöü ß", "AeOeUe_aeoeue_ss")]
    [InlineData("Cafe\u0301", "Cafe")]
    [InlineData("変数", "imported_variable")]
    [InlineData("My Host", "My_Host")]
    [InlineData("MyHost_1-a", "MyHost_1-a")]
    public void Parse_GlobalVariableName_IsConvertedToTheRuntimeGrammar(string source, string expected)
    {
        var result = Importer.Parse(ExportWithVariables((Guid.NewGuid(), source, "x")));

        result.Variables.Should().ContainSingle().Which.Name.Should().Be(expected);
        result.Warnings.Any(w => w.Contains($"'{source}' renamed to '{expected}'")).Should().Be(source != expected);
    }

    [Fact]
    public void Parse_ConvertedVariableName_NeverTakesAValidNameThatComesLater()
    {
        var result = Importer.Parse(ExportWithVariables(
            (Guid.NewGuid(), "Größe", "converted"), (Guid.NewGuid(), "GROESSE", "original")));

        result.Variables.Select(v => (v.Name, v.Value)).Should().Equal(
            ("Groesse_2", "converted"), ("GROESSE", "original"));
    }

    /// <summary>An export with one script per variable; each script holds only that reference.</summary>
    private static string ExportWithVariables(params (Guid Id, string Name, string Value)[] variables)
    {
        var policyXml = PolicyWith("RB", variables.Select((v, i) =>
            ActivityXml(Guid.NewGuid(), $"Script {i}", "Run .Net Script",
                props: new[] { ("ScriptBody", "`d.T.~Vb/{" + v.Id + "}`d.T.~Vb/") })).ToArray());
        var variableXml = string.Concat(variables.Select(v => $$"""
            <Object>
              <UniqueID datatype="string">{{{v.Id}}}</UniqueID>
              <Name datatype="string">{{v.Name}}</Name>
              <ObjectTypeName datatype="string">Variable</ObjectTypeName>
              <Value datatype="string">{{v.Value}}</Value>
            </Object>
            """));
        return $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <ExportData>
              <Policies><Folder><Name>Policies</Name>{{policyXml}}</Folder></Policies>
              <GlobalSettings><Variables><Folder><Objects>{{variableXml}}</Objects></Folder></Variables></GlobalSettings>
            </ExportData>
            """;
    }

    [Fact]
    public void Parse_ExecutionDataReference_RewrittenToStepParam()
    {
        var srcId = Guid.NewGuid();
        var dstId = Guid.NewGuid();
        var script = "$t = '`d.T.~Ed/{" + srcId + "}.LastModificationDateTime`d.T.~Ed/'";
        var xml = BuildExport(PolicyWith("RB",
            objects: new[]
            {
                ActivityXml(srcId, "Get", "Get File Status", props: new[] { ("SourcePath", @"C:\x.log") }),
                ActivityXml(dstId, "Use", "Run .Net Script", props: new[] { ("ScriptBody", script) }),
            }));

        var result = Importer.Parse(xml);
        var def = JsonSerializer.Deserialize<JsonElement>(result.Workflows[0].DefinitionJson);
        var useNode = def.GetProperty("nodes").EnumerateArray()
            .First(n => n.GetProperty("id").GetString() == dstId.ToString());
        // References resolve through the source node's outputVariable, derived from its SCOrch
        // name,
        // so an imported canvas shows "{{Get.param.X}}" rather than a bare GUID.
        var scriptOut = useNode.GetProperty("data").GetProperty("config").GetProperty("script").GetString();
        scriptOut.Should().Contain("{{Get.param.LastModificationDateTime}}");
    }

    [Fact]
    public void Parse_MonitorWithUnsupportedCondition_StaysTheOnlyTriggerAndIsDisabled()
    {
        var monitor = Guid.NewGuid();
        var step = Guid.NewGuid();
        var xml = BuildExport(PolicyWith("RB",
            objects: new[]
            {
                ActivityXml(monitor, "Watch", "Monitor Folder", props: new[] { ("Path", @"C:\Inbox") }),
                ActivityXml(step, "Work", "Run .Net Script", props: new[] { ("ScriptBody", "x") }),
                LinkXml(Guid.NewGuid(), monitor, step),
            }));

        var result = Importer.Parse(xml);

        var nodes = JsonSerializer.Deserialize<JsonElement>(result.Workflows[0].DefinitionJson)
            .GetProperty("nodes").EnumerateArray().Select(node => node.GetProperty("data")).ToList();
        nodes.Should().HaveCount(2, "a manual trigger would only start the disabled monitor");
        var trigger = nodes.Single(data => data.GetProperty("activityType").GetString() == "fileWatcherTrigger");
        trigger.GetProperty("disabled").GetBoolean().Should().BeTrue();
        result.Warnings.Should().Contain(warning => warning.Contains("'Watch'") && warning.Contains("imported disabled"));
    }

    [Fact]
    public void Parse_DisabledLink_SurfacesDisabledFlagOnEdge()
    {
        var srcId = Guid.NewGuid();
        var dstId = Guid.NewGuid();
        var xml = BuildExport(PolicyWith("RB",
            objects: new[]
            {
                ActivityXml(srcId, "Src", "Run .Net Script", props: new[] { ("ScriptBody", "x") }),
                ActivityXml(dstId, "Dst", "Run .Net Script", props: new[] { ("ScriptBody", "y") }),
                LinkXml(Guid.NewGuid(), srcId, dstId, enabled: false),
            }));

        var result = Importer.Parse(xml);
        var def = JsonSerializer.Deserialize<JsonElement>(result.Workflows[0].DefinitionJson);
        def.GetProperty("edges")[0].GetProperty("data").GetProperty("disabled").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void Parse_RealisticPolicy_ProducesExpectedShape()
    {
        // Mini-reproduction of the user's real export: a schedule -> get-file -> compare -> email
        // chain with real link-trigger conditions + variable substitution.
        var varGuid = Guid.NewGuid();
        var schedule = Guid.NewGuid();
        var getFile = Guid.NewGuid();
        var compare = Guid.NewGuid();
        var sendEmail = Guid.NewGuid();

        var getFilePath = "\\\\`d.T.~Vb/{" + varGuid + "}`d.T.~Vb/\\c$\\App.log";
        var compareScript = "$t = '`d.T.~Ed/{" + getFile + "}.LastModificationDateTime`d.T.~Ed/'";
        var scheduleXml = ActivityXml(schedule, "Every hour", "Monitor Date/Time", x: -879, y: 152, props: new[]
        {
            ("Type", "interval"), ("EveryDayValue", "0"), ("EveryHourValue", "0"),
            ("EveryMinuteValue", "60"), ("TriggerImmediately", "TRUE"),
        });
        var getFileXml = ActivityXml(getFile, "check if logfile exists", "Get File Status", x: -729, y: 152,
            props: new[] { ("SourcePath", getFilePath) });
        var compareXml = ActivityXml(compare, "Script check", "Run .Net Script", x: -579, y: 152, props: new[]
        {
            ("ScriptType", "PowerShell"),
            ("ScriptBody", compareScript),
        });
        var emailXml = ActivityXml(sendEmail, "send alert", "Send Email", x: -354, y: 152, props: new[]
        {
            ("Subject", "Alert"), ("MessageContent", "Log entry detected"),
            ("SenderAddress", "alerts@example.com"), ("OutgoingServer", "smtp.example.com"),
        });
        var link1Xml = LinkXml(Guid.NewGuid(), schedule, getFile);
        var link2Xml = LinkXml(Guid.NewGuid(), getFile, compare,
            triggerData: "{" + getFile + "}.FileExists", triggerCondition: "equals", triggerValue: "True");
        var link3Xml = LinkXml(Guid.NewGuid(), compare, sendEmail,
            triggerData: "{" + compare + "}.recentLogEntryFound", triggerCondition: "equals", triggerValue: "True");

        var varObj = $$"""
            <Object>
              <UniqueID datatype="string">{{{varGuid}}}</UniqueID>
              <Name datatype="string">TargetServer</Name>
              <ObjectTypeName datatype="string">Variable</ObjectTypeName>
              <Value datatype="string">server01</Value>
            </Object>
            """;

        var xml = $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <ExportData>
              <Policies>
                <Folder>
                  <UniqueID>{00000000-0000-0000-0000-000000000000}</UniqueID>
                  <Name>Policies</Name>
                  <Policy>
                    <UniqueID datatype="string">{33EEBB54-ACF6-479E-946A-2DA74C7B5ED0}</UniqueID>
                    <Name datatype="string">Monitor log file</Name>
                    <Description datatype="null"></Description>
                    {{scheduleXml}}
                    {{getFileXml}}
                    {{compareXml}}
                    {{emailXml}}
                    {{link1Xml}}
                    {{link2Xml}}
                    {{link3Xml}}
                  </Policy>
                </Folder>
              </Policies>
              <GlobalSettings>
                <Variables>
                  <Folder>
                    <UniqueID>{00000000-0000-0000-0000-000000000005}</UniqueID>
                    <Objects>
                      {{varObj}}
                    </Objects>
                  </Folder>
                </Variables>
              </GlobalSettings>
            </ExportData>
            """;

        var result = Importer.Parse(xml);

        result.Errors.Should().BeEmpty();
        result.Workflows.Should().HaveCount(1);
        var wf = result.Workflows[0];
        wf.Name.Should().Be("Monitor log file");
        wf.ActivityCount.Should().Be(4);

        var def = JsonSerializer.Deserialize<JsonElement>(wf.DefinitionJson);
        def.GetProperty("nodes").GetArrayLength().Should().Be(4);
        def.GetProperty("edges").GetArrayLength().Should().Be(3);

        // Variable reference on getFile node's path was rewritten to {{globals.TargetServer}}
        var getFileNode = def.GetProperty("nodes").EnumerateArray()
            .First(n => n.GetProperty("id").GetString() == getFile.ToString());
        getFileNode.GetProperty("data").GetProperty("config").GetProperty("path").GetString()
            .Should().Contain("{{globals.TargetServer}}");

        // The second edge (getFile -> compare) has a comparison expression against
        // the getFile step's FileExists param.
        var edges = def.GetProperty("edges").EnumerateArray().ToList();
        var condEdge = edges.First(e =>
            e.GetProperty("source").GetString() == getFile.ToString()
            && e.GetProperty("target").GetString() == compare.ToString());
        var expr = condEdge.GetProperty("data").GetProperty("conditionExpression");
        expr.GetProperty("type").GetString().Should().Be("comparison");
        expr.GetProperty("left").GetProperty("paramName").GetString().Should().Be("FileExists");

        result.Variables.Should().ContainSingle(v => v.Name == "TargetServer" && v.Value == "server01");
    }

    [Fact]
    public void Parse_EncryptedVariable_MarkedAsSecretWithPlaceholder()
    {
        var varId = Guid.NewGuid();
        var encryptedValue = "`d.T.~Ec/`d.T.~De/opSCGB7iz1kNL/YMbVAAb8y2j23PnGLY5KMrlytVmTE`d.T.~De/";
        var xml = $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <ExportData>
              <Policies>
                <Folder>
                  <UniqueID>{{{Guid.Empty}}}</UniqueID>
                  <Name>Policies</Name>
                </Folder>
              </Policies>
              <GlobalSettings>
                <Variables>
                  <Folder>
                    <UniqueID>{00000000-0000-0000-0000-000000000005}</UniqueID>
                    <Objects>
                      <Object>
                        <UniqueID datatype="string">{{{varId}}}</UniqueID>
                        <Name datatype="string">SmtpPassword</Name>
                        <ObjectTypeName datatype="string">Variable</ObjectTypeName>
                        <Value datatype="string">{{encryptedValue}}</Value>
                      </Object>
                    </Objects>
                  </Folder>
                </Variables>
              </GlobalSettings>
            </ExportData>
            """;

        var result = Importer.Parse(xml);

        result.Variables.Should().HaveCount(1);
        var v = result.Variables[0];
        v.Name.Should().Be("SmtpPassword");
        v.IsSecret.Should().BeTrue();
        v.Value.Should().Be("[ENCRYPTED - set actual value after import]");
        result.Warnings.Should().ContainSingle(w => w.Contains("SmtpPassword") && w.Contains("encrypted"));
    }

    /// <summary>
    /// SCOrch's data bus is run-scoped: an activity may read any earlier activity's published data,
    /// including one on a parallel branch. NodePilot resolves ancestors only, so such a reference
    /// imports as a well-formed template that can never resolve — and inside a runScript body it
    /// stays as literal text, letting the step run green with the placeholder in it.
    /// </summary>
    [Fact]
    public void Parse_ReferenceAcrossParallelBranches_IsReported()
    {
        var root = Guid.NewGuid();
        var branchA = Guid.NewGuid();
        var branchB = Guid.NewGuid();
        var crossReference = "$x = '\\`d.T.~Ed/{" + branchA + "}.result\\`d.T.~Ed/'";

        var xml = BuildExport(PolicyWith("Fork", new[]
        {
            ActivityXml(root, "Root", "Run .Net Script", props: new[] { ("ScriptBody", "start") }),
            ActivityXml(branchA, "Branch A", "Run .Net Script", props: new[] { ("ScriptBody", "a") }),
            ActivityXml(branchB, "Branch B", "Run .Net Script", props: new[] { ("ScriptBody", crossReference) }),
            LinkXml(Guid.NewGuid(), root, branchA),
            LinkXml(Guid.NewGuid(), root, branchB),
        }));

        var result = Importer.Parse(xml);

        result.Warnings.Should().ContainSingle(w =>
            w.Contains("Branch B") && w.Contains("predecessor path"));
    }

    /// <summary>
    /// SCOrch activity names are not unique within a runbook, and two nodes sharing an
    /// outputVariable make downstream references resolve to whichever ran last.
    /// </summary>
    [Fact]
    public void Parse_ActivitiesSharingAName_GetDistinctOutputVariables()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var xml = BuildExport(PolicyWith("Dupes", new[]
        {
            ActivityXml(first, "Check", "Run .Net Script", props: new[] { ("ScriptBody", "1") }),
            ActivityXml(second, "Check", "Run .Net Script", props: new[] { ("ScriptBody", "2") }),
        }));

        var def = JsonSerializer.Deserialize<JsonElement>(Importer.Parse(xml).Workflows[0].DefinitionJson);
        var names = ActivityNodes(def)
            .Select(n => n.GetProperty("data").GetProperty("outputVariable").GetString())
            .ToList();

        names.Should().BeEquivalentTo(["Check", "Check_2"]);
    }

    /// <summary>
    /// The value a script writes to the bus resolves; a name it never assigns does not. Both sides
    /// matter: silence on the first, a warning on the second.
    /// </summary>
    [Fact]
    public void Parse_ScriptPublishedValues_AreRecognised_ButUnknownOnesAreReported()
    {
        var srcId = Guid.NewGuid();
        var dstId = Guid.NewGuid();
        var consumer = "$a = '\\`d.T.~Ed/{" + srcId + "}.harvested\\`d.T.~Ed/'\n"
                     + "$b = '\\`d.T.~Ed/{" + srcId + "}.neverAssigned\\`d.T.~Ed/'";

        var xml = BuildExport(PolicyWith("RB", new[]
        {
            ActivityXml(srcId, "Producer", "Run .Net Script",
                props: new[] { ("ScriptBody", "$harvested = Get-Date") }),
            ActivityXml(dstId, "Consumer", "Run .Net Script", props: new[] { ("ScriptBody", consumer) }),
            LinkXml(Guid.NewGuid(), srcId, dstId),
        }));

        var result = Importer.Parse(xml);

        result.Warnings.Should().NotContain(w => w.Contains("param.harvested"),
            "the script assigns $harvested, so runScript publishes it");
        result.Warnings.Should().ContainSingle(w => w.Contains("param.neverAssigned"));
    }

    /// <summary>
    /// SCOrch encodes a link's outcome trigger as a SET joined by '#'. The classic error link is
    /// "warning#failed"; reading it as a single token left every one of those unparsed, so the link
    /// that routes a runbook's failures came out unconditional and fired on success too.
    /// </summary>
    [Theory]
    [InlineData("success", ".success")]
    [InlineData("success#warning", ".success")]
    [InlineData("warning#failed", ".failed")]
    [InlineData("failed", ".failed")]
    public void Parse_StatusTriggerOutcomeSet_PicksTheRightBranch(string value, string expectedSuffix)
    {
        var srcId = Guid.NewGuid();
        var dstId = Guid.NewGuid();
        var xml = BuildExport(PolicyWith("RB", new[]
        {
            ActivityXml(srcId, "Src", "Run .Net Script", props: new[] { ("ScriptBody", "x") }),
            ActivityXml(dstId, "Dst", "Run .Net Script", props: new[] { ("ScriptBody", "y") }),
            LinkXml(Guid.NewGuid(), srcId, dstId,
                triggerData: "{" + srcId + "}", triggerCondition: "", triggerValue: value),
        }));

        var def = JsonSerializer.Deserialize<JsonElement>(Importer.Parse(xml).Workflows[0].DefinitionJson);
        var edge = def.GetProperty("edges").EnumerateArray()
            .Single(e => e.GetProperty("source").GetString() == srcId.ToString());

        edge.GetProperty("data").GetProperty("condition").GetString()
            .Should().Be(srcId + expectedSuffix);
    }

    // ---- helpers ----------------------------------------------------------------------------

    // ---------------------------------------------- MaxParallelRequests (job concurrency)

    [Theory]
    [InlineData("1", 1)]
    [InlineData("5", 5)]
    [InlineData("1000", 1000)]
    public void Parse_MaxParallelRequests_BecomesTheConcurrencyLimit(string raw, int expected)
    {
        // Carried over as-is, including 1: an imported runbook keeps the job concurrency it had
        // in Orchestrator rather than silently becoming unlimited.
        var result = Importer.Parse(BuildExport(PolicyWithConcurrency("wf", raw)));

        result.Workflows.Should().ContainSingle()
            .Which.MaxConcurrentExecutions.Should().Be(expected);
    }

    [Fact]
    public void Parse_WithoutMaxParallelRequests_ImportsUnlimited()
    {
        var result = Importer.Parse(BuildExport(PolicyWith("wf", [])));

        result.Workflows.Should().ContainSingle()
            .Which.MaxConcurrentExecutions.Should().BeNull();
    }

    [Fact]
    public void Parse_NullTypedMaxParallelRequests_ImportsUnlimited()
    {
        // Orchestrator writes datatype="null" with an empty body for unset properties.
        var result = Importer.Parse(BuildExport(PolicyWithConcurrency("wf", "", datatype: "null")));

        result.Workflows.Should().ContainSingle()
            .Which.MaxConcurrentExecutions.Should().BeNull();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("99999")]
    [InlineData("lots")]
    public void Parse_UnsupportedMaxParallelRequests_ImportsUnlimitedAndWarns(string raw)
    {
        var result = Importer.Parse(BuildExport(PolicyWithConcurrency("wf", raw)));

        result.Workflows.Should().ContainSingle()
            .Which.MaxConcurrentExecutions.Should().BeNull();
        result.Warnings.Should().ContainMatch("*MaxParallelRequests*");
    }

    private static string PolicyWithConcurrency(string name, string raw, string datatype = "int")
    {
        var escaped = System.Security.SecurityElement.Escape(name);
        return $$"""
            <Policy>
              <UniqueID datatype="string">{{{Guid.NewGuid()}}}</UniqueID>
              <Name datatype="string">{{escaped}}</Name>
              <Description datatype="null"></Description>
              <MaxParallelRequests datatype="{{datatype}}">{{raw}}</MaxParallelRequests>
            </Policy>
            """;
    }

    private static string BuildExport(string policyXml) => $$"""
        <?xml version="1.0" encoding="utf-8"?>
        <ExportData>
          <Policies>
            <Folder>
              <UniqueID>{{{Guid.Empty}}}</UniqueID>
              <Name>Policies</Name>
              {{policyXml}}
            </Folder>
          </Policies>
        </ExportData>
        """;

    private static string PolicyWith(string name, IEnumerable<string> objects)
    {
        var joined = string.Join("\n", objects);
        var escaped = System.Security.SecurityElement.Escape(name);
        return $$"""
            <Policy>
              <UniqueID datatype="string">{{{Guid.NewGuid()}}}</UniqueID>
              <Name datatype="string">{{escaped}}</Name>
              <Description datatype="null"></Description>
              {{joined}}
            </Policy>
            """;
    }

    private static string ActivityXml(Guid id, string name, string typeName,
        double x = 0, double y = 0, IEnumerable<(string Key, string Value)>? props = null)
    {
        var extra = string.Join("\n",
            (props ?? Array.Empty<(string, string)>()).Select(p =>
                "<" + p.Key + " datatype=\"string\">" + System.Security.SecurityElement.Escape(p.Value) + "</" + p.Key + ">"));
        var escapedName = System.Security.SecurityElement.Escape(name);
        return $$"""
            <Object>
              <UniqueID datatype="string">{{{id}}}</UniqueID>
              <Name datatype="string">{{escapedName}}</Name>
              <PositionX datatype="int">{{x}}</PositionX>
              <PositionY datatype="int">{{y}}</PositionY>
              <ObjectType datatype="string">{{{Guid.NewGuid()}}}</ObjectType>
              <ObjectTypeName datatype="string">{{typeName}}</ObjectTypeName>
              <Enabled datatype="bool">TRUE</Enabled>
              {{extra}}
            </Object>
            """;
    }

    private static string LinkXml(Guid id, Guid src, Guid dst,
        bool enabled = true, string? triggerData = null, string? triggerCondition = null, string? triggerValue = null)
    {
        var triggers = triggerData is null ? "" : $$"""
            <TRIGGERS>
              <Entry>
                <UniqueID datatype="string">{{{Guid.NewGuid()}}}</UniqueID>
                <Type datatype="string">trigger</Type>
                <Condition datatype="string">{{triggerCondition}}</Condition>
                <Data datatype="string">{{triggerData}}</Data>
                <Value datatype="string">{{triggerValue}}</Value>
                <GroupID datatype="int">0</GroupID>
              </Entry>
            </TRIGGERS>
            """;
        var enabledStr = enabled ? "TRUE" : "FALSE";
        return $$"""
            <Object>
              <UniqueID datatype="string">{{{id}}}</UniqueID>
              <Name datatype="string">Link</Name>
              <ObjectType datatype="string">{7A65BD17-9532-4D07-A6DA-E0F89FA0203E}</ObjectType>
              <ObjectTypeName datatype="string">Link</ObjectTypeName>
              <Enabled datatype="bool">{{enabledStr}}</Enabled>
              <SourceObject datatype="string">{{{src}}}</SourceObject>
              <TargetObject datatype="string">{{{dst}}}</TargetObject>
              <And datatype="bool">FALSE</And>
              {{triggers}}
            </Object>
            """;
    }
}
