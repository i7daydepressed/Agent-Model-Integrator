using System.Threading.RateLimiting;

namespace Ami.Configuration;

internal static class RequestLimits {
    public static ConcurrencyLimiter Create(int active, int waiting = 0) {
        var options = new ConcurrencyLimiterOptions {
            PermitLimit = active,
            QueueLimit = waiting,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        };
        return new ConcurrencyLimiter(options);
    }
}
