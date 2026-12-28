using System.Net;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Ami.Api;
using Ami.Clients;
using Ami.Configuration;
using Ami.Dto;
using Ami.Mappers;

namespace Ami.Services;

internal sealed class ResponseService : IDisposable {
    private readonly Dictionary<string, CloudRuClient> routes = new(StringComparer.Ordinal);
    private readonly ConcurrencyLimiter activeRequests;
    private readonly ManagedConnection? connection;

    public ResponseService(GatewaySettings settings, string key)
        : this(settings, route => new CloudRuClient(route, key)) {
    }

    internal ResponseService(
        GatewaySettings settings,
        Func<RouteSettings, CloudRuClient> createClient,
        ManagedConnection? connection = null) {
        this.connection = connection;
        activeRequests = RequestLimits.Create(settings.ActiveRequests);

        foreach (RouteSettings route in settings.Routes) {
            CloudRuClient provider = createClient(route);
            routes.Add(route.Alias, provider);
        }
    }

    private Task<HttpResponseMessage>? Send(
        CloudRuClient provider,
        byte[] payload,
        Guid? revision,
        CancellationToken cancellation) {
        if (connection is null) {
            return provider.SendAsync(payload, cancellation);
        }
        lock (connection.Registry.Gate) {
            string? key = revision is Guid expected ? connection.Registry.ReadKey(ManagedConnection.Cloud, expected) : null;
            cancellation.ThrowIfCancellationRequested();
            return key is null ? null : provider.SendAsync(payload, cancellation, key);
        }
    }

    public async Task<GatewayError?> RespondAsync(
        JsonObject request,
        HttpResponse response,
        CancellationToken cancellation,
        CancellationToken interrupted) {
        Guid? revision = connection?.Registry.Revision(ManagedConnection.Cloud);
        if (connection is not null && revision is null) {
            return GatewayError.NotConfigured;
        }
        if (request["model"] is not JsonValue model || !model.TryGetValue(out string? alias) ||
            alias is null || !routes.TryGetValue(alias, out CloudRuClient? provider)) {
            connection?.Searches.Invalidate(response.HttpContext.Request.Headers);
            return GatewayError.FromInput("unsupported_model");
        }

        var identity = new ModelIdentity(ManagedConnection.Cloud, provider.Options.ProviderModel);
        IHeaderDictionary headers = response.HttpContext.Request.Headers;
        SearchContext? turn = connection?.Searches.Begin(headers, alias, identity);
        // ожидание в очереди одного маршрута не расходует общие места для отправки
        // https://github.com/dotnet/runtime/blob/e90aefe1c96f1632dd6892fb72fc179ef60d64a6/src/libraries/System.Threading.RateLimiting/src/System/Threading/RateLimiting/ConcurrencyLimiter.cs#L115-L193
        using RateLimitLease local = await provider.Places.AcquireAsync(1, cancellation);
        if (!local.IsAcquired) {
            return GatewayError.Busy;
        }
        using RateLimitLease global = activeRequests.AttemptAcquire();
        if (!global.IsAcquired) {
            return GatewayError.Busy;
        }

        PreparedChatRequest prepared = ChatRequestMapper.Prepare(request, provider.Options, cancellation);
        if (prepared.WebSearchUnavailable) {
            response.Headers["X-AMI-Unavailable-Tools"] = "web_search";
        }
        Task<HttpResponseMessage>? sending = Send(provider, prepared.Payload, revision, cancellation);
        if (sending is null) {
            return GatewayError.NotConfigured;
        }
        bool success = false;
        try {
            using HttpResponseMessage upstream = await sending;
            if (upstream.StatusCode != HttpStatusCode.OK) {
                return GatewayError.Provider((int)upstream.StatusCode, connection is not null);
            }

            string? mediaType = upstream.Content.Headers.ContentType?.MediaType;
            if (!string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)) {
                return GatewayError.Provider(502);
            }
            await using Stream stream = await upstream.Content.ReadAsStreamAsync(cancellation);
            Action<JsonObject>? onCall = null;
            if (connection is not null && turn is not null) {
                onCall = item => connection.Searches.Register(turn, item);
            }
            success = await ChatResponseMapper.WriteResponseAsync(stream, response, prepared, cancellation, interrupted, onCall);
            return null;
        } finally {
            if (revision is Guid completed) {
                connection?.Registry.RecordProbe(identity, completed, success);
            }
        }
    }

    public void Dispose() {
        foreach (CloudRuClient route in routes.Values) {
            route.Dispose();
        }
        activeRequests.Dispose();
    }
}
