namespace Ami.Dto;

// короткая проверка доступа, без истории диалога и данных подключения
internal sealed record DashboardProbe(
    string Effort,
    DateTimeOffset FinishedAt,
    long ElapsedMs,
    string? Answer,
    long? InputTokens,
    long? OutputTokens,
    string? Error,
    DateTimeOffset? RetryAt) {
    public const int MaxAnswer = 768;

    public bool IsValid() {
        return !string.IsNullOrWhiteSpace(Effort) && ElapsedMs >= 0 && InputTokens is not < 0 && OutputTokens is not < 0 &&
            (Error is null ? Answer is { Length: > 0 and <= MaxAnswer } : Answer is null);
    }
}
