namespace Ami.Tests;

// ручные часы нужны только для проверки скользящего интервала, тайм-аут службы идет как обычно
internal sealed class QuotaClock : TimeProvider {
    private readonly object gate = new();
    private TaskCompletionSource? pending;
    private long timestamp;
    private long until;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref timestamp);

    public async Task WaitAsync(TimeSpan delay, CancellationToken cancellation) {
        TaskCompletionSource wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate) {
            if (pending is not null) {
                throw new InvalidOperationException();
            }
            until = timestamp + delay.Ticks;
            pending = wake;
        }
        try {
            await wake.Task.WaitAsync(cancellation);
        } finally {
            lock (gate) {
                pending = null;
            }
        }
    }

    public async Task<bool> HandleAsync(string command, CancellationToken cancellation) {
        if (command is "waiting" or "idle") {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            while (true) {
                lock (gate) {
                    if ((pending is not null) == (command == "waiting")) {
                        return true;
                    }
                }
                await Task.Delay(10, timeout.Token);
            }
        }
        int milliseconds = command switch {
            "minute" => 60000,
            "half" => 500,
            "edge" => 59499,
            "tick" => 1,
            _ => 0
        };
        if (milliseconds == 0) {
            return false;
        }
        lock (gate) {
            Interlocked.Add(ref timestamp, TimeSpan.FromMilliseconds(milliseconds).Ticks);
            if (timestamp >= until) {
                pending?.TrySetResult();
            }
        }
        return true;
    }
}
