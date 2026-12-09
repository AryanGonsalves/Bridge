# iOS and iPadOS app

Not started yet (build plan step 7). Planned layout:

| Target | Responsibility |
| --- | --- |
| `BridgeKit` (Swift package) | Protocol models, pairing, TLS pinning, connection manager, outbound queue |
| `Bridge` (app) | Pairing scanner, device list, transfers, clipboard inbox, settings |
| `BridgeShare` (Share Extension) | Send files, photos, URLs and text to the PC |
| `BridgeIntents` (App Intents) | Send Clipboard to PC, Get PC Clipboard, Send to PC |
| `BridgeWidgets` (WidgetKit) | Home and Lock Screen buttons for the same intents |

`BridgeKit` must reproduce the pairing vectors in `windows/tests/Bridge.Core.Tests/PairingTests.cs`
(also checked by `tools/fakephone`), so all three implementations agree byte for byte.
Builds run on GitHub Actions macOS runners (`.github/workflows/ios.yml`).

The app registers the `bridge` URL scheme so that scanning the PC's pairing QR code (`bridge://pair?d=...`) with the
regular Camera app opens Bridge and starts pairing. An in-app scanner stays as a fallback.
