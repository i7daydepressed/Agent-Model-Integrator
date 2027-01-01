using System.Globalization;

namespace Ami.Codex;

// одна подпись для предпросмотра в AMI и меню клиента
internal static class CodexModelLabel {
    public static string Format(
        string providerId,
        string providerName,
        string modelId,
        string modelName,
        bool sharedName,
        bool textOnly,
        string menuName,
        bool showProvider) {
        string provider = providerId switch {
            "cloudru" => "Cloud.ru",
            "sber" => "Sber AI Studio",
            _ => SafeLabel(providerName, "Провайдер")
        };
        string prefix = showProvider ? provider + " · " : "";
        if (!string.IsNullOrWhiteSpace(menuName)) {
            return prefix + menuName.Trim();
        }
        string label = SafeLabel(modelName, SafeLabel(modelId, "Модель"));
        if (sharedName) {
            label = SafeLabel(modelId, label);
        }
        return prefix + label + (textOnly ? " · только текст" : "");
    }

    private static string SafeLabel(string? value, string fallback) {
        string label = value?.Trim() ?? "";
        if (label.Length is 0 or > 160 || label.Any(character =>
            char.IsControl(character) || char.GetUnicodeCategory(character) is
                UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)) {
            return fallback;
        }

        return label;
    }
}
