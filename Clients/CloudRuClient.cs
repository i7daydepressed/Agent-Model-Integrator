using System.Net.Http.Headers;
using System.Threading.RateLimiting;
using Ami.Configuration;
using Ami.Dto;

namespace Ami.Clients;

internal sealed class CloudRuClient : IDisposable {
    private static readonly Uri CloudEndpoint = new("https://foundation-models.api.cloud.ru/v1/chat/completions");
    private readonly Uri endpoint;
    private readonly HttpClient client;

    public ConcurrencyLimiter Places { get; }
    public ChatAdapterOptions Options { get; }

    public CloudRuClient(RouteSettings route, string key) : this(route, key, CloudEndpoint) {
    }

    internal CloudRuClient(RouteSettings route, string? key, Uri? endpoint) {
        this.endpoint = endpoint ?? CloudEndpoint;
        Options = new ChatAdapterOptions(route.Alias, route.ProviderModel, route.CacheConvention);
        Places = RequestLimits.Create(route.ParallelRequests, route.QueueLength);
        var transport = new SocketsHttpHandler {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ActivityHeadersPropagator = null,
            MaxConnectionsPerServer = route.ParallelRequests,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            MaxResponseHeadersLength = 32,
            // отмененная генерация не должна занимать соединение до конца потока
            MaxResponseDrainSize = 0
        };
        client = new HttpClient(transport);
        client.Timeout = Timeout.InfiniteTimeSpan;
        if (key is not null) {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
    }

    public async Task<HttpResponseMessage> SendAsync(byte[] payload, CancellationToken cancellation, string? key = null) {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (key is not null) {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
        request.Content = new ByteArrayContent(payload);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        // возвращаем управление после заголовков, поток прочитает и закроет обработчик запроса
        // https://github.com/dotnet/runtime/blob/e90aefe1c96f1632dd6892fb72fc179ef60d64a6/src/libraries/System.Net.Http/src/System/Net/Http/HttpClient.cs#L505-L538
        // https://github.com/dotnet/runtime/blob/e90aefe1c96f1632dd6892fb72fc179ef60d64a6/src/libraries/System.Net.Http/src/System/Net/Http/HttpClient.cs#L573-L575
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
    }

    public void Dispose() {
        Places.Dispose();
        client.Dispose();
    }
}
