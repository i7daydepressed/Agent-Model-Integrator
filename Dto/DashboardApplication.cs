namespace Ami.Dto;

// идентификаторы клиентов сохраняются независимо от текста в окне
internal sealed record DashboardApplication(string Id, string Name) {
    public const string Codex = "codex";
    public static IReadOnlyList<DashboardApplication> Registered { get; } = [new(Codex, "Codex")];
}
