namespace Ami.Exceptions;

internal sealed class ProviderReplyException : IOException {
    public string PublicReason { get; }

    private ProviderReplyException(string reason) {
        PublicReason = reason;
    }

    public static ProviderReplyException UsageMismatch() {
        return new ProviderReplyException("Счётчики токенов в ответе модели не согласуются. Ответ не подтверждён.");
    }

    public static ProviderReplyException UnknownCache() {
        return new ProviderReplyException("Способ учёта кеша для этой модели пока неизвестен. Ответ не подтверждён.");
    }

    public static ProviderReplyException OutputLimit() {
        return new ProviderReplyException("Ответ модели превысил суммарный лимит AMI в 1 МиБ. Ответ не подтверждён.");
    }
}
