using System.Net;
using Ami.Clients;
using Ami.Configuration;
using Ami.Dto;
using Ami.Exceptions;

namespace Ami.Services;

// общий каталог не знает имен профилей Codex или адресов поставщиков
internal sealed class ModelCatalogService : IDisposable {
    private readonly ConnectionRegistry registry;
    private readonly Func<string, KeyProviderConfig, ChatCompletionsProvider>? testClient;
    private readonly Dictionary<string, IModelProvider> providers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProviderSnapshot> snapshots = new(StringComparer.Ordinal);
    private readonly HashSet<string> deferred = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> updates = new(StringComparer.Ordinal);
    internal long Version { get; private set; }

    internal DateTimeOffset? RefreshedAt(string providerId) {
        lock (registry.Gate) {
            return snapshots.GetValueOrDefault(providerId)?.RefreshedAt;
        }
    }

    public bool Configured {
        get {
            lock (registry.Gate) {
                return providers.Keys.Any(registry.Configured);
            }
        }
    }

    public ModelCatalogService(
        ConnectionRegistry registry,
        IEnumerable<IModelProvider> clients,
        Func<string, KeyProviderConfig, ChatCompletionsProvider>? testClient = null) {
        this.testClient = testClient;
        this.registry = registry;
        foreach (IModelProvider provider in clients) {
            if (!ProviderId.IsValid(provider.Id) || !providers.TryAdd(provider.Id, provider)) {
                throw new InvalidDataException();
            }
        }
        foreach ((string id, ProviderBinding binding) in registry.CustomBindings()) {
            providers.Add(id, CreateCustom(id, binding.Custom!));
        }
        // после перезапуска права доступны лишь после актуальной сверки каталога
        foreach (string id in providers.Keys) {
            registry.SuspendCatalog(id);
        }
        registry.KeyChanged += Invalidate;
    }

    private IModelProvider CreateCustom(string id, KeyProviderConfig config) {
        return new CustomModelProvider(id, config, testClient?.Invoke(id, config));
    }

    // вызов под блокировкой реестра, старый клиент не получает новый ключ
    private void Invalidate(string id) {
        CancelUpdate(id);
        if (KeyProviderConfig.IsCustom(id)) {
            if (providers.Remove(id, out IModelProvider? old)) {
                old.Dispose();
            }
            if (registry.CustomBindings().TryGetValue(id, out ProviderBinding? binding)) {
                providers.Add(id, CreateCustom(id, binding.Custom!));
            }
        } else if (!providers.ContainsKey(id)) {
            return;
        }
        deferred.Remove(id);
        snapshots.Remove(id);
        registry.SuspendCatalog(id);
        Version++;
    }

    private void CancelUpdate(string id) {
        if (updates.Remove(id, out var pending)) {
            // не вызываем обработчики транспорта внутри блокировки реестра
            _ = pending.CancelAsync();
        }
    }

    public IReadOnlyList<ProviderCatalog> ListProviders() {
        lock (registry.Gate) {
            return providers.Values.Select(provider => Describe(provider) with {
                RefreshDeferred = deferred.Contains(provider.Id)
            }).ToArray();
        }
    }

    public IReadOnlyList<CatalogModel> ListModels() {
        return ListProviders().SelectMany(provider => provider.Models).ToArray();
    }

    // адаптер задает получателя, запрос пользователя не может его подменить
    internal IReadOnlyList<CatalogModel> ListFor(string applicationId) {
        lock (registry.Gate) {
            return ListModels().Where(row => Published(row.Identity, applicationId)).ToArray();
        }
    }

    internal bool Published(ModelIdentity identity, string applicationId) {
        ModelSettings? settings = registry.Settings(identity);
        return settings is null
            ? !KeyProviderConfig.IsCustom(identity.ProviderId) && applicationId == DashboardApplication.Codex
            : settings.Enabled && settings.Includes(applicationId);
    }

    internal SelectionResult ResolveFor(ModelSelection selection, string applicationId) {
        lock (registry.Gate) {
            SelectionResult result = Resolve(selection);
            if (result.Route is not SelectedRoute route) {
                return result;
            }
            var identity = new ModelIdentity(selection.ProviderId, selection.ModelId);
            return Published(identity, applicationId)
                ? SelectionResult.Accept(route with { ApplicationId = applicationId })
                : SelectionResult.Reject(SelectionError.Unavailable);
        }
    }

