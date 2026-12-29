using System.Text.Json;
using Ami.Dto;
using Ami.Exceptions;

namespace Ami.Api;

internal sealed record GatewayError(int Status, string Code, string Message, int? RetryAfterSeconds = null) {
    public static GatewayError FromInput(string code) {
        return code switch {
            "unsupported_model" => new(400, code, "Выберите модель из каталога AMI."),
            "unsupported_capability" => new(400, code, "Выбранная модель не поддерживает инструменты в запросе или истории."),
            "web_search_unavailable" => new(400, code,
                "Встроенный веб-поиск для этой модели недоступен. Запрос не отправлен."),
            "inline_tools_limit" => new(400, code,
                "Описания инструментов превышают 262 144 байта. Проверьте каталог и поиск инструментов в новом чате. Запрос не отправлен."),
            "request_too_large" => new(413, code, "Превышен предел размера или сложности запроса."),
            "adapter_override" => new(400, code, "Адрес и учётные данные задаются на стороне AMI."),
            _ => new(400, "invalid_request", "Проверьте формат запроса, историю и результаты вызовов инструментов.")
        };
    }

    public static GatewayError Selection(SelectionError error) {
        return error switch {
            SelectionError.NotConfigured => NotConfigured,
            SelectionError.UnknownModel => FromInput("unsupported_model"),
            SelectionError.AmbiguousModel => new(400, "ambiguous_selection", "Укажите одну модель и один уровень усилия."),
            SelectionError.AccessDenied => new(403, "provider_access", "Нет доступа к выбранной модели."),
            SelectionError.UnsupportedEffort => new(400, "unsupported_effort", "Выберите доступный для модели уровень усилия."),
            SelectionError.UnsupportedCapability => new(400, "unsupported_capability", "Возможность не подтверждена для этой модели."),
            _ => new(503, "catalog_unavailable", "Каталог выбранного подключения недоступен. Обновите его в AMI.")
        };
    }

    public static GatewayError Provider(int status, bool managed = false) {
        return status switch {
            401 when managed => new(401, "provider_auth", "Проверьте ключ в настройках выбранного подключения AMI."),
            401 => new(401, "provider_auth", "Проверьте ключ Cloud.ru и пересоздайте контейнер."),
            403 when managed => new(403, "provider_access", "Проверьте доступ выбранного подключения к модели."),
            400 or 422 when managed => new(status, "provider_request", "Провайдер отклонил запрос. Проверьте историю и инструменты."),
            429 when managed => new(429, "provider_limit", "Проверьте квоту и частоту запросов выбранного провайдера."),
            403 => new(403, "provider_access", "Проверьте доступ ключа Cloud.ru к модели."),
            400 or 422 => new(status, "provider_request", "Cloud.ru отклонил формат запроса. Проверьте историю и инструменты."),
            429 => new(429, "provider_limit", "Проверьте квоту и частоту запросов в Cloud.ru."),
            _ => new(502, "provider_error", "Не удалось получить корректный ответ модели.")
        };
    }

    public static GatewayError FromException(Exception error) {
        return error switch {
            RequestValidationException validation => FromInput(validation.Code),
            BadHttpRequestException bad when bad.StatusCode == 413 => FromInput("request_too_large"),
            BadHttpRequestException or EndOfStreamException => FromInput("invalid_request"),
            OperationCanceledException => new(504, "timeout", "Истекло время ожидания ответа."),
            ProviderReplyException failure => new(502, "provider_error", failure.PublicReason),
            HttpRequestException or IOException or InvalidDataException => Provider(502),
            _ => new(500, "gateway_error", "AMI не удалось обработать запрос.")
        };
    }

    public static readonly GatewayError NotConfigured = new(
        503, "provider_not_configured", "Нет подключённого провайдера. Запрос не отправлен.");

    public static readonly GatewayError Busy = new(429, "busy", "Очередь AMI заполнена. Повторите запрос позже.");

    public async Task SendAsync(HttpContext context) {
        if (context.Response.HasStarted || context.RequestAborted.IsCancellationRequested) {
            context.Abort();
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        context.Response.StatusCode = Status;
        if (Status == 429 && RetryAfterSeconds is int seconds) {
            context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        var body = new { error = new { code = Code, type = "gateway_error", message = "AMI. " + Message } };
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(body);
        await JsonResponseWriter.WriteAsync(context, data, timeout.Token);
    }
}
