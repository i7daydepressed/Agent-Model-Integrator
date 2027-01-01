using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ami.Dto;

// настройки одной пары провайдер и модель, без ключа и адреса
internal sealed record ModelSettings(int? Window, int? Threshold, string Mode) {
    public const int ContextPercent = 95;
    public static int Effective(int window) => (int)((long)window * ContextPercent / 100);

    public bool IsValid() {
        return Mode is "default" or "text" or "tools" &&
            Window is null or >= 2 && (Threshold is null || Window.HasValue && Threshold > 0 && Threshold <= Effective(Window.Value));
    }

    public string Command(string token) => "model-" + token + "-" + JsonSerializer.Serialize(this, Format);

    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web) {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static ModelSettings? Parse(string data) {
        try {
            var settings = JsonSerializer.Deserialize<ModelSettings>(data, Format);
            return settings?.IsValid() == true ? settings : null;
        } catch (JsonException) {
            return null;
        }
    }
}