    private ProviderCatalog Describe(IModelProvider provider) {
        if (registry.Revision(provider.Id) is not Guid revision) {
            return new(provider.Id, provider.DisplayName, CatalogStatus.NoKey, []);
        }
        if (!snapshots.TryGetValue(provider.Id, out ProviderSnapshot? snapshot) || snapshot.Revision != revision) {
            return new(provider.Id, provider.DisplayName, CatalogStatus.NotLoaded, []);
        }
        var models = new List<CatalogModel>(snapshot.Models.Count);
        foreach (ProviderModel source in snapshot.Models.Values) {
            var identity = new ModelIdentity(provider.Id, source.Id);
            ModelSettings? settings = registry.Settings(identity);
            ProviderModel model = Apply(source, settings);
            string? reason = snapshot.Status switch {
                CatalogStatus.Ready => model.UnavailableReason,
                CatalogStatus.AccessDenied => "access_denied",
                _ => "stale"
            };
            bool verified = reason is null && registry.AccessVerified(identity);
            models.Add(new CatalogModel(identity, provider.DisplayName, model, reason, verified,
                settings?.MenuName ?? "", settings?.ShowProvider ?? true));
        }
        return new(provider.Id, provider.DisplayName, snapshot.Status, models);
    }

    public SelectionResult Resolve(ModelSelection selection) {
        lock (registry.Gate) {
            if (selection is null || string.IsNullOrEmpty(selection.ProviderId) || string.IsNullOrEmpty(selection.ModelId) ||
                !providers.TryGetValue(selection.ProviderId, out IModelProvider? client)) {
                return SelectionResult.Reject(SelectionError.UnknownModel);
            }
            if (registry.Revision(client.Id) is not Guid revision) {
                return SelectionResult.Reject(SelectionError.NotConfigured);
            }
            if (!snapshots.TryGetValue(client.Id, out ProviderSnapshot? snapshot) || snapshot.Revision != revision ||
                snapshot.Status is not (CatalogStatus.Ready or CatalogStatus.Empty or CatalogStatus.AccessDenied)) {
                return SelectionResult.Reject(SelectionError.Unavailable);
            }
            if (snapshot.Status == CatalogStatus.AccessDenied) {
                return SelectionResult.Reject(SelectionError.AccessDenied);
            }
            if (!snapshot.Models.TryGetValue(selection.ModelId, out ProviderModel? model)) {
                return SelectionResult.Reject(SelectionError.UnknownModel);
            }
            var identity = new ModelIdentity(client.Id, selection.ModelId);
            model = Apply(model, registry.Settings(identity));
            if (model.UnavailableReason is not null) {
                return SelectionResult.Reject(model.UnavailableReason switch {
                    "access_denied" => SelectionError.AccessDenied,
                    "ambiguous_model" => SelectionError.AmbiguousModel,
                    _ => SelectionError.UnsupportedCapability
                });
            }
            if (!model.Efforts.Contains(selection.Effort, StringComparer.Ordinal)) {
                return SelectionResult.Reject(SelectionError.UnsupportedEffort);
            }
            return SelectionResult.Accept(new SelectedRoute(selection, model, client, revision));
        }
    }

    // локальный профиль не может открыть запрещенную модель или повысить лимит провайдера
    private static bool Accepts(ProviderModel source, ModelSettings settings) {
        if (!settings.IsValid() || source.ContextWindow is int maximum &&
            (settings.Window is null || settings.Window > maximum)) {
            return false;
        }
        return source.UnavailableReason switch {
            null => settings.Mode is "default" or "text" || settings.Mode == "tools" && source.SupportsTools && !source.TextOnly,
            "capabilities_unknown" => settings.Mode == "text" ||
                settings.Mode == "tools" && source.MayEnableTools,
            _ => false
        };
    }

    private static ProviderModel Apply(ProviderModel source, ModelSettings? settings) {
        if (settings is null || !Accepts(source, settings)) {
            return source;
        }
        return source with {
            ContextWindow = settings.Window,
            CompactAt = settings.Threshold,
            CustomSettings = true,
            TextOnly = source.TextOnly || settings.Mode == "text",
            SupportsTools = !source.TextOnly && (settings.Mode == "tools" || settings.Mode == "default" && source.SupportsTools),
            UnavailableReason = null
        };
    }

