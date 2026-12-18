using System.Net.Http.Headers;
using System.Threading.RateLimiting;
using Ami.Configuration;
using Ami.Protocol;

namespace Ami.Services;

internal sealed class CloudRoute : IDisposable
{
    private static readonly Uri Endpoint = new("https://foundation-models.api.cloud.ru/v1/chat/completions");
    private readonly HttpClient client;

    public ConcurrencyLimiter Places { get; }
    public ChatAdapterOptions Options { get; }

    public CloudRoute(RouteSettings route, string key)
    {
        Options = new ChatAdapterOptions(route.Alias, route.ProviderModel, route.CacheConvention);
        Places = CreateLimit(route.ParallelRequests, route.QueueLength);
        var transport = new SocketsHttpHandler
        {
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
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }

    internal static ConcurrencyLimiter CreateLimit(int active, int waiting = 0)
    {
        var options = new ConcurrencyLimiterOptions
        {
            PermitLimit = active,
            QueueLimit = waiting,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        };
        return new ConcurrencyLimiter(options);
    }

    public async Task<HttpResponseMessage> SendAsync(byte[] payload, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        request.Content = new ByteArrayContent(payload);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        // возвращаем управление после заголовков, поток прочитает и закроет обработчик запроса
        // https://github.com/dotnet/runtime/blob/e90aefe1c96f1632dd6892fb72fc179ef60d64a6/src/libraries/System.Net.Http/src/System/Net/Http/HttpClient.cs#L505-L538
        // https://github.com/dotnet/runtime/blob/e90aefe1c96f1632dd6892fb72fc179ef60d64a6/src/libraries/System.Net.Http/src/System/Net/Http/HttpClient.cs#L573-L575
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
    }

    public void Dispose()
    {
        Places.Dispose();
        client.Dispose();
    }
}
