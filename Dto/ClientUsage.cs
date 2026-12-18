namespace Ami.Dto;

internal sealed record ClientUsage(long Input, long Cached, long Output, long Total, long? Reasoning = null);
