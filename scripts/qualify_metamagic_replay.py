"""Check exact keyed NDJSON replay through a disposable native host and scripted upstream."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import hashlib
import http.client
import json
from pathlib import Path
import secrets
import socket
import struct
import sys
import tempfile
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import uuid

import qualify_metamagic as fixture

MODEL = "fixture:local"
TIMEOUT = 25
STREAM = "/api/intelligence/ping-stream"


class ScriptedProvider(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        messages = request["messages"]
        result_count = sum(message["role"] == "tool" for message in messages)
        state = self.server.scenario
        state.sends.append(result_count)
        delta = {"role": "assistant"}
        if result_count == 0:
            read_schema = next(
                tool["function"]["parameters"]["properties"] for tool in request["tools"]
                if tool["function"]["name"] == "read_file"
            )
            assert "metamagic" in read_schema, "Guarded schema absent"
            assert state.marker not in str(messages), "Answer escaped the file"
            delta["tool_calls"] = [{
                "index": 0,
                "id": "fixture_read_ready",
                "type": "function",
                "function": {"name": "read_file", "arguments": json.dumps(
                    dict(fixture.READY, metamagic=fixture.PROPOSAL)
                )},
            }]
            finish = "tool_calls"
        else:
            state.gate_entered.set()
            assert state.release_gate.wait(TIMEOUT), "Final response gate timed out"
            assert result_count == 2 and state.marker in str(messages), "Unexpected native results"
            delta["content"] = state.marker
            finish = "stop"

        def chunk(payload, reason):
            data = {
                "id": "metamagic-replay-fixture", "created": 1, "object": "chat.completion.chunk",
                "model": MODEL, "choices": [{"index": 0, "delta": payload, "finish_reason": reason}],
            }
            return "data: " + json.dumps(data) + "\n\n"

        body = (chunk(delta, None) + chunk({}, finish) + "data: [DONE]\n\n").encode()
        assert request.get("stream") is True, "Fixture requires a streaming provider request"
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


class Scenario:
    def __init__(self, port, key, workspace, witness):
        self.port = port
        self.key = key
        self.witness = witness
        self.work = None
        self.marker = (workspace / "docs/result.txt").read_text().strip()
        self.sends = []
        self.gate_entered = threading.Event()
        self.release_gate = threading.Event()
        self.session = fixture.payload(port, "/api/sessions", TIMEOUT, {"title": "keyed replay"}, key)["id"]
        self.idempotency_key = str(uuid.uuid4())
        self.body = json.dumps({
            "prompt": fixture.PROMPT + "\n\n" + fixture.AUTHORING, "model": MODEL,
            "sessionId": self.session, "workingDirectory": str(workspace),
            "skipSpellRouting": True, "unattendedMode": True, "parallelToolCalls": False,
            "temperature": 0, "seed": 3, "maxOutputTokens": 128, "reasoning": {"output": "none"},
        }).encode()

    def start(self, submitted=None):
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=TIMEOUT)
        connection.request("POST", STREAM, self.body, {
            "X-Arcanum-Key": self.key, "Idempotency-Key": self.idempotency_key,
            "Content-Type": "application/json",
        })
        if submitted:
            submitted.set()
        try:
            response = connection.getresponse()
            if self.work is None:
                self.work = response.getheader("X-Arcanum-Work-Id")
                assert self.work, "Original stream lacked a Work identity"
            return connection, response
        except Exception:
            connection.close()
            raise

    def read(self, submitted=None):
        connection, response = self.start(submitted)
        try:
            return response.status, response.read()
        finally:
            response.close()
            connection.close()

    def entries(self):
        return fixture.payload(
            self.port, f"/api/sessions/{self.session}/entries", TIMEOUT, key=self.key
        )

    def receipts(self, frames):
        author = next(frame["providerCall"]["modelCallId"] for frame in frames
                      if frame.get("providerCall", {}).get("phase") == "completed")
        calls = [frame["toolCall"]["callId"] for frame in frames if frame["type"] == "toolCall"]
        assert len(calls) == 2, calls
        history = self.entries()
        results = [
            next(entry["id"] for entry in history if entry["role"].lower() == "system"
                 and entry["content"] == f"[ToolResult: {value}]")
            for value in ("READY", self.marker)
        ]
        links, _ = fixture.confirm_callbacks(
            self.port, self.key, self.session, "guarded", results,
            witness=self.witness, work=self.work, calls=calls, sends=self.sends,
            author=hashlib.sha256(author.encode()).hexdigest(),
        )
        assert len(links) == 1, "Expected one independently verified native continuation"
        return [
            fixture.payload(self.port, f"/api/sessions/{self.session}/tool-invocations/{links[0][name]}",
                            TIMEOUT, key=self.key)
            for name in ("predecessor", "successor")
        ]


def verify_replay(*, sends, first, body, replay, before, after):
    assert sends == [0, 2], f"Provider sends changed: {sends}"
    assert len(before) == len(set(before)) == 2, f"Expected two distinct native receipts: {before}"
    assert after == before, f"Replay changed native receipts: {before} -> {after}"
    assert first and body.startswith(first), "Replay did not preserve the delivered prefix"
    assert replay == body, "Committed replay changed the exact stream bytes"


def test_verifier():
    valid = dict(sends=[0, 2], first=b"prefix", body=b"prefix-answer", replay=b"prefix-answer",
                 before=["a", "b"], after=["a", "b"])
    for field, bad in (("sends", [0, 2, 0, 2]), ("before", ["a"]), ("before", ["a", "a"]),
                       ("after", ["a", "b", "c"]), ("first", b"wrong"), ("replay", b"wrong")):
        try:
            verify_replay(**dict(valid, **{field: bad}))
        except AssertionError:
            continue
        raise AssertionError(f"Verifier accepted changed {field}")
    verify_replay(**valid)


def receipt_ids(receipts):
    assert all(receipt["state"] == "completed" for receipt in receipts), receipts
    return [receipt["receiptId"] for receipt in receipts]


def parse_frames(body):
    return [json.loads(line) for line in body.splitlines() if line.strip()]


def read_prefix(scenario):
    connection, response = scenario.start()
    try:
        assert response.status == 200, response.status
        assert response.getheader("Content-Type").startswith("application/x-ndjson")
        prefix = b""
        results = []
        while len(results) < 2:
            line = response.readline()
            assert line, "Stream closed before both native invocations"
            prefix += line
            if not line.strip():
                continue
            frame = json.loads(line)
            assert frame["type"] not in ("result", "error"), frame["type"]
            if frame["type"] == "toolResult":
                results.append(frame["data"].strip())
        assert results == ["READY", scenario.marker], "Disconnected before exact native results"
        assert scenario.gate_entered.wait(TIMEOUT), "Provider did not reach the final-send gate"
        receipts = scenario.receipts(parse_frames(prefix))
        before = scenario.entries()
        assert all(receipt["resultEntryId"] in {entry["id"] for entry in before} for receipt in receipts)
        assert all(entry.get("content", "").strip() != scenario.marker for entry in before
                   if entry["role"].lower() == "assistant" and not entry.get("toolCallId")), (
                       "Assistant answer committed before provider released it"
                   )
        assert connection.sock is not None, "HTTP library does not own the active transport"
        connection.sock.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER, struct.pack("ii", 1, 0))
        return prefix, receipts
    finally:
        response.close()
        connection.close()


def verify_completed(scenario, first, body, receipts_before, entries_before=None):
    frames = parse_frames(body)
    assert frames[-1]["type"] == "result", [(f["type"], f.get("data")) for f in frames[-2:]]
    assert sum(frame["type"] == "result" for frame in frames) == 1
    assert all(frame["type"] not in ("error", "toolError") for frame in frames)
    ward_event_types = [frame["type"] for frame in frames if frame["type"] in ("warded", "wardResolved")]
    assert ward_event_types == ["warded", "wardResolved"] * 2, ward_event_types
    observations = [frame for frame in frames if frame["type"] in ("toolCall", "toolResult")]
    assert [frame["type"] for frame in observations] == ["toolCall", "toolResult"] * 2
    entries = scenario.entries()
    if entries_before is not None:
        assert entries == entries_before, "Completed retry changed durable transcript"
    result_ids, exact_answer = fixture.confirm_session(entries, scenario.marker, observations)
    assert exact_answer, "Wrong durable final answer"
    receipts = scenario.receipts(frames)
    assert [receipt["resultEntryId"] for receipt in receipts] == result_ids
    assert receipts == receipts_before, "Invocation evidence changed"
    status, again = scenario.read()
    assert status == 200, status
    assert scenario.entries() == entries, "Committed retry appended transcript entries"
    verify_replay(sends=scenario.sends, first=first, body=body, replay=again,
                  before=receipt_ids(receipts_before), after=receipt_ids(scenario.receipts(frames)))
    return len(entries), len(frames), len(ward_event_types)


def replay_while_pending(scenario, prefix, receipts):
    submitted = threading.Event()
    with ThreadPoolExecutor(max_workers=1) as executor:
        pending = executor.submit(scenario.read, submitted)
        try:
            assert submitted.wait(TIMEOUT), "Retry never reached its socket"
            assert scenario.receipts(parse_frames(prefix)) == receipts, "Pending retry changed durable invocation evidence"
            assert scenario.sends == [0, 2], f"Pending retry dispatched provider: {scenario.sends}"
            assert not pending.done(), "Keyed retry settled before the original provider reply"
        finally:
            scenario.release_gate.set()
        status, body = pending.result(timeout=TIMEOUT)
        assert status == 200, status
        return body


def run(executable):
    test_verifier()
    with tempfile.TemporaryDirectory(prefix="metamagic-keyed-") as tmp, ThreadingHTTPServer(
        ("127.0.0.1", 0), ScriptedProvider
    ) as upstream:
        root = Path(tmp).resolve()
        threading.Thread(target=upstream.serve_forever, daemon=True).start()
        try:
            for arm in ("lost-stream", "committed-stream"):
                base = root / "arcanum-tests" / arm
                profile = base / "profile/.config/arcanum"
                profile.mkdir(parents=True, mode=0o700)
                workspace = base / "workspace"
                (workspace / "docs").mkdir(parents=True)
                for name, value in (("ready", "READY"), ("result", uuid.uuid4().hex)):
                    file = workspace / f"docs/{name}.txt"
                    file.write_text(value + "\n")
                    file.chmod(0o400)
                port = fixture.reserve_host_port()
                fixture.write_configuration(profile, upstream.server_port, port, MODEL, workspace, 65536, None)
                args = argparse.Namespace(executable=executable)
                witness = secrets.token_bytes(32)
                with fixture.installed_host(args, root, profile, workspace, port, "guarded",
                                            witness=witness) as (key, meta):
                    scenario = upstream.scenario = Scenario(port, key, workspace, witness)
                    try:
                        if arm == "lost-stream":
                            first, receipts = read_prefix(scenario)
                            print(f"{arm}: TCP reset after both native results and before final provider bytes", flush=True)
                            body = replay_while_pending(scenario, first, receipts)
                            print(f"{arm}: in-flight retry waited and replayed HTTP 200", flush=True)
                            entries, frames, ward_count = verify_completed(scenario, first, body, receipts)
                        else:
                            scenario.release_gate.set()
                            status, body = scenario.read()
                            assert status == 200, status
                            entries, frames, ward_count = verify_completed(
                                scenario, body, body, scenario.receipts(parse_frames(body)), scenario.entries()
                            )
                        assert fixture.unchanged(workspace, scenario.marker), "Qualification files changed"
                        print(f"PASS {arm}: sends={scenario.sends} native receipts=2 Ward events={ward_count} "
                              f"transcript entries={entries} identical replay frames={frames} nativeAot={meta['nativeAot']}",
                              flush=True)
                    finally:
                        scenario.release_gate.set()
        finally:
            upstream.shutdown()


if __name__ == "__main__":
    if not __debug__:
        sys.exit("Replay verification requires Python assertions.")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path, nargs="?")
    parser.add_argument("--self-test", action="store_true")
    args = parser.parse_args()
    if args.self_test:
        test_verifier()
        print("PASS replay verifier positive and six negative cases")
    elif args.executable is None:
        parser.error("specify executable or --self-test")
    else:
        binary = args.executable.resolve(strict=True)
        original = fixture.binary_digest(binary)
        run(binary)
        fixture.require(fixture.binary_digest(binary) == original, "apphostChanged")
