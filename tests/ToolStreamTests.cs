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
        JsonArray output = await CheckSuccessAsync(request, stream, "a");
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
        JsonArray plain = await CheckSuccessAsync(Request(), text + End("stop"));
        Check((string?)plain.Single()!["content"]![0]!["text"] == "test", "text output");
        string other = Frame(new { tool_calls = new[] { Call(1, "b", Items) } });
        await CheckSuccessAsync(Request(), other + call + end, "a", "b");

        // снимок отказа версии 024.4.2, при поддержке смешанного ответа ожидать оба элемента
        await CheckFailureAsync(text + call + end, startedText: true);
        await CheckFailureAsync(call + text + end, startedText: false);
        await CheckFailureAsync(Frame(new { content = "test", tool_calls = new[] { Call(0, "a", Message) } }) + end, startedText: true);
        await CheckFailureAsync(text, startedText: true);
        await CheckFailureAsync(other + end, startedText: false);
        foreach (object invalid in new[] { Call(1, "a", Items), Call(1, "b", "{"), Call(1, "lookup", Items) }) {
            await CheckFailureAsync(call + Frame(new { tool_calls = new[] { invalid } }) + end, startedText: false);
        }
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
        Check(complete ? (int?)final["usage"]?["total_tokens"] == 12 : final["usage"] is null, "usage");
        JsonArray output = final["output"]!.AsArray();
        return (events, output, calls);
    }

    private static async Task CheckFailureAsync(string stream, bool startedText) {
        var (events, output, calls) = await ReadAsync(Request(), stream, "failed");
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
        params string[] ids) {
        var (events, output, calls) = await ReadAsync(request, stream, "completed");
        Check(calls.Select(c => (string)c["call_id"]!).SequenceEqual(ids), "published calls");
        Check(events.Length == (ids.Length == 0 ? 8 : 2 + 4 * ids.Length), "event count");
        Check(output.Count == Math.Max(1, ids.Length) &&
            output.Select(i => (string)i!["id"]!).Distinct().Count() == output.Count,
            "distinct output items");
        for (int index = 0; index < output.Count; index++) {
            JsonNode item = output[index]!;
            JsonObject[] part = events[1..^1].Where(e => (int)e["output_index"]! == index).ToArray();
            Check(!string.IsNullOrWhiteSpace((string?)item["id"]) &&
                (string?)part[0]["type"] == "response.output_item.added" &&
                (string?)part[0]["item"]!["id"] == (string?)item["id"] &&
                part[1..^1].All(e => (string?)e["item_id"] == (string?)item["id"]) &&
                (string?)part[^1]["type"] == "response.output_item.done" &&
                JsonNode.DeepEquals(part[^1]["item"], item), "item identity and index");
            if (ids.Length == 0) {
                Check((string?)item["type"] == "message" && part.Length == 6 &&
                    (string?)part[2]["type"] == "response.output_text.delta" &&
                    (string?)part[2]["delta"] == (string?)item["content"]![0]!["text"], "one message");
            } else {
                Check((string?)item["type"] == "function_call" && (string?)item["call_id"] == ids[index] &&
                    JsonNode.DeepEquals(calls[index], item) &&
                    part.Length == 4 && (string?)part[1]["type"] == "response.function_call_arguments.delta" &&
                    (string?)part[1]["delta"] == (string?)item["arguments"] &&
                    (string?)part[2]["type"] == "response.function_call_arguments.done" &&
                    (string?)part[2]["arguments"] == (string?)item["arguments"], "one complete call per index");
            }
        }
        return output;
    }
}
