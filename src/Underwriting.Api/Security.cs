using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Underwriting.Contracts;

namespace Underwriting.Api;

public sealed class PocSettings
{
    public string BrowserClientId { get; set; } = "";
    public string[] AllowedUserIds { get; set; } = [];
    public string CertificateThumbprint { get; set; } = "";
    public string CertificateVaultUri { get; set; } = "";
    public string CertificateSecretName { get; set; } = "";
    public string CertificateSecretVersion { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string LibraryDriveId { get; set; } = "";
    public string LibraryUrl { get; set; } = "";

    public bool UsesKeyVaultCertificate => !string.IsNullOrWhiteSpace(CertificateVaultUri);

    public void Validate()
    {
        var hasSecretName = !string.IsNullOrWhiteSpace(CertificateSecretName);
        var hasSecretVersion = !string.IsNullOrWhiteSpace(CertificateSecretVersion);
        var errors = new List<string>();
        var validVaultUri = Uri.TryCreate(CertificateVaultUri, UriKind.Absolute, out var vaultUri) &&
            vaultUri.Scheme == Uri.UriSchemeHttps && vaultUri.IsDefaultPort &&
            vaultUri.Host.EndsWith(".vault.azure.net", StringComparison.OrdinalIgnoreCase) &&
            (vaultUri.AbsolutePath is "" or "/") &&
            string.IsNullOrEmpty(vaultUri.UserInfo) &&
            string.IsNullOrEmpty(vaultUri.Query) &&
            string.IsNullOrEmpty(vaultUri.Fragment);
        var validSecretName = hasSecretName &&
            Regex.IsMatch(CertificateSecretName, "^[A-Za-z0-9-]{1,127}$");
        var validSecretVersion = !hasSecretVersion ||
            Regex.IsMatch(CertificateSecretVersion, "^[A-Za-z0-9-]{1,128}$");
        var validThumbprint = !string.IsNullOrWhiteSpace(CertificateThumbprint) &&
            Regex.IsMatch(CertificateThumbprint, "^[A-Fa-f0-9]{40}$");
        var validLibraryUrl = Uri.TryCreate(LibraryUrl, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            uri.Host.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase) &&
            uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) &&
            string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);

        if (!Guid.TryParse(BrowserClientId, out _))
            errors.Add("Poc.BrowserClientId must be an Entra application GUID.");
        if (AllowedUserIds is null || AllowedUserIds.Length == 0 ||
            AllowedUserIds.Any(id => !Guid.TryParse(id, out _)))
            errors.Add("Poc.AllowedUserIds must contain at least one valid Entra user object GUID.");

        if (UsesKeyVaultCertificate)
        {
            if (!validVaultUri)
                errors.Add("Poc.CertificateVaultUri must be an absolute HTTPS Key Vault URI.");
            if (!validSecretName)
                errors.Add("Poc.CertificateSecretName must be a valid Key Vault secret name.");
            if (!validSecretVersion)
                errors.Add("Poc.CertificateSecretVersion must contain only letters, numbers, or hyphens.");
        }
        else
        {
            if (!validThumbprint)
                errors.Add("Poc.CertificateThumbprint must be a 40-character hexadecimal certificate thumbprint when no Key Vault URI is configured.");
            if (hasSecretName || hasSecretVersion)
                errors.Add("Poc.CertificateVaultUri is required when a Key Vault certificate secret name or version is configured.");
        }

        if (string.IsNullOrWhiteSpace(SiteId))
            errors.Add("Poc.SiteId is required.");
        if (string.IsNullOrWhiteSpace(LibraryDriveId))
            errors.Add("Poc.LibraryDriveId is required.");
        if (!validLibraryUrl)
            errors.Add("Poc.LibraryUrl must be an absolute HTTPS SharePoint URL without credentials, query, or fragment.");

        if (errors.Count > 0)
            throw new InvalidOperationException($"POC settings are invalid: {string.Join(" ", errors)}");
    }
}

public static class TokenPolicy
{
    public static bool IsAllowed(ClaimsPrincipal user, string tenantId, PocSettings settings)
    {
        var scopes = user.FindFirst("scp")?.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var caller = user.FindFirst("azp")?.Value ?? user.FindFirst("appid")?.Value;
        var userId = user.FindFirst("oid")?.Value;
        return user.FindFirst("tid")?.Value == tenantId &&
            caller == settings.BrowserClientId &&
            userId is not null && settings.AllowedUserIds.Contains(userId, StringComparer.OrdinalIgnoreCase) &&
            scopes.Contains("access_as_user", StringComparer.Ordinal);
    }

    public static bool IsHostedToolCaller(ClaimsPrincipal caller, string tenantId) =>
        caller.FindFirst("tid")?.Value == tenantId &&
        !string.IsNullOrWhiteSpace(caller.FindFirst("oid")?.Value) &&
        !string.IsNullOrWhiteSpace(caller.FindFirst("azp")?.Value ?? caller.FindFirst("appid")?.Value) &&
        caller.FindFirst("scp") is null &&
        caller.FindAll("roles").Any(claim => claim.Value == "ToolExecutor.Invoke");
}

public static class SearchQuery
{
    public static bool IsValid(string? query) => SopSearchFunction.IsValidQuery(query);
}

public static class ClaimsChallenge
{
    public static bool IsValid(string? claims)
    {
        if (string.IsNullOrWhiteSpace(claims) || claims.Length > 8192)
            return false;
        try
        {
            using var json = JsonDocument.Parse(claims);
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("access_token", out var accessToken) &&
                accessToken.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
