namespace Ami.Dto;

internal enum KeyAction : byte {
    Open = 1,
    Close,
    AddCloud,
    AddSber,
    ReplaceCloud,
    ReplaceSber,
    RemoveCloud,
    RemoveSber,
    RestoreCloud,
    RestoreSber,
    SaveProvider,
    RemoveProvider,
    RestoreProvider
}
