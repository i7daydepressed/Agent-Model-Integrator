using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ami.Api;
using Ami.Clients;
using Ami.Serialization;

namespace Ami.Mappers;

internal static class ProviderErrorMapper {
    private const int MaximumBytes = 8192;

    public static async Task<GatewayError> ReadAsync(
        HttpResponseMessage response,
        IModelProvider? provider,
        CancellationToken cancellation) {
        int status = (int)response.StatusCode;
        if (provider is null || status is not (429 or 502 or 503)) {
            return GatewayError.Provider(status, provider is not null);
        }

        string? code = provider is SberAiStudioProvider
            ? await StudioCodeAsync(response.Content, cancellation)
            : null;
        if (status == (int)HttpStatusCode.TooManyRequests) {
            return Limit(response, code);
        }

        // для 5xx не предлагаем клиенту автоматически воспроизводить POST с неизвестным исходом
        return (status, code) switch {
            (503, "service_overloaded") => new(503, "provider_overloaded",
                "Сервис провайдера перегружен. Повторите запрос позже вручную."),
            (503, "service_unavailable" or "state_unavailable") or (502, "upstream_error") =>
                new(status, "provider_unavailable", "Сервис временно недоступен. Повторите запрос вручную через минуту."),
            _ => GatewayError.Provider(status, managed: true)
        };
    }

    private static GatewayError Limit(HttpResponseMessage response, string? code) {
        if (code == "quota_exceeded") {
            return new(429, "provider_limit", "Исчерпана квота провайдера. Уточните срок её обновления.");
        }

        string reason = code switch {
            "rate_limit_exceeded" => "Сбер ограничил частоту запросов пользователя.",
            "owner_concurrency_exceeded" => "Дождитесь завершения других запросов этого пользователя.",
            "key_concurrency_exceeded" => "Дождитесь завершения других запросов с этим ключом.",
            "concurrency_limit_exceeded" => "Дождитесь завершения других операций.",
            _ => "Провайдер ограничил запросы."
        };
        // минута по умолчанию относится только к явно названному ограничению частоты AI Studio
        int? missing = code == "rate_limit_exceeded" ? 60 : null;
        int? seconds = RetryAfterPolicy.Read(response.Headers, DateTimeOffset.UtcNow, missing);
        string advice = seconds is null
            ? "Время ожидания неизвестно. Повторите запрос позже вручную."
            : $"Повтор возможен через {seconds} с.";
        return new GatewayError(429, "provider_limit", $"{reason} {advice}", seconds);
    }

    private static async Task<string?> StudioCodeAsync(HttpContent content, CancellationToken cancellation) {
        if (content.Headers.ContentLength > MaximumBytes ||
            !string.Equals(content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)) {
            return null;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(500));
        try {
            // https://github.com/dotnet/runtime/blob/e90aefe1c96f1632dd6892fb72fc179ef60d64a6/src/libraries/System.Net.Http/src/System/Net/Http/HttpContent.cs#L467-L510
            await content.LoadIntoBufferAsync(MaximumBytes, timeout.Token);
            byte[] bytes = await content.ReadAsByteArrayAsync(timeout.Token);
            JsonObject body = JsonInput.ParseObject(bytes, timeout.Token);
            return body["error"] is JsonObject error && error["code"] is JsonValue value &&
                value.TryGetValue(out string? code) ? code : null;
        } catch (Exception error) when (error is HttpRequestException or IOException or JsonException or
            InvalidOperationException or ArgumentException or OperationCanceledException) {
            // код HTTP уже известен, детали необязательны
            return null;
        }
    }
}
