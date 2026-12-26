using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using StarrDrishti.Application.Interfaces;

namespace StarrDrishti.Infrastructure.Soap;

public sealed class SoapResilienceHandler : DelegatingHandler
{
    private static readonly TimeSpan PerAttemptTimeout = TimeSpan.FromSeconds(30);
    private const int MaxRetries = 2;
    private readonly ILogger<SoapResilienceHandler>? _logger;

    public SoapResilienceHandler(ILogger<SoapResilienceHandler>? logger = null)
    {
        _logger = logger;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var bufferedContent = request.Content is null
            ? null
            : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var contentType = request.Content?.Headers.ContentType;
        var soapAction = request.Headers.TryGetValues("SOAPAction", out var actions)
            ? string.Join(",", actions)
            : "unknown";

        Exception? lastException = null;

        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            using var attemptRequest = CloneRequest(request, bufferedContent, contentType);
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attemptCts.CancelAfter(PerAttemptTimeout);
            var sw = Stopwatch.StartNew();

            try
            {
                var response = await base.SendAsync(attemptRequest, attemptCts.Token);
                if ((int)response.StatusCode >= 500 && attempt < MaxRetries)
                {
                    _logger?.LogWarning(
                        "SOAP {SoapAction} to {Uri} returned HTTP {StatusCode} on attempt {Attempt}/{MaxAttempts} after {ElapsedMs} ms; retrying.",
                        soapAction, request.RequestUri, (int)response.StatusCode, attempt + 1, MaxRetries + 1, sw.ElapsedMilliseconds);
                    response.Dispose();
                    await Task.Delay(GetBackoffDelay(attempt), cancellationToken);
                    continue;
                }

                return response;
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                lastException = new TimeoutException(
                    $"SOAP {soapAction} to {request.RequestUri} timed out after {sw.ElapsedMilliseconds} ms (limit {PerAttemptTimeout.TotalSeconds:0}s).",
                    ex);
                _logger?.LogWarning(
                    "SOAP {SoapAction} to {Uri} timed out on attempt {Attempt}/{MaxAttempts} after {ElapsedMs} ms (limit {TimeoutSec}s).",
                    soapAction, request.RequestUri, attempt + 1, MaxRetries + 1, sw.ElapsedMilliseconds, PerAttemptTimeout.TotalSeconds);
                if (attempt < MaxRetries)
                {
                    await Task.Delay(GetBackoffDelay(attempt), cancellationToken);
                }
            }
            catch (HttpRequestException ex)
            {
                lastException = ex;
                _logger?.LogWarning(
                    ex,
                    "SOAP {SoapAction} to {Uri} failed on attempt {Attempt}/{MaxAttempts} after {ElapsedMs} ms.",
                    soapAction, request.RequestUri, attempt + 1, MaxRetries + 1, sw.ElapsedMilliseconds);
                if (attempt < MaxRetries)
                {
                    await Task.Delay(GetBackoffDelay(attempt), cancellationToken);
                }
            }
        }

        throw new HttpRequestException(
            $"SOAP {soapAction} request to {request.RequestUri} failed after {MaxRetries + 1} attempts: {lastException?.Message}",
            lastException);
    }

    private static HttpRequestMessage CloneRequest(
        HttpRequestMessage source,
        byte[]? bufferedContent,
        System.Net.Http.Headers.MediaTypeHeaderValue? contentType)
    {
        var clone = new HttpRequestMessage(source.Method, source.RequestUri)
        {
            Version = source.Version
        };

        foreach (var header in source.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (bufferedContent is not null)
        {
            var content = new ByteArrayContent(bufferedContent);
            if (contentType is not null)
            {
                content.Headers.ContentType = contentType;
            }
            clone.Content = content;
        }

        return clone;
    }

    private static TimeSpan GetBackoffDelay(int attempt)
    {
        var baseMs = 300 * (int)Math.Pow(2, attempt);
        var jitterMs = Random.Shared.Next(0, 150);
        return TimeSpan.FromMilliseconds(baseMs + jitterMs);
    }
}

