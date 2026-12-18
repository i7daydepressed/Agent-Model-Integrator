using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ami.Protocol;

namespace Ami.Configuration;

internal sealed class GatewaySettings {
    public const int MaximumRequestBytes = 12 * 1024 * 1024;

    public required int RequestTimeoutSeconds { get; init; }
    public required int ActiveRequests { get; init; }
    public required int MaxHandlers { get; init; }
    public required RouteSettings[] Routes { get; init; }

    public static GatewaySettings Load() {
        string file = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        byte[] json = File.ReadAllBytes(file);
        var options = new JsonSerializerOptions {
            AllowDuplicateProperties = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            Converters = { new JsonStringEnumConverter<CacheConvention>(allowIntegerValues: false) }
        };
        GatewaySettings? settings = JsonSerializer.Deserialize<GatewaySettings>(json, options);
        if (settings is null) {
            throw new InvalidDataException();
        }

        settings.Validate();
        return settings;
    }

    internal void Validate() {
        if (RequestTimeoutSeconds is < 1 or > 1800 || ActiveRequests is < 1 or > 8 ||
            MaxHandlers is < 1 or > 16 || MaxHandlers < ActiveRequests || Routes is not { Length: >= 1 and <= 8 }) {
            throw new InvalidDataException();
        }

        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (RouteSettings route in Routes) {
            if (route is null || !route.IsValid() || !unique.Add(route.Alias)) {
                throw new InvalidDataException();
            }
        }
    }

    public static int Port => NumberFromEnvironment("AMI_PORT", 4080, 1024, 65535);

    public static int? ReadCompactionLimit() {
        string? mode = Environment.GetEnvironmentVariable("AMI_COMPACTION_MODE");
        // при возврате к прежнему образу используется числовой порог даже в режиме auto
        int manualLimit = NumberFromEnvironment("AMI_AUTO_COMPACT_TOKEN_LIMIT", 258000, 1, 900000);
        return mode switch {
            null or "manual" => manualLimit,
            "auto" => null,
            _ => throw new InvalidDataException()
        };
    }

    internal static int NumberFromEnvironment(string name, int fallback, int minimum, int maximum) {
        string? value = Environment.GetEnvironmentVariable(name);
        if (value is null) {
            return fallback;
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
            number < minimum || number > maximum) {
            throw new InvalidDataException();
        }
        return number;
    }
}

internal sealed class RouteSettings {
    public required string Alias { get; init; }
    public required string ProviderModel { get; init; }
    public required string DisplayName { get; init; }
    public required CacheConvention CacheConvention { get; init; }
    public required int ParallelRequests { get; init; }
    public required int QueueLength { get; init; }

    public bool IsValid() {
        return Alias is { Length: > 0 and <= 128 } && Alias.All(IsIdentifier) &&
               ProviderModel is { Length: > 0 and <= 160 } && ProviderModel.All(c => IsIdentifier(c) || c == '/') &&
               DisplayName is { Length: > 0 and <= 160 } && !DisplayName.Any(char.IsControl) &&
               Enum.IsDefined(CacheConvention) && ParallelRequests is >= 1 and <= 8 && QueueLength is >= 0 and <= 12;
    }

    private static bool IsIdentifier(char character) {
        return char.IsAsciiLetterOrDigit(character) || character is '-' or '.' or '_';
    }
}
