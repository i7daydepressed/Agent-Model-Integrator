namespace Ami.Dto;

// ответ не содержит значения ключа, даже при успешном чтении
internal sealed record KeyReceipt(
    KeyOutcome Outcome,
    KeySlot Cloud,
    KeySlot Sber,
    KeyProblem CloudProblem = default,
    KeyProblem SberProblem = default) {
    public const int CloudProblemOffset = 19;
    public const int SberProblemOffset = CloudProblemOffset + KeyProblem.Size;
    public const int Size = SberProblemOffset + KeyProblem.Size;
    public static KeyReceipt Denied { get; } = new(KeyOutcome.Denied, KeySlot.Unavailable, KeySlot.Unavailable);
}
