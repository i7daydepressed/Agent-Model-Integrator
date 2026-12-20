using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Ami.Dto;

namespace Ami.Mappers;

internal static class NativeSearchMapper {
    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal) {
        "id", "model", "commands", "input", "settings", "max_output_tokens"
    };

    public static string? ReadQuery(
        JsonObject body,
        IReadOnlySet<string> models,
        out int excerptLimit) {
        excerptLimit = SearchSourceMapper.MaxExcerptLength;
        // индексированный поиск Codex не разрешает живое обращение к внешнему сервису
        if (body.Any(field => !Fields.Contains(field.Key)) ||
            body["model"] is not JsonValue model || !model.TryGetValue(out string? alias) ||
            !models.Contains(alias) || body["settings"] is not JsonObject { Count: 2 } settings ||
            settings["external_web_access"]?.GetValueKind() != System.Text.Json.JsonValueKind.True ||
            settings["allowed_callers"] is not JsonArray { Count: 1 } callers ||
            callers[0] is not JsonValue caller || !caller.TryGetValue(out string? name) || name != "direct") {
            return null;
        }

        // история в input остается в AMI. Не ищем строку в тексте чата и не отбрасываем фильтры молча
        if (body["commands"] is not JsonObject commands ||
            commands.Any(field => field.Key is not ("search_query" or "response_length")) ||
            commands["search_query"] is not JsonArray { Count: 1 } queries ||
            queries[0] is not JsonObject { Count: 1 } entry ||
            entry["q"] is not JsonValue query || !query.TryGetValue(out string? text)) {
            return null;
        }
        // меняем только размер отрывка в ответе AMI. Строка для проверки допуска остается прежней
        if (commands.TryGetPropertyValue("response_length", out JsonNode? length)) {
            if (length is not JsonValue value || !value.TryGetValue(out string? level)) {
                return null;
            }
            switch (level) {
                case "short":
                    excerptLimit = 1_000;
                    break;
                case "medium":
                    excerptLimit = 2_000;
                    break;
                case "long":
                    excerptLimit = SearchSourceMapper.MaxExcerptLength;
                    break;
                default:
                    return null;
            }
        }
        return text;
    }

    public static object Format(SearchResult result) {
        if (result.Source is not SearchSource source) {
            return new { output = result.Text, results = Array.Empty<object>() };
        }
        // Codex передает модели output, а список источников читает отдельно
        string reference = $"turn{RandomNumberGenerator.GetInt32(1, int.MaxValue)}search0";
        var item = new { type = "text_result", ref_id = reference, url = source.Url, title = source.Title };
        return new { output = result.Text, results = new[] { item } };
    }
}
