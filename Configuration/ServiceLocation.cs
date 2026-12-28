using System.Globalization;

namespace Ami.Configuration;

internal static class ServiceLocation {
    public static string DirectoryPath {
        get {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!Path.IsPathFullyQualified(home)) {
                throw new InvalidDataException();
            }
            return Path.Combine(home, "Library", "Application Support", "Agent Model Integrator");
        }
    }

    public static int Port {
        get {
            string? value = Environment.GetEnvironmentVariable("AMI_PORT");
            if (value is null) {
                return 4080;
            }
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
                port is < 1024 or > 65535) {
                throw new InvalidDataException();
            }
            return port;
        }
    }
}
