using System.Text.Json;
using Microsoft.Extensions.Configuration;
using NodePilot.Core.Interfaces;
using NodePilot.Core.WorkflowDefinitions;
using NodePilot.Engine.Security;
using NodePilot.Engine.Agents;

namespace NodePilot.Engine.Activities;

public class RestApiActivity : IActivityExecutor
{
    private readonly RestApiHttpClientProvider _clientProvider;

    public string ActivityType => "restApi";

    // Bound cross-origin redirect chains. Five hops is well above any legitimate API and
    // stops redirect-ping-pong from spinning the engine.
    private const int MaxRedirects = 5;

    public RestApiActivity(RestApiHttpClientProvider clientProvider, IConfiguration config)
    {
        _clientProvider = clientProvider;
    }

    private const int MaxResponseBytes = 16 * 1024 * 1024;

    public Task<ActivityResult> ExecuteAsync(StepExecutionContext context, JsonElement config, CancellationToken ct)
        => ActivityExecution.RunAsync(async () =>
        {
            if (AgentReadOnlyWorkflowScope.IsActive) AgentReadOnlyWorkflowScope.ValidateStep(ActivityType, config);
            var url = config.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(url))
                return new ActivityResult { Success = false, ErrorOutput = "REST API: 'url' is required" };

            // Initial URL validation — SSRF guard, scheme allow-list. The per-hop revalidation
            // happens below in the manual redirect loop. A proxied destination is resolved by
            // the proxy, so this pre-check has to filter every address rather than one.
            var initialUrl = new Uri(url, UriKind.Absolute);
            _clientProvider.ValidateDestinationPolicy(config, initialUrl);

            var method = config.TryGetProperty("method", out var m) ? m.GetString()!.ToUpperInvariant() : "GET";
            var body = ReadBody(config);

            // Resolve the HttpClient via the proxy-aware provider. Default mode uses the
            // "NodePilot" named client (configured once from RestApi:Proxy:*). proxyMode
            // "direct"/"custom" yields a step-local client over a cached handler so
            // connection pools are still reused. AllowAutoRedirect is always off so every
            // hop can be revalidated here.
            using var client = _clientProvider.GetClient(config);

            var headers = ParseHeaders(config);

            var timeoutSeconds = config.GetOptionalPositiveInt("timeoutSeconds");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeoutSeconds is { } secs)
                cts.CancelAfter(TimeSpan.FromSeconds(secs));

