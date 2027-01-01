namespace Ami.Codex;

// только разрешенные для отображения значения
internal sealed record CodexFieldChange(string Name, string Before, string After);
