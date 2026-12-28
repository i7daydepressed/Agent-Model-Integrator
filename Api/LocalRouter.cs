using System.Security.Cryptography;
using System.Text;
using Ami.Configuration;
using Ami.Controllers;
using Microsoft.AspNetCore.Http.Features;

namespace Ami.Api;

internal sealed class LocalRouter(
    LocalAddress address,
    ModelsController models,
    ResponsesController? responses,
    SearchController? searches,
    bool nativeEnabled = true) {
    private readonly byte[] prefix = Encoding.ASCII.GetBytes(address.Prefix);

    public async Task HandleAsync(HttpContext context) {
        HttpRequest request = context.Request;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        if (request.Host.Value != address.Authority || request.Headers.ContainsKey("Origin")) {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // сравниваем исходный путь до декодирования и нормализации адреса сервером
        string? raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (raw is null || raw.Length <= prefix.Length ||
            !CryptographicOperations.FixedTimeEquals(prefix, Encoding.ASCII.GetBytes(raw[..prefix.Length]))) {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        string suffix = raw[prefix.Length..];
        if (HttpMethods.IsGet(request.Method) && suffix == "/health") {
            await HealthController.GetAsync(context);
        } else if (HttpMethods.IsGet(request.Method) &&
                   (suffix == "/models" || suffix.StartsWith("/models?", StringComparison.Ordinal))) {
            await models.GetAsync(context);
        } else if (HttpMethods.IsGet(request.Method) && suffix == "/catalog") {
            await models.GetCatalogAsync(context);
        } else if (HttpMethods.IsPost(request.Method) && suffix == "/responses") {
            if (responses is null) {
                await GatewayError.NotConfigured.SendAsync(context);
                return;
            }
            await responses.PostAsync(context);
        } else if (searches is null) {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        } else if (nativeEnabled && HttpMethods.IsPost(request.Method) && suffix == "/alpha/search") {
            await searches.PostAsync(context, mcp: false);
        } else if (HttpMethods.IsPost(request.Method) && suffix == "/mcp") {
            await searches.PostAsync(context, mcp: true);
        } else if (HttpMethods.IsGet(request.Method) && suffix == "/mcp") {
            // отдельный поток уведомлений сервера в этом варианте MCP отсутствует
            context.Response.Headers.Allow = "POST";
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        } else {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        }
    }
}
