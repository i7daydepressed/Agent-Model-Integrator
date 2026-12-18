namespace Ami.Dto;

// исходные показания и результат пересчета имеют разные типы
internal sealed record ProviderUsage(long Input, long Cached, long Output, long Total, long? Reasoning = null);
