namespace Ami.Desktop;

internal static class DesktopPaths {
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
