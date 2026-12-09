# iOS and iPadOS app

`BridgeKit` and the main `Bridge` app target are in place; the widget, share extension and keyboard come next. Layout:

| Target | Responsibility |
| --- | --- |
| `BridgeKit` (Swift package) | Protocol models, pairing math, pairing links, P-256 identity and self-signed certificate, clip hashing. pinned TLS, Keychain identity, pairing client, connection. Bluetooth presence next |
| `Bridge` (app) | Pairing via `bridge://` links, clipboard inbox, files, settings, App Intents for Back Tap / Action Button / Shortcuts |
| `BridgeShare` (Share Extension) | Send files, photos, URLs and text to the PC |
| `BridgeWidgets` (WidgetKit) | Home and Lock Screen buttons for the same intents |
| `BridgeKeyboard` (keyboard extension) | "Paste from PC" key (needs an App Group; postponed if free signing cannot provide one) |

`BridgeKit` must reproduce the pairing vectors in `windows/tests/Bridge.Core.Tests/PairingTests.cs`
(also checked by `tools/fakephone`), so all three implementations agree byte for byte.
Builds run on GitHub Actions macOS runners (`.github/workflows/ios.yml`).

The app registers the `bridge` URL scheme so that scanning the PC's pairing QR code (`bridge://pair?d=...`) with the
regular Camera app opens Bridge and starts pairing. An in-app scanner stays as a fallback.

## Signing and install

Built for a **free Apple ID**: GitHub Actions produces an unsigned `.ipa`, which SideStore signs, installs and refreshes
every 7 days in the background. Bridge uses 4 App IDs (app, widget, share extension, keyboard) and 1 of the 3 sideload
slots. Moving to a paid developer account later only changes signing in CI.

## Build

`ios/project.yml` is an [XcodeGen](https://github.com/yonaskolb/XcodeGen) spec; the Xcode project is generated in CI and
not committed. The workflow in `ios/ci/ios.yml` (copy it to `.github/workflows/ios.yml`) tests BridgeKit and uploads
an unsigned `Bridge-unsigned.ipa` artifact for SideStore.

## Run the BridgeKit tests

On a Mac: `swift test --package-path ios/BridgeKit`. Without a Mac, push and check the "iOS app" workflow on GitHub.
