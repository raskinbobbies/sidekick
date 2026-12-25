import CryptoKit
import Foundation
import Network
import Security

/// Target server role encoded in `sidekick://pair` QR payloads.
public enum SidekickPairingRole: String, Codable, Equatable, Sendable {
    case bridge
    case voice
}

/// Parsed representation of `sidekick://pair?v=1[&role=bridge|voice]&id=...&host=...&port=...&cert=...&code=...&exp=...`
public struct SidekickPairingPayload: Equatable, Sendable {
    public let version: Int
    public let role: SidekickPairingRole
    public let bridgeId: String
    public let host: String
    public let port: UInt16
    public let certLeafDerSha256Hex: String
    public let pairingCode: String
    public let expiresAtUnix: TimeInterval

    public enum ParseError: Error, Equatable {
        case invalidScheme
        case unsupportedVersion
        case missingField(String)
        case invalidPort
        case invalidCertDigest
        case expired
    }

    public static func parse(urlString: String, now: Date = Date()) throws -> SidekickPairingPayload {
        guard let components = URLComponents(string: urlString),
              components.scheme?.lowercased() == "sidekick",
              components.host?.lowercased() == "pair"
        else {
            throw ParseError.invalidScheme
        }

        let map = Dictionary(
            uniqueKeysWithValues: (components.queryItems ?? []).compactMap { item -> (String, String)? in
                guard let value = item.value else { return nil }
                return (item.name, value)
            }
        )

        guard let vStr = map["v"], let version = Int(vStr), version == 1 else {
            throw ParseError.unsupportedVersion
        }
        guard let bridgeId = map["id"], !bridgeId.isEmpty else {
            throw ParseError.missingField("id")
        }
        guard let host = map["host"], !host.isEmpty else {
            throw ParseError.missingField("host")
        }
        guard let portStr = map["port"], let port = UInt16(portStr), port >= 1024, port <= 49151 else {
            throw ParseError.invalidPort
        }
        guard let cert = map["cert"]?.lowercased(), cert.count == 64,
              cert.allSatisfy({ $0.isHexDigit })
        else {
            throw ParseError.invalidCertDigest
        }
        guard let code = map["code"], !code.isEmpty else {
            throw ParseError.missingField("code")
        }
        guard let expStr = map["exp"], let exp = TimeInterval(expStr) else {
            throw ParseError.missingField("exp")
        }
        if exp <= now.timeIntervalSince1970 {
            throw ParseError.expired
        }

        let role = map["role"].flatMap(SidekickPairingRole.init(rawValue:)) ?? .bridge

        return SidekickPairingPayload(
            version: version,
            role: role,
            bridgeId: bridgeId,
            host: host,
            port: port,
            certLeafDerSha256Hex: cert,
            pairingCode: code,
            expiresAtUnix: exp
        )
    }
}

/// Cross-platform Leaf X.509 DER SHA-256 certificate pinning matching `.NET` `SHA256.HashData(cert.RawData)`.
public enum SidekickCertificatePinning {
    /// Returns lowercase 64-character hex SHA-256 of the leaf X.509 DER bytes (`SecCertificateCopyData`).
    public static func leafDerSha256Hex(for certificate: SecCertificate) -> String {
        let der = SecCertificateCopyData(certificate) as Data
        let digest = SHA256.hash(data: der)
        return digest.map { String(format: "%02x", $0) }.joined()
    }

    /// Constant-time comparison of two lowercase hex SHA-256 strings.
    public static func matches(actualHex: String, expectedHex: String) -> Bool {
        let a = Array(actualHex.lowercased().utf8)
        let b = Array(expectedHex.lowercased().utf8)
        guard a.count == 64, b.count == 64 else { return false }
        var diff: UInt8 = 0
        for i in 0..<64 {
            diff |= a[i] ^ b[i]
        }
        return diff == 0
    }

    /// Evaluates a `sec_trust_t` / `sec_protocol_metadata_t` from Network.framework by pinning
    /// the exact leaf X.509 DER SHA-256 digest. Deliberately bypasses CA chain trust because
    /// Sidekick bridges use self-signed local certs.
    public static func verifyPinnedLeaf(
        metadata: sec_protocol_metadata_t,
        trust: sec_trust_t,
        expectedLeafDerSha256Hex: String
    ) -> Bool {
        // Preferred Network.framework API: read peer certificate chain directly from TLS metadata
        var leafDerHex: String?
        sec_protocol_metadata_access_peer_certificate_chain(metadata) { secCert in
            guard leafDerHex == nil else { return }
            let cert = sec_certificate_copy_ref(secCert).takeRetainedValue()
            leafDerHex = leafDerSha256Hex(for: cert)
        }
        if let actual = leafDerHex {
            return matches(actualHex: actual, expectedHex: expectedLeafDerSha256Hex)
        }
        // Fallback via SecTrust if chain is populated there
        let secTrust = sec_trust_copy_ref(trust).takeRetainedValue()
        guard let chain = SecTrustCopyCertificateChain(secTrust) as? [SecCertificate],
              let leaf = chain.first
        else {
            return false
        }
        return matches(actualHex: leafDerSha256Hex(for: leaf), expectedHex: expectedLeafDerSha256Hex)
    }

    /// Builds `NWParameters` configured with TLS 1.2+ and an exact leaf-DER SHA-256 verify block.
    public static func makePinnedTLSParameters(
        expectedLeafDerSha256Hex: String,
        verifyQueue: DispatchQueue = DispatchQueue(label: "sidekick.tls.verify")
    ) -> NWParameters {
        let tlsOptions = NWProtocolTLS.Options()
        sec_protocol_options_set_min_tls_protocol_version(tlsOptions.securityProtocolOptions, .TLSv12)
        sec_protocol_options_set_verify_block(
            tlsOptions.securityProtocolOptions,
            { metadata, secTrust, complete in
                let ok = verifyPinnedLeaf(
                    metadata: metadata,
                    trust: secTrust,
                    expectedLeafDerSha256Hex: expectedLeafDerSha256Hex
                )
                complete(ok)
            },
            verifyQueue
        )
        let tcpOptions = NWProtocolTCP.Options()
        tcpOptions.connectionTimeout = 5
        return NWParameters(tls: tlsOptions, tcp: tcpOptions)
    }
}
