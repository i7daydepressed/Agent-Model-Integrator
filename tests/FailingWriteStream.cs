namespace Ami.Tests;

internal sealed class FailingWriteStream : MemoryStream {
    public int Attempts { get; private set; }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default) {
        Attempts++;
        if (Attempts == 1) {
            throw new NotSupportedException("fixture-write");
        }
        return base.WriteAsync(buffer, cancellation);
    }
}
