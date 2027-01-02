// swift-tools-version: 6.2
import PackageDescription

let package = Package(
    name: "BargCore",
    platforms: [.macOS(.v15)],
    products: [
        .library(name: "BargCore", targets: ["BargCore"]),
        .executable(name: "barg-cli", targets: ["barg-cli"]),
    ],
    targets: [
        // ICU's character directions (libicucore ships with macOS); Swift's Unicode API has no bidi class.
        .systemLibrary(name: "CICU", path: "Sources/CICU"),
        .target(name: "BargCore", dependencies: ["CICU"], resources: [.copy("Resources/wordfreq-fa.tsv"), .copy("Resources/ai-models.json")]),
        .executableTarget(name: "barg-cli", dependencies: ["BargCore"]),
        .testTarget(name: "BargCoreTests", dependencies: ["BargCore"], resources: [.copy("Fixtures")]),
    ]
)
