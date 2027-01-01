using Ami.Configuration;
using Ami.Exceptions;

namespace Ami.Tests;

internal sealed class MemoryVault : IProviderVault {
    private readonly Dictionary<string, string> keys = new(StringComparer.Ordinal);
    public string? DeniedProvider { get; set; }
    public bool Locked { get; set; }
    public bool LockAfterWrite { get; set; }
    public KeyStorageException? NextWriteError { get; set; }
    public KeyStorageException? DeleteError { get; set; }

    public string? Read(string providerId) {
        if (Locked) {
            throw new IOException();
        }
        if (DeniedProvider == providerId) {
            throw new KeyStorageException(Ami.Dto.KeyStage.Read, -25293);
        }
        return keys.GetValueOrDefault(providerId);
    }

    public void Write(string providerId, string key) {
        if (Locked) {
            throw new IOException();
        }
        if (NextWriteError is { } failure) {
            NextWriteError = null;
            throw failure;
        }
        keys[providerId] = key;
        Locked = LockAfterWrite;
    }

    public void Delete(string providerId) {
        if (Locked) {
            throw new IOException();
        }
        if (DeleteError is not null) {
            throw DeleteError;
        }
        keys.Remove(providerId);
    }
}
