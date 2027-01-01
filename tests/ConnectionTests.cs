using System.Text.Json;
using System.Text.Json.Nodes;
using Ami.Configuration;
using Ami.Dto;
using Ami.Exceptions;
using Ami.Services;
using Microsoft.AspNetCore.Http;

namespace Ami.Tests;

internal static class ConnectionTests {
    private static readonly ModelIdentity First = new("cloudru", "one");
    private static readonly ModelIdentity Other = new("cloudru", "two");
    private static readonly ModelIdentity Peer = new("sber", "one");
    private static int passed;

    public static void Run() {
        if (OperatingSystem.IsWindows()) {
            return;
        }
        var directory = Directory.CreateTempSubdirectory("ami-settings-");
        try {
            string file = Path.Combine(directory.FullName, "connections.json");
            var store = new ConnectionSettingsStore(directory.FullName);
            var vault = new MemoryVault();
            var registry = new ConnectionRegistry(vault, store);
            CheckExtra(directory.FullName, vault, store);
            Require(!registry.Configured(First.ProviderId));
            Reject<InvalidDataException>(() => registry.ReplaceKey("cloudru", "bad\nkey"));
            registry.ReplaceKey("cloudru", "fixture-first");
            registry.ReplaceKey("sber", "fixture-peer");
            Guid revision = registry.Revision("cloudru")!.Value;
            Require(registry.SearchGrant(First) is null && !registry.AccessVerified(First));
            registry.SetSearch(First, true);
            Guid grant = registry.SearchGrant(First)!.Value;
            registry.SetSearch(First, true);
            Require(registry.SearchGrant(First) == grant);
            Require(registry.SearchGrant(Other) is null && registry.SearchGrant(Peer) is null);
            Require(registry.RecordProbe(First, revision, true));
            Require(registry.AccessVerified(First) && !registry.AccessVerified(Other));
            Require(File.GetUnixFileMode(file) == (UnixFileMode.UserRead | UnixFileMode.UserWrite));
            Require(!File.ReadAllText(file).Contains("fixture-", StringComparison.Ordinal));

            registry = new ConnectionRegistry(vault, store);
            Require(registry.SearchGrant(First) == grant && !registry.AccessVerified(First));
            Require(registry.ReadKey("cloudru", revision) == "fixture-first");
            CheckExpiry(registry);
            registry.SetSearch(Peer, true);
            Guid peerGrant = registry.SearchGrant(Peer)!.Value;
            vault.Locked = true;
            Reject<IOException>(() => registry.ReplaceKey("cloudru", "fixture-denied"));
            Require(registry.ReadKey("cloudru", revision) is null && registry.SearchGrant(First) is null);
            registry.SetSearch(First, false);
            vault.Locked = false;
            Require(registry.ReadKey("cloudru", revision) == "fixture-first" && registry.SearchGrant(First) is null);
            registry.SetSearch(First, true);
            Require(registry.SearchGrant(First) != grant);

            // отказ сохранения после записи ключа, прежняя запись должна восстановиться
            File.Move(file, file + ".saved");
            Directory.CreateDirectory(file);
            Reject<KeyStorageException>(() => registry.ReplaceKey("cloudru", "fixture-failed"));
            Reject<KeyStorageException>(() => registry.RemoveKey("cloudru"));
            Require(registry.ReadKey("cloudru", revision) == "fixture-first");
            Reject<InvalidDataException>(() => registry.SetSearch(First, false));
            Require(registry.SearchGrant(First) is null);
            Directory.Delete(file);
            File.Move(file + ".saved", file);
            registry.SetSearch(First, false);
            Require(new ConnectionRegistry(vault, store).SearchGrant(First) is null);

            registry.SetSearch(First, true);
            registry.SetSearch(Other, true);
            registry.Reconcile("cloudru", new HashSet<string> { "two" }, "exa");
            Require(registry.SearchGrant(First) is null && registry.SearchGrant(Other) is not null);
            Require(!registry.RecordProbe(First, revision, true));
            Reject<InvalidOperationException>(() => registry.SetSearch(First, true));
            registry.Reconcile("cloudru", new HashSet<string> { "two", "one" }, "changed");
            Require(registry.SearchGrant(Other) is null && registry.SearchGrant(First) is null);
            registry.Reconcile("cloudru", new HashSet<string> { "one" }, "exa");
            registry.SetSearch(First, true);
            Require(registry.RecordProbe(First, revision, true));
            registry.ReplaceKey("cloudru", "fixture-new");
            Require(!registry.RecordProbe(First, revision, true) && !registry.AccessVerified(First));
            Require(registry.ReadKey("cloudru", revision) is null && registry.SearchGrant(First) is null);
            registry.SetSearch(First, true);
            vault.Write("cloudru", "mismatched");
            Require(!new ConnectionRegistry(vault, store).Configured("cloudru"));
            registry.RemoveKey("cloudru");
            Require(vault.Read("cloudru") is null && !registry.Configured("cloudru"));
            Require(new ConnectionRegistry(vault, store).SearchGrant(Peer) == peerGrant);
            File.WriteAllText(file, "{\"cloudru\":null}");
            Reject<InvalidDataException>(() => store.Load());
            File.WriteAllText(file, "{\"cloudru\":null,\"cloudru\":null}");
            Reject<JsonException>(() => store.Load());
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.GroupRead);
            Reject<InvalidDataException>(() => store.Load());
            Console.WriteLine($"PASS: подключения, ключи и права, проверок {passed}");
        } finally {
            directory.Delete(recursive: true);
        }
    }

    private static void CheckExtra(string directory, MemoryVault vault, ConnectionSettingsStore store) {
        foreach (string url in new[] { "http://host", "https://a@host", "https://host/#a", "https://host?a",
            "https://host/../api", "https://host/%2f", "https://host:0/", "https://host/a b" }) {
            Require(KeyProviderConfig.Create("Third", url, null) is null);
        }
        Require(KeyProviderConfig.Create("Cloud.ru", "https://third.example", null) is null);
        var first = KeyProviderConfig.Create("Third", "https://THIRD.example:443/base", null)!;
        var second = KeyProviderConfig.Create("Third", "https://other.example/v1", "same")!;
        Require(first.Address == "https://third.example/base/");
        var registry = new ConnectionRegistry(vault, store);
        registry.ReplaceKey("sber", "fixture-peer");
        registry.SetSearch(Peer, true);
        Guid? grant = registry.SearchGrant(Peer);
        var add = new KeyProviderEdit(null, null, first);
        Require(registry.EditProvider(add, "", false, out _) == KeyOutcome.Invalid);
        Require(registry.EditProvider(add, "fixture-extra", false, out string id) == KeyOutcome.Saved);
        Require(KeyProviderConfig.IsCustom(id) && registry.EditProvider(add, "another", false, out _) == KeyOutcome.Duplicate);
        Guid revision = registry.Revision(id)!.Value;
        var identity = new ModelIdentity(id, "same");
        registry.SetSearch(identity, true);
        registry = new ConnectionRegistry(vault, store);
        Require(registry.ReadKey(id, revision) == "fixture-extra" && registry.SearchGrant(identity) is not null);
        var change = new KeyProviderEdit(id, revision, second);
        Require(registry.EditProvider(new(id, revision, first), "", false, out _) == KeyOutcome.Saved &&
            registry.Revision(id) == revision && registry.SearchGrant(identity) is not null);
        Require(registry.EditProvider(change, "", false, out _) == KeyOutcome.Invalid);
        string file = Path.Combine(directory, "connections.json");
        string original = File.ReadAllText(file);
        Require(!original.Contains("fixture-"));
        File.WriteAllText(file, original.Replace(first.Address, second.Address, StringComparison.Ordinal));
        Require(!new ConnectionRegistry(vault, store).Configured(id));
        File.WriteAllText(file, original);
        vault.NextWriteError = new(KeyStage.Update, -25293);
        Reject<KeyStorageException>(() => registry.EditProvider(change, "fixture-other", false, out _));
        Require(registry.ReadKey(id, revision) == "fixture-extra" && File.ReadAllText(file) == original);
        Require(registry.EditProvider(change, "fixture-other", false, out _) == KeyOutcome.Saved);
        Require(registry.SearchGrant(identity) is null && registry.ReadKey(id, revision) is null);
        Require(registry.EditProvider(change, "fixture-old", false, out _) == KeyOutcome.Changed);
        var remove = new KeyProviderEdit(id, registry.Revision(id), null);
        Require(new ConnectionRegistry(vault, store).ReadKey(id, remove.Revision!.Value) == "fixture-other");
        Require(registry.EditProvider(remove, "", true, out _) == KeyOutcome.Saved);
        registry = new ConnectionRegistry(vault, store);
        Require(registry.CustomBindings().Count == 0 && vault.Read(id) is null);
        Require(grant is not null && registry.SearchGrant(Peer) == grant &&
            registry.ReadKey("sber", registry.Revision("sber")!.Value) == "fixture-peer");
        registry.RemoveKey("sber");
    }

    private static void CheckExpiry(ConnectionRegistry registry) {
        var clock = new SearchClock();
        var bindings = new SearchBindings(registry, clock);
        bindings.BindClient("response", "search");
        var turn = new JsonObject { ["thread_id"] = "chat", ["turn_id"] = "turn", ["model"] = "alias" };
        var headers = new HeaderDictionary {
            ["X-AMI-Channel"] = "response",
            ["x-codex-turn-metadata"] = turn.ToJsonString()
        };
        var metadata = new JsonObject {
            ["itemId"] = "item",
            ["callId"] = "call",
            ["threadId"] = "chat",
            ["x-codex-turn-metadata"] = turn
        };
        SearchContext context = bindings.Begin(headers, "alias", First)!;
        bindings.Register(context, new JsonObject {
            ["namespace"] = "mcp__ami_search",
            ["name"] = "web_search",
            ["id"] = "item",
            ["call_id"] = "call",
            ["arguments"] = "{\"query\":\"example\"}"
        });
        ExpectedSearch? call = bindings.Claim("search", metadata, "example");
        Require(call is not null);
        clock.Advance(TimeSpan.FromMinutes(2));
        Require(bindings.Dispatch(call!, () => throw new InvalidOperationException(), default) is null);
    }

    private static void Require(bool result) {
        if (!result) {
            throw new InvalidOperationException($"Проверка подключений {passed + 1}");
        }
        passed++;
    }

    private static void Reject<T>(Action operation) where T : Exception {
        try {
            operation();
        } catch (T) {
            passed++;
            return;
        }
        throw new InvalidOperationException($"Ожидался отказ {typeof(T).Name}");
    }
}
