using System.Text.Json;
using System.Text.Json.Serialization;
using Ami.Dto;

namespace Ami.Configuration;

// вызывается под блокировкой владельца каталога службы
internal sealed class ConnectionSettingsStore(string directory, IEnumerable<string>? registered = null) {
    private readonly HashSet<string> providers = new(registered ?? ["cloudru", "sber"], StringComparer.Ordinal);
    public bool Accepts(string id) => ProviderId.IsValid(id) && (providers.Contains(id) || KeyProviderConfig.IsCustom(id));

    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const int Limit = 256 * 1024;
    private const int ModelLimit = 32 * 1024 * 1024;
    private readonly string file = Path.Combine(directory, "connections.json");
    private readonly string modelFile = Path.Combine(directory, "model-settings.json");
    private static readonly JsonSerializerOptions Options = new() {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public Dictionary<string, ProviderBinding> Load() {
        if (!Exists(file)) {
            return new(StringComparer.Ordinal);
        }
        byte[] data = File.ReadAllBytes(file);
        var bindings = JsonSerializer.Deserialize<Dictionary<string, ProviderBinding>>(data, Options);
        if (bindings is null) {
            throw new InvalidDataException();
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string id, ProviderBinding binding) in bindings) {
            if (!Accepts(id) || binding is null || binding.Revision == Guid.Empty ||
                KeyProviderConfig.IsCustom(id) != (binding.Custom is not null) ||
                binding.Custom is { } custom && (!custom.Valid() || !names.Add(custom.Name) ||
                    names.Count > KeyProviderConfig.Maximum) ||
                binding.Grants is null || binding.Grants.Any(InvalidGrant) ||
                binding.Grants.DistinctBy(grant => (grant.ModelId, grant.Action, grant.Recipient)).Count() != binding.Grants.Length) {
                throw new InvalidDataException();
            }
        }
        return bindings;
    }

    private static bool InvalidGrant(ActionGrant grant) {
        return grant is null || string.IsNullOrEmpty(grant.ModelId) || grant.Action != "web_search" ||
            grant.Recipient != "exa" || grant.Id == Guid.Empty;
    }

    public Dictionary<ModelIdentity, ModelOverride> LoadModels() {
        var result = new Dictionary<ModelIdentity, ModelOverride>();
        if (!Exists(modelFile, ModelLimit)) {
            return result;
        }
        byte[] data = File.ReadAllBytes(modelFile);
        var models = JsonSerializer.Deserialize<ModelOverride[]>(data, Options) ?? throw new InvalidDataException();
        foreach (ModelOverride item in models) {
            if (item?.Identity is not ModelIdentity identity || !Accepts(identity.ProviderId) ||
                string.IsNullOrWhiteSpace(identity.ModelId) || identity.ModelId.Length > 256 ||
                identity.ModelId.Any(char.IsControl) || item.Revision == Guid.Empty ||
                item.Settings?.IsValid() != true || !result.TryAdd(identity, item)) {
                throw new InvalidDataException();
            }
        }
        return result;
    }

    public void SaveModels(IEnumerable<ModelOverride> models) {
        Write(modelFile, JsonSerializer.SerializeToUtf8Bytes(models, Options), ModelLimit);
    }

    private static bool Exists(string file, int limit = Limit) {
        FileInfo info = new(file);
        if (info.LinkTarget is not null || Directory.Exists(file)) {
            throw new InvalidDataException();
        }
        if (!info.Exists) {
            return false;
        }
        if (OperatingSystem.IsWindows() || info.Length < 2 || info.Length > limit || info.UnixFileMode != Private) {
            throw new InvalidDataException();
        }
        return true;
    }

    public void Save(Dictionary<string, ProviderBinding> bindings) {
        Write(file, JsonSerializer.SerializeToUtf8Bytes(bindings));
    }

    private static void Write(string file, byte[] bytes, int limit = Limit) {
        if (OperatingSystem.IsWindows()) {
            throw new PlatformNotSupportedException();
        }
        bool replace = Exists(file, limit);
        if (bytes.Length > limit) {
            throw new InvalidDataException();
        }
        string temp = file + "." + Path.GetRandomFileName();
        var options = new FileStreamOptions {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = Private
        };
        bool created = false;
        try {
            using (var output = new FileStream(temp, options)) {
                created = true;
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, file, overwrite: replace);
            created = false;
        } finally {
            if (created) {
                File.Delete(temp);
            }
        }
    }
}
