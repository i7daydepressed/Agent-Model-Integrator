using System.Text;
using System.Text.Json.Nodes;
using Ami.Dto;
using Ami.Exceptions;
using Ami.Serialization;
using Ami.Services;

namespace Ami.Streaming;

internal sealed class ChatStream(
    PreparedChatRequest request,
    ClientReply reply,
    Action<JsonObject>? onCall = null) {
    private const int MaximumOutputBytes = 1024 * 1024;
    private const int MaximumCalls = 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly string messageId = "msg_" + Guid.NewGuid().ToString("N");
    private readonly StringBuilder text = new();
    private readonly Dictionary<int, FunctionParts> calls = new();
    private string? completionId;
    private string? returnedModel;
    private string? finish;
    private ClientUsage? usage;
    private int outputBytes;

    public async Task<bool> ReadAsync(Stream source, CancellationToken cancellation) {
        await foreach (string data in ServerEvents.ReadAsync(source, cancellation)) {
            if (data == "[DONE]") {
                await CompleteAsync(cancellation);
                return finish != "length";
            }

            JsonObject frame = JsonInput.ParseObject(data, cancellation);
            await ReadFrameAsync(frame, cancellation);
        }
        throw UpstreamError();
    }

    private async Task ReadFrameAsync(JsonObject frame, CancellationToken cancellation) {
        if (request.ExpectedModel is string expected) {
            CheckIdentity(frame, expected);
        }
        if (frame["error"] is not null) {
            throw UpstreamError();
        }
        if (frame["usage"] is JsonNode statistics) {
            if (usage is not null) {
                throw UpstreamError();
            }
            usage = NormalizeUsage(statistics);
        }
        JsonArray choices = frame["choices"]?.AsArray() ?? throw UpstreamError();
        if (choices.Count == 0) {
            return;
        }
        if (finish is not null || choices.Count != 1) {
            throw UpstreamError();
        }
        JsonNode choice = choices[0]?.AsObject() ?? throw UpstreamError();
        if (choice["index"]?.GetValue<int>() != 0) {
            throw UpstreamError();
        }
        finish = choice["finish_reason"]?.GetValue<string>();
        JsonObject? delta = choice["delta"]?.AsObject();
        if (delta is null) {
            if (finish is null) {
                throw UpstreamError();
            }
            return;
        }
        if (delta["content"]?.GetValue<string>() is { Length: > 0 } part) {
            await ForwardTextAsync(part, cancellation);
        }
        if (delta["tool_calls"] is JsonNode tools) {
            foreach (JsonNode? fragment in tools.AsArray()) {
                AppendCall(fragment?.AsObject() ?? throw UpstreamError());
            }
        }
    }

    // в событии статистики могут отсутствовать оба поля
    private void CheckIdentity(JsonObject frame, string expected) {
        if (frame["id"] is JsonNode id) {
            string value = id.GetValue<string>();
            if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || (completionId is not null && value != completionId)) {
                throw UpstreamError();
            }
            completionId = value;
        }
        if (frame["model"] is not JsonNode model) {
            return;
        }
        string name = model.GetValue<string>();
        if (returnedModel is not null && returnedModel != name) {
            throw UpstreamError();
        }
        if (name != expected) {
            // AI Studio может уточнить версию после идентификатора модели
            if (!name.StartsWith(expected + ":", StringComparison.Ordinal) || name.Length > 320) {
                throw UpstreamError();
            }
            string suffix = name[(expected.Length + 1)..];
            if (suffix.Split('.').Any(part => part.Length == 0 || !part.All(char.IsAsciiDigit))) {
                throw UpstreamError();
            }
        }
        returnedModel = name;
    }

    private ClientUsage NormalizeUsage(JsonNode usageFrame) {
        long input = ReadCounter(usageFrame, "prompt_tokens");
        long output = ReadCounter(usageFrame, "completion_tokens");
        long total = ReadCounter(usageFrame, "total_tokens");
        long cached = usageFrame["prompt_tokens_details"]?["cached_tokens"]?.GetValue<long>() ?? 0;
        long? reasoning = usageFrame["completion_tokens_details"]?["reasoning_tokens"]?.GetValue<long>();
        if (cached > 0 && request.CacheConvention == CacheConvention.Unconfirmed) {
            throw ProviderReplyException.UnknownCache();
        }
        var providerUsage = new ProviderUsage(input, cached, output, total, reasoning);
        try {
            return TokenAccountingService.Normalize(providerUsage, request.CacheConvention);
        } catch (Exception error) when (error is InvalidDataException or OverflowException) {
            throw ProviderReplyException.UsageMismatch();
        }
    }

    private static long ReadCounter(JsonNode usageFrame, string name) =>
        usageFrame[name]?.GetValue<long>() ?? throw UpstreamError();

    private JsonObject Message(string status, JsonArray content) {
        return new JsonObject {
            ["type"] = "message",
            ["id"] = messageId,
            ["role"] = "assistant",
            ["status"] = status,
            ["content"] = content
        };
    }

    private static JsonObject TextPart(string value) {
        return new JsonObject {
            ["type"] = "output_text",
            ["text"] = value,
            ["annotations"] = new JsonArray()
        };
    }

    private Dictionary<string, object?> TextFields(string field, object value) {
        return new Dictionary<string, object?> {
            ["item_id"] = messageId,
            ["output_index"] = 0,
            ["content_index"] = 0,
            [field] = value
        };
    }

    private async Task ForwardTextAsync(string part, CancellationToken cancellation) {
        // непустой текст занимает первый элемент, команды еще не переданы клиенту
        SpendOutputBytes(part);
        if (text.Length == 0) {
            JsonObject start = Message("in_progress", new JsonArray());
            await reply.SendAsync("output_item.added", new() { ["output_index"] = 0, ["item"] = start }, cancellation);
            await reply.SendAsync("content_part.added", TextFields("part", TextPart("")), cancellation);
        }
        text.Append(part);
        await reply.SendAsync("output_text.delta", TextFields("delta", part), cancellation);
    }

    private void AppendCall(JsonObject fragment) {
        if (request.ToolChoice == "none") {
            throw UpstreamError();
        }
        int index = fragment["index"]?.GetValue<int>() ?? throw UpstreamError();
        if (index is < 0 or >= MaximumCalls || (!request.AllowParallelCalls && index != 0)) {
            throw UpstreamError();
        }
        if (fragment["type"] is JsonNode kind && kind.GetValue<string>() != "function") {
            throw UpstreamError();
        }
        if (!calls.TryGetValue(index, out FunctionParts? parts)) {
            parts = new FunctionParts();
            calls.Add(index, parts);
        }
        JsonObject? function = fragment["function"]?.AsObject();
        AppendCallPart(parts.Id, fragment["id"]);
        AppendCallPart(parts.Name, function?["name"]);
        AppendCallPart(parts.Arguments, function?["arguments"]);
    }

    private void AppendCallPart(StringBuilder destination, JsonNode? value) {
        if (value is null) {
            return;
        }
        string part = value.GetValue<string>();
        SpendOutputBytes(part);
        destination.Append(part);
    }

    private void SpendOutputBytes(string value) {
        outputBytes += StrictUtf8.GetByteCount(value);
        if (outputBytes > MaximumOutputBytes) {
            throw ProviderReplyException.OutputLimit();
        }
    }

    private async Task CompleteAsync(CancellationToken cancellation) {
        if (finish == "length") {
            IReadOnlyList<JsonObject> partialOutput = text.Length == 0
                ? []
                : [await CompleteTextAsync("incomplete", cancellation)];
            await reply.CompleteAsync("incomplete", partialOutput, usage, cancellation);
            return;
        }
        if (finish == "stop" && calls.Count == 0 && text.Length != 0 && request.ToolChoice != "required") {
            JsonObject message = await CompleteTextAsync("completed", cancellation);
            await reply.CompleteAsync("completed", [message], usage, cancellation);
            return;
        }
        if (finish != "tool_calls" || calls.Count == 0) {
            throw UpstreamError();
        }

        List<JsonObject> output = ValidateCalls(cancellation);
        int firstCall = 0;
        if (text.Length != 0) {
            // даже если аргументы пришли раньше текста, у сообщения уже есть индекс 0
            JsonObject message = await CompleteTextAsync("completed", cancellation);
            output.Insert(0, message);
            firstCall = 1;
        }
        for (int index = firstCall; index < output.Count; index++) {
            cancellation.ThrowIfCancellationRequested();
            onCall?.Invoke(output[index]);
            await SendCallAsync(index, output[index], cancellation);
        }
        await reply.CompleteAsync("completed", output, usage, cancellation);
    }

    // проверяем всю группу до передачи первой команды
    private List<JsonObject> ValidateCalls(CancellationToken cancellation) {
        var unique = new HashSet<string>(StringComparer.Ordinal);
        var outputCalls = new List<JsonObject>(calls.Count + 1);
        for (int index = 0; index < calls.Count; index++) {
            cancellation.ThrowIfCancellationRequested();
            if (!calls.TryGetValue(index, out FunctionParts? call) || !unique.Add(call.Id.ToString())) {
                throw UpstreamError();
            }
            outputCalls.Add(BuildItem(call, cancellation));
        }
        return outputCalls;
    }

    private async Task<JsonObject> CompleteTextAsync(string status, CancellationToken cancellation) {
        string value = text.ToString();
        JsonObject part = TextPart(value);
        await reply.SendAsync("output_text.done", TextFields("text", value), cancellation);
        await reply.SendAsync("content_part.done", TextFields("part", part), cancellation);
        JsonObject message = Message(status, new JsonArray(part));
        await reply.SendAsync("output_item.done", new() { ["output_index"] = 0, ["item"] = message }, cancellation);
        return message;
    }

    private JsonObject BuildItem(FunctionParts call, CancellationToken cancellation) {
        string callId = call.Id.ToString();
        string wireName = call.Name.ToString();
        if (string.IsNullOrWhiteSpace(callId) || request.ReservedIds.Contains(callId)
            || !request.Names.TryGetValue(wireName, out ToolName? original)
            || (request.SelectedTool is not null && request.SelectedTool != wireName)) {
            throw UpstreamError();
        }
        string arguments = call.Arguments.ToString();
        JsonObject parsed = JsonInput.ParseObject(arguments, cancellation);

        var item = new JsonObject {
            ["id"] = (original.Search ? "tsc_" : "fc_") + Guid.NewGuid().ToString("N"),
            ["call_id"] = callId,
            ["status"] = "completed"
        };
        if (original.Search) {
            item["type"] = "tool_search_call";
            item["execution"] = "client";
            item["arguments"] = parsed;
        } else {
            item["type"] = "function_call";
            item["name"] = original.Name;
            item["arguments"] = arguments;
            if (original.Namespace is not null) {
                item["namespace"] = original.Namespace;
            }
        }
        return item;
    }

    private async Task SendCallAsync(int index, JsonObject item, CancellationToken cancellation) {
        bool function = item["type"]?.GetValue<string>() == "function_call";
        JsonNode start = item.DeepClone();
        start["status"] = "in_progress";
        if (function) {
            start["arguments"] = "";
        }
        await reply.SendAsync("output_item.added", new() { ["output_index"] = index, ["item"] = start }, cancellation);
        if (function) {
            var fields = new Dictionary<string, object?> {
                ["item_id"] = item["id"],
                ["output_index"] = index,
                ["delta"] = item["arguments"]
            };
            await reply.SendAsync("function_call_arguments.delta", fields, cancellation);
            fields = new() {
                ["item_id"] = item["id"],
                ["output_index"] = index,
                ["arguments"] = item["arguments"],
                ["name"] = item["name"]
            };
            await reply.SendAsync("function_call_arguments.done", fields, cancellation);
        }
        await reply.SendAsync("output_item.done", new() { ["output_index"] = index, ["item"] = item }, cancellation);
    }

    private static InvalidDataException UpstreamError() => new("upstream_stream");
}
