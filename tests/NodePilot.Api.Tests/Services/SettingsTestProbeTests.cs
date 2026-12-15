using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NodePilot.Ai;
using NodePilot.Api.Dtos.Settings;
using NodePilot.Api.Security.Ldap;
using NodePilot.Api.Services;
using NodePilot.TestCommons;
using Xunit;

namespace NodePilot.Api.Tests.Services;

/// <summary>
/// The Admin-Settings "test connection" probes. Every probe must return a
/// <see cref="SettingsTestProbeResult"/> — never throw — because the UI renders the failure
/// message verbatim; an unhandled exception would surface as a 500 with no operator guidance.
/// The LLM path runs against a stub handler, the LDAP path exercises the guards that reject a
/// configuration before any socket is opened.
/// </summary>
public sealed class SettingsTestProbeTests
{
    // ---------------------------------------------------------------- argument guards

    [Fact]
    public async Task TestSmtpAsync_NullRequest_Throws()
    {
        var act = () => Probe().TestSmtpAsync(null!, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task TestSmtpAsync_WithoutSettings_Throws()
    {
        var act = () => Probe().TestSmtpAsync(
            new SmtpTestProbeRequest(null!, null), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task TestLlmAsync_NullRequest_Throws()
    {
        var act = () => Probe().TestLlmAsync(null!, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task TestLdapAsync_NullRequest_Throws()
    {
        var act = () => Probe().TestLdapAsync(null!, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    // ---------------------------------------------------------------- SMTP

    [Fact]
    public async Task TestSmtpAsync_UnreachableHost_ReportsFailureInsteadOfThrowing()
    {
        // Port 1 on loopback is reliably closed — the probe must translate the connect
        // error into a result the settings modal can render.
        var result = await Probe().TestSmtpAsync(
            new SmtpTestProbeRequest(
                new SmtpSettingsDto { Host = "127.0.0.1", Port = 1, From = "np@example.test" },
                "ops@example.test"),
            TestContext.Current.CancellationToken);

        result.Ok.Should().BeFalse();
        result.Message.Should().StartWith("SMTP probe failed:");
        result.ErrorKind.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task TestSmtpAsync_ServerThatNeverAnswers_ReportsATimeoutWithinTheBound()
    {
        await using var server = new SilentTcpServer();
        var probe = new SettingsTestProbe(
            NullLogger<SettingsTestProbe>.Instance,
            new LlmClientFactory(
                new StubHttpClientFactory(StubHandler(HttpStatusCode.OK, ChatResponse)),
                new StaticOptionsMonitor<LlmOptions>(new LlmOptions()),
                NullLoggerFactory.Instance))
        {
            SmtpTestTimeout = TimeSpan.FromSeconds(1),
        };
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        var result = await probe.TestSmtpAsync(
            new SmtpTestProbeRequest(
                new SmtpSettingsDto { Host = "127.0.0.1", Port = server.Port, From = "np@example.test", EnableSsl = false },
                "ops@example.test"),
            TestContext.Current.CancellationToken);

        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        result.Ok.Should().BeFalse();
        result.ErrorKind.Should().Be(nameof(TimeoutException));
        result.Message.Should().Contain("did not accept the test email within 1s");
    }

    // ---------------------------------------------------------------- LLM

    [Theory]
    [InlineData("http://127.0.0.1:1234/v1", "wrong-key")]
    [InlineData("http://127.0.0.1:1234/v1", null)]
    [InlineData("http://127.0.0.1:1234/v1/responses", "wrong-key")]
    [InlineData("http://127.0.0.1:1234/v1/responses", null)]
    public async Task TestLlmAsync_PublicModelsButUnauthorizedInference_ReportsFailure(string baseUrl, string? apiKey)
    {
        var handler = new StubHttpMessageHandler(request => request.Method == HttpMethod.Get
            ? new(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[]}") }
            : new(HttpStatusCode.Unauthorized) { Content = new StringContent("invalid api key") });

        var result = await Probe(handler).TestLlmAsync(
            Llm(baseUrl, apiKey),
            TestContext.Current.CancellationToken);

        result.Ok.Should().BeFalse("a public model listing does not validate inference credentials");
        result.ErrorKind.Should().Be("Unauthorized");
        handler.Requests.Should().ContainSingle().Which.Method.Should().Be(HttpMethod.Post);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TestLlmAsync_ValidInference_UsesDraftModelAndSmallDialectSpecificBudget(bool responses)
    {
        JsonElement payload = default;
        var handler = new AsyncProbeHandler(async (request, ct) =>
        {
            request.Method.Should().Be(HttpMethod.Post);
            request.Headers.Authorization?.Parameter.Should().Be("valid-key");
            var content = request.Content ?? throw new InvalidOperationException("Missing probe payload");
            using var document = JsonDocument.Parse(await content.ReadAsStringAsync(ct));
            payload = document.RootElement.Clone();
            return new(HttpStatusCode.OK) { Content = new StringContent(responses ? ResponsesResponse : ChatResponse) };
        });

        var result = await Probe(handler).TestLlmAsync(
            Llm(responses ? "http://127.0.0.1/v1/responses" : "http://127.0.0.1/v1", "valid-key"),
            TestContext.Current.CancellationToken);

        result.Ok.Should().BeTrue();
        payload.GetProperty("model").GetString().Should().Be("test-model");
        payload.GetProperty(responses ? "max_output_tokens" : "max_tokens").GetInt32().Should().Be(16);
        payload.TryGetProperty(responses ? "input" : "messages", out _).Should().BeTrue();
        payload.TryGetProperty("tools", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task TestLlmAsync_MissingModel_DoesNotSendARequest(string model)
    {
        var handler = StubHandler(HttpStatusCode.OK, ChatResponse);
        var request = Llm("http://127.0.0.1/v1");
        request.Settings.Model = model;
        var result = await Probe(handler).TestLlmAsync(request, TestContext.Current.CancellationToken);
        result.Ok.Should().BeFalse();
        result.ErrorKind.Should().Be("Configuration");
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("http://127.0.0.1/v1", "{\"data\":[]}")]
    [InlineData("http://127.0.0.1/v1/responses", "{}")]
    public async Task TestLlmAsync_SuccessStatusWithoutACompletion_ReportsFailure(string baseUrl, string body)
    {
        var result = await Probe(StubHandler(HttpStatusCode.OK, body)).TestLlmAsync(
            Llm(baseUrl), TestContext.Current.CancellationToken);
        result.Ok.Should().BeFalse();
        result.ErrorKind.Should().Be(nameof(LlmErrorKind.MalformedResponse));
    }

    // A reasoning model spends the probe's 16 tokens on thinking and answers with nothing to
    // show. The shape is the endpoint's own, so the key was accepted — which is all this probe
    // asks. Reporting that as a failure would make the default model (gpt-5.5) untestable.
    [Theory]
    [InlineData("http://127.0.0.1/v1", """{"choices":[{"message":{"role":"assistant"}}]}""")]
    [InlineData("http://127.0.0.1/v1/responses", """{"status":"completed","output":[{"type":"reasoning","summary":[]}]}""")]
    public async Task TestLlmAsync_WellFormedReplyWithoutText_ReportsSuccess(string baseUrl, string body)
    {
        var result = await Probe(StubHandler(HttpStatusCode.OK, body)).TestLlmAsync(
            Llm(baseUrl), TestContext.Current.CancellationToken);

        result.Ok.Should().BeTrue();
        result.Message.Should().Contain("no text");
    }

    // The counterpart: an empty reply only passes in the dialect's own shape. A login page or a
    // bare object is still a broken endpoint, and the probe has to keep saying so.
    [Theory]
    [InlineData("http://127.0.0.1/v1", "<html><body>Sign in</body></html>")]
    [InlineData("http://127.0.0.1/v1/responses", "<html><body>Sign in</body></html>")]
    [InlineData("http://127.0.0.1/v1", "{}")]
    public async Task TestLlmAsync_ReplyOutsideTheDialectShape_StillReportsFailure(string baseUrl, string body)
    {
        var result = await Probe(StubHandler(HttpStatusCode.OK, body)).TestLlmAsync(
            Llm(baseUrl), TestContext.Current.CancellationToken);

        result.Ok.Should().BeFalse();
        result.ErrorKind.Should().Be(nameof(LlmErrorKind.MalformedResponse));
    }

    [Fact]
    public async Task TestLlmAsync_MaxTokensRejected_RetriesWithTheRuntimeCompatibilityFallback()
    {
        var requests = new List<JsonElement>();
        var handler = new AsyncProbeHandler(async (request, ct) =>
        {
            var content = request.Content ?? throw new InvalidOperationException("Missing probe payload");
            using var document = JsonDocument.Parse(await content.ReadAsStringAsync(ct));
            requests.Add(document.RootElement.Clone());
            return requests.Count == 1
                ? new(HttpStatusCode.BadRequest) { Content = new StringContent("Use max_completion_tokens instead") }
                : new(HttpStatusCode.OK) { Content = new StringContent(ChatResponse) };
        });
        var request = Llm("http://127.0.0.1/v1");
        request.Settings.Model = "compatibility-model";

        var result = await Probe(handler).TestLlmAsync(request, TestContext.Current.CancellationToken);

        result.Ok.Should().BeTrue();
        requests.Should().HaveCount(2);
        requests[0].GetProperty("max_tokens").GetInt32().Should().Be(16);
        requests[1].GetProperty("max_completion_tokens").GetInt32().Should().Be(16);
    }

    [Theory]
    [InlineData("http://127.0.0.1/v1")]
    [InlineData("http://127.0.0.1/v1/responses")]
    public async Task TestLlmAsync_CallerCancelsDuringInference_DisposesResponseAndReportsFailure(string baseUrl)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var stream = new EndlessProbeStream(block: true, onRead: cancellation.Cancel);
        using var content = new ProbeStreamContent(stream);
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = content,
        };
        var handler = new AsyncProbeHandler((_, _) => Task.FromResult(response));
        var result = await Probe(handler).TestLlmAsync(Llm(baseUrl), cancellation.Token);
        result.Ok.Should().BeFalse();
        result.ErrorKind.Should().Be(nameof(OperationCanceledException));
        content.StreamOpened.Should().BeTrue();
        stream.Disposed.Should().BeTrue();
        content.Invoking(value => value.ReadAsStream()).Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task TestLlmAsync_EndpointAccepts_ReportsSuccess()
    {
        var handler = StubHandler(HttpStatusCode.OK, ChatResponse);

        var result = await Probe(handler).TestLlmAsync(
            Llm("http://127.0.0.1:1234/v1"),
            TestContext.Current.CancellationToken);

        result.Ok.Should().BeTrue();
        handler.Requests.Single().RequestUri!.ToString().Should().Be("http://127.0.0.1:1234/v1/chat/completions");
        handler.Requests.Single().Method.Should().Be(HttpMethod.Post);
    }

    [Theory]
    [InlineData("http://127.0.0.1:1234/v1/responses", ResponsesResponse)]
    [InlineData("http://127.0.0.1:1234/v1/chat/completions", ChatResponse)]
    public async Task TestLlmAsync_BaseUrlWithEndpointSuffix_UsesTheConfiguredDialect(string baseUrl, string body)
    {
        var handler = StubHandler(HttpStatusCode.OK, body);

        var result = await Probe(handler).TestLlmAsync(
            Llm(baseUrl), TestContext.Current.CancellationToken);

        result.Ok.Should().BeTrue();
        handler.Requests.Single().RequestUri!.ToString().Should().Be(baseUrl);
    }

    [Fact]
    public async Task TestLlmAsync_SendsTheApiKeyAsABearerToken()
    {
        var handler = StubHandler(HttpStatusCode.OK, "{}");

        await Probe(handler).TestLlmAsync(
            Llm("http://127.0.0.1:1234/v1", apiKey: "sk-secret"),
            TestContext.Current.CancellationToken);

        handler.Requests.Single().Headers.Authorization!.Scheme.Should().Be("Bearer");
        handler.Requests.Single().Headers.Authorization!.Parameter.Should().Be("sk-secret");
    }

    [Fact]
    public async Task TestLlmAsync_WithoutApiKey_SendsNoAuthorizationHeader()
    {
        var handler = StubHandler(HttpStatusCode.OK, "{}");

        await Probe(handler).TestLlmAsync(
            Llm("http://127.0.0.1:1234/v1", apiKey: null),
            TestContext.Current.CancellationToken);

        handler.Requests.Single().Headers.Authorization.Should().BeNull();
    }

    [Fact]
    public async Task TestLlmAsync_NonSuccessStatus_ReportsTheStatusAndBody()
    {
        var handler = StubHandler(HttpStatusCode.Unauthorized, "invalid api key");

        var result = await Probe(handler).TestLlmAsync(
            Llm("http://127.0.0.1:1234/v1"),
            TestContext.Current.CancellationToken);

        result.Ok.Should().BeFalse();
        result.Message.Should().Contain("401").And.Contain("invalid api key");
        result.ErrorKind.Should().Be("Unauthorized");
    }

    [Fact]
    public async Task TestLlmAsync_LongErrorBody_IsTruncated()
    {
        var handler = StubHandler(HttpStatusCode.InternalServerError, new string('x', 500));

        var result = await Probe(handler).TestLlmAsync(
            Llm("http://127.0.0.1:1234/v1"),
            TestContext.Current.CancellationToken);

        result.Ok.Should().BeFalse();
        result.Message.Should().Contain("…", "an endpoint dumping a 500-char body must not flood the modal");
        result.Message.Length.Should().BeLessThan(400);
    }

    [Fact]
    public async Task TestLlmAsync_TransportFailure_ReportsFailureInsteadOfThrowing()
    {
        var handler = new StubHttpMessageHandler(_ => throw new HttpRequestException("connection refused"));

        var result = await Probe(handler).TestLlmAsync(
            Llm("http://127.0.0.1:1234/v1"),
            TestContext.Current.CancellationToken);

        result.Ok.Should().BeFalse();
        result.Message.Should().Contain("connection refused");
        result.ErrorKind.Should().Be(nameof(LlmErrorKind.Unreachable));
    }

    [Theory]
    [InlineData("not-a-url")]
    [InlineData("ftp://example.test/v1")]
    [InlineData("http://169.254.169.254/latest")]
    public async Task TestLlmAsync_BaseUrlRejectedByTheGuard_NeverReachesTheTransport(string baseUrl)
    {
        var handler = StubHandler(HttpStatusCode.OK, "{}");

        var result = await Probe(handler).TestLlmAsync(
            Llm(baseUrl), TestContext.Current.CancellationToken);

        result.Ok.Should().BeFalse();
        handler.Requests.Should().BeEmpty(
            "the shared LlmEndpointGuard rejects the URL before any connect is attempted");
    }

    // ---------------------------------------------------------------- LDAP guards

    [Fact]
    public async Task TestLlmAsync_UnboundedSuccessBody_FailsAndDisposesTheStream()
    {
        var stream = new EndlessProbeStream();
        var content = new ProbeStreamContent(stream);
        var handler = new StubHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = content });
        var result = await Probe(handler).TestLlmAsync(Llm("http://127.0.0.1/v1"), TestContext.Current.CancellationToken);
        result.Ok.Should().BeFalse();
        content.StreamOpened.Should().BeTrue();
        stream.Disposed.Should().BeTrue();
        stream.BytesRead.Should().BeInRange(1, 17 * 1024 * 1024);
    }

    [Theory]
    [InlineData("http://127.0.0.1/v1")]
    [InlineData("http://127.0.0.1/v1/responses")]
    public async Task TestLlmAsync_ErrorReadsOnlyBoundedPrefixWithoutWaitingForEof(string baseUrl)
    {
        var stream = new EndlessProbeStream();
        var handler = new StubHttpMessageHandler(_ => new(HttpStatusCode.BadGateway) { Content = new ProbeStreamContent(stream) });
        var result = await Probe(handler).TestLlmAsync(Llm(baseUrl), TestContext.Current.CancellationToken);
        result.ErrorKind.Should().Be("BadGateway");
        result.Message.Should().Contain(new string('x', 200) + "…");
        stream.BytesRead.Should().BeInRange(201, 4096);
        stream.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task TestLlmAsync_ErrorBodyRemainsSubjectToTheProbeDeadline()
    {
        var stream = new EndlessProbeStream(block: true);
        var handler = new StubHttpMessageHandler(_ => new(HttpStatusCode.BadGateway) { Content = new ProbeStreamContent(stream) });
        var request = new LlmTestProbeRequest("default", new LlmProfileProbeDto { BaseUrl = "http://127.0.0.1/v1", Model = "test-model", TimeoutSeconds = 1 });
        var result = await Probe(handler).TestLlmAsync(request, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5));
        result.Ok.Should().BeFalse();
        result.ErrorKind.Should().BeOneOf(nameof(OperationCanceledException), nameof(TaskCanceledException));
        stream.Disposed.Should().BeTrue();
    }

    private sealed class ProbeStreamContent(Stream stream) : HttpContent
    {
        public bool StreamOpened { get; private set; }
        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context)
            => throw new InvalidOperationException("Probe must not buffer the entire response.");
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            StreamOpened = true;
            return Task.FromResult(stream);
        }
    }

    private sealed class EndlessProbeStream(bool block = false, Action? onRead = null) : Stream
    {
        public int BytesRead { get; private set; }
        public bool Disposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            onRead?.Invoke();
            if (block) await Task.Delay(Timeout.Infinite, cancellationToken);
            buffer.Span.Fill((byte)'x');
            BytesRead += buffer.Length;
            return buffer.Length;
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
    }

    [Fact]
    public async Task TestLdapAsync_WithoutLdaps_IsRefused()
    {
        var result = await Probe().TestLdapAsync(
            new LdapTestProbeRequest(new LdapAuthenticationDto { UseSsl = false }),
            TestContext.Current.CancellationToken);

        result.Ok.Should().BeFalse();
        result.ErrorKind.Should().Be("TlsRequired");
    }

    [Fact]
    public async Task TestLdapAsync_WithoutServiceBindCredentials_IsRefused()
    {
        var result = await Probe().TestLdapAsync(
            new LdapTestProbeRequest(new LdapAuthenticationDto
            {
                UseSsl = true,
                Server = "dc.example.test",
                ServiceBindDn = null,
            }),
            TestContext.Current.CancellationToken);

        result.Ok.Should().BeFalse();
        result.ErrorKind.Should().Be("ServiceBindRequired",
            "sync and offboarding both need a service bind, so the probe must not pass without one");
    }

    [Fact]
    public async Task TestLdapAsync_MaskedPasswordFallsBackToTheStoredSecret()
    {
        // The settings UI sends "********" for an unchanged secret. Without the fallback the
        // probe would report ServiceBindRequired even though a password is configured.
        var stored = new LdapOptions { ServicePassword = "" };
        var result = await Probe(ldapOptions: stored).TestLdapAsync(
            new LdapTestProbeRequest(new LdapAuthenticationDto
            {
                UseSsl = true,
                Server = "dc.example.test",
                ServiceBindDn = "CN=svc,DC=example,DC=test",
                ServicePassword = "********",
            }),
            TestContext.Current.CancellationToken);

        result.ErrorKind.Should().Be("ServiceBindRequired",
            "an empty stored secret is still no secret — the placeholder must not paper over it");
    }

    [Theory]
    [InlineData("127.0.0.2:636")]
    [InlineData("127.0.0.1:1", "127.0.0.2:636")]
    public async Task TestLdapAsync_StoredPasswordForANewEndpoint_IsRefusedBeforeAnyBind(params string[] endpoints)
    {
        var stored = new LdapOptions { Server = "127.0.0.1", Port = 1, ServicePassword = "stored-secret" };
        var result = await Probe(ldapOptions: stored).TestLdapAsync(
            new LdapTestProbeRequest(new LdapAuthenticationDto
            {
                UseSsl = true,
                Endpoints = [.. endpoints],
                BindTimeoutSeconds = 1,
                BaseDn = "DC=example,DC=test",
                ServiceBindDn = "CN=svc,DC=example,DC=test",
                ServicePassword = "********",
            }),
            TestContext.Current.CancellationToken);

        result.Ok.Should().BeFalse();
        result.ErrorKind.Should().Be("StoredSecretDestinationChanged",
            "the stored service password must only be sent to the saved endpoints");
    }

    [Fact]
    public async Task TestLdapAsync_StoredPasswordForTheSavedEndpoint_ProceedsToTheBind()
    {
        var stored = new LdapOptions { Endpoints = ["ldaps://127.0.0.1:1"], ServicePassword = "stored-secret" };
        var result = await Probe(ldapOptions: stored).TestLdapAsync(
            new LdapTestProbeRequest(new LdapAuthenticationDto
            {
                UseSsl = true,
                Server = "127.0.0.1",
                Port = 1,
                BindTimeoutSeconds = 1,
                BaseDn = "DC=example,DC=test",
                ServiceBindDn = "CN=svc,DC=example,DC=test",
                ServicePassword = "__unchanged__",
            }),
            TestContext.Current.CancellationToken);

        result.ErrorKind.Should().Be("EndpointValidationFailed",
            "the saved endpoint passes the destination check and the probe attempts the bind");
    }

    [Fact]
    public async Task TestLdapAsync_WithoutAnyEndpoint_ReportsConfigurationError()
    {
        var result = await Probe().TestLdapAsync(
            new LdapTestProbeRequest(new LdapAuthenticationDto
            {
                UseSsl = true,
                Server = null,
                Endpoints = [],
                ServiceBindDn = "CN=svc,DC=example,DC=test",
                ServicePassword = "secret",
            }),
            TestContext.Current.CancellationToken);

        result.Ok.Should().BeFalse();
        result.ErrorKind.Should().Be("Configuration");
    }

    [Fact]
    public async Task TestLdapAsync_UnreachableEndpoint_ReportsPerEndpointFailure()
    {
        var result = await Probe().TestLdapAsync(
            new LdapTestProbeRequest(new LdapAuthenticationDto
            {
                UseSsl = true,
                Server = "127.0.0.1",
                Port = 1,
                BindTimeoutSeconds = 1,
                BaseDn = "DC=example,DC=test",
                ServiceBindDn = "CN=svc,DC=example,DC=test",
                ServicePassword = "secret",
            }),
            TestContext.Current.CancellationToken);

        result.Ok.Should().BeFalse();
        result.Message.Should().Contain("127.0.0.1:1",
            "the operator needs to see which endpoint failed, not just that something did");
    }

    // ---------------------------------------------------------------- helpers

    private const string ChatResponse = """{"choices":[{"message":{"content":"OK"}}]}""";
    private const string ResponsesResponse = """{"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"OK"}]}]}""";

    private sealed class AsyncProbeHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => send(request, ct);
    }

    private static LlmTestProbeRequest Llm(string baseUrl, string? apiKey = null)
        => new(ProfileId: "default", new LlmProfileProbeDto
        {
            BaseUrl = baseUrl,
            ApiKey = apiKey,
            Model = "test-model",
            TimeoutSeconds = 5,
        });

    private static SettingsTestProbe Probe(
        HttpMessageHandler? handler = null,
        LdapOptions? ldapOptions = null) => new(
        NullLogger<SettingsTestProbe>.Instance,
        new LlmClientFactory(
            new StubHttpClientFactory(handler ?? StubHandler(HttpStatusCode.OK, ChatResponse)),
            new StaticOptionsMonitor<LlmOptions>(new LlmOptions()),
            NullLoggerFactory.Instance),
        ldapOptions is null ? null : new StaticOptionsMonitor<LdapOptions>(ldapOptions));

    /// <summary>Fixed status/body responder on the shared func-based handler.</summary>
    private static StubHttpMessageHandler StubHandler(HttpStatusCode status, string body) =>
        new(_ => new HttpResponseMessage(status) { Content = new StringContent(body) });
}
