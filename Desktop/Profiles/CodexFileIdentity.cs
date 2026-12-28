namespace Ami.Codex;

internal readonly record struct CodexFileIdentity(uint Device, ulong Id, uint Owner, UnixFileMode Mode);
