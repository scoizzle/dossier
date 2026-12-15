using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Dossier;

/// <summary>Bearer-token validation settings for <c>/mcp</c>. Resource-server validation only.</summary>
public sealed class McpAuthOptions
{
    public string Issuer { get; init; } = string.Empty;
    public string Audience { get; init; } = string.Empty;
    public string? RequiredScope { get; init; }
    public string? RequiredRole { get; init; }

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

/// <summary>
/// Wires Microsoft.AspNetCore.Authentication.JwtBearer for the <c>/mcp</c> endpoint: OIDC
/// discovery/JWKS with issuer validation, scope/role checks and a typed 401 challenge.
/// </summary>
internal static class McpAuthConfiguration
{
    private const string ErrorCodeItem = "dossier.auth.error_code";
    private const string ErrorDescriptionItem = "dossier.auth.error_description";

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

    public static void AddMcpAuth(IServiceCollection services, McpAuthOptions auth)
    {
        ArgumentNullException.ThrowIfNull(auth);
        var error = auth.Validate();
        if (error is not null)
        {
            throw new InvalidOperationException(error);
        }

        var issuer = auth.Issuer.Trim().TrimEnd('/');
        var audience = auth.Audience.Trim();
        var issuerUri = new Uri(issuer);
        var metadataAddress = issuer + "/.well-known/openid-configuration";
        var requireHttps = issuerUri.Scheme == "https";
        var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var retriever = new HttpDocumentRetriever(httpClient) { RequireHttps = requireHttps };
        var configurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(
            metadataAddress,
            new OpenIdConnectConfigurationRetriever(),
            retriever,
            new IssuerConfigurationValidator(issuer));

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                options.Authority = issuer;
                options.MetadataAddress = metadataAddress;
                options.Audience = audience;
                options.RequireHttpsMetadata = requireHttps;
                options.MapInboundClaims = false;
                options.SaveToken = false;
                options.RefreshOnIssuerKeyNotFound = true;
                options.ConfigurationManager = configurationManager;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = issuer,
                    ValidateAudience = true,
                    ValidAudience = audience,
                    ValidateLifetime = true,
                    RequireExpirationTime = true,
                    RequireSignedTokens = true,
                    ValidateIssuerSigningKey = true,
                    ValidAlgorithms = ValidAlgorithms,
                    ClockSkew = TimeSpan.FromMinutes(1),
                };
                options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        ValidateClaims(context, auth);
                        return Task.CompletedTask;
                    },
                    OnChallenge = ChallengeAsync,
                };
            });
    }

    private static void ValidateClaims(TokenValidatedContext context, McpAuthOptions auth)
    {
        var principal = context.Principal;
        var identity = principal?.Identity as ClaimsIdentity;
        if (principal is null || identity is null)
        {
            context.HttpContext.Items[ErrorCodeItem] = "invalid_token";
            context.HttpContext.Items[ErrorDescriptionItem] = "token has no claims";
            context.Fail("token has no claims");
            return;
        }

        if (auth.RequiredScope is { } requiredScope && !HasScope(identity.Claims, requiredScope.Trim()))
        {
            context.HttpContext.Items[ErrorCodeItem] = "insufficient_scope";
            context.HttpContext.Items[ErrorDescriptionItem] = "required scope missing";
            context.Fail("required scope missing");
            return;
        }

        if (auth.RequiredRole is { } requiredRole && !HasRole(identity.Claims, requiredRole.Trim()))
        {
            context.HttpContext.Items[ErrorCodeItem] = "invalid_token";
            context.HttpContext.Items[ErrorDescriptionItem] = "required role missing";
            context.Fail("required role missing");
            return;
        }

        var subject = identity.FindFirst("sub")?.Value
            ?? identity.FindFirst("client_id")?.Value
            ?? identity.Name;
        if (!string.IsNullOrEmpty(subject))
        {
            System.Diagnostics.Activity.Current?.SetTag("enduser.id", subject);
        }
    }

    private static async Task ChallengeAsync(JwtBearerChallengeContext context)
    {
        context.HandleResponse();
        var items = context.HttpContext.Items;
        var code = items[ErrorCodeItem] as string;
        var description = items[ErrorDescriptionItem] as string;
        if (code is null)
        {
            var header = context.Request.Headers.Authorization.ToString();
            if (string.IsNullOrEmpty(header))
            {
                description = "bearer token required";
            }
            else if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                code = "invalid_request";
                description = "authorization must use the Bearer scheme";
            }
            else if (context.AuthenticateFailure is not null)
            {
                code = "invalid_token";
                description = "token validation failed";
            }
            else
            {
                code = "invalid_token";
                description = "malformed bearer token";
            }
        }

        var challenge = new StringBuilder("Bearer realm=\"dossier\"");
        if (code is { } errorCode)
        {
            challenge.Append(", error=\"").Append(Escape(errorCode)).Append('"');
        }

        if (description is { } errorDescription)
        {
            challenge.Append(", error_description=\"").Append(Escape(errorDescription)).Append('"');
        }

        context.Response.StatusCode = 401;
        context.Response.Headers["WWW-Authenticate"] = challenge.ToString();
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(Ops.Serialize(ErrorEnvelope.Of(code ?? "unauthorized", description ?? "authentication required"))).ConfigureAwait(false);
    }

    private static string Escape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static bool HasScope(IEnumerable<Claim> claims, string required)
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

    private static bool HasRole(IEnumerable<Claim> claims, string required)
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

    private sealed class IssuerConfigurationValidator(string expectedIssuer) : IConfigurationValidator<OpenIdConnectConfiguration>
    {
        public ConfigurationValidationResult Validate(OpenIdConnectConfiguration configuration)
        {
            if (!string.Equals(configuration.Issuer?.TrimEnd('/'), expectedIssuer, StringComparison.Ordinal))
            {
                return new ConfigurationValidationResult
                {
                    Succeeded = false,
                    ErrorMessage = "OIDC discovery issuer does not match the configured issuer",
                };
            }

            if (!configuration.SigningKeys.Any(key => key is not SymmetricSecurityKey))
            {
                return new ConfigurationValidationResult
                {
                    Succeeded = false,
                    ErrorMessage = "JWKS contained no usable asymmetric signing keys",
                };
            }

            return new ConfigurationValidationResult { Succeeded = true };
        }
    }
}
