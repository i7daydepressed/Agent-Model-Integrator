namespace Ami.Configuration;

internal static class ProviderId {
    // идентификатор задается регистрацией клиента, адреса в нем нет
    public static bool IsValid(string? id) {
        return id is { Length: > 0 and <= 48 } && id[0] is >= 'a' and <= 'z' &&
            id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');
    }
}
