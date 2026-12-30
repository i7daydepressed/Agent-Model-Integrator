using Ami.Dto;
using Ami.Configuration;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ami.Desktop;

internal sealed class ServiceClient : IDisposable {
    private const int MaxStatusLength = 8192;
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan StatusDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StopDelay = TimeSpan.FromSeconds(5);
    private static readonly Regex VersionPattern = new(@"\A[0-9]+(?:\.[0-9]+){1,3}(?:[-+][A-Za-z0-9.-]{1,40})?\z", RegexOptions.CultureInvariant);

    private readonly object gate = new();
    private ServiceSession? session;
    private ServiceStatus status = new(ServiceState.Stopped);
    private bool disposed;

    public event Action<ServiceStatus>? Changed;
    public event Action? SessionEnded;

    public ServiceStatus Status {
        get {
            lock (gate) {
                return status;
            }
        }
    }

    public KeyClient? Keys {
        get {
            lock (gate) {
                return status.State == ServiceState.Ready && !disposed ? session?.Keys : null;
            }
        }
    }

    public bool HasSession {
        get {
            lock (gate) {
                return session is not null;
            }
        }
    }

    public Task StartOrStatusAsync() {
        ServiceSession? existing;
        lock (gate) {
            if (disposed) {
                return Task.CompletedTask;
            }

            existing = session;
            if (existing is null) {
                StartLocked();
                return Task.CompletedTask;
            }
        }

        return RequestAsync("dashboard");
    }

    private void StartLocked() {
        string executable = DesktopPaths.ServiceExecutable;
        var info = new ProcessStartInfo {
            FileName = executable,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        info.ArgumentList.Add("service");

        SetStatusLocked(new(ServiceState.Starting));
        Process? process = null;
        try {
            process = KeyTransport.Start(info, out var keys);
            var run = new ServiceSession(process) {
                Keys = keys is null ? null : new KeyClient(keys)
            };
            session = run;
            _ = ObserveAsync(run);
            _ = WatchStartAsync(run);
        } catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException) {
            process?.Dispose();
            SetStatusLocked(new(ServiceState.Failed));
        }
    }

    private async Task WatchStartAsync(ServiceSession run) {
        await Task.Delay(StartDelay).ConfigureAwait(false);

        lock (gate) {
            if (session == run && status.State == ServiceState.Starting) {
                SetStatusLocked(new(ServiceState.SlowStart));
            }
        }
    }

