using System.Text.Json;
using Ami.Dto;
using Ami.Exceptions;
using Ami.Streaming;

namespace Ami.Mappers;

internal static class ChatResponseMapper {
    public static async Task<bool> WriteResponseAsync(
        Stream upstreamSse,
        HttpResponse downstream,
        PreparedChatRequest request,
        CancellationToken deadline,
        CancellationToken interrupted,
        Action<System.Text.Json.Nodes.JsonObject>? onCall = null) {
        var reply = new ClientReply(downstream, request);
        var parser = new ChatStream(request, reply, onCall);
        try {
            deadline.ThrowIfCancellationRequested();
            await reply.BeginAsync(deadline);
            await parser.ReadAsync(upstreamSse, deadline);
            return true;
        } catch (Exception) when (interrupted.IsCancellationRequested) {
            downstream.HttpContext.Abort();
        } catch (ReplyWriteException) {
            // после ошибки записи граница кадра может быть потеряна
            downstream.HttpContext.Abort();
        } catch (Exception exception) when (
            exception is InvalidDataException or InvalidOperationException or IOException
            or JsonException or ArgumentException or FormatException
            or OverflowException or OperationCanceledException) {
            if (!downstream.HasStarted) {
                if (exception is OperationCanceledException or ProviderReplyException) {
                    throw;
                }
                throw new InvalidDataException("upstream_stream");
            }

            // прежний срок мог истечь, для единственного финала даем короткий срок записи
            using var failure = CancellationTokenSource.CreateLinkedTokenSource(interrupted);
            failure.CancelAfter(TimeSpan.FromMilliseconds(250));
            try {
                await reply.FailAsync(
                    exception is OperationCanceledException,
                    failure.Token,
                    exception as ProviderReplyException);
            } catch (ReplyWriteException) {
                downstream.HttpContext.Abort();
            }
        }
        return false;
    }
}