public sealed class StarrSoapClient : ISoapCoreClient, IDisposable
{
    public const string HttpClientName = "StarrSoap";
    public const string DefaultEndpoint = "https://d1zpa9eaxy19y4.cloudfront.net/core";

    private static readonly XNamespace SoapEnv = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace StarrNs = "http://starrhealth.example/core/v1";
    private static readonly TimeSpan SessionMaxAge = TimeSpan.FromMinutes(5);
    private const int SessionMaxCalls = 25;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<StarrSoapClient> _logger;
    private readonly string _endpoint;
    private readonly string _username;
    private readonly string _password;

    private readonly SemaphoreSlim _sessionLock = new(1, 1);
    private string? _sessionToken;
    private DateTimeOffset _sessionObtainedAtUtc = DateTimeOffset.MinValue;
    private int _sessionCallCount;

    public StarrSoapClient(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<StarrSoapClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _endpoint = string.IsNullOrWhiteSpace(configuration["SOAP_ENDPOINT"])
            ? DefaultEndpoint
            : configuration["SOAP_ENDPOINT"]!;
        _username = configuration["SOAP_USERNAME"] ?? string.Empty;
        _password = configuration["SOAP_PASSWORD"] ?? string.Empty;
    }

    public async Task<PolicyMemberSnapshot> GetPolicyAsync(string policyNumber, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(policyNumber);

        var (doc, _) = await ExecuteAuthenticatedAsync(
            "GetPolicy",
            token => new XElement(StarrNs + "GetPolicy",
                new XElement(StarrNs + "SessionToken", token),
                new XElement(StarrNs + "PolicyNumber", policyNumber)),
            ct);

        var plan = FindValue(doc, "Plan", "PlanName", "ProductName");
        var age = ParseInt(FindValue(doc, "Age", "MemberAge", "PatientAge"));
        var sumInsured = ParseDecimal(FindValue(doc, "SumInsured", "SI", "CoverageAmount"));
        var startDate = ParseDate(FindValue(doc, "FirstPolicyStartDate", "PolicyStartDate", "StartDate", "InceptionDate"));
        var patientName = FindValue(doc, "MemberName", "PatientName", "InsuredName", "Name");

        return new PolicyMemberSnapshot(
            PolicyNumber: policyNumber,
            Plan: plan,
            Age: age,
            SumInsured: sumInsured,
            PolicyStartDate: startDate,
            PatientName: patientName,
            RawXml: doc.ToString(SaveOptions.DisableFormatting));
    }

    public async Task<SoapDecisionResult> SubmitClaimDecisionAsync(
        SoapDecisionRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sw = Stopwatch.StartNew();

        try
        {
            var (doc, latencyMs) = await ExecuteAuthenticatedAsync(
                "SubmitClaimDecision",
                token => new XElement(StarrNs + "SubmitClaimDecision",
                    new XElement(StarrNs + "SessionToken", token),
                    new XElement(StarrNs + "RequestId", request.RequestId),
                    new XElement(StarrNs + "ClaimId", request.ClaimId),
                    new XElement(StarrNs + "Decision", request.Decision),
                    new XElement(StarrNs + "PayableAmount", request.ApprovedAmount.ToString("0.00", CultureInfo.InvariantCulture)),
                    new XElement(StarrNs + "Remarks", request.Remarks ?? string.Empty)),
                ct);

            var referenceId = FindValue(doc, "ReferenceNumber", "CoreReferenceId", "ReferenceId", "TransactionId", "RefId");
            var statusRaw = FindValue(doc, "Status", "CoreStatus", "ClaimStatus", "Result");
            var errorText = FindValue(doc, "ErrorMessage", "Error", "FaultString");

            var success = !string.Equals(statusRaw, "ERROR", StringComparison.OrdinalIgnoreCase)
                          && !string.Equals(statusRaw, "FAILED", StringComparison.OrdinalIgnoreCase)
                          && string.IsNullOrWhiteSpace(errorText);

            return new SoapDecisionResult(
                Success: success,
                CoreReferenceId: referenceId,
                CoreStatusRaw: statusRaw,
                ErrorMessage: success ? null : (errorText ?? $"SOAP returned status '{statusRaw}'"),
                LatencyMs: latencyMs);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            sw.Stop();
            _logger.LogWarning(ex, "SubmitClaimDecision failed for claim {ClaimId} (requestId={RequestId})",
                request.ClaimId, request.RequestId);

            return new SoapDecisionResult(
                Success: false,
                CoreReferenceId: null,
                CoreStatusRaw: null,
                ErrorMessage: ex.Message,
                LatencyMs: (int)sw.ElapsedMilliseconds);
        }
    }

