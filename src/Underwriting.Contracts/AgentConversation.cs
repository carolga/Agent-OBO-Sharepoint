using System.Text.Json;

namespace Underwriting.Contracts;

public sealed record AgentMessage(string Role, string Content);

public static class AgentConversation
{
    public const int MaxTurns = 8;
    public const int MaxQuestionCharacters = 2000;
    public const int MaxAnswerCharacters = 8000;
    public const int MaxHistoryCharacters = 64000;

    public static List<object> ToInput(IReadOnlyList<AgentMessage> messages)
    {
        if (messages.Count == 0 || messages.Count > MaxTurns * 2 - 1 ||
            messages.Count % 2 != 1)
            throw new ArgumentException("The conversation must end with a user question and contain at most eight turns.");

        var characters = 0;
        var input = new List<object>(messages.Count);
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            var expectedRole = index % 2 == 0 ? "user" : "assistant";
            var limit = expectedRole == "user" ? MaxQuestionCharacters : MaxAnswerCharacters;
            if (message.Role != expectedRole || string.IsNullOrWhiteSpace(message.Content) ||
                message.Content.Length > limit)
                throw new ArgumentException("The conversation contains an invalid role or message length.");
            characters += message.Content.Length;
            input.Add(new { type = "message", role = message.Role, content = message.Content });
        }
        if (characters > MaxHistoryCharacters)
            throw new ArgumentException("The conversation exceeds the supported context size. Start a new session.");
        return input;
    }

    public static IReadOnlyList<AgentMessage> Parse(JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.String)
            return [new AgentMessage("user", input.GetString()!)];
        if (input.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("A text question or conversation message array is required.");

        var messages = new List<AgentMessage>();
        foreach (var item in input.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                type.GetString() != "message" ||
                !item.TryGetProperty("role", out var role) || role.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
                throw new ArgumentException("Only user and assistant text messages are supported.");
            messages.Add(new AgentMessage(role.GetString()!, content.GetString()!));
        }
        _ = ToInput(messages);
        return messages;
    }

    public static string? ReadAnswer(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object)
            return null;
        if (response.TryGetProperty("status", out var status) &&
            (status.ValueKind != JsonValueKind.String || status.GetString() != "completed"))
            return null;
        if (response.TryGetProperty("output_text", out var text) && text.ValueKind == JsonValueKind.String)
            return text.GetString();
        if (!response.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
            return null;
        var parts = new List<string>();
        foreach (var item in output.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                type.GetString() != "message" ||
                !item.TryGetProperty("role", out var role) || role.ValueKind != JsonValueKind.String ||
                role.GetString() != "assistant" ||
                !item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var part in content.EnumerateArray())
                if (part.ValueKind == JsonValueKind.Object &&
                    part.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String &&
                    kind.GetString() == "output_text" &&
                    part.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String)
                    parts.Add(value.GetString()!);
        }
        return parts.Count == 0 ? null : string.Join("\n", parts);
    }
}
