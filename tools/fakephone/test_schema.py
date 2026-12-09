"""Every frame seen in a real session, in both directions, must match protocol/schemas/v1.schema.json."""
from __future__ import annotations

import asyncio
import json
import secrets
from pathlib import Path

from jsonschema import Draft202012Validator

import fakephone
from test_e2e import REPO, host, paired, phone  # noqa: F401  (pytest fixtures)

SCHEMA = json.loads((REPO / "protocol/schemas/v1.schema.json").read_text())
VALIDATOR = Draft202012Validator(SCHEMA)


def assert_valid(frame: dict) -> None:
    errors = sorted(VALIDATOR.iter_errors(frame), key=lambda e: e.path)
    assert not errors, f"{frame['type']}: " + "; ".join(e.message for e in errors)


def test_schema_is_valid():
    Draft202012Validator.check_schema(SCHEMA)


def test_all_frames_in_a_session_match_the_schema(host, phone, tmp_path):  # noqa: F811
    paired(host, phone)
    doc = tmp_path / "a.txt"
    doc.write_text("abc")
    pc_file = tmp_path / "b.txt"
    pc_file.write_text("from pc")
    sent: list[dict] = []
    received: list[dict] = []

    async def go():
        async with fakephone.Session(phone, log=lambda _: None) as s:
            original_send = s.ws.send

            async def capture(raw):
                sent.append(json.loads(raw))
                await original_send(raw)

            s.ws.send = capture
            await s.send_clip_text("schema check")
            await s.send_clip_image(b"\x89PNG" + secrets.token_bytes(300 * 1024))
            await s.send_url("https://example.com")
            await s.send_files([doc])
            got = s.wait_for(lambda e: e["type"] == "file.done" or (e["type"] == "clip.push"), timeout=15)
            host.command("clip from pc")
            await got
            offer = s.wait_for(lambda e: e["type"] == "file.offer")
            host.command(f"send {pc_file}")
            await offer
            await asyncio.sleep(1)
            while not s.events.empty():
                received.append(s.events.get_nowait())

    asyncio.run(go())
    assert sent and received
    for frame in sent + received:
        assert_valid(frame)
    types = {f["type"] for f in sent + received}
    assert {"clip.push", "clip.ack", "file.offer", "file.accept", "file.done", "url.open"} <= types
