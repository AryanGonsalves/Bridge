# Changelog

All notable changes to Bridge. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and versions follow [Semantic Versioning](https://semver.org/).

## [Unreleased]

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
