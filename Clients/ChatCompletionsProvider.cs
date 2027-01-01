using System.Net;
using System.Net.Http.Headers;
using System.Threading.RateLimiting;
using Ami.Configuration;
using Ami.Dto;
using Ami.Exceptions;

namespace Ami.Clients;

internal sealed class ChatCompletionsProvider : IModelProvider {
    private const int MaximumPages = 128;
    private const int MaximumCatalogBytes = 16 * 1024 * 1024;
    private readonly HttpClient client;
    private readonly Uri models;
    private readonly Uri completions;

    public string Id { get; }
    public string DisplayName { get; }
    public ConcurrencyLimiter Places { get; }

    public ChatCompletionsProvider(
        string id,
        string displayName,
        Uri baseUri,
        int parallelRequests,
        int queueLength,
        bool custom = false) {
        if (!ProviderId.IsValid(id) || string.IsNullOrWhiteSpace(displayName) || displayName.Any(char.IsControl) ||
            !IsEndpoint(baseUri, custom) || parallelRequests < 1 || queueLength < 0) {
            throw new InvalidDataException();
        }

        Id = id;
        DisplayName = displayName;
        models = new Uri(baseUri, "models");
        completions = new Uri(baseUri, "chat/completions");
        Places = RequestLimits.Create(parallelRequests, queueLength);

        // у каждого подключения свой пул, без прокси, cookies и переходов по Location
        var transport = new SocketsHttpHandler {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ActivityHeadersPropagator = null,
            MaxConnectionsPerServer = parallelRequests,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxResponseHeadersLength = 32,
            MaxResponseDrainSize = 0
        };
        client = new HttpClient(transport) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static bool IsEndpoint(Uri address, bool custom) {
        if (address is null || !address.IsAbsoluteUri || !address.AbsolutePath.EndsWith(custom ? "/" : "/v1/", StringComparison.Ordinal) ||
            address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0) {
            return false;
        }
        return address.Scheme == Uri.UriSchemeHttps || !custom && address.Scheme == Uri.UriSchemeHttp && address.IsLoopback;
    }

    public Task<IReadOnlyList<ProviderModel>> ListModelsAsync(string key, CancellationToken cancellation) {
        return ListModelsAsync(key, null, cancellation);
    }

    internal async Task<IReadOnlyList<ProviderModel>> ListModelsAsync(
        string key,
        RequestWindow? window,
        CancellationToken cancellation) {
        var entries = new List<ProviderModel>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        Uri page = models;
        int remaining = MaximumCatalogBytes;

        for (int index = 0; index < MaximumPages && remaining > 0; index++) {
            using var request = new HttpRequestMessage(HttpMethod.Get, page);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            // каждая страница каталога расходует отдельное обращение
            Task<HttpResponseMessage> SendPage() => SendRequestAsync(request, key, cancellation);
            using HttpResponseMessage response = window is null
                ? await SendPage()
                : await window.SendAsync(SendPage, cancellation, waitForSlot: false)
                    ?? throw (index == 0 ? new CatalogBusyException() : new InvalidDataException());
            if (response.StatusCode != HttpStatusCode.OK) {
                if (index > 0 && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented) {
                    throw new InvalidDataException();
                }
                throw new HttpRequestException("catalog_unavailable", null, response.StatusCode);
            }

            byte[] body = await ProviderCatalogReader.ReadPageAsync(response.Content, remaining, cancellation);
            remaining -= body.Length;
            string? cursor = ProviderCatalogReader.AppendPage(body, entries, key, cancellation);
            if (cursor is null) {
                return entries;
            }
            if (!cursors.Add(cursor)) {
                throw new InvalidDataException();
            }

            // поставщик передает только значение параметра, адрес следующей страницы строим сами
            page = new Uri(models, "?after=" + Uri.EscapeDataString(cursor));
        }

        // не публикуем незавершенный каталог
        throw new InvalidDataException();
    }

    public async Task<HttpResponseMessage> SendAsync(string key, byte[] payload, CancellationToken cancellation) {
        using var request = new HttpRequestMessage(HttpMethod.Post, completions);
        request.Content = new ByteArrayContent(payload);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        return await SendRequestAsync(request, key, cancellation);
    }

    private async Task<HttpResponseMessage> SendRequestAsync(
        HttpRequestMessage request,
        string key,
        CancellationToken cancellation) {
        cancellation.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(key) || !CloudCredential.IsValid(key)) {
            throw new InvalidDataException();
        }

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        try {
            // после заголовков ответ и поток закрывает вызывающий
            // https://github.com/dotnet/runtime/blob/e90aefe1c96f1632dd6892fb72fc179ef60d64a6/src/libraries/System.Net.Http/src/System/Net/Http/HttpClient.cs#L505-L538
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        } catch (HttpRequestException error) {
            throw new HttpRequestException("provider_unavailable", null, error.StatusCode);
        } catch (OperationCanceledException) {
            throw new OperationCanceledException(cancellation);
        } finally {
            // ответ может удерживать RequestMessage
            request.Headers.Authorization = null;
        }
    }

    public void Dispose() {
        Places.Dispose();
        client.Dispose();
    }
}
