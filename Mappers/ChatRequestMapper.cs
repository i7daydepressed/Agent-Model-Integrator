using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ami.Dto;
using Ami.Exceptions;
using Ami.Serialization;

namespace Ami.Mappers;

internal sealed class ChatRequestMapper(
    ChatAdapterOptions options,
    CancellationToken cancellation) {
    private const int MaximumToolsBytes = 256 * 1024;
    private readonly ChatProtocol protocol = options.Protocol ?? ChatProtocol.Default;
    private const string SearchName = "tool_search";

    private static readonly HashSet<string> AdapterFields = new(StringComparer.Ordinal) {
        "api_key", "api_base", "api_version", "base_url", "headers", "extra_headers", "extra_body",
        "litellm_params", "mock_response", "custom_llm_provider", "fallbacks", "model_list",
        "router_settings", "proxy_server_request"
    };

    private static readonly HashSet<string> RequestFields = new(StringComparer.Ordinal) {
        "model", "input", "instructions", "stream", "tools", "tool_choice", "parallel_tool_calls",
        "reasoning", "reasoning_effort", "include", "store", "text", "verbosity", "max_output_tokens",
        "previous_response_id", "prompt_cache_key", "metadata", "client_metadata", "service_tier"
    };

    private readonly Dictionary<string, ToolName> names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ToolName> historicalNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> definitions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> expectedResults = new(StringComparer.Ordinal);
    // следующий ход вернет и цитаты, и вызовы в одной истории
    private readonly HashSet<string> reservedIds = new(StringComparer.Ordinal);
    private readonly JsonArray messages = new();
    private readonly LimitedToolBuffer toolBuffer = new(MaximumToolsBytes);
    private int toolsBytes = 2;
    private JsonArray? activeCalls;
    private bool receivingResults;
    private bool awaitingUserAfterQuote;
    private bool webSearchUnavailable;

    public static PreparedChatRequest Prepare(
        JsonObject request,
        ChatAdapterOptions options,
        CancellationToken cancellation) {
        try {
            var translation = new ChatRequestMapper(options, cancellation);
            return translation.Translate(request);
        } catch (Exception exception) when (
            exception is InvalidOperationException or JsonException
            or ArgumentException or FormatException or OverflowException) {
            throw new RequestValidationException("invalid_request");
        }
    }

    private PreparedChatRequest Translate(JsonObject input) {
        cancellation.ThrowIfCancellationRequested();
        foreach ((string field, _) in input) {
            if (AdapterFields.Contains(field)) {
                throw new RequestValidationException("adapter_override");
            }
            if (!RequestFields.Contains(field)) {
                throw InvalidRequest();
            }
        }
        if (ReadString(input, "model") != options.Alias) {
            throw new RequestValidationException("unsupported_model");
        }

        bool streaming = input["stream"]?.GetValue<bool>() ?? false;
        bool allowParallelCalls = input["parallel_tool_calls"]?.GetValue<bool>() ?? true;
        ValidateClientOptions(input);
        // Codex автоматически предлагает функции даже в обычной текстовой беседе
        if (options.TextOnly) {
            if (input["tools"] is not (null or JsonArray) || input["tool_choice"] is JsonObject ||
                input["tool_choice"]?.GetValue<string>() is not (null or "auto" or "none")) {
                throw new RequestValidationException("unsupported_capability");
            }
        } else if (!options.SupportsTools && input["tools"] is JsonArray { Count: > 0 }) {
            throw new RequestValidationException("unsupported_capability");
        } else if (input["tools"] is JsonNode tools) {
            AddTools(tools.AsArray(), offeredByClient: true);
        }
        if (input["instructions"] is JsonNode instructions) {
            AppendMessage("system", instructions.GetValue<string>());
        }
        if (input["input"] is JsonValue text) {
            AppendMessage("user", text.GetValue<string>());
        } else {
            foreach (JsonNode? entry in ReadArray(input, "input")) {
                cancellation.ThrowIfCancellationRequested();
                AddEntry(entry?.AsObject() ?? throw InvalidRequest());
            }
        }
        if (messages.Count == 0 || expectedResults.Count != 0) {
            throw InvalidRequest();
        }

        // история может восстановить функции даже при пустом списке tools
        if ((!options.SupportsTools || options.TextOnly) && (historicalNames.Count != 0 || definitions.Count != 0)) {
            throw new RequestValidationException("unsupported_capability");
        }

        // клиент может прислать только сводку, в которой уже нет исходного события
        messages.Insert(0, new JsonObject {
            ["role"] = "system",
            ["content"] = ExternalMessageMapper.SafetyPrompt
        });

        var chat = new JsonObject {
            ["model"] = options.ProviderModel,
            ["messages"] = messages,
            ["stream"] = true,
            ["stream_options"] = new JsonObject { ["include_usage"] = true }
        };
        if (options.Effort != "none") {
            chat["reasoning_effort"] = options.Effort;
        }
        if (input["max_output_tokens"] is JsonNode maximum) {
            int maxTokens = maximum.GetValue<int>();
            if (maxTokens <= 0) {
                throw InvalidRequest();
            }
            chat["max_tokens"] = maxTokens;
        }

        (string choice, string? selectedTool) = options.TextOnly ? ("none", null) : ReadToolChoice(input["tool_choice"]);
        if (awaitingUserAfterQuote) {
            if (choice == "required") {
                throw InvalidRequest();
            }
            // 708b может отклонить две завершающие реплики assistant подряд
            // добавляем только фиксированную границу, текст цитаты остается в предыдущем сообщении
            AppendMessage("user", ExternalMessageMapper.ReplyPrompt);
            choice = "none";
        }
        if (definitions.Count != 0) {
            var functions = new JsonArray(definitions.Values.ToArray());
            chat["tools"] = functions;
            if (!allowParallelCalls && protocol.SendParallelRestriction) {
                chat["parallel_tool_calls"] = false;
            }
            chat["tool_choice"] = selectedTool is null
                ? JsonValue.Create(choice)
                : new JsonObject {
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = selectedTool }
                };
        }
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(chat, ChatJson.Options);
        if (payload.Length > protocol.MaximumBodyBytes) {
            throw new RequestValidationException("request_too_large");
        }

        cancellation.ThrowIfCancellationRequested();
        return new PreparedChatRequest(payload, streaming, options.Alias, names, reservedIds, choice, selectedTool,
            allowParallelCalls, options.CacheConvention, webSearchUnavailable,
            protocol.CheckResponseIdentity ? options.ProviderModel : null);
    }

    private static void ValidateClientOptions(JsonObject input) {
        if (input["previous_response_id"] is not null || input["store"]?.GetValue<bool>() == true) {
            throw InvalidRequest();
        }
        // codex может прислать настройки представления даже для текстового маршрута
        if (input["include"] is JsonNode include) {
            foreach (JsonNode? entry in include.AsArray()) {
                if (entry?.GetValue<string>() != "reasoning.encrypted_content") {
                    throw InvalidRequest();
                }
            }
        }
        _ = OptionalString(input, "prompt_cache_key");
        if (OptionalString(input, "service_tier") is string tier && tier is not ("auto" or "default")) {
            throw InvalidRequest();
        }
        // служебные сведения Codex остаются в локальном запросе
        if (input["client_metadata"] is JsonNode clientMetadata) {
            _ = clientMetadata.AsObject();
        }
        if (input["metadata"] is JsonNode metadata) {
            foreach ((string _, JsonNode? value) in metadata.AsObject()) {
                _ = value?.GetValue<string>();
            }
        }
        if (input["reasoning"] is JsonNode reasoning) {
            foreach ((string key, JsonNode? value) in reasoning.AsObject()) {
                string? setting = value?.GetValue<string>();
                if (key is not ("effort" or "summary") ||
                    (key == "summary" && setting is not (null or "auto" or "none" or "detailed" or "concise"))) {
                    throw InvalidRequest();
                }
            }
        }
        if (input["reasoning_effort"] is JsonNode effort) {
            _ = effort.GetValue<string>();
        }
        if (input["verbosity"] is JsonNode verbosity) {
            _ = verbosity.GetValue<string>();
        }
        if (input["text"] is JsonNode text) {
            foreach ((string key, JsonNode? value) in text.AsObject()) {
                if (key == "verbosity") {
                    _ = value?.GetValue<string>();
                } else if (key != "format" || value is not JsonObject format
                      || format.Count != 1 || ReadString(format, "type") != "text") {
                    throw InvalidRequest();
                }
            }
        }
    }

    private (string Choice, string? SelectedTool) ReadToolChoice(JsonNode? value) {
        if (value is JsonObject selected) {
            string kind = ReadString(selected, "type");
            if (kind == "web_search") {
                throw new RequestValidationException("web_search_unavailable");
            }
            if (kind != "function") {
                throw InvalidRequest();
            }
            var original = new ToolName(OptionalString(selected, "namespace"), ReadNonemptyString(selected, "name"));
            ValidateName(original);
            string wireName = original.WireName;
            if (!names.TryGetValue(wireName, out ToolName? defined) || defined != original) {
                throw InvalidRequest();
            }
            return ("required", wireName);
        }

        string choice = value?.GetValue<string>() ?? "auto";
        if (webSearchUnavailable && choice == "required") {
            throw new RequestValidationException("web_search_unavailable");
        }
        if (choice is not ("auto" or "none" or "required") || (choice == "required" && definitions.Count == 0)) {
            throw InvalidRequest();
        }
        // 708b отклоняет автоматический выбор после текста ассистента
        if (choice == "auto" && definitions.Count != 0 && ReadString(messages[^1]!, "role") == "assistant") {
            choice = "none";
        }
        return (choice, null);
    }

    private void AddEntry(JsonObject item) {
        string kind = OptionalString(item, "type") ?? "message";
        switch (kind) {
            case "message" when expectedResults.Count == 0:
                string role = ReadString(item, "role");
                if (role is not ("system" or "user" or "developer" or "assistant")) {
                    throw InvalidRequest();
                }
                string content = ReadText(item["content"]);
                // служебная реплика после цитаты не возвращает право на вызов инструментов
                if (role == "user" && !string.IsNullOrWhiteSpace(content)) {
                    awaitingUserAfterQuote = false;
                }
                AppendMessage(role == "developer" ? "system" : role, content);
                break;
            case "function_call":
            case "tool_search_call":
                AddCall(item, kind == "tool_search_call");
                break;
            case "function_call_output" when !item.ContainsKey("call_id") && expectedResults.Count == 0:
                (string id, string quote) = ExternalMessageMapper.Read(item);
                if (!reservedIds.Add(id)) {
                    throw InvalidRequest();
                }
                AppendMessage("assistant", quote);
                awaitingUserAfterQuote = true;
                break;
            case "function_call_output":
            case "tool_search_output":
                AddResult(item, kind);
                break;
            default:
                throw InvalidRequest();
        }
    }

    private static string ReadText(JsonNode? value) {
        if (value is JsonValue literal) {
            return literal.GetValue<string>();
        }

        var textParts = new List<string>();
        JsonArray parts = value?.AsArray() ?? throw InvalidRequest();
        foreach (JsonNode? part in parts) {
            if (part is null || ReadString(part, "type") is not ("text" or "input_text" or "output_text")) {
                throw InvalidRequest();
            }
            textParts.Add(ReadString(part, "text"));
        }
        return string.Join('\n', textParts);
    }

    private void AppendMessage(string role, string text) {
        messages.Add(new JsonObject { ["role"] = role, ["content"] = text });
    }

    private void AddCall(JsonObject item, bool search) {
        string id = ReadNonemptyString(item, "call_id");
        if (receivingResults || !reservedIds.Add(id)) {
            throw InvalidRequest();
        }

        ToolName original;
        string arguments;
        if (search) {
            ValidateClientExecution(item);
            original = new ToolName(null, SearchName, Search: true);
            JsonObject parameters = item["arguments"]?.AsObject() ?? throw InvalidRequest();
            arguments = parameters.ToJsonString(ChatJson.Options);
        } else {
            original = new ToolName(OptionalString(item, "namespace"), ReadNonemptyString(item, "name"));
            ValidateName(original);
            arguments = ReadString(item, "arguments");
            _ = JsonInput.ParseObject(arguments, cancellation);
        }

        string wireName = original.WireName;
        CheckIdentity(names, original, wireName);
        CheckIdentity(historicalNames, original, wireName);
        historicalNames.TryAdd(wireName, original);
        activeCalls ??= BeginCallGroup();
        activeCalls.Add(new JsonObject {
            ["type"] = "function",
            ["id"] = id,
            ["function"] = new JsonObject { ["name"] = wireName, ["arguments"] = arguments }
        });
        expectedResults.Add(id, search ? "tool_search_output" : "function_call_output");
    }

    private JsonArray BeginCallGroup() {
        var group = new JsonArray();
        // в Responses текст и вызовы разделены, провайдеру возвращаем одну реплику
        // цитата из другого чата остается отдельной даже при той же роли
        if (!awaitingUserAfterQuote && messages.Count > 0 && messages[^1] is JsonObject previous &&
            (string?)previous["role"] == "assistant") {
            previous["tool_calls"] = group;
            return group;
        }

        var assistant = new JsonObject { ["role"] = "assistant", ["tool_calls"] = group };
        if (protocol.RequireCallContent) {
            assistant["content"] = "";
        }
        messages.Add(assistant);
        return group;
    }

    private void AddResult(JsonObject item, string kind) {
        string id = ReadNonemptyString(item, "call_id");
        if (!expectedResults.Remove(id, out string? expected) || expected != kind) {
            throw InvalidRequest();
        }
        receivingResults = expectedResults.Count != 0;
        if (!receivingResults) {
            activeCalls = null;
        }

        string content;
        if (kind == "tool_search_output") {
            ValidateClientExecution(item);
            List<string> found = AddTools(ReadArray(item, "tools"), offeredByClient: false);
            content = JsonSerializer.Serialize(found, ChatJson.Options);
        } else {
            content = ReadText(item["output"]);
        }
        messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = id, ["content"] = content });
    }

    private List<string> AddTools(JsonArray groups, bool offeredByClient) {
        var selected = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonNode? group in groups) {
            cancellation.ThrowIfCancellationRequested();
            if (group is null) {
                throw InvalidRequest();
            }
            string kind = ReadString(group, "type");
            if (offeredByClient && kind == "web_search") {
                // Codex добавляет серверный поиск даже к приветствию, клиент не может исполнить его как функцию
                if (webSearchUnavailable || !IsWebSearchDeclaration(group.AsObject())) {
                    throw new RequestValidationException("web_search_unavailable");
                }
                webSearchUnavailable = true;
                continue;
            }
            if (kind != "namespace") {
                string? wireName = AddFunction(group, null, null, null);
                AppendSelected(wireName, seen, selected);
                continue;
            }
            string scope = ReadNonemptyString(group, "name");
            string description = OptionalString(group, "description") ?? "";
            CheckTextBudget(scope, description);
            var localDefinitions = new Dictionary<string, LocalDefinition>(StringComparer.Ordinal);
            foreach (JsonNode? member in ReadArray(group, "tools")) {
                cancellation.ThrowIfCancellationRequested();
                string? wireName = AddFunction(member ?? throw InvalidRequest(), scope, description, localDefinitions);
                AppendSelected(wireName, seen, selected);
            }
        }
        return selected;
    }

    private static bool IsWebSearchDeclaration(JsonObject tool) {
        return tool.Count == 2 &&
               tool["external_web_access"] is JsonValue access &&
               access.TryGetValue<bool>(out _);
    }

    private static void AppendSelected(string? wireName, HashSet<string> seen, List<string> selected) {
        if (wireName is not null && seen.Add(wireName)) {
            selected.Add(wireName);
        }
    }

    private string? AddFunction(
        JsonNode item, string? scope, string? groupDescription, Dictionary<string, LocalDefinition>? localDefinitions) {
        string kind = ReadString(item, "type");
        bool search = kind == SearchName;
        if (search && (scope is not null || ReadString(item, "execution") != "client")) {
            throw InvalidRequest();
        }
        if (!search && kind != "function") {
            throw InvalidRequest();
        }

        string name = search ? SearchName : ReadNonemptyString(item, "name");
        string description = OptionalString(item, "description") ?? "";
        JsonObject schema = item["parameters"]?.AsObject() ?? new JsonObject {
            ["type"] = "object",
            ["properties"] = new JsonObject()
        };
        // эти сведения относятся к выбору и проверке инструментов у клиента
        _ = item["strict"]?.GetValue<bool>();
        _ = item["defer_loading"]?.GetValue<bool>();

        // повтор внутри группы сверяем до добавления общего имени и описания
        if (localDefinitions?.TryGetValue(name, out LocalDefinition? local) == true) {
            if (local.Description != description || !JsonNode.DeepEquals(local.Schema, schema)) {
                throw InvalidRequest();
            }
            return null;
        }

        var original = new ToolName(scope, name, search);
        ValidateName(original);
        CheckTextBudget(groupDescription, description);
        string wireName = original.WireName;
        CheckIdentity(names, original, wireName);
        CheckIdentity(historicalNames, original, wireName);
        int descriptionBytes = Encoding.UTF8.GetByteCount(description);
        if (groupDescription is not null) {
            descriptionBytes += Encoding.UTF8.GetByteCount(groupDescription) + 1;
        }

        if (definitions.TryGetValue(wireName, out JsonObject? known)) {
            JsonNode oldFunction = known["function"]!;
            string oldDescription = ReadString(oldFunction, "description");
            if (!SameDescription(oldDescription, groupDescription, description)
                || !JsonNode.DeepEquals(oldFunction["parameters"], schema)) {
                throw InvalidRequest();
            }
        } else {
            // считаем ровно те байты, которые уйдут в исходящем массиве
            int separator = definitions.Count == 0 ? 0 : 1;
            long minimumTextBytes = (long)Encoding.UTF8.GetByteCount(wireName) + descriptionBytes;
            if (minimumTextBytes > MaximumToolsBytes - toolsBytes - separator) {
                throw RequestValidationException.ToolsLimit();
            }
            var function = new JsonObject {
                ["name"] = wireName,
                ["description"] = groupDescription is null ? description : groupDescription + "\n" + description,
                ["parameters"] = schema.DeepClone()
            };
            var tool = new JsonObject { ["type"] = "function", ["function"] = function };
            toolBuffer.Reset(MaximumToolsBytes - toolsBytes - separator);
            using (var writer = new Utf8JsonWriter(toolBuffer, new JsonWriterOptions { Encoder = ChatJson.Options.Encoder })) {
                tool.WriteTo(writer, ChatJson.Options);
                writer.Flush();
            }
            toolsBytes += toolBuffer.WrittenCount + separator;
            names.Add(wireName, original);
            definitions.Add(wireName, tool);
        }

        localDefinitions?.Add(name, new LocalDefinition(description, schema));
        return wireName;
    }

    private static bool SameDescription(string prior, string? group, string description) {
        if (group is null) {
            return prior == description;
        }
        return prior.Length == group.Length + 1 + description.Length
            && prior[group.Length] == '\n'
            && prior.AsSpan(0, group.Length).SequenceEqual(group)
            && prior.AsSpan(group.Length + 1).SequenceEqual(description);
    }

    private static void CheckIdentity(Dictionary<string, ToolName> known, ToolName original, string wireName) {
        if (known.TryGetValue(wireName, out ToolName? prior) && prior != original) {
            throw InvalidRequest();
        }
    }

    private static void ValidateName(ToolName name) {
        CheckTextBudget(name.Namespace, name.Name);
        if (name.Namespace?.Length == 0 || (!name.Search && name.Namespace is null && name.Name == SearchName)) {
            throw InvalidRequest();
        }
    }

    private static void CheckTextBudget(string? prefix, string text) {
        int prefixBytes = prefix is null ? 0 : Encoding.UTF8.GetByteCount(prefix);
        if (prefixBytes + (long)Encoding.UTF8.GetByteCount(text) > MaximumToolsBytes) {
            throw RequestValidationException.ToolsLimit();
        }
    }

    private static void ValidateClientExecution(JsonNode item) {
        if (OptionalString(item, "execution") is string execution && execution != "client") {
            throw InvalidRequest();
        }
    }

    private static string ReadString(JsonNode item, string key) =>
        OptionalString(item, key) ?? throw InvalidRequest();

    private static string ReadNonemptyString(JsonNode item, string key) {
        string value = ReadString(item, key);
        return string.IsNullOrWhiteSpace(value) ? throw InvalidRequest() : value;
    }

    private static string? OptionalString(JsonNode item, string key) => item[key]?.GetValue<string>();

    private static JsonArray ReadArray(JsonNode item, string key) => item[key]?.AsArray() ?? throw InvalidRequest();

    private static RequestValidationException InvalidRequest() => new("invalid_request");
}
