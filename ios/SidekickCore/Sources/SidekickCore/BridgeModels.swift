import Foundation

public struct PairedBridgeConfig: Codable, Equatable, Sendable {
    public let bridgeId: String
    public var host: String
    public var port: UInt16
    public let certLeafDerSha256Hex: String
    public let deviceId: String
    public let token: String

    public init(
        bridgeId: String,
        host: String,
        port: UInt16,
        certLeafDerSha256Hex: String,
        deviceId: String,
        token: String
    ) {
        self.bridgeId = bridgeId
        self.host = host
        self.port = port
        self.certLeafDerSha256Hex = certLeafDerSha256Hex
        self.deviceId = deviceId
        self.token = token
    }
}

public struct SidekickThread: Codable, Equatable, Identifiable, Sendable {
    public let handle: String
    public let title: String
    public let project: String
    public let status: String
    public let active: Bool
    public let pinned: Bool
    public let needsAttention: Bool
    public let visibleInSidebar: Bool

    public var id: String { handle }

    public init(
        handle: String,
        title: String,
        project: String,
        status: String,
        active: Bool,
        pinned: Bool,
        needsAttention: Bool,
        visibleInSidebar: Bool
    ) {
        self.handle = handle
        self.title = title
        self.project = project
        self.status = status
        self.active = active
        self.pinned = pinned
        self.needsAttention = needsAttention
        self.visibleInSidebar = visibleInSidebar
    }
}

public struct SidekickThreadMessage: Codable, Equatable, Sendable {
    public let role: String
    public let text: String
}

public struct SidekickThreadDetail: Codable, Equatable, Sendable {
    public let handle: String
    public let title: String
    public let project: String
    public let status: String
    public let waitingForInput: Bool
    public let pendingRequestCount: Int
    public let latestRunId: String?
    public let messages: [SidekickThreadMessage]
}

public struct SwitchThreadResponse: Codable, Equatable, Sendable {
    public let ok: Bool
    public let outcome: String?
    public let title: String?
    public let project: String?
    public let error: String?
}
