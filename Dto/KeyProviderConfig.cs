using System.Globalization;

namespace Ami.Dto;

// параметры, которые владелец сверяет до ввода ключа
internal sealed record KeyProviderConfig(string Name, string Address, string? ManualModel) {
    public const string CloudAddress = "https://foundation-models.api.cloud.ru/v1/";
    public const string StudioAddress = "https://api.aistudio.giga.chat/v1/";
    public const int Maximum = 14;

    public static bool IsCustom(string? id) {
        return id is { Length: 37 } && id.StartsWith("user-", StringComparison.Ordinal) &&
            Guid.TryParseExact(id.AsSpan(5), "N", out Guid guid) && guid != Guid.Empty && id == "user-" + guid.ToString("N");
    }

    private static bool Printable(string text) {
        return text.All(c => !char.IsControl(c) && char.GetUnicodeCategory(c) is not
            (UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator));
    }

    public static KeyProviderConfig? Create(string? name, string? address, string? manualModel) {
        string title = name?.Trim() ?? "";
        string url = address?.Trim() ?? "";
        string? model = string.IsNullOrWhiteSpace(manualModel) ? null : manualModel.Trim();
        if (title.Length is 0 or > 64 || !Printable(title) || title.Contains('·') ||
            title.Equals("Cloud.ru", StringComparison.OrdinalIgnoreCase) ||
            title.Equals("Sber AI Studio", StringComparison.OrdinalIgnoreCase) ||
            model is not null && (model.Length > 256 || !Printable(model))) {
            return null;
        }
        // показываем канонический адрес целиком, исключаем параметры и скрытую смену пути
        if (url.Length is 0 or > 512 || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            url.Any(c => !char.IsAsciiLetterOrDigit(c) && !"-._~:/[]".Contains(c)) ||
            url[8..].Split('/').Any(part => part is "." or "..") ||
            !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Host.Length == 0 ||
            uri.HostNameType is UriHostNameType.Unknown or UriHostNameType.Basic || uri.Port < 1 ||
            uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo != "" || uri.Fragment != "" || uri.Query != "") {
            return null;
        }
        string canonical = uri.AbsoluteUri.TrimEnd('/') + "/";
        return canonical.Length <= 512 ? new(title, canonical, model) : null;
    }

    public bool Valid() => this == Create(Name, Address, ManualModel);
}
