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
        var options = new JsonDocumentOptions { MaxDepth = 64, AllowDuplicateProperties = false };
        try
        {
            // множество коротких элементов может занять гораздо больше памяти, чем исходный текст
            var reader = new Utf8JsonReader(body);
            int tokens = 0;
            while (reader.Read())
            {
                if (++tokens > 200000)
                {
                    throw new RequestValidationException("request_too_large");
                }
                if (tokens % 1024 == 0)
                {
                    cancellation.ThrowIfCancellationRequested();
                }
            }

            JsonNode? json = JsonNode.Parse(body, documentOptions: options);
            if (json is not JsonObject request)
            {
                throw new RequestValidationException("invalid_request");
            }
            return request;
        }
        catch (JsonException)
        {
            throw new RequestValidationException("invalid_request");
        }
    }
}
