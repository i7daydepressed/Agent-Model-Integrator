using System.Text.Json;
using System.Text.Json.Nodes;
using Ami.Configuration;
using Ami.Protocol;

namespace Ami.Api;

internal static class RequestBody
{
    public static async Task<JsonObject> ReadAsync(HttpRequest request, CancellationToken cancellation)
    {
        if (request.ContentLength > GatewaySettings.MaximumRequestBytes)
        {
            throw new RequestValidationException("request_too_large");
        }
        if (request.ContentLength is not > 0 || request.Headers.ContainsKey("Content-Encoding"))
        {
            throw new RequestValidationException("invalid_request");
        }

        byte[] body = new byte[(int)request.ContentLength.Value];
        await request.Body.ReadExactlyAsync(body, cancellation);
        return Parse(body, cancellation);
    }

    internal static JsonObject Parse(ReadOnlySpan<byte> body, CancellationToken cancellation)
    {
        try
        {
            return JsonInput.ParseObject(body, cancellation);
        }
        catch (JsonSizeException)
        {
            throw new RequestValidationException("request_too_large");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            throw new RequestValidationException("invalid_request");
        }
    }
}
