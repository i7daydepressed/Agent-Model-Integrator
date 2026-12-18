namespace Ami.Protocol;

internal enum CacheConvention
{
    SeparateFromInputAndTotal,
    IncludedInInputAndTotal,
    IncludedInTotalOnly
}

// исходные показания и результат пересчета имеют разные типы
internal sealed record ProviderUsage(long Input, long Cached, long Output, long Total, long? Reasoning = null);
internal sealed record ClientUsage(long Input, long Cached, long Output, long Total, long? Reasoning = null);

internal static class TokenAccounting
{
    public static ClientUsage Normalize(ProviderUsage raw, CacheConvention convention)
    {
        if (raw.Input < 0 || raw.Cached < 0 || raw.Output < 0 || raw.Total < 0 ||
            raw.Reasoning is < 0 || raw.Reasoning > raw.Output)
        {
            throw new InvalidDataException("upstream_usage");
        }

        long fullInput;
        long expectedProviderTotal;
        checked
        {
            // порядок учета кеша задает маршрут
            switch (convention)
            {
                case CacheConvention.SeparateFromInputAndTotal:
                    fullInput = raw.Input + raw.Cached;
                    expectedProviderTotal = raw.Input + raw.Output;
                    break;
                case CacheConvention.IncludedInInputAndTotal:
                    fullInput = raw.Input;
                    expectedProviderTotal = fullInput + raw.Output;
                    break;
                case CacheConvention.IncludedInTotalOnly:
                    fullInput = raw.Input + raw.Cached;
                    expectedProviderTotal = fullInput + raw.Output;
                    break;
                default:
                    throw new InvalidDataException("upstream_usage");
            }

            if (expectedProviderTotal != raw.Total || raw.Cached > fullInput)
            {
                throw new InvalidDataException("upstream_usage");
            }

            long total = fullInput + raw.Output;
            return new ClientUsage(fullInput, raw.Cached, raw.Output, total, raw.Reasoning);
        }
    }
}
