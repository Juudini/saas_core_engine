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
    public sealed record IssueTokenRequest(string TenantKey);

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

        var claims = new[]
        {
            new Claim(claimType, request.TenantKey.Trim().ToLowerInvariant()),
            new Claim(JwtRegisteredClaimNames.Sub, $"dev-user-{request.TenantKey}"),
        };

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
