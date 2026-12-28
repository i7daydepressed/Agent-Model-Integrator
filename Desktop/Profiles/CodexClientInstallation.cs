namespace Ami.Codex;

internal static class CodexClientInstallation {
    public static string HomeDirectory() {
        string? configured = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrEmpty(configured)) {
            return configured;
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    }

    public static bool IsAvailable(CodexProfileKind kind) {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (kind == CodexProfileKind.Desktop) {
            string[] directories = ["/Applications", Path.Combine(home, "Applications")];
            foreach (string directory in directories) {
                if (IsExecutable(Path.Combine(directory, "ChatGPT.app", "Contents", "Resources", "codex-cli", "CodexCLI.app", "Contents", "MacOS", "codex")) ||
                    IsExecutable(Path.Combine(directory, "Codex.app", "Contents", "MacOS", "Codex"))) {
                    return true;
                }
            }

            return false;
        }

        string[] usual = [Path.Combine(home, ".local", "bin"), "/opt/homebrew/bin", "/usr/local/bin"];
        string[] path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
        foreach (string directory in usual.Concat(path)) {
            if (Path.IsPathFullyQualified(directory) && IsExecutable(Path.Combine(directory, "codex"))) {
                return true;
            }
        }

        return false;
    }

    private static bool IsExecutable(string path) {
        if (!OperatingSystem.IsMacOS() || !File.Exists(path)) {
            return false;
        }

        try {
            const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return (File.GetUnixFileMode(path) & execute) != 0;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            return false;
        }
    }
}
