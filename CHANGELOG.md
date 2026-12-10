# Changelog

All notable changes to Bridge. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and versions follow [Semantic Versioning](https://semver.org/).

## [Unreleased]

### Added
- **Bluetooth wake-up (prototype).** The tray app runs a Bluetooth LE service and pings it whenever you copy something
  while a paired iPhone is not connected. The iPhone app stays linked in the background (CoreBluetooth state
  restoration), wakes on the ping, fetches the item over Wi-Fi, and tries to put it on the clipboard without being
  opened. Whether iOS allows that background write is recorded in the app's new **Diagnostics** screen; if it is
  blocked, a "Copied on PC" notification appears instead and the item is copied when Bridge opens.
- Tray menu shows Bluetooth wake-up status and explains when the PC's adapter can't act as a Bluetooth peripheral.
- `ios/BridgeKit` Swift package: protocol v1 envelope and messages, ULIDs, pairing proofs and confirmation code,
  `bridge://pair` link parsing, P-256 device identity with a self-signed X.509 certificate for TLS client auth,
  clipboard hashing. Its tests use the same pairing vectors as the C# and Python code.
- BridgeKit networking: Keychain-stored identity turned into a `SecIdentity`, URLSession delegate that pins the PC's
  key and answers client-certificate challenges, pairing client, and the WebSocket connection (clipboard both ways
  with acknowledgements, large images as blobs, receiving files, opening links).
- iPhone app (SwiftUI, iOS 17+): pairs from the Camera's `bridge://pair` link (or a pasted link), shows the PC's
  latest clipboard and copies it automatically when Bridge opens, posts a "Copied on PC" notification otherwise,
  sends the iPhone clipboard with a button or the "Send Clipboard" App Intent (Back Tap, Action Button, Shortcuts,
  Siri), saves received files to Files > On My iPhone > Bridge > Received.
- `ios/project.yml` (XcodeGen) and `ios/ci/ios.yml`, a workflow that tests BridgeKit and builds an unsigned
  `Bridge-unsigned.ipa` for SideStore.
- Tray app pairing window: **Copy link** button for pairing without the Camera.
- iPhone images are sent as PNG when they fit the 10 MB clipboard limit (screenshots) and as JPEG otherwise
  (full-size camera photos), so large photos no longer fail.

### Changed
- `Bridge.Windows` targets `net8.0-windows10.0.19041.0` for the WinRT Bluetooth APIs (still runs on Windows 10 1809+).
- The pairing QR code now holds a `bridge://pair?d=...` link instead of raw JSON, so the iPhone Camera app can
  open Bridge directly once the app registers the `bridge` URL scheme.
- Advertised addresses list home-network ranges (192.168.x, 10.x, 172.16-31.x) first and VPN or carrier-grade NAT
  addresses (100.64.0.0/10, for example Tailscale) last. VirtualBox and Bluetooth adapters are skipped.

## [0.1.0-alpha.2] - 2026-12-08

The Windows tray app.

### Added
- `Bridge.exe` tray app (WinForms, no extra packages): runs the server, syncs the Windows clipboard both ways
  (text and images, skipping content marked private by password managers), shows a pairing window with a QR code,
  confirms the 6-digit code, notifies on received files and links, sends files from a picker or the Explorer
  "Send to" menu, starts with Windows, and keeps settings and logs in `%LOCALAPPDATA%\Bridge`.
- `Bridge.Core.Qr`: dependency-free QR code encoder (byte mode, versions 1 to 40, all error-correction levels),
  verified by decoding with ZXing.
- `bridge-host` now prints the pairing QR code in the terminal.

### Changed
- Release workflow refreshes an existing release instead of failing when a tag is pushed again.

## [0.1.0-alpha.1] - 2026-12-08

First code: the Windows server foundation, the protocol, and a test client.

### Added
- `Bridge.Core`: protocol v1 envelope and message bodies, ULIDs, P-256 device identity with DPAPI-protected storage,
  QR pairing (one-time secret, HMAC proofs bound to both key fingerprints, 6-digit confirmation code),
  paired-device store, message router, per-device clipboard queue with acknowledgements.
- `Bridge.Net`: Kestrel HTTPS server with client certificates and fingerprint pinning, TLS 1.2 and 1.3,
  WebSocket control channel, resumable file uploads with SHA-256 checks, range downloads, large clipboard images
  as blobs, and an mDNS responder for `_bridge._tcp.local`.
- `bridge-host`: developer console that runs the server and can send clipboard text, images, links and files.
- `tools/fakephone`: Python client that behaves like the iPhone app, with end-to-end and JSON Schema tests.
- `protocol/`: written protocol description and JSON Schema for every message.
- xUnit tests (90) for Core and Net, including a real server on loopback.
- GitHub Actions: Windows and Ubuntu builds with all tests, iOS workflow ready for the Swift package, tagged releases.
- Apache-2.0 license, README history folder.
