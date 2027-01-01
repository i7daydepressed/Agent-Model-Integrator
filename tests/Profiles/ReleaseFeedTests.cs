using System.Text;
using System.Text.Json;
using Ami.Desktop;

namespace Ami.Tests;

internal static class ReleaseFeedTests {
    public static void Run() {
        string Tag(string input) => ReleaseFeed.Tag(Encoding.UTF8.GetBytes(input));
        const string stable = """{"tag_name":"v0.2.0","draft":false,"prerelease":false,"html_url":"https://example.org"}""";
        string tag = Tag(stable);
        if (tag != "v0.2.0" || !ReleaseFeed.Compare("0.2.0+local", tag).Contains("последняя") ||
            !ReleaseFeed.Compare("0.2.0-dev.026", tag).Contains("Доступна") ||
            !ReleaseFeed.Compare("0.2.0-dev.026", "v0.1.5").Contains("новее") ||
            !ReleaseFeed.Compare("0.2.9", "v0.2.10").Contains("Доступна") ||
            !ReleaseFeed.Compare("unknown", tag).Contains("не удалось")) {
            throw new InvalidDataException("Сравнение версий");
        }

        foreach (string body in new[] {
            stable.Replace("false", "true"),
            stable.Replace("v0.2.0", "v0.2.0-alpha"),
            stable.Replace("v0.2.0", "v0.2.0/../other"),
            stable.Replace("v0.2.0", "v0.2.00"),
            stable.Replace("v0.2.0", "v0.2.999999999999"),
            stable.Replace("{", "{\"draft\":false,"),
            "{", "{}"
        }) {
            try {
                _ = Tag(body);
            } catch (Exception error) when (error is JsonException or InvalidDataException or KeyNotFoundException) {
                continue;
            }
            throw new InvalidDataException("Приняты неверные сведения о выпуске");
        }
        Console.WriteLine("PASS  Стабильный выпуск, тестовая сборка, отказ при неверном ответе GitHub");
    }
}
