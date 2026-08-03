using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using BuildingBlocks.MultiTenancy;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace SaaS.CoreEngine.Api.Auth;

/// <summary>
/// Issues development-only JWTs carrying a tenant_id claim, so the resolution
/// middleware's header/claim cross-check can be exercised without standing up a
/// real IdP. Gated to Development via MapDevTokenEndpoint's IHostEnvironment
/// check in Program.cs - this must never be reachable in Production. See SDD section 8 (risks)
/// </summary>
public static class DevTokenEndpoint
{
    /// <param name="TenantKey">Tenant the token's tenant_id claim asserts membership of.</param>
    /// <param name="Operator">
    /// When true, also adds the SaaS operator claim so operator-gated surfaces
    /// (e.g. /health/tenants) can be exercised locally.
    /// </param>
    public sealed record IssueTokenRequest(string TenantKey, bool Operator = false);

    public static IResult Issue(
        [FromBody] IssueTokenRequest request,
        IOptions<JwtOptions> jwtOptions,
        IOptions<MultiTenancyOptions> multiTenancyOptions)
    {
        if (string.IsNullOrWhiteSpace(request.TenantKey))
        {
            return Results.BadRequest(new { error = "tenantKey is required." });
        }

        var jwt = jwtOptions.Value;
        var claimType = multiTenancyOptions.Value.TenantClaimType;

        var claims = new List<Claim>
        {
            new(claimType, request.TenantKey.Trim().ToLowerInvariant()),
            new(JwtRegisteredClaimNames.Sub, $"dev-user-{request.TenantKey}"),
        };

        if (request.Operator)
        {
            claims.Add(new Claim(multiTenancyOptions.Value.OperatorClaimType, "true"));
        }

        var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.SigningKey));
        var credentials = new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: jwt.Issuer,
            audience: jwt.Audience,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(jwt.ExpirationMinutes),
            signingCredentials: credentials);

        var tokenString = new JwtSecurityTokenHandler().WriteToken(token);
        return Results.Ok(new { accessToken = tokenString, expiresInMinutes = jwt.ExpirationMinutes });
    }
}
