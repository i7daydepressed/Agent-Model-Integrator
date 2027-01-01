using System.Security.Cryptography;
using System.Text;
using Ami.Configuration;

namespace Ami.Codex;

internal sealed class CodexProfileAdapter {
    private readonly LocalAddress address;
    private readonly string codexHome;
    private readonly Func<CodexProfileKind, bool> clientAvailable;
    private readonly Dictionary<CodexProfileKind, CodexProfilePlan> plans = [];
    private readonly byte[] fingerprintKey = RandomNumberGenerator.GetBytes(32);
    private readonly object gate = new();

    public CodexProfileAdapter(LocalAddress address, string codexHome, Func<CodexProfileKind, bool>? clientAvailable = null) {
        this.address = address;
        this.codexHome = codexHome;
        this.clientAvailable = clientAvailable ?? CodexClientInstallation.IsAvailable;
    }

    public bool UsesDirectory(string path) => string.Equals(path, codexHome, StringComparison.Ordinal);

    public CodexProfileResult Status(CodexProfileKind kind) {
        lock (gate) {
            return Safely(() => Inspect(kind, preview: false));
        }
    }

    public CodexProfileResult Preview(CodexProfileKind kind) {
        lock (gate) {
            plans.Remove(kind);
            return Safely(() => Inspect(kind, preview: true));
        }
    }

    public CodexProfileResult Apply(CodexProfileKind kind, string planId) {
        lock (gate) {
            if (!plans.TryGetValue(kind, out CodexProfilePlan? plan) || plan.Token != planId) {
                return Result("stale_plan");
            }

            plans.Remove(kind);
            return Safely(() => ApplyPlan(kind, plan));
        }
    }

    private CodexProfileResult Inspect(CodexProfileKind kind, bool preview) {
        if (!clientAvailable(kind)) {
            return Result("client_missing");
        }

        using CodexProfileDirectory directory = CodexProfileDirectory.Open(codexHome);
        CodexProfileFile? target = directory.Read(TargetName(kind));
        CodexProfileFile? common = ReadCommon(kind, directory);
        CodexProfileEdit edit;
        try {
            edit = CodexProfileText.Build(kind, address.BaseUrl, target, common);
        } catch (CodexProfileFailure failure) {
            return Result(failure.Code) with {
                Common = failure.Common,
                Reason = failure.Reason,
                Connection = failure.Code == "conflict"
                    ? CodexProfileText.DescribeConnection(failure.Common ? common : target)
                    : null
            };
        }
        string connection = CodexProfileText.DescribeConnection(target);
        if (!preview || edit.Content is null) {
            return Result(edit.Code) with { Connection = connection };
        }

        CodexFieldChange[] fields = CodexProfileText.PreviewFields(target, edit);
        string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        byte[] fingerprint = Fingerprint(kind, directory, target, common);
        plans[kind] = new(token, fingerprint);
        return new("preview", token, edit.Changes) {
            Connection = connection, CreatesFile = target is null, Fields = fields
        };
    }

    private CodexProfileResult ApplyPlan(CodexProfileKind kind, CodexProfilePlan plan) {
        if (!clientAvailable(kind)) {
            return Result("client_missing");
        }

        using CodexProfileDirectory directory = CodexProfileDirectory.Open(codexHome);
        string name = TargetName(kind);
        if (directory.ExistsOnDisk) {
            directory.Lock();
        }

        CodexProfileFile? target = directory.Read(name);
        CodexProfileFile? common = ReadCommon(kind, directory);
        if (!CryptographicOperations.FixedTimeEquals(plan.Fingerprint, Fingerprint(kind, directory, target, common))) {
            return Result("stale_plan");
        }

        CodexProfileEdit edit = CodexProfileText.Build(kind, address.BaseUrl, target, common);
        if (edit.Content is null) {
            return Result("stale_plan");
        }

        bool created = false;
        bool applied = false;
        try {
            if (!directory.ExistsOnDisk) {
                directory.Create();
                created = true;
                directory.Lock();
                if (directory.Read(name) is not null || ReadCommon(kind, directory) is not null) {
                    return Result("stale_plan");
                }
            }

            directory.Install(name, target, edit.Content, () =>
                directory.StillCurrent() && CodexProfileFile.Equal(ReadCommon(kind, directory), common));
            applied = true;
            return new("applied", null, edit.Changes);
        } finally {
            if (created && !applied) {
                directory.RemoveEmptyCreatedDirectory();
            }
        }
    }

    private byte[] Fingerprint(
        CodexProfileKind kind,
        CodexProfileDirectory directory,
        CodexProfileFile? target,
        CodexProfileFile? common) {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true)) {
            writer.Write((int)kind);
            writer.Write(address.BaseUrl);
            writer.Write(codexHome);
            WriteIdentity(writer, directory.ParentIdentity);
            writer.Write(directory.Identity is not null);
            if (directory.Identity is CodexFileIdentity identity) {
                WriteIdentity(writer, identity);
            }
            WriteFile(writer, target);
            WriteFile(writer, common);
        }

        return HMACSHA256.HashData(fingerprintKey, stream.ToArray());
    }

    private static void WriteIdentity(BinaryWriter writer, CodexFileIdentity identity) {
        writer.Write(identity.Device);
        writer.Write(identity.Id);
        writer.Write(identity.Owner);
        writer.Write((int)identity.Mode);
    }

    private static void WriteFile(BinaryWriter writer, CodexProfileFile? file) {
        writer.Write(file is not null);
        if (file is not null) {
            WriteIdentity(writer, file.Identity);
            writer.Write(SHA256.HashData(file.Bytes));
        }
    }

    private static CodexProfileFile? ReadCommon(CodexProfileKind kind, CodexProfileDirectory directory) {
        try {
            return kind == CodexProfileKind.Cli ? directory.Read("config.toml") : null;
        } catch (CodexProfileFailure failure) {
            throw new CodexProfileFailure(failure.Code, failure.Reason, common: true);
        }
    }

    internal static string TargetName(CodexProfileKind kind) => kind switch {
        CodexProfileKind.Cli => "ami.config.toml",
        CodexProfileKind.Desktop => "config.toml",
        _ => throw new CodexProfileFailure("invalid_profile")
    };

    private static CodexProfileResult Safely(Func<CodexProfileResult> action) {
        try {
            return action();
        } catch (CodexProfileFailure error) {
            return Result(error.Code) with { Reason = error.Reason, Common = error.Common };
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) {
            return Result("write_failed");
        }
    }

    private static CodexProfileResult Result(string code) => new(code, null, []);
}
