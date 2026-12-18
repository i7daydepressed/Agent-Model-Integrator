using System.Text;

namespace Ami.Configuration;

internal static class CloudCredential
{
    private const int FileLimit = 32768;

    // файл подключен только для чтения, в окружение процесса ключ не попадает
    public static string Load(string path = "/run/secrets/ami.env")
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.LinkTarget is not null || file.Length is < 1 or > FileLimit)
        {
            throw new InvalidDataException();
        }
        return Parse(File.ReadLines(path, new UTF8Encoding(false, true)));
    }

    internal static string Parse(IEnumerable<string> lines)
    {
        string? key = null;
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }
            int separator = line.IndexOf('=');
            if (separator < 1)
            {
                throw new InvalidDataException();
            }

            string name = line[..separator].Trim();
            if (!fields.Add(name))
            {
                throw new InvalidDataException();
            }
            if (name == "CLOUD_RU_API_KEY")
            {
                key = line[(separator + 1)..].Trim();
                if (key.Length > 1 && key[0] is '\'' or '"' && key[^1] == key[0])
                {
                    key = key[1..^1];
                }
                if (key.Length is < 1 or > 8192 || !key.All(IsBearerCharacter))
                {
                    throw new InvalidDataException();
                }
            }
            else if (name is not ("AMI_PORT" or "AMI_AUTO_COMPACT_TOKEN_LIMIT" or "AMI_UID" or
                                  "GIGABRIDGE_PORT" or "GIGABRIDGE_AUTO_COMPACT_TOKEN_LIMIT" or
                                  "COMPOSE_PROJECT_NAME"))
            {
                // не использовать общий файл с паролями других служб
                throw new InvalidDataException();
            }
        }

        return key ?? throw new InvalidDataException();
    }

    private static bool IsBearerCharacter(char value)
    {
        return char.IsAsciiLetterOrDigit(value) || value is '-' or '_' or '.' or '~' or '+' or '/' or '=';
    }
}
