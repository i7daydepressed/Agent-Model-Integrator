using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Ami.Api;
using Ami.Clients;
using Ami.Configuration;
using Ami.Dto;
using Ami.Exceptions;
using Ami.Mappers;

namespace Ami.Services;

internal sealed class ResponseService : IDisposable {
    private readonly Dictionary<string, CloudRuClient> routes = new(StringComparer.Ordinal);
    private readonly ConcurrencyLimiter activeRequests;
    private readonly ManagedConnection? connection;

    public ResponseService(GatewaySettings settings, string key)
        : this(settings, route => new CloudRuClient(route, key)) {
    }

    internal ResponseService(GatewaySettings settings, Func<RouteSettings, CloudRuClient> createClient) {
        activeRequests = RequestLimits.Create(settings.ActiveRequests);
        foreach (RouteSettings route in settings.Routes) {
            routes.Add(route.Alias, createClient(route));
        }
    }

    internal ResponseService(GatewaySettings settings, ManagedConnection connection) {
        this.connection = connection;
        activeRequests = RequestLimits.Create(settings.ActiveRequests);
    }

    public async Task<GatewayError?> RespondAsync(
        JsonObject request,
        HttpResponse response,
        CancellationToken cancellation,
        CancellationToken interrupted) {
        IHeaderDictionary headers = response.HttpContext.Request.Headers;
        if (request["model"] is not JsonValue model || !model.TryGetValue(out string? alias) || alias is null) {
            connection?.Searches.Invalidate(headers);
            return connection is { Configured: false } ? GatewayError.NotConfigured : GatewayError.FromInput("unsupported_model");
        }
        if (connection is null) {
            if (!routes.TryGetValue(alias, out CloudRuClient? legacy)) {
                return GatewayError.FromInput("unsupported_model");
            }
            return await ExecuteAsync(request, response, legacy.Options, legacy.Places,
                payload => legacy.SendAsync(payload, cancellation), null, cancellation, interrupted);
        }

        SelectionResult selection = connection.Select(request, alias);
        if (selection.Route is not SelectedRoute route) {
            connection.Searches.Invalidate(headers);
            return GatewayError.Selection(selection.Error!.Value);
        }
        var identity = new ModelIdentity(route.Selection.ProviderId, route.Selection.ModelId);
        SearchContext? turn = connection.Searches.Begin(headers, alias, identity);
        var result = await RespondSelectedAsync(connection, route, request, response, alias, turn, cancellation, interrupted);
        return result.Error;
    }

