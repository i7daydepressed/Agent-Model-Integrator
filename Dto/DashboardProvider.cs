namespace Ami.Dto;

internal sealed record DashboardProvider(
    string Id,
    string Name,
    string Status,
    DateTimeOffset? RefreshedAt,
    bool Deferred,
    bool KeyRejected,
    DashboardModel[] Models,
    int Total);
