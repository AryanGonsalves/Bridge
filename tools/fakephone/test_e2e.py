"""
End-to-end tests: start the real bridge-host, then drive it with the fake phone.

Run from the repo root after building:
  dotnet build windows/Bridge.sln
  python -m pytest tools/fakephone -v

Set BRIDGE_HOST_DLL to point at a specific build of bridge-host.dll if auto-detection picks the wrong one.
"""
from __future__ import annotations

import asyncio
import glob
import json
import os
import re
import secrets
import ssl
import subprocess
import sys
import threading
import time
from pathlib import Path

import pytest

sys.path.insert(0, str(Path(__file__).parent))
import fakephone  # noqa: E402

REPO = Path(__file__).resolve().parents[2]


def find_host_dll() -> str:
    if os.environ.get("BRIDGE_HOST_DLL"):
        return os.environ["BRIDGE_HOST_DLL"]
    candidates = glob.glob(str(REPO / "windows/src/Bridge.Host/bin/*/net8.0*/bridge-host.dll"))
    if not candidates:
        pytest.skip("bridge-host.dll not built; run 'dotnet build windows/Bridge.sln' first")
    return max(candidates, key=os.path.getmtime)


class Host:
    def __init__(self, tmp: Path):
        self.data, self.save, self.pairing_file = tmp / "pc-data", tmp / "pc-save", tmp / "pairing.json"
        self.lines: list[str] = []
        self.proc = subprocess.Popen(
            ["dotnet", find_host_dll(), "--data", str(self.data), "--save", str(self.save), "--port", "0",
             "--loopback", "--no-mdns", "--pair", "--auto-confirm", "--auto-accept",
             "--pairing-file", str(self.pairing_file)],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, bufsize=1)
        threading.Thread(target=self._pump, daemon=True).start()

    def _pump(self) -> None:
        for line in self.proc.stdout:
            self.lines.append(line.rstrip())

    def wait_output(self, pattern: str, timeout: float = 15) -> re.Match:
        deadline = time.time() + timeout
        while time.time() < deadline:
            for line in list(self.lines):
                match = re.search(pattern, line)
                if match:
                    return match
            time.sleep(0.05)
        raise AssertionError(f"Host never printed /{pattern}/. Output:\n" + "\n".join(self.lines))

    def command(self, text: str) -> None:
        self.proc.stdin.write(text + "\n")
        self.proc.stdin.flush()

    def qr(self) -> dict:
        deadline = time.time() + 30
        while time.time() < deadline:
            if self.pairing_file.exists() and self.pairing_file.stat().st_size > 0:
                return json.loads(self.pairing_file.read_text())
            time.sleep(0.1)
        raise AssertionError("pairing.json never appeared:\n" + "\n".join(self.lines))

    def stop(self) -> None:
        if self.proc.poll() is None:
            try:
                self.command("quit")
                self.proc.wait(timeout=10)
            except (OSError, subprocess.TimeoutExpired):
                self.proc.kill()


@pytest.fixture()
def host(tmp_path):
    h = Host(tmp_path)
    yield h
    h.stop()


@pytest.fixture()
def phone(tmp_path):
    return fakephone.PhoneState.load(tmp_path / "phone", "Test iPhone")


def paired(host: Host, phone: fakephone.PhoneState) -> dict:
    qr = host.qr()
    fakephone.pair(phone, qr)
    return qr


def run(coro):
    return asyncio.run(coro)


# --------------------------------------------------------------------------- pairing

def test_pairing_codes_match_and_qr_is_single_use(host, phone, tmp_path):
    qr = paired(host, phone)
    code = host.wait_output(r"Code on both screens: (\d{6})").group(1)
    assert code == fakephone.confirmation_code(phone.fingerprint, qr["fp"])
    host.wait_output("Paired with Test iPhone")

    intruder = fakephone.PhoneState.load(tmp_path / "intruder", "Intruder")
    with pytest.raises(RuntimeError, match="410"):
        fakephone.pair(intruder, qr)


def test_wrong_secret_is_rejected(host, phone):
    qr = dict(host.qr())
    qr["secret"] = fakephone.b64url(secrets.token_bytes(16))
    with pytest.raises(RuntimeError, match="403"):
        fakephone.pair(phone, qr)


