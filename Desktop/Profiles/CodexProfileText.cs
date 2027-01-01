using System.Collections;
using System.Text;
using System.Text.RegularExpressions;
using Tomlyn;
using Tomlyn.Model;

namespace Ami.Codex;

internal static class CodexProfileText {
    private const string BeginMarker = "# AMI managed provider v1 begin";
    private const string EndMarker = "# AMI managed provider v1 end";
    private const string Provider = "ami";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Regex LocalUrl = new(
        @"\Ahttp://127\.0\.0\.1:(?<port>[1-9][0-9]{3,4})/(?:ami-[0-9a-f]{48}|giga-[0-9a-f]{32}(?:[0-9a-f]{16})?)/v1\z",
        RegexOptions.CultureInvariant);

    public static CodexProfileEdit Build(CodexProfileKind kind, string address, CodexProfileFile? target, CodexProfileFile? common) {
        if (!ValidAddress(address)) {
            throw new CodexProfileFailure("invalid_profile");
        }

        string text = Decode(target);
        TomlTable current = Parse(text);
        if (kind == CodexProfileKind.Cli) {
            try {
                ValidateCommon(Decode(common));
            } catch (CodexProfileFailure failure) {
                throw new CodexProfileFailure(failure.Code, failure.Reason, common: true);
            }
        }
        RejectReservedSettings(current);

        TomlTable? provider = GetProvider(current);
        string newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string updated;
        bool initial = target is null || (kind == CodexProfileKind.Desktop && text.Trim().Length == 0);
        if (provider is null) {
            if (HasMarkers(text)) {
                throw new CodexProfileFailure("conflict", "Есть отметки AMI, но нет раздела [model_providers.ami].");
            }
            if (kind == CodexProfileKind.Cli && target is not null) {
                throw new CodexProfileFailure("conflict",
                    "Файл CLI уже существует. В нём нет управляемого раздела [model_providers.ami]. AMI не заменяет чужой профиль.");
            }

            string addition = ManagedBlock(kind, address, newline);
            if (initial) {
                addition = Defaults(newline) + addition;
            }

            string separator = text.Length == 0 || text.EndsWith('\n') ? "" : newline;
            updated = text + separator + addition;
            VerifyCandidate(kind, address, current, updated, initial);
            string[] changes = initial ? ["create_profile", "add_provider", "initial_selection"] : ["add_provider"];
            return new("not_connected", StrictUtf8.GetBytes(updated), changes);
        }

        string oldAddress = OwnedAddress(kind, provider);
        string oldBlock = FindOwnedBlock(text, kind, oldAddress);
        if (kind == CodexProfileKind.Cli && !HasDefaults(current)) {
            string field = !HasString(current, "model_provider", Provider) ? "model_provider" :
                !HasString(current, "model", "giga4-708b") ? "model" : "model_reasoning_effort";
            throw new CodexProfileFailure("conflict", $"В профиле CLI изменено или отсутствует поле {field}.");
        }

        if (oldAddress == address) {
            return new("connected", null, []);
        }

        string blockNewline = oldBlock.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        updated = text.Replace(oldBlock, ManagedBlock(kind, address, blockNewline), StringComparison.Ordinal);
        VerifyCandidate(kind, address, current, updated, false);
        return new("update_required", StrictUtf8.GetBytes(updated), ["update_provider"]);
    }

    // показываем только известные названия и проверенный локальный порт
    public static string DescribeConnection(CodexProfileFile? file) {
        if (file is null) {
            return "Файл ещё не создан.";
        }
        TomlTable table = Parse(Decode(file));
        string selected = table.TryGetValue("model_provider", out object? value) ? value switch {
            "openai" => "OpenAI",
            "ami" => "AMI",
            "gigachat-4-708b" => "gigachat-4-708b",
            _ => "другой провайдер"
        } : "не задано";
        string connection = "подключение AMI отсутствует";
        if (table.TryGetValue("model_providers", out object? entries) && entries is TomlTable providers) {
            if (providers.TryGetValue(Provider, out object? ami)) {
                connection = "раздел AMI найден" + Endpoint(ami);
            } else if (providers.TryGetValue("gigachat-4-708b", out object? old)) {
                connection = "найдено прежнее подключение gigachat-4-708b" + Endpoint(old);
            }
        }
        return $"В файле выбрано · {selected}. {char.ToUpperInvariant(connection[0])}{connection[1..]}.";

        static string Endpoint(object? entry) {
            if (entry is TomlTable fields && fields.TryGetValue("base_url", out object? field) &&
                field is string url && ValidAddress(url)) {
                return $" · 127.0.0.1:{LocalUrl.Match(url).Groups["port"].Value}";
            }
            return "";
        }
    }

