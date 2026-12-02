using System.Security.Claims;
using Underwriting.Api;

namespace Underwriting.UnitTests;

public class SecurityTests
{
    private static readonly PocSettings Settings = new()
    {
        BrowserClientId = "browser",
        AllowedUserIds = ["user-a", "user-b"]
    };

    [Theory]
    [InlineData("tenant", "browser", "user-a", "access_as_user", true)]
    [InlineData("other-tenant", "browser", "user-a", "access_as_user", false)]
    [InlineData("tenant", "other-browser", "user-a", "access_as_user", false)]
    [InlineData("tenant", "browser", "other-user", "access_as_user", false)]
    [InlineData("tenant", "browser", "user-a", "other_scope", false)]
    public void RequiresTenantClientUserAndScope(string tenant, string browser, string userId, string scope, bool allowed)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tid", tenant), new Claim("azp", browser),
            new Claim("oid", userId), new Claim("scp", scope)
        ], "test"));
        Assert.Equal(allowed, TokenPolicy.IsAllowed(user, "tenant", Settings));
    }

    [Theory]
    [InlineData("income verification", true)]
    [InlineData("a", false)]
    [InlineData("  ", false)]
    [InlineData("income OR path:https://other", false)]
    [InlineData("income \"secret\"", false)]
    public void RejectsQueriesThatCouldControlSearchSyntax(string query, bool valid) =>
        Assert.Equal(valid, SearchQuery.IsValid(query));

    [Fact]
    public void AcceptsOnlyBoundedJsonClaimsRequests()
    {
        Assert.True(ClaimsChallenge.IsValid("{\"access_token\":{\"acrs\":{\"value\":\"c1\"}}}"));
        Assert.False(ClaimsChallenge.IsValid("{}"));
        Assert.False(ClaimsChallenge.IsValid("{\"access_token\":null}"));
        Assert.False(ClaimsChallenge.IsValid(new string('x', 8193)));
    }

    [Fact]
    public void AcceptsKeyVaultCertificateReferenceWithoutReplacingLocalDevelopmentThumbprint()
    {
        var settings = ValidSettings();
        settings.CertificateVaultUri = "https://obo-poc.vault.azure.net/";
        settings.CertificateSecretName = "obo-sop-poc-api";
        settings.Validate();

        Assert.True(settings.UsesKeyVaultCertificate);
    }

    [Theory]
    [InlineData("http://obo-poc.vault.azure.net")]
    [InlineData("https://obo-poc.vault.azure.net/secret")]
    [InlineData("https://example.com")]
    public void RejectsInvalidKeyVaultCertificateEndpoints(string vaultUri)
    {
        var settings = ValidSettings();
        settings.CertificateVaultUri = vaultUri;
        settings.CertificateSecretName = "obo-sop-poc-api";

        Assert.Throws<InvalidOperationException>(settings.Validate);
    }

    [Fact]
    public void ReportsInvalidSettingNamesWithoutEchoingTheirValues()
    {
        var settings = ValidSettings();
        settings.BrowserClientId = "not-a-client-id";
        settings.AllowedUserIds = ["not-a-user-id"];
        settings.CertificateThumbprint = "not-a-thumbprint";

        var error = Assert.Throws<InvalidOperationException>(settings.Validate);

        Assert.Contains("Poc.BrowserClientId", error.Message);
        Assert.Contains("Poc.AllowedUserIds", error.Message);
        Assert.Contains("Poc.CertificateThumbprint", error.Message);
        Assert.DoesNotContain("not-a-client-id", error.Message);
        Assert.DoesNotContain("not-a-user-id", error.Message);
    }

    private static PocSettings ValidSettings() => new()
    {
        BrowserClientId = "11111111-1111-1111-1111-111111111111",
        AllowedUserIds = ["22222222-2222-2222-2222-222222222222"],
        CertificateThumbprint = "0123456789ABCDEF0123456789ABCDEF01234567",
        SiteId = "tenant.sharepoint.com,site,web",
        LibraryDriveId = "approved-drive",
        LibraryUrl = "https://tenant.sharepoint.com/underwriters%20SOP"
    };
}
