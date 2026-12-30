namespace Ami.Dto;

// ответ не содержит значения ключа, даже при успешном чтении
internal sealed record KeyReceipt(KeyOutcome Outcome, KeySlot Cloud, KeySlot Sber) {
    public static KeyReceipt Denied { get; } = new(KeyOutcome.Denied, KeySlot.Unavailable, KeySlot.Unavailable);
}
