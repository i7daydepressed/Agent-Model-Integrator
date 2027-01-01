using Ami.Configuration;
using Ami.Dto;
using Ami.Exceptions;

namespace Ami.Services;

internal sealed class ConnectionRegistry {
    private readonly IProviderVault vault;
    private readonly ConnectionSettingsStore store;
    private Dictionary<string, ProviderBinding> bindings;
    private Dictionary<ModelIdentity, ModelOverride> preferences;
    private readonly HashSet<ModelIdentity> verified = [];
    private readonly HashSet<string> rejectedKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<ModelIdentity, ModelActivity> activity = [];
    // живет только в памяти этого процесса, отдельно от обычных ответов в чате
    private readonly Dictionary<ModelIdentity, DashboardProbe> checks = [];
    private readonly Dictionary<string, HashSet<string>> catalogs = new(StringComparer.Ordinal);
    private readonly HashSet<string> stale = new(StringComparer.Ordinal);
    private readonly HashSet<string> locked = new(StringComparer.Ordinal);
    private readonly HashSet<ModelIdentity> suspended = [];
    private readonly HashSet<string> blocked = new(StringComparer.Ordinal);
    internal event Action<string>? KeyChanged;
    internal Lock Gate { get; } = new();

    public ConnectionRegistry(IProviderVault vault, ConnectionSettingsStore store) {
        this.vault = vault;
        this.store = store;
        bindings = store.Load();
        preferences = store.LoadModels();
        foreach ((string provider, ProviderBinding binding) in bindings) {
            _ = ReadKey(provider, binding.Revision);
        }
    }

    internal IReadOnlyDictionary<string, ProviderBinding> CustomBindings() {
        lock (Gate) {
            return bindings.Where(pair => pair.Value.Custom is not null).ToDictionary(StringComparer.Ordinal);
        }
    }

    internal KeyOutcome EditProvider(KeyProviderEdit edit, string key, bool remove, out string id) {
        lock (Gate) {
            id = edit.Id ?? "user-" + Guid.NewGuid().ToString("N");
            bool adding = edit.Id is null;
            if (!KeyProviderConfig.IsCustom(id) || adding != (edit.Revision is null) ||
                remove && (adding || key.Length != 0 || edit.Config is not null)) {
                return KeyOutcome.Invalid;
            }
            if (Revision(id) != edit.Revision ||
                InspectSlot(id, out _) != (adding ? KeySlot.Empty : KeySlot.Stored)) {
                return KeyOutcome.Changed;
            }
            if (remove) {
                ChangeKey(id, null);
                return KeyOutcome.Saved;
            }
            if (edit.Config is not { } config || !config.Valid()) {
                return KeyOutcome.Invalid;
            }
            var existing = CustomBindings();
            if (adding && existing.Count >= KeyProviderConfig.Maximum) {
                return KeyOutcome.Invalid;
            }
            foreach ((string other, ProviderBinding binding) in existing) {
                if (other != id && config.Name.Equals(binding.Custom!.Name, StringComparison.OrdinalIgnoreCase)) {
                    return KeyOutcome.Duplicate;
                }
            }

            // оставляем ключ только при неизменном получателе
            if (!adding && key.Length == 0) {
                if (existing[id].Custom!.Address != config.Address) {
                    return KeyOutcome.Invalid;
                }
                if (existing[id].Custom == config) {
                    return KeyOutcome.Saved;
                }
                key = ReadKey(id, existing[id].Revision) ?? "";
            }
            if (!CloudCredential.IsValid(key) || config.ManualModel == key || config.Name == key ||
                key.Length >= 8 && (config.Address.Contains(key, StringComparison.Ordinal) ||
                    config.Name.Contains(key, StringComparison.Ordinal) || config.ManualModel?.Contains(key, StringComparison.Ordinal) == true)) {
                return KeyOutcome.Invalid;
            }
            ChangeKey(id, key, config);
            return InspectSlot(id, out _) == KeySlot.Stored ? KeyOutcome.Saved : KeyOutcome.Failed;
        }
    }

    // только для доверенного управления, канал чата не может менять ключи
    public void ReplaceKey(string providerId, string key) {
        if (!CloudCredential.IsValid(key)) {
            throw new InvalidDataException();
        }
        ChangeKey(providerId, key);
    }

