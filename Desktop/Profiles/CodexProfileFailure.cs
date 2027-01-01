namespace Ami.Codex;

internal sealed class CodexProfileFailure(string code, string? reason = null, bool common = false) : Exception {
    public string Code { get; } = code;
    public string? Reason { get; } = reason;
    public bool Common { get; } = common;
}
