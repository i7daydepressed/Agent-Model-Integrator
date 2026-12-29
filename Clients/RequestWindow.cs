namespace Ami.Clients;

// один счетчик на пользователя службы, сохранение и замена ключа его не меняют
internal sealed class RequestWindow {
    private readonly Queue<long> started = new();
    private readonly SemaphoreSlim turn = new(1, 1);
    private readonly int limit;
    private readonly TimeSpan interval;
    private readonly TimeProvider time;
    private readonly Func<TimeSpan, CancellationToken, Task> wait;

    public RequestWindow(int limit, TimeSpan interval, TimeProvider? time = null,
        Func<TimeSpan, CancellationToken, Task>? wait = null) {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        this.limit = limit;
        this.interval = interval;
        this.time = time ?? TimeProvider.System;
        this.wait = wait ?? WaitAsync;
    }

    private Task WaitAsync(TimeSpan duration, CancellationToken cancellation) {
        return Task.Delay(duration, time, cancellation);
    }

    // защищаем проверку интервала и старт отправки, сетевой ответ ждем уже вне очереди
    public async Task<HttpResponseMessage?> SendAsync(
        Func<Task<HttpResponseMessage>?> start,
        CancellationToken cancellation,
        bool waitForSlot = true) {
        Task<HttpResponseMessage>? response;
        if (!await turn.WaitAsync(waitForSlot ? Timeout.Infinite : 0, cancellation)) {
            return null;
        }
        try {
            while (started.TryPeek(out long oldest)) {
                TimeSpan remaining = interval - time.GetElapsedTime(oldest);
                if (remaining <= TimeSpan.Zero) {
                    started.Dequeue();
                } else if (started.Count < limit) {
                    break;
                } else if (!waitForSlot) {
                    return null;
                } else {
                    await wait(remaining < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : remaining,
                        cancellation);
                }
            }

            cancellation.ThrowIfCancellationRequested();
            response = start();
            if (response is not null) {
                // после отправки место расходуется даже при обрыве или отказе поставщика
                started.Enqueue(time.GetTimestamp());
            }
        } finally {
            turn.Release();
        }
        return response is null ? null : await response;
    }
}
