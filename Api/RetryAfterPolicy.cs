using System.Globalization;
using System.Net.Http.Headers;

namespace Ami.Api;

internal static class RetryAfterPolicy {
    internal const int MaximumSeconds = 60;

    // не ускоряем долгую паузу и не превращаем поврежденное поле в отсутствие заголовка
    public static int? Read(HttpResponseHeaders headers, DateTimeOffset now, int? missing = null) {
        if (!headers.NonValidated.TryGetValues("Retry-After", out var values)) {
            return missing;
        }
        if (values.Count != 1) {
            return null;
        }

        string raw = values.First().Trim(' ', '\t');
        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds)) {
            return seconds is > 0 and <= MaximumSeconds && raw.All(char.IsAsciiDigit) ? seconds : null;
        }

        if (!DateTimeOffset.TryParseExact(raw, "r", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ||
            date.ToString("r", CultureInfo.InvariantCulture) != raw) {
            return null;
        }
        double wait = (date - now).TotalSeconds;
        return wait is > 0 and <= MaximumSeconds ? (int)Math.Ceiling(wait) : null;
    }
}