            try
            {
                var response = await SendWithManualRedirectsAsync(
                    client, config, initialUrl, new HttpMethod(method), body, headers, cts.Token);

                return await BuildResultAsync(response, cts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Own timeout (timeoutSeconds or HttpClient.Timeout), not a caller cancel. A failed
                // result lets the step's retry policy apply; only a real cancel propagates.
                var limit = timeoutSeconds is { } s ? $" after {s}s" : string.Empty;
                return new ActivityResult { Success = false, ErrorOutput = $"REST API: request timed out{limit}" };
            }
        });

    private static string? ReadBody(JsonElement config)
    {
        if (!config.TryGetProperty("body", out var b)) return null;
        return b.ValueKind == JsonValueKind.String ? b.GetString() : b.GetRawText();
    }

    private async Task<HttpResponseMessage> SendWithManualRedirectsAsync(
        HttpClient client,
        JsonElement stepConfig,
        Uri initialUrl,
        HttpMethod initialMethod,
        string? initialBody,
        List<(string Name, string Value)> initialHeaders,
        CancellationToken ct)
    {
        // Manual redirect loop, to (a) re-run NetworkGuard against the new target on
        // every hop, and (b) strip every non-public custom header when crossing an origin.
        var currentUrl = initialUrl;
        var currentMethod = initialMethod;
        var currentBody = initialBody;
        var effectiveHeaders = new List<(string Name, string Value)>(initialHeaders);
        var hops = 0;

        while (true)
        {
            using var req = new HttpRequestMessage(currentMethod, currentUrl);
            if (!string.IsNullOrEmpty(currentBody)
                && currentMethod != HttpMethod.Get && currentMethod != HttpMethod.Head)
            {
                req.Content = new StringContent(currentBody, System.Text.Encoding.UTF8, "application/json");
                // Content-Type is a content header: req.Headers rejects it, so an author-supplied
                // value only takes effect on the entity. The designer's headers placeholder tells
                // authors to set it there.
                ApplyContentType(req.Content, effectiveHeaders);
            }
            foreach (var (name, value) in effectiveHeaders)
            {
                // Already applied to the entity above; a bodyless request has no entity and
                // therefore carries no Content-Type.
                if (IsContentTypeHeader(name)) continue;
                req.Headers.TryAddWithoutValidation(name, value);
            }

            var response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

            if (AgentReadOnlyWorkflowScope.IsActive || !ShouldFollowRedirect(response, hops))
                return response;

            var nextUrl = ResolveRedirectTarget(currentUrl, response.Headers.Location!);
            try
            {
                _clientProvider.ValidateDestinationPolicy(stepConfig, nextUrl);
                ApplyRedirectPolicy(response.StatusCode, currentUrl, nextUrl, effectiveHeaders, ref currentMethod, ref currentBody);
            }
            catch
            {
                response.Dispose();
                throw;
            }

            response.Dispose();
            currentUrl = nextUrl;
            hops++;
        }
    }

    private static bool ShouldFollowRedirect(HttpResponseMessage response, int hops) =>
        (int)response.StatusCode is 301 or 302 or 303 or 307 or 308
        && response.Headers.Location is not null
        && hops < MaxRedirects;

    private static Uri ResolveRedirectTarget(Uri current, Uri location) =>
        location.IsAbsoluteUri ? location : new Uri(current, location);

    private static void ApplyRedirectPolicy(
        System.Net.HttpStatusCode statusCode,
        Uri currentUrl,
        Uri nextUrl,
        List<(string Name, string Value)> effectiveHeaders,
        ref HttpMethod currentMethod,
        ref string? currentBody)
    {
        // Custom headers are private by default: their semantics are application-defined and
        // may carry credentials even when their names do not look sensitive. Only the small,
        // centrally-defined public allow-list may cross an authority boundary.
        if (!SameAuthority(currentUrl, nextUrl))
            effectiveHeaders.RemoveAll(h => !WorkflowSecretContent.IsPublicHttpHeader(h.Name));

        // Per RFC 7231 §6.4.2/§6.4.3, 301/302/303 with a non-GET body "SHOULD" be
        // resubmitted as GET. Drop the body on redirect as well, the conservative
        // choice that matches what most HTTP clients do.
        if ((int)statusCode is 301 or 302 or 303)
        {
            currentMethod = HttpMethod.Get;
            currentBody = null;
        }
        // 307/308 preserve the body and method per RFC, but when the redirect crosses
        // authority the body may contain credentials or secrets that were intended
        // only for the original origin (API key in JSON body, etc). Drop the body
        // defensively — this mirrors the cross-authority header-stripping above.
        else if ((int)statusCode is 307 or 308 && !SameAuthority(currentUrl, nextUrl))
        {
            currentBody = null;
        }
    }

    private static async Task<ActivityResult> BuildResultAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var statusCode = response.StatusCode;
        var isSuccess = response.IsSuccessStatusCode;

        try
        {
            var (body, exceeded) = await ReadBoundedBodyAsync(response, ct);
            if (exceeded)
            {
                return new ActivityResult
                {
                    Success = false,
                    ErrorOutput = $"REST API: response body exceeded {MaxResponseBytes} bytes (status {(int)statusCode}).",
                    OutputParameters = StatusCodeOutput(statusCode),
                };
            }

            return new ActivityResult
            {
                Success = isSuccess,
                Output = $"HTTP {(int)statusCode} {statusCode}\n{body}",
                ErrorOutput = isSuccess ? null : body,
                // Expose statusCode as an output parameter so workflows can branch on
                // 4xx/5xx without parsing the Output string. Always emitted regardless of
                // success — error-path callers (e.g. "fail-route on 401") depend on this.
                OutputParameters = StatusCodeOutput(statusCode),
                ConfidentialValues = FindOAuthTokens(body),
            };
        }
        finally
        {
            response.Dispose();
        }
    }

    // OAuth 2.0 / OpenID Connect token fields, compared without '_' and '-' so the camelCase and
    // PascalCase spellings some providers use match too.
    private static readonly HashSet<string> OAuthTokenFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "accesstoken", "refreshtoken", "idtoken",
    };

    // A token response carries a few tokens. The cap bounds the masking cost of a hostile body.
    private const int MaxConfidentialValues = 32;

    /// <summary>
    /// Returns the OAuth token values in a JSON body so the redactor masks them wherever they
    /// reappear: opaque tokens match no output pattern. Past the cap, or when a token cannot be
    /// decoded, the whole body counts as confidential, so this step never shows an unmasked token.
    /// </summary>
    private static IReadOnlyList<string> FindOAuthTokens(string body)
    {
        var start = body.AsSpan().TrimStart();
        if (start.IsEmpty || start[0] is not ('{' or '[')
            || !body.Contains("token", StringComparison.OrdinalIgnoreCase))
            return [];

        var tokens = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(body);
            if (!CollectOAuthTokens(document.RootElement, tokens))
                tokens.Add(body);
        }
        catch (JsonException)
        {
            // Not JSON: the output pattern passes still apply.
            return [];
        }
        catch (InvalidOperationException)
        {
            // A name or value that is not valid UTF-16 cannot be read as a string.
            tokens.Add(body);
        }
        return [.. tokens];
    }

    /// <summary>Returns false once the cap is reached.</summary>
    private static bool CollectOAuthTokens(JsonElement element, HashSet<string> tokens)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                if (!CollectOAuthTokens(item, tokens)) return false;
            return true;
        }
        if (element.ValueKind != JsonValueKind.Object) return true;

        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String && IsOAuthTokenField(property.Name))
            {
                if (tokens.Count >= MaxConfidentialValues) return false;
                tokens.Add(property.Value.GetString()!);
                // The body keeps JSON escapes such as "\/", so mask that spelling as well.
                tokens.Add(property.Value.GetRawText()[1..^1]);
            }
            else if (!CollectOAuthTokens(property.Value, tokens))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsOAuthTokenField(string name) =>
        OAuthTokenFields.Contains(name
            .Replace("_", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal));

    private static Dictionary<string, string> StatusCodeOutput(System.Net.HttpStatusCode statusCode) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["statusCode"] = ((int)statusCode).ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

    private static async Task<(string Body, bool Exceeded)> ReadBoundedBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        // Bounded response read. A malicious or misconfigured endpoint that returns
        // 50 GiB of chunked body would otherwise pin the managed heap for the lifetime
        // of the step. 16 MiB is generous for real API responses; beyond that, fail.
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buf, ct)) > 0)
        {
            total += read;
            if (total > MaxResponseBytes)
                return ("", true);
            await ms.WriteAsync(buf.AsMemory(0, read), ct);
        }
        return (System.Text.Encoding.UTF8.GetString(ms.ToArray()), false);
    }

    /// <summary>
    /// Accept either a JSON object {"Key":"Value"} or a multi-line string
    /// "Key: Value\nKey2: Value2" (the format used by the UI textarea).
    /// </summary>
    private static List<(string Name, string Value)> ParseHeaders(JsonElement config)
    {
        var list = new List<(string, string)>();
        if (!config.TryGetProperty("headers", out var headers)) return list;
        if (headers.ValueKind == JsonValueKind.Object)
        {
            foreach (var h in headers.EnumerateObject())
                list.Add((h.Name, h.Value.GetString() ?? ""));
        }
        else if (headers.ValueKind == JsonValueKind.String)
        {
            foreach (var line in (headers.GetString() ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var idx = line.IndexOf(':');
                if (idx > 0)
                {
                    var name = line[..idx].Trim();
                    var value = line[(idx + 1)..].Trim();
                    if (name.Length > 0) list.Add((name, value));
                }
            }
        }
        return list;
    }

    private static bool IsContentTypeHeader(string name)
        => string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Moves an author-supplied Content-Type onto the entity, where it belongs. An unparsable
    /// value is left alone so the request still goes out as JSON rather than failing on a typo.
    /// </summary>
    private static void ApplyContentType(HttpContent content, List<(string Name, string Value)> headers)
    {
        var declared = headers.LastOrDefault(h => IsContentTypeHeader(h.Name)).Value;
        if (string.IsNullOrWhiteSpace(declared)) return;

        if (System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(declared, out var parsed))
            content.Headers.ContentType = parsed;
    }

    private static bool SameAuthority(Uri a, Uri b)
        => string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
           && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
           && a.Port == b.Port;
}
