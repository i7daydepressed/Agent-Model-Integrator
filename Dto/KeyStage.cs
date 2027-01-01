namespace Ami.Dto;

internal enum KeyStage : byte {
    None,
    Access,
    Read,
    Add,
    Update,
    Delete,
    Settings,
    Recovery,
    Conflict,
    Locked,
    Approval
}
