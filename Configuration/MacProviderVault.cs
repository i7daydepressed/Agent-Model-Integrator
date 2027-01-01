using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Ami.Dto;
using Ami.Exceptions;

namespace Ami.Configuration;

internal sealed class MacProviderVault : IProviderVault, IDisposable {
    private const int ItemNotFound = -25300;
    private const int KeyLimit = 8192;
    private const int RevisionLength = 33;
    private readonly nint isolatedKeychain;
    private readonly Lock gate = new();
    private nint userKeychain;
    private bool disposed;

    // режим зафиксирован при сборке службы, ошибка доступа его не меняет
#if AMI_LOCAL_KEYCHAIN
    internal static bool UsesUserKeychain => true;
#else
    internal static bool UsesUserKeychain => false;
#endif

    public MacProviderVault() { }

    // стенд владеет временной связкой и не может случайно выбрать рабочую
    internal MacProviderVault(nint isolatedKeychain) {
        if (isolatedKeychain == 0) {
            throw new InvalidDataException();
        }
        this.isolatedKeychain = isolatedKeychain;
    }

    public string? Read(string providerId) {
        nint data = CopyData(providerId);
        if (data == 0) {
            return null;
        }

        try {
            string key = KeychainQuery.ReadData(data, KeyLimit + RevisionLength);
            ValidateKey(key);
            return key;
        } finally {
            KeychainQuery.CFRelease(data);
        }
    }

    // при успехе вызывающий освобождает полученные данные через CFRelease
    private nint CopyData(string providerId, bool interactive = false) {
        ValidateProvider(providerId);
        using var query = new KeychainQuery();
        SelectAccount(query, providerId, interactive: interactive);
        query.SetBoolean("kSecReturnData", true);

        // https://github.com/apple-oss-distributions/Security/blob/db15acbe6a7f257a859ad9a3bb86097bfe0679d9/OSX/libsecurity_keychain/lib/SecItem.cpp#L4950-L4998
        int status = SecItemCopyMatching(query.Handle, out nint result);
        if (status == ItemNotFound) {
            return 0;
        }
        RequireSuccess(status, KeyStage.Read);
        if (result == 0) {
            throw new IOException();
        }
        return result;
    }

    // только в одноразовом процессе с тем же исполняемым файлом, без выдачи секрета
    internal static KeyProblem RequestInChild(string providerId) {
        if (!UsesUserKeychain) {
            return new(KeyStage.Access);
        }
        using var vault = new MacProviderVault();
        try {
            // обычное открытие связки запрещает диалоги во всем процессе
            _ = vault.UserKeychain();
            // https://github.com/apple-oss-distributions/Security/blob/db15acbe6a7f257a859ad9a3bb86097bfe0679d9/OSX/libsecurity_keychain/lib/SecKeychain.cpp#L867-L875
            RequireSuccess(SecKeychainSetUserInteractionAllowed(1), KeyStage.Access);
            nint data = vault.CopyData(providerId, interactive: true);
            if (data == 0) {
                return new(KeyStage.Conflict);
            }
            KeychainQuery.CFRelease(data);
            return default;
        } catch (KeyStorageException error) {
            return error.Problem;
        }
    }

