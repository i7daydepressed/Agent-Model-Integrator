namespace Ami.Dto;

internal sealed record DashboardModel(
    string Id,
    string Name,
    bool Available,
    bool Verified,
    DateTimeOffset? AnsweredAt,
    string? Error,
    DateTimeOffset? RetryAt,
    bool Search,
    string? Token,
    bool Suspended,
    string? UnavailableReason,
    string? ProbeEffort) {
    public const string ProbeQuestion = "Ответь только числом. Сколько будет 17 + 26?";
}