def test_pinning_rejects_a_different_server_key(host, phone):
    qr = dict(host.qr())
    qr["fp"] = "0" * 64
    with pytest.raises(RuntimeError, match="Could not reach"):
        fakephone.pair(phone, qr)


def test_unpaired_device_cannot_open_control_channel(host, phone):
    qr = host.qr()
    phone.pc = {"deviceId": qr["id"], "name": qr["name"], "fp": qr["fp"], "addrs": qr["addrs"], "port": qr["port"]}

    async def go():
        async with fakephone.Session(phone):
            pass

    with pytest.raises(Exception, match="401"):
        run(go())


# --------------------------------------------------------------------------- phone to PC

def test_phone_to_pc_clipboard_url_and_files(host, phone, tmp_path):
    paired(host, phone)
    small_png = b"\x89PNG\r\n\x1a\n" + secrets.token_bytes(1000)
    large_png = b"\x89PNG\r\n\x1a\n" + secrets.token_bytes(400 * 1024)
    doc = tmp_path / "report final.pdf"
    doc.write_bytes(secrets.token_bytes(3 * 1024 * 1024 + 17))  # crosses the 1 MB upload chunk size
    empty = tmp_path / "empty.txt"
    empty.write_bytes(b"")

    async def go():
        async with fakephone.Session(phone, log=lambda _: None) as s:
            await s.send_clip_text("hello from the phone")
            await s.send_clip_text("https://example.com/page")
            await s.send_clip_image(small_png)
            await s.send_clip_image(large_png)
            await s.send_url("https://example.org/article")
            done = await s.send_files([doc, empty])
            assert all(r["ok"] for r in done["body"]["results"]), done

    run(go())
    host.wait_output("copied text: hello from the phone")
    host.wait_output(r"copied url: https://example.com/page")
    host.wait_output("sent a link: https://example.org/article")

    saved_images = sorted(host.save.glob("clipboard-*.png"))
    assert sorted(p.read_bytes() for p in saved_images) == sorted([small_png, large_png])
    assert (host.save / "report final.pdf").read_bytes() == doc.read_bytes()
    assert (host.save / "empty.txt").read_bytes() == b""


def test_bad_clip_checksum_gets_an_error_not_an_ack(host, phone):
    paired(host, phone)

    async def go():
        async with fakephone.Session(phone, log=lambda _: None) as s:
            err = s.wait_for(lambda e: e["type"] == "error")
            await s.send("clip.push", {"kind": "text", "sha256": "00" * 32, "text": "tampered"})
            reply = await err
            assert reply["body"]["code"] == "bad_message"

    run(go())


# --------------------------------------------------------------------------- PC to phone

def test_pc_to_phone_clipboard_image_and_files(host, phone, tmp_path):
    paired(host, phone)
    big = tmp_path / "photo.png"
    big.write_bytes(b"\x89PNG\r\n\x1a\n" + secrets.token_bytes(500 * 1024))
    doc = tmp_path / "notes.txt"
    doc.write_text("meeting notes\n" * 1000)

    async def go():
        async with fakephone.Session(phone, log=lambda _: None) as s:
            host.wait_output("Test iPhone connected")
            text = s.wait_for(lambda e: e["type"] == "clip.push" and e["body"].get("text") == "hello from the pc")
            host.command("clip hello from the pc")
            await text

            image = s.wait_for(lambda e: e["type"] == "clip.push" and e["body"]["kind"] == "image")
            host.command(f"image {big}")
            await image

            done_on_pc = asyncio.get_running_loop().run_in_executor(None, host.wait_output, "finished offer .*notes.txt ok")
            host.command(f"send {doc}")
            await done_on_pc
            assert any(p.name == "notes.txt" and p.read_text() == doc.read_text() for p in s.received_files)

            # Large image arrived via blob and matched its checksum before the ack.
            await asyncio.sleep(0.3)
            assert any(c["kind"] == "image" and c.get("blobRef") for c in s.received_clips)

    run(go())


def test_clipboard_waits_for_an_offline_phone(host, phone):
    paired(host, phone)
    host.command("clip sent while you were away")
    host.wait_output("Sent to clipboard")

    async def go():
        async with fakephone.Session(phone, log=lambda _: None) as s:
            msg = await s.wait_for(lambda e: e["type"] == "clip.push")
            assert msg["body"]["text"] == "sent while you were away"

    run(go())
    host.command("devices")
    host.wait_output(r"pending: 0")
