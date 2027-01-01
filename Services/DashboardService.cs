using System.Text.Json;
using Ami.Dto;

namespace Ami.Services;

// служба принимает от окна только идентификатор показанной строки и выбранное действие
internal sealed class DashboardService(ManagedConnection connection, ResponseService responses) {
    private readonly Dictionary<ModelIdentity, string> tokens = [];
    private long version = -1;
    private readonly Dictionary<string, string> batches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DashboardView> views = new(StringComparer.Ordinal);

    public static bool Recognizes(string command) {
        return command.StartsWith("batch-", StringComparison.Ordinal) || command is "dashboard" or "reload" ||
            command.StartsWith("view-", StringComparison.Ordinal) ||
            command.StartsWith("model-", StringComparison.Ordinal) ||
            command.StartsWith("probe-", StringComparison.Ordinal) ||
            command.StartsWith("exa-", StringComparison.Ordinal);
    }

    public async Task<DashboardSnapshot> RunAsync(string command, CancellationToken cancellation) {
        string outcome = "ok";
        if (command == "reload") {
            await connection.Catalog.RefreshAllAsync(cancellation);
        } else if (command.StartsWith("probe-", StringComparison.Ordinal)) {
            outcome = await CheckAccessAsync(command[6..], cancellation);
        }
        lock (connection.Registry.Gate) {
            cancellation.ThrowIfCancellationRequested();
            if (command.StartsWith("model-", StringComparison.Ordinal)) {
                outcome = SetModel(command);
            } else if (command.StartsWith("batch-", StringComparison.Ordinal)) {
                outcome = ChangeSelection(command);
            }
            if (version != connection.Catalog.Version) {
                tokens.Clear();
                batches.Clear();
                version = connection.Catalog.Version;
            }
            IReadOnlyList<ProviderCatalog> catalogs = connection.Catalog.ListProviders();
            if (command.StartsWith("view-", StringComparison.Ordinal)) {
                DashboardView? view = DashboardView.Parse(command);
                if (view is null || !catalogs.Any(provider => provider.ProviderId == view.ProviderId)) {
                    outcome = "failed";
                } else {
                    views[view.ProviderId] = view;
                    batches.Remove(view.ProviderId);
                    foreach (ModelIdentity identity in tokens.Keys.Where(item => item.ProviderId == view.ProviderId).ToArray()) {
                        tokens.Remove(identity);
                    }
                }
            } else if (command.StartsWith("exa-", StringComparison.Ordinal)) {
                outcome = SetSearch(command);
            }

            return new DashboardSnapshot(outcome, catalogs.Select(Describe).ToArray(), connection.Searches.HasClient);
        }
    }

    private ModelIdentity? TakeRow(string token) {
        if (version != connection.Catalog.Version || !Guid.TryParseExact(token, "N", out _)) {
            return null;
        }
        ModelIdentity? identity = tokens.FirstOrDefault(item => item.Value == token).Key;
        if (identity is not null) {
            tokens.Remove(identity);
        }
        return identity;
    }

    private static string? ProbeEffort(CatalogModel entry) {
        if (entry.UnavailableReason is not null) {
            return null;
        }
        return entry.Model.Efforts.Contains("none") ? "none" : entry.Model.Efforts.FirstOrDefault();
    }

    private async Task<string> CheckAccessAsync(string token, CancellationToken cancellation) {
        SelectedRoute route;
        lock (connection.Registry.Gate) {
            ModelIdentity? identity = TakeRow(token);
            if (identity is null) {
                return "stale";
            }
            CatalogModel? row = connection.Catalog.ListModels().SingleOrDefault(item => item.Identity == identity);
            if (row is null || ProbeEffort(row) is not string effort) {
                return "stale";
            }
            var selection = new ModelSelection(identity.ProviderId, identity.ModelId, effort);
            if (connection.Catalog.Resolve(selection).Route is not SelectedRoute selected) {
                return "stale";
            }
            route = selected;
        }

        DashboardProbe result = await responses.CheckAccessAsync(route, cancellation);
        lock (connection.Registry.Gate) {
            if (version != connection.Catalog.Version ||
                connection.Registry.Revision(route.Selection.ProviderId) != route.Revision) {
                return "stale";
            }
            var model = new ModelIdentity(route.Selection.ProviderId, route.Selection.ModelId);
            connection.Registry.SaveCheck(model, result);
            return result.Error is null ? "ok" : "probe_failed";
        }
    }

    private string SetModel(string command) {
        if (command.Length is < 40 or > 8192 || command[38] != '-') {
            return "failed";
        }
        ModelIdentity? identity = TakeRow(command[6..38]);
        if (identity is null) {
            return "stale";
        }
        string data = command[39..];
        ModelSettings? settings = ModelSettings.Parse(data);
        if (settings is null && data != "reset") {
            return "failed";
        }
        try {
            return connection.Catalog.Configure(identity, settings) ? "ok" : "failed";
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or InvalidDataException) {
            return "failed";
        }
    }

    private string SetSearch(string command) {
        if (command.Split('-') is not ["exa", "on" or "off", string token] || token.Length != 32) {
            return "stale";
        }

        ModelIdentity? identity = TakeRow(token);
        if (identity is null) {
            return "stale";
        }

        bool allow = command.StartsWith("exa-on-", StringComparison.Ordinal);
        if (allow && !connection.Catalog.Published(identity, DashboardApplication.Codex)) {
            return "failed";
        }
        if (allow && !connection.Catalog.ListModels().Any(entry =>
            entry.Identity == identity && entry.UnavailableReason is null && entry.Model.SupportsTools && !entry.Model.TextOnly)) {
            return "failed";
        }
        if (connection.Registry.HasSavedSearch(identity) == allow) {
            return "failed";
        }
        try {
            connection.Registry.SetSearch(identity, allow);
            return "ok";
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or InvalidDataException) {
            return "failed";
        }
    }

