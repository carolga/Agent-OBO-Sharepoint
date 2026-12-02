using System.Text.Json;
using System.Text.Json.Nodes;

namespace Underwriting.Contracts;

public sealed record ModelCallUsage(
    string? Model, long? InputTokens, long? CachedInputTokens, long? OutputTokens, bool StandardTier);

public static class ModelUsage
{
    private const string MetadataKey = "obo_model_usage_v1";
    private const int MaxRounds = 4;

    public static ModelCallUsage ReadResponse(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object)
            return new ModelCallUsage(null, null, null, null, false);
        var model = ReadModel(response);
        var standardTier = !response.TryGetProperty("service_tier", out var tier) ||
            tier.ValueKind is JsonValueKind.Null ||
            tier.ValueKind == JsonValueKind.String && tier.GetString() is "default" or "standard";
        if (!response.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            return new ModelCallUsage(model, null, null, null, standardTier);

        var input = ReadCount(usage, "input_tokens");
        var output = ReadCount(usage, "output_tokens");
        var cached = usage.TryGetProperty("input_tokens_details", out var details) &&
            details.ValueKind == JsonValueKind.Object ? ReadCount(details, "cached_tokens") : null;
        return new ModelCallUsage(model, input, cached, output, standardTier);
    }

    public static JsonElement AttachToHostedResponse(JsonElement response, IReadOnlyList<ModelCallUsage> calls)
    {
        if (calls.Count is < 1 or > MaxRounds)
            throw new ArgumentException("The hosted model usage has an invalid number of rounds.", nameof(calls));

        var root = JsonNode.Parse(response.GetRawText())?.AsObject()
            ?? throw new JsonException("The hosted response must be an object.");
        if (root["metadata"] is not JsonObject)
            root["metadata"] = new JsonObject();
        var metadata = root["metadata"]!.AsObject();
        var compact = calls.Select(call => new object?[]
        {
            call.Model, call.InputTokens, call.CachedInputTokens, call.OutputTokens, call.StandardTier
        });
        var value = JsonSerializer.Serialize(compact);
        if (value.Length > 512)
            throw new JsonException("The hosted model usage exceeds the metadata limit.");
        metadata[MetadataKey] = value;
        return JsonSerializer.SerializeToElement(root);
    }

    public static IReadOnlyList<ModelCallUsage>? ReadHostedResponse(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object ||
            !response.TryGetProperty("metadata", out var metadata) ||
            metadata.ValueKind != JsonValueKind.Object ||
            !metadata.TryGetProperty(MetadataKey, out var value) ||
            value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { Length: > 0 and <= 512 } encoded)
            return null;

        try
        {
            using var document = JsonDocument.Parse(encoded);
            if (document.RootElement.ValueKind != JsonValueKind.Array ||
                document.RootElement.GetArrayLength() is < 1 or > MaxRounds)
                return null;
            var calls = new List<ModelCallUsage>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 5 ||
                    !TryReadModel(item[0], out var model) ||
                    !TryReadCount(item[1], out var input) ||
                    !TryReadCount(item[2], out var cached) ||
                    !TryReadCount(item[3], out var output) ||
                    item[4].ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return null;
                calls.Add(new ModelCallUsage(model, input, cached, output, item[4].GetBoolean()));
            }
            return calls;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadModel(JsonElement response) =>
        response.TryGetProperty("model", out var model) && TryReadModel(model, out var result) ? result : null;

    private static bool TryReadModel(JsonElement value, out string? model)
    {
        model = null;
        if (value.ValueKind == JsonValueKind.Null)
            return true;
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 64 } text ||
            !text.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':' or '/'))
            return false;
        model = text;
        return true;
    }

    private static long? ReadCount(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && TryReadCount(value, out var count) ? count : null;

    private static bool TryReadCount(JsonElement value, out long? count)
    {
        count = null;
        if (value.ValueKind == JsonValueKind.Null)
            return true;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number) ||
            number is < 0 or > int.MaxValue)
            return false;
        count = number;
        return true;
    }
}
