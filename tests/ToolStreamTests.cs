using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ami.Dto;
using Ami.Mappers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Ami.Tests;

internal static class ToolStreamTests {
    private const string WireName = "multi_agent_v1__spawn_agent";
    private const string Message = """{"message":"пример"}""";
    private const string Items = """{"items":[{"type":"text","text":"пример"}]}""";
    private static readonly ChatAdapterOptions Route = new("test", "provider", CacheConvention.SeparateFromInputAndTotal);

    public static async Task RunAsync() {
        CheckToolDefinition();
        CheckNamedChoice();
        foreach (string arguments in new[] {
            Message, Items, """{"message":"пример","items":[]}""",
            """{"message":"","items":[{"type":"text","text":"пример"}]}""",
            """{"message":"пример","items":[{"type":"text","text":"пример"}]}"""
        }) {
            await CheckRoundTripAsync(arguments);
        }
        await CheckStreamsAsync();
        Console.WriteLine("PASS: 027 и 027.1, потоки и аргументы инструментов на имитаторе");
    }

    private static void Check(bool condition, string title) {
        if (!condition) {
            throw new InvalidOperationException(title);
        }
    }

    // только описание учебной функции, клиент и исполнитель инструментов не запускаются
    private static JsonObject Request() => JsonNode.Parse("""
        {"model":"test","stream":true,"input":[
          {"role":"user","content":"test"},
          {"type":"tool_search_call","execution":"client","call_id":"lookup","arguments":{"query":"spawn_agent"}},
          {"type":"tool_search_output","execution":"client","call_id":"lookup","tools":[
            {"type":"namespace","name":"multi_agent_v1","description":"Group","tools":[
              {"type":"function","name":"spawn_agent","description":"Use message or items, never both.",
               "strict":false,"defer_loading":true,"parameters":{"type":"object","additionalProperties":false,
               "properties":{"message":{"type":"string"},"items":{"type":"array","items":{"type":"object"}}}}}
            ]}
          ]}
        ]}
        """)!.AsObject();

    private static JsonNode Payload(JsonObject request) =>
        JsonNode.Parse(ChatRequestMapper.Prepare(request, Route, default).Payload)!;

    private static void CheckToolDefinition() {
        JsonObject request = Request();
        JsonNode group = request["input"]![2]!["tools"]![0]!;
        JsonNode source = group["tools"]![0]!;
        JsonNode chat = Payload(request);
        JsonNode tool = chat["tools"]!.AsArray().Single()!;
        JsonNode function = tool["function"]!;
        Check((string?)tool["type"] == "function" && (string?)function["name"] == WireName, "wire name");
        Check((string?)function["description"] == "Group\n" + source["description"], "description");
        Check(JsonNode.DeepEquals(function["parameters"], source["parameters"]) &&
            SchemaHash(function) == SchemaHash(source), "optional parameters");
        foreach (string field in new[] { "strict", "defer_loading" }) {
            Check(source.AsObject().ContainsKey(field) && !tool.AsObject().ContainsKey(field) &&
                !function.AsObject().ContainsKey(field), "local tool metadata");
        }
        JsonNode found = chat["messages"]!.AsArray().Last()!;
        Check((string?)found["tool_call_id"] == "lookup" &&
            (string?)JsonNode.Parse((string)found["content"]!)![0] == WireName, "search result");
    }

