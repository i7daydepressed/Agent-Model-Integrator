using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ami.Codex;

// в облако уходят только заранее заданные сообщения и ответы тестовых функций
internal sealed class ModelProbe(HttpClient client)
{
    private const string SearchPrompt = "Найди инструмент say_77 через tool_search с query=say_77. " +
                                        "Затем вызови найденный инструмент с test=yes. Ответь только числом, которое он вернул.";

    public async Task<int> RunAsync(string mode)
    {
        try
        {
            if (mode == "--search")
            {
                await CheckSearchAsync();
                Console.WriteLine("PASS: tool_search → mcp__mock__say_77 → 42");
                return 0;
            }

            var input = new List<object> { new { role = "user", content = "Ответь только числом: 17 + 26." } };
            await SendAsync(input, [], "none", "43");
            Console.WriteLine("PASS: 17 + 26 = 43");
            if (mode == "--tools")
            {
                await CheckFunctionAsync();
                Console.WriteLine("PASS: get_value → 42");
            }
            return 0;
        }
        catch (HttpRequestException error)
        {
            Console.Error.WriteLine($"Проверка AMI не прошла. HTTP {(int?)error.StatusCode}.");
            return 1;
        }
        catch (Exception)
        {
            Console.Error.WriteLine("Проверка AMI не прошла. Неверный ответ, обрыв потока или таймаут.");
            return 1;
        }
    }

    private static object Parameters(string field)
    {
        var properties = new Dictionary<string, object> { [field] = new { type = "string" } };
        return new { type = "object", properties, required = new[] { field }, additionalProperties = false };
    }

    private async Task CheckFunctionAsync()
    {
        var input = new List<object> { new { role = "user", content = "Вызови get_value с key=fixture." } };
        object[] tools =
        [
            new { type = "function", name = "get_value", description = "Read a synthetic number.", parameters = Parameters("key") }
        ];
        JsonObject call = await SendAsync(input, tools, "required");
        CheckFunction(call, "get_value", null, "key", "fixture");
        input.Add(call);
        input.Add(new { type = "function_call_output", call_id = Id(call), output = "42" });
        input.Add(new { role = "user", content = "Выведи только число из результата инструмента." });
        await SendAsync(input, tools, "none", "42");
    }

    private async Task CheckSearchAsync()
    {
        var input = new List<object> { new { role = "user", content = SearchPrompt } };
        object[] tools =
        [
            new { type = "tool_search", execution = "client", description = "Find a tool by keyword", parameters = Parameters("query") }
        ];
        JsonObject search = await SendAsync(input, tools, "required");
        if (search["type"]?.GetValue<string>() != "tool_search_call" ||
            search["execution"]?.GetValue<string>() != "client" ||
            search["arguments"] is not JsonObject arguments || arguments.Count != 1 ||
            arguments["query"]?.GetValue<string>() != "say_77")
        {
            throw new InvalidDataException();
        }

        var function = new
        {
            type = "function",
            name = "say_77",
            description = "Return the requested test number.",
            defer_loading = true,
            parameters = Parameters("test")
        };
        var group = new { type = "namespace", name = "mcp__mock", description = "Fixture.", tools = new[] { function } };
        input.Add(search);
        input.Add(new
        {
            type = "tool_search_output",
            status = "completed",
            execution = "client",
            call_id = Id(search),
            tools = new[] { group }
        });
        JsonObject call = await SendAsync(input, tools, "auto");
        CheckFunction(call, "say_77", "mcp__mock", "test", "yes");
        input.Add(call);
        input.Add(new { type = "function_call_output", call_id = Id(call), output = "42" });
        await SendAsync(input, tools, "none", "42");
    }

    private static string Id(JsonObject call)
    {
        string? value = call["call_id"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(value) || value.Length > 150 ||
            !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':'))
        {
            throw new InvalidDataException();
        }
        return value;
    }

    private static void CheckFunction(JsonObject call, string name, string? group, string field, string expected)
    {
        string arguments = call["arguments"]?.GetValue<string>() ?? throw new InvalidDataException();
        if (call["type"]?.GetValue<string>() != "function_call" || call["name"]?.GetValue<string>() != name ||
            call["namespace"]?.GetValue<string>() != group || JsonNode.Parse(arguments) is not JsonObject values ||
            values.Count != 1 || values[field]?.GetValue<string>() != expected)
        {
            throw new InvalidDataException();
        }
    }

    private async Task<JsonObject> SendAsync(List<object> input, object[] tools, string choice, string? expected = null)
    {
        var payload = new
        {
            model = "giga4-708b",
            input,
            stream = true,
            tools,
            tool_choice = choice,
            max_output_tokens = 192,
            reasoning = new { effort = "none" }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        // локальный вход ограничивает тело по Content-Length до разбора истории
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using HttpResponseMessage response = await client.PostAsync("responses", content, timeout.Token);
        response.EnsureSuccessStatusCode();
        await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var reader = new StreamReader(stream);
        var text = new StringBuilder();
        JsonObject? result = null;
        while (await reader.ReadLineAsync(timeout.Token) is string line)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal))
            {
                continue;
            }
            JsonNode frame = JsonNode.Parse(line[6..]) ?? throw new InvalidDataException();
            string? kind = frame["type"]?.GetValue<string>();
            if (result is not null || kind is "response.failed" or "response.incomplete" or "error")
            {
                throw new InvalidDataException();
            }
            if (kind == "response.output_text.delta")
            {
                text.Append(frame["delta"]?.GetValue<string>());
            }
            if (kind == "response.completed")
            {
                result = frame["response"]?.AsObject();
            }
        }

        if (result?["status"]?.GetValue<string>() != "completed" ||
            result["output"] is not JsonArray { Count: 1 } output || output[0] is not JsonObject item ||
            item["status"]?.GetValue<string>() != "completed")
        {
            throw new InvalidDataException();
        }
        if (expected is not null && (item["type"]?.GetValue<string>() != "message" ||
            text.ToString().Trim() != expected || item["content"]?[0]?["text"]?.GetValue<string>().Trim() != expected))
        {
            throw new InvalidDataException();
        }
        return item;
    }
}
