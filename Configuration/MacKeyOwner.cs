using System.Collections.Concurrent;

namespace Ami.Configuration;

internal sealed class MacKeyOwner : IDisposable {
    private static readonly Lazy<KeyOwnerNative> Native = new(() => new KeyOwnerNative());
    private static readonly ConcurrentDictionary<long, TaskCompletionSource<bool>> Requests = new();
    private static readonly ConcurrentDictionary<long, MacKeyOwner> Watchers = new();
    private static readonly KeyOwnerNative.OwnerResult ResultCallback = CompleteRequest;
    private static readonly KeyOwnerNative.OwnerLock LockCallback = NotifyLock;
    private static long identifier;

    private readonly object gate = new();
    private CancellationTokenSource? active;
    private KeyOwnerNative? watcherApi;
    private Action? onLock;
    private nint watcher;
    private long watchId;
    private bool disposed;

    // каждый запрос создает новый контекст системной проверки
    public async Task<bool> ConfirmAsync(CancellationToken cancellation) {
        if (!OperatingSystem.IsMacOS() || cancellation.IsCancellationRequested) {
            return false;
        }

        CancellationTokenSource request;
        lock (gate) {
            if (disposed || active is not null) {
                return false;
            }
            request = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            active = request;
        }

        try {
            bool confirmed = await ConfirmNativeAsync(request.Token).ConfigureAwait(false);
            lock (gate) {
                return confirmed && !disposed && !request.IsCancellationRequested;
            }
        } catch (Exception) {
            return false;
        } finally {
            lock (gate) {
                active = null;
                request.Dispose();
            }
        }
    }

    private static async Task<bool> ConfirmNativeAsync(CancellationToken cancellation) {
        KeyOwnerNative api = Native.Value;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        long id = Interlocked.Increment(ref identifier);
        if (!Requests.TryAdd(id, completion)) {
            return false;
        }

        nint handle = 0;
        try {
            handle = api.CreateRequest(id, ResultCallback);
            if (handle == 0) {
                return false;
            }

            using var registration = cancellation.Register(() => api.CancelRequest(handle));
            if (!cancellation.IsCancellationRequested) {
                api.StartRequest(handle);
            }
            bool confirmed = await completion.Task.ConfigureAwait(false);
            return confirmed && !cancellation.IsCancellationRequested;
        } finally {
            Requests.TryRemove(id, out _);
            if (handle != 0) {
                api.CancelRequest(handle);
                api.ReleaseRequest(handle);
            }
        }
    }

    // регистрация на главном потоке приложения
    public void Watch(Action onLock) {
        ArgumentNullException.ThrowIfNull(onLock);
        if (!OperatingSystem.IsMacOS()) {
            throw new PlatformNotSupportedException();
        }

        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (watcher != 0) {
                throw new InvalidOperationException("Наблюдение за сеансом уже установлено.");
            }

            long id = Interlocked.Increment(ref identifier);
            if (!Watchers.TryAdd(id, this)) {
                throw new InvalidOperationException("Не удалось установить наблюдение за сеансом.");
            }
            this.onLock = onLock;
            watchId = id;

            try {
                watcherApi = Native.Value;
                watcher = watcherApi.StartWatch(id, LockCallback);
                if (watcher == 0) {
                    throw new InvalidOperationException();
                }
            } catch (Exception) {
                Watchers.TryRemove(id, out _);
                watchId = 0;
                this.onLock = null;
                watcherApi = null;
                throw new InvalidOperationException("Не удалось установить наблюдение за сеансом.");
            }
        }
    }

    private static void CompleteRequest(long id, int confirmed) {
        if (Requests.TryGetValue(id, out var completion)) {
            completion.TrySetResult(confirmed == 1);
        }
    }

    private static void NotifyLock(long id) {
        if (Watchers.TryGetValue(id, out MacKeyOwner? owner)) {
            owner.LockSession();
        }
    }

    private void LockSession() {
        Action? callback;
        lock (gate) {
            if (disposed) {
                return;
            }
            active?.Cancel();
            callback = onLock;
        }

        // исключение из управляемого callback не выходит в нативный код
        try {
            callback?.Invoke();
        } catch (Exception) {
            // закрытие окна выполняет вызывающее приложение
        }
    }

    public void Dispose() {
        KeyOwnerNative? api;
        nint handle;
        lock (gate) {
            if (disposed) {
                return;
            }
            disposed = true;
            active?.Cancel();
            Watchers.TryRemove(watchId, out _);
            watchId = 0;
            onLock = null;
            api = watcherApi;
            watcherApi = null;
            handle = watcher;
            watcher = 0;
        }

        if (handle != 0) {
            api!.StopWatch(handle);
        }
    }
}
