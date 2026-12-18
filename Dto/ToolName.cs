namespace Ami.Dto;

internal sealed record ToolName(string? Namespace, string Name, bool Search = false) {
    public string WireName => Namespace is null ? Name : Namespace + "__" + Name;
}
