using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using RetailMedia.Insights.Domain.Common;

namespace RetailMedia.Insights.Api.Auth;

/// <summary>Bound from the <c>Auth</c> configuration section.</summary>
public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    /// <summary>
    /// OIDC authority (e.g. the Cognito user pool URL). When set, signing keys come from its JWKS endpoint.
    /// Production setting.
    /// </summary>
    public string? Authority { get; set; }

    public string Audience { get; set; } = "insights-api";

    /// <summary>Issuer for locally signed development tokens.</summary>
    public string Issuer { get; set; } = "retail-media-dev";

    /// <summary>Symmetric key for development tokens only (at least 32 bytes). Never set in production.</summary>
    public string? DevSigningKey { get; set; }

    /// <summary>Expose <c>POST /dev/token</c> (Development environment only).</summary>
    public bool EnableDevTokenEndpoint { get; set; }
}

/// <summary>
/// Authentication and authorisation for the Insights API.
/// </summary>
/// <remarks>
/// <para>Defence in depth: Amazon API Gateway already validates the JWT and applies per-tenant usage
/// plans, and the service validates it <b>again</b> - a request that bypasses the gateway (or a
/// misconfigured route) still cannot read data.</para>
/// <para>The tenant comes from the <c>tenant_id</c> claim. The <c>insights:read</c> scope is required.</para>
/// </remarks>
public static class AuthSetup
{
    public const string ReaderPolicy = "insights-reader";
    public const string TenantClaim = "tenant_id";
    public const string ReadScope = "insights:read";

    public static IServiceCollection AddInsightsAuth(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();
        services.AddSingleton(options);

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(jwt =>
        {
            jwt.MapInboundClaims = false; // keep "tenant_id" and "scope" as-is
            if (!string.IsNullOrEmpty(options.Authority))
            {
                jwt.Authority = options.Authority;
                jwt.Audience = options.Audience;
            }
            else
            {
                jwt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = options.Issuer,
                    ValidAudience = options.Audience,
                    IssuerSigningKey = DevKey(options),
                    ClockSkew = TimeSpan.FromSeconds(30),
                };
            }
        });

        services.AddAuthorizationBuilder().AddPolicy(ReaderPolicy, policy => policy
            .RequireAuthenticatedUser()
            .RequireAssertion(ctx =>
                ctx.User.FindFirstValue(TenantClaim) is { } tenant && IsValidTenant(tenant) &&
                (ctx.User.FindFirstValue("scope") ?? "").Split(' ').Contains(ReadScope)));

        return services;
    }

    /// <summary>The caller's tenant. Only valid after the <see cref="ReaderPolicy"/> has passed.</summary>
    public static TenantId TenantId(this ClaimsPrincipal user) =>
        new(user.FindFirstValue(TenantClaim) ?? throw new InvalidOperationException("No tenant claim."));

    /// <summary>
    /// Development only: issues a token for any demo tenant so the API can be tried without an identity provider.
    /// </summary>
    public static IEndpointRouteBuilder MapDevTokenEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost("/dev/token", (DevTokenRequest request, AuthOptions options) =>
        {
            if (!IsValidTenant(request.TenantId))
            {
                return Results.BadRequest("tenantId must be a slug, e.g. 'acme'.");
            }

            var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = options.Issuer,
                Audience = options.Audience,
                Expires = DateTime.UtcNow.AddHours(1),
                Claims = new Dictionary<string, object>
                {
                    ["sub"] = $"dev-client-{request.TenantId}",
                    [TenantClaim] = request.TenantId,
                    ["scope"] = ReadScope,
                },
                SigningCredentials = new SigningCredentials(DevKey(options), SecurityAlgorithms.HmacSha256),
            });
            return Results.Ok(new { access_token = token, token_type = "Bearer", expires_in = 3600 });
        })
        .AllowAnonymous()
        .WithSummary("Development only: issue a token for a demo tenant.");

        return app;
    }

    private static SymmetricSecurityKey DevKey(AuthOptions options) =>
        new(Encoding.UTF8.GetBytes(options.DevSigningKey is { Length: >= 32 } key
            ? key
            : throw new InvalidOperationException("Set Auth:Authority (production) or Auth:DevSigningKey of 32+ characters (development).")));

    private static bool IsValidTenant(string value)
    {
        try
        {
            _ = new TenantId(value);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>Body of <c>POST /dev/token</c>.</summary>
/// <param name="TenantId">Demo tenant, e.g. <c>acme</c> or <c>globex</c>.</param>
public sealed record DevTokenRequest(string TenantId);