    internal DashboardSettings? DescribeSettings(CatalogModel entry, int? threshold) {
        lock (registry.Gate) {
            if (entry.UnavailableReason is not (null or "capabilities_unknown")) {
                return null;
            }
            ProviderModel source = snapshots[entry.Identity.ProviderId].Models[entry.Identity.ModelId];
            ProviderModel model = entry.Model;
            bool unknown = source.UnavailableReason == "capabilities_unknown";
            bool tools = !source.TextOnly && (unknown ? source.MayEnableTools : source.SupportsTools);
            ModelSettings? saved = registry.Settings(entry.Identity);
            bool enabled = saved?.Enabled ?? (!KeyProviderConfig.IsCustom(entry.Identity.ProviderId) && !unknown);
            string mode = unknown ? tools ? "tools" : "text" : "default";
            if (saved is not null && (saved.Mode == "text" || Accepts(source, saved))) {
                mode = saved.Mode;
            }
            var current = new ModelSettings(model.ContextWindow, threshold, mode, enabled,
                saved?.Applications, saved?.Note ?? "", entry.MenuName, entry.ShowProvider);
            return new DashboardSettings(current, source.ContextWindow, saved is not null, unknown, tools, source.TextOnly);
        }
    }

    internal bool Configure(ModelIdentity identity, ModelSettings? settings) {
        return ConfigureAll(identity.ProviderId, new Dictionary<ModelIdentity, ModelSettings?> { [identity] = settings });
    }

    internal bool ConfigureAll(string providerId, IReadOnlyDictionary<ModelIdentity, ModelSettings?> changes) {
        lock (registry.Gate) {
            if (!snapshots.TryGetValue(providerId, out ProviderSnapshot? snapshot) ||
                snapshot.Status != CatalogStatus.Ready || registry.Revision(providerId) != snapshot.Revision) {
                return false;
            }
            var updates = new Dictionary<ModelIdentity, (ModelSettings? Value, bool Available)>();
            foreach (var (identity, settings) in changes) {
                if (identity.ProviderId != providerId || !snapshot.Models.TryGetValue(identity.ModelId, out var source) ||
                    source.UnavailableReason is not (null or "capabilities_unknown") ||
                    settings is not null && !Accepts(source, settings)) {
                    return false;
                }
                ProviderModel model = Apply(source, settings);
                if ((!model.SupportsTools || model.TextOnly || model.UnavailableReason is not null) &&
                    registry.HasSavedSearch(identity)) {
                    return false;
                }
                updates.Add(identity, (settings, model.UnavailableReason is null));
            }
            if (updates.Count > 0) {
                registry.SaveSettings(providerId, snapshot.Revision, updates);
                Version++;
            }
            return true;
        }
    }

    public Task RefreshAllAsync(CancellationToken cancellation) {
        string[] ids;
        lock (registry.Gate) {
            ids = providers.Keys.ToArray();
        }
        return Task.WhenAll(ids.Select(id => RefreshAsync(id, cancellation)));
    }

    public async Task RefreshAsync(string providerId, CancellationToken cancellation) {
        IModelProvider provider;
        Guid revision;
        Task<IReadOnlyList<ProviderModel>> loading;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        lock (registry.Gate) {
            cancellation.ThrowIfCancellationRequested();
            if (!providers.TryGetValue(providerId, out IModelProvider? active)) {
                return;
            }
            provider = active;
            CancelUpdate(providerId);
            if (registry.Revision(providerId) is not Guid current) {
                snapshots.Remove(providerId);
                return;
            }
            revision = current;
            string? key = registry.ReadKey(providerId, revision);
            if (key is null) {
                if (registry.Revision(providerId) == revision) {
                    Failed(providerId, revision, denied: true);
                }
                return;
            }
            updates[providerId] = timeout;
            loading = LoadAsync(provider, key, timeout.Token);
        }

        try {
            IReadOnlyList<ProviderModel> rows = await loading;
            Dictionary<string, ProviderModel> models = Collect(rows);
            lock (registry.Gate) {
                cancellation.ThrowIfCancellationRequested();
                if (!Current(providerId, revision, timeout)) {
                    return;
                }

                // решение об удалении модели принимаем только после последней страницы
                var confirmed = new HashSet<string>(StringComparer.Ordinal);
                var searchable = new HashSet<string>(StringComparer.Ordinal);
                foreach (ProviderModel source in models.Values) {
                    var identity = new ModelIdentity(providerId, source.Id);
                    ProviderModel model = Apply(source, registry.Settings(identity));
                    if (model.UnavailableReason is null) {
                        confirmed.Add(model.Id);
                        if (model.SupportsTools && !model.TextOnly) {
                            searchable.Add(model.Id);
                        }
                    }
                }
                registry.Reconcile(providerId, confirmed, "exa", searchable);
                CatalogStatus state = models.Count == 0 ? CatalogStatus.Empty : CatalogStatus.Ready;
                deferred.Remove(providerId);
                snapshots[providerId] = new ProviderSnapshot(revision, state, models, DateTimeOffset.UtcNow);
                Version++;
            }
        } catch (CatalogBusyException) {
            // до первого GET не дошли, локальная занятость не меняет права и состояние предыдущего списка
            cancellation.ThrowIfCancellationRequested();
            lock (registry.Gate) {
                if (Current(providerId, revision, timeout)) {
                    deferred.Add(providerId);
                }
            }
        } catch (Exception error) when (error is not OperationCanceledException || !cancellation.IsCancellationRequested) {
            lock (registry.Gate) {
                if (Current(providerId, revision, timeout)) {
                    bool denied = error is HttpRequestException {
                        StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    };
                    CatalogStatus? detail = provider is CustomModelProvider ? error switch {
                        HttpRequestException { StatusCode: HttpStatusCode.NotFound or
                            HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented } => CatalogStatus.NoCatalog,
                        HttpRequestException { StatusCode: >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest }
                            => CatalogStatus.Redirected,
                        InvalidDataException => CatalogStatus.Incompatible,
                        _ => null
                    } : null;
                    Failed(providerId, revision, denied, detail);
                }
            }
        } finally {
            lock (registry.Gate) {
                if (updates.GetValueOrDefault(providerId) == timeout) {
                    updates.Remove(providerId);
                }
            }
        }
    }

