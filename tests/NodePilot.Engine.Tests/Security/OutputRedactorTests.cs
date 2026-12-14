using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using NodePilot.Core.Interfaces;
using NodePilot.Engine.Security;
using Xunit;

namespace NodePilot.Engine.Tests.Security;

public class OutputRedactorTests
{
    [Theory]
    [InlineData("ghp_")]
    [InlineData("gho_")]
    [InlineData("ghu_")]
    [InlineData("ghs_")]
    [InlineData("ghr_")]
    public void GitHubToken_RetainsOnlyPrefix(string prefix)
    {
        var token = prefix + new string('a', 36);
        Default().Redact("token " + token + " end").Should().Be("token " + prefix + "*** end");
    }

    [Fact]
    public void PrivateKeyWithoutEndMarker_RedactsRemainingMaterial()
    {
        // Assembled at runtime so the secret scanner does not flag the fixture.
        const string kind = "PRIVATE" + " KEY";
        Default().Redact($"before\n-----BEGIN {kind}-----\nsynthetic-key-material")
            .Should().Be($"before\n-----BEGIN {kind}-----***");
    }

    private static OutputRedactor Default() => new();

    private static OutputRedactor WithTestingEnvDisabled()
    {
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Logging:Redaction:Enabled"] = "false" })
            .Build();
        // Set Testing env so the flag is honoured
        var prev = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT");
        Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", "Testing");
        try { return new OutputRedactor(cfg); }
        finally { Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", prev); }
    }

    [Fact]
    public void Redact_NullInput_ReturnsNull()
    {
        Default().Redact((string?)null).Should().BeNull();
    }

    [Fact]
    public void Redact_EmptyString_ReturnsEmpty()
    {
        Default().Redact("").Should().BeEmpty();
    }

    [Fact]
    public void Redact_KeyEqualsValue_RedactsValue()
    {
        var result = Default().Redact("password=supersecret");
        result.Should().Contain("password=");
        result.Should().Contain("***");
        result.Should().NotContain("supersecret");
    }

    [Fact]
    public void Redact_KeyColonValue_RedactsValue()
    {
        var result = Default().Redact("token: mytoken123");
        result.Should().Contain("***");
        result.Should().NotContain("mytoken123");
    }

    [Fact]
    public void Redact_JsonPasswordField_RedactsValue()
    {
        var result = Default().Redact("{\"password\": \"abc123\"}");
        result.Should().Contain("***");
        result.Should().NotContain("abc123");
    }

    [Fact]
    public void Redact_ApiKey_RedactsValue()
    {
        var result = Default().Redact("api_key=AAAAABBBBBCCCCC");
        result.Should().Contain("***");
        result.Should().NotContain("AAAAABBBBBCCCCC");
    }

    [Fact]
    public void Redact_BearerToken_RedactsValue()
    {
        var result = Default().Redact("Authorization: Bearer eyJhbGciOiJIUzI1NiJ9");
        result.Should().Contain("***");
        result.Should().NotContain("eyJhbGciOiJIUzI1NiJ9");
    }

    [Fact]
    public void Redact_ConnectionStringPassword_RedactsValue()
    {
        var result = Default().Redact("Server=db;Password=secret;Database=test");
        result.Should().Contain("***");
        result.Should().NotContain("=secret");
    }

    [Fact]
    public void Redact_CleanInput_ReturnsUnchanged()
    {
        var input = "Workflow completed. Steps=5. Duration=1200ms.";
        Default().Redact(input).Should().Be(input);
    }

    [Fact]
    public void Redact_DoubleQuotedPassword_RedactsValue()
    {
        var result = Default().Redact("password = \"my secret value\"");
        result.Should().Contain("***");
        result.Should().NotContain("my secret value");
    }

    [Fact]
    public void Redact_SingleQuotedPassword_RedactsValue()
    {
        var result = Default().Redact("password = 'my secret value'");
        result.Should().Contain("***");
        result.Should().NotContain("my secret value");
    }

    [Fact]
    public void Redact_ActivityResult_RedactsBothOutputs()
    {
        var result = new ActivityResult
        {
            Success = true,
            Output = "token=abc123",
            ErrorOutput = "password=err_secret",
            OutputParameters = new Dictionary<string, string> { ["msg"] = "token=paramvalue" }
        };
        var redacted = Default().Redact(result);
        redacted.Output.Should().NotContain("abc123");
        redacted.ErrorOutput.Should().NotContain("err_secret");
        redacted.OutputParameters["msg"].Should().NotContain("paramvalue");
    }

    [Fact]
    public void Redact_ActivityResult_PreservesSuccessAndDuration()
    {
        var dur = TimeSpan.FromSeconds(3);
        var result = new ActivityResult { Success = true, Duration = dur, Output = "ok" };
        var redacted = Default().Redact(result);
        redacted.Success.Should().BeTrue();
        redacted.Duration.Should().Be(dur);
    }

    [Theory]
    [InlineData("dbPassword")]
    [InlineData("step.param.clientSecret")]
    [InlineData("manual.apiKey")]
    [InlineData("webhookHeader_X-NodePilot-Signature")]
    [InlineData("webhookHeader_X_Auth")]
    [InlineData("webhookHeader_X_Vendor_Key")]
    [InlineData("webhookQuery_sig")]
    [InlineData("webhookQuery_vendor_key")]
    [InlineData("connectionString")]
    [InlineData("refreshToken")]
    public void RedactNamedValue_SensitiveQualifiedOrCamelCaseName_RedactsOpaqueValue(string name)
    {
        Default().RedactNamedValue(name, "opaque-value-with-no-regex-trigger")
            .Should().Be(OutputRedactor.Placeholder);
    }

    [Theory]
    [InlineData("promptTokens")]
    [InlineData("completionTokens")]
    [InlineData("totalTokens")]
    [InlineData("monkey")]
    [InlineData("publicKeyAlgorithm")]
    [InlineData("jwtIssuer")]
    [InlineData("webhookQuery_role")]
    [InlineData("webhookHeader_X-Correlation-Id")]
    public void RedactNamedValue_NonSecretMetadataName_PreservesCleanValue(string name)
    {
        Default().RedactNamedValue(name, "42").Should().Be("42");
    }

    [Fact]
    public void RedactInputParametersJson_ProtectsHistoricalWebhookSecrets()
    {
        const string oldRow = """{"webhookHeader_X_Auth":"synthetic-opaque-credential","webhookQuery_sig":"synthetic-opaque-credential","webhookQuery_role":"admin"}""";

        var redacted = Default().RedactInputParametersJson(oldRow);

        redacted.Should().NotContain("synthetic-opaque-credential");
        redacted.Should().Contain("\"webhookQuery_role\":\"admin\"");
    }

    [Fact]
    public void RedactInputParametersJson_TruncatedHistoricalRowFailsClosed()
    {
        Default().RedactInputParametersJson(
                "{\"webhookQuery_sig\":\"synthetic-opaque-credential\"")
            .Should().Be(OutputRedactor.Placeholder);
    }

    [Fact]
    public void Redact_ActivityResult_UsesParameterNameButPreservesRawDownstreamResult()
    {
        var raw = new ActivityResult
        {
            Success = true,
            OutputParameters = new Dictionary<string, string>
            {
                ["dbPassword"] = "hunter2",
                ["promptTokens"] = "42",
            }
        };

        var sanitized = Default().Redact(raw);

        sanitized.OutputParameters["dbPassword"].Should().Be(OutputRedactor.Placeholder);
        sanitized.OutputParameters["promptTokens"].Should().Be("42");
        raw.OutputParameters["dbPassword"].Should().Be("hunter2",
            "the engine must retain the raw result for explicit downstream workflow data flow");
    }

    [Fact]
    public void Redact_ActivityResult_ConfidentialValueMaskedEverywhereButRawResultUnchanged()
    {
        const string generated = "Qx7#mV2$pL9";
        var raw = new ActivityResult
        {
            Success = true,
            Output = generated,
            ErrorOutput = $"warning near {generated}",
            TraceOutput = $"echo {generated}",
            OutputParameters = new Dictionary<string, string>
            {
                ["text"] = generated,
                ["length"] = "11",
            },
            ConfidentialValues = [generated],
        };

        var sanitized = Default().Redact(raw);

        sanitized.Output.Should().Be(OutputRedactor.Placeholder);
        sanitized.ErrorOutput.Should().Be("warning near ***");
        sanitized.TraceOutput.Should().Be("echo ***");
        sanitized.OutputParameters["text"].Should().Be(OutputRedactor.Placeholder);
        sanitized.OutputParameters["length"].Should().Be("11");
        raw.Output.Should().Be(generated, "downstream steps read the raw result");
        raw.OutputParameters["text"].Should().Be(generated);
    }

    [Fact]
    public void Redact_ActivityResult_ConfidentialValueInJsonOutput_MasksEscapedForm()
    {
        // The default JSON encoder escapes '+' and '<', as in a junction's aggregate output.
        const string generated = "ab+cd<ef";
        var raw = new ActivityResult
        {
            Success = true,
            Output = JsonSerializer.Serialize(new { values = new { text = generated } }),
            ConfidentialValues = [generated],
        };

        var sanitized = Default().Redact(raw);

        sanitized.Output.Should().Be("""{"values":{"text":"***"}}""");
    }

    [Fact]
    public void Redact_ActivityResult_OverlappingConfidentialValues_MasksLongestWhole()
    {
        var raw = new ActivityResult
        {
            Success = true,
            Output = "xabcx and abc",
            ConfidentialValues = ["abc", "xabcx"],
        };

        Default().Redact(raw).Output.Should().Be("*** and ***");
    }

    [Fact]
    public void Redact_ActivityResultWithConfidentialValues_MasksOwnAndUpstreamLiteralsInEveryField()
    {
        var raw = new ActivityResult
        {
            Success = false,
            Output = "own=opaqueOwn1 up=opaqueUp2",
            ErrorOutput = "failed for opaqueOwn1",
            TraceOutput = "echo opaqueUp2",
            OutputParameters = new Dictionary<string, string> { ["result"] = "opaqueUp2", ["count"] = "1" },
            ConfidentialValues = ["opaqueOwn1"],
        };

        var sanitized = Default().Redact(raw, ["opaqueUp2"]);

        sanitized.Output.Should().Be("own=*** up=***");
        sanitized.ErrorOutput.Should().Be("failed for ***");
        sanitized.TraceOutput.Should().Be("echo ***");
        sanitized.OutputParameters["result"].Should().Be(OutputRedactor.Placeholder);
        sanitized.OutputParameters["count"].Should().Be("1");
        sanitized.ConfidentialValues.Should().BeEmpty("the redacted copy must not carry the secrets");
        raw.Output.Should().Contain("opaqueOwn1", "the engine keeps the raw result for the data bus");
    }

    [Fact]
    public void Redact_ConfidentialValueInJsonEscapedForm_IsMasked()
    {
        Default().Redact("""{"result":"opaque+Value"}""", ["opaque+Value"])
            .Should().Be("""{"result":"***"}""");
    }

    [Fact]
    public void Redact_OverlappingConfidentialValues_MasksLongestValueWhole()
    {
        Default().Redact("a=opaqueAbc b=opaqueAbcDef", ["opaqueAbc", "opaqueAbcDef"])
            .Should().Be("a=*** b=***");
    }

    [Fact]
    public void Redact_BlankConfidentialValues_LeavesTextUnchanged()
    {
        Default().Redact("plain output text", ["", " "]).Should().Be("plain output text");
    }

    [Fact]
    public void Redact_ConfidentialValueWithLoneSurrogate_MasksWithoutThrowing()
    {
        // StepRunner's failure path redacts with these values, so the redactor must never throw.
        const string value = "opaque\uD800Value";
        Default().Redact($"x {value} y", [value]).Should().Be("x *** y");
    }

    [Fact]
    public void Redact_WhenDisabledInTestingEnv_LeavesValueUnchanged()
    {
        var redactor = WithTestingEnvDisabled();
        var sensitive = "password=toplevel_secret";
        redactor.Redact(sensitive).Should().Be(sensitive);
        redactor.RedactNamedValue("dbPassword", "opaque-secret").Should().Be("opaque-secret");
    }

    [Fact]
    public void Redact_CustomPattern_Applied()
    {
        var env = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT");
        Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", null);
        try
        {
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Logging:Redaction:Patterns:0"] = @"(CUSTOM_SENSITIVE_\w+\s*=\s*)(\w+)"
                })
                .Build();
            var redactor = new OutputRedactor(cfg);
            var result = redactor.Redact("CUSTOM_SENSITIVE_KEY=myvalue");
            result.Should().Contain("***");
            result.Should().NotContain("myvalue");
        }
        finally { Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", env); }
    }