    public void RemoveKey(string providerId) => ChangeKey(providerId, null);

    private void ChangeKey(string providerId, string? key, KeyProviderConfig? custom = null) {
        if (!store.Accepts(providerId) || key is not null && KeyProviderConfig.IsCustom(providerId) != (custom is not null)) {
            throw new InvalidDataException();
        }

        lock (Gate) {
            string? old = vault.Read(providerId);
            var next = new Dictionary<string, ProviderBinding>(bindings);
            Guid revision = Guid.NewGuid();
            if (key is null) {
                next.Remove(providerId);
                vault.Delete(providerId);
            } else {
                next[providerId] = new ProviderBinding(revision, [], custom);
                vault.Write(providerId, next[providerId].Prefix(providerId) + key);
            }

            // версия есть в обеих записях, при рассогласовании запрещаем доступ
            try {
                store.Save(next);
            } catch {
                try {
                    if (old is null) {
                        vault.Delete(providerId);
                    } else {
                        vault.Write(providerId, old);
                    }
                } catch (Exception recovery) {
                    blocked.Add(providerId);
                    verified.RemoveWhere(model => model.ProviderId == providerId);
                    KeyChanged?.Invoke(providerId);
                    int status = recovery is KeyStorageException failure ? failure.Problem.Status : 0;
                    throw new KeyStorageException(KeyStage.Recovery, status);
                }
                throw new KeyStorageException(KeyStage.Settings);
            }
            rejectedKeys.Remove(providerId);
            ClearActivity(providerId);
            bindings = next;
            blocked.Remove(providerId);
            locked.Remove(providerId);
            catalogs.Remove(providerId);
            stale.Remove(providerId);
            KeyChanged?.Invoke(providerId);
            suspended.RemoveWhere(model => model.ProviderId == providerId);
            verified.RemoveWhere(model => model.ProviderId == providerId);
        }
    }

    internal bool StorageUnavailable(string providerId) {
        lock (Gate) {
            return locked.Contains(providerId) || blocked.Contains(providerId);
        }
    }

