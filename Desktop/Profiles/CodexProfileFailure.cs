namespace Ami.Codex;

internal sealed class CodexProfileFailure(string code) : Exception {
    public string Code { get; } = code;
}
