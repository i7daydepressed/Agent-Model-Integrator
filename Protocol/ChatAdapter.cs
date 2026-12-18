using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ami.Protocol;

internal sealed record ChatAdapterOptions(string Alias, string ProviderModel, CacheConvention CacheConvention);

internal sealed record ToolName(string? Namespace, string Name, bool Search = false)
{
    public string WireName => Namespace is null ? Name : Namespace + "__" + Name;
}

internal sealed record PreparedChatRequest(
    byte[] Payload,
    bool Streaming,
    string Alias,
    IReadOnlyDictionary<string, ToolName> Names,
    IReadOnlySet<string> PreviousCalls,
    string ToolChoice,
    string? SelectedTool,
    bool AllowParallelCalls,
    CacheConvention CacheConvention,
    bool WebSearchUnavailable);

internal sealed class RequestValidationException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

internal static class ChatAdapter
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static PreparedChatRequest Prepare(JsonObject request, ChatAdapterOptions options, CancellationToken cancellation)
    {
        try
        {
            var translation = new RequestAdapter(options, cancellation);
            return translation.Translate(request);
        }
        catch (Exception exception) when (exception is InvalidOperationException or JsonException
                                          or ArgumentException or FormatException or OverflowException)
        {
            throw new RequestValidationException("invalid_request");
        }
    }

    public static async Task WriteResponseAsync(
        Stream upstreamSse,
        HttpResponse downstream,
        PreparedChatRequest request,
        CancellationToken deadline,
        CancellationToken disconnected)
    {
        var reply = new ClientReply(downstream, request);
        var parser = new ChatStream(request, reply);
        using var active = CancellationTokenSource.CreateLinkedTokenSource(deadline, disconnected);
        CancellationToken cancellation = active.Token;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            await reply.BeginAsync(cancellation);
            await parser.ReadAsync(upstreamSse, cancellation);
        }
        catch (OperationCanceledException) when (disconnected.IsCancellationRequested)
        {
            downstream.HttpContext.Abort();
        }
        catch (ReplyWriteException) when (downstream.HasStarted || reply.AttemptedWrite)
        {
            // после ошибки записи граница кадра может быть потеряна
            downstream.HttpContext.Abort();
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException or IOException
                                          or JsonException or ArgumentException or FormatException
                                          or OverflowException or OperationCanceledException)
        {
            if (!downstream.HasStarted)
            {
                if (exception is OperationCanceledException)
                {
                    throw;
                }
                throw new InvalidDataException("upstream_stream");
            }

            // прежний срок мог истечь, для единственного финала даем короткий срок записи
            using var failure = CancellationTokenSource.CreateLinkedTokenSource(disconnected);
            failure.CancelAfter(TimeSpan.FromMilliseconds(250));
            try
            {
                await reply.FailAsync(exception is OperationCanceledException, failure.Token);
            }
            catch (ReplyWriteException)
            {
                downstream.HttpContext.Abort();
            }
        }
    }
}
