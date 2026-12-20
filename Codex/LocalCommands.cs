using System.Text;
using System.Text.Json.Nodes;
using Ami.Configuration;

namespace Ami.Codex;

internal static class LocalCommands {
    public static async Task<int> RunAsync(LocalAddress address, string[] args) {
        if (args is ["search-allow", ..] or ["search-off"] or ["search-status"]) {
            return SearchCommands.Run(args);
        }

        if (args is ["config"] or ["config", "--default"] or ["config", "--cli"]) {
            Console.Write(GenerateProfile(address, args.Length == 2, args is [_, "--cli"]));
            return 0;
        }

        var transport = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false };
        using var client = new HttpClient(transport);
        client.BaseAddress = new Uri(address.BaseUrl + "/");

        if (args is ["health"]) {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            JsonNode? status = await client.GetFromJsonAsync<JsonNode>("health", timeout.Token);
            if (status?["ready"]?.GetValue<bool>() != true) {
                return 1;
            }
            Console.WriteLine("AMI: ready");
            return 0;
        }

        if (args is ["smoke"] or ["smoke", "--tools"] or ["smoke", "--search"]) {
            var probe = new ModelProbe(client);
            return await probe.RunAsync(args.Length > 1 ? args[1] : "");
        }

        Console.Error.WriteLine("ami serve | health | config [--default|--cli] | smoke [--tools|--search] | " +
            "search-allow mcp|native | search-status | search-off");
        return 2;
    }

    internal static string GenerateProfile(LocalAddress address, bool defaults, bool cli) {
        var text = new StringBuilder();
        if (defaults || cli) {
            text.AppendLine("model_provider = \"gigachat-4-708b\"");
            text.AppendLine("model = \"giga4-708b\"");
            text.AppendLine("model_reasoning_effort = \"none\"");
            text.AppendLine();
        }
        text.AppendLine("[model_providers.gigachat-4-708b]");
        text.AppendLine("name = \"GigaChat 4 708B\"");
        text.AppendLine($"base_url = \"{address.BaseUrl}\"");
        text.AppendLine($"model_catalog_url = \"{address.BaseUrl}/models\"");
        text.AppendLine("wire_api = \"responses\"");
        if (cli) {
            text.AppendLine("experimental_bearer_token = \"ami-loopback\"");
        }
        return text.ToString();
    }
}