    // отсутствие записи в настройках не разрешает затереть неизвестную запись связки
    internal KeySlot InspectSlot(string providerId, out KeyProblem problem) {
        lock (Gate) {
            problem = default;
            if (!store.Accepts(providerId) || blocked.Contains(providerId)) {
                problem = new(KeyStage.Conflict);
                return KeySlot.Unavailable;
            }
            if (bindings.TryGetValue(providerId, out ProviderBinding? binding)) {
                return ReadKey(providerId, binding.Revision, out problem) is null ? KeySlot.Unavailable : KeySlot.Stored;
            }
            try {
                if (vault.Read(providerId) is null) {
                    locked.Remove(providerId);
                    return KeySlot.Empty;
                }
                problem = new(KeyStage.Conflict);
            } catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) {
                problem = error is KeyStorageException failure ? failure.Problem : new(KeyStage.Read);
            }
            locked.Add(providerId);
            return KeySlot.Unavailable;
        }
    }

    public bool Configured(string providerId) {
        lock (Gate) {
            return !blocked.Contains(providerId) && bindings.ContainsKey(providerId);
        }
    }

    public Guid? Revision(string providerId) {
        lock (Gate) {
            return Configured(providerId) ? bindings[providerId].Revision : null;
        }
    }

    public string? ReadKey(string providerId, Guid revision) => ReadKey(providerId, revision, out _);

    private string? ReadKey(string providerId, Guid revision, out KeyProblem problem) {
        lock (Gate) {
            problem = default;
            if (Revision(providerId) != revision) {
                return null;
            }
            try {
                string? entry = vault.Read(providerId);
                if (entry is not null && entry.StartsWith(bindings[providerId].Prefix(providerId), StringComparison.Ordinal)
                    && CloudCredential.IsValid(entry[33..])) {
                    locked.Remove(providerId);
                    return entry[33..];
                }
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
                problem = error is KeyStorageException failure ? failure.Problem : new(KeyStage.Read);
                locked.Add(providerId);
                verified.RemoveWhere(model => model.ProviderId == providerId);
                return null;
            } catch (InvalidDataException) {
                // поврежденную запись блокируем до замены ключа
            }
            problem = new(KeyStage.Conflict);
            blocked.Add(providerId);
            KeyChanged?.Invoke(providerId);
            verified.RemoveWhere(model => model.ProviderId == providerId);
            return null;
        }
    }

    internal ModelSettings? Settings(ModelIdentity model) {
        lock (Gate) {
            return preferences.TryGetValue(model, out ModelOverride? entry) &&
                Revision(model.ProviderId) == entry.Revision ? entry.Settings : null;
        }
    }

    // сначала записываем всю выборку одним файлом, затем применяем ее в памяти
    internal void SaveSettings(
        string providerId,
        Guid revision,
        IReadOnlyDictionary<ModelIdentity, (ModelSettings? Value, bool Available)> updates) {
        lock (Gate) {
            if (Revision(providerId) != revision || !catalogs.TryGetValue(providerId, out var known) ||
                stale.Contains(providerId) || locked.Contains(providerId)) {
                throw new InvalidOperationException();
            }
            var next = preferences.Values.Where(item => item.Revision == Revision(item.Identity.ProviderId))
                .ToDictionary(item => item.Identity);
            foreach (var (model, change) in updates) {
                if (model.ProviderId != providerId || change.Value is not null && !change.Value.IsValid()) {
                    throw new InvalidOperationException();
                }
                if (change.Value is null) {
                    next.Remove(model);
                } else {
                    next[model] = new ModelOverride(model, revision, change.Value);
                }
            }
            store.SaveModels(next.Values);
            foreach (var (model, change) in updates) {
                if (change.Available) {
                    known.Add(model.ModelId);
                } else {
                    known.Remove(model.ModelId);
                }
                // изменение заметки и списка клиентов сохраняет последнюю проверку
                ModelSettings? old = Settings(model);
                if ((old?.Mode ?? "default") != (change.Value?.Mode ?? "default") || !change.Available) {
                    checks.Remove(model);
                    activity.Remove(model);
                    verified.Remove(model);
                }
            }
            preferences = next;
        }
    }

    public bool AccessVerified(ModelIdentity model) {
        lock (Gate) {
            return verified.Contains(model);
        }
    }

    private void ClearActivity(string providerId, IReadOnlySet<string>? keep = null) {
        foreach (ModelIdentity identity in checks.Keys.Where(item => item.ProviderId == providerId &&
            keep?.Contains(item.ModelId) != true).ToArray()) {
            checks.Remove(identity);
        }
        foreach (ModelIdentity identity in activity.Keys.Where(item => item.ProviderId == providerId &&
            keep?.Contains(item.ModelId) != true).ToArray()) {
            activity.Remove(identity);
        }
    }

    internal DashboardProbe? LastCheck(ModelIdentity model) {
        lock (Gate) {
            return checks.GetValueOrDefault(model);
        }
    }

    internal void SaveCheck(ModelIdentity model, DashboardProbe result) {
        lock (Gate) {
            checks[model] = result;
        }
    }

    internal void RecordLocalError(ModelIdentity model, Guid revision, string error) {
        lock (Gate) {
            if (Revision(model.ProviderId) == revision && Available(model)) {
                activity[model] = new ModelActivity(LastActivity(model)?.AnsweredAt, error, null);
            }
        }
    }

    internal bool KeyRejected(string providerId) {
        lock (Gate) {
            return rejectedKeys.Contains(providerId);
        }
    }

    internal ModelActivity? LastActivity(ModelIdentity model) {
        lock (Gate) {
            return activity.GetValueOrDefault(model);
        }
    }

    internal bool HasSavedSearch(ModelIdentity model) {
        lock (Gate) {
            return Configured(model.ProviderId) && bindings[model.ProviderId].Grants.Any(grant =>
                grant.ModelId == model.ModelId && grant.Action == "web_search" && grant.Recipient == "exa");
        }
    }

    public bool RecordProbe(
        ModelIdentity model,
        Guid revision,
        bool success,
        bool keyRejected = false,
        string? error = null,
        int? retrySeconds = null) {
        lock (Gate) {
            if (Revision(model.ProviderId) != revision) {
                return false;
            }
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (keyRejected) {
                rejectedKeys.Add(model.ProviderId);
                foreach (var entry in activity.Keys.Where(item => item.ProviderId == model.ProviderId).ToArray()) {
                    activity[entry] = activity[entry] with { Error = "provider_auth", RetryAt = null };
                }
                activity[model] = new ModelActivity(LastActivity(model)?.AnsweredAt, "provider_auth", null);
                // отказ относится ко всему ключу, но не к его замене или другому подключению
                verified.RemoveWhere(entry => entry.ProviderId == model.ProviderId);
                return false;
            }
            if (!Available(model)) {
                return false;
            }
            DateTimeOffset? retryAt = retrySeconds is int seconds ? now.AddSeconds(seconds) : null;
            activity[model] = success
                ? new ModelActivity(now, null, null)
                : new ModelActivity(LastActivity(model)?.AnsweredAt, error, retryAt);
            if (success) {
                rejectedKeys.Remove(model.ProviderId);
                verified.Add(model);
            } else {
                verified.Remove(model);
            }
            return success;
        }
    }

    private bool Available(ModelIdentity model) {
        return !locked.Contains(model.ProviderId) && !stale.Contains(model.ProviderId) &&
            (!catalogs.TryGetValue(model.ProviderId, out var models) || models.Contains(model.ModelId));
    }

    public Guid? SearchGrant(ModelIdentity model) {
        lock (Gate) {
            if (suspended.Contains(model) || !Available(model) || !Configured(model.ProviderId) ||
                Settings(model) is { } settings && (!settings.Enabled || !settings.Includes(DashboardApplication.Codex))) {
                return null;
            }
            return bindings[model.ProviderId].Grants.SingleOrDefault(grant =>
                grant.ModelId == model.ModelId && grant.Action == "web_search" && grant.Recipient == "exa")?.Id;
        }
    }

    public void SetSearch(ModelIdentity model, bool allow) {
        lock (Gate) {
            if (string.IsNullOrWhiteSpace(model.ModelId) || !Configured(model.ProviderId) || allow && !Available(model)) {
                throw new InvalidOperationException();
            }
            bool saved = bindings[model.ProviderId].Grants.Any(grant => grant.ModelId == model.ModelId);
            if (!suspended.Contains(model) && saved == allow) {
                return;
            }
            ActionGrant[] other = bindings[model.ProviderId].Grants
                .Where(grant => grant.ModelId != model.ModelId).ToArray();
            ActionGrant[] grants = allow
                ? [.. other, new ActionGrant(model.ModelId, "web_search", "exa", Guid.NewGuid())]
                : other;
            SaveGrants(model.ProviderId, grants);
            suspended.Remove(model);
        }
    }

    public void SuspendCatalog(string providerId) {
        lock (Gate) {
            stale.Add(providerId);
            verified.RemoveWhere(model => model.ProviderId == providerId);
        }
    }

    public void Reconcile(
        string providerId,
        IReadOnlySet<string> confirmedModels,
        string recipient,
        IReadOnlySet<string>? searchable = null) {
        lock (Gate) {
            ClearActivity(providerId, confirmedModels);
            catalogs[providerId] = new HashSet<string>(confirmedModels, StringComparer.Ordinal);
            if (!Configured(providerId)) {
                return;
            }
            ActionGrant[] current = bindings[providerId].Grants;
            ActionGrant[] kept = current.Where(grant =>
                confirmedModels.Contains(grant.ModelId) && grant.Recipient == recipient &&
                (searchable is null || searchable.Contains(grant.ModelId))).ToArray();
            verified.RemoveWhere(model => model.ProviderId == providerId && !confirmedModels.Contains(model.ModelId));
            if (current.Length != kept.Length) {
                SaveGrants(providerId, kept);
            }
            stale.Remove(providerId);
        }
    }

    private void SaveGrants(string providerId, ActionGrant[] grants) {
        var next = new Dictionary<string, ProviderBinding>(bindings) {
            [providerId] = bindings[providerId] with { Grants = grants }
        };
        // при отказе записи блокируем отозванные права в этом процессе до повторного сохранения
        try {
            store.Save(next);
        } catch {
            foreach (ActionGrant revoked in bindings[providerId].Grants.Except(grants)) {
                suspended.Add(new ModelIdentity(providerId, revoked.ModelId));
            }
            throw;
        }
        bindings = next;
    }
}
