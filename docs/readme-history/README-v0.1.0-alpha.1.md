# Bridge

Continuity-style features for people who use an iPhone or iPad with a Windows PC: shared clipboard, file and photo
transfer, and sending links and tabs between devices. Everything stays on your local network, encrypted end to end
between devices you paired yourself. No account, no cloud.

> **Status: v0.1.0-alpha.1.** The Windows server, protocol, and a test client are working and tested.
> The Windows tray app and the iPhone app come next. See the [roadmap](#roadmap).

## What works today

| Feature | Status |
| --- | --- |
| QR pairing with pinned keys and a 6-digit confirmation code | Done |
| Clipboard text and links, both directions | Done (server side) |
| Clipboard images, both directions (inline up to 256 KB, larger as a blob) | Done (server side) |
| File transfer, both directions, resumable, SHA-256 verified | Done (server side) |
| Open a link on the other device | Done (server side) |
| Clipboard waits for a phone that was offline | Done |
| LAN discovery with mDNS (`_bridge._tcp`) | Done |
| Windows tray app (clipboard listener, toasts, Explorer menu) | Next |
| iPhone and iPad app | After the tray app |

## Repository layout

| Path | What it is |
| --- | --- |
| `windows/src/Bridge.Core` | Protocol models, identity keys, pairing math, routing, clipboard queue. No UI, no networking |
| `windows/src/Bridge.Net` | HTTPS + WebSocket server (Kestrel), blob transfer, pairing endpoint, mDNS responder |
| `windows/src/Bridge.Host` | `bridge-host`, a console app that runs the server for development and testing |
| `windows/tests` | xUnit tests for Core and Net, including a real server on loopback |
| `tools/fakephone` | Python stand-in for the iPhone app, plus end-to-end and schema tests |
| `protocol` | Protocol v1 description and JSON Schema |
| `ios` | iPhone and iPad app (not started) |
| `extension` | Edge and Chrome extension (planned for v0.2) |
| `docs/readme-history` | Every previous version of this README |

## Try it on Windows

You need the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) and Python 3.11 or newer.

```powershell
cd D:\Bridge
dotnet build windows\Bridge.sln
dotnet run --project windows\src\Bridge.Host -- --pair
```

The host prints a pairing payload and saves it to `%LOCALAPPDATA%\Bridge\pairing.json`. Windows may ask to allow
`bridge-host` through the firewall: allow it on private networks.

In a second terminal, pair the fake phone and send things to the PC:

```powershell
cd D:\Bridge\tools\fakephone
python -m pip install -r requirements.txt
python fakephone.py pair --qr "$env:LOCALAPPDATA\Bridge\pairing.json"
python fakephone.py run --clip "hello from my phone" --url https://example.com --send C:\path\to\file.pdf
```

Type `help` in the host for commands such as `clip <text>`, `image <path>`, `send <path>` and `devices`.
Received files go to `Downloads\Bridge`.

## Run the tests

```powershell
dotnet test windows\Bridge.sln
python -m pytest tools\fakephone -v
```

GitHub Actions runs both on Windows and Ubuntu for every push. iOS builds will run on GitHub's macOS runners,
so no Mac is needed for development.

## Security model (short version)

- Each device has its own P-256 key. The PC's key is encrypted with Windows DPAPI for your user account.
- Pairing uses a one-time secret in the QR code, valid for 2 minutes. Both sides prove they know it, bound to both
  key fingerprints, and both screens show the same 6-digit code.
- After pairing, every connection is TLS with the other device's key pinned. Unknown devices get `401`.
- Received files are never opened automatically, and file names are cleaned so they cannot leave the save folder.

Full details: [`protocol/README.md`](protocol/README.md).

## Roadmap

| Version | Scope |
| --- | --- |
| v0.1 | Pairing, clipboard both ways, files, send link to PC, Windows tray app, iPhone app with Share Extension |
| v0.2 | Browser extension for tabs, Shortcuts actions and widgets, clipboard history |
| v0.3 | iPhone notifications and battery on the PC over Bluetooth LE |
| v0.4 | Encrypted relay for different networks, multiple devices |

## Versioning

Releases are git tags (`v0.1.0-alpha.1`, `v0.1.0`, ...) with notes in [`CHANGELOG.md`](CHANGELOG.md). Pushing a tag
builds and publishes a GitHub Release. Before this README changes, the current copy is saved to
`docs/readme-history/` with `python tools/archive_readme.py <version>`.

## License

[Apache License 2.0](LICENSE). Copyright 2026 Aryan Gonsalves.
