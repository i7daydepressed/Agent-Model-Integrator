using Ami.Configuration;
using Ami.Dto;

namespace Ami.Services;

internal sealed class ConnectionRegistry {
    private readonly IProviderVault vault;
    private readonly ConnectionSettingsStore store;
    private Dictionary<string, ProviderBinding> bindings;
    private readonly HashSet<ModelIdentity> verified = [];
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
        foreach ((string provider, ProviderBinding binding) in bindings) {
            _ = ReadKey(provider, binding.Revision);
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

    private void ChangeKey(string providerId, string? key) {
        if (!store.Accepts(providerId)) {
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
                next[providerId] = new ProviderBinding(revision, []);
                vault.Write(providerId, revision.ToString("N") + "." + key);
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
                } catch {
                    blocked.Add(providerId);
                    verified.RemoveWhere(model => model.ProviderId == providerId);
                    KeyChanged?.Invoke(providerId);
                    throw new IOException("vault_recovery_required");
                }
                throw;
            }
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

    public string? ReadKey(string providerId, Guid revision) {
        lock (Gate) {
            if (Revision(providerId) != revision) {
                return null;
            }
            try {
                string? entry = vault.Read(providerId);
                if (entry is not null && entry.StartsWith(revision.ToString("N") + ".", StringComparison.Ordinal)
                    && CloudCredential.IsValid(entry[33..])) {
                    locked.Remove(providerId);
                    return entry[33..];
                }
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
                locked.Add(providerId);
                verified.RemoveWhere(model => model.ProviderId == providerId);
                return null;
            } catch (InvalidDataException) {
                // поврежденную запись блокируем до замены ключа
            }
            blocked.Add(providerId);
            KeyChanged?.Invoke(providerId);
            verified.RemoveWhere(model => model.ProviderId == providerId);
            return null;
        }
    }

    public bool AccessVerified(ModelIdentity model) {
        lock (Gate) {
            return verified.Contains(model);
        }
    }

    public bool RecordProbe(ModelIdentity model, Guid revision, bool success, bool keyRejected = false) {
        lock (Gate) {
            if (Revision(model.ProviderId) != revision) {
                return false;
            }
            if (keyRejected) {
                // отказ относится ко всему ключу, но не к его замене или другому подключению
                verified.RemoveWhere(entry => entry.ProviderId == model.ProviderId);
                return false;
            }
            if (!Available(model)) {
                return false;
            }
            if (success) {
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
            if (suspended.Contains(model) || !Available(model) || !Configured(model.ProviderId)) {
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

    public void Reconcile(string providerId, IReadOnlySet<string> confirmedModels, string recipient) {
        lock (Gate) {
            catalogs[providerId] = new HashSet<string>(confirmedModels, StringComparer.Ordinal);
            if (!Configured(providerId)) {
                return;
            }
            ActionGrant[] current = bindings[providerId].Grants;
            ActionGrant[] kept = current.Where(grant =>
                confirmedModels.Contains(grant.ModelId) && grant.Recipient == recipient).ToArray();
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
