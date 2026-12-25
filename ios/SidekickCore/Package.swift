// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "SidekickCore",
    platforms: [
        .iOS(.v18),
        .macOS(.v15),
    ],
    products: [
        .library(
            name: "SidekickCore",
            targets: ["SidekickCore"]
        ),
    ],
    targets: [
        .target(
            name: "SidekickCore",
            path: "Sources/SidekickCore"
        ),
        .testTarget(
            name: "SidekickCoreTests",
            dependencies: ["SidekickCore"],
            path: "Tests/SidekickCoreTests"
        ),
    ]
)
