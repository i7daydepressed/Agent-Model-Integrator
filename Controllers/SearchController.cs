using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Ami.Api;
using Ami.Configuration;
using Ami.Codex;
using Ami.Dto;
using Ami.Exceptions;
using Ami.Mappers;
using Ami.Serialization;
using Ami.Services;

namespace Ami.Controllers;

internal sealed class SearchController : IDisposable {
    private readonly WebSearchService service;
    private readonly ConcurrencyLimiter handlers = RequestLimits.Create(2);
    private readonly HashSet<string> models;
    private readonly CancellationToken stopping;

    public SearchController(
        GatewaySettings settings,
        CancellationToken stopping,
        WebSearchService? service = null) {
        this.service = service ?? new WebSearchService();
        this.stopping = stopping;
        models = settings.Routes.Select(route => route.Alias).ToHashSet(StringComparer.Ordinal);
    }

    public async Task PostAsync(HttpContext context, bool mcp) {
        HttpRequest request = context.Request;
        if (request.Headers.ContainsKey("Authorization") &&
            (mcp || request.Headers.Authorization.ToString() != "Bearer ami-loopback")) {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (!request.HasJsonContentType() || mcp && request.Headers.TryGetValue("MCP-Protocol-Version", out var version)
            && version.ToString() != McpSearchMapper.Protocol) {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using RateLimitLease handler = handlers.AttemptAcquire();
        if (!handler.IsAcquired) {
            await GatewayError.Busy.SendAsync(context);
            return;
        }
        using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(interrupted.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        if (mcp && request.ContentLength > 32 * 1024) {
            throw new RequestValidationException("request_too_large");
        }
        JsonObject body = await RequestBody.ReadAsync(request, deadline.Token);
        object? reply;
        if (mcp) {
            reply = await McpSearchMapper.HandleAsync(body, service, deadline.Token, CodexTurnReader.Channel(request.Headers));
            if (reply is null) {
                context.Response.StatusCode = StatusCodes.Status202Accepted;
                return;
            }
        } else {
            string? query = NativeSearchMapper.ReadQuery(body, models, out int excerptLimit);
            SearchResult result = query is null
                ? SearchResult.Invalid
                : await service.SearchAsync("native", query, excerptLimit, deadline.Token);
            reply = NativeSearchMapper.Format(result);
        }

        // прикладной отказ завершаем ответом протокола, чтобы Codex не повторял запрос как при HTTP 503
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(reply, ChatJson.Options);
        await JsonResponseWriter.WriteAsync(context, data, interrupted.Token);
    }

    public void Dispose() {
        handlers.Dispose();
        service.Dispose();
    }
}
