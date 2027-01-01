namespace Ami.Dto;

internal enum KeyOutcome : byte {
    Denied,
    Opened,
    Saved,
    Invalid,
    Failed,
    Changed,
    Restored,
    AccessFailed,
    TemporaryAccess,
    AccessCancelled,
    Duplicate
}
