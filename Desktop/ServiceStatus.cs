using Ami.Dto;

namespace Ami.Desktop;

internal sealed record ServiceStatus(
    ServiceState State,
    string? Version = null,
    bool? Configured = null,
    DashboardSnapshot? Dashboard = null) {
    public string CheckName => State switch {
        ServiceState.Stopped => "service_stopped",
        ServiceState.Starting => "service_starting",
        ServiceState.SlowStart => "service_slow_start",
        ServiceState.Ready => "service_ready",
        ServiceState.Occupied => "service_occupied",
        ServiceState.AlreadyRunning => "service_already_running",
        ServiceState.Failed => "service_failed",
        ServiceState.StateError => "service_state_error",
        ServiceState.Unsupported => "service_unsupported",
        ServiceState.Lost => "service_lost",
        ServiceState.Stopping => "service_stopping",
        ServiceState.StopTimeout => "service_stop_timeout",
        _ => "service_failed"
    };
}
