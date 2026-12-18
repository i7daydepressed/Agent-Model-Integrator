using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;

namespace Ami.Protocol;

internal static class ServerEvents
{
    private const int MaximumEventBytes = 1024 * 1024;
    private const long MaximumStreamBytes = 32L * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static async IAsyncEnumerable<string> ReadAsync(
        Stream source,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        byte[] buffer = new byte[16 * 1024];
        var line = new ArrayBufferWriter<byte>();
        var eventData = new StringBuilder();
        bool hasData = false;
        bool firstLine = true;
        bool afterCarriageReturn = false;
        long received = 0;
        int eventBytes = 0;

        while (true)
        {
            int count = await source.ReadAsync(buffer, cancellation);
            if (count == 0 || (received += count) > MaximumStreamBytes)
            {
                // завершение соединения до явного [DONE] не подтверждает ответ модели
                throw new InvalidDataException("upstream_stream");
            }
            int position = 0;
            while (position < count)
            {
                cancellation.ThrowIfCancellationRequested();
                if (afterCarriageReturn)
                {
                    // CR и LF одной границы могут попасть в разные чтения
                    afterCarriageReturn = false;
                    if (buffer[position] == '\n')
                    {
                        position++;
                        if (eventBytes > 0 && ++eventBytes > MaximumEventBytes)
                        {
                            throw new InvalidDataException("upstream_stream");
                        }
                        continue;
                    }
                }

                int offset = buffer.AsSpan(position, count - position).IndexOfAny((byte)'\r', (byte)'\n');
                int length = offset < 0 ? count - position : offset;
                eventBytes += length + (offset < 0 ? 0 : 1);
                if (eventBytes > MaximumEventBytes)
                {
                    throw new InvalidDataException("upstream_stream");
                }
                line.Write(buffer.AsSpan(position, length));
                position += length;
                if (offset < 0)
                {
                    break;
                }

                afterCarriageReturn = buffer[position++] == '\r';
                // https://html.spec.whatwg.org/multipage/server-sent-events.html#interpreting-an-event-stream
                string decoded = StrictUtf8.GetString(line.WrittenSpan);
                line.ResetWrittenCount();
                if (firstLine && decoded.StartsWith('\uFEFF'))
                {
                    decoded = decoded[1..];
                }
                firstLine = false;
                if (decoded.Length > 0)
                {
                    hasData = AppendDataLine(decoded, eventData, hasData);
                    continue;
                }

                eventBytes = 0;
                if (hasData)
                {
                    yield return eventData.ToString();
                    eventData.Clear();
                    hasData = false;
                }
            }
        }
    }

    private static bool AppendDataLine(string decoded, StringBuilder data, bool hasData)
    {
        int colon = decoded.IndexOf(':');
        ReadOnlySpan<char> prefix = colon < 0 ? decoded.AsSpan() : decoded.AsSpan(0, colon);
        ReadOnlySpan<char> value = colon < 0 ? ReadOnlySpan<char>.Empty : decoded.AsSpan(colon + 1);
        if (!value.IsEmpty && value[0] == ' ')
        {
            value = value[1..];
        }
        // даже при HTTP 200 событие ошибки может содержать поля обычной дельты
        if (prefix.SequenceEqual("event") && !value.IsEmpty && !value.SequenceEqual("message"))
        {
            throw new InvalidDataException("upstream_stream");
        }
        if (!prefix.SequenceEqual("data"))
        {
            return hasData;
        }
        if (hasData)
        {
            data.Append('\n');
        }
        data.Append(value);
        return true;
    }
}
