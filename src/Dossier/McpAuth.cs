using System.Net;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Dossier;

/// <summary>Bearer-token validation settings for <c>/mcp</c>. Resource-server validation only.</summary>
public sealed class McpAuthOptions
{
    public string Issuer { get; init; } = string.Empty;
    public string Audience { get; init; } = string.Empty;
    public string? RequiredScope { get; init; }
    public string? RequiredRole { get; init; }

    /// <summary>How long fetched discovery/JWKS keys are reused before a fresh fetch.</summary>
    public TimeSpan KeyCacheDuration { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Minimum gap between forced refreshes after an unknown key id or failed validation.</summary>
    public TimeSpan RefreshCooldown { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Test seam: use this HTTP handler when fetching discovery and JWKS.</summary>
    public HttpMessageHandler? HttpHandler { get; init; }

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Issuer))
        {
            return "MCP bearer authentication requires an OIDC issuer (--issuer or DOSSIER_MCP_ISSUER)";
        }

        if (string.IsNullOrWhiteSpace(Audience))
        {
            return "MCP bearer authentication requires an audience (--audience or DOSSIER_MCP_AUDIENCE)";
        }

        if (!Uri.TryCreate(Issuer.Trim(), UriKind.Absolute, out var issuerUri)
            || issuerUri.Scheme is not ("https" or "http")
            || !string.IsNullOrEmpty(issuerUri.Query)
            || !string.IsNullOrEmpty(issuerUri.Fragment))
        {
            return $"MCP issuer must be an absolute http(s) URL without query or fragment, got \"{Issuer}\"";
        }

        if (issuerUri.Scheme == "http" && !IsLoopbackHost(issuerUri))
        {
            return "MCP issuer must use https unless it is a loopback address";
        }

        if (RequiredScope is not null && string.IsNullOrWhiteSpace(RequiredScope))
        {
            return "MCP required scope must not be blank";
        }

        if (RequiredRole is not null && string.IsNullOrWhiteSpace(RequiredRole))
        {
            return "MCP required role must not be blank";
        }

        return null;
    }

    internal static bool IsLoopbackHost(Uri uri) =>
        uri.IsLoopback
        || (IPAddress.TryParse(uri.Host, out var address) && IPAddress.IsLoopback(address));
}

public sealed record McpAuthResult(bool Allowed, string? Subject, string? ErrorCode, string? ErrorDescription);

public interface IMcpTokenAuthenticator
{
    ValueTask<McpAuthResult> AuthenticateAsync(string? authorizationHeader, CancellationToken cancellationToken);
}

/// <summary>
/// Validates bearer JWTs with Microsoft.IdentityModel.JsonWebTokens (parsing, JWKS key parsing and
/// signature/issuer/audience/lifetime checks are all done by the library). Discovery and JWKS are
/// fetched from the configured issuer, cached with a TTL and refreshed with a cooldown on rotation.
/// Any fetch/parse/configuration failure rejects the request: there is no permissive fallback.
/// </summary>
public sealed class McpTokenAuthenticator : IMcpTokenAuthenticator, IDisposable
{
    private static readonly string[] ValidAlgorithms =
    [
        SecurityAlgorithms.RsaSha256,
        SecurityAlgorithms.RsaSha384,
        SecurityAlgorithms.RsaSha512,
        SecurityAlgorithms.RsaSsaPssSha256,
        SecurityAlgorithms.RsaSsaPssSha384,
        SecurityAlgorithms.RsaSsaPssSha512,
        SecurityAlgorithms.EcdsaSha256,
        SecurityAlgorithms.EcdsaSha384,
        SecurityAlgorithms.EcdsaSha512,
    ];

    private readonly McpAuthOptions options;
    private readonly string issuer;
    private readonly string audience;
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly JsonWebTokenHandler handler = new() { MapInboundClaims = false };
    private readonly SemaphoreSlim refreshGate = new(1, 1);
    private readonly object keyLock = new();

    private List<SecurityKey> keys = new();
    private DateTimeOffset fetchedAt = DateTimeOffset.MinValue;
    private DateTimeOffset lastForcedAttemptAt = DateTimeOffset.MinValue;
    private string? jwksUri;