    // проверка идет через те же очереди и разбор ответа, без чата и поискового канала
    internal async Task<DashboardProbe> CheckAccessAsync(SelectedRoute route, CancellationToken cancellation) {
        long started = Stopwatch.GetTimestamp();
        DashboardProbe Result(string? error, string? answer = null, long? input = null, long? output = null, int? retry = null) {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return new DashboardProbe(route.Selection.Effort, now, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                answer, input, output, error, retry is int seconds ? now.AddSeconds(seconds) : null);
        }

        if (connection is null) {
            return Result("provider_not_configured");
        }
        var question = new JsonObject {
            ["model"] = route.Model.Id,
            ["input"] = DashboardModel.ProbeQuestion,
            ["max_output_tokens"] = 64
        };
        using var buffer = new MemoryStream();
        var sink = new DefaultHttpContext();
        sink.Response.Body = buffer;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try {
            var result = await RespondSelectedAsync(connection, route, question, sink.Response,
                route.Model.Id, null, deadline.Token, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (result.Error is GatewayError failure) {
                return Result(failure.Code, retry: failure.RetryAfterSeconds);
            }
            if (!result.Completed) {
                return Result("incomplete");
            }

            // берем только текст и счетчики из нормализованного ответа AMI
            buffer.Position = 0;
            using JsonDocument reply = JsonDocument.Parse(buffer);
            JsonElement root = reply.RootElement;
            JsonElement message = root.GetProperty("output")[0];
            if (message.GetProperty("type").GetString() != "message" ||
                message.GetProperty("content")[0].GetProperty("text").GetString() is not { Length: > 0 } text) {
                return Result("incomplete");
            }
            if (text.Length > DashboardProbe.MaxAnswer) {
                int end = DashboardProbe.MaxAnswer - 1;
                text = text[..(char.IsHighSurrogate(text[end - 1]) ? end - 1 : end)] + "…";
            }
            JsonElement usage = root.GetProperty("usage");
            long? Counter(string name) => usage.ValueKind == JsonValueKind.Object &&
                usage.TryGetProperty(name, out JsonElement counter) && counter.TryGetInt64(out long value) ? value : null;
            return Result(null, text, Counter("input_tokens"), Counter("output_tokens"));
        } catch (OperationCanceledException) {
            return Result(cancellation.IsCancellationRequested ? "cancelled" : "timeout");
        } catch (Exception error) when (error is IOException or HttpRequestException or InvalidDataException or
            ProviderReplyException or RequestValidationException or JsonException) {
            return Result(GatewayError.FromException(error).Code);
        }
    }

    private async Task<(GatewayError? Error, bool Completed)> RespondSelectedAsync(
        ManagedConnection connection,
        SelectedRoute route,
        JsonObject request,
        HttpResponse response,
        string alias,
        SearchContext? turn,
        CancellationToken cancellation,
        CancellationToken interrupted) {
        var identity = new ModelIdentity(route.Selection.ProviderId, route.Selection.ModelId);
        var options = new ChatAdapterOptions(alias, route.Model.Id, route.Model.CacheConvention,
            route.Selection.Effort, route.Model.SupportsTools, route.Provider.Protocol, route.Model.TextOnly);
        GatewayError? failure = null;
        bool sent = false;
        bool success = false;
        try {
            Task<HttpResponseMessage>? Send(byte[] payload) {
                Task<HttpResponseMessage>? task = connection.Send(route, payload, cancellation);
                sent = task is not null;
                return task;
            }

            failure = await ExecuteAsync(request, response, options, route.Provider.Places, Send,
                turn, cancellation, interrupted, route.Provider, completed => success = completed);
            return (failure, success);
        } catch (Exception error) {
            failure = GatewayError.FromException(error);
            throw;
        } finally {
            if (sent) {
                string? reason = interrupted.IsCancellationRequested ? "cancelled" : failure?.Code;
                connection.Registry.RecordProbe(identity, route.Revision, success, failure?.Status == 401,
                    reason ?? "incomplete", failure?.RetryAfterSeconds);
            } else if (failure?.Code is "busy" or "timeout") {
                connection.Registry.RecordLocalError(identity, route.Revision,
                    interrupted.IsCancellationRequested ? "cancelled" : failure.Code);
            }
        }
    }

    private async Task<GatewayError?> ExecuteAsync(
        JsonObject request,
        HttpResponse response,
        ChatAdapterOptions options,
        ConcurrencyLimiter places,
        Func<byte[], Task<HttpResponseMessage>?> send,
        SearchContext? turn,
        CancellationToken cancellation,
        CancellationToken interrupted,
        IModelProvider? provider = null,
        Action<bool>? completed = null) {
        // ожидание в очереди одного поставщика не расходует общие места для отправки
        // https://github.com/dotnet/runtime/blob/e90aefe1c96f1632dd6892fb72fc179ef60d64a6/src/libraries/System.Threading.RateLimiting/src/System/Threading/RateLimiting/ConcurrencyLimiter.cs#L115-L193
        using RateLimitLease local = await places.AcquireAsync(1, cancellation);
        if (!local.IsAcquired) {
            return GatewayError.Busy;
        }
        PreparedChatRequest prepared = ChatRequestMapper.Prepare(request, options, cancellation);
        if (prepared.WebSearchUnavailable) {
            response.Headers["X-AMI-Unavailable-Tools"] = "web_search";
        }

        // пока поставщик ждет своей минуты, общий ресурс остается другим подключениям
        RateLimitLease? global = null;
        Task<HttpResponseMessage>? Start() {
            cancellation.ThrowIfCancellationRequested();
            global = activeRequests.AttemptAcquire();
            return global.IsAcquired ? send(prepared.Payload) : null;
        }

        async Task<HttpResponseMessage?> DispatchAsync() {
            if (provider?.Window is RequestWindow window) {
                return await window.SendAsync(Start, cancellation);
            }
            Task<HttpResponseMessage>? sending = Start();
            return sending is null ? null : await sending;
        }

        try {
            using HttpResponseMessage? upstream = await DispatchAsync();
            if (upstream is null) {
                return global is { IsAcquired: false } ? GatewayError.Busy : GatewayError.NotConfigured;
            }
            return await RelayAsync(upstream, provider, prepared, response, turn, cancellation, interrupted, completed);
        } finally {
            global?.Dispose();
        }
    }

    private async Task<GatewayError?> RelayAsync(
        HttpResponseMessage upstream,
        IModelProvider? provider,
        PreparedChatRequest prepared,
        HttpResponse response,
        SearchContext? turn,
        CancellationToken cancellation,
        CancellationToken interrupted,
        Action<bool>? completed) {
        if (upstream.StatusCode != HttpStatusCode.OK) {
            return await ProviderErrorMapper.ReadAsync(upstream, provider, cancellation);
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
        bool success = await ChatResponseMapper.WriteResponseAsync(stream, response, prepared, cancellation, interrupted, onCall);
        completed?.Invoke(success);
        return null;
    }

    public void Dispose() {
        foreach (CloudRuClient route in routes.Values) {
            route.Dispose();
        }
        activeRequests.Dispose();
    }
}
