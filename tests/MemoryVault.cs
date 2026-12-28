using Ami.Configuration;

namespace Ami.Tests;

internal sealed class MemoryVault : IProviderVault {
    private readonly Dictionary<string, string> keys = new(StringComparer.Ordinal);
    public bool Locked { get; set; }

    public string? Read(string providerId) {
        if (Locked) {
            throw new IOException();
        }
        return keys.GetValueOrDefault(providerId);
    }

    public void Write(string providerId, string key) {
        if (Locked) {
            throw new IOException();
        }
        keys[providerId] = key;
    }

    public void Delete(string providerId) {
        if (Locked) {
            throw new IOException();
        }
        keys.Remove(providerId);
    }
}
