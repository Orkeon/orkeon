using System.Collections.Specialized;
using Orkeon.Host.Api;
using Orkeon.Infrastructure.AgentCommunication;

namespace Orkeon.Host.Tests.Api;

/// <summary>Issue #547: the CORS decisions of the host API, without a listener, and the start refusals of the section.</summary>
public sealed class HostApiCorsPolicyTests
{
    private const string Allowed = "https://mobile.example.org";

    private static HostApiCorsPolicy Policy(bool privateNetwork = false, params string[] origins) =>
        new(new HostApiCorsOptions { AllowedOrigins = origins.Length == 0 ? [Allowed] : origins, AllowPrivateNetwork = privateNetwork });

    private static NameValueCollection Headers(params (string Name, string Value)[] headers)
    {
        var collection = new NameValueCollection();
        foreach (var (name, value) in headers)
            collection[name] = value;
        return collection;
    }

    private static HttpSecurityOptions Schemes(params string[] schemes)
    {
        var security = new HttpSecurityOptions();
        foreach (var scheme in schemes)
            security.AllowedAuthSchemes.Add(scheme);
        return security;
    }

    [Theory]
    [Trait("BR", "547")]
    [InlineData("https://mobile.example.org", "https://mobile.example.org")]
    [InlineData("HTTPS://Mobile.Example.ORG", "https://mobile.example.org")]
    [InlineData("https://mobile.example.org:443", "https://mobile.example.org")]
    public void ShouldMatchTheListedOrigin_AndEchoTheListsSerialisation(string header, string expected) =>
        Assert.Equal(expected, Policy().Match(header));

    [Theory]
    [Trait("BR", "547")]
    [InlineData("https://mobile.example.org.evil.test")]
    [InlineData("https://evil.mobile.example.org")]
    [InlineData("https://evilmobile.example.org")]
    [InlineData("https://mobile.example.or")]
    [InlineData("http://mobile.example.org")]
    [InlineData("https://mobile.example.org:8443")]
    [InlineData("https://mobile.example.org/")]
    [InlineData("https://mobile.example.org/path")]
    [InlineData("https://mobile.example.org.")]
    [InlineData("https://user@mobile.example.org")]
    [InlineData("https://mobile.example.org, https://evil.test")]
    [InlineData(" https://mobile.example.org")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData(null)]
    public void ShouldNeverMatchAnotherOrigin_ByPrefixSuffixOrShape(string? header) =>
        Assert.Null(Policy().Match(header));

    [Fact]
    [Trait("BR", "547")]
    public void ShouldMatchAPortOnlyWhenTheListNamesIt()
    {
        var policy = Policy(false, "http://localhost:5173", "http://[::1]:5173");

        Assert.Equal("http://localhost:5173", policy.Match("http://LOCALHOST:5173"));
        Assert.Equal("http://[::1]:5173", policy.Match("http://[::1]:5173"));
        Assert.Null(policy.Match("http://localhost"));
        Assert.Null(policy.Match("http://localhost:51730"));
    }

    [Fact]
    [Trait("BR", "547")]
    public void ShouldDecideNothing_WhenNoOriginIsListed()
    {
        var policy = new HostApiCorsPolicy(new HostApiCorsOptions());
        var preflight = Headers(("Origin", Allowed), ("Access-Control-Request-Method", "POST"));

        Assert.False(policy.Enabled);
        Assert.False(policy.IsPreflight("OPTIONS", preflight));
        Assert.Empty(policy.ResponseHeaders(preflight));
        Assert.Null(policy.Match(Allowed));
    }

    [Fact]
    [Trait("BR", "547")]
    public void ShouldTreatOnlyAnOptionsWithOriginAndRequestMethodAsAPreflight()
    {
        var policy = Policy();

        Assert.True(policy.IsPreflight("OPTIONS", Headers(("Origin", "https://other.test"), ("Access-Control-Request-Method", "GET"))));
        Assert.False(policy.IsPreflight("OPTIONS", Headers(("Origin", Allowed))));
        Assert.False(policy.IsPreflight("OPTIONS", Headers(("Access-Control-Request-Method", "GET"))));
        Assert.False(policy.IsPreflight("GET", Headers(("Origin", Allowed), ("Access-Control-Request-Method", "GET"))));
    }

