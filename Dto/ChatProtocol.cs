namespace Ami.Dto;

internal sealed record ChatProtocol(
    int MaximumBodyBytes = 12 * 1024 * 1024,
    bool RequireCallContent = false,
    bool CheckResponseIdentity = false,
    bool SendParallelRestriction = false) {
    public static readonly ChatProtocol Default = new();
}
