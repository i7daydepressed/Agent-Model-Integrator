using System.Diagnostics;

namespace Ami.Desktop;

internal sealed class ServiceSession(Process process) {
    public KeyClient? Keys { get; init; }
    public Process Process { get; } = process;
    public SemaphoreSlim WriteGate { get; } = new(1, 1);
    public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public SemaphoreSlim CommandGate { get; } = new(1, 1);
    public string? RequestId { get; set; }
    public TaskCompletionSource<bool>? Pending { get; set; }
    public bool Cancellable { get; set; }
    public Guid? Instance { get; set; }
    public bool ReadySeen { get; set; }
    public bool StopRequested { get; set; }
    public bool StopInProgress { get; set; }
    public bool StopFrame { get; set; }
    public ServiceState? Refusal { get; set; }
}
