import Foundation
import Security

// только одноразовая файловая связка стенда, не хранилище поставляемого приложения
private var vault: SecKeychain?
private let service = "ami.probe." + UUID().uuidString

private func query(_ keychain: SecKeychain, _ slot: Int32) -> [String: Any] {
    [
        kSecClass as String: kSecClassGenericPassword,
        kSecAttrService as String: service,
        kSecAttrAccount as String: "fixture-\(slot)",
        kSecMatchSearchList as String: [keychain]
    ]
}

@_cdecl("probe_open")
public func createVault() -> Int32 {
    guard vault == nil, SecKeychainSetUserInteractionAllowed(false) == errSecSuccess else { return -1 }
    let path = URL(fileURLWithPath: FileManager.default.currentDirectoryPath)
        .appendingPathComponent(UUID().uuidString + ".keychain").path
    let password = UUID().uuidString
    let status = password.withCString { pointer in
        SecKeychainCreate(path, UInt32(strlen(pointer)), pointer, false, nil, &vault)
    }
    guard status == errSecSuccess, let keychain = vault else { return status }
    for slot: Int32 in [1, 2] {
        var insert = query(keychain, slot)
        insert.removeValue(forKey: kSecMatchSearchList as String)
        insert[kSecUseKeychain as String] = keychain
        insert[kSecValueData as String] = Data(UUID().uuidString.utf8)
        let added = SecItemAdd(insert as CFDictionary, nil)
        if added != errSecSuccess { return added }
    }
    return errSecSuccess
}

@_cdecl("probe_read")
public func readSlot(_ slot: Int32, _ buffer: UnsafeMutablePointer<UInt8>) -> Int32 {
    guard let keychain = vault else { return -1 }
    var search = query(keychain, slot)
    search[kSecReturnData as String] = true
    var item: CFTypeRef?
    let status = SecItemCopyMatching(search as CFDictionary, &item)
    guard status == errSecSuccess else { return status }
    guard let data = item as? Data, data.count == 36 else { return -1 }
    data.copyBytes(to: buffer, count: data.count)
    return errSecSuccess
}

@_cdecl("probe_replace")
public func replaceFirstSlot() -> Int32 {
    guard let keychain = vault else { return -1 }
    let update = [kSecValueData as String: Data(UUID().uuidString.utf8)]
    return SecItemUpdate(query(keychain, 1) as CFDictionary, update as CFDictionary)
}

@_cdecl("probe_lock")
public func lockFixture() -> Int32 {
    guard let keychain = vault else { return -1 }
    return SecKeychainLock(keychain)
}

@_cdecl("probe_delete")
public func removeFixture() -> Int32 {
    guard let keychain = vault else { return errSecSuccess }
    let status = SecKeychainDelete(keychain)
    vault = nil
    return status
}
