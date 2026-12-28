namespace Ami.Codex;

internal sealed record CodexProfileFile(CodexFileIdentity Identity, byte[] Bytes) {
    public bool SameAs(CodexProfileFile? other) {
        return other is not null && Identity == other.Identity && Bytes.AsSpan().SequenceEqual(other.Bytes);
    }

    public static bool Equal(CodexProfileFile? first, CodexProfileFile? second) {
        return first is null ? second is null : first.SameAs(second);
    }
}
