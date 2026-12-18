using System.Text.Encodings.Web;
using System.Text.Json;

namespace Ami.Serialization;

internal static class ChatJson {
    internal static readonly JsonSerializerOptions Options = new() {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}
