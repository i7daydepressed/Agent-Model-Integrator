namespace Ami.Dto;

internal sealed record DashboardProvider(
    string Id,
    string Name,
    string Status,
    DateTimeOffset? RefreshedAt,
    bool Deferred,
    bool KeyRejected,
    DashboardModel[] Models,
    int Total,
    DashboardView View,
    int Pages,
    int Matches,
    int UnknownCount,
    int UnavailableCount,
    string BatchToken = "");