    public async Task<SoapStatusResult> GetClaimStatusAsync(string claimId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(claimId);

        var (doc, latencyMs) = await ExecuteAuthenticatedAsync(
            "GetClaimStatus",
            token => new XElement(StarrNs + "GetClaimStatus",
                new XElement(StarrNs + "SessionToken", token),
                new XElement(StarrNs + "ClaimId", claimId)),
            ct);

        return new SoapStatusResult(
            ClaimId: claimId,
            CoreReferenceId: FindValue(doc, "ReferenceNumber", "CoreReferenceId", "ReferenceId", "TransactionId", "RefId"),
            CoreStatusRaw: FindValue(doc, "Status", "CoreStatus", "ClaimStatus", "Result"),
            RawXml: doc.ToString(SaveOptions.DisableFormatting),
            LatencyMs: latencyMs);
    }

    private async Task<(XDocument Document, int LatencyMs)> ExecuteAuthenticatedAsync(
        string action,
        Func<string, XElement> bodyFactory,
        CancellationToken ct)
    {
        var token = await GetOrRefreshSessionTokenAsync(failedToken: null, ct);

        try
        {
            return await SendSoapAsync(action, bodyFactory(token), ct);
        }
        catch (SoapSessionExpiredException ex)
        {
            _logger.LogInformation("SOAP session expired during {Action} ({Message}); re-authenticating and retrying once.",
                action, ex.Message);

            var refreshedToken = await GetOrRefreshSessionTokenAsync(failedToken: token, ct);
            return await SendSoapAsync(action, bodyFactory(refreshedToken), ct);
        }
    }

    private async Task<string> GetOrRefreshSessionTokenAsync(string? failedToken, CancellationToken ct)
    {
        await _sessionLock.WaitAsync(ct);
        try
        {
            var mustRefresh =
                string.IsNullOrWhiteSpace(_sessionToken) ||
                (failedToken is not null && string.Equals(_sessionToken, failedToken, StringComparison.Ordinal)) ||
                (DateTimeOffset.UtcNow - _sessionObtainedAtUtc) >= SessionMaxAge ||
                _sessionCallCount >= SessionMaxCalls;

            if (!mustRefresh)
            {
                _sessionCallCount++;
                return _sessionToken!;
            }

            if (string.IsNullOrWhiteSpace(_username) || string.IsNullOrWhiteSpace(_password))
            {
                throw new InvalidOperationException("SOAP_USERNAME and SOAP_PASSWORD must be configured.");
            }

            var loginBody = new XElement(StarrNs + "Login",
                new XElement(StarrNs + "Username", _username),
                new XElement(StarrNs + "Password", _password));

            var (loginDoc, _) = await SendSoapAsync("Login", loginBody, ct, isLoginCall: true);
            var newToken = FindValue(loginDoc, "SessionToken", "Token", "SessionId", "AuthToken");

            if (string.IsNullOrWhiteSpace(newToken))
            {
                throw new InvalidOperationException("SOAP Login succeeded but no session token was found in response.");
            }

            _sessionToken = newToken;
            _sessionObtainedAtUtc = DateTimeOffset.UtcNow;
            _sessionCallCount = 1;
            return _sessionToken;
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private async Task<(XDocument Document, int LatencyMs)> SendSoapAsync(
        string action,
        XElement bodyElement,
        CancellationToken ct,
        bool isLoginCall = false)
    {
        var envelope = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(SoapEnv + "Envelope",
                new XAttribute(XNamespace.Xmlns + "soapenv", SoapEnv.NamespaceName),
                new XElement(SoapEnv + "Header"),
                new XElement(SoapEnv + "Body", bodyElement)));

        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(
                envelope.ToString(SaveOptions.DisableFormatting),
                Encoding.UTF8,
                "text/xml")
        };
        request.Headers.Add("SOAPAction", $"\"urn:{action}\"");

        var client = _httpClientFactory.CreateClient(HttpClientName);
        var sw = Stopwatch.StartNew();

        using var response = await client.SendAsync(request, ct);
        var xmlText = await response.Content.ReadAsStringAsync(ct);
        sw.Stop();

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden && !isLoginCall)
        {
            throw new SoapSessionExpiredException($"HTTP {(int)response.StatusCode} returned by SOAP endpoint.");
        }

