namespace Ami.Desktop;

internal enum ServiceState {
    Stopped,
    Starting,
    SlowStart,
    Ready,
    Occupied,
    AlreadyRunning,
    Failed,
    StateError,
    Unsupported,
    Lost,
    Stopping,
    StopTimeout
}