    public McpTokenAuthenticator(McpAuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var error = options.Validate();
        if (error is not null)
        {
            throw new InvalidOperationException(error);
        }

        this.options = options;
        issuer = options.Issuer.Trim().TrimEnd('/');
        audience = options.Audience.Trim();
        if (options.HttpHandler is not null)
        {
            http = new HttpClient(options.HttpHandler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(10),
            };
            ownsHttp = true;
        }
        else
        {
            http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            ownsHttp = true;
        }
    }

    public void Dispose()
    {
        if (ownsHttp)
        {
            http.Dispose();
        }

        refreshGate.Dispose();
    }

    public async ValueTask<McpAuthResult> AuthenticateAsync(string? authorizationHeader, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader))
        {
            return new McpAuthResult(false, null, null, "bearer token required");
        }

        var text = authorizationHeader.Trim();
        const string Prefix = "Bearer ";
        if (!text.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return new McpAuthResult(false, null, "invalid_request", "authorization must use the Bearer scheme");
        }

        var token = text[Prefix.Length..].Trim();
        if (token.Length == 0 || token.Any(char.IsWhiteSpace))
        {
            return new McpAuthResult(false, null, "invalid_token", "malformed bearer token");
        }

        if (!handler.CanReadToken(token))
        {
            return new McpAuthResult(false, null, "invalid_token", "malformed bearer token");
        }

        string? kid = null;
        try
        {
            kid = handler.ReadJsonWebToken(token).Kid;
        }
        catch (Exception)
        {
            return new McpAuthResult(false, null, "invalid_token", "malformed bearer token");
        }

        List<SecurityKey> current;
        try
        {
            current = await GetKeysAsync(forceRefresh: false, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return new McpAuthResult(false, null, "invalid_token", "token signing keys unavailable");
        }

        var result = await ValidateAsync(token, current).ConfigureAwait(false);
        var shouldRefresh = !result.IsValid
            && (kid is null || !current.Any(key => key.KeyId == kid) || LastForcedRefreshExpired());
        if (shouldRefresh)
        {
            try
            {
                var refreshed = await GetKeysAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
                if (!ReferenceEquals(refreshed, current) && refreshed.Count > 0)
                {
                    result = await ValidateAsync(token, refreshed).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // Fail closed: keep the failed validation result.
            }
        }

        if (!result.IsValid)
        {
            return new McpAuthResult(false, null, "invalid_token", "token validation failed");
        }

        var identity = result.ClaimsIdentity;
        if (identity is null)
        {
            return new McpAuthResult(false, null, "invalid_token", "token has no claims");
        }

        if (options.RequiredScope is { } requiredScope
            && !HasScope(identity.Claims, requiredScope.Trim()))
        {
            return new McpAuthResult(false, null, "insufficient_scope", "required scope missing");
        }

        if (options.RequiredRole is { } requiredRole
            && !HasRole(identity.Claims, requiredRole.Trim()))
        {
            return new McpAuthResult(false, null, "invalid_token", "required role missing");
        }

        var subject = identity.FindFirst("sub")?.Value
            ?? identity.FindFirst("client_id")?.Value
            ?? identity.Name;
        return new McpAuthResult(true, subject, null, null);
    }

    private bool LastForcedRefreshExpired()
    {
        lock (keyLock)
        {
            return DateTimeOffset.UtcNow - lastForcedAttemptAt >= options.RefreshCooldown;
        }
    }

    private async Task<TokenValidationResult> ValidateAsync(string token, List<SecurityKey> signingKeys)
    {
        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = issuer,
            ValidateAudience = true,
            ValidAudience = audience,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = signingKeys.ToArray(),
            ValidAlgorithms = ValidAlgorithms,
            ClockSkew = TimeSpan.FromMinutes(1),
        };
        return await handler.ValidateTokenAsync(token, parameters).ConfigureAwait(false);
    }

    private async Task<List<SecurityKey>> GetKeysAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        List<SecurityKey> snapshot;
        lock (keyLock)
        {
            snapshot = keys;
            if (!forceRefresh && snapshot.Count > 0 && DateTimeOffset.UtcNow - fetchedAt < options.KeyCacheDuration)
            {
                return snapshot;
            }

            if (forceRefresh && snapshot.Count > 0 && DateTimeOffset.UtcNow - lastForcedAttemptAt < options.RefreshCooldown)
            {
                return snapshot;
            }
        }

        await refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (keyLock)
            {
                snapshot = keys;
                var now = DateTimeOffset.UtcNow;
                if (!forceRefresh && snapshot.Count > 0 && now - fetchedAt < options.KeyCacheDuration)
                {
                    return snapshot;
                }

                if (forceRefresh && snapshot.Count > 0 && now - lastForcedAttemptAt < options.RefreshCooldown)
                {
                    return snapshot;
                }
            }

            try
            {
                var fresh = await FetchKeysAsync(cancellationToken).ConfigureAwait(false);
                lock (keyLock)
                {
                    keys = fresh;
                    fetchedAt = DateTimeOffset.UtcNow;
                    if (forceRefresh)
                    {
                        lastForcedAttemptAt = fetchedAt;
                    }

                    return fresh;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                lock (keyLock)
                {
                    if (forceRefresh)
                    {
                        lastForcedAttemptAt = DateTimeOffset.UtcNow;
                    }
                }

                Console.Error.WriteLine($"warning: MCP token signing keys could not be fetched: {exception.GetType().Name}");
                throw;
            }
        }
        finally
        {
            refreshGate.Release();
        }
    }

    private async Task<List<SecurityKey>> FetchKeysAsync(CancellationToken cancellationToken)
    {
        var jwksUrl = jwksUri;
        if (string.IsNullOrEmpty(jwksUrl))
        {
            var discoveryUrl = issuer + "/.well-known/openid-configuration";
            var document = await FetchJsonAsync(discoveryUrl, cancellationToken).ConfigureAwait(false);
            using (document)
            {
                var root = document.RootElement;
                if (!root.TryGetProperty("issuer", out var issuerClaim)
                    || issuerClaim.ValueKind != JsonValueKind.String
                    || !string.Equals(issuerClaim.GetString()?.TrimEnd('/'), issuer, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("OIDC discovery issuer does not match the configured issuer");
                }

                if (!root.TryGetProperty("jwks_uri", out var jwksClaim)
                    || jwksClaim.ValueKind != JsonValueKind.String
                    || !Uri.TryCreate(jwksClaim.GetString(), UriKind.Absolute, out var parsed)
                    || parsed.Scheme is not ("https" or "http")
                    || (parsed.Scheme == "http" && !McpAuthOptions.IsLoopbackHost(parsed)))
                {
                    throw new InvalidOperationException("OIDC discovery returned an invalid jwks_uri");
                }

                jwksUri = parsed.AbsoluteUri;
                jwksUrl = jwksUri;
            }
        }

        var keysJson = await FetchJsonAsync(jwksUrl!, cancellationToken).ConfigureAwait(false);
        using (keysJson)
        {
            var set = new JsonWebKeySet(keysJson.RootElement.GetRawText());
            var signingKeys = set.GetSigningKeys()
                .Where(key => key is not SymmetricSecurityKey)
                .ToList();
            if (signingKeys.Count == 0)
            {
                throw new InvalidOperationException("JWKS contained no usable asymmetric signing keys");
            }

            return signingKeys;
        }
    }

    private async Task<JsonDocument> FetchJsonAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} fetching {url}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        var text = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        if (text.Length > 1024 * 1024)
        {
            throw new InvalidOperationException("metadata response too large");
        }

        return JsonDocument.Parse(text);
    }

    private static bool HasScope(IEnumerable<System.Security.Claims.Claim> claims, string required)
    {
        foreach (var claim in claims)
        {
            if (claim.Type is not ("scope" or "scp"))
            {
                continue;
            }

            foreach (var part in claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.Equals(part, required, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasRole(IEnumerable<System.Security.Claims.Claim> claims, string required)
    {
        foreach (var claim in claims)
        {
            if (claim.Type is not ("role" or "roles"))
            {
                continue;
            }

            if (string.Equals(claim.Value, required, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