    public void Write(string providerId, string key) {
        ValidateProvider(providerId);
        ValidateKey(key);
        using var query = new KeychainQuery();
        SelectAccount(query, providerId);

        byte[] bytes = Encoding.ASCII.GetBytes(key);
        try {
            using var changes = new KeychainQuery();
            changes.SetData(bytes);
            // при отказе замены не удаляем прежний ключ
            // https://github.com/apple-oss-distributions/Security/blob/db15acbe6a7f257a859ad9a3bb86097bfe0679d9/OSX/libsecurity_keychain/lib/SecItem.cpp#L5054-L5088
            int status = SecItemUpdate(query.Handle, changes.Handle);
            if (status == ItemNotFound) {
                using var insert = new KeychainQuery();
                SelectAccount(insert, providerId, adding: true);
                insert.SetData(bytes);
                // https://github.com/apple-oss-distributions/Security/blob/db15acbe6a7f257a859ad9a3bb86097bfe0679d9/OSX/libsecurity_keychain/lib/SecItem.cpp#L5002-L5048
                RequireSuccess(SecItemAdd(insert.Handle, 0), KeyStage.Add);
            } else {
                RequireSuccess(status, KeyStage.Update);
            }
        } finally {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public void Delete(string providerId) {
        // файловая связка допускает удаление при блокировке, проверяем доступ к данным без создания строки
        nint data = CopyData(providerId);
        if (data == 0) {
            return;
        }
        KeychainQuery.CFRelease(data);

        using var query = new KeychainQuery();
        SelectAccount(query, providerId);
        // https://github.com/apple-oss-distributions/Security/blob/db15acbe6a7f257a859ad9a3bb86097bfe0679d9/OSX/libsecurity_keychain/lib/SecItem.cpp#L5131-L5176
        int status = SecItemDelete(query.Handle);
        if (status != ItemNotFound) {
            RequireSuccess(status, KeyStage.Delete);
        }
    }

    private void SelectAccount(KeychainQuery query, string providerId, bool adding = false, bool interactive = false) {
        query.SetConstant("kSecClass", "kSecClassGenericPassword");
        query.SetText("kSecAttrService", "local.ami.provider");
        query.SetText("kSecAttrAccount", providerId);
        if (!interactive) {
            query.SetConstant("kSecUseAuthenticationUI", "kSecUseAuthenticationUIFail");
        }

        // явно выбираем одну реализацию Keychain, без перехода к другой при отказе
        // https://github.com/apple-oss-distributions/Security/blob/db15acbe6a7f257a859ad9a3bb86097bfe0679d9/OSX/libsecurity_keychain/lib/SecItem.cpp#L4108-L4156
        bool fileBased = isolatedKeychain != 0 || UsesUserKeychain;
        query.SetBoolean("kSecUseDataProtectionKeychain", !fileBased);
        if (fileBased) {
            lock (gate) {
                ObjectDisposedException.ThrowIf(disposed, this);
                nint selected = isolatedKeychain != 0 ? isolatedKeychain : UserKeychain();
                // https://github.com/apple-oss-distributions/Security/blob/db15acbe6a7f257a859ad9a3bb86097bfe0679d9/OSX/libsecurity_keychain/lib/SecKeychain.cpp#L448-L455
                RequireSuccess(SecKeychainGetStatus(selected, out uint flags), KeyStage.Access);
                const uint unlocked = 1;
                if ((flags & unlocked) == 0) {
                    throw new KeyStorageException(KeyStage.Locked);
                }
                query.RestrictTo(selected, adding);
            }
        } else if (adding) {
            query.SetConstant("kSecAttrAccessible", "kSecAttrAccessibleWhenUnlockedThisDeviceOnly");
        }
    }

    internal static void ValidateProvider(string providerId) {
        if (providerId is not ("cloudru" or "sber") && !KeyProviderConfig.IsCustom(providerId)) {
            throw new InvalidDataException();
        }
    }

    internal static void ValidateKey(string key) {
        if (string.IsNullOrEmpty(key) || key.Length > KeyLimit + RevisionLength) {
            throw new InvalidDataException();
        }

        // место сверх лимита ключа отведено только под номер редакции и точку
        if (key.Length > KeyLimit && (key[32] != '.' || !key.Take(32).All(char.IsAsciiHexDigit))) {
            throw new InvalidDataException();
        }
        foreach (char value in key) {
            if (!char.IsAsciiLetterOrDigit(value) && value is not ('-' or '_' or '.' or '~' or '+' or '/' or '=')) {
                throw new InvalidDataException();
            }
        }
    }

    // одна пользовательская связка на весь срок жизни процесса службы
    private nint UserKeychain() {
        if (userKeychain == 0) {
            const int userDomain = 0;
            // https://github.com/apple-oss-distributions/Security/blob/db15acbe6a7f257a859ad9a3bb86097bfe0679d9/OSX/libsecurity_keychain/lib/SecKeychain.cpp#L867-L875
            RequireSuccess(SecKeychainSetUserInteractionAllowed(0), KeyStage.Access);
            // https://github.com/apple-oss-distributions/Security/blob/db15acbe6a7f257a859ad9a3bb86097bfe0679d9/OSX/libsecurity_keychain/lib/SecKeychain.cpp#L361-L372
            RequireSuccess(SecKeychainCopyDomainDefault(userDomain, out nint selected), KeyStage.Access);
            if (selected == 0) {
                throw new KeyStorageException(KeyStage.Access);
            }
            userKeychain = selected;
        }
        return userKeychain;
    }

    public void Dispose() {
        lock (gate) {
            disposed = true;
            if (userKeychain != 0) {
                KeychainQuery.CFRelease(userKeychain);
                userKeychain = 0;
            }
        }
    }

    private static void RequireSuccess(int status, KeyStage stage) {
        if (status != 0) {
            throw new KeyStorageException(stage, status);
        }
    }

    [DllImport(KeychainQuery.Security)]
    private static extern int SecKeychainCopyDomainDefault(int domain, out nint keychain);

    [DllImport(KeychainQuery.Security)]
    private static extern int SecKeychainSetUserInteractionAllowed(byte allowed);

    [DllImport(KeychainQuery.Security)]
    private static extern int SecKeychainGetStatus(nint keychain, out uint flags);

    [DllImport(KeychainQuery.Security)]
    private static extern int SecItemCopyMatching(nint query, out nint result);

    [DllImport(KeychainQuery.Security)]
    private static extern int SecItemUpdate(nint query, nint attributes);

    [DllImport(KeychainQuery.Security)]
    private static extern int SecItemAdd(nint attributes, nint result);

    [DllImport(KeychainQuery.Security)]
    private static extern int SecItemDelete(nint query);
}
