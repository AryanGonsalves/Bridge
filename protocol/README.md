# Bridge protocol v1

The PC runs one HTTPS listener (default port **47820**). Both sides use self-signed certificates over their
P-256 identity keys; trust comes from pinning the key fingerprint exchanged during QR pairing.

- **Fingerprint**: lowercase hex SHA-256 of the certificate's SubjectPublicKeyInfo (DER).
- **TLS**: 1.3 where the OS supports it, 1.2 (ECDHE + AES-GCM) on Windows 10. The phone always presents its client certificate.
- **Discovery**: mDNS `_bridge._tcp.local`, TXT `v=1`, `id=<pc device id>`. The QR code also carries LAN addresses as a fallback.

## Pairing

1. The PC shows a QR code holding [`QrPayload`](#qr-payload): its device ID, name, fingerprint, addresses, port,
   a one-time 128-bit secret and an expiry (2 minutes).
2. The phone connects to `POST /v1/pair` with its client certificate, checks the server fingerprint against the QR,
   and sends `{deviceId, name, platform, proof}` where
   `proof = base64url(HMAC-SHA256(secret, "bridge-pair-v1-client|" + phoneFp + "|" + pcFp))`.
3. The PC checks the proof, marks the QR as used, and both screens show the confirmation code:
   `SHA-256("bridge-confirm-v1|" + min(fpA, fpB) + "|" + max(fpA, fpB))`, first 4 bytes big-endian, mod 1,000,000, zero-padded to 6 digits.
4. If the user approves, the PC replies `{deviceId, name, confirm, proof}` with
   `proof = base64url(HMAC-SHA256(secret, "bridge-pair-v1-server|" + phoneFp + "|" + pcFp))`. The phone verifies it.

Errors: `400 bad_request`, `403 bad_proof`, `403 pairing_declined`, `410 pairing_closed` (expired or already used).

### QR payload

```json
{ "v": 1, "id": "<pc id>", "name": "DESKTOP-1", "fp": "<64 hex>", "addrs": ["192.168.1.20"], "port": 47820,
  "secret": "<base64url 16 bytes>", "exp": 1765247520000 }
```

The host also prints it as `bridge://pair?d=<base64url of that JSON>`.

## Control channel

`wss://<pc>:47820/v1/ws`, client certificate of a paired device required (otherwise `401`).
The phone sends `hello` first (within 10 s); the PC answers with its own `hello`, then flushes any queued clipboard items.
Every frame is one envelope, validated by [`schemas/v1.schema.json`](schemas/v1.schema.json).

| Type | Direction | Purpose |
| --- | --- | --- |
| `hello` | both | Name, platform, app version, capabilities |
| `clip.push` | both | Clipboard item: text, url, or image (inline up to 256 KB, else `blobRef`) |
| `clip.ack` | both | Confirms a `clip.push` by envelope id; the PC keeps unacked items for offline phones |
| `file.offer` | both | List of files; the envelope id is the offer id |
| `file.accept` | both | PC as receiver returns upload URLs; phone as receiver downloads from `/v1/blob/out/...` |
| `file.reject` | both | Receiver declined |
| `file.done` | both | Receiver reports per-file results after checking SHA-256 |
| `url.open` | both | Open a link on the other device |
| `ping` / `pong` | both | Keep-alive |
| `error` | both | `{code, message, refId?}` for a frame that could not be handled |

## Blob endpoints (paired client certificate required)

| Method and path | Use |
| --- | --- |
| `PUT /v1/blob/in/{offerId}/{index}` | Phone uploads a file. `Content-Range: bytes <start>-<end>/<total>` resumes; a wrong start returns `409` with `received` |
| `GET /v1/blob/in/{offerId}/{index}/status` | `{received, complete}` for resuming |
| `GET /v1/blob/out/{offerId}/{index}` | Phone downloads a file the PC offered. Supports `Range` |
| `PUT /v1/blob/clip/{ulid}` | Phone uploads a large clipboard image before sending `clip.push` with `blobRef: "clip/<ulid>"` |
| `GET /v1/blob/clip/{ulid}` | Phone fetches a large clipboard image the PC sent |

## Bluetooth LE presence (wake-up)

The PC also runs a Bluetooth LE GATT service so the iPhone app can be woken while it is suspended.
It carries no clipboard content: it only says "something changed", and the phone then fetches over the pinned TLS
connection above (the PC flushes queued `clip.push` messages right after `hello`).

| UUID | Kind | Contents |
| --- | --- | --- |
| `6b1d0001-5a2e-4f6b-9c3d-2b1e7a90c4f1` | Service | Advertised, connectable |
| `6b1d0002-5a2e-4f6b-9c3d-2b1e7a90c4f1` | Read | The PC's device ID (UTF-8). The phone only subscribes if it matches the paired PC |
| `6b1d0003-5a2e-4f6b-9c3d-2b1e7a90c4f1` | Notify, Read | 4-byte little-endian counter, bumped on every local clipboard change while a paired phone is offline |

The phone keeps a pending connection to the PC (CoreBluetooth with state restoration and the `bluetooth-central`
background mode), so iOS reconnects when the PC is in range and relaunches the app for each notification.
