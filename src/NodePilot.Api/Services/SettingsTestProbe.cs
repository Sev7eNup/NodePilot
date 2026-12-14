using System.Diagnostics;
using System.Net;
using System.Net.Mail;
using System.DirectoryServices.Protocols;
using System.Security.Principal;
using Microsoft.Extensions.Options;
using NodePilot.Ai;
using NodePilot.Api.Dtos.Settings;
using NodePilot.Api.Security.Ldap;

namespace NodePilot.Api.Services;

/// <summary>
/// "Test connection" probes for the Admin Settings UI. Each method accepts a fully-populated
/// section DTO — the values the operator just typed in the form, not the persisted ones — so
/// the operator can validate a candidate configuration before committing it. Results come back
/// as a small JSON payload; no streaming, no websocket.
///
/// <para>The probe never touches the persistent settings file. It is a read-only diagnostic:
/// failure does not block a subsequent PUT, and success does not mean the value will be saved.
/// The UI uses it purely as "would this work?" feedback next to the form.</para>
/// </summary>
public sealed class SettingsTestProbe
{
    private readonly ILogger<SettingsTestProbe> _log;
    private readonly ILlmClientFactory _llmFactory;
    private readonly IOptionsMonitor<LdapOptions>? _ldapOptions;

    /// <summary>How long the SMTP test waits for the server to accept the test email.</summary>
    internal TimeSpan SmtpTestTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public SettingsTestProbe(
        ILogger<SettingsTestProbe> log,
        ILlmClientFactory llmFactory,
        IOptionsMonitor<LdapOptions>? ldapOptions = null)
    {
        _log = log;
        _llmFactory = llmFactory;
        _ldapOptions = ldapOptions;
    }

    public async Task<SettingsTestProbeResult> TestSmtpAsync(SmtpTestProbeRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Settings is null) throw new ArgumentException("Smtp settings must be supplied.", nameof(request));

        var sw = Stopwatch.StartNew();
        try
        {
            using var client = new SmtpClient(request.Settings.Host, request.Settings.Port)
            {
                // Respect the DTO's EnableSsl flag so the "Test connection" button exercises
                // the same transport behaviour the runtime EmailActivity uses. Hardcoding
                // false would lie to the operator about whether their TLS configuration works.
                EnableSsl = request.Settings.EnableSsl,
                DeliveryMethod = SmtpDeliveryMethod.Network,
                Timeout = 10_000,
            };
            // SmtpClient credential semantics: null -> anonymous bind. Empty/blank user
            // is treated as "don't authenticate" so a misconfigured form (user typed
            // a space) doesn't surface as 535-auth-failure noise.
            if (!string.IsNullOrWhiteSpace(request.Settings.Username))
            {
                client.Credentials = new NetworkCredential(
                    request.Settings.Username,
                    request.Settings.Password ?? string.Empty);
            }

            var to = string.IsNullOrWhiteSpace(request.ToAddress) ? request.Settings.From : request.ToAddress;
            using var message = new MailMessage(request.Settings.From, to)
            {
                Subject = "NodePilot SMTP connectivity test",
                Body = "This is an automated test sent from the NodePilot Admin Settings page. " +
                       "If you received it, the configured SMTP settings are working.",
            };

            // SmtpClient.Timeout only applies to the synchronous Send, and the async cancellation
            // can leave the send pending, so the wait itself is bounded.
            try
            {
                await client.SendMailAsync(message).WaitAsync(SmtpTestTimeout, ct);
            }
            catch (TimeoutException)
            {
                sw.Stop();
                return SettingsTestProbeResult.Failure(
                    $"SMTP probe failed: {request.Settings.Host}:{request.Settings.Port} did not accept the test email within {SmtpTestTimeout.TotalSeconds:0}s.",
                    sw.Elapsed.TotalMilliseconds,
                    nameof(TimeoutException));
            }

            sw.Stop();
            return SettingsTestProbeResult.Success(
                $"Test email accepted by {request.Settings.Host}:{request.Settings.Port} → {to}",
                sw.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _log.LogWarning(ex, "SMTP test probe failed against {Host}:{Port}.", request.Settings.Host, request.Settings.Port);
            return SettingsTestProbeResult.Failure(
                $"SMTP probe failed: {ex.Message}",
                sw.Elapsed.TotalMilliseconds,
                ex.GetType().Name);
        }
    }

    /// <summary>
    /// Verifies inference access with a small completion using the draft endpoint, key and model.
    /// Model lists can be public even when inference requires authentication. The normal client
    /// factory preserves dialect selection, compatibility retries and guarded HTTP transport.
    /// Each attempt permits at most 16 output tokens; the whole probe has a 40-second ceiling.
    /// A reply without text passes: at that budget a reasoning model returns nothing visible, and
    /// the endpoint still proved it accepts the key. Anything not in the dialect's shape fails.
    /// </summary>
    public async Task<SettingsTestProbeResult> TestLlmAsync(LlmTestProbeRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Settings is null) throw new ArgumentException("Llm settings must be supplied.", nameof(request));

