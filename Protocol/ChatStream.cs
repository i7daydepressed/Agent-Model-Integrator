using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json.Nodes;

namespace Ami.Protocol;

internal sealed class ChatStream(PreparedChatRequest request, ClientReply reply)
{
    private const int MaximumEventBytes = 1024 * 1024;
    private const long MaximumStreamBytes = 32L * 1024 * 1024;
    private const int MaximumOutputBytes = 1024 * 1024;
    private const int MaximumCalls = 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly string messageId = "msg_" + Guid.NewGuid().ToString("N");
    private readonly StringBuilder text = new();
    private readonly Dictionary<int, FunctionParts> calls = new();
    private string? finish;
    private ClientUsage? usage;
    private int outputBytes;

    public async Task ReadAsync(Stream source, CancellationToken cancellation)
    {
        PipeReader reader = PipeReader.Create(source, new StreamPipeReaderOptions(leaveOpen: true));
        var eventData = new StringBuilder();
        bool hasData = false;
        long received = 0;
        long eventBytes = 0;
        try
        {
            while (true)
            {
                ReadResult read = await reader.ReadAsync(cancellation);
                ReadOnlySequence<byte> rest = read.Buffer;
                try
                {
                    while (rest.PositionOf((byte)'\n') is SequencePosition newline)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        ReadOnlySequence<byte> line = rest.Slice(0, newline);
                        rest = rest.Slice(rest.GetPosition(1, newline));
                        received += line.Length + 1;
                        eventBytes += line.Length + 1;
                        CheckByteLimits(received, eventBytes);
                        if (EndsWithCarriageReturn(line))
                        {
                            line = line.Slice(0, line.Length - 1);
                        }
                        if (!line.IsEmpty)
                        {
                            hasData = AppendDataLine(line, eventData, hasData);
                            continue;
                        }
                        if (hasData)
                        {
                            string data = eventData.ToString();
                            if (data == "[DONE]")
                            {
                                await CompleteAsync(cancellation);
                                return;
                            }
                            JsonNode frame = JsonNode.Parse(data) ?? throw UpstreamError();
                            await ReadFrameAsync(frame.AsObject(), cancellation);
                            eventData.Clear();
                            hasData = false;
                        }
                        eventBytes = 0;
                    }
                    // учитываем незавершенную строку до следующего чтения
                    CheckByteLimits(received + rest.Length, eventBytes + rest.Length);
                    if (read.IsCompleted)
                    {
                        throw UpstreamError();
                    }
                    if (read.IsCanceled)
                    {
                        throw new OperationCanceledException(cancellation);
                    }
                }
                finally
                {
                    reader.AdvanceTo(rest.Start, rest.End);
                }
            }
        }
        finally
        {
            await reader.CompleteAsync();
        }
    }

    private static bool EndsWithCarriageReturn(ReadOnlySequence<byte> line)
    {
        if (line.IsEmpty)
        {
            return false;
        }
        ReadOnlySequence<byte> lastByte = line.Slice(line.Length - 1, 1);
        var reader = new SequenceReader<byte>(lastByte);
        return reader.TryRead(out byte value) && value == (byte)'\r';
    }

    private static bool AppendDataLine(ReadOnlySequence<byte> line, StringBuilder data, bool hasData)
    {
        // декодируем строку целиком, включая символы на границе чтений
        string decoded = StrictUtf8.GetString(line);
        int colon = decoded.IndexOf(':');
        ReadOnlySpan<char> prefix = colon < 0 ? decoded.AsSpan() : decoded.AsSpan(0, colon);
        if (!prefix.SequenceEqual("data"))
        {
            return hasData;
        }

        ReadOnlySpan<char> value = colon < 0 ? ReadOnlySpan<char>.Empty : decoded.AsSpan(colon + 1);
        if (!value.IsEmpty && value[0] == ' ')
        {
            value = value[1..];
        }
        if (hasData)
        {
            data.Append('\n');
        }
        data.Append(value);
        return true;
    }

    private static void CheckByteLimits(long received, long eventBytes)
    {
        if (received > MaximumStreamBytes || eventBytes > MaximumEventBytes)
        {
            throw UpstreamError();
        }
    }

    private async Task ReadFrameAsync(JsonObject frame, CancellationToken cancellation)
    {
        if (frame["error"] is not null)
        {
            throw UpstreamError();
        }
        if (frame["usage"] is JsonNode statistics)
        {
            if (usage is not null)
            {
                throw UpstreamError();
            }
            usage = NormalizeUsage(statistics);
        }
        JsonArray choices = frame["choices"]?.AsArray() ?? throw UpstreamError();
        if (choices.Count == 0)
        {
            return;
        }
        if (finish is not null || choices.Count != 1)
        {
            throw UpstreamError();
        }
        JsonNode choice = choices[0]?.AsObject() ?? throw UpstreamError();
        if (choice["index"]?.GetValue<int>() != 0)
        {
            throw UpstreamError();
        }
        finish = choice["finish_reason"]?.GetValue<string>();
        JsonObject? delta = choice["delta"]?.AsObject();
        if (delta is null)
        {
            if (finish is null)
            {
                throw UpstreamError();
            }
            return;
        }
        if (delta["content"]?.GetValue<string>() is { Length: > 0 } part)
        {
            await ForwardTextAsync(part, cancellation);
        }
        if (delta["tool_calls"] is JsonNode tools)
        {
            foreach (JsonNode? fragment in tools.AsArray())
            {
                AppendCall(fragment?.AsObject() ?? throw UpstreamError());
            }
        }
    }

    private ClientUsage NormalizeUsage(JsonNode usageFrame)
    {
        long input = ReadCounter(usageFrame, "prompt_tokens");
        long output = ReadCounter(usageFrame, "completion_tokens");
        long total = ReadCounter(usageFrame, "total_tokens");
        long cached = usageFrame["prompt_tokens_details"]?["cached_tokens"]?.GetValue<long>() ?? 0;
        var providerUsage = new ProviderUsage(input, cached, output, total);
        return TokenAccounting.Normalize(providerUsage, request.CacheConvention);
    }

    private static long ReadCounter(JsonNode usageFrame, string name) =>
        usageFrame[name]?.GetValue<long>() ?? throw UpstreamError();

    private JsonObject Message(string status, JsonArray content)
    {
        return new JsonObject
        {
            ["type"] = "message",
            ["id"] = messageId,
            ["role"] = "assistant",
            ["status"] = status,
            ["content"] = content
        };
    }

    private static JsonObject TextPart(string value)
    {
        return new JsonObject
        {
            ["type"] = "output_text",
            ["text"] = value,
            ["annotations"] = new JsonArray()
        };
    }

    private Dictionary<string, object?> TextFields(string field, object value)
    {
        return new Dictionary<string, object?>
        {
            ["item_id"] = messageId,
            ["output_index"] = 0,
            ["content_index"] = 0,
            [field] = value
        };
    }

    private async Task ForwardTextAsync(string part, CancellationToken cancellation)
    {
        if (calls.Count != 0)
        {
            throw UpstreamError();
        }
        SpendOutputBytes(part);
        if (text.Length == 0)
        {
            JsonObject start = Message("in_progress", new JsonArray());
            await reply.SendAsync("output_item.added", new() { ["output_index"] = 0, ["item"] = start }, cancellation);
            await reply.SendAsync("content_part.added", TextFields("part", TextPart("")), cancellation);
        }
        text.Append(part);
        await reply.SendAsync("output_text.delta", TextFields("delta", part), cancellation);
    }

    private void AppendCall(JsonObject fragment)
    {
        if (text.Length != 0 || request.ToolChoice == "none")
        {
            throw UpstreamError();
        }
        int index = fragment["index"]?.GetValue<int>() ?? throw UpstreamError();
        if (index is < 0 or >= MaximumCalls || (!request.AllowParallelCalls && index != 0))
        {
            throw UpstreamError();
        }
        if (fragment["type"] is JsonNode kind && kind.GetValue<string>() != "function")
        {
            throw UpstreamError();
        }
        if (!calls.TryGetValue(index, out FunctionParts? parts))
        {
            parts = new FunctionParts();
            calls.Add(index, parts);
        }
        JsonObject? function = fragment["function"]?.AsObject();
        AppendCallPart(parts.Id, fragment["id"]);
        AppendCallPart(parts.Name, function?["name"]);
        AppendCallPart(parts.Arguments, function?["arguments"]);
    }

    private void AppendCallPart(StringBuilder destination, JsonNode? value)
    {
        if (value is null)
        {
            return;
        }
        string part = value.GetValue<string>();
        SpendOutputBytes(part);
        destination.Append(part);
    }

    private void SpendOutputBytes(string value)
    {
        outputBytes += StrictUtf8.GetByteCount(value);
        if (outputBytes > MaximumOutputBytes)
        {
            throw UpstreamError();
        }
    }

    private async Task CompleteAsync(CancellationToken cancellation)
    {
        if (finish == "length")
        {
            IReadOnlyList<JsonObject> output = text.Length == 0
                ? []
                : [await CompleteTextAsync("incomplete", cancellation)];
            await reply.CompleteAsync("incomplete", output, usage, cancellation);
            return;
        }
        if (finish == "stop" && text.Length != 0 && request.ToolChoice != "required")
        {
            JsonObject message = await CompleteTextAsync("completed", cancellation);
            await reply.CompleteAsync("completed", [message], usage, cancellation);
            return;
        }
        if (finish != "tool_calls" || calls.Count == 0)
        {
            throw UpstreamError();
        }

        // проверяем всю группу до передачи первой команды
        var unique = new HashSet<string>(StringComparer.Ordinal);
        var outputCalls = new List<JsonObject>(calls.Count);
        for (int index = 0; index < calls.Count; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!calls.TryGetValue(index, out FunctionParts? call) || !unique.Add(call.Id.ToString()))
            {
                throw UpstreamError();
            }
            outputCalls.Add(BuildItem(call));
        }
        for (int index = 0; index < outputCalls.Count; index++)
        {
            await SendCallAsync(index, outputCalls[index], cancellation);
        }
        await reply.CompleteAsync("completed", outputCalls, usage, cancellation);
    }

    private async Task<JsonObject> CompleteTextAsync(string status, CancellationToken cancellation)
    {
        string value = text.ToString();
        JsonObject part = TextPart(value);
        await reply.SendAsync("output_text.done", TextFields("text", value), cancellation);
        await reply.SendAsync("content_part.done", TextFields("part", part), cancellation);
        JsonObject message = Message(status, new JsonArray(part));
        await reply.SendAsync("output_item.done", new() { ["output_index"] = 0, ["item"] = message }, cancellation);
        return message;
    }

    private JsonObject BuildItem(FunctionParts call)
    {
        string callId = call.Id.ToString();
        string wireName = call.Name.ToString();
        if (string.IsNullOrWhiteSpace(callId) || !request.Names.TryGetValue(wireName, out ToolName? original)
            || (request.SelectedTool is not null && request.SelectedTool != wireName))
        {
            throw UpstreamError();
        }
        string arguments = call.Arguments.ToString();
        if (JsonNode.Parse(arguments) is not JsonObject parsed)
        {
            throw UpstreamError();
        }

        var item = new JsonObject
        {
            ["id"] = (original.Search ? "tsc_" : "fc_") + Guid.NewGuid().ToString("N"),
            ["call_id"] = callId,
            ["status"] = "completed"
        };
        if (original.Search)
        {
            item["type"] = "tool_search_call";
            item["execution"] = "client";
            item["arguments"] = parsed;
        }
        else
        {
            item["type"] = "function_call";
            item["name"] = original.Name;
            item["arguments"] = arguments;
            if (original.Namespace is not null)
            {
                item["namespace"] = original.Namespace;
            }
        }
        return item;
    }

    private async Task SendCallAsync(int index, JsonObject item, CancellationToken cancellation)
    {
        bool function = item["type"]?.GetValue<string>() == "function_call";
        JsonNode start = item.DeepClone();
        start["status"] = "in_progress";
        if (function)
        {
            start["arguments"] = "";
        }
        await reply.SendAsync("output_item.added", new() { ["output_index"] = index, ["item"] = start }, cancellation);
        if (function)
        {
            var fields = new Dictionary<string, object?>
            {
                ["item_id"] = item["id"],
                ["output_index"] = index,
                ["delta"] = item["arguments"]
            };
            await reply.SendAsync("function_call_arguments.delta", fields, cancellation);
            fields = new()
            {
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

    private sealed class FunctionParts
    {
        public StringBuilder Id { get; } = new();
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
    }
}
