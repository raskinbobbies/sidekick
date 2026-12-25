import Foundation
import Security

/// Stores paired Windows Bridge and Local M5 Voice Server credentials in iOS/macOS Keychain
/// with `kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly`.
public enum SidekickKeychain {
    public enum Slot: String, Sendable {
        case windowsBridge = "windows-bridge-v1"
        case localVoiceServer = "local-voice-v1"
    }

    private static let service = "com.sidekick.bridge.credentials"

    public static func save(_ config: PairedBridgeConfig, slot: Slot = .windowsBridge) throws {
        let data = try JSONEncoder().encode(config)
        delete(slot: slot)

        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: slot.rawValue,
            kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
            kSecValueData as String: data,
        ]
        let status = SecItemAdd(query as CFDictionary, nil)
        guard status == errSecSuccess else {
            throw NSError(domain: NSOSStatusErrorDomain, code: Int(status))
        }
    }

    public static func load(slot: Slot = .windowsBridge) -> PairedBridgeConfig? {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: slot.rawValue,
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne,
        ]
        var result: AnyObject?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        guard status == errSecSuccess, let data = result as? Data else { return nil }
        return try? JSONDecoder().decode(PairedBridgeConfig.self, from: data)
    }

    public static func delete(slot: Slot = .windowsBridge) {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: slot.rawValue,
        ]
        SecItemDelete(query as CFDictionary)
    }
}
