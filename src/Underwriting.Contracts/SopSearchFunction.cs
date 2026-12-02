using System.Text.Json;
using System.Text.RegularExpressions;

namespace Underwriting.Contracts;

public static partial class SopSearchFunction
{
    public const string Name = "search_underwriting_sops";
    public const int MaxQueryLength = 80;
    private const string InstructionsResource =
        "Underwriting.Contracts.Prompts.underwriting-sop-instructions.md";
    private const string FunctionToolResource =
        "Underwriting.Contracts.Tools.search_underwriting_sops.json";
    private static readonly JsonElement FunctionDefinition = LoadFunctionDefinition();

    public static string Instructions { get; } = LoadText(InstructionsResource);
    public static JsonElement Definition => FunctionDefinition;

    public static bool IsValidQuery(string? query) =>
        query is not null && QueryPattern().IsMatch(query) &&
        query.Any(char.IsAsciiLetterOrDigit);

    public static bool TryParseArguments(string? json, out string query)
    {
        query = "";
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().Count() != 1 ||
                !root.TryGetProperty("query", out var value) ||
                value.ValueKind != JsonValueKind.String)
                return false;

            var candidate = value.GetString();
            if (!IsValidQuery(candidate))
                return false;

            query = candidate!;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9 ]{2,80}$", RegexOptions.CultureInvariant)]
    private static partial Regex QueryPattern();

    private static string LoadText(string resourceName)
    {
        using var stream = typeof(SopSearchFunction).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded agent resource '{resourceName}' was not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim();
    }

    private static JsonElement LoadFunctionDefinition()
    {
        using var stream = typeof(SopSearchFunction).Assembly.GetManifestResourceStream(FunctionToolResource)
            ?? throw new InvalidOperationException($"Embedded agent resource '{FunctionToolResource}' was not found.");
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.Clone();
    }
}

public sealed record SopCitation(string Title, string Url, string Excerpt, string? ItemId = null);

public sealed record SopSearchOutput(IReadOnlyList<SopCitation> Documents);
