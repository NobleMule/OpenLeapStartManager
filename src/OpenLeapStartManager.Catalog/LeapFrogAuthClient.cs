using System.Net;
using System.Text.Json;

namespace OpenLeapStartManager.Catalog;

/// <summary>
/// Immutable in-memory snapshot of an authenticated LeapFrog REST SSO session
/// and its short-lived AWS CloudFront download cookies.
/// </summary>
public sealed record LeapFrogSession
{
    public required string Email { get; init; }
    public required string SessionToken { get; init; }
    public string? ParentId { get; init; }
    public required string CloudFrontPolicy { get; init; }
    public required string CloudFrontSignature { get; init; }
    public required string CloudFrontKeyPairId { get; init; }
    public required DateTimeOffset AcquiredAtUtc { get; init; }

    public bool HasCloudFrontCookies =>
        !string.IsNullOrWhiteSpace(CloudFrontPolicy) &&
        !string.IsNullOrWhiteSpace(CloudFrontSignature) &&
        !string.IsNullOrWhiteSpace(CloudFrontKeyPairId);

    public string CookieHeader =>
        $"CloudFront-Policy={CloudFrontPolicy}; " +
        $"CloudFront-Signature={CloudFrontSignature}; " +
        $"CloudFront-Key-Pair-Id={CloudFrontKeyPairId}";
}

/// <summary>
/// Exception thrown when LeapFrog REST SSO authentication or cookie refresh fails.
/// </summary>
public sealed class LeapFrogAuthenticationException(
    string message,
    HttpStatusCode? statusCode = null,
    Exception? innerException = null) : Exception(message, innerException)
{
    public HttpStatusCode? StatusCode { get; } = statusCode;
}

/// <summary>
/// Authenticates against LeapFrog's REST SSO endpoint and manages short-lived AWS CloudFront
/// download cookies in memory for the current session.
/// </summary>
public sealed class LeapFrogAuthClient : IDisposable
{
    private static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromMinutes(4);

    private readonly HttpClient _httpClient;
    private readonly string _ssoUrl;
    private readonly string _callerId;
    private readonly string _userAgent;
    private readonly TimeSpan _cookieRefreshInterval;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private volatile LeapFrogSession? _currentSession;
    private bool _disposed;

    public LeapFrogAuthClient(
        HttpClient httpClient,
        string ssoUrl = LeapFrogEndpoints.SsoEndpointUrl,
        string callerId = LeapFrogEndpoints.DefaultCallerId,
        TimeSpan? cookieRefreshInterval = null,
        string userAgent = LeapFrogEndpoints.DefaultUserAgent)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ArgumentException.ThrowIfNullOrWhiteSpace(ssoUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(callerId);

        _ssoUrl = ssoUrl.Trim();
        _callerId = callerId.Trim();
        _userAgent = string.IsNullOrWhiteSpace(userAgent) ? LeapFrogEndpoints.DefaultUserAgent : userAgent.Trim();
        _cookieRefreshInterval = cookieRefreshInterval ?? DefaultRefreshInterval;
    }

    public LeapFrogSession? CurrentSession => _currentSession;
    public bool IsSignedIn => _currentSession is not null;

    /// <summary>
    /// Signs in with a LeapFrog parent account and ensures CloudFront download cookies are acquired.
    /// </summary>
    public async Task<LeapFrogSession> SignInAsync(
        string email,
        string password,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);

