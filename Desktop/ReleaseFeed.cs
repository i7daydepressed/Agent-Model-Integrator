using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ami.Desktop;

internal static class ReleaseFeed {
    public const string Repository = "i7daydepressed/Agent-Model-Integrator";
    public const string Home = "https://github.com/" + Repository;
    private const string Endpoint = "https://api.github.com/repos/" + Repository + "/releases/latest";

    // один публичный запрос по кнопке, без профиля, ключей и истории
    // https://docs.github.com/en/rest/releases/releases#get-the-latest-release
    public static async Task<string> LatestAsync(CancellationToken cancellation) {
        using var transport = new SocketsHttpHandler {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ActivityHeadersPropagator = null
        };
        using var client = new HttpClient(transport) {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = 1024 * 1024
        };
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
        request.Headers.UserAgent.ParseAdd("AgentModelIntegrator");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using HttpResponseMessage result = await client.SendAsync(request, cancellation).ConfigureAwait(false);
        if (result.StatusCode != HttpStatusCode.OK) {
            throw new HttpRequestException();
        }
        return Tag(await result.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false));
    }

    // адрес страницы строим сами только из номера стабильного выпуска
    internal static string Tag(ReadOnlyMemory<byte> bytes) {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        JsonElement item = document.RootElement;
        if (item.GetProperty("draft").ValueKind != JsonValueKind.False ||
            item.GetProperty("prerelease").ValueKind != JsonValueKind.False ||
            item.GetProperty("tag_name").GetString() is not string tag || !ValidTag(tag)) {
            throw new InvalidDataException();
        }
        return tag;
    }

    private static bool ValidTag(string tag) => tag.Length <= 33 &&
        Regex.IsMatch(tag, @"\Av(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\z",
            RegexOptions.CultureInvariant) && Version.TryParse(tag[1..], out _);

    internal static string Compare(string installed, string tag) {
        if (!ValidTag(tag)) {
            throw new InvalidDataException();
        }
        string[] parts = installed.Split('+', 2)[0].Split('-', 2);
        if (!Version.TryParse(parts[0], out Version? local) || local.Build < 0 || local.Revision >= 0) {
            return $"На GitHub опубликована {tag}. Сравнить версии не удалось.";
        }
        var available = Version.Parse(tag[1..]);
        if (available > local || available == local && parts.Length > 1) {
            return $"Доступна стабильная версия {tag}.";
        }
        return available == local ? $"У вас последняя стабильная версия {tag}." :
            $"Установленная сборка новее стабильной версии {tag}.";
    }
}
