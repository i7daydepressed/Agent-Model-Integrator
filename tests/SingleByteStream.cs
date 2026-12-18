namespace Ami.Tests;

internal sealed class SingleByteStream(byte[] bytes) : MemoryStream(bytes) {
    public override ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellation = default) {
        return base.ReadAsync(destination[..1], cancellation);
    }
}
