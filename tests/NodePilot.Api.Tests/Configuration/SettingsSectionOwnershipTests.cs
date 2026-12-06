using System.Text.Json.Nodes;
using FluentAssertions;
using NodePilot.Api.Configuration;
using Xunit;

namespace NodePilot.Api.Tests.Configuration;

public sealed class SettingsSectionOwnershipTests
{
    private static readonly string[] ManagedKeys =
    [
        "Llm:Enabled", "Llm:Profiles:a:Name", "Llm:Profiles:b:Name", "Llm:Proxy:Mode", "Llm:Mappings",
    ];

    private static JsonObject Merge(string written, string? previous)
    {
        var section = JsonNode.Parse(written)!.AsObject();
        SettingsSectionOwnership.PreserveUnmanaged(
            section, previous is null ? null : JsonNode.Parse(previous)!.AsObject(), "Llm", ManagedKeys);
        return section;
    }

    [Fact]
    public void PreserveUnmanaged_NoPreviousSection_LeavesTheWrittenSectionUnchanged()
    {
        Merge("""{"Enabled":true}""", null).ToJsonString().Should().Be("""{"Enabled":true}""");
    }

    [Fact]
    public void PreserveUnmanaged_UnmanagedScalarArrayAndObject_AreKept()
    {
        var merged = Merge("""{"Enabled":true}""",
            """{"Enabled":false,"Extra":1,"List":["x","y"],"Tree":{"Leaf":"v"},"Empty":null}""");

        merged["Enabled"]!.GetValue<bool>().Should().BeTrue("the written value wins");
        merged["Extra"]!.GetValue<int>().Should().Be(1);
        merged["List"]!.ToJsonString().Should().Be("""["x","y"]""");
        merged["Tree"]!["Leaf"]!.GetValue<string>().Should().Be("v");
        merged.ContainsKey("Empty").Should().BeTrue();
    }

    [Fact]
    public void PreserveUnmanaged_UnmanagedKeyInsideAWrittenObject_IsKept()
    {
        var merged = Merge("""{"Proxy":{"Mode":"off"}}""", """{"Proxy":{"Mode":"custom","Extra":"keep"}}""");

        merged["Proxy"]!["Mode"]!.GetValue<string>().Should().Be("off");
        merged["Proxy"]!["Extra"]!.GetValue<string>().Should().Be("keep");
    }

    [Fact]
    public void PreserveUnmanaged_ManagedKeyLeftOut_StaysRemoved()
    {
        Merge("""{}""", """{"Enabled":true}""").ContainsKey("Enabled").Should().BeFalse();
    }

    [Fact]
    public void PreserveUnmanaged_ManagedEntryLeftOut_IsRemovedWithItsUnmanagedKeys()
    {
        var merged = Merge("""{"Profiles":{"a":{"Name":"A"}}}""",
            """{"Profiles":{"a":{"Name":"old"},"b":{"Name":"B","Extra":"x"}}}""");

        merged["Profiles"]!.AsObject().Select(p => p.Key).Should().Equal("a");
    }

    [Fact]
    public void PreserveUnmanaged_ManagedDictionary_IsReplacedAsAWhole()
    {
        var merged = Merge("""{"Mappings":{"new":"1"}}""", """{"Mappings":{"old":"2"}}""");

        merged["Mappings"]!.ToJsonString().Should().Be("""{"new":"1"}""");
    }

    [Fact]
    public void PreserveUnmanaged_KeyCaseDiffers_MatchesTheWrittenKey()
    {
        var merged = Merge("""{"Proxy":{"Mode":"off"}}""", """{"proxy":{"mode":"custom","Extra":"keep"}}""");

        merged.Count.Should().Be(1);
        merged["Proxy"]!["Mode"]!.GetValue<string>().Should().Be("off");
        merged["Proxy"]!["Extra"]!.GetValue<string>().Should().Be("keep");
    }
}