        var sw = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            if (string.IsNullOrWhiteSpace(request.Settings.Model))
                return SettingsTestProbeResult.Failure("A model is required to test inference access.",
                    sw.Elapsed.TotalMilliseconds, "Configuration");

            var timeoutSeconds = Math.Min(request.Settings.TimeoutSeconds, 40);
            deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            var client = _llmFactory.Create(new LlmProfileOptions
            {
                BaseUrl = request.Settings.BaseUrl,
                ApiKey = request.Settings.ApiKey,
                Model = request.Settings.Model,
                MaxTokens = 16,
                // One second past the probe deadline, so the deadline always fires first and a
                // stall is reported as a timeout rather than as whatever the client was doing.
                TimeoutSeconds = timeoutSeconds + 1,
            });
            await client.CompleteAsync(
                new LlmRequest("You are a connection test.", "Reply OK."), deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            sw.Stop();
            return SettingsTestProbeResult.Success(
                $"LLM endpoint {request.Settings.BaseUrl} completed the inference probe for {request.Settings.Model}.",
                sw.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex) when (deadline.IsCancellationRequested && ex is OperationCanceledException or LlmException)
        {
            sw.Stop();
            return SettingsTestProbeResult.Failure("LLM probe cancelled or timed out.",
                sw.Elapsed.TotalMilliseconds, nameof(OperationCanceledException));
        }
        catch (LlmException ex) when (ex.Kind == LlmErrorKind.EmptyCompletion)
        {
            // The endpoint accepted the key and answered in its own format; the 16-token budget
            // simply left no visible text, which is what a reasoning model does. That answers the
            // only question this probe asks, so it counts as reachable. A deadline that fired is
            // already handled above, so reaching here means the endpoint really did answer.
            sw.Stop();
            return SettingsTestProbeResult.Success(
                $"LLM endpoint {request.Settings.BaseUrl} accepted the inference probe for "
                + $"{request.Settings.Model}; the reply carried no text within the probe's token budget.",
                sw.Elapsed.TotalMilliseconds);
        }
        catch (LlmException ex)
        {
            sw.Stop();
            var body = ex.BodyExcerpt;
            if (body?.Length > 200) body = body[..200] + "…";
            var kind = ex.HttpStatus is int status ? ((HttpStatusCode)status).ToString() : ex.Kind.ToString();
            return SettingsTestProbeResult.Failure(
                $"LLM probe failed: {ex.Message}" + (body is null ? "" : $" {body}"),
                sw.Elapsed.TotalMilliseconds, kind);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _log.LogWarning(ex, "LLM test probe failed against {BaseUrl}.", request.Settings.BaseUrl);

            // The operator only ever sees this string, and the useful half of it lives in the inner
            // exception: HttpRequestException's own message is a generic "An error occurred while
            // sending the request", while the connect guard's stage name or the certificate
            // failure sits one or two levels down.
            var innermost = ex;
            while (innermost.InnerException is not null) innermost = innermost.InnerException;
            var detail = ReferenceEquals(innermost, ex)
                ? ex.Message
                : $"{ex.Message} → {innermost.Message}";

            return SettingsTestProbeResult.Failure(
                $"LLM probe failed: {detail}",
                sw.Elapsed.TotalMilliseconds,
                innermost.GetType().Name);
        }
    }

