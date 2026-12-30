namespace Ami.Desktop;

internal static class DesktopPaths {
    public static string ServiceExecutable {
        get {
            string resources = ResourcesDirectory;
            if (Path.GetFileName(resources) == "Resources") {
                string helper = Path.GetFullPath(Path.Combine(resources, "..", "Helpers", "AMIService.app",
                    "Contents", "MacOS", "ami"));
                if (File.Exists(helper)) {
                    return helper;
                }
            }
            return Path.Combine(resources, "Service", "ami");
        }
    }

    public static string ResourcesDirectory {
        get {
            var baseDirectory = new DirectoryInfo(AppContext.BaseDirectory);
            if (baseDirectory.Name == "MacOS" && baseDirectory.Parent?.Name == "Contents" &&
                string.Equals(baseDirectory.Parent.Parent?.Extension, ".app", StringComparison.OrdinalIgnoreCase)) {
                return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources"));
            }

            return AppContext.BaseDirectory;
        }
    }
}
