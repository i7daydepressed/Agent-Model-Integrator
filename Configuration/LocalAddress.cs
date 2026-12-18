using System.Security.Cryptography;
using System.Text;

namespace Ami.Configuration;

internal sealed class LocalAddress
{
    public const string StateFile = "/var/lib/ami/route";

    public int Port { get; }
    public string Authority => $"127.0.0.1:{Port}";
    public string Prefix { get; }
    public string BaseUrl => $"http://{Authority}{Prefix}";

    internal LocalAddress(int port, string route)
    {
        Port = port;
        if (route.StartsWith("ami-", StringComparison.Ordinal) && route.Length == 52 && IsHex(route[4..]))
        {
            Prefix = "/" + route + "/v1";
        }
        else if (route.Length is 32 or 48 && IsHex(route))
        {
            // в томе v0.0.1 лежат только цифры и буквы адреса, префикс уже сохранен у клиента
            Prefix = "/giga-" + route + "/v1";
        }
        else
        {
            throw new InvalidDataException();
        }
    }

    public static LocalAddress Load(int port, bool allowCreation, string file = StateFile)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        var info = new FileInfo(file);
        if (info.LinkTarget is not null)
        {
            throw new InvalidDataException();
        }
        if (!info.Exists && allowCreation)
        {
            string routeId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            CreateAddress(file, "ami-" + routeId);
            info.Refresh();
        }

        const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (!info.Exists || info.Length is < 32 or > 64 || info.LinkTarget is not null ||
            (info.UnixFileMode & ~privateMode) != 0)
        {
            throw new InvalidDataException();
        }
        string route = File.ReadAllText(file, Encoding.ASCII).TrimEnd('\r', '\n');
        return new LocalAddress(port, route);
    }

    private static bool IsHex(string value)
    {
        return value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    }

    public static void ImportLegacy(int port, string route, string file = StateFile)
    {
        if (route.Length is not (32 or 48) || !IsHex(route))
        {
            throw new InvalidDataException();
        }
        if (!File.Exists(file))
        {
            CreateAddress(file, route);
        }

        LocalAddress existing = Load(port, allowCreation: false, file);
        if (existing.Prefix != "/giga-" + route + "/v1")
        {
            throw new InvalidDataException();
        }
    }

    private static void CreateAddress(string file, string route)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }
        string temporary = file + "." + Path.GetRandomFileName();
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        };

        // публикуем целиком записанный адрес, не перезаписывая файл другого запуска
        try
        {
            using (var output = new FileStream(temporary, options))
            {
                output.Write(Encoding.ASCII.GetBytes(route));
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, file, overwrite: false);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
