using System.Text.Json.Nodes;
using Ami.Dto;
using Ami.Services;

namespace Ami.Mappers;

internal static class McpSearchMapper {
    public const string Protocol = "2025-06-18";

    // https://modelcontextprotocol.io/specification/2025-06-18/server/tools
    // Codex подбирает функцию по словам из описания, в том числе по английским запросам модели
    private static readonly object Definition = Describe("Нужна заранее разрешенная строка. " +
        "Передай ее точно, без перевода, дополнений и личных данных. ");
    private static readonly object ManagedDefinition = Describe("Нужно разрешение для этой модели и подтверждение вызова. " +
        "Не включай личные данные. ");

    private static object Describe(string permission) => new {
        name = "web_search",
        description = "Найти одну публичную страницу через Exa. " + permission +
            "Web search for public pages and docs. Returns a source URL and an excerpt.",
        inputSchema = new {
            type = "object",
            properties = new { query = new { type = "string", minLength = 1, maxLength = 300 } },
            required = new[] { "query" },
            additionalProperties = false
        }
    };

    public static async Task<object?> HandleAsync(
        JsonObject request,
        WebSearchService search,
        CancellationToken cancellation,
        string? channel = null) {
        if (Text(request["jsonrpc"]) != "2.0" || Text(request["method"]) is not string method) {
            return Error(null, -32600, "Некорректный запрос MCP.");
        }
        if (!request.ContainsKey("id") && method.StartsWith("notifications/", StringComparison.Ordinal)) {
            return null;
        }
        if (request["id"] is not JsonValue id || !IsValidId(id)) {
            return Error(null, -32600, "Нужен идентификатор запроса MCP.");
        }
        JsonObject? parameters = request["params"] as JsonObject;
        switch (method) {
            case "initialize":
                if (Text(parameters?["protocolVersion"]) is null) {
                    return Error(id, -32602, "Укажите версию протокола MCP.");
                }
                return Success(id, new {
                    protocolVersion = Protocol,
                    capabilities = new { tools = new { listChanged = false } },
                    serverInfo = new { name = "ami-search", version = "0.1.5" }
                });
            case "ping":
                return Success(id, new { });
            case "tools/list":
                object definition = search.Managed ? ManagedDefinition : Definition;
                object[] tools = search.CanList(channel) ? [definition] : [];
                return Success(id, new { tools });
            case "tools/call":
                if (parameters is null || Text(parameters["name"]) != "web_search") {
                    return Error(id, -32602, "Неизвестный инструмент.");
                }
                SearchResult result = await CallAsync(parameters, search, cancellation, channel);
                var content = new { type = "text", text = result.Text };
                return Success(id, new { isError = result.Source is null, content = new[] { content } });
            default:
                return Error(id, -32601, "Метод не поддерживается.");
        }
    }

    private static async Task<SearchResult> CallAsync(
        JsonObject parameters,
        WebSearchService search,
        CancellationToken cancellation,
        string? channel) {
        // в _meta могут присутствовать идентификаторы окна, сеанса и сообщения
        if (parameters.Any(field => field.Key is not ("name" or "arguments" or "_meta")) ||
            parameters["arguments"] is not JsonObject { Count: 1 } arguments ||
            Text(arguments["query"]) is not string query) {
            return SearchResult.Invalid;
        }
        return await search.SearchAsync("mcp", query, SearchSourceMapper.MaxExcerptLength, cancellation,
            parameters["_meta"] as JsonObject, channel);
    }

    private static bool IsValidId(JsonValue id) {
        if (id.TryGetValue(out long _)) {
            return true;
        }
        string? text = Text(id);
        return text is { Length: > 0 and <= 128 } && !text.Any(char.IsControl);
    }

    private static string? Text(JsonNode? value) {
        if (value is JsonValue literal && literal.TryGetValue(out string? text)) {
            return text;
        }
        return null;
    }

    private static object Success(JsonValue id, object result) {
        return new { jsonrpc = "2.0", id, result };
    }

    private static object Error(JsonValue? id, int code, string message) {
        return new { jsonrpc = "2.0", id, error = new { code, message } };
    }
}