    // состав изменений берем из тех же байтов, которые проверил адаптер
    public static CodexFieldChange[] PreviewFields(CodexProfileFile? target, CodexProfileEdit edit) {
        if (edit.Content is null) {
            return [];
        }
        TomlTable previous = Parse(Decode(target));
        TomlTable next = Parse(StrictUtf8.GetString(edit.Content));
        var changes = new List<CodexFieldChange>();
        if (edit.Changes.Contains("initial_selection")) {
            foreach (string name in new[] { "model_provider", "model", "model_reasoning_effort" }) {
                changes.Add(new(name, "Не задано", (string)next[name]));
            }
        }
        TomlTable? before = GetProvider(previous);
        TomlTable after = GetProvider(next)!;
        foreach ((string field, object value) in after) {
            object? old = null;
            before?.TryGetValue(field, out old);
            if (Equals(old, value)) {
                continue;
            }
            string from = Display(field, old);
            string to = Display(field, value);
            if (from == to && field is "base_url" or "model_catalog_url") {
                to += " (новый путь)";
            }
            changes.Add(new("model_providers.ami." + field, from, to));
        }
        return changes.ToArray();

        static string Display(string field, object? value) {
            if (value is not string text) {
                return "Не задано";
            }
            if (field is "base_url" or "model_catalog_url") {
                string suffix = field == "model_catalog_url" ? "/models" : "";
                string url = text[..(text.Length - suffix.Length)];
                return ValidAddress(url) ? $"127.0.0.1:{LocalUrl.Match(url).Groups["port"].Value}/…/v1{suffix}" : "Скрыто";
            }
            return field is "wire_api" or "name" ? text : "Скрыто";
        }
    }

    private static string Decode(CodexProfileFile? file) {
        try {
            return file is null ? "" : StrictUtf8.GetString(file.Bytes);
        } catch (DecoderFallbackException) {
            throw new CodexProfileFailure("invalid_profile");
        }
    }

    private static TomlTable Parse(string text) {
        try {
            var syntax = Toml.Parse(text);
            if (syntax.HasErrors) {
                throw new CodexProfileFailure("invalid_profile");
            }
            return Toml.ToModel(text);
        } catch (TomlException) {
            throw new CodexProfileFailure("invalid_profile");
        } catch (ArgumentException) {
            throw new CodexProfileFailure("invalid_profile");
        }
    }

    private static void RejectReservedSettings(TomlTable current) {
        if (current.ContainsKey("model_catalog_json")) {
            throw new CodexProfileFailure("conflict", "Поле model_catalog_json задаёт другой каталог моделей.");
        }

        if (current.TryGetValue("profiles", out object? profiles) &&
            (profiles is not TomlTable table || table.ContainsKey(Provider))) {
            throw new CodexProfileFailure("conflict", "Раздел profiles уже содержит профиль ami или имеет неверный формат.");
        }
    }

    // CLI накладывает отдельный профиль на общий config.toml
    private static void ValidateCommon(string text) {
        TomlTable common = Parse(text);
        RejectReservedSettings(common);
        if (common.TryGetValue("profile", out object? selected) && selected is string name && name == Provider) {
            throw new CodexProfileFailure("conflict", "В общем файле поле profile уже выбирает ami.");
        }

        TomlTable? provider = GetProvider(common);
        if (provider is null) {
            if (HasMarkers(text)) {
                throw new CodexProfileFailure("conflict", "Отметки AMI не соответствуют разделу [model_providers.ami].");
            }
            return;
        }

        string oldAddress = OwnedAddress(CodexProfileKind.Desktop, provider);
        _ = FindOwnedBlock(text, CodexProfileKind.Desktop, oldAddress);
    }

    private static TomlTable? GetProvider(TomlTable model) {
        if (!model.TryGetValue("model_providers", out object? providers)) {
            return null;
        }

        if (providers is not TomlTable table) {
            throw new CodexProfileFailure("conflict", "Раздел model_providers должен быть таблицей.");
        }

        if (!table.TryGetValue(Provider, out object? selected)) {
            return null;
        }

        return selected as TomlTable ?? throw new CodexProfileFailure("conflict", "Раздел [model_providers.ami] должен быть таблицей.");
    }

    private static bool HasMarkers(string text) =>
        text.Contains(BeginMarker, StringComparison.Ordinal) || text.Contains(EndMarker, StringComparison.Ordinal);

    private static string OwnedAddress(CodexProfileKind kind, TomlTable provider) {
        if (!provider.TryGetValue("base_url", out object? value) || value is not string baseUrl || !ValidAddress(baseUrl)) {
            throw new CodexProfileFailure("conflict", "Поле model_providers.ami.base_url отсутствует или содержит адрес вне формата AMI.");
        }

        TomlTable expected = GetProvider(Parse(ManagedBlock(kind, baseUrl, "\n")))!;
        if (!SameValue(expected, provider)) {
            foreach ((string field, object expectedValue) in expected) {
                if (!provider.TryGetValue(field, out object? actual) || !Equals(expectedValue, actual)) {
                    throw new CodexProfileFailure("conflict", $"Поле model_providers.ami.{field} отсутствует или отличается от настроек AMI.");
                }
            }
            throw new CodexProfileFailure("conflict", "В разделе [model_providers.ami] есть дополнительные поля. AMI сохранит их без изменений.");
        }

        return baseUrl;
    }

