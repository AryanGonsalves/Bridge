#!/usr/bin/env python3
"""
fakephone: a scriptable stand-in for the Bridge iPhone app.

It speaks protocol v1 exactly like the real app will (client certificate, pinned server key,
pairing proof, WebSocket control channel, blob uploads and downloads), so the Windows side can be
built and tested without an iPhone or a Mac.

Usage:
  python fakephone.py pair --qr pairing.json          # or --link "bridge://pair?d=..."
  python fakephone.py run                              # stay connected, print what arrives
  python fakephone.py run --clip "hello" --url https://example.com --send notes.pdf --image cat.png --exit-after 5
"""
from __future__ import annotations

import argparse
import asyncio
import base64
import datetime as dt
import hashlib
import hmac
import http.client
import json
import mimetypes
import os
import secrets
import ssl
import sys
import time
import uuid
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Callable

from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.x509.oid import ExtendedKeyUsageOID, NameOID
from websockets.asyncio.client import connect

PROTOCOL_VERSION = 1
INLINE_IMAGE_BYTES = 256 * 1024
CHUNK = 1024 * 1024
ULID_ALPHABET = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"


# --------------------------------------------------------------------------- helpers

def ulid() -> str:
    value = (int(time.time() * 1000) << 80) | secrets.randbits(80)
    return "".join(ULID_ALPHABET[(value >> (5 * i)) & 31] for i in reversed(range(26)))


def b64url(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def b64url_decode(text: str) -> bytes:
    return base64.urlsafe_b64decode(text + "=" * (-len(text) % 4))


def sha256_hex(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def fingerprint_of_der_cert(der: bytes) -> str:
    cert = x509.load_der_x509_certificate(der)
    spki = cert.public_key().public_bytes(serialization.Encoding.DER, serialization.PublicFormat.SubjectPublicKeyInfo)
    return sha256_hex(spki)


def pair_proof(label: str, secret: bytes, phone_fp: str, pc_fp: str) -> str:
    return b64url(hmac.new(secret, f"{label}|{phone_fp}|{pc_fp}".encode(), hashlib.sha256).digest())


def confirmation_code(fp_a: str, fp_b: str) -> str:
    first, second = sorted([fp_a, fp_b])
    digest = hashlib.sha256(f"bridge-confirm-v1|{first}|{second}".encode()).digest()
    return f"{int.from_bytes(digest[:4], 'big') % 1_000_000:06d}"


def envelope(msg_type: str, sender: str, body: dict | None = None, msg_id: str | None = None) -> dict:
    return {"v": PROTOCOL_VERSION, "id": msg_id or ulid(), "type": msg_type, "from": sender,
            "ts": int(time.time() * 1000), "body": body or {}}


class PinError(Exception):
    pass


# --------------------------------------------------------------------------- identity and state

@dataclass
class PhoneState:
    directory: Path
    device_id: str = ""
    name: str = "Fake iPhone"
    pc: dict[str, Any] = field(default_factory=dict)

    @property
    def key_path(self) -> Path:
        return self.directory / "key.pem"

    @property
    def cert_path(self) -> Path:
        return self.directory / "cert.pem"

    @property
    def downloads(self) -> Path:
        path = self.directory / "downloads"
        path.mkdir(parents=True, exist_ok=True)
        return path

    @classmethod
    def load(cls, directory: Path, name: str | None = None) -> "PhoneState":
        directory.mkdir(parents=True, exist_ok=True)
        state = cls(directory)
        state_file = directory / "state.json"
        if state_file.exists():
            data = json.loads(state_file.read_text())
            state.device_id, state.name, state.pc = data["deviceId"], data["name"], data.get("pc", {})
        else:
            state.device_id = uuid.uuid4().hex
        if name:
            state.name = name
        if not state.key_path.exists():
            state._create_identity()
        state.save()
        return state

    def save(self) -> None:
        (self.directory / "state.json").write_text(
            json.dumps({"deviceId": self.device_id, "name": self.name, "pc": self.pc}, indent=2))

    def _create_identity(self) -> None:
        key = ec.generate_private_key(ec.SECP256R1())
        subject = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, f"Bridge {self.device_id}")])
        now = dt.datetime.now(dt.timezone.utc)
        cert = (x509.CertificateBuilder()
                .subject_name(subject).issuer_name(subject)
                .public_key(key.public_key())
                .serial_number(x509.random_serial_number())
                .not_valid_before(now - dt.timedelta(days=1))
                .not_valid_after(now + dt.timedelta(days=365 * 20))
                .add_extension(x509.BasicConstraints(ca=False, path_length=None), critical=True)
                .add_extension(x509.ExtendedKeyUsage([ExtendedKeyUsageOID.CLIENT_AUTH, ExtendedKeyUsageOID.SERVER_AUTH]), critical=False)
                .sign(key, hashes.SHA256()))
        self.key_path.write_bytes(key.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8,
                                                    serialization.NoEncryption()))
        self.cert_path.write_bytes(cert.public_bytes(serialization.Encoding.PEM))

    @property
    def fingerprint(self) -> str:
        cert = x509.load_pem_x509_certificate(self.cert_path.read_bytes())
        return fingerprint_of_der_cert(cert.public_bytes(serialization.Encoding.DER))

    def ssl_context(self) -> ssl.SSLContext:
        # Self-signed on both sides: trust comes from comparing the pinned fingerprint after the handshake.
        ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        ctx.check_hostname = False
        ctx.verify_mode = ssl.CERT_NONE
        ctx.minimum_version = ssl.TLSVersion.TLSv1_2
        ctx.load_cert_chain(self.cert_path, self.key_path)
        return ctx


