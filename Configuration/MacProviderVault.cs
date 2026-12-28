using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Ami.Configuration;

internal sealed class MacProviderVault : IProviderVault {
    private const int ItemNotFound = -25300;
    private const int KeyLimit = 8192;
    private const int RevisionLength = 33;
    private readonly nint isolatedKeychain;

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
    private nint CopyData(string providerId) {
        ValidateProvider(providerId);
        using var query = new KeychainQuery();
        SelectAccount(query, providerId);
        query.SetBoolean("kSecReturnData", true);

        // https://github.com/apple-oss-distributions/Security/blob/db15acbe6a7f257a859ad9a3bb86097bfe0679d9/OSX/libsecurity_keychain/lib/SecItem.cpp#L4950-L4998
        int status = SecItemCopyMatching(query.Handle, out nint result);
        if (status == ItemNotFound) {
            return 0;
        }
        RequireSuccess(status);
        if (result == 0) {
            throw new IOException();
        }
        return result;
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
                status = SecItemAdd(insert.Handle, 0);
            }
            RequireSuccess(status);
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
            RequireSuccess(status);
        }
    }

    private void SelectAccount(KeychainQuery query, string providerId, bool adding = false) {
        query.SetConstant("kSecClass", "kSecClassGenericPassword");
        query.SetText("kSecAttrService", "local.ami.provider");
        query.SetText("kSecAttrAccount", providerId);
        query.SetConstant("kSecUseAuthenticationUI", "kSecUseAuthenticationUIFail");

        // явно выбираем одну реализацию Keychain, без перехода к другой при отказе
        // https://github.com/apple-oss-distributions/Security/blob/db15acbe6a7f257a859ad9a3bb86097bfe0679d9/OSX/libsecurity_keychain/lib/SecItem.cpp#L4108-L4156
        query.SetBoolean("kSecUseDataProtectionKeychain", isolatedKeychain == 0);
        if (isolatedKeychain != 0) {
            query.RestrictTo(isolatedKeychain, adding);
        } else if (adding) {
            query.SetConstant("kSecAttrAccessible", "kSecAttrAccessibleWhenUnlockedThisDeviceOnly");
        }
    }

    internal static void ValidateProvider(string providerId) {
        if (providerId is not ("cloudru" or "sber")) {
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

    private static void RequireSuccess(int status) {
        if (status != 0) {
            throw new IOException();
        }
    }

    [DllImport(KeychainQuery.Security)]
    private static extern int SecItemCopyMatching(nint query, out nint result);

    [DllImport(KeychainQuery.Security)]
    private static extern int SecItemUpdate(nint query, nint attributes);

    [DllImport(KeychainQuery.Security)]
    private static extern int SecItemAdd(nint attributes, nint result);

    [DllImport(KeychainQuery.Security)]
    private static extern int SecItemDelete(nint query);
}