        XDocument doc;
        try
        {
            doc = XDocument.Parse(xmlText);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"SOAP {action} returned non-XML payload (HTTP {(int)response.StatusCode}): {Truncate(xmlText, 300)}",
                ex);
        }

        var fault = FindElement(doc, "Fault");
        if (fault is not null)
        {
            var faultCode = FindValue(fault, "faultcode", "Code") ?? "Unknown";
            var faultString = FindValue(fault, "faultstring", "Reason", "Text", "Message") ?? "SOAP Fault";

            if (!isLoginCall && IsSessionExpiredMessage(faultCode, faultString))
            {
                throw new SoapSessionExpiredException($"{faultCode}: {faultString}");
            }

            throw new InvalidOperationException($"SOAP {action} fault ({faultCode}): {faultString}");
        }

        if (!response.IsSuccessStatusCode)
        {
            if (!isLoginCall && IsSessionExpiredMessage(xmlText))
            {
                throw new SoapSessionExpiredException($"HTTP {(int)response.StatusCode}: {Truncate(xmlText, 200)}");
            }

            throw new HttpRequestException(
                $"SOAP {action} failed with HTTP {(int)response.StatusCode}: {Truncate(xmlText, 300)}");
        }

        if (!isLoginCall)
        {
            var statusValue = FindValue(doc, "ErrorMessage", "Error", "Status");
            if (statusValue is not null && IsSessionExpiredMessage(statusValue))
            {
                throw new SoapSessionExpiredException(statusValue);
            }
        }

        return (doc, (int)sw.ElapsedMilliseconds);
    }

    private static XElement? FindElement(XContainer container, params string[] localNames)
    {
        return container.Descendants().FirstOrDefault(e =>
            localNames.Any(n => string.Equals(e.Name.LocalName, n, StringComparison.OrdinalIgnoreCase)));
    }

    private static string? FindValue(XContainer container, params string[] localNames)
    {
        var el = FindElement(container, localNames);
        var val = el?.Value?.Trim();
        return string.IsNullOrEmpty(val) ? null : val;
    }

    private static int? ParseInt(string? raw)
        => int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static decimal? ParseDecimal(string? raw)
        => decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static DateOnly? ParseDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (DateOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return DateOnly.FromDateTime(dto.DateTime);
        return null;
    }

    private static bool IsSessionExpiredMessage(params string[] values)
    {
        foreach (var v in values)
        {
            if (string.IsNullOrWhiteSpace(v)) continue;
            if (v.Contains("session", StringComparison.OrdinalIgnoreCase) &&
                (v.Contains("expired", StringComparison.OrdinalIgnoreCase) ||
                 v.Contains("invalid", StringComparison.OrdinalIgnoreCase) ||
                 v.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                 v.Contains("timeout", StringComparison.OrdinalIgnoreCase)))
                return true;

            if (v.Contains("not logged in", StringComparison.OrdinalIgnoreCase) ||
                v.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) ||
                v.Contains("invalid token", StringComparison.OrdinalIgnoreCase) ||
                v.Contains("token expired", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength] + "...";

    public void Dispose() => _sessionLock.Dispose();

    private sealed class SoapSessionExpiredException(string message) : Exception(message);
}
