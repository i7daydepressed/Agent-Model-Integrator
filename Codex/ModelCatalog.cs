using System.Text.Json;
using System.Text.Json.Serialization;
using Ami.Configuration;

namespace Ami.Codex;

internal static class ModelCatalog {
    public static byte[] Build(IReadOnlyList<RouteSettings> routes, int? compactAt) {
        var models = new List<object>();
        var identifiers = new List<object>();
        foreach (RouteSettings route in routes) {
            string instructions = $"You are {route.DisplayName}, a coding assistant in Codex. " +
                                  "Use tools only on the requested project. For a tool that is " +
                                  "not loaded, use tool_search with a short query first.";

            // поиск позволяет добавить описание только после выбора инструмента
            models.Add(new {
                slug = route.Alias,
                display_name = route.DisplayName,
                description = $"Cloud.ru · {route.DisplayName} · Базовый",
                base_instructions = instructions,
                visibility = "list",
                supported_in_api = true,
                priority = models.Count,
                context_window = 1000000,
                max_context_window = 1000000,
                effective_context_window_percent = 95,
                auto_compact_token_limit = compactAt,
                supports_search_tool = true,
                input_modalities = new[] { "text" },
                default_reasoning_level = "none",
                supported_reasoning_levels = new[] { new { effort = "none", description = "Базовый" } },
                support_verbosity = false,
                shell_type = "shell_command",
                experimental_supported_tools = Array.Empty<string>(),
                truncation_policy = new { mode = "tokens", limit = 10000 }
            });
            identifiers.Add(new { id = route.Alias, @object = "model", owned_by = "cloudru" });
        }
        // без поля auto_compact_token_limit клиент применяет правила выбранной модели
        var options = new JsonSerializerOptions {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        return JsonSerializer.SerializeToUtf8Bytes(new { models, @object = "list", data = identifiers }, options);
    }
}
