using System.Buffers;
using Ami.Exceptions;

namespace Ami.Mappers;

internal sealed class LimitedToolBuffer(int maximumToolsBytes) : IBufferWriter<byte> {
    private readonly ArrayBufferWriter<byte> buffer = new();
    private int limit;
    public int WrittenCount => buffer.WrittenCount;

    public void Reset(int maximumBytes) {
        limit = maximumBytes;
        buffer.ResetWrittenCount();
    }

    public void Advance(int count) {
        if (count > limit - buffer.WrittenCount) {
            throw RequestValidationException.ToolsLimit();
        }
        buffer.Advance(count);
    }

    public Memory<byte> GetMemory(int sizeHint = 0) {
        CheckReservation(sizeHint);
        return buffer.GetMemory(sizeHint);
    }

    public Span<byte> GetSpan(int sizeHint = 0) {
        CheckReservation(sizeHint);
        return buffer.GetSpan(sizeHint);
    }

    private void CheckReservation(int sizeHint) {
        // сериализатор резервирует место с запасом на экранирование
        if (sizeHint > 6 * maximumToolsBytes + 4096 || limit <= buffer.WrittenCount) {
            throw RequestValidationException.ToolsLimit();
        }
    }
}
