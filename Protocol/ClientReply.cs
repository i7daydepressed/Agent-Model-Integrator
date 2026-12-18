using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ami.Protocol;

internal sealed class ReplyWriteException(Exception inner) : IOException("downstream_write", inner);

internal sealed class ClientReply(HttpResponse response, PreparedChatRequest request)
{
    private readonly string id = "resp_" + Guid.NewGuid().ToString("N");
    private readonly long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private int sequence;
    private bool terminalSent;
    public bool AttemptedWrite { get; private set; }

    public async Task BeginAsync(CancellationToken cancellation)
    {
        if (!request.Streaming)
        {
            return;
        }
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-store";
        Dictionary<string, object?> initial = Snapshot("in_progress", [], null);
        await SendAsync("created", new() { ["response"] = initial }, cancellation);
    }

    private Dictionary<string, object?> Snapshot(string status, IReadOnlyList<JsonObject> output, ClientUsage? usage)
    {
        Dictionary<string, object>? counters = null;
        if (usage is not null)
        {
            counters = new Dictionary<string, object>
            {
                ["input_tokens"] = usage.Input,
                ["output_tokens"] = usage.Output,
                ["total_tokens"] = usage.Total,
                ["input_tokens_details"] = new { cached_tokens = usage.Cached }
            };

            // детализация уже входит в число выходных токенов
            if (usage.Reasoning is long reasoning)
            {
                counters["output_tokens_details"] = new { reasoning_tokens = reasoning };
            }
        }
        return new Dictionary<string, object?>
        {
            ["id"] = id,
            ["object"] = "response",
            ["model"] = request.Alias,
            ["created_at"] = created,
            ["status"] = status,
            ["output"] = output,
            ["usage"] = counters
        };
    }

    public async Task SendAsync(string name, Dictionary<string, object?> fields, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!request.Streaming)
        {
            return;
        }

        fields["type"] = "response." + name;
        fields["sequence_number"] = sequence;
        string data = JsonSerializer.Serialize(fields, ChatAdapter.Json);
        string frame = "data: " + data + "\n\n";
        await WriteAsync(frame, cancellation);
        sequence++;
    }

    public async Task CompleteAsync(
        string status, IReadOnlyList<JsonObject> output, ClientUsage? usage, CancellationToken cancellation)
    {
        Dictionary<string, object?> body = Snapshot(status, output, usage);
        if (status == "incomplete")
        {
            body["incomplete_details"] = new { reason = "max_output_tokens" };
        }
        await FinishAsync(status, body, cancellation);
    }

    public async Task FailAsync(bool timeout, CancellationToken cancellation)
    {
        // даже при ошибке второй команды первая не должна попасть в итог
        Dictionary<string, object?> body = Snapshot("failed", [], null);
        body["error"] = new
        {
            code = timeout ? "upstream_timeout" : "upstream_error",
            message = timeout ? "Время ожидания модели истекло." : "Не удалось получить корректный ответ модели."
        };
        try
        {
            await FinishAsync("failed", body, cancellation);
        }
        catch (OperationCanceledException exception)
        {
            throw new ReplyWriteException(exception);
        }
    }

    private async Task FinishAsync(string status, Dictionary<string, object?> body, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (terminalSent)
        {
            return;
        }
        if (request.Streaming)
        {
            await SendAsync(status, new() { ["response"] = body }, cancellation);
        }
        else
        {
            response.ContentType = "application/json; charset=utf-8";
            response.Headers.CacheControl = "no-store";
            string data = JsonSerializer.Serialize(body, ChatAdapter.Json);
            await WriteAsync(data, cancellation);
        }
        terminalSent = true;
    }

    private async Task WriteAsync(string data, CancellationToken cancellation)
    {
        // проверяем срок до начала кадра, чтобы ошибка чтения еще могла получить финал
        cancellation.ThrowIfCancellationRequested();
        AttemptedWrite = true;
        try
        {
            await response.WriteAsync(data, cancellation);
            await response.Body.FlushAsync(cancellation);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException)
        {
            throw new ReplyWriteException(exception);
        }
    }
}
