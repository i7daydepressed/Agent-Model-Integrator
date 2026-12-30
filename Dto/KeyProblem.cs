using System.Buffers.Binary;

namespace Ami.Dto;

// по каналу управления передаем только этап операции и числовой ответ macOS
internal readonly record struct KeyProblem(KeyStage Stage, int Status = 0) {
    public const int Size = 5;

    public void Write(Span<byte> data) {
        data[0] = (byte)Stage;
        BinaryPrimitives.WriteInt32LittleEndian(data[1..], Status);
    }

    public static KeyProblem Read(ReadOnlySpan<byte> data) {
        var stage = (KeyStage)data[0];
        int status = BinaryPrimitives.ReadInt32LittleEndian(data[1..]);
        if (!Enum.IsDefined(stage) || (stage is KeyStage.None or KeyStage.Settings or KeyStage.Conflict or KeyStage.Locked && status != 0)) {
            throw new InvalidDataException();
        }
        return new KeyProblem(stage, status);
    }
}