    // одноразовый идентификатор относится к полному отбору, включая невидимые страницы
    private string ChangeSelection(string command) {
        if (version != connection.Catalog.Version || command.Split('-') is not ["batch", "on" or "off", string token] ||
            !Guid.TryParseExact(token, "N", out _)) {
            return "stale";
        }
        string? id = batches.FirstOrDefault(pair => pair.Value == token).Key;
        if (id is null || !views.TryGetValue(id, out var view)) {
            return "stale";
        }
        batches.Remove(id);
        ProviderCatalog? provider = connection.Catalog.ListProviders().FirstOrDefault(item => item.ProviderId == id);
        if (provider is null) {
            return "stale";
        }
        bool enabled = command.StartsWith("batch-on-", StringComparison.Ordinal);
        var changes = new Dictionary<ModelIdentity, ModelSettings?>();
        foreach (var row in Matches(provider, view, out _, out _)) {
            DashboardSettings? settings = connection.DescribeSettings(row);
            if (settings is not null && settings.Current.Enabled != enabled) {
                changes.Add(row.Identity, settings.Current with { Enabled = enabled });
            }
        }
        try {
            return connection.Catalog.ConfigureAll(id, changes) ? "ok" : "failed";
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or InvalidDataException) {
            return "failed";
        }
    }

    private List<CatalogModel> Matches(ProviderCatalog provider, DashboardView view, out int unknown, out int unavailable) {
        string query = view.Query.Trim();
        bool searching = query.Length > 0;
        var matches = new List<CatalogModel>();
        unknown = unavailable = 0;
        foreach (CatalogModel row in provider.Models) {
            ModelSettings? settings = connection.DescribeSettings(row)?.Current;
            string note = settings?.Note ?? "";
            if (view.WithNotes && string.IsNullOrWhiteSpace(note)) {
                continue;
            }
            if (searching && !row.Model.Id.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !row.Model.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !row.MenuName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !note.Contains(query, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            string group = row.UnavailableReason switch {
                null => "available",
                "capabilities_unknown" => "unknown",
                _ => "unavailable"
            };
            if (group == "unknown") {
                unknown++;
            } else if (group == "unavailable") {
                unavailable++;
            }
            bool include = view.Filter switch {
                "enabled" => settings is { Enabled: true },
                "disabled" => settings is { Enabled: false },
                "all" => searching || view.WithNotes || (group != "unknown" || view.Unknown) &&
                    (group != "unavailable" || view.Unavailable),
                _ => view.Filter == group
            };
            if (include) {
                matches.Add(row);
            }
        }
        return matches;
    }

    private DashboardProvider Describe(ProviderCatalog provider) {
        DashboardView view = views.GetValueOrDefault(provider.ProviderId) ?? new DashboardView(provider.ProviderId);
        var matches = Matches(provider, view, out int unknown, out int unavailable);
        if (!batches.TryGetValue(provider.ProviderId, out string? batch)) {
            batch = Guid.NewGuid().ToString("N");
            batches.Add(provider.ProviderId, batch);
        }

        // сначала отбор во всем каталоге, затем страница одного подключения
        int pages = Math.Max(1, (matches.Count + DashboardSnapshot.PageSize - 1) / DashboardSnapshot.PageSize);
        view = view with { Page = Math.Min(view.Page, pages - 1) };
        views[provider.ProviderId] = view;
        DashboardModel[] rows = matches.OrderBy(row => row.UnavailableReason is null ? 0 :
                row.UnavailableReason == "capabilities_unknown" ? 1 : 2)
            .Skip(view.Page * DashboardSnapshot.PageSize).Take(DashboardSnapshot.PageSize)
            .Select(DescribeModel).ToArray();
        string status = connection.Registry.StorageUnavailable(provider.ProviderId)
            ? "vault_unavailable"
            : JsonNamingPolicy.SnakeCaseLower.ConvertName(provider.Status.ToString());
        return new DashboardProvider(provider.ProviderId, provider.ProviderName, status,
            connection.Catalog.RefreshedAt(provider.ProviderId), provider.RefreshDeferred,
            connection.Registry.KeyRejected(provider.ProviderId), rows, provider.Models.Count,
            view, pages, matches.Count, unknown, unavailable, batch);
    }

    private DashboardModel DescribeModel(CatalogModel entry) {
        ConnectionRegistry registry = connection.Registry;
        ModelActivity? activity = registry.LastActivity(entry.Identity);
        bool available = entry.UnavailableReason is null;
        bool saved = registry.HasSavedSearch(entry.Identity);
        bool suspended = saved && registry.SearchGrant(entry.Identity) is null;
        string? token = null;
        DashboardSettings? settings = connection.DescribeSettings(entry);
        if ((settings is not null || saved) && !tokens.TryGetValue(entry.Identity, out token)) {
            token = Guid.NewGuid().ToString("N");
            tokens.Add(entry.Identity, token);
        }
        return new DashboardModel(entry.Model.Id, entry.Model.DisplayName, available, entry.Verified,
            activity?.AnsweredAt, activity?.Error, activity?.RetryAt, saved, token, suspended, entry.UnavailableReason,
            ProbeEffort(entry), registry.LastCheck(entry.Identity), settings, entry.Model.SharedName);
    }
}
