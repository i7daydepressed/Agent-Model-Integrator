using System.Text.Json;
using Ami.Dto;
using Ami.Exceptions;
using Ami.Streaming;

namespace Ami.Mappers;

internal static class ChatResponseMapper {
    public static async Task WriteResponseAsync(
        Stream upstreamSse,
        HttpResponse downstream,
        PreparedChatRequest request,
        CancellationToken deadline,
        CancellationToken disconnected) {
        var reply = new ClientReply(downstream, request);
        var parser = new ChatStream(request, reply);
        using var active = CancellationTokenSource.CreateLinkedTokenSource(deadline, disconnected);
        CancellationToken cancellation = active.Token;
        try {
            cancellation.ThrowIfCancellationRequested();
            await reply.BeginAsync(cancellation);
            await parser.ReadAsync(upstreamSse, cancellation);
        } catch (OperationCanceledException) when (disconnected.IsCancellationRequested) {
            downstream.HttpContext.Abort();
        } catch (ReplyWriteException) when (downstream.HasStarted || reply.AttemptedWrite) {
            // после ошибки записи граница кадра может быть потеряна
            downstream.HttpContext.Abort();
        } catch (Exception exception) when (
            exception is InvalidDataException or InvalidOperationException or IOException
            or JsonException or ArgumentException or FormatException
            or OverflowException or OperationCanceledException) {
            if (!downstream.HasStarted) {
                if (exception is OperationCanceledException) {
                    throw;
                }
                throw new InvalidDataException("upstream_stream");
            }

            // прежний срок мог истечь, для единственного финала даем короткий срок записи
            using var failure = CancellationTokenSource.CreateLinkedTokenSource(disconnected);
            failure.CancelAfter(TimeSpan.FromMilliseconds(250));
            try {
                await reply.FailAsync(exception is OperationCanceledException, failure.Token);
            } catch (ReplyWriteException) {
                downstream.HttpContext.Abort();
            }
        }
    }
}
