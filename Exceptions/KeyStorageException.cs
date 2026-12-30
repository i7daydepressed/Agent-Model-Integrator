using Ami.Dto;

namespace Ami.Exceptions;

internal sealed class KeyStorageException(KeyStage stage, int status = 0) : IOException {
    public KeyProblem Problem { get; } = new(stage, status);
}
