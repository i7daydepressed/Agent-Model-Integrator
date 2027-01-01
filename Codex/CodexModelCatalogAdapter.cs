using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ami.Configuration;
using Ami.Dto;

namespace Ami.Codex;

internal sealed class CodexModelCatalogAdapter {
    private const string Cloud = "cloudru";
    private const string Sber = "sber";
    private const string AliasPrefix = "ami-";
    private const int CloudContext = 1000000;
    private const int ContextPercent = ModelSettings.ContextPercent;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly string[] EffortOrder = ["none", "minimal", "low", "medium", "high", "xhigh"];
    private readonly Dictionary<string, string> cloudAliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> reservedAliases = new(StringComparer.Ordinal);

    public CodexModelCatalogAdapter(IReadOnlyList<RouteSettings> routes) {
        foreach (RouteSettings route in routes) {
            if (!route.IsValid() || !cloudAliases.TryAdd(route.ProviderModel, route.Alias) ||
                !reservedAliases.Add(route.Alias)) {
                throw new InvalidDataException();
            }
        }
    }

    // закрепляем прежние имена, остальные вычисляем по паре
    public string Alias(ModelIdentity identity) {
        if (string.IsNullOrEmpty(identity.ProviderId) || string.IsNullOrEmpty(identity.ModelId)) {
            throw new InvalidDataException();
        }

        if (identity.ProviderId == Cloud && cloudAliases.TryGetValue(identity.ModelId, out string? existing)) {
            return existing;
        }

        using var bytes = new MemoryStream();
        using (var writer = new BinaryWriter(bytes, StrictUtf8, leaveOpen: true)) {
            writer.Write(identity.ProviderId);
            writer.Write(identity.ModelId);
        }

        string alias = AliasPrefix + Convert.ToHexStringLower(SHA256.HashData(bytes.ToArray()));
        if (reservedAliases.Contains(alias)) {
            throw new InvalidDataException();
        }

        return alias;
    }

    public byte[] Build(IReadOnlyList<CatalogModel> models, int? compactAt) {
        var entries = new List<object>();
        var identifiers = new List<object>();
        var identities = new HashSet<ModelIdentity>();
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        foreach (CatalogModel entry in models) {
            if (entry.UnavailableReason is not null || entry.Model.UnavailableReason is not null) {
                continue;
            }

            string alias = Alias(entry.Identity);
            if (entry.Identity.ModelId != entry.Model.Id || !identities.Add(entry.Identity) || !aliases.Add(alias)) {
                throw new InvalidDataException();
            }

            entries.Add(BuildEntry(entry, alias, entries.Count, compactAt));
            identifiers.Add(new { id = alias, @object = "model", owned_by = entry.Identity.ProviderId });
        }

        var options = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        return JsonSerializer.SerializeToUtf8Bytes(new { models = entries, @object = "list", data = identifiers }, options);
    }

    private object BuildEntry(CatalogModel entry, string alias, int priority, int? compactAt) {
        ProviderModel model = entry.Model;
        string provider = ProviderLabel(entry);
        string label = SafeLabel(model.DisplayName, SafeLabel(model.Id, "Модель"));
        string displayName = provider + " · " + label + (model.TextOnly ? " · только текст" : "");
        string[] efforts = NormalizeEfforts(model.Efforts);
        var levels = efforts.Select(effort => new { effort, description = EffortLabel(effort) }).ToArray();

        // общий режим сжатия относится к прежним настроенным маршрутам
        bool legacyCloud = entry.Identity.ProviderId == Cloud && cloudAliases.ContainsKey(entry.Identity.ModelId);
        int? context = model.ContextWindow ?? (legacyCloud ? CloudContext : null);
        if (context is <= 0) {
            throw new InvalidDataException();
        }

        int? compact = Threshold(entry, compactAt);

        string instructions = "You are a coding assistant in Codex. Work only on the requested project.";
        if (model.TextOnly) {
            instructions += " This model can only reply in text. It cannot run tools or access files.";
        }
        if (model.SupportsTools) {
            instructions += " Use tools only on the requested project. For a tool that is not loaded, use tool_search with a short query first.";
        }

        return new {
            slug = alias,
            display_name = displayName,
            description = displayName,
            base_instructions = instructions,
            visibility = "list",
            supported_in_api = true,
            priority,
            context_window = context,
            max_context_window = context,
            effective_context_window_percent = context is null ? (int?)null : ContextPercent,
            auto_compact_token_limit = compact,
            supports_search_tool = model.SupportsTools,
            input_modalities = new[] { "text" },
            default_reasoning_level = efforts[0],
            supported_reasoning_levels = levels,
            support_verbosity = false,
            shell_type = "shell_command",
            experimental_supported_tools = Array.Empty<string>(),
            truncation_policy = new { mode = "tokens", limit = 10000 }
        };
    }

    internal int? Threshold(CatalogModel entry, int? compactAt) {
        ProviderModel model = entry.Model;
        bool legacyCloud = entry.Identity.ProviderId == Cloud && cloudAliases.ContainsKey(entry.Identity.ModelId);
        int? value = legacyCloud && !model.CustomSettings ? compactAt : model.CompactAt;
        int? context = model.ContextWindow ?? (legacyCloud ? CloudContext : null);
        return value is > 0 && value <= (long?)context * ContextPercent / 100 ? value : null;
    }

    private static string[] NormalizeEfforts(IReadOnlyList<string> efforts) {
        if (efforts.Count == 0) {
            return ["none"];
        }

        var provided = new HashSet<string>(efforts, StringComparer.Ordinal);
        if (provided.Any(effort => !EffortOrder.Contains(effort, StringComparer.Ordinal))) {
            throw new InvalidDataException();
        }

        return EffortOrder.Where(provided.Contains).ToArray();
    }

    private static string ProviderLabel(CatalogModel entry) => entry.Identity.ProviderId switch {
        Cloud => "Cloud.ru",
        Sber => "Sber AI Studio",
        _ => SafeLabel(entry.ProviderName, "Провайдер")
    };

    private static string SafeLabel(string? value, string fallback) {
        string label = value?.Trim() ?? "";
        if (label.Length is 0 or > 160 || label.Any(character =>
            char.IsControl(character) || char.GetUnicodeCategory(character) is
                UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)) {
            return fallback;
        }

        return label;
    }

    private static string EffortLabel(string effort) => effort switch {
        "none" => "Базовый",
        "minimal" => "Минимальный",
        "low" => "Низкий",
        "medium" => "Средний",
        "high" => "Высокий",
        "xhigh" => "Очень высокий",
        _ => throw new InvalidDataException()
    };
}
