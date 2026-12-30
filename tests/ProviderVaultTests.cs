using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Ami.Configuration;
using Ami.Dto;
using Ami.Exceptions;

namespace Ami.Tests;

internal static class ProviderVaultTests {
    public static void Run() {
        MacProviderVault.ValidateProvider("cloudru");
        MacProviderVault.ValidateProvider("sber");
        MacProviderVault.ValidateKey("abc-_.~+/=");
        MacProviderVault.ValidateKey(Record(8192));
        MacProviderVault.ValidateKey(new string('a', 8192));
        Expect<InvalidDataException>(() => new MacProviderVault(0));
        Expect<InvalidDataException>(() => MacProviderVault.ValidateProvider("CloudRu"));
        Expect<InvalidDataException>(() => MacProviderVault.ValidateProvider("sber\0other"));
        Expect<InvalidDataException>(() => MacProviderVault.ValidateKey(""));
        Expect<InvalidDataException>(() => MacProviderVault.ValidateKey("key\n"));
        Expect<InvalidDataException>(() => MacProviderVault.ValidateKey(Record(8193)));
        Expect<InvalidDataException>(() => MacProviderVault.ValidateKey(new string('a', 8193)));
    }

    // отдельный процесс без пользовательского профиля и системных диалогов
    public static void RunIsolated() {
        string folder = Environment.CurrentDirectory;
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if (!OperatingSystem.IsMacOS() || Environment.IsPrivilegedProcess ||
            Environment.GetEnvironmentVariable("HOME") != folder ||
            Environment.GetEnvironmentVariable("CFFIXED_USER_HOME") != folder ||
            File.GetUnixFileMode(folder) != ownerOnly) {
            throw new InvalidOperationException("Нужен отдельный временный каталог macOS");
        }

        // запрет действует только внутри процесса vault-test
        // https://github.com/apple-oss-distributions/Security/blob/db15acbe6a7f257a859ad9a3bb86097bfe0679d9/OSX/libsecurity_keychain/lib/SecKeychain.cpp#L867-L875
        Require(SecKeychainSetUserInteractionAllowed(0) == 0);
        if (Environment.GetEnvironmentVariable("AMI_TEST_REOPEN") == "1") {
            ReopenIsolated(folder);
            return;
        }
        string path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".keychain");
        byte[] password = Encoding.ASCII.GetBytes(RandomNumberGenerator.GetHexString(64));
        try {
            // связка создается только для этого запуска, без ввода пароля
            // https://github.com/apple-oss-distributions/Security/blob/db15acbe6a7f257a859ad9a3bb86097bfe0679d9/OSX/libsecurity_keychain/lib/SecKeychain.cpp#L103-L157
            int status = SecKeychainCreate(path, (uint)password.Length, password, 0, 0, out nint keychain);
            Require(status == 0 && keychain != 0);
            try {
                CheckAccounts(keychain, path, password);
            } finally {
                int deleted = SecKeychainDelete(keychain);
                KeychainQuery.CFRelease(keychain);
                Require(deleted == 0);
            }
        } finally {
            CryptographicOperations.ZeroMemory(password);
        }
    }

    private static void CheckAccounts(nint keychain, string path, byte[] password) {
        IProviderVault vault = new MacProviderVault(keychain);
        string cloud = Record(64);
        string sber = Record(64);
        string changed = Record(8192);
        Require(vault.Read("cloudru") is null && vault.Read("sber") is null);
        Expect<InvalidDataException>(() => vault.Read("unknown"));
        Expect<InvalidDataException>(() => vault.Write("unknown", cloud));
        Expect<InvalidDataException>(() => vault.Delete("unknown"));
        vault.Write("cloudru", cloud);
        Require(vault.Read("sber") is null);
        vault.Write("sber", sber);
        Require(vault.Read("cloudru") == cloud && vault.Read("sber") == sber);
        vault.Write("cloudru", changed);
        Expect<InvalidDataException>(() => vault.Write("sber", cloud + "\n"));
        Require(vault.Read("cloudru") == changed && vault.Read("sber") == sber);

        CheckInNewProcess(path, password, changed, sber);

        // заблокированную связку нельзя принять за пустую
        // https://github.com/apple-oss-distributions/Security/blob/db15acbe6a7f257a859ad9a3bb86097bfe0679d9/OSX/libsecurity_keychain/lib/SecKeychain.cpp#L196-L227
        Require(SecKeychainLock(keychain) == 0);
        ExpectLocked(() => vault.Read("cloudru"));
        ExpectLocked(() => vault.Write("cloudru", cloud));
        ExpectLocked(() => vault.Delete("sber"));
        Require(SecKeychainUnlock(keychain, (uint)password.Length, password, 1) == 0);

        vault = new MacProviderVault(keychain);
        Require(vault.Read("cloudru") == changed && vault.Read("sber") == sber);
        vault.Delete("cloudru");
        vault.Delete("cloudru");
        Require(vault.Read("cloudru") is null && vault.Read("sber") == sber);
        vault.Delete("sber");
        Require(vault.Read("sber") is null);
    }

    // отдельный экземпляр той же сборки открывает временную связку с нуля
    private static void CheckInNewProcess(string path, byte[] password, string cloud, string sber) {
        var start = new ProcessStartInfo(Environment.ProcessPath!) {
            UseShellExecute = false,
            RedirectStandardInput = true
        };
        if (Path.GetFileNameWithoutExtension(start.FileName) == "dotnet") {
            start.ArgumentList.Add(typeof(ProviderVaultTests).Assembly.Location);
        }
        start.ArgumentList.Add("vault-test");
        start.Environment["AMI_TEST_REOPEN"] = "1";
        using Process child = Process.Start(start)!;
        using (var input = new BinaryWriter(child.StandardInput.BaseStream)) {
            input.Write(Path.GetFileNameWithoutExtension(path));
            input.Write(password);
            input.Write(SHA256.HashData(Encoding.ASCII.GetBytes(cloud)));
            input.Write(SHA256.HashData(Encoding.ASCII.GetBytes(sber)));
        }
        if (!child.WaitForExit(15000)) {
            child.Kill();
            throw new TimeoutException();
        }
        Require(child.ExitCode == 0);
    }

    private static void ReopenIsolated(string folder) {
        using var input = new BinaryReader(Console.OpenStandardInput());
        string id = input.ReadString();
        Require(Guid.TryParseExact(id, "N", out _));
        string path = Path.Combine(folder, id + ".keychain");
        Require(File.Exists(path) || File.Exists(path + "-db"));
        Require(new FileInfo(path).LinkTarget is null && new FileInfo(path + "-db").LinkTarget is null);
        byte[] password = input.ReadBytes(64);
        try {
            Require(password.Length == 64);
            // https://github.com/apple-oss-distributions/Security/blob/db15acbe6a7f257a859ad9a3bb86097bfe0679d9/OSX/libsecurity_keychain/lib/SecKeychain.cpp#L88-L100
            Require(SecKeychainOpen(path, out nint keychain) == 0 && keychain != 0);
            try {
                Require(SecKeychainUnlock(keychain, (uint)password.Length, password, 1) == 0);
                using var vault = new MacProviderVault(keychain);
                foreach (string provider in new[] { "cloudru", "sber" }) {
                    string value = vault.Read(provider) ?? throw new InvalidDataException();
                    Require(SHA256.HashData(Encoding.ASCII.GetBytes(value)).SequenceEqual(input.ReadBytes(32)));
                }
            } finally {
                KeychainQuery.CFRelease(keychain);
            }
        } finally {
            CryptographicOperations.ZeroMemory(password);
        }
    }

    private static void ExpectLocked(Action operation) {
        try {
            operation();
        } catch (KeyStorageException error) when (error.Problem == new KeyProblem(KeyStage.Locked)) {
            return;
        }
        throw new InvalidOperationException("Ожидалась блокировка связки");
    }

    private static string Record(int length) {
        return RandomNumberGenerator.GetHexString(32) + "." + RandomNumberGenerator.GetHexString(length);
    }

    private static void Expect<T>(Action operation) where T : Exception {
        try {
            operation();
        } catch (T) {
            return;
        }
        throw new InvalidOperationException("Ожидался отказ");
    }

    private static void Require(bool success) {
        if (!success) {
            throw new InvalidOperationException("Не пройдена проверка хранилища");
        }
    }

    [DllImport(KeychainQuery.Security)]
    private static extern int SecKeychainOpen(string path, out nint keychain);

    [DllImport(KeychainQuery.Security)]
    private static extern int SecKeychainCreate(
        string path,
        uint length,
        byte[] password,
        byte promptUser,
        nint initialAccess,
        out nint keychain);

    [DllImport(KeychainQuery.Security)]
    private static extern int SecKeychainSetUserInteractionAllowed(byte allowed);

    [DllImport(KeychainQuery.Security)]
    private static extern int SecKeychainLock(nint keychain);

    [DllImport(KeychainQuery.Security)]
    private static extern int SecKeychainUnlock(nint keychain, uint length, byte[] password, byte usePassword);

    [DllImport(KeychainQuery.Security)]
    private static extern int SecKeychainDelete(nint keychain);
}
