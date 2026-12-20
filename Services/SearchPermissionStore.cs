using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ami.Dto;

namespace Ami.Services;

internal sealed class SearchPermissionStore {
    private const string StatePath = "/tmp/ami-search-permission";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Lock FileGate = new();
    private readonly string path;
    private readonly TimeProvider clock;

    public SearchPermissionStore() : this(StatePath, TimeProvider.System) {
    }

    internal SearchPermissionStore(string path, TimeProvider clock) {
        this.path = path;
        this.clock = clock;
    }

    public static bool IsValidQuery(string query) {
        if (query.Length is 0 or > 300 || query.Trim() != query) {
            return false;
        }
        foreach (Rune character in query.EnumerateRunes()) {
            UnicodeCategory category = Rune.GetUnicodeCategory(character);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) {
                return false;
            }
        }
        return true;
    }

    public void Allow(string mode, string query) {
        if (mode is not ("mcp" or "native") || !IsValidQuery(query)) {
            throw new ArgumentException();
        }

        DateTimeOffset expiresAt = clock.GetUtcNow().AddMinutes(5);
        var permission = new SearchPermission(mode, Hash(query), expiresAt, Guid.NewGuid(), Claimed: false);
        using FileStream file = OpenExclusive();
        Write(file, permission);
    }

    public void Revoke() {
        using FileStream file = OpenExclusive();
        file.SetLength(0);
    }

    public string Status() {
        using FileStream file = OpenExclusive();
        SearchPermission? current = Read(file);
        if (current is null) {
            return "AMI: разрешения на поиск нет.";
        }
        if (current.Claimed) {
            return "AMI: разрешение уже занято. Повторный поиск запрещен.";
        }
        return $"AMI: один поиск {current.Mode} через Exa до {current.ExpiresAt:HH:mm:ss} UTC.";
    }

    public SearchPermission? Claim(string mode, string query) {
        if (!File.Exists(path) || !IsValidQuery(query)) {
            return null;
        }

        lock (FileGate) {
            // команды терминала и служба работают в разных процессах одного контейнера
            using FileStream file = OpenExclusive();
            SearchPermission? current = Read(file);
            if (current is null || current.Claimed || current.Mode != mode || current.QueryHash != Hash(query)) {
                return null;
            }
            SearchPermission claimed = current with { Claimed = true };
            Write(file, claimed);
            return claimed;
        }
    }

    public bool Consume(SearchPermission permission) {
        lock (FileGate) {
            // пока шло согласование протокола с Exa, владелец мог отменить или заменить разрешение
            using FileStream file = OpenExclusive();
            SearchPermission? current = Read(file);
            if (!permission.Claimed || current != permission) {
                return false;
            }
            file.SetLength(0);
            return true;
        }
    }

    public void Discard(SearchPermission permission) {
        try {
            Consume(permission);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) {
            // занятая запись остается недоступной до отзыва, замены или истечения срока
        }
    }

    private static string Hash(string query) {
        byte[] bytes = StrictUtf8.GetBytes(query);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private FileStream OpenExclusive() {
        var options = new FileStreamOptions {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows()) {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        // краткая блокировка другим процессом возможна во время команды из терминала
        for (int attempt = 0; ; attempt++) {
            try {
                return new FileStream(path, options);
            } catch (IOException) when (attempt < 5) {
                Thread.Sleep(5);
            }
        }
    }

    private SearchPermission? Read(FileStream file) {
        if (file.Length is 0 or > 1024) {
            return null;
        }
        SearchPermission? permission = JsonSerializer.Deserialize<SearchPermission>(file);
        if (permission is null || permission.ExpiresAt <= clock.GetUtcNow()) {
            file.SetLength(0);
            return null;
        }
        return permission;
    }

    private static void Write(FileStream file, SearchPermission permission) {
        file.Position = 0;
        file.SetLength(0);
        JsonSerializer.Serialize(file, permission);
        file.Flush();
    }
}
