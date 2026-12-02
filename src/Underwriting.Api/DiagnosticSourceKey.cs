using System.Security.Cryptography;
using System.Text;

namespace Underwriting.Api;

internal static class DiagnosticSourceKey
{
    public static string Create(string itemId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(itemId)));
}