    private static string FindOwnedBlock(string text, CodexProfileKind kind, string address) {
        foreach (string newline in new[] { "\n", "\r\n" }) {
            string block = ManagedBlock(kind, address, newline);
            int start = text.IndexOf(block, StringComparison.Ordinal);
            if (start >= 0 && (start == 0 || text[start - 1] == '\n') &&
                text.IndexOf(BeginMarker, StringComparison.Ordinal) == start &&
                text.LastIndexOf(BeginMarker, StringComparison.Ordinal) == start &&
                text.IndexOf(EndMarker, StringComparison.Ordinal) == text.LastIndexOf(EndMarker, StringComparison.Ordinal)) {
                TomlTable full = Parse(text);
                TomlTable without = Parse(text.Remove(start, block.Length));
                if (GetProvider(without) is not null) {
                    throw new CodexProfileFailure("conflict", "Раздел [model_providers.ami] задан и за пределами блока AMI.");
                }

                RemoveProvider(full);
                RemoveProvider(without);
                if (!SameValue(full, without)) {
                    throw new CodexProfileFailure("conflict", "В блоке [model_providers.ami] найдены посторонние настройки.");
                }

                return block;
            }
        }

        throw new CodexProfileFailure("conflict", "У раздела [model_providers.ami] отсутствуют или изменены границы блока AMI.");
    }

    private static bool ValidAddress(string address) {
        Match match = LocalUrl.Match(address);
        return match.Success && int.TryParse(match.Groups["port"].Value, out int port) && port is >= 1024 and <= 65535;
    }

    private static string Defaults(string newline) => string.Join(newline, [
        "model_provider = \"ami\"",
        "model = \"giga4-708b\"",
        "model_reasoning_effort = \"none\"",
        "",
        ""
    ]);

    private static bool HasDefaults(TomlTable table) {
        return HasString(table, "model_provider", Provider) && HasString(table, "model", "giga4-708b") &&
            HasString(table, "model_reasoning_effort", "none");
    }

    private static bool HasString(TomlTable table, string key, string expected) {
        return table.TryGetValue(key, out object? value) && value is string text && text == expected;
    }

    private static string ManagedBlock(CodexProfileKind kind, string address, string newline) {
        var lines = new List<string> {
            BeginMarker,
            "[model_providers.ami]",
            "name = \"AMI\"",
            $"base_url = \"{address}\"",
            $"model_catalog_url = \"{address}/models\"",
            "wire_api = \"responses\""
        };
        if (kind == CodexProfileKind.Cli) {
            lines.Add("experimental_bearer_token = \"ami-loopback\"");
        }
        lines.Add(EndMarker);
        lines.Add("");
        return string.Join(newline, lines);
    }

    private static void VerifyCandidate(CodexProfileKind kind, string address, TomlTable original, string text, bool initial) {
        TomlTable updated;
        try {
            updated = Parse(text);
        } catch (CodexProfileFailure) {
            throw new CodexProfileFailure("conflict");
        }

        TomlTable provider = GetProvider(updated) ?? throw new CodexProfileFailure("conflict");
        if (OwnedAddress(kind, provider) != address) {
            throw new CodexProfileFailure("conflict");
        }

        _ = FindOwnedBlock(text, kind, address);
        VerifyOutside(original, updated, initial);
    }

    // проверяем семантику всех полей, кроме явно добавляемых
    private static void VerifyOutside(TomlTable original, TomlTable updated, bool initial) {
        if (GetProvider(updated) is null) {
            throw new CodexProfileFailure("conflict");
        }

        RemoveProvider(original);
        RemoveProvider(updated);
        if (initial) {
            if (!HasDefaults(updated)) {
                throw new CodexProfileFailure("conflict");
            }

            updated.Remove("model_provider");
            updated.Remove("model");
            updated.Remove("model_reasoning_effort");
        }

        if (!SameValue(original, updated)) {
            throw new CodexProfileFailure("conflict");
        }
    }

    private static void RemoveProvider(TomlTable model) {
        if (model.TryGetValue("model_providers", out object? providers) && providers is TomlTable table) {
            table.Remove(Provider);
            if (table.Count == 0) {
                model.Remove("model_providers");
            }
        }
    }

    private static bool SameValue(object? first, object? second) {
        if (first is null || second is null) {
            return first is null && second is null;
        }

        if (first.GetType() != second.GetType()) {
            return false;
        }

        if (first is TomlTable left && second is TomlTable right) {
            return left.Count == right.Count && left.All(pair =>
                right.TryGetValue(pair.Key, out object? value) && SameValue(pair.Value, value));
        }

        if (first is IEnumerable leftItems && second is IEnumerable rightItems && first is not string) {
            object?[] leftArray = leftItems.Cast<object?>().ToArray();
            object?[] rightArray = rightItems.Cast<object?>().ToArray();
            return leftArray.Length == rightArray.Length &&
                leftArray.Zip(rightArray).All(pair => SameValue(pair.First, pair.Second));
        }

        return first.Equals(second);
    }
}
