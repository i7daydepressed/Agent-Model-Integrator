namespace Ami.Services;

internal sealed record ModelActivity(DateTimeOffset? AnsweredAt, string? Error, DateTimeOffset? RetryAt);
