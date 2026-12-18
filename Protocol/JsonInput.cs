using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ami.Protocol;

internal sealed class JsonSizeException : JsonException;

internal static class JsonInput
{
    private static readonly JsonDocumentOptions Options = new() { MaxDepth = 64, AllowDuplicateProperties = false };
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static JsonObject ParseObject(string text, CancellationToken cancellation)
    {
        return ParseObject(StrictUtf8.GetBytes(text), cancellation);
    }

    public static JsonObject ParseObject(ReadOnlySpan<byte> body, CancellationToken cancellation)
    {
        if (!System.Text.Unicode.Utf8.IsValid(body))
        {
            throw new JsonException();
        }

        // множество коротких элементов может занять гораздо больше памяти, чем исходный текст
        var reader = new Utf8JsonReader(body);
        int tokens = 0;
        while (reader.Read())
        {
            if (++tokens > 200000)
            {
                throw new JsonSizeException();
            }
            if (reader.ValueIsEscaped && reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName)
            {
                // JsonNode откладывает декодирование, а аргументы функций могут уйти клиенту как готовая строка
                _ = reader.GetString();
            }
            if (tokens % 1024 == 0)
            {
                cancellation.ThrowIfCancellationRequested();
            }
        }

        JsonNode? json = JsonNode.Parse(body, documentOptions: Options);
        return json as JsonObject ?? throw new JsonException();
    }
}
