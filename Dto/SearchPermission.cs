namespace Ami.Dto;

internal sealed record SearchPermission(
    string Mode,
    string QueryHash,
    DateTimeOffset ExpiresAt,
    Guid Id,
    bool Claimed);
