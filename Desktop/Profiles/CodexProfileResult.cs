namespace Ami.Codex;

internal sealed record CodexProfileResult(string Code, string? PlanId, string[] Changes) {
    public bool Common { get; init; }
    public bool CreatesFile { get; init; }
    public string? Reason { get; init; }
    public string? Connection { get; init; }
    public CodexFieldChange[] Fields { get; init; } = [];
}