# --------------------------------------------------------------------------- HTTPS with pinning

class PinnedHttp:
    def __init__(self, state: PhoneState, host: str, port: int, expected_fp: str):
        self.state, self.host, self.port, self.expected_fp = state, host, port, expected_fp

    def request(self, method: str, path: str, body: bytes | None = None,
                headers: dict[str, str] | None = None, timeout: float = 30) -> tuple[int, bytes]:
        conn = http.client.HTTPSConnection(self.host, self.port, context=self.state.ssl_context(), timeout=timeout)
        try:
            conn.connect()
            actual = fingerprint_of_der_cert(conn.sock.getpeercert(binary_form=True))
            if actual != self.expected_fp:
                raise PinError(f"Server key {actual[:16]}... does not match the paired PC {self.expected_fp[:16]}...")
            conn.request(method, path, body=body, headers=headers or {})
            response = conn.getresponse()
            return response.status, response.read()
        finally:
            conn.close()

    def json(self, method: str, path: str, payload: Any = None) -> tuple[int, Any]:
        body = json.dumps(payload).encode() if payload is not None else None
        status, data = self.request(method, path, body, {"Content-Type": "application/json"} if body else None)
        return status, (json.loads(data) if data else None)


# --------------------------------------------------------------------------- pairing

def parse_qr(qr_file: str | None, link: str | None) -> dict:
    if qr_file:
        return json.loads(Path(qr_file).read_text())
    if link:
        if not link.startswith("bridge://pair?d="):
            raise ValueError("Pairing link must start with bridge://pair?d=")
        return json.loads(b64url_decode(link.split("d=", 1)[1]))
    raise ValueError("Give --qr or --link.")


