using System.Security.Cryptography;
using System.Text;
using Ami.Configuration;
using Ami.Services;
using Microsoft.AspNetCore.Http.Features;

namespace Ami.Api;

internal sealed class LocalEndpoints(
    LocalAddress address,
    byte[] catalog,
    Gateway gateway,
    CancellationToken stopping)
{
    private readonly byte[] prefix = Encoding.ASCII.GetBytes(address.Prefix);

    public async Task HandleAsync(HttpContext context)
    {
        HttpRequest request = context.Request;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        if (request.Host.Value != address.Authority || request.Headers.ContainsKey("Origin"))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // сравниваем исходный путь до декодирования и нормализации адреса сервером
        string? raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (raw is null || raw.Length <= prefix.Length ||
            !CryptographicOperations.FixedTimeEquals(prefix, Encoding.ASCII.GetBytes(raw[..prefix.Length])))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        string suffix = raw[prefix.Length..];
        if (HttpMethods.IsGet(request.Method) && suffix == "/health")
        {
            await context.Response.WriteAsJsonAsync(new { ready = true }, context.RequestAborted);
        }
        else if (HttpMethods.IsGet(request.Method) &&
                 (suffix == "/models" || suffix.StartsWith("/models?", StringComparison.Ordinal)))
        {
            context.Response.ContentType = "application/json";
            context.Response.ContentLength = catalog.Length;
            await context.Response.Body.WriteAsync(catalog, context.RequestAborted);
        }
        else if (HttpMethods.IsPost(request.Method) && suffix == "/responses")
        {
            await gateway.RespondAsync(context, stopping);
        }
        else
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        }
    }
}
