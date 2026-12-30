using System.Text.Json;
using Ami.Configuration;
using Ami.Dto;

namespace Ami.Codex;

internal static class ModelCommands {
    public static async Task<int> RunAsync(string[] args) {
        if (!OperatingSystem.IsMacOS() || args is not (["catalog"] or ["ask", _, _, _])) {
            Console.Error.WriteLine("AMI: macOS · catalog | ask <провайдер> <ID модели> <effort>. Вопрос читается из stdin.");
            return 1;
        }
        try {
            string file = Path.Combine(ServiceLocation.DirectoryPath, "route");
            LocalAddress address = LocalAddress.Load(ServiceLocation.Port, allowCreation: false, file);
            GatewaySettings settings = GatewaySettings.Load();
            using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
            using var client = new HttpClient(handler) {
                BaseAddress = new Uri(address.BaseUrl + "/"),
                Timeout = TimeSpan.FromSeconds(settings.RequestTimeoutSeconds + 5)
            };
            using HttpResponseMessage response = args.Length == 1
                ? await client.GetAsync("catalog")
                : await AskAsync(client, settings, args[1], args[2], args[3]);
            if (!response.IsSuccessStatusCode) {
                string reason = (int)response.StatusCode switch {
                    400 => "проверьте провайдера, ID модели, effort и вопрос",
                    401 or 403 => "проверьте доступ выбранного подключения",
                    429 => "достигнут лимит запросов",
                    _ => "проверьте состояние службы и модели"
                };
                Console.Error.WriteLine($"AMI: HTTP {(int)response.StatusCode}, {reason}.");
                return 1;
            }
            using JsonDocument result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            JsonElement data = result.RootElement;
            if (args.Length == 1 ? data.GetProperty("providers").ValueKind != JsonValueKind.Array
                : data.GetProperty("status").GetString() != "completed") {
                throw new InvalidDataException();
            }
            Console.WriteLine(data.GetRawText());
            return 0;
        } catch (Exception) {
            Console.Error.WriteLine("AMI: проверьте запуск службы, параметры выбора и ввод вопроса.");
            return 1;
        }
    }

    // выбираем ту же пару, что в Codex, вопрос не попадает в аргументы процесса
    private static async Task<HttpResponseMessage> AskAsync(
        HttpClient client, GatewaySettings settings, string provider, string model, string effort) {
        var adapter = new CodexModelCatalogAdapter(settings.Routes);
        string alias = adapter.Alias(new ModelIdentity(provider, model));
        const int maximumCharacters = 128 * 1024;
        char[] buffer = new char[maximumCharacters + 1];
        int count = await Console.In.ReadBlockAsync(buffer.AsMemory());
        if (count == buffer.Length || string.IsNullOrWhiteSpace(effort)) {
            throw new InvalidDataException();
        }
        string input = new(buffer, 0, count);
        if (string.IsNullOrWhiteSpace(input)) {
            throw new InvalidDataException();
        }
        var request = new { model = alias, reasoning = new { effort }, input, stream = false };
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(request);
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new("application/json");
        return await client.PostAsync("responses", content);
    }
}
