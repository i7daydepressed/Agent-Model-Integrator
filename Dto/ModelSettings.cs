using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ami.Dto;

// настройки одной пары провайдер и модель, без ключа и адреса
internal sealed record ModelSettings(
    int? Window,
    int? Threshold,
    string Mode,
    bool Enabled = true,
    string[]? Applications = null,
    string Note = "",
    string MenuName = "",
    bool ShowProvider = true) {
    public const int MaxMenuName = 64;
    public const int MaxNote = 512;

    // старые настройки выдавались только адаптеру Codex
    public bool Includes(string client) => Applications?.Contains(client, StringComparer.Ordinal)
        ?? client == DashboardApplication.Codex;

    public bool Equals(ModelSettings? other) =>
        other is not null && (Window, Threshold, Mode, Enabled, Note) ==
            (other.Window, other.Threshold, other.Mode, other.Enabled, other.Note) &&
        MenuName == other.MenuName && ShowProvider == other.ShowProvider &&
        (Applications ?? [DashboardApplication.Codex]).SequenceEqual(other.Applications ?? [DashboardApplication.Codex]);

    public override int GetHashCode() => HashCode.Combine(Window, Threshold, Mode, Enabled, Note, MenuName, ShowProvider);

    public const int ContextPercent = 95;
    public static int Effective(int window) => (int)((long)window * ContextPercent / 100);

    public static bool ValidMenuName(string? value) {
        return value is { Length: <= MaxMenuName } && !value.Any(c => char.IsControl(c) ||
            char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format or
                System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator);
    }

    public bool IsValid() {
        return ValidMenuName(MenuName) && Note is { Length: <= MaxNote } && !Note.Contains('\0') &&
            (Applications is null || Applications.Length <= 64 &&
                Applications.All(id => id is { Length: > 0 and <= 64 } &&
                    id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) &&
                Applications.Distinct(StringComparer.Ordinal).Count() == Applications.Length) &&
            Mode is "default" or "text" or "tools" &&
            Window is null or >= 2 && (Threshold is null || Window.HasValue && Threshold > 0 && Threshold <= Effective(Window.Value));
    }

    public string Command(string token) => "model-" + token + "-" + JsonSerializer.Serialize(this, Format);

    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web) {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static ModelSettings? Parse(string data) {
        try {
            var settings = JsonSerializer.Deserialize<ModelSettings>(data, Format);
            return settings?.IsValid() == true ? settings : null;
        } catch (JsonException) {
            return null;
        }
    }
}