    public Task<SettingsTestProbeResult> TestLdapAsync(LdapTestProbeRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Settings is null) throw new ArgumentException("LDAP settings must be supplied.", nameof(request));
        return Task.Run(() => TestLdapCore(request.Settings, ct), ct);
    }

    private SettingsTestProbeResult TestLdapCore(LdapAuthenticationDto settings, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (!settings.UseSsl)
            return SettingsTestProbeResult.Failure("LDAP probe refused: LDAPS is required.", 0, "TlsRequired");

        var password = settings.ServicePassword;
        LdapOptions? stored = null;
        if (password is "********" or "__unchanged__")
        {
            stored = _ldapOptions?.CurrentValue;
            password = stored?.ServicePassword;
        }
        if (string.IsNullOrWhiteSpace(settings.ServiceBindDn) || string.IsNullOrWhiteSpace(password))
            return SettingsTestProbeResult.Failure(
                "LDAP probe requires service-bind credentials so sync/offboarding can be verified.",
                0,
                "ServiceBindRequired");

        try
        {
            var candidate = new LdapOptions
            {
                Server = settings.Server,
                Port = settings.Port,
                Endpoints = settings.Endpoints,
            };
            var endpoints = LdapEndpoint.Resolve(candidate);
            if (endpoints.Count == 0)
                return SettingsTestProbeResult.Failure("No LDAP endpoint configured.", 0, "Configuration");

            // The stored service password is only sent to the saved endpoints; a new one needs it typed again.
            if (stored is not null)
            {
                var saved = LdapEndpoint.Resolve(stored);
                if (endpoints.Any(endpoint => !saved.Contains(endpoint)))
                {
                    return SettingsTestProbeResult.Failure(
                        "The stored service password is only sent to the saved LDAP endpoints. "
                        + "Enter the password to test a different endpoint.",
                        0,
                        "StoredSecretDestinationChanged");
                }
            }

            var successfulEndpoints = new List<string>();
            var failedEndpoints = new List<string>();
            foreach (var endpoint in endpoints)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var identifier = new LdapDirectoryIdentifier(
                        endpoint.Host, endpoint.Port, fullyQualifiedDnsHostName: false, connectionless: false);
                    using var connection = new LdapConnection(identifier)
                    {
                        AuthType = AuthType.Basic,
                        Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.BindTimeoutSeconds, 1, 5)),
                    };
                    connection.SessionOptions.ProtocolVersion = 3;
                    connection.SessionOptions.SecureSocketLayer = true;
                    connection.Bind(new NetworkCredential(settings.ServiceBindDn, password));
                    var probe = new SearchRequest(
                        settings.BaseDn,
                        "(objectClass=*)",
                        SearchScope.Base,
                        "distinguishedName");
                    _ = (SearchResponse)connection.SendRequest(probe);

                    var userProbe = (SearchResponse)connection.SendRequest(new SearchRequest(
                        settings.ServiceBindDn,
                        "(objectClass=user)",
                        SearchScope.Base,
                        "objectSid", "tokenGroups", "userAccountControl"));
                    if (userProbe.Entries.Count != 1)
                        throw new InvalidOperationException("Service-bind account could not be read as an AD user object.");
                    var entry = userProbe.Entries[0];
                    if (!entry.Attributes.Contains("objectSid"))
                        throw new InvalidOperationException("Service-bind account is missing readable objectSid.");
                    var sidValues = entry.Attributes["objectSid"].GetValues(typeof(byte[]));
                    if (sidValues.Length == 0 || sidValues[0] is not byte[] sidBytes)
                        throw new InvalidOperationException("Service-bind objectSid is empty or malformed.");
                    _ = new SecurityIdentifier(sidBytes, 0);
                    if (!entry.Attributes.Contains("tokenGroups"))
                        throw new InvalidOperationException("Service-bind account tokenGroups is not readable.");
                    successfulEndpoints.Add($"{endpoint.Host}:{endpoint.Port}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failedEndpoints.Add($"{endpoint.Host}:{endpoint.Port} ({ex.Message})");
                    _log.LogWarning(ex, "LDAP test probe failed against {Host}:{Port}.", endpoint.Host, endpoint.Port);
                }
            }

            sw.Stop();
            if (failedEndpoints.Count == 0)
            {
                return SettingsTestProbeResult.Success(
                    $"LDAPS, BaseDn, objectSid and tokenGroups checks succeeded on every endpoint: {string.Join(", ", successfulEndpoints)}.",
                    sw.Elapsed.TotalMilliseconds);
            }
            return SettingsTestProbeResult.Failure(
                $"LDAP validation failed on {failedEndpoints.Count}/{endpoints.Count} endpoint(s): {string.Join("; ", failedEndpoints)}",
                sw.Elapsed.TotalMilliseconds,
                "EndpointValidationFailed");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            return SettingsTestProbeResult.Failure(
                $"LDAP probe failed: {ex.Message}",
                sw.Elapsed.TotalMilliseconds,
                ex.GetType().Name);
        }
    }
}

public sealed record SmtpTestProbeRequest(SmtpSettingsDto Settings, string? ToAddress);

/// <summary>
/// <paramref name="ProfileId"/> only looks up a stored API key when
/// <paramref name="Settings"/> sends the unchanged-secret marker, and that key is only used while
/// <paramref name="Settings"/> keeps the profile's saved base URL; the connection under test comes
/// entirely from <paramref name="Settings"/>. Keeping the id out of the settings DTO means the two
/// can't disagree.
/// </summary>
public sealed record LlmTestProbeRequest(string? ProfileId, LlmProfileProbeDto Settings);
public sealed record LdapTestProbeRequest(LdapAuthenticationDto Settings);

public sealed record SettingsTestProbeResult(bool Ok, string Message, double DurationMs, string? ErrorKind)
{
    public static SettingsTestProbeResult Success(string message, double durationMs) =>
        new(true, message, durationMs, null);

    public static SettingsTestProbeResult Failure(string message, double durationMs, string errorKind) =>
        new(false, message, durationMs, errorKind);
}
