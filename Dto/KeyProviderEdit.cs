using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ami.Dto;

// после описания идет нулевой байт и отдельное поле ключа
internal sealed record KeyProviderEdit(string? Id, Guid? Revision, KeyProviderConfig? Config) {
    public const int MaxMetadata = 4096;
    private static readonly JsonSerializerOptions Options = new() {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static KeyProviderEdit? Parse(ReadOnlySpan<byte> data) {
        try {
            return JsonSerializer.Deserialize<KeyProviderEdit>(data, Options);
        } catch (JsonException) {
            return null;
        }
    }
}