    // синхронный отказ адаптера также обрабатывается в пределах одного подключения
    private static async Task<IReadOnlyList<ProviderModel>> LoadAsync(
        IModelProvider provider,
        string key,
        CancellationToken cancellation) {
        return await provider.ListModelsAsync(key, cancellation);
    }

    private bool Current(string id, Guid revision, CancellationTokenSource update) {
        return updates.GetValueOrDefault(id) == update && registry.Revision(id) == revision;
    }

    private void Failed(string id, Guid revision, bool denied, CatalogStatus? detail = null) {
        deferred.Remove(id);
        registry.SuspendCatalog(id);
        IReadOnlyDictionary<string, ProviderModel> previous =
            snapshots.TryGetValue(id, out ProviderSnapshot? old) && old.Revision == revision
                ? old.Models
                : new Dictionary<string, ProviderModel>();
        CatalogStatus state = denied ? CatalogStatus.AccessDenied :
            previous.Count == 0 ? CatalogStatus.Failed : CatalogStatus.Stale;
        snapshots[id] = new ProviderSnapshot(revision, detail ?? state, previous, old?.Revision == revision ? old.RefreshedAt : null);
        Version++;
    }

    private static Dictionary<string, ProviderModel> Collect(IReadOnlyList<ProviderModel> rows) {
        var models = new Dictionary<string, ProviderModel>(StringComparer.Ordinal);
        foreach (ProviderModel row in rows) {
            if (string.IsNullOrWhiteSpace(row.Id) || row.Id.Any(char.IsControl) ||
                row.Efforts.Count == 0 || row.Efforts.Any(effort =>
                    effort is not ("none" or "minimal" or "low" or "medium" or "high" or "xhigh"))) {
                throw new InvalidDataException();
            }
            var levels = Array.AsReadOnly(row.Efforts.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
            ProviderModel model = row with { Efforts = levels };
            if (!models.TryGetValue(model.Id, out ProviderModel? other)) {
                models.Add(model.Id, model);
            } else if (other with { Efforts = levels } != model || !other.Efforts.SequenceEqual(levels)) {
                models[model.Id] = other with { UnavailableReason = "ambiguous_model" };
            }
        }
        // сравниваем имена после объединения одинаковых ID и до фильтрации для приложений
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var shared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ProviderModel model in models.Values) {
            if (!names.Add(model.DisplayName.Trim())) {
                shared.Add(model.DisplayName.Trim());
            }
        }
        if (shared.Count > 0) {
            foreach (ProviderModel model in models.Values.ToArray()) {
                if (shared.Contains(model.DisplayName.Trim())) {
                    models[model.Id] = model with { SharedName = true };
                }
            }
        }
        return models;
    }

    public void Dispose() {
        lock (registry.Gate) {
            registry.KeyChanged -= Invalidate;
            foreach (string id in providers.Keys) {
                CancelUpdate(id);
            }
        }
        foreach (IModelProvider provider in providers.Values) {
            provider.Dispose();
        }
    }
}
