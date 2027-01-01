namespace Ami.Dto;

// только для защищенного окна, без значения ключа
internal sealed record KeyProviderEntry(
    string Id,
    Guid Revision,
    KeyProviderConfig Config,
    KeySlot Slot,
    KeyProblem Problem);
