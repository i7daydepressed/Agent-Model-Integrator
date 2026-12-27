namespace Ami.Probe;

internal static class ProbeCatalog {
    // имена имитаторов не являются идентификаторами настоящих API
    private static readonly (string Provider, string Id, string Title)[] Entries = [
        ("cloud", "708", "GigaChat 4 708B"),
        ("sber", "708", "GigaChat 4 708B"),
        ("sber", "37", "GigaChat 4 37B")
    ];

    public static IEnumerable<object> ForCodex() {
        foreach (var model in Entries) {
            string provider = model.Provider == "cloud" ? "Cloud.ru" : "Sber AI Studio";
            yield return new {
                slug = $"{model.Provider}-{model.Id}",
                display_name = $"{provider} · {model.Title}",
                effort = "none"
            };
        }
    }

    public static int Resolve(string? slug, string? effort) {
        if (effort != "none") {
            return 0;
        }
        foreach (var model in Entries) {
            if (slug == $"{model.Provider}-{model.Id}") {
                return model.Provider == "cloud" ? 1 : 2;
            }
        }
        return 0;
    }
}
