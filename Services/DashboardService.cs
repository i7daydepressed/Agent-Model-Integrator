using System.Globalization;
using System.Text.Json;
using Ami.Dto;

namespace Ami.Services;

// служба принимает от окна только идентификатор показанной строки и выбранное действие
internal sealed class DashboardService(ManagedConnection connection, ResponseService responses) {
    private readonly Dictionary<ModelIdentity, string> tokens = [];
    private long version = -1;
    private int page;

    public static bool Recognizes(string command) {
        return command is "dashboard" or "reload" ||
            command.StartsWith("dashboard-", StringComparison.Ordinal) ||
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
            if (version != connection.Catalog.Version) {
                tokens.Clear();
                version = connection.Catalog.Version;
            }
            if (command.StartsWith("dashboard-", StringComparison.Ordinal)) {
                if (!int.TryParse(command.AsSpan(10), NumberStyles.None, CultureInfo.InvariantCulture, out int requested)) {
                    outcome = "failed";
                } else if (requested != page) {
                    tokens.Clear();
                    page = requested;
                }
            } else if (command.StartsWith("exa-", StringComparison.Ordinal)) {
                outcome = SetSearch(command);
            }

            IReadOnlyList<ProviderCatalog> catalogs = connection.Catalog.ListProviders();
            int maximum = catalogs.Max(provider => provider.Models.Count);
            int pages = Math.Max(1, (maximum + DashboardSnapshot.PageSize - 1) / DashboardSnapshot.PageSize);
            page = Math.Clamp(page, 0, pages - 1);
            return new DashboardSnapshot(outcome, catalogs.Select(Describe).ToArray(), page, pages, connection.Searches.HasClient);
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

        bool completed = await responses.CheckAccessAsync(route, cancellation);
        lock (connection.Registry.Gate) {
            cancellation.ThrowIfCancellationRequested();
            if (version != connection.Catalog.Version ||
                connection.Registry.Revision(route.Selection.ProviderId) != route.Revision) {
                return "stale";
            }
            return completed ? "ok" : "probe_failed";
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

    private DashboardProvider Describe(ProviderCatalog provider) {
        DashboardModel[] rows = provider.Models.Skip(page * DashboardSnapshot.PageSize)
            .Take(DashboardSnapshot.PageSize).Select(DescribeModel).ToArray();
        string status = connection.Registry.StorageUnavailable(provider.ProviderId)
            ? "vault_unavailable"
            : JsonNamingPolicy.SnakeCaseLower.ConvertName(provider.Status.ToString());
        return new DashboardProvider(provider.ProviderId, provider.ProviderName, status,
            connection.Catalog.RefreshedAt(provider.ProviderId), provider.RefreshDeferred,
            connection.Registry.KeyRejected(provider.ProviderId), rows, provider.Models.Count);
    }

    private DashboardModel DescribeModel(CatalogModel entry) {
        ConnectionRegistry registry = connection.Registry;
        ModelActivity? activity = registry.LastActivity(entry.Identity);
        bool available = entry.UnavailableReason is null;
        bool saved = registry.HasSavedSearch(entry.Identity);
        bool suspended = saved && registry.SearchGrant(entry.Identity) is null;
        string? token = null;
        if ((available || saved) && !tokens.TryGetValue(entry.Identity, out token)) {
            token = Guid.NewGuid().ToString("N");
            tokens.Add(entry.Identity, token);
        }
        return new DashboardModel(entry.Model.Id, entry.Model.DisplayName, available, entry.Verified,
            activity?.AnsweredAt, activity?.Error, activity?.RetryAt, saved, token, suspended, entry.UnavailableReason,
            ProbeEffort(entry));
    }
}
