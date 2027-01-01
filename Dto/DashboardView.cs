using System.Text.Json;

namespace Ami.Dto;

// фильтр одного подключения передается только по каналу окна и службы
internal sealed record DashboardView(
    string ProviderId,
    string Query = "",
    string Filter = "all",
    bool Unknown = true,
    bool Unavailable = true,
    int Page = 0,
    bool WithNotes = false) {
    public const int MaxQuery = 200;

    public string Command() => "view-" + JsonSerializer.Serialize(this, JsonSerializerOptions.Web);

    public bool IsValid() {
        return ProviderId is { Length: > 0 and <= 128 } && Query is { Length: <= MaxQuery } &&
            !Query.Any(char.IsControl) && Page >= 0 && Filter is "all" or "available" or "unknown" or "unavailable" or "enabled" or "disabled";
    }

    public static DashboardView? Parse(string command) {
        if (command.Length > 4096 || !command.StartsWith("view-", StringComparison.Ordinal)) {
            return null;
        }

        try {
            var view = JsonSerializer.Deserialize<DashboardView>(command.AsSpan(5), JsonSerializerOptions.Web);
            return view?.IsValid() == true ? view : null;
        } catch (JsonException) {
            return null;
        }
    }
}
