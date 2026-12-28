using System.Text.Json.Nodes;
using Ami.Dto;

namespace Ami.Codex;

internal sealed class CodexModelSelection(CodexModelCatalogAdapter adapter) {
    private long currentVersion = -1;
    private readonly Dictionary<string, ModelIdentity?> aliases = new(StringComparer.Ordinal);

    // пересобираем индекс под блокировкой каталога только после изменения списка
    public SelectionResult Resolve(
        JsonObject request,
        string alias,
        long version,
        Func<IReadOnlyList<CatalogModel>> list,
        Func<ModelSelection, SelectionResult> resolve) {
        if (currentVersion != version) {
            aliases.Clear();
            foreach (CatalogModel entry in list()) {
                string name = adapter.Alias(entry.Identity);
                if (!aliases.TryAdd(name, entry.Identity)) {
                    aliases[name] = null;
                }
            }
            currentVersion = version;
        }
        if (!aliases.TryGetValue(alias, out ModelIdentity? identity)) {
            return SelectionResult.Reject(SelectionError.UnknownModel);
        }
        if (identity is null) {
            return SelectionResult.Reject(SelectionError.AmbiguousModel);
        }

        // два источника усилия создают неоднозначный запрос даже при совпадении значений
        JsonObject? reasoning = request["reasoning"] as JsonObject;
        bool nested = reasoning?.ContainsKey("effort") == true;
        bool direct = request.ContainsKey("reasoning_effort");
        if (nested && direct) {
            return SelectionResult.Reject(SelectionError.AmbiguousModel);
        }
        string effort = "none";
        if (nested || direct) {
            JsonNode? field = nested ? reasoning!["effort"] : request["reasoning_effort"];
            if (field is not JsonValue value || !value.TryGetValue<string>(out string? level) || level is null) {
                return SelectionResult.Reject(SelectionError.UnsupportedEffort);
            }
            effort = level;
        }
        return resolve(new ModelSelection(identity.ProviderId, identity.ModelId, effort));
    }
}
