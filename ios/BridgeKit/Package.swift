// swift-tools-version:5.10
import PackageDescription

let package = Package(
    name: "BridgeKit",
    platforms: [.iOS(.v17), .macOS(.v14)],
    products: [
        .library(name: "BridgeKit", targets: ["BridgeKit"]),
    ],
    targets: [
        .target(name: "BridgeKit"),
        .testTarget(name: "BridgeKitTests", dependencies: ["BridgeKit"]),
    ]
)
