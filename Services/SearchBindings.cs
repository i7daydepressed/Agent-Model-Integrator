using System.Text.Json.Nodes;
using Ami.Codex;
using Ami.Dto;
using Ami.Serialization;

namespace Ami.Services;

// разрешение на действие сохраняется, подтверждение конкретного вызова живет только в памяти
internal sealed class SearchBindings(ConnectionRegistry registry, TimeProvider clock) {
    private const int Capacity = 1024;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private readonly Dictionary<string, Guid> responseChannels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Guid> mcpChannels = new(StringComparer.Ordinal);
    private readonly Dictionary<(Guid Client, string Thread), SearchContext> current = new();
    private readonly Dictionary<string, ExpectedSearch> pending = new(StringComparer.Ordinal);

    // пара предоставляется доверенным адаптером до запуска, из HTTP ее создать нельзя
    internal void BindClient(string responses, string mcp) {
        if (string.IsNullOrWhiteSpace(responses) || string.IsNullOrWhiteSpace(mcp) || responses == mcp ||
            responseChannels.ContainsKey(mcp) || mcpChannels.ContainsKey(responses) ||
            responseChannels.ContainsKey(responses) || mcpChannels.ContainsKey(mcp)) {
            throw new InvalidOperationException();
        }
        Guid client = Guid.NewGuid();
        responseChannels.Add(responses, client);
        mcpChannels.Add(mcp, client);
    }

    internal bool HasClient => mcpChannels.Count > 0;

    public bool IsBound(string? channel) => channel is not null && mcpChannels.ContainsKey(channel);

    private void Forget(Guid client, string? thread) {
        foreach (var key in current.Keys.Where(key => key.Client == client &&
            (thread is null || thread == key.Thread)).ToArray()) {
            current.Remove(key);
        }
    }

    public void Invalidate(IHeaderDictionary headers) {
        string? channel = CodexTurnReader.Channel(headers);
        if (channel is not null && responseChannels.TryGetValue(channel, out Guid client)) {
            lock (registry.Gate) {
                Forget(client, CodexTurnReader.FromResponse(headers)?.ThreadId);
            }
        }
    }

    public SearchContext? Begin(IHeaderDictionary headers, string alias, ModelIdentity model) {
        string? channel = CodexTurnReader.Channel(headers);
        if (channel is null || !responseChannels.TryGetValue(channel, out Guid client)) {
            return null;
        }
        CodexTurn? turn = CodexTurnReader.FromResponse(headers);
        lock (registry.Gate) {
            if (turn is null || turn.Alias != alias) {
                Forget(client, null);
                return null;
            }
            var key = (client, turn.ThreadId);
            if (registry.SearchGrant(model) is not Guid grant) {
                current.Remove(key);
                return null;
            }
            var context = new SearchContext(client, turn, model, grant);
            if (current.TryGetValue(key, out SearchContext? old) && old == context) {
                return old;
            }
            if (current.Count >= Capacity) {
                current.Remove(current.Keys.First());
            }
            current[key] = context;
            return context;
        }
    }

    public void Register(SearchContext context, JsonObject item) {
        if (CodexTurnReader.Text(item["namespace"]) != "mcp__ami_search" ||
            CodexTurnReader.Text(item["name"]) != "web_search" ||
            CodexTurnReader.Text(item["call_id"]) is not { Length: <= 256 } call ||
            CodexTurnReader.Text(item["id"]) is not string id ||
            CodexTurnReader.Text(item["arguments"]) is not string arguments) {
            return;
        }
        JsonObject parsed = JsonInput.ParseObject(arguments, default);
        if (parsed.Count != 1 || CodexTurnReader.Text(parsed["query"]) is not string query ||
            !SearchPermissionStore.IsValidQuery(query)) {
            return;
        }

        lock (registry.Gate) {
            if (!Active(context)) {
                return;
            }
            foreach (var entry in pending) {
                if (clock.GetElapsedTime(entry.Value.Start) >= Lifetime) {
                    pending.Remove(entry.Key);
                }
            }
            if (pending.Count >= Capacity) {
                pending.Remove(pending.Keys.First());
            }
            pending.Add(id, new ExpectedSearch(context, call, query, clock.GetTimestamp()));
        }
    }

    public ExpectedSearch? Claim(string? channel, JsonObject? metadata, string query) {
        if (channel is null || !mcpChannels.TryGetValue(channel, out Guid client) || metadata is null ||
            CodexTurnReader.Text(metadata["itemId"]) is not string itemId ||
            CodexTurnReader.Text(metadata["callId"]) is not string callId ||
            CodexTurnReader.FromCall(metadata) is not CodexTurn turn) {
            return null;
        }
        lock (registry.Gate) {
            if (!pending.TryGetValue(itemId, out ExpectedSearch? call) || call.Context.Client != client ||
                call.CallId != callId || call.Query != query || call.Context.Turn != turn || !Valid(call)) {
                return null;
            }
            pending.Remove(itemId);
            return call;
        }
    }

    private bool Active(SearchContext context) {
        return current.TryGetValue((context.Client, context.Turn.ThreadId), out SearchContext? active) &&
            ReferenceEquals(active, context) && registry.SearchGrant(context.Model) == context.Grant;
    }

    private bool Valid(ExpectedSearch call) {
        return clock.GetElapsedTime(call.Start) < Lifetime && Active(call.Context);
    }

    // проверка и начало отправки упорядочены относительно отзыва и смены модели
    public Task<HttpResponseMessage>? Dispatch(
        ExpectedSearch call,
        Func<Task<HttpResponseMessage>> send,
        CancellationToken cancellation) {
        lock (registry.Gate) {
            cancellation.ThrowIfCancellationRequested();
            return Valid(call) ? send() : null;
        }
    }
}