    // одна команда за раз, только ответ с ее номером подтверждает изменение
    public async Task<bool> RequestAsync(string command, bool background = false) {
        ServiceSession? run;
        lock (gate) {
            run = session;
            if (run is null || !run.ReadySeen || run.StopRequested || disposed) {
                return false;
            }
        }
        if (!await run.CommandGate.WaitAsync(background ? 0 : Timeout.Infinite).ConfigureAwait(false)) {
            return false;
        }
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string id = Guid.NewGuid().ToString("N");
        try {
            lock (gate) {
                if (session != run || run.StopRequested || disposed) {
                    return false;
                }
                run.RequestId = id;
                run.Pending = pending;
                run.Cancellable = command == "reload" || command.StartsWith("probe-", StringComparison.Ordinal);
            }
            using var timeout = new CancellationTokenSource(run.Cancellable ? TimeSpan.FromSeconds(20) : StatusDelay);
            await SendAsync(run, id + ":" + command, timeout.Token).ConfigureAwait(false);
            return await pending.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        } catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException) {
            ConnectionUnavailable(run);
            return false;
        } finally {
            lock (gate) {
                run.RequestId = null;
                run.Pending = null;
                run.Cancellable = false;
            }
            run.CommandGate.Release();
        }
    }

    public async Task CancelOperationAsync() {
        ServiceSession? run;
        string? id;
        lock (gate) {
            run = session;
            if (run is null || !run.Cancellable || run.StopRequested) {
                return;
            }
            id = run.RequestId;
        }
        try {
            using var timeout = new CancellationTokenSource(StatusDelay);
            await SendAsync(run, "cancel-" + id, timeout.Token).ConfigureAwait(false);
        } catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException) {
            ConnectionUnavailable(run);
        }
    }

    // выход только после подтвержденного завершения своего процесса
    public async Task<bool> StopAsync() {
        ServiceSession? run;
        lock (gate) {
            run = session;
            if (run is null) {
                SetStatusLocked(new(ServiceState.Stopped));
                return true;
            }

            if (run.StopInProgress) {
                return false;
            }

            run.StopRequested = true;
            run.Keys?.Dispose();
            run.Pending?.TrySetResult(false);
            run.StopInProgress = true;
            SetStatusLocked(new(ServiceState.Stopping));
        }

        using var timeout = new CancellationTokenSource(StopDelay);
        try {
            try {
                await SendAsync(run, "quit", timeout.Token).ConfigureAwait(false);
            } catch (Exception error) when (error is IOException or InvalidOperationException) {
                // даже потеря канала не доказывает остановку процесса
            }

            await run.Completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            return true;
        } catch (OperationCanceledException) {
            lock (gate) {
                if (session != run) {
                    return true;
                }

                run.StopInProgress = false;
                SetStatusLocked(new(ServiceState.StopTimeout));
                return false;
            }
        }
    }

    private static async Task SendAsync(ServiceSession run, string command, CancellationToken cancellation) {
        await run.WriteGate.WaitAsync(cancellation).ConfigureAwait(false);
        try {
            if (run.Process.HasExited) {
                return;
            }

            StreamWriter input = run.Process.StandardInput;
            await input.WriteLineAsync(command.AsMemory(), cancellation).ConfigureAwait(false);
            await input.FlushAsync(cancellation).ConfigureAwait(false);
        } finally {
            run.WriteGate.Release();
        }
    }

    // читаем только ограниченные сообщения собственного дочернего процесса
    private async Task ReadStatusesAsync(ServiceSession run) {
        char[] buffer = new char[1024];
        var line = new StringBuilder();
        bool dropped = false;
        try {
            StreamReader output = run.Process.StandardOutput;
            int count;
            while ((count = await output.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) != 0) {
                for (int index = 0; index < count; index++) {
                    char character = buffer[index];
                    if (character == '\n') {
                        if (dropped) {
                            InvalidStatus(run);
                        } else {
                            AcceptStatus(run, line.ToString());
                        }

                        line.Clear();
                        dropped = false;
                    } else if (!dropped) {
                        if (line.Length == DashboardSnapshot.MaxFrame) {
                            line.Clear();
                            dropped = true;
                        } else {
                            line.Append(character);
                        }
                    }
                }
            }

            if (line.Length != 0 || dropped) {
                InvalidStatus(run);
            }

            if (!run.Process.HasExited) {
                ConnectionClosed(run);
            }
        } catch (Exception error) when (error is IOException or InvalidOperationException) {
            ConnectionClosed(run);
        }
    }

    private async Task WaitForProcessExitAsync(ServiceSession run) {
        while (true) {
            try {
                if (!run.Process.HasExited) {
                    await run.Process.WaitForExitAsync().ConfigureAwait(false);
                }
                return;
            } catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) {
                // при сбое наблюдения сохраняем связь с исходным процессом и проверяем его повторно
                ConnectionUnavailable(run);
                await Task.Delay(500).ConfigureAwait(false);
            }
        }
    }

    private async Task ObserveAsync(ServiceSession run) {
        Task output = ReadStatusesAsync(run);
        Task errors = DiscardErrorsAsync(run);
        await WaitForProcessExitAsync(run).ConfigureAwait(false);
        try {
            // отказ мог прийти непосредственно перед выходом
            await Task.WhenAll(output, errors).WaitAsync(TimeSpan.FromMilliseconds(150)).ConfigureAwait(false);
        } catch (Exception error) when (error is TimeoutException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception) {
            // выход процесса уже подтвержден, дальнейший сбой чтения не должен задерживать завершение
        }

        lock (gate) {
            if (session == run) {
                session = null;
                if (run.StopRequested || run.StopFrame) {
                    SetStatusLocked(new(ServiceState.Stopped));
                } else {
                    SetStatusLocked(new(run.Refusal ?? (run.ReadySeen ? ServiceState.Lost : ServiceState.Failed)));
                }

                SessionEnded?.Invoke();
            }

            run.Completion.TrySetResult();
            run.Pending?.TrySetResult(false);
        }

        run.Keys?.Dispose();
        run.Process.Dispose();
    }

    private static async Task DiscardErrorsAsync(ServiceSession run) {
        try {
            await run.Process.StandardError.BaseStream.CopyToAsync(Stream.Null).ConfigureAwait(false);
        } catch (Exception error) when (error is IOException or InvalidOperationException) {
            // не публикуем содержимое stderr
        }
    }

    private void AcceptStatus(ServiceSession run, string line) {
        try {
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !TryGetString(root, "state", out string? state)) {
                InvalidStatus(run);
                return;
            }

            if (line.Length > MaxStatusLength && !root.TryGetProperty("dashboard", out _)) {
                InvalidStatus(run);
                return;
            }
            lock (gate) {
                if (session != run) {
                    return;
                }

                if (state == "ready") {
                    AcceptReadyLocked(run, root);
                } else if (state == "stopped") {
                    run.StopFrame = true;
                } else {
                    ServiceState? refusal = state switch {
                        "occupied" => ServiceState.Occupied,
                        "already_running" => ServiceState.AlreadyRunning,
                        "failed" => ServiceState.Failed,
                        "state_error" => ServiceState.StateError,
                        "unsupported" => ServiceState.Unsupported,
                        _ => null
                    };

                    if (refusal is null) {
                        MarkInvalidLocked(run);
                    } else {
                        run.Refusal = refusal;
                        if (!run.StopRequested) {
                            SetStatusLocked(new(refusal.Value));
                        }
                    }
                }
            }
        } catch (JsonException) {
            InvalidStatus(run);
        }
    }

    private void AcceptReadyLocked(ServiceSession run, JsonElement root) {
        if (!TryGetString(root, "version", out string? version) || version is null || version.Length > 80 ||
            !VersionPattern.IsMatch(version) || !root.TryGetProperty("pid", out JsonElement pid) ||
            pid.ValueKind != JsonValueKind.Number || !pid.TryGetInt32(out int value) || value != run.Process.Id ||
            !TryGetString(root, "instance", out string? instanceText) || !Guid.TryParse(instanceText, out Guid instance) ||
            instance == Guid.Empty || (run.Instance is Guid previous && previous != instance)) {
            MarkInvalidLocked(run);
            return;
        }

        if (!root.TryGetProperty("configured", out JsonElement field) ||
            field.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) {
            MarkInvalidLocked(run);
            return;
        }

        DashboardSnapshot? snapshot = null;
        if (run.ReadySeen) {
            if (!TryGetString(root, "requestId", out string? id) || id is null || id != run.RequestId ||
                run.Pending is null || run.Pending.Task.IsCompleted) {
                return;
            }
            if (!root.TryGetProperty("dashboard", out JsonElement data)) {
                MarkInvalidLocked(run);
                return;
            }
            snapshot = data.Deserialize<DashboardSnapshot>(JsonSerializerOptions.Web);
            if (snapshot is null || !snapshot.IsValid()) {
                MarkInvalidLocked(run);
                return;
            }
        }
        bool configured = field.GetBoolean();
        run.Instance = instance;
        run.ReadySeen = true;
        run.Refusal = null;
        if (!run.StopRequested) {
            SetStatusLocked(new(ServiceState.Ready, version, configured, snapshot));
            run.Pending?.TrySetResult(snapshot?.Outcome == "ok");
        }
    }

    private static bool TryGetString(JsonElement root, string key, out string? value) {
        value = null;
        if (root.TryGetProperty(key, out JsonElement field) && field.ValueKind == JsonValueKind.String) {
            value = field.GetString();
            return value is not null;
        }
        return false;
    }

    private void ConnectionUnavailable(ServiceSession run) {
        lock (gate) {
            MarkUnavailableLocked(run);
        }
    }

    private void InvalidStatus(ServiceSession run) {
        lock (gate) {
            MarkInvalidLocked(run);
        }
    }

    private void MarkInvalidLocked(ServiceSession run) {
        run.Pending?.TrySetResult(false);
        if (session == run && !run.StopRequested && run.Refusal is null) {
            SetStatusLocked(new(run.ReadySeen ? ServiceState.Lost : ServiceState.StateError));
        }
    }

    private void ConnectionClosed(ServiceSession run) {
        lock (gate) {
            if (session == run && !run.StopRequested && run.Refusal is null) {
                SetStatusLocked(new(ServiceState.Lost));
            }
        }
    }

    private void MarkUnavailableLocked(ServiceSession run) {
        if (session == run && !run.StopRequested && run.Refusal is null) {
            SetStatusLocked(new(run.ReadySeen ? ServiceState.Lost : ServiceState.SlowStart));
        }
    }

    private void SetStatusLocked(ServiceStatus next) {
        if (next != status) {
            status = next;
            Changed?.Invoke(next);
        }
    }

    public void Dispose() {
        lock (gate) {
            disposed = true;
            session?.Keys?.Dispose();
            try {
                session?.Process.StandardInput.Close();
            } catch (Exception error) when (error is IOException or InvalidOperationException) {
                // закрытие родителя также закрывает канал
            }
        }
    }
}
