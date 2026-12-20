namespace Ami.Tests;

internal sealed class SingleByteStream(byte[] bytes, Action? beforeRead = null) : MemoryStream(bytes) {
    public override ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellation = default) {
        beforeRead?.Invoke();
        return base.ReadAsync(destination[..1], cancellation);
    }
}