    [Fact]
    public void Constructor_InvalidCustomPattern_ThrowsNamingTheEntry()
    {
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:Redaction:Patterns:0"] = @"(CUSTOM_SENSITIVE_\w+\s*=\s*)(\w+)",
                ["Logging:Redaction:Patterns:1"] = "(unclosed",
            })
            .Build();

        var act = () => new OutputRedactor(cfg);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Logging:Redaction:Patterns:1*", "a dropped pattern would silently stop masking");
    }

    [Fact]
    public void FindInvalidCustomPatterns_ReturnsOnlyBrokenEntries()
    {
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:Redaction:Patterns:0"] = @"token=\S+",
                ["Logging:Redaction:Patterns:1"] = "[broken",
            })
            .Build();

        OutputRedactor.FindInvalidCustomPatterns(cfg)
            .Should().ContainSingle(entry => entry.Key == "Logging:Redaction:Patterns:1");
    }

    [Fact]
    public void Placeholder_IsThreeStars()
    {
        OutputRedactor.Placeholder.Should().Be("***");
    }

    // A pass that timed out was skipped as a whole, dropping the redactions it had already
    // made: unclosed BEGIN markers after a real key made the private-key pattern quadratic.
    [Fact]
    public void Redact_PrivateKeyFollowedByManyUnclosedMarkers_RedactsTheKey()
    {
        // Assembled at runtime so the secret scanner does not read the fixture as a key.
        const string kind = "RSA PRIVATE" + " KEY";
        var begin = $"-----BEGIN {kind}-----";
        var end = $"-----END {kind}-----";
        var output = new System.Text.StringBuilder($"{begin}\nMIIEsecretKEYbody\n{end}\n");
        for (var i = 0; i < 20_000; i++) output.Append(begin).Append('\n');

        var result = Default().Redact(output.ToString());

        result.Should().NotContain("MIIEsecretKEYbody");
        result.Should().StartWith($"{begin}***{end}");
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(40_000, true)]
    [InlineData(40_001, false)]
    public void Redact_AnyPemBlock_BodyIsRedactedUpTo40000Chars(int bodyLength, bool redacted)
    {
        var input = "-----BEGIN CERTIFICATE-----" + new string('Q', bodyLength) + "-----END CERTIFICATE-----";

        var result = Default().Redact(input);

        result.Should().Be(redacted ? "-----BEGIN CERTIFICATE-----***-----END CERTIFICATE-----" : input);
    }
}