        var trimmedEmail = email.Trim();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
            using var request = new HttpRequestMessage(HttpMethod.Post, _ssoUrl);
            request.Headers.TryAddWithoutValidation("x-caller-id", _callerId);
            if (!request.Headers.Contains("User-Agent") && !_httpClient.DefaultRequestHeaders.Contains("User-Agent"))
                request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
            request.Content = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("email", trimmedEmail),
                new KeyValuePair<string, string>("password", password),
                new KeyValuePair<string, string>("ts", timestamp)
            ]);

            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new LeapFrogAuthenticationException("Invalid LeapFrog email or password.", response.StatusCode);

            var data = ParseEnvelopeOrThrow(body, response.StatusCode, response.IsSuccessStatusCode, "LeapFrog sign-in failed.");

            var token = GetOptionalString(data, "token");
            if (string.IsNullOrWhiteSpace(token))
                throw new LeapFrogAuthenticationException("LeapFrog sign-in response did not contain a session token.", response.StatusCode);

            var parentId = ExtractParentId(data);
            var policy = GetOptionalString(data, "CloudFront-Policy") ?? string.Empty;
            var signature = GetOptionalString(data, "CloudFront-Signature") ?? string.Empty;
            var keyPairId = GetOptionalString(data, "CloudFront-Key-Pair-Id") ?? string.Empty;

            LeapFrogSession session;
            if (!string.IsNullOrWhiteSpace(policy) &&
                !string.IsNullOrWhiteSpace(signature) &&
                !string.IsNullOrWhiteSpace(keyPairId))
            {
                session = new LeapFrogSession
                {
                    Email = trimmedEmail,
                    SessionToken = token,
                    ParentId = parentId,
                    CloudFrontPolicy = policy,
                    CloudFrontSignature = signature,
                    CloudFrontKeyPairId = keyPairId,
                    AcquiredAtUtc = DateTimeOffset.UtcNow
                };
            }
            else
            {
                session = await RefreshSessionCoreAsync(trimmedEmail, token, parentId, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!session.HasCloudFrontCookies)
                throw new LeapFrogAuthenticationException("LeapFrog sign-in succeeded, but no CloudFront download cookies were returned.");

            _currentSession = session;
            return session;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Returns an active CloudFront Cookie header for the current session, refreshing via GET /sso?keep=true
    /// when the cookie is stale or <paramref name="forceRefresh"/> is requested.
    /// </summary>
    public async Task<string?> GetValidCookieHeaderAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = _currentSession;
            if (existing is null)
                return null;

            if (!forceRefresh &&
                existing.HasCloudFrontCookies &&
                (DateTimeOffset.UtcNow - existing.AcquiredAtUtc) < _cookieRefreshInterval)
            {
                return existing.CookieHeader;
            }

            try
            {
                var refreshed = await RefreshSessionCoreAsync(
                    existing.Email,
                    existing.SessionToken,
                    existing.ParentId,
                    cancellationToken).ConfigureAwait(false);

                _currentSession = refreshed;
                return refreshed.CookieHeader;
            }
            catch (LeapFrogAuthenticationException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                _currentSession = null;
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Clears the in-memory session and CloudFront download cookies.
    /// </summary>
    public void SignOut()
    {
        if (_disposed)
            return;

        _gate.Wait();
        try
        {
            _currentSession = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<LeapFrogSession> RefreshSessionCoreAsync(
        string email,
        string sessionToken,
        string? parentId,
        CancellationToken cancellationToken)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var separator = _ssoUrl.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        var refreshUrl = $"{_ssoUrl}{separator}keep=true&ts={timestamp}";

        using var request = new HttpRequestMessage(HttpMethod.Get, refreshUrl);
        request.Headers.TryAddWithoutValidation("x-caller-id", _callerId);
        request.Headers.TryAddWithoutValidation("x-session-token", sessionToken);
        if (!request.Headers.Contains("User-Agent") && !_httpClient.DefaultRequestHeaders.Contains("User-Agent"))
            request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new LeapFrogAuthenticationException("LeapFrog session expired or unauthorized.", response.StatusCode);

        var data = ParseEnvelopeOrThrow(body, response.StatusCode, response.IsSuccessStatusCode, "Failed to refresh LeapFrog download session.");

        var updatedToken = GetOptionalString(data, "token");
        var effectiveToken = !string.IsNullOrWhiteSpace(updatedToken) ? updatedToken : sessionToken;
        var updatedParentId = ExtractParentId(data) ?? parentId;

        var policy = GetOptionalString(data, "CloudFront-Policy") ?? string.Empty;
        var signature = GetOptionalString(data, "CloudFront-Signature") ?? string.Empty;
        var keyPairId = GetOptionalString(data, "CloudFront-Key-Pair-Id") ?? string.Empty;

        var session = new LeapFrogSession
        {
            Email = email,
            SessionToken = effectiveToken,
            ParentId = updatedParentId,
            CloudFrontPolicy = policy,
            CloudFrontSignature = signature,
            CloudFrontKeyPairId = keyPairId,
            AcquiredAtUtc = DateTimeOffset.UtcNow
        };

        if (!session.HasCloudFrontCookies)
            throw new LeapFrogAuthenticationException("LeapFrog sign-in succeeded, but no CloudFront download cookies were returned.", response.StatusCode);

        return session;
    }

    private static JsonElement ParseEnvelopeOrThrow(
        string body,
        HttpStatusCode statusCode,
        bool isSuccessStatusCode,
        string defaultError)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new LeapFrogAuthenticationException(
                $"{defaultError} (HTTP {(int)statusCode} {statusCode}).",
                statusCode);
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            var statusOk = !root.TryGetProperty("status", out var statusProp) ||
                           statusProp.ValueKind != JsonValueKind.False;

            var hasData = root.TryGetProperty("data", out var dataProp);

            if (!isSuccessStatusCode || !statusOk)
            {
                var detail = hasData ? ExtractErrorMessage(dataProp) : null;
                var message = !string.IsNullOrWhiteSpace(detail)
                    ? detail
                    : $"{defaultError} (HTTP {(int)statusCode} {statusCode}).";
                throw new LeapFrogAuthenticationException(message, statusCode);
            }

            if (!hasData || dataProp.ValueKind != JsonValueKind.Object)
            {
                throw new LeapFrogAuthenticationException(
                    $"{defaultError} Unexpected response payload.",
                    statusCode);
            }

            return dataProp.Clone();
        }
        catch (LeapFrogAuthenticationException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            throw new LeapFrogAuthenticationException(
                $"{defaultError} (HTTP {(int)statusCode} {statusCode}).",
                statusCode,
                ex);
        }
    }

    private static string? ExtractErrorMessage(JsonElement dataElement)
    {
        if (dataElement.ValueKind == JsonValueKind.String)
            return dataElement.GetString()?.Trim();

        if (dataElement.ValueKind == JsonValueKind.Object)
        {
            return GetOptionalString(dataElement, "message")
                ?? GetOptionalString(dataElement, "faultType")
                ?? GetOptionalString(dataElement, "error")
                ?? dataElement.GetRawText();
        }

        return null;
    }

    private static string? ExtractParentId(JsonElement data)
    {
        if (!data.TryGetProperty("parent", out var parent) || parent.ValueKind != JsonValueKind.Object)
            return null;

        return GetScalarAsString(parent, "parentID") ?? GetScalarAsString(parent, "parentId");
    }

    private static string? GetOptionalString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop))
            return null;

        return prop.ValueKind == JsonValueKind.String ? prop.GetString()?.Trim() : null;
    }

    private static string? GetScalarAsString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop))
            return null;

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString()?.Trim(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null
        };
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _currentSession = null;
        _gate.Dispose();
    }
}