def pair(state: PhoneState, qr: dict) -> dict:
    if qr.get("v") != PROTOCOL_VERSION:
        raise ValueError(f"Unsupported QR version {qr.get('v')}")
    if qr["exp"] < time.time() * 1000:
        raise ValueError("This QR code has expired. Show a new one on the PC.")

    secret = b64url_decode(qr["secret"])
    phone_fp, pc_fp = state.fingerprint, qr["fp"]
    code = confirmation_code(phone_fp, pc_fp)
    print(f"Confirmation code (should match the PC): {code}")

    last_error: Exception | None = None
    for host in qr["addrs"]:
        http_client = PinnedHttp(state, host, qr["port"], pc_fp)
        try:
            status, response = http_client.json("POST", "/v1/pair", {
                "deviceId": state.device_id, "name": state.name, "platform": "ios",
                "proof": pair_proof("bridge-pair-v1-client", secret, phone_fp, pc_fp)})
        except (OSError, PinError) as exc:
            last_error = exc
            continue
        if status != 200:
            raise RuntimeError(f"Pairing failed ({status}): {response}")
        expected = pair_proof("bridge-pair-v1-server", secret, phone_fp, pc_fp)
        if not hmac.compare_digest(expected, response["proof"]):
            raise RuntimeError("PC's pairing proof is wrong. Not pairing.")
        if response["confirm"] != code:
            raise RuntimeError("Confirmation codes differ. Not pairing.")
        state.pc = {"deviceId": response["deviceId"], "name": response["name"], "fp": pc_fp,
                    "addrs": [host] + [a for a in qr["addrs"] if a != host], "port": qr["port"]}
        state.save()
        print(f"Paired with {response['name']}.")
        return state.pc
    raise RuntimeError(f"Could not reach the PC at {qr['addrs']}: {last_error}")


# --------------------------------------------------------------------------- session