    // сверяем только учебную схему в памяти, содержимое запроса не записываем
    private static string SchemaHash(JsonNode tool) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(tool["parameters"])));

    private static void CheckNamedChoice() {
        JsonObject request = JsonNode.Parse("""
            {"model":"test","stream":true,"input":"test","tool_choice":{"type":"function","name":"edit_line"},
             "tools":[{"type":"function","name":"edit_line","description":"test","parameters":{"type":"object"}}]}
            """)!.AsObject();
        JsonNode chat = Payload(request);
        Check((string?)chat["model"] == "provider" && (bool)chat["stream"]! &&
            (bool)chat["stream_options"]!["include_usage"]!, "stream settings");
        Check(JsonNode.DeepEquals(chat["tool_choice"],
            JsonNode.Parse("""{"type":"function","function":{"name":"edit_line"}}""")), "named choice");
        Check((string?)chat["messages"]![0]!["role"] == "system" &&
            (string?)chat["messages"]![1]!["role"] == "user", "system boundary");
    }

    private static string Frame(object delta, string? finish = null) =>
        "data: " + JsonSerializer.Serialize(new { choices = new[] { new { index = 0, delta, finish_reason = finish } } }) + "\n\n";

    private static string End(string reason) {
        const string usage = """{"choices":[],"usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12}}""";
        return Frame(new { }, reason) + "data: " + usage + "\n\ndata: [DONE]\n\n";
    }

    private static object Call(int index, string id, string arguments) =>
        new { index, id, type = "function", function = new { name = WireName, arguments } };

    private static async Task CheckRoundTripAsync(string arguments) {
        JsonObject request = Request();
        int split = arguments.Length / 2;
        string stream = Frame(new { content = "", tool_calls = new[] { Call(0, "a", arguments[..split]) } })
            + Frame(new { tool_calls = new[] { new { index = 0, function = new { arguments = arguments[split..] } } } })
            + End("tool_calls");
        JsonArray output = await CheckSuccessAsync(request, stream, null, "a");
        JsonNode item = output.Single()!;
        Check((string?)item["name"] == "spawn_agent" && (string?)item["namespace"] == "multi_agent_v1" &&
            (string?)item["arguments"] == arguments, "arguments and namespace received by client");

        // возвращаем ровно полученный вызов и учебный результат в историю следующего хода
        JsonArray input = request["input"]!.AsArray();
        input.Add(item.DeepClone());
        input.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = "a", ["output"] = "done" });
        JsonArray messages = Payload(request)["messages"]!.AsArray();
        JsonNode sent = messages[^2]!["tool_calls"]!.AsArray().Single()!;
        Check((string?)sent["id"] == "a" && (string?)sent["function"]!["name"] == WireName &&
            (string?)sent["function"]!["arguments"] == arguments, "arguments in history");
        Check((string?)messages[^1]!["tool_call_id"] == "a" && (string?)messages[^1]!["content"] == "done",
            "result in history");
    }

    private static async Task CheckStreamsAsync() {
        string text = Frame(new { content = "test" });
        string call = Frame(new { tool_calls = new[] { Call(0, "a", Message) } });
        string end = End("tool_calls");
        JsonArray plain = await CheckSuccessAsync(Request(), text + End("stop"), "test");
        Check((string?)plain.Single()!["content"]![0]!["text"] == "test", "text output");
        string other = Frame(new { tool_calls = new[] { Call(1, "b", Items) } });
        await CheckSuccessAsync(Request(), other + call + end, null, "a", "b");

        string same = Frame(new { content = "test", tool_calls = new[] { Call(0, "a", Message) } });
        foreach (string frames in new[] { text + call, call + text, same }) {
            await CheckSuccessAsync(Request(), frames + end, "test", "a");
        }
        JsonObject request = Request();
        JsonArray combined = await CheckSuccessAsync(request, other + text + call + text + end, "testtest", "a", "b");
        CheckMixedHistory(request, combined);
        await CheckSearchAsync(text, end);

        // текст не должен скрывать незаконченный вызов или разрешать запрещенную функцию
        JsonObject forbidden = Request();
        forbidden["tool_choice"] = "none";
        await CheckFailureAsync(text + call + end, startedText: true, forbidden);
        await CheckFailureAsync(text + call + End("stop"), startedText: true);
        await CheckFailureAsync(text + call, startedText: true);
        await CheckFailureAsync(text + other + end, startedText: true);
        var (_, shortOutput, shortCalls) = await ReadAsync(Request(), text + call + End("length"), "incomplete");
        Check(shortCalls.Count == 0 && (string?)shortOutput.Single()!["status"] == "incomplete" &&
            (string?)shortOutput[0]!["type"] == "message", "truncated response contains only partial text");
        await CheckFailureAsync(text, startedText: true);
        await CheckFailureAsync(other + end, startedText: false);
        foreach (object invalid in new[] { Call(1, "a", Items), Call(1, "b", "{"), Call(1, "lookup", Items) }) {
            await CheckFailureAsync(call + Frame(new { tool_calls = new[] { invalid } }) + end, startedText: false);
            await CheckFailureAsync(text + call + Frame(new { tool_calls = new[] { invalid } }) + end, startedText: true);
        }
    }

    private static void CheckMixedHistory(JsonObject request, JsonArray output) {
        JsonArray history = request["input"]!.AsArray();
        foreach (JsonNode? item in output) {
            history.Add(item!.DeepClone());
        }
        foreach (string id in new[] { "b", "a" }) {
            history.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = id, ["output"] = id });
        }

        JsonArray messages = Payload(request)["messages"]!.AsArray();
        JsonNode assistant = messages[^3]!;
        JsonArray group = assistant["tool_calls"]!.AsArray();
        Check((string?)assistant["role"] == "assistant" && (string?)assistant["content"] == "testtest" &&
            group.Count == 2 && (string?)group[0]!["id"] == "a" && (string?)group[1]!["id"] == "b",
            "one assistant message with two calls");
        Check((string?)messages[^2]!["tool_call_id"] == "b" && (string?)messages[^1]!["tool_call_id"] == "a",
            "results in reverse order");
    }

    private static async Task CheckSearchAsync(string text, string end) {
        JsonObject request = Request();
        request["tools"] = JsonNode.Parse("""[{"type":"tool_search","execution":"client"}]""");
        var function = new { name = "tool_search", arguments = """{"query":"echo"}""" };
        var lookup = new { index = 0, id = "search", type = "function", function };
        string stream = text + Frame(new { tool_calls = new[] { lookup } }) + end;
        var (events, output, calls) = await ReadAsync(request, stream, "completed");
        Check(output.Count == 2 && (string?)output[1]!["type"] == "tool_search_call" &&
            (string?)output[1]!["arguments"]!["query"] == "echo" &&
            JsonNode.DeepEquals(output[1], calls.Single()), "search after text");
        Check(events.Length == 10 && (int)events[7]["output_index"]! == 1 &&
            (int)events[8]["output_index"]! == 1 && JsonNode.DeepEquals(events[8]["item"], output[1]),
            "one search item after message");
    }

    private static async Task<(JsonObject[] Events, JsonArray Output, List<JsonObject> Calls)> ReadAsync(
        JsonObject request,
        string stream,
        string status) {
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());
        using var body = new MemoryStream();
        context.Response.Body = body;
        using var upstream = new SingleByteStream(Encoding.UTF8.GetBytes(stream));
        var calls = new List<JsonObject>();
        bool complete = await ChatResponseMapper.WriteResponseAsync(upstream, context.Response,
            ChatRequestMapper.Prepare(request, Route, default), default, default, calls.Add);
        JsonObject[] events = Encoding.UTF8.GetString(body.ToArray()).Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(frame => JsonNode.Parse(frame["data: ".Length..])!.AsObject()).ToArray();

        Check(complete == (status == "completed") && (string?)events[0]["type"] == "response.created" &&
            (string?)events[^1]["type"] == "response." + status &&
            events.Count(e => e.ContainsKey("response")) == 2, "one terminal event");
        Check(events.Select(e => (int)e["sequence_number"]!).SequenceEqual(Enumerable.Range(0, events.Length)),
            "sequence numbers");
        JsonNode final = events[^1]["response"]!;
        Check((string?)final["status"] == status && (string?)final["id"] == (string?)events[0]["response"]!["id"] &&
            (string?)final["model"] == "test", "response identity");
        Check(status == "failed" ? final["usage"] is null : (int?)final["usage"]?["total_tokens"] == 12, "usage");
        JsonArray output = final["output"]!.AsArray();
        return (events, output, calls);
    }

    private static async Task CheckFailureAsync(
        string stream,
        bool startedText,
        JsonObject? request = null) {
        var (events, output, calls) = await ReadAsync(request ?? Request(), stream, "failed");
        string[] types = events.Select(e => (string)e["type"]!).ToArray();
        JsonNode final = events[^1]["response"]!;
        Check(calls.Count == 0, "no callback on failure");
        Check(output.Count == 0 && (string?)final["error"]!["code"] == "upstream_error" &&
            (string?)final["error"]!["message"] == "Не удалось получить корректный ответ модели.", "failure");
        string[] partial = ["response.output_item.added", "response.content_part.added", "response.output_text.delta"];
        Check(types[1..^1].SequenceEqual(startedText ? partial : []), "no partial calls");
        if (events.Length > 2) {
            Check((string?)events[1]["item"]!["type"] == "message" && (string?)events[3]["delta"] == "test" &&
                events[1..4].All(e => (int)e["output_index"]! == 0) &&
                (string?)events[1]["item"]!["id"] == (string?)events[3]["item_id"], "partial message");
        }
    }

    private static async Task<JsonArray> CheckSuccessAsync(
        JsonObject request,
        string stream,
        string? expectedText,
        params string[] ids) {
        var (events, output, calls) = await ReadAsync(request, stream, "completed");
        Check(calls.Select(c => (string)c["call_id"]!).SequenceEqual(ids), "published calls");
        int offset = expectedText is null ? 0 : 1;
        Check(output.Count == offset + ids.Length &&
            output.Select(i => (string)i!["id"]!).Distinct().Count() == output.Count,
            "distinct output items");
        int cursor = 1;
        for (int index = 0; index < output.Count; index++) {
            JsonNode item = output[index]!;
            int start = cursor;
            while (cursor < events.Length - 1 && (int)events[cursor]["output_index"]! == index) {
                cursor++;
            }
            JsonObject[] part = events[start..cursor];
            Check(part.Length >= 2, "contiguous output indexes");
            Check(!string.IsNullOrWhiteSpace((string?)item["id"]) &&
                (string?)part[0]["type"] == "response.output_item.added" &&
                (string?)part[0]["item"]!["id"] == (string?)item["id"] &&
                part[1..^1].All(e => (string?)e["item_id"] == (string?)item["id"]) &&
                (string?)part[^1]["type"] == "response.output_item.done" &&
                JsonNode.DeepEquals(part[^1]["item"], item), "item identity and index");
            if (index < offset) {
                Check((string?)item["type"] == "message" && part.Length >= 6 &&
                    (string?)part[1]["type"] == "response.content_part.added" &&
                    (string?)part[^3]["type"] == "response.output_text.done" &&
                    (string?)part[^2]["type"] == "response.content_part.done", "message events");
                JsonObject[] deltas = part[2..^3];
                Check(deltas.All(e => (string?)e["type"] == "response.output_text.delta") &&
                    string.Concat(deltas.Select(e => (string)e["delta"]!)) == expectedText &&
                    (string?)part[^3]["text"] == expectedText &&
                    (string?)item["content"]![0]!["text"] == expectedText, "message text once");
            } else {
                int callIndex = index - offset;
                Check((string?)item["type"] == "function_call" && (string?)item["call_id"] == ids[callIndex] &&
                    JsonNode.DeepEquals(calls[callIndex], item) &&
                    part.Length == 4 && (string?)part[1]["type"] == "response.function_call_arguments.delta" &&
                    (string?)part[1]["delta"] == (string?)item["arguments"] &&
                    (string?)part[2]["type"] == "response.function_call_arguments.done" &&
                    (string?)part[2]["arguments"] == (string?)item["arguments"], "one complete call per index");
            }
        }
        Check(cursor == events.Length - 1, "no extra events");
        return output;
    }
}
