using System.Text.Json;
using System.Text.Json.Nodes;
using Ami.Dto;
using Ami.Serialization;

namespace Ami.Codex;

internal static class CodexTurnReader {
    private const string Metadata = "x-codex-turn-metadata";

    public static string? Channel(IHeaderDictionary headers) {
        return headers.TryGetValue("X-AMI-Channel", out var values) && values.Count == 1 ? values[0] : null;
    }

    public static CodexTurn? FromResponse(IHeaderDictionary headers) {
        if (!headers.TryGetValue(Metadata, out var values) || values.Count != 1) {
            return null;
        }
        return Parse(ParseText(values[0]));
    }

    public static CodexTurn? FromCall(JsonObject metadata) {
        JsonObject? fields = metadata[Metadata] as JsonObject ?? ParseText(Text(metadata[Metadata]));
        CodexTurn? turn = Parse(fields);
        if (turn is null || turn.ThreadId != Text(metadata["threadId"]) ||
            turn.SessionId != Text(metadata["sessionId"]) ||
            metadata.ContainsKey("sessionId") && turn.SessionId is null ||
            metadata.ContainsKey("turnId") && turn.TurnId != Text(metadata["turnId"])) {
            return null;
        }
        return turn;
    }

    private static JsonObject? ParseText(string? text) {
        try {
            return text is { Length: > 0 and <= 8192 } ? JsonInput.ParseObject(text, default) : null;
        } catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException) {
            return null;
        }
    }

    private static CodexTurn? Parse(JsonObject? fields) {
        if (fields is null || Text(fields["thread_id"]) is not string thread ||
            Text(fields["turn_id"]) is not string turn || Text(fields["model"]) is not string model) {
            return null;
        }
        string? session = Text(fields["session_id"]);
        if (fields.ContainsKey("session_id") && session is null || !ValidId(thread) || !ValidId(turn) ||
            !ValidId(model) || session is not null && !ValidId(session)) {
            return null;
        }
        return new CodexTurn(thread, turn, model, session);
    }

    private static bool ValidId(string id) => id.Length <= 256 && !id.Any(char.IsControl);

    public static string? Text(JsonNode? field) {
        if (field is JsonValue literal && literal.TryGetValue(out string? text) &&
            text is { Length: > 0 and <= 8192 } && !string.IsNullOrWhiteSpace(text)) {
            return text;
        }
        return null;
    }
}
