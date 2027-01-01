using System.Text.Json;
using System.Text.Json.Nodes;
using Ami.Dto;
using Ami.Serialization;

namespace Ami.Clients;

internal static class ProviderCatalogReader {
    private const int MaximumPageBytes = 2 * 1024 * 1024;
    private const int MaximumEntries = 10000;

    public static async Task<byte[]> ReadPageAsync(
        HttpContent content,
        int remaining,
        CancellationToken cancellation) {
        int limit = Math.Min(remaining, MaximumPageBytes);
        if (content.Headers.ContentLength > limit ||
            !string.Equals(content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)) {
            throw new InvalidDataException();
        }
        try {
            // ограничиваем и ответы без Content-Length
            // https://github.com/dotnet/runtime/blob/e90aefe1c96f1632dd6892fb72fc179ef60d64a6/src/libraries/System.Net.Http/src/System/Net/Http/HttpContent.cs#L467-L510
            await content.LoadIntoBufferAsync(limit, cancellation);
            return await content.ReadAsByteArrayAsync(cancellation);
        } catch (Exception error) when (error is HttpRequestException or IOException) {
            cancellation.ThrowIfCancellationRequested();
            throw new InvalidDataException();
        }
    }

    public static string? AppendPage(
        byte[] body,
        List<ProviderModel> entries,
        string key,
        CancellationToken cancellation) {
        try {
            cancellation.ThrowIfCancellationRequested();
            JsonObject page = JsonInput.ParseObject(body, cancellation);
            if (page["data"] is not JsonArray data || data.Count > MaximumEntries - entries.Count) {
                throw new InvalidDataException();
            }

            foreach (JsonNode? node in data) {
                cancellation.ThrowIfCancellationRequested();
                if (node is not JsonObject item) {
                    throw new InvalidDataException();
                }
                entries.Add(ReadModel(item, key));
            }

            if (!page.TryGetPropertyValue("has_more", out JsonNode? value)) {
                return null;
            }
            if (value is not JsonValue flag || !flag.TryGetValue(out bool hasMore)) {
                throw new InvalidDataException();
            }
            return hasMore ? ReadText(page["next_cursor"], 2048, key) : null;
        } catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException or FormatException) {
            // не переносим фрагменты ответа и путь JSON в диагностику
            throw new InvalidDataException();
        }
    }

    private static ProviderModel ReadModel(JsonObject item, string key) {
        string id = ReadText(item["id"], 256, key);
        string display = item["display_name"] is JsonNode name ? ReadText(name, 256, key) : id;
        int? context = item["context_window"]?.GetValue<int>();
        if (context <= 0) {
            throw new InvalidDataException();
        }
        bool? tools = item["supports_tools"]?.GetValue<bool>();
        bool? available = item["available"]?.GetValue<bool>();
        if (available is null && item.ContainsKey("available")) {
            throw new InvalidDataException();
        }
        IReadOnlyList<string>? efforts = ReadEfforts(item["efforts"]);

        // отсутствие сведений отличаем от явно несовместимого набора уровней
        string? reason = null;
        if (available == false) {
            reason = "access_denied";
        } else if (efforts is null && item["efforts"] is JsonArray) {
            reason = "unsupported_effort";
        } else if (efforts is null || tools is null) {
            reason = "capabilities_unknown";
        }

        return new ProviderModel(
            id,
            display,
            efforts ?? ["none"],
            context,
            CacheConvention.IncludedInInputAndTotal,
            tools ?? false,
            reason,
            CapabilitiesOmitted: !item.ContainsKey("efforts") && !item.ContainsKey("supports_tools"),
            ToolsOmitted: !item.ContainsKey("supports_tools"));
    }

    private static IReadOnlyList<string>? ReadEfforts(JsonNode? node) {
        if (node is null) {
            return null;
        }
        if (node is not JsonArray values || values.Count > 32) {
            throw new InvalidDataException();
        }
        if (values.Count == 0) {
            return ["none"];
        }

        var efforts = new List<string>();
        foreach (JsonNode? value in values) {
            string effort = value?.GetValue<string>() ?? throw new InvalidDataException();
            if (effort is "none" or "minimal" or "low" or "medium" or "high" or "xhigh") {
                if (!efforts.Contains(effort)) {
                    efforts.Add(effort);
                }
            }
        }
        return efforts.Count == 0 ? null : efforts;
    }

    private static string ReadText(JsonNode? field, int limit, string key) {
        string? text = field?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(text) || text.Length > limit || text.Any(char.IsControl) ||
            text.Contains(key, StringComparison.Ordinal)) {
            throw new InvalidDataException();
        }
        return text;
    }
}
