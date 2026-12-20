using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Ami.Dto;

namespace Ami.Mappers;

internal static class SearchSourceMapper {
    public const int MaxExcerptLength = 4_000;

    public static SearchSource Parse(JsonObject result, int excerptLimit = MaxExcerptLength) {
        ArgumentOutOfRangeException.ThrowIfLessThan(excerptLimit, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(excerptLimit, MaxExcerptLength);
        if (result.ContainsKey("isError") && (bool?)result["isError"] != false ||
            result["content"] is not JsonArray { Count: 1 } entries ||
            entries[0] is not JsonObject item || (string?)item["type"] != "text" ||
            item["text"]?.GetValue<string>() is not string text) {
            throw new InvalidDataException();
        }

        // не связываем чужой отрывок с единственной ссылкой в метаданных
        using var reader = new StringReader(text);
        string title = ReadField(reader, "Title: ");
        string url = ReadField(reader, "URL: ");
        if (!IsSourceUrl(url) || title.Length > 300 || HasHiddenCharacters(title)) {
            throw new InvalidDataException();
        }

        string? field = reader.ReadLine();
        if (field?.StartsWith("Published: ", StringComparison.Ordinal) == true) {
            field = reader.ReadLine();
        }
        if (field?.StartsWith("Author: ", StringComparison.Ordinal) == true) {
            field = reader.ReadLine();
        }
        if (field != "Highlights:") {
            throw new InvalidDataException();
        }
        string excerpt = reader.ReadToEnd().Trim();
        if (excerpt.Length == 0 || HasAnotherSource(excerpt)) {
            throw new InvalidDataException();
        }
        if (excerpt.Length > excerptLimit) {
            // оставляем место для многоточия и не разрываем пару UTF-16
            int end = excerptLimit - 1;
            if (char.IsHighSurrogate(excerpt[end - 1])) {
                end--;
            }
            excerpt = excerpt[..end] + "…";
        }
        return new SearchSource(title, url, excerpt);
    }

    private static bool HasAnotherSource(string excerpt) {
        // проверяем все поле до обрезки, чтобы не пропустить вторую карточку за границей отрывка
        foreach (ReadOnlySpan<char> line in excerpt.AsSpan().EnumerateLines()) {
            ReadOnlySpan<char> field = line.TrimStart();
            if (field.StartsWith("Title:", StringComparison.OrdinalIgnoreCase) ||
                field.StartsWith("URL:", StringComparison.OrdinalIgnoreCase) ||
                field.StartsWith("Highlights:", StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
        }
        return false;
    }

    private static string ReadField(StringReader reader, string prefix) {
        string? line = reader.ReadLine();
        if (line is null || !line.StartsWith(prefix, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(line[prefix.Length..])) {
            throw new InvalidDataException();
        }
        return line[prefix.Length..];
    }

    private static bool HasHiddenCharacters(string text) {
        // адрес и заголовок выводятся в одной строке, без скрытой смены направления текста
        foreach (Rune character in text.EnumerateRunes()) {
            UnicodeCategory category = Rune.GetUnicodeCategory(character);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) {
                return true;
            }
        }
        return false;
    }

    private static bool IsSourceUrl(string url) {
        if (url.Length > 2048 || url.Any(char.IsWhiteSpace) || HasHiddenCharacters(url) ||
            url.IndexOfAny(['\\', '"', '<', '>', '@']) >= 0 ||
            !url.StartsWith("https://", StringComparison.Ordinal) ||
            !Uri.TryCreate(url, UriKind.Absolute, out Uri? address)) {
            return false;
        }
        string host = address.IdnHost.TrimEnd('.');
        return address.IsDefaultPort && address.UserInfo.Length == 0 &&
            address.HostNameType == UriHostNameType.Dns && host.Contains('.') &&
            !host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) &&
            !host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) &&
            !host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase);
    }
}
