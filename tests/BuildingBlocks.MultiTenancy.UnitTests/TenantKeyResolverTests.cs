using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace BuildingBlocks.MultiTenancy.UnitTests;

/// <summary>
/// The resolvers decide which tenant a request is for, before any credential
/// check runs, so their edge cases are security-relevant: a repeated header, a
/// header disagreeing with the subdomain, or an unexpected host shape must fail
/// closed rather than resolve to something plausible.
/// </summary>
public sealed class TenantKeyResolverTests
{
    private static MultiTenancyOptions SubdomainOptions() => new()
    {
        EnableSubdomainResolution = true,
        BaseDomain = "saas.com",
    };

    private static HttpContext Request(string? host = null, params string[] tenantHeaderValues)
    {
        var context = new DefaultHttpContext();
        if (host is not null)
        {
            context.Request.Host = new HostString(host);
        }

        if (tenantHeaderValues.Length > 0)
        {
            context.Request.Headers["X-Tenant-Id"] = tenantHeaderValues;
        }

        return context;
    }

    [Fact]
    public void Header_Resolver_Reads_A_Single_Value()
    {
        var sut = new HeaderTenantKeyResolver(Options.Create(new MultiTenancyOptions()));

        sut.TryResolve(Request(host: null, "acme"), out var key).Should().BeTrue();
        key.Should().Be("acme");
    }

    [Fact]
    public void Header_Resolver_Refuses_A_Repeated_Header()
    {
        // StringValues.ToString() joins with commas, so this used to resolve to
        // the key "acme,globex" - header smuggling surfacing as a confusing
        // validation error rather than a clean rejection.
        var sut = new HeaderTenantKeyResolver(Options.Create(new MultiTenancyOptions()));

        sut.TryResolve(Request(host: null, "acme", "globex"), out var key).Should().BeFalse();
        key.Should().BeEmpty();
    }

    [Theory]
    [InlineData("acme.saas.com", true, "acme")]
    [InlineData("saas.com", false, "")]
    [InlineData(".saas.com", false, "")]
    [InlineData("acme.other.com", false, "")]
    public void Subdomain_Resolver_Only_Matches_Below_The_Base_Domain(string host, bool expected, string expectedKey)
    {
        var sut = new SubdomainTenantKeyResolver(Options.Create(SubdomainOptions()));

        sut.TryResolve(Request(host), out var key).Should().Be(expected);
        key.Should().Be(expectedKey);
    }

    [Fact]
    public void Subdomain_Resolver_Is_Inert_Unless_Explicitly_Enabled()
    {
        var sut = new SubdomainTenantKeyResolver(Options.Create(new MultiTenancyOptions()));

        sut.TryResolve(Request("acme.saas.com"), out _).Should().BeFalse();
    }

    [Fact]
    public void Composite_Falls_Through_To_The_Subdomain_When_No_Header_Is_Present()
    {
        var options = Options.Create(SubdomainOptions());
        var sut = new CompositeTenantKeyResolver([
            new HeaderTenantKeyResolver(options),
            new SubdomainTenantKeyResolver(options),
        ]);

        sut.TryResolve(Request("acme.saas.com"), out var key).Should().BeTrue();
        key.Should().Be("acme");
    }

    [Fact]
    public void Composite_Prefers_The_Header_When_Sources_Disagree()
    {
        // First-wins by default. Rejecting outright would break an API served at
        // a fixed hostname that also has subdomain resolution on, where every
        // header-based request looks like a disagreement. Safe because the
        // header grants nothing on its own - the JWT claim must still match.
        var options = Options.Create(SubdomainOptions());
        var sut = new CompositeTenantKeyResolver([
            new HeaderTenantKeyResolver(options),
            new SubdomainTenantKeyResolver(options),
        ], options);

        sut.TryResolve(Request("globex.saas.com", "acme"), out var key).Should().BeTrue();
        key.Should().Be("acme");
    }

    [Fact]
    public void Composite_Refuses_Disagreeing_Sources_When_Strictness_Is_Enabled()
    {
        var strict = SubdomainOptions();
        strict.RejectAmbiguousTenantSources = true;
        var options = Options.Create(strict);
        var sut = new CompositeTenantKeyResolver([
            new HeaderTenantKeyResolver(options),
            new SubdomainTenantKeyResolver(options),
        ], options);

        sut.TryResolve(Request("globex.saas.com", "acme"), out var key).Should().BeFalse();
        key.Should().BeEmpty();
    }

    [Fact]
    public void Composite_Accepts_Agreeing_Sources_Regardless_Of_Case()
    {
        var options = Options.Create(SubdomainOptions());
        var sut = new CompositeTenantKeyResolver([
            new HeaderTenantKeyResolver(options),
            new SubdomainTenantKeyResolver(options),
        ]);

        sut.TryResolve(Request("acme.saas.com", "ACME"), out var key).Should().BeTrue();
        key.Should().Be("ACME");
    }
}
