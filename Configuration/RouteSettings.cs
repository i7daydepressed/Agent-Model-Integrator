using Ami.Dto;

namespace Ami.Configuration;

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