class Session:
    """A connected phone. Call methods from inside `async with Session(...)`."""

    def __init__(self, state: PhoneState, log: Callable[[str], None] = print):
        if not state.pc:
            raise RuntimeError("Not paired. Run 'pair' first.")
        self.state, self.log = state, log
        self.pc = state.pc
        self.host = self.pc["addrs"][0]
        self.http = PinnedHttp(state, self.host, self.pc["port"], self.pc["fp"])
        self.ws = None
        self.events: asyncio.Queue[dict] = asyncio.Queue()
        self._waiters: list[tuple[Callable[[dict], bool], asyncio.Future]] = []
        self._reader: asyncio.Task | None = None
        self.received_clips: list[dict] = []
        self.received_files: list[Path] = []
        self.received_urls: list[str] = []

    async def __aenter__(self) -> "Session":
        url = f"wss://{self.host}:{self.pc['port']}/v1/ws"
        self.ws = await connect(url, ssl=self.state.ssl_context(), max_size=16 * 1024 * 1024, open_timeout=10)
        der = self.ws.transport.get_extra_info("ssl_object").getpeercert(binary_form=True)
        if fingerprint_of_der_cert(der) != self.pc["fp"]:
            await self.ws.close()
            raise PinError("Server key does not match the paired PC.")
        await self.send("hello", {"name": self.state.name, "platform": "ios", "appVersion": "0.1.0-fake",
                                  "capabilities": ["clip.text", "clip.image", "files", "url"]})
        hello = json.loads(await asyncio.wait_for(self.ws.recv(), 10))
        if hello["type"] != "hello":
            raise RuntimeError(f"Expected hello, got {hello['type']}")
        self.log(f"Connected to {hello['body']['name']} (app {hello['body']['appVersion']})")
        self._reader = asyncio.create_task(self._read_loop())
        return self

    async def __aexit__(self, *exc) -> None:
        if self._reader:
            self._reader.cancel()
        if self.ws:
            await self.ws.close()

    async def send(self, msg_type: str, body: dict | None = None, msg_id: str | None = None) -> str:
        env = envelope(msg_type, self.state.device_id, body, msg_id)
        await self.ws.send(json.dumps(env))
        return env["id"]

    def wait_for(self, predicate: Callable[[dict], bool], timeout: float = 15) -> "asyncio.Future[dict]":
        future = asyncio.get_running_loop().create_future()
        self._waiters.append((predicate, future))
        return asyncio.ensure_future(asyncio.wait_for(future, timeout))

    async def _read_loop(self) -> None:
        try:
            async for raw in self.ws:
                env = json.loads(raw)
                await self._handle(env)
                for predicate, future in list(self._waiters):
                    if not future.done() and predicate(env):
                        future.set_result(env)
                        self._waiters.remove((predicate, future))
                await self.events.put(env)
        except asyncio.CancelledError:
            pass
        except Exception as exc:  # connection dropped
            self.log(f"Connection closed: {exc}")

    async def _handle(self, env: dict) -> None:
        t, body = env["type"], env["body"]
        if t == "ping":
            await self.send("pong")
        elif t == "clip.push":
            await self._on_clip(env)
        elif t == "url.open":
            self.received_urls.append(body["url"])
            self.log(f"PC asked to open {body['url']}")
        elif t == "file.offer":
            asyncio.create_task(self._download_offer(env))
        elif t == "error":
            self.log(f"PC reported error {body['code']}: {body['message']}")

    async def _on_clip(self, env: dict) -> None:
        body = env["body"]
        if body["kind"] in ("text", "url"):
            ok = sha256_hex(body["text"].encode()) == body["sha256"]
            self.log(f"PC clipboard ({body['kind']}): {body['text']}")
        else:
            if body.get("data"):
                data = base64.b64decode(body["data"])
            else:
                status, data = await asyncio.to_thread(self.http.request, "GET", f"/v1/blob/{body['blobRef']}")
                if status != 200:
                    self.log(f"Could not fetch clip blob ({status})")
                    return
            ok = sha256_hex(data) == body["sha256"]
            self.log(f"PC clipboard (image, {len(data)} bytes)")
        if ok:
            self.received_clips.append(body)
            await self.send("clip.ack", {"id": env["id"]})
        else:
            self.log("Clipboard checksum mismatch, not acking.")

    async def _download_offer(self, env: dict) -> None:
        offer_id, files = env["id"], env["body"]["files"]
        await self.send("file.accept", {"offerId": offer_id})
        results = []
        for index, meta in enumerate(files):
            status, data = await asyncio.to_thread(self.http.request, "GET", f"/v1/blob/out/{offer_id}/{index}")
            ok = status == 200 and sha256_hex(data) == meta["sha256"]
            if ok:
                path = self.state.downloads / Path(meta["name"]).name
                path.write_bytes(data)
                self.received_files.append(path)
                self.log(f"Downloaded {meta['name']} ({len(data)} bytes)")
            results.append({"name": meta["name"], "ok": ok, **({} if ok else {"error": f"http_{status}_or_checksum"})})
        await self.send("file.done", {"offerId": offer_id, "results": results})

    # ------------------------------------------------------------------ actions

    async def send_clip_text(self, text: str) -> dict:
        kind = "url" if text.strip().startswith(("http://", "https://")) else "text"
        msg_id = ulid()
        ack = self.wait_for(lambda e: e["type"] == "clip.ack" and e["body"]["id"] == msg_id)
        await self.send("clip.push", {"kind": kind, "sha256": sha256_hex(text.encode()), "text": text,
                                      "size": len(text.encode())}, msg_id)
        return await ack

    async def send_clip_image(self, data: bytes, mime: str = "image/png") -> dict:
        body: dict[str, Any] = {"kind": "image", "sha256": sha256_hex(data), "mime": mime, "size": len(data)}
        if len(data) <= INLINE_IMAGE_BYTES:
            body["data"] = base64.b64encode(data).decode()
        else:
            blob_id = ulid()
            status, _ = await asyncio.to_thread(self.http.request, "PUT", f"/v1/blob/clip/{blob_id}", data,
                                                {"Content-Type": mime})
            if status != 200:
                raise RuntimeError(f"Clip upload failed ({status})")
            body["blobRef"] = f"clip/{blob_id}"
        msg_id = ulid()
        ack = self.wait_for(lambda e: e["type"] == "clip.ack" and e["body"]["id"] == msg_id)
        await self.send("clip.push", body, msg_id)
        return await ack

    async def send_url(self, url: str) -> None:
        await self.send("url.open", {"url": url})

    async def send_files(self, paths: list[Path]) -> dict:
        metas = [{"name": p.name, "size": p.stat().st_size,
                  "mime": mimetypes.guess_type(p.name)[0] or "application/octet-stream",
                  "sha256": sha256_hex(p.read_bytes())} for p in paths]
        offer_id = ulid()
        answer = self.wait_for(lambda e: e["type"] in ("file.accept", "file.reject") and e["body"]["offerId"] == offer_id,
                               timeout=90)
        done = self.wait_for(lambda e: e["type"] == "file.done" and e["body"]["offerId"] == offer_id, timeout=600)
        await self.send("file.offer", {"files": metas}, offer_id)
        reply = await answer
        if reply["type"] == "file.reject":
            done.cancel()
            raise RuntimeError(f"PC declined: {reply['body']['reason']}")
        for path, upload_url in zip(paths, reply["body"]["uploadUrls"]):
            await asyncio.to_thread(self._upload_resumable, path, upload_url)
        return await done

    def _upload_resumable(self, path: Path, upload_url: str) -> None:
        size = path.stat().st_size
        status, data = self.http.request("GET", f"{upload_url}/status")
        sent = json.loads(data)["received"] if status == 200 else 0
        with path.open("rb") as f:
            f.seek(sent)
            while True:
                chunk = f.read(CHUNK)
                if not chunk and sent > 0:
                    break
                end = sent + len(chunk) - 1
                status, data = self.http.request("PUT", upload_url, chunk, {
                    "Content-Type": "application/octet-stream",
                    "Content-Range": f"bytes {sent}-{max(end, sent)}/{size}"})
                if status not in (200, 422):
                    raise RuntimeError(f"Upload of {path.name} failed ({status}): {data[:200]!r}")
                sent += len(chunk)
                if sent >= size:
                    break
        self.log(f"Uploaded {path.name} ({size} bytes)")


