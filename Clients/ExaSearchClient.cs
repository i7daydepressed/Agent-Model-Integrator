using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ami.Dto;
using Ami.Mappers;
using Ami.Serialization;
using Ami.Streaming;

namespace Ami.Clients;

internal sealed class ExaSearchClient : IDisposable {
    private const string Protocol = "2025-06-18";
    private const int MaximumJsonBytes = 1024 * 1024;
    private static readonly Uri Endpoint = new("https://mcp.exa.ai/mcp");
    private readonly HttpClient client;

    private readonly Uri endpoint;

    public ExaSearchClient() : this(Endpoint) {
    }

    internal ExaSearchClient(Uri endpoint) {
        this.endpoint = endpoint;
        // соединение с поиском не использует клиент Cloud.ru и его заголовок Authorization
        var transport = new SocketsHttpHandler {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ActivityHeadersPropagator = null,
            MaxConnectionsPerServer = 2,
            MaxResponseHeadersLength = 16,
            MaxResponseDrainSize = 0,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        client = new HttpClient(transport);
        client.Timeout = Timeout.InfiniteTimeSpan;
    }

    public async Task<SearchSource?> SearchAsync(
        string query,
        int excerptLimit,
        Func<Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>?> dispatch,
        CancellationToken cancellation) {
        string? session = await InitializeAsync(cancellation);
        await NotifyAsync(session, cancellation);

        // https://exa.ai/docs/get-started/exa-mcp
        // заново создаем тело, без истории, метаданных чата и идентификаторов клиентского MCP
        var arguments = new {
            query,
            objective = "Return the most relevant public page and the passage answering this query.",
            numResults = 1
        };
        var call = new {
            jsonrpc = "2.0",
            id = 2,
            method = "tools/call",
            @params = new { name = "web_search_exa", arguments }
        };
        using HttpRequestMessage request = CreateRequest(call, session);
        cancellation.ThrowIfCancellationRequested();
        Task<HttpResponseMessage>? pending = dispatch(Send);
        if (pending is null) {
            return null;
        }
        using HttpResponseMessage response = await pending;
        JsonObject result = await ReadResultAsync(response, 2, cancellation);
        return SearchSourceMapper.Parse(result, excerptLimit);

        Task<HttpResponseMessage> Send() {
            return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        }
    }

    private async Task<string?> InitializeAsync(CancellationToken cancellation) {
        var initialization = new {
            jsonrpc = "2.0",
            id = 1,
            method = "initialize",
            @params = new {
                protocolVersion = Protocol,
                capabilities = new { },
                clientInfo = new { name = "ami", version = "0.1.5" }
            }
        };
        using HttpRequestMessage request = CreateRequest(initialization, null, initialize: true);
        using HttpResponseMessage response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        JsonObject result = await ReadResultAsync(response, 1, cancellation);
        if ((string?)result["protocolVersion"] != Protocol || result["capabilities"]?["tools"] is not JsonObject) {
            throw new InvalidDataException();
        }

        if (!response.Headers.TryGetValues("Mcp-Session-Id", out IEnumerable<string>? values)) {
            return null;
        }
        string session = values.Single();
        if (session.Length is 0 or > 256 || session.Any(character => character is < '!' or > '~')) {
            throw new InvalidDataException();
        }
        return session;
    }

    private async Task NotifyAsync(string? session, CancellationToken cancellation) {
        var initialized = new { jsonrpc = "2.0", method = "notifications/initialized", @params = new { } };
        using HttpRequestMessage request = CreateRequest(initialized, session);
        using HttpResponseMessage response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        if (response.StatusCode is not (HttpStatusCode.Accepted or HttpStatusCode.NoContent)) {
            throw new InvalidDataException();
        }
    }

    private HttpRequestMessage CreateRequest(object body, string? session, bool initialize = false) {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(body, ChatJson.Options);
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!initialize) {
            request.Headers.Add("MCP-Protocol-Version", Protocol);
        }
        if (session is not null) {
            request.Headers.Add("Mcp-Session-Id", session);
        }
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return request;
    }

    private static async Task<JsonObject> ReadResultAsync(
        HttpResponseMessage response,
        int id,
        CancellationToken cancellation) {
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > MaximumJsonBytes) {
            throw new InvalidDataException();
        }
        string? type = response.Content.Headers.ContentType?.MediaType;
        if (type == "application/json") {
            await response.Content.LoadIntoBufferAsync(MaximumJsonBytes, cancellation);
            byte[] body = await response.Content.ReadAsByteArrayAsync(cancellation);
            JsonObject message = JsonInput.ParseObject(body, cancellation);
            return ReadResult(message, id);
        }
        if (type == "text/event-stream") {
            // поток MCP заканчивается для нас ответом на конкретный запрос JSON-RPC
            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellation);
            await foreach (string data in ServerEvents.ReadAsync(stream, cancellation)) {
                JsonObject message = JsonInput.ParseObject(data, cancellation);
                if (message.ContainsKey("id")) {
                    return ReadResult(message, id);
                }
            }
        }
        throw new InvalidDataException();
    }

    private static JsonObject ReadResult(JsonObject message, int id) {
        if ((string?)message["jsonrpc"] != "2.0" || (int?)message["id"] != id ||
            message.ContainsKey("error") || message["result"] is not JsonObject result) {
            throw new InvalidDataException();
        }
        return result;
    }

    public void Dispose() {
        client.Dispose();
    }
}
