namespace SaaS.CoreEngine.Api.Auth;

/// <summary>Named authorization policies registered in Program.cs.</summary>
public static class AuthorizationPolicies
{
    /// <summary>
    /// Requires the SaaS operator claim (MultiTenancyOptions.OperatorClaimType,
    /// default "saas_operator"). Gates surfaces that cross tenant boundaries,
    /// e.g. the /health/tenants fleet overview.
    /// </summary>
    public const string SaasOperator = "SaasOperator";
}