# --------------------------------------------------------------------------- CLI

async def run(args: argparse.Namespace, state: PhoneState) -> None:
    async with Session(state) as session:
        if args.clip:
            await session.send_clip_text(args.clip)
            print("Clipboard text delivered.")
        if args.image:
            data = Path(args.image).read_bytes()
            await session.send_clip_image(data, mimetypes.guess_type(args.image)[0] or "image/png")
            print("Clipboard image delivered.")
        if args.url:
            await session.send_url(args.url)
            print("Link sent.")
        if args.send:
            done = await session.send_files([Path(p) for p in args.send])
            print("Transfer finished:", done["body"]["results"])
        if args.exit_after is not None:
            await asyncio.sleep(args.exit_after)
        else:
            print("Listening. Ctrl+C to stop.")
            await asyncio.Event().wait()


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Bridge fake phone for testing the Windows side.")
    parser.add_argument("--state", default=os.environ.get("FAKEPHONE_STATE", "fakephone-state"),
                        help="Directory for this fake phone's key and pairing (default ./fakephone-state)")
    parser.add_argument("--name", help="Device name to show on the PC")
    sub = parser.add_subparsers(dest="command", required=True)

    p_pair = sub.add_parser("pair", help="Pair using the PC's QR payload")
    p_pair.add_argument("--qr", help="Path to pairing.json written by bridge-host")
    p_pair.add_argument("--link", help="bridge://pair?d=... link printed by bridge-host")

    p_run = sub.add_parser("run", help="Connect and optionally send things")
    p_run.add_argument("--clip", help="Send this text as the clipboard")
    p_run.add_argument("--image", help="Send this image file as the clipboard")
    p_run.add_argument("--url", help="Ask the PC to open this URL")
    p_run.add_argument("--send", nargs="+", help="Send these files")
    p_run.add_argument("--exit-after", type=float, help="Disconnect after N seconds")

    args = parser.parse_args(argv)
    state = PhoneState.load(Path(args.state), args.name)
    try:
        if args.command == "pair":
            pair(state, parse_qr(args.qr, args.link))
        else:
            asyncio.run(run(args, state))
    except KeyboardInterrupt:
        pass
    except (RuntimeError, ValueError, PinError, OSError) as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
