using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Ami.Codex;
using Ami.Configuration;

namespace Ami.Tests;

internal static class CodexProfileTests {
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;
    private static readonly LocalAddress First = new(4078, "ami-" + new string('a', 48));
    private static readonly LocalAddress Second = new(4079, "ami-" + new string('b', 48));
    private static int passed;

    public static void Run() {
        if (!OperatingSystem.IsMacOS()) {
            throw new PlatformNotSupportedException("Проверка профилей требует macOS.");
        }

        string root = Path.Combine(Path.GetTempPath(), "ami-profile-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root, PrivateDirectory);
        try {
            MissingHome(root);
            ExistingDesktop(root);
            CliProfile(root);
            CrossProfiles(root);
            AddressChange(root);
            Conflict(root);
            StalePlans(root);
            UnsafePaths(root);
            PermissionFailures(root);
            SyntaxBoundaries(root);
            Rollback(root);
            RecoveryRequired(root);
            MissingClient(root);
            Console.WriteLine($"PASS: профили Codex, проверок {passed}");
        } finally {
            Directory.Delete(root, recursive: true);
        }
    }

    private static CodexProfileAdapter Adapter(string path, LocalAddress? address = null) =>
        new(address ?? First, path, _ => true);

    [SupportedOSPlatform("macos")]
    private static string Folder(string root, string name) {
        string path = Path.Combine(root, name);
        Directory.CreateDirectory(path, PrivateDirectory);
        return path;
    }

    [SupportedOSPlatform("macos")]
    private static string FileWith(string home, string name, string text) {
        string path = Path.Combine(home, name);
        var options = new FileStreamOptions {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = PrivateFile
        };
        using var writer = new StreamWriter(new FileStream(path, options));
        writer.Write(text);
        return path;
    }

    private static void Require(bool condition, string title) {
        if (!condition) {
            throw new InvalidOperationException(title);
        }
        passed++;
    }

    private static void Code(CodexProfileResult result, string expected) {
        Require(result.Code == expected, $"profile result: expected {expected}, got {result.Code}");
    }

    private static string Preview(CodexProfileAdapter adapter, CodexProfileKind kind, params string[] changes) {
        CodexProfileResult preview = adapter.Preview(kind);
        Code(preview, "preview");
        Require(preview.PlanId is { Length: 48 }, "opaque plan id");
        Require(preview.Changes.SequenceEqual(changes), "safe changes");
        return preview.PlanId!;
    }

    [SupportedOSPlatform("macos")]
    private static void MissingHome(string root) {
        string home = Path.Combine(root, "missing");
        var adapter = Adapter(home);
        Code(adapter.Status(CodexProfileKind.Desktop), "not_connected");
        string token = Preview(adapter, CodexProfileKind.Desktop, "create_profile", "add_provider", "initial_selection");
        Require(!Directory.Exists(home), "preview creates no directory");
        Code(adapter.Apply(CodexProfileKind.Desktop, token), "applied");
        string target = Path.Combine(home, "config.toml");
        Require(File.GetUnixFileMode(target) == PrivateFile, "file mode");
        Require(File.GetUnixFileMode(home) == PrivateDirectory, "directory mode");
        Require(File.ReadAllText(target).Contains("model_provider = \"ami\"", StringComparison.Ordinal), "initial selection");
        Code(adapter.Status(CodexProfileKind.Desktop), "connected");
        Code(adapter.Preview(CodexProfileKind.Desktop), "connected");
        Code(adapter.Apply(CodexProfileKind.Desktop, token), "stale_plan");
    }

    [SupportedOSPlatform("macos")]
    private static void ExistingDesktop(string root) {
        string home = Folder(root, "desktop");
        const string original = "# keep comments\r\nmodel = \"existing-model\"\r\nmodel_provider = \"openai\"\r\nmodel_reasoning_effort = \"high\"\r\n\r\n[model_providers.other]\r\nname = \"other\"\r\n";
        string file = FileWith(home, "config.toml", original);
        var adapter = Adapter(home);
        string token = Preview(adapter, CodexProfileKind.Desktop, "add_provider");
        Require(File.ReadAllText(file) == original, "nonwriting preview");
        Code(adapter.Apply(CodexProfileKind.Desktop, token), "applied");
        string updated = File.ReadAllText(file);
        Require(updated.StartsWith(original, StringComparison.Ordinal), "exact original preserved");
        Require(updated.Contains("[model_providers.ami]", StringComparison.Ordinal) &&
            !updated.Contains("experimental_bearer_token", StringComparison.Ordinal), "desktop provider");
        string backup = Directory.GetFiles(home, "config.toml.before-ami.*").Single();
        Require(File.ReadAllText(backup) == original && File.GetUnixFileMode(backup) == PrivateFile, "private backup");
        Code(adapter.Status(CodexProfileKind.Desktop), "connected");
        Code(adapter.Preview(CodexProfileKind.Desktop), "connected");
        Require(Directory.GetFiles(home, "config.toml.before-ami.*").Length == 1, "idempotent");
    }

    [SupportedOSPlatform("macos")]
    private static void CliProfile(string root) {
        string home = Folder(root, "cli");
        const string original = "model = \"existing-model\"\n[model_providers.other]\nname = \"other\"\n";
        string common = FileWith(home, "config.toml", original);
        var adapter = Adapter(home);
        string token = Preview(adapter, CodexProfileKind.Cli, "create_profile", "add_provider", "initial_selection");
        Require(!File.Exists(Path.Combine(home, "ami.config.toml")), "cli preview unchanged");
        Code(adapter.Apply(CodexProfileKind.Cli, token), "applied");
        string file = Path.Combine(home, "ami.config.toml");
        string cli = File.ReadAllText(file);
        Require(cli.Contains("experimental_bearer_token = \"ami-loopback\"", StringComparison.Ordinal), "cli marker");
        Require(cli.Contains("model = \"giga4-708b\"", StringComparison.Ordinal), "cli model");
        Require(File.ReadAllText(common) == original, "common unchanged");
        Code(adapter.Status(CodexProfileKind.Cli), "connected");
        Code(adapter.Preview(CodexProfileKind.Cli), "connected");
    }

    [SupportedOSPlatform("macos")]
    private static void CrossProfiles(string root) {
        string home = Folder(root, "both");
        var adapter = Adapter(home);
        Code(adapter.Apply(CodexProfileKind.Desktop,
            Preview(adapter, CodexProfileKind.Desktop, "create_profile", "add_provider", "initial_selection")), "applied");
        Code(adapter.Apply(CodexProfileKind.Cli,
            Preview(adapter, CodexProfileKind.Cli, "create_profile", "add_provider", "initial_selection")), "applied");
        Code(adapter.Status(CodexProfileKind.Cli), "connected");
        Code(adapter.Status(CodexProfileKind.Desktop), "connected");
    }

    [SupportedOSPlatform("macos")]
    private static void AddressChange(string root) {
        string home = Folder(root, "address");
        const string original = "model = \"existing-model\"\n";
        string file = FileWith(home, "config.toml", original);
        var adapter = Adapter(home);
        Code(adapter.Apply(CodexProfileKind.Desktop, Preview(adapter, CodexProfileKind.Desktop, "add_provider")), "applied");
        string first = File.ReadAllText(file);
        var next = Adapter(home, Second);
        Code(next.Status(CodexProfileKind.Desktop), "update_required");
        CodexProfileResult changes = next.Preview(CodexProfileKind.Desktop);
        Require(!changes.CreatesFile && changes.Fields.Length == 2 && changes.Fields.All(field =>
            field.Name is "model_providers.ami.base_url" or "model_providers.ami.model_catalog_url" &&
            field.Before.Contains("4078") && field.After.Contains("4079") &&
            !field.Before.Contains(First.Prefix) && !field.After.Contains(Second.Prefix)), "masked address changes");
        var moved = new LocalAddress(4078, "ami-" + new string('c', 48));
        CodexProfileResult plan = Adapter(home, moved).Preview(CodexProfileKind.Desktop);
        Require(plan.Fields.Length == 2 && plan.Fields.All(field =>
            field.Before != field.After && field.After.Contains("новый путь") &&
            !field.Before.Contains(First.Prefix) && !field.After.Contains(moved.Prefix)), "same port, different private path");
        string token = Preview(next, CodexProfileKind.Desktop, "update_provider");
        Require(File.ReadAllText(file) == first, "update preview unchanged");
        Code(next.Apply(CodexProfileKind.Desktop, token), "applied");
        Require(File.ReadAllText(file).StartsWith(original, StringComparison.Ordinal), "model preserved on update");
        Require(File.ReadAllText(file).Contains(Second.BaseUrl, StringComparison.Ordinal), "updated url");
        Code(next.Status(CodexProfileKind.Desktop), "connected");
        Code(adapter.Status(CodexProfileKind.Desktop), "update_required");
    }

    [SupportedOSPlatform("macos")]
    private static void Conflict(string root) {
        string home = Folder(root, "conflict");
        string text = $"[model_providers.ami]\nname = \"AMI\"\nbase_url = \"{First.BaseUrl}\"\nmodel_catalog_url = \"{First.BaseUrl}/models\"\nwire_api = \"responses\"\n";
        string file = FileWith(home, "config.toml", text);
        var adapter = Adapter(home);
        Code(adapter.Preview(CodexProfileKind.Desktop), "conflict");
        Code(adapter.Preview(CodexProfileKind.Cli), "conflict");
        Require(File.ReadAllText(file) == text, "unowned provider untouched");
        string cliHome = Folder(root, "cli-conflict");
        string cli = FileWith(cliHome, "ami.config.toml", "model = \"custom\"\n");
        Code(Adapter(cliHome).Preview(CodexProfileKind.Cli), "conflict");
        Require(File.ReadAllText(cli) == "model = \"custom\"\n", "foreign cli profile untouched");
        string legacy = Folder(root, "legacy");
        _ = FileWith(legacy, "config.toml", "[profiles.ami]\nmodel = \"custom\"\n");
        Code(Adapter(legacy).Preview(CodexProfileKind.Cli), "conflict");
    }

    [SupportedOSPlatform("macos")]
    private static void StalePlans(string root) {
        string home = Folder(root, "stale");
        string file = FileWith(home, "config.toml", "model = \"old\"\n");
        var adapter = Adapter(home);
        string old = Preview(adapter, CodexProfileKind.Desktop, "add_provider");
        string newer = Preview(adapter, CodexProfileKind.Desktop, "add_provider");
        Code(adapter.Apply(CodexProfileKind.Desktop, old), "stale_plan");
        File.WriteAllText(file, "model = \"new\"\n");
        Code(adapter.Apply(CodexProfileKind.Desktop, newer), "stale_plan");
        Require(File.ReadAllText(file) == "model = \"new\"\n", "no lost external edit");
        string cliToken = Preview(adapter, CodexProfileKind.Cli, "create_profile", "add_provider", "initial_selection");
        File.AppendAllText(file, "# another change\n");
        Code(adapter.Apply(CodexProfileKind.Cli, cliToken), "stale_plan");
        Require(!File.Exists(Path.Combine(home, "ami.config.toml")), "stale common prevents create");

        string movedHome = Folder(root, "old-dir");
        var moved = Adapter(movedHome);
        string token = Preview(moved, CodexProfileKind.Desktop, "create_profile", "add_provider", "initial_selection");
        Directory.Move(movedHome, Path.Combine(root, "moved-dir"));
        Folder(root, "old-dir");
        Code(moved.Apply(CodexProfileKind.Desktop, token), "stale_plan");
        Require(!File.Exists(Path.Combine(movedHome, "config.toml")), "changed folder untouched");
    }

    [SupportedOSPlatform("macos")]
    private static void UnsafePaths(string root) {
        string home = Folder(root, "safe");
        string file = FileWith(home, "outside.toml", "model = \"external\"\n");
        string linkedHome = Path.Combine(root, "home-link");
        Directory.CreateSymbolicLink(linkedHome, home);
        Code(Adapter(linkedHome).Preview(CodexProfileKind.Desktop), "unsafe_path");
        Code(Adapter(Path.Combine(linkedHome, "new")).Preview(CodexProfileKind.Desktop), "unsafe_path");
        string target = Path.Combine(home, "config.toml");
        File.CreateSymbolicLink(target, file);
        Code(Adapter(home).Preview(CodexProfileKind.Desktop), "unsafe_path");
        Require(File.ReadAllText(file) == "model = \"external\"\n", "symlink target untouched");
        File.Delete(target);
        Require(Link(file, target) == 0, "synthetic hardlink");
        Code(Adapter(home).Preview(CodexProfileKind.Desktop), "unsafe_path");
        Require(File.ReadAllText(file) == "model = \"external\"\n", "hardlink target untouched");
    }

    [SupportedOSPlatform("macos")]
    private static void PermissionFailures(string root) {
        string home = Folder(root, "mode");
        string file = FileWith(home, "config.toml", "model = \"old\"\n");
        File.SetUnixFileMode(file, PrivateFile | UnixFileMode.GroupWrite);
        Code(Adapter(home).Preview(CodexProfileKind.Desktop), "unsafe_path");
        File.SetUnixFileMode(file, UnixFileMode.UserRead);
        var adapter = Adapter(home);
        string plan = Preview(adapter, CodexProfileKind.Desktop, "add_provider");
        Code(adapter.Apply(CodexProfileKind.Desktop, plan), "write_failed");
        Require(File.ReadAllText(file) == "model = \"old\"\n", "read-only unchanged");
        File.SetUnixFileMode(file, PrivateFile | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        Code(adapter.Apply(CodexProfileKind.Desktop, Preview(adapter, CodexProfileKind.Desktop, "add_provider")), "applied");
        Require(File.GetUnixFileMode(file) == PrivateFile, "published profile private");
        string backup = Directory.GetFiles(home, "config.toml.before-ami.*").Single();
        Require(File.GetUnixFileMode(backup) == PrivateFile && File.ReadAllText(backup) == "model = \"old\"\n", "private backup from readable config");
        File.SetUnixFileMode(home, PrivateDirectory | UnixFileMode.OtherWrite);
        Code(Adapter(home).Preview(CodexProfileKind.Desktop), "unsafe_path");
        File.SetUnixFileMode(home, PrivateDirectory);
    }

    [SupportedOSPlatform("macos")]
    private static void SyntaxBoundaries(string root) {
        string invalid = Folder(root, "invalid");
        _ = FileWith(invalid, "config.toml", "model = \"one\"\nmodel = \"two\"\n");
        Code(Adapter(invalid).Preview(CodexProfileKind.Desktop), "invalid_profile");
        string inline = Folder(root, "inline");
        _ = FileWith(inline, "config.toml", "model_providers = { other = { name = \"other\" } }\n");
        Code(Adapter(inline).Preview(CodexProfileKind.Desktop), "conflict");
        string staticCatalog = Folder(root, "static");
        _ = FileWith(staticCatalog, "config.toml", "model_catalog_json = \"other.json\"\n");
        Code(Adapter(staticCatalog).Preview(CodexProfileKind.Cli), "conflict");

        string multiline = Folder(root, "multiline");
        const string content = "description = \"\"\"\n[model_providers.ami]\nname = \"inside string\"\n\"\"\"\n";
        string path = FileWith(multiline, "config.toml", content);
        var adapter = Adapter(multiline);
        Code(adapter.Apply(CodexProfileKind.Desktop, Preview(adapter, CodexProfileKind.Desktop, "add_provider")), "applied");
        Require(File.ReadAllText(path).StartsWith(content, StringComparison.Ordinal), "multiline untouched");
    }

    [SupportedOSPlatform("macos")]
    private static void Rollback(string root) {
        string home = Folder(root, "rollback");
        string name = "config.toml";
        string file = FileWith(home, name, "model = \"original\"\n");
        using var directory = CodexProfileDirectory.Open(home);
        directory.Lock();
        CodexProfileFile original = directory.Read(name)!;
        byte[] updated = System.Text.Encoding.UTF8.GetBytes("model = \"replacement\"\n");
        int calls = 0;
        try {
            directory.Install(name, original, updated, () => ++calls == 1);
            throw new InvalidOperationException("rollback not performed");
        } catch (CodexProfileFailure error) {
            Require(error.Code == "stale_plan", "swap rollback code");
        }

        Require(calls == 2 && original.SameAs(directory.Read(name)), "same inode and content after rollback");
        Require(Directory.GetFiles(home).SequenceEqual(new[] { file }), "rollback removes own stage and backup");

        string other = "ami.config.toml";
        calls = 0;
        try {
            directory.Install(other, null, updated, () => ++calls == 1);
            throw new InvalidOperationException("create rollback not performed");
        } catch (CodexProfileFailure error) {
            Require(error.Code == "stale_plan", "exclusive creation rollback code");
        }
        Require(calls == 2 && !File.Exists(Path.Combine(home, other)), "creation rolled back");
        Require(Directory.GetFiles(home).Length == 1, "creation rollback cleanup");
    }

    [SupportedOSPlatform("macos")]
    private static void RecoveryRequired(string root) {
        string home = Folder(root, "recovery_required");
        string name = "config.toml";
        string file = FileWith(home, name, "original = true\n");
        using var directory = CodexProfileDirectory.Open(home);
        directory.Lock();
        CodexProfileFile original = directory.Read(name)!;
        byte[] updated = System.Text.Encoding.UTF8.GetBytes("replacement = true\n");
        int calls = 0;
        try {
            directory.Install(name, original, updated, () => {
                if (++calls == 1) {
                    return true;
                }

                File.WriteAllText(file, "external_edit = true\n");
                return false;
            });
            throw new InvalidOperationException("unconfirmed recovery accepted");
        } catch (CodexProfileFailure error) {
            Require(error.Code == "recovery_required", "explicit recovery required");
        }

        Require(File.ReadAllText(file) == "external_edit = true\n", "external edit preserved");
        string backup = Directory.GetFiles(home, "config.toml.before-ami.*").Single();
        Require(File.GetUnixFileMode(backup) == PrivateFile && original.Bytes.AsSpan().SequenceEqual(File.ReadAllBytes(backup)), "recovery backup");
        string stage = Directory.GetFiles(home, ".ami-stage-*").Single();
        Require(original.Bytes.AsSpan().SequenceEqual(File.ReadAllBytes(stage)), "exchanged original preserved");
    }

    private static void MissingClient(string root) {
        string home = Path.Combine(root, "missing-client");
        var adapter = new CodexProfileAdapter(First, home, _ => false);
        Code(adapter.Preview(CodexProfileKind.Desktop), "client_missing");
        Code(adapter.Status(CodexProfileKind.Cli), "client_missing");
        Require(!Directory.Exists(home), "no missing-client files");
    }

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "link", SetLastError = true)]
    private static extern int Link(string source, string destination);
}