    [Fact]
    [Trait("BR", "547")]
    public void ShouldAnswerAnAllowedPreflightWithTheFixedLists_AndNoCredentials()
    {
        var headers = Policy().PreflightHeaders(Headers(("Origin", Allowed), ("Access-Control-Request-Method", "POST"),
            ("Access-Control-Request-Private-Network", "true"))).ToDictionary();

        Assert.Equal(Allowed, headers["Access-Control-Allow-Origin"]);
        Assert.Equal("GET, POST", headers["Access-Control-Allow-Methods"]);
        Assert.Equal("Authorization, Content-Type, Last-Event-ID, Accept", headers["Access-Control-Allow-Headers"]);
        Assert.Equal("600", headers["Access-Control-Max-Age"]);
        Assert.Equal("Origin", headers["Vary"]);
        Assert.DoesNotContain("Access-Control-Allow-Credentials", headers.Keys);
        Assert.DoesNotContain("Access-Control-Allow-Private-Network", headers.Keys);
    }

    [Fact]
    [Trait("BR", "547")]
    public void ShouldAllowThePrivateNetwork_OnlyWhenTheSettingIsOnAndTheBrowserAsks()
    {
        var policy = Policy(privateNetwork: true);

        var asked = policy.PreflightHeaders(Headers(("Origin", Allowed), ("Access-Control-Request-Method", "GET"),
            ("Access-Control-Request-Private-Network", "true"))).ToDictionary();
        var notAsked = policy.PreflightHeaders(Headers(("Origin", Allowed), ("Access-Control-Request-Method", "GET"))).ToDictionary();
        var foreign = policy.PreflightHeaders(Headers(("Origin", "https://other.test"), ("Access-Control-Request-Method", "GET"),
            ("Access-Control-Request-Private-Network", "true"))).ToDictionary();

        Assert.Equal("true", asked["Access-Control-Allow-Private-Network"]);
        Assert.DoesNotContain("Access-Control-Allow-Private-Network", notAsked.Keys);
        Assert.Equal("Vary", Assert.Single(foreign.Keys));
    }

    [Fact]
    [Trait("BR", "547")]
    public void ShouldGiveAnAnswerOnlyVary_ForAnotherOrigin_AndNothingWithoutOrigin()
    {
        var policy = Policy();

        var foreign = policy.ResponseHeaders(Headers(("Origin", "https://other.test"))).ToDictionary();
        var allowed = policy.ResponseHeaders(Headers(("Origin", Allowed))).ToDictionary();

        Assert.Equal("Vary", Assert.Single(foreign.Keys));
        Assert.Empty(policy.ResponseHeaders(Headers()));
        Assert.Equal(Allowed, allowed["Access-Control-Allow-Origin"]);
        Assert.Equal("Retry-After", allowed["Access-Control-Expose-Headers"]);
        Assert.Equal("Origin", allowed["Vary"]);
        Assert.DoesNotContain("Access-Control-Allow-Credentials", allowed.Keys);
    }

    [Theory]
    [Trait("BR", "547")]
    [InlineData("*")]
    [InlineData("https://mobile.example.org/")]
    [InlineData("https://mobile.example.org/app")]
    [InlineData("mobile.example.org")]
    [InlineData("ftp://mobile.example.org")]
    [InlineData("https://mobile.example.org?x=1")]
    [InlineData("https://*.example.org")]
    [InlineData("https://mobile.example.org:0")]
    [InlineData("null")]
    [InlineData("")]
    public void ShouldRefuseAnEntryThatIsNotAnOrigin_NamingTheKey(string entry)
    {
        var options = new HostApiCorsOptions { AllowedOrigins = [Allowed, entry] };

        var error = Assert.Throws<HostConfigurationException>(() => options.Validate(Schemes("ApiKey")));

        Assert.Contains("Orkeon:Host:Api:Cors:AllowedOrigins", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("BR", "547")]
    public void ShouldRefuseCors_WithoutAnApiKeyOrBearerScheme()
    {
        var options = new HostApiCorsOptions { AllowedOrigins = [Allowed] };
        var mutualTlsOnly = new HttpSecurityOptions { RequireMutualTls = true };

        var none = Assert.Throws<HostConfigurationException>(() => options.Validate(Schemes()));
        var mtls = Assert.Throws<HostConfigurationException>(() => options.Validate(mutualTlsOnly));

        Assert.Contains("Orkeon:Host:Api:Cors:AllowedOrigins", none.Message, StringComparison.Ordinal);
        Assert.Contains("Orkeon:Host:Api:Cors:AllowedOrigins", mtls.Message, StringComparison.Ordinal);
        options.Validate(Schemes("Bearer"));
        options.Validate(Schemes("ApiKey"));
        new HostApiCorsOptions().Validate(Schemes());
    }
}
