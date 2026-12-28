using System.Diagnostics;

namespace Ami.Desktop;

internal sealed class ServiceSession(Process process) {
    public Process Process { get; } = process;
    public SemaphoreSlim WriteGate { get; } = new(1, 1);
    public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Reply { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Guid? Instance { get; set; }
    public bool ReadySeen { get; set; }
    public bool StopRequested { get; set; }
    public bool StopInProgress { get; set; }
    public bool StopFrame { get; set; }
    public ServiceState? Refusal { get; set; }
}
