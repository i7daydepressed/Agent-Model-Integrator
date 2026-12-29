using Ami.Dto;

namespace Ami.Services;

internal static class TokenAccountingService {
    public static ClientUsage Normalize(ProviderUsage raw, CacheConvention convention) {
        if (raw.Input < 0 || raw.Cached < 0 || raw.Output < 0 || raw.Total < 0 ||
            raw.Reasoning is < 0 || raw.Reasoning > raw.Output) {
            throw new InvalidDataException("upstream_usage");
        }

        long fullInput;
        long expectedProviderTotal;
        checked {
            // порядок учета кеша задает маршрут
            switch (convention) {
                case CacheConvention.SeparateFromInputAndTotal:
                    fullInput = raw.Input + raw.Cached;
                    expectedProviderTotal = raw.Input + raw.Output;
                    break;
                case CacheConvention.Unconfirmed when raw.Cached == 0:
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

            if (expectedProviderTotal != raw.Total || raw.Cached > fullInput) {
                throw new InvalidDataException("upstream_usage");
            }

            long total = fullInput + raw.Output;
            return new ClientUsage(fullInput, raw.Cached, raw.Output, total, raw.Reasoning);
        }
    }
}
