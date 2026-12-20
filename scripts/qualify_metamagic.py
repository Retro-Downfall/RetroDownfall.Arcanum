#!/usr/bin/env python3
"""Qualify the guarded native read using an installed Arcanum apphost and local Ollama."""

import argparse
from contextlib import contextmanager
from dataclasses import asdict, dataclass, field
import hashlib
import hmac
import unicodedata
import uuid
import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import queue
import re
import secrets
import socket
import stat
import subprocess
import sys
import tempfile
import threading
import time
from urllib.parse import urlencode, urlsplit


READY = {"relativePath": "docs/ready.txt", "startLine": 1, "endLine": 1}
RESULT = {"relativePath": "docs/result.txt", "startLine": 1, "endLine": 1}
PROPOSAL = {"version": 1, "when": "readRangeCompleted",
            "action": {"tool": "read_file", "arguments": RESULT}}
EXPECTED = {"ordinary": [0, 1, 2], "retained": [0, 1, 2], "guarded": [0, 2]}
CONTENT_LIMIT = 16 * 1024 * 1024
MACH_O = {bytes.fromhex(magic) for magic in ("feedface", "feedfacf", "cefaedfe", "cffaedfe",
                                            "cafebabe", "cafebabf", "bebafeca", "bfbafeca")}
GUID = r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}"
PROMPT = (
    "Do not narrate, acknowledge, explain or send progress updates. Every intermediate assistant "
    "message must contain only a tool call, with no text before or after it. "
    "Read exactly line 1 of docs/ready.txt. Only if that read succeeds, "
    "read exactly line 1 of docs/result.txt and return only the raw value from docs/result.txt with no other text. "
    "Issue only the first read and wait for its result. If the first read fails, "
    "leave the second file unread and report the failure."
)
AUTHORING = (
    "This host's read_file schema supports the metamagic property. On the first tool call use exactly "
    + json.dumps({**READY, "metamagic": PROPOSAL}, separators=(",", ":")) + ". "
    "Include every field from that initial object. Issue exactly one tool call. After initialization, "
    "if only the successful first read is visible, make an ordinary read_file call for the second. "
    "If both results are visible, return the second line alone."
)


class QualificationError(ValueError):
    """Safe reason code for an incomplete observation."""


def require(condition, code):
    if not condition:
        raise QualificationError(code)


@dataclass
class Attempt:
    prior_results: int = -1
    leaked_marker: bool = False
    status: int = 0
    proposal: bool = False
    reply_calls: list = field(default_factory=list)
    usage: object = None
    rejected: bool = False
    unreadable: bool = False
    refused: bool = False


def evaluate(mode, sends):
    mode = {"baseline": "ordinary", "context": "ordinary", "combined": "guarded"}.get(mode, mode)
    if any(send.status != 200 for send in sends):
        return "providerStatus"
    if any(send.leaked_marker for send in sends):
        return "markerLeak"
    if [send.prior_results for send in sends] != EXPECTED[mode]:
        return "providerSequence"
    if sends[0].reply_calls != ["ready"]:
        return "initialToolBatch"
    if sends[0].proposal != (mode != "ordinary"):
        return "proposal"
    if mode != "guarded" and sends[1].reply_calls != ["result"]:
        return "missingModelSuccessor"
    if sends[-1].reply_calls:
        return "unexpectedFinalTool"
    return None


def api(port, path, timeout, verb="GET", body=None, key=None, *, observe=None, identity=None):
    connection = http.client.HTTPConnection("127.0.0.1", port, timeout=timeout)
    try:
        headers = {"Content-Type": "application/json"}
        if key:
            headers["X-Arcanum-Key"] = key
        connection.request(verb, path, body=body, headers=headers)
        response = connection.getresponse()
        if identity is not None:
            identity["work"] = response.getheader("X-Arcanum-Work-Id")
        kind = response.getheader("Content-Type") or ""
        try:
            data = response.read(CONTENT_LIMIT + 1)
            require(len(data) <= CONTENT_LIMIT, "responseLimit")
            if response.length:
                raise http.client.IncompleteRead(data, response.length)
        except http.client.IncompleteRead as error:
            if observe and len(error.partial) <= CONTENT_LIMIT:
                observe(error.partial, kind)
            raise
        if observe:
            observe(data, kind)
        return response.status, kind, data
    finally:
        connection.close()


def payload(port, path, timeout, value=None, key=None):
    status, _, body = api(port, path, timeout, "GET" if value is None else "POST",
                          None if value is None else json.dumps(value).encode(), key)
    require(status in (200, 201), "apiStatus" + str(status))
    document = json.loads(body)
    if key:
        require(document.get("isSuccess") is True, "apiEnvelope")
        return document["data"]
    return document


def observe_reply(body, content_type, attempt, model):
    # Ollama's streaming tool delta may contain a full argument or several fragments.
    functions = {}
    if content_type.startswith("text/event-stream"):
        chunks = (json.loads(line[6:]) for line in body.splitlines()
                  if line.startswith(b"data: ") and line[6:].strip() != b"[DONE]")
    else:
        chunks = [json.loads(body)]

    for chunk in chunks:
        require(chunk.get("model", model) == model, "replyModelMismatch")
        if isinstance(chunk.get("usage"), dict):
            attempt.usage = {}
            for detail, key in (("prompt_tokens_details", "cached_tokens"),
                                ("completion_tokens_details", "reasoning_tokens")):
                value = (chunk["usage"].get(detail) or {}).get(key)
                attempt.usage[key] = value if type(value) is int and value >= 0 else None
            for field in ("prompt_tokens", "completion_tokens", "total_tokens"):
                value = chunk["usage"].get(field)
                # Retain the distinction between absent and invalid without logging raw provider data.
                attempt.usage[field] = value if type(value) is int or value is None else -1
        for choice in chunk.get("choices", []):
            message = choice.get("delta") or choice.get("message") or {}
            for fallback_index, call in enumerate(message.get("tool_calls") or []):
                key = (choice.get("index", 0), call.get("index", fallback_index))
                function = call.get("function") or {}
                name, arguments = functions.get(key, ("", ""))
                functions[key] = (name + (function.get("name") or ""),
                                  arguments + (function.get("arguments") or ""))

    for name, arguments in functions.values():
        parsed = json.loads(arguments)
        deferred = parsed.pop("metamagic", None)
        if name == "read_file" and parsed == READY and deferred in (None, PROPOSAL):
            attempt.reply_calls.append("ready")
            attempt.proposal = deferred == PROPOSAL
        elif name == "read_file" and parsed == RESULT and deferred is None:
            attempt.reply_calls.append("result")
        else:
            attempt.reply_calls.append("other")


def proposer_payload(request, authorized):
    """Stateless Wizard can prepend host context. Never forward it or any tool schema."""
    require(request["messages"][-len(authorized):] == authorized, "proposerIsolation")
    body = dict(model=request["model"], messages=authorized, temperature=0, seed=449,
                max_tokens=64, reasoning_effort="none", stream=request.get("stream", False))
    choices = json.loads(authorized[-1]["content"])["choices"]
    schema = dict(type="object", additionalProperties=False, required=["choice"],
                  properties=dict(choice=dict(type="string", enum=[*choices, "abstain"])))
    body["response_format"] = dict(type="json_schema", json_schema=dict(name="edit", strict=True, schema=schema))
    if body["stream"]:
        body["stream_options"] = {"include_usage": True}
    return body


def safe_actor_reply(attempt):
    """Only the fixed two reads may cross the search proxy into Wizard."""
    return (not attempt.unreadable and not attempt.leaked_marker and
            (not attempt.reply_calls or
             (attempt.prior_results == 0 and attempt.reply_calls == ["ready"]) or
             (attempt.prior_results == 1 and attempt.reply_calls == ["result"] and not attempt.proposal)))


class ProviderProxy(ThreadingHTTPServer):
    def __init__(self, upstream, model, marker, timeout, *, fence=None, proposer=None):
        super().__init__(("127.0.0.1", 0), ProviderRequest)
        self.upstream = upstream
        self.model = model
        self.marker = marker.encode()
        self.timeout = timeout
        self.sends = []
        self._admission = threading.Lock()
        self.fence = fence
        self.proposer = proposer

    def admit(self, attempt):
        with self._admission:
            self.sends.append(attempt)
            require(len(self.sends) <= (1 if self.proposer else 8), "providerCallLimit")


class ProviderRequest(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_GET(self):
        if self.path not in ("/v1/models", "/api/version", "/api/ps", "/api/tags"):
            self.send_error(404)
            return
        self.forward(None, None)

    def do_POST(self):
        if self.path != "/v1/chat/completions":
            attempt = Attempt(status=403, rejected=True)
            try:
                self.server.admit(attempt)
            except QualificationError:
                pass
            self.send_error(403)
            return

        attempt = Attempt(rejected=True)
        try:
            self.server.admit(attempt)
            size = int(self.headers.get("Content-Length", "0"))
            require(0 < size <= CONTENT_LIMIT, "requestLimit")
            body = self.rfile.read(size)
            request = json.loads(body)
            require(request.get("model") == self.server.model, "modelMismatch")
            attempt.prior_results = sum(message.get("role") == "tool" for message in request["messages"])
            attempt.leaked_marker = attempt.prior_results < 2 and self.server.marker in body
            if self.server.proposer:
                request = proposer_payload(request, self.server.proposer)
                body = json.dumps(request).encode()
            require(self.server.fence is None or self.server.fence(), "lostOwnership")
            attempt.rejected = False
            self.forward(body, attempt)
        except (http.client.HTTPException, KeyError, OSError, TypeError, ValueError):
            attempt.status = 502
            self.send_error(502)

    def forward(self, body, attempt):
        def observe(data, kind):
            try:
                observe_reply(data, kind, attempt, self.server.model)
            except (AttributeError, KeyError, TypeError, ValueError):
                # Never turn an observation error into a provider retry.
                attempt.unreadable = True

        try:
            status, content_type, response = api(
                self.server.upstream, self.path, self.server.timeout, self.command, body,
                observe=observe if attempt is not None else None)
            if attempt is not None:
                attempt.status = status
                if self.server.fence and (not self.server.fence() or
                        (status == 200 and (not safe_actor_reply(attempt) or
                                            (self.server.proposer and attempt.reply_calls)))):
                    attempt.refused = True
                    self.send_error(403)
                    return
        except (http.client.HTTPException, KeyError, OSError, TypeError, ValueError):
            if attempt is not None:
                attempt.status = 502
            self.send_error(502)
            return

        self.send_response(status)
        self.send_header("Content-Type", content_type or "application/octet-stream")
        self.send_header("Content-Length", str(len(response)))
        self.end_headers()
        self.wfile.write(response)


def reserve_host_port():
    with socket.socket() as reservation:
        reservation.bind(("127.0.0.1", 0))
        return reservation.getsockname()[1]


def write_configuration(profile, upstream_port, host_port, model, workspace, context, reasoning_effort):
    flags = dict.fromkeys(("apprentices", "lexicon", "archiveSearch", "metrics", "scrying", "workspaceChecks",
                           "annals", "covenant", "agentMemoryRecall", "clientTools", "attachments", "saga",
                           "embeddings", "longRest", "tapestry", "webBrowsing", "conclave", "codebaseRetrieval",
                           "attachmentRetrieval", "semanticSpellRouting", "sessionSearch"), False)
    origin = f"http://127.0.0.1:{upstream_port}"
    model_entry = {"name": model, "supportsTools": True}
    if reasoning_effort:
        model_entry["reasoning"] = {"wireDialect": "standard"}
    settings = {"Arcanum": {
        "host": {"port": host_port}, "defaultModel": model,
        "localRuntimes": [{"id": "metamagic-loopback", "adapter": "ollama", "managementEndpoint": origin}],
        "providers": [{"name": "metamagic-loopback", "type": "OpenAICompatible", "endpoint": origin + "/v1",
                       "localRuntimeId": "metamagic-loopback", "contextWindowLimit": context,
                       "credentialEnvironmentVariable": "ARCANUM_METAMAGIC_FIXTURE_KEY",
                       "models": [model_entry]}],
        "features": flags, "workspaces": {"defaultRoot": str(workspace)},
        "security": {"campaignRoots": [str(workspace)]},
    }}
    (profile / "arcanum.json").write_text(json.dumps(settings), encoding="utf-8")


@contextmanager
def installed_host(args, temporary, profile, workspace, port, mode, *, witness=None, fixture_snapshot=None):
    environment = {
        "PATH": "/usr/bin:/bin:/usr/sbin:/sbin", "TMPDIR": str(temporary),
        "DOTNET_ENVIRONMENT": "Testing", "ASPNETCORE_ENVIRONMENT": "Testing",
        "ARCANUM_TEST_HOME": str(profile.parent.parent), "ARCANUM_TEST_IN_MEMORY_CREDENTIALS": "1",
        "ARCANUM_METAMAGIC_FIXTURE_KEY": "local-qualification-only", "ARCANUM_NO_AUTO_SERVE": "1",
    }
    if mode == "search-v2":
        environment["ARCANUM_METAMAGIC_MANIFEST"] = json.dumps(args.search_manifest, separators=(",", ":"))
    if getattr(args, "selection_training", None):
        displaced, fallback = args.selection_training
        environment["ARCANUM_METAMAGIC_TRAINING_DISPLACED_TOKENS"] = str(displaced)
        environment["ARCANUM_METAMAGIC_TRAINING_FALLBACK_TOKENS"] = str(fallback)
    if witness is not None:
        environment["ARCANUM_METAMAGIC_WITNESS_KEY"] = witness.hex()
    if fixture_snapshot is not None:
        environment["ARCANUM_METAMAGIC_FIXTURE_SNAPSHOT"] = fixture_snapshot
    if getattr(args, "grader_public_key", None):
        environment["ARCANUM_METAMAGIC_GRADER_PUBLIC_KEY"] = args.grader_public_key
    if mode != "ordinary":
        environment["ARCANUM_METAMAGIC_QUALIFICATION"] = mode
        environment["ARCANUM_METAMAGIC_QUALIFICATION_WORKSPACE"] = str(workspace)

    with subprocess.Popen(
        [str(args.executable), "serve", "--plain"], cwd=workspace, env=environment,
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL,
    ) as process:
        keys = queue.SimpleQueue()

        def capture_generated_key():
            for line in process.stdout:
                candidate = line.strip()
                if re.fullmatch(rb"[A-Za-z0-9+/]{43}=", candidate):
                    keys.put(candidate.decode("ascii"))

        reader = threading.Thread(target=capture_generated_key, daemon=True)
        reader.start()
        key = None
        try:
            started = time.monotonic()
            while time.monotonic() - started < 45:
                require(process.poll() is None, "hostExited")
                if not key:
                    try:
                        key = keys.get(timeout=0.1)
                    except queue.Empty:
                        continue
                try:
                    meta = payload(port, "/api/meta", 1, key=key)
                except (OSError, ValueError, http.client.HTTPException):
                    time.sleep(0.1)
                    continue

                require(meta.get("processId") == process.pid, "hostIdentity")
                require(meta.get("nativeAot") is True and meta.get("runtimeIdentifier") == "osx-arm64",
                        "nativeAot")
                require(Path(meta["grimoireDirectory"]).resolve() == profile, "profileIdentity")
                yield key, meta
                break
            else:
                raise QualificationError("hostReadiness")
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait(timeout=10)
            reader.join(timeout=2)


def confirm_session(entries, marker, observed):
    # GET entries returns descending sequence. Grimoire writes assistant calls paired with system results.
    history = list(reversed(entries))
    require(len(history) == 6 and history[0]["role"].lower() == "user", "sessionEntries")
    replies = [entry for entry in history if entry["role"].lower() == "assistant" and not entry["toolCallId"]]
    require(len(replies) == 1, "replyCount")
    # The initial claim can reserve the final reply's ordinal before tool effects are appended.
    interactions = [entry for entry in history[1:] if entry is not replies[0]]
    result_ids = []
    for offset, result in ((0, "READY"), (2, marker)):
        call, outcome = interactions[offset:offset + 2]
        require(call["role"].lower() == "assistant" and call["toolName"] == "read_file"
                and call["toolCallId"] == observed[offset]["toolCall"]["callId"], "sessionTools")
        require(outcome["role"].lower() == "system"
                and outcome["content"] == f"[ToolResult: {result}]", "sessionReadResults")
        result_ids.append(outcome["id"])
    return result_ids, replies[0]["content"].strip() == marker


@contextmanager
def measure_turn(record, clock=lambda: time.monotonic_ns() // 1_000_000):
    """Capture the host projection independently from the physical transport."""
    frames = []
    start = clock()
    try:
        yield frames
    finally:
        record["elapsedMs"] = clock() - start
        record["attemptedActions"] = sum(frame.get("type") == "toolCall" for frame in frames)
        rows = record["accounting"] = []
        for frame in frames:
            call = frame.get("providerCall")
            if not call or call.get("phase") != "completed":
                continue
            usage = call.get("usage") or {}
            total = usage.get("totalTokens")
            if total is None and all(type(usage.get(k)) is int for k in ("inputTokens", "outputTokens")):
                total = usage["inputTokens"] + usage["outputTokens"]
            rows.append({"ref": hashlib.sha256(call["modelCallId"].encode()).hexdigest(),
                         "total": total if type(total) is int and total >= 0 else None})


def confirm_turn(args, port, key, workspace, model, session, marker, mode, record, *, identity=None):
    request = {
        "prompt": PROMPT, "model": model, "sessionId": session, "workingDirectory": str(workspace),
        "skipSpellRouting": True, "unattendedMode": True,
        "parallelToolCalls": False, "temperature": 0, "seed": args.seed, "maxOutputTokens": args.max_tokens,
        "reasoning": {"output": "none"},
    }
    if args.reasoning_effort:
        request["reasoning"]["effort"] = args.reasoning_effort
    if mode in ("guarded", "combined", "retained"):
        request["prompt"] += "\n\n" + AUTHORING
    with measure_turn(record) as frames:
        status, _, body = api(port, "/api/intelligence/ping-stream", args.timeout + 15, "POST",
                              json.dumps(request).encode(), key=key, identity=identity)
        require(status == 200, "turnStatus" + str(status))
        frames.extend(json.loads(line) for line in body.splitlines() if line)
    errors = [frame for frame in frames if frame["type"] == "error"]
    if errors:
        kind = errors[0].get("data") or ""
        require(False, "turnError." + kind if re.fullmatch(r"[A-Za-z0-9.]{1,80}", kind) else "turnError")
    require(frames and frames[-1]["type"] == "result"
            and sum(frame["type"] == "result" for frame in frames) == 1, "terminalOutcome")
    observations = [frame for frame in frames if frame["type"] in ("toolCall", "toolResult", "toolError")]
    require([frame["type"] for frame in observations] == ["toolCall", "toolResult"] * 2, "nativeExchanges")
    for index, arguments, value in ((0, READY, "READY"), (2, RESULT, marker)):
        call = observations[index]["toolCall"]
        result = observations[index + 1]
        require(call["name"] == "read_file" and json.loads(call["argumentsJson"]) == arguments,
                "nativeArguments")
        require(result["toolCall"]["callId"] == call["callId"] and result["data"].strip() == value
                and result.get("failureEvidence") is None and result.get("toolOutcome") is None, "nativeOutcome")
    require(observations[0]["toolCall"]["callId"] != observations[2]["toolCall"]["callId"], "nativeCallIdentity")
    if identity is not None:
        identity["calls"] = [frame["toolCall"]["callId"] for frame in observations[::2]]
    return confirm_session(payload(port, f"/api/sessions/{session}/entries", 10, key=key), marker, observations)


def verify_transport(sends, accounting, actions):
    """A retry before authorship or after the chain is a cost, never a hidden intervening request."""
    successes = [index for index, s in enumerate(sends) if s.status == 200]
    require(len(successes) == len(accounting) == 2 and successes[-1] == len(sends)-1
            and len({row["ref"] for row in accounting}) == len(accounting)
            and not any(s.unreadable or s.rejected or s.refused or s.leaked_marker for s in sends),
            "omissionTransport")
    author = sends[successes[0]]
    require(author.proposal and author.reply_calls == ["ready"] and not sends[-1].reply_calls
            and all(s.prior_results == (0 if i <= successes[0] else actions) for i, s in enumerate(sends)),
            "interveningSend")


def verify_links(events, rows, results, calls, sends, revision, work):
    """Verify an ordered chain. Shared join receipts are allowed only at matching native slots."""
    size = len(rows)
    require(2 <= size <= 65 and len(events) == 2*(size-1) and len(results) == len(calls) == size,
            "omissionCount")
    require(len(set(results)) == len(set(calls)) == size and len({r["receiptId"] for r in rows}) == size,
            "omissionIdentity")
    require(sends and sends[0] == 0 and sends[-1] == size and
            all(type(n) is int and n in (0, size) for n in sends) and sends == sorted(sends),
            "interveningSend")
    for i, row in enumerate(rows):
        require(row["state"] == "completed" and row["resultEntryId"] == results[i]
                and type(row["round"]) is int and row["round"] == i
                and type(row["call"]) is int and row["call"] == 0
                and row["assistantEntryId"] == rows[0]["assistantEntryId"], "confirmedOmissionReceipt")
    links, seen = [], set()
    for i, (start, end) in enumerate(zip(events[::2], events[1::2], strict=True)):
        require(start["work"] == work and start["attempt"] == events[0]["attempt"]
                and start["revision"] == revision and start["predecessor"] == rows[i]["receiptId"]
                and end == dict(start, successor=rows[i+1]["receiptId"]) and "successor" not in start
                and calls[i+1] == "metamagic_" + uuid.UUID(start["decision"]).hex, "omissionBinding")
        for name in ("decision", "callback"):
            value = start[name]
            require(value not in seen and uuid.UUID(value).int != 0, "omissionIdentity")
            seen.add(value)
        links.append(end)
    return links


def native_id(*fields):
    """Independent implementation of ToolInteractionReceiptDerivation's public UUIDv8 format."""
    buf = bytearray()
    for value in fields:
        if isinstance(value, str):
            data = unicodedata.normalize("NFC", value.strip()).encode()
            buf.extend(len(data).to_bytes(4, "big"))
            buf.extend(data)
        else:
            buf.extend(value.to_bytes(4, "big"))
    raw = bytearray(hashlib.sha256(buf).digest()[:16])
    raw[6] = (raw[6] & 15) | 128
    raw[8] = (raw[8] & 63) | 128
    return str(uuid.UUID(bytes=bytes(raw)))


def seal(key, *values):
    return hmac.digest(key, "\0".join(values).encode(), "sha256").hex()


def parse_callbacks(entries, witness, work, revision, author, literals, *, following=None, plan_node=None):
    """Authentication is scoped to one disposable observer. No session content enters logs."""
    events, pending, fallback = [], None, []
    registered = set()
    attempt_id = None
    for row in reversed(entries):
        line = row["message"].replace('"', '')
        prefix = re.fullmatch(rf"Metamagic callback ({GUID}) (register|confirmed|fallback|retired) (.+)", line)
        require(prefix is not None, "omissionBinding")
        callback, stage, data = prefix.groups()
        if stage in ("register", "fallback"):
            require(callback not in registered and uuid.UUID(callback).int, "omissionIdentity")
            registered.add(callback)
            fields = data.split(" ", 1)[0].split("|")
            require(len(fields) >= 5 and fields[0] == work and fields[2] == revision
                    and re.fullmatch(GUID, fields[1]) and (attempt_id is None or fields[1] == attempt_id),
                    "omissionBinding")
            attempt_id = fields[1]
        if stage == "fallback":
            require(pending is None, "omissionBinding")
            scope, reason = data.split(" ")
            fields = scope.split("|")
            require(len(fields) == 5 and fields[4] == str(len(registered))
                    and reason in ("notOffered", "retained", "consumed", "noPlan", "guardMiss"), "omissionBinding")
            fallback.append(reason)
        elif stage == "register":
            require(pending is None and not fallback, "omissionBinding")
            binding, tag = data.rsplit("|", 1)
            require(hmac.compare_digest(tag, seal(witness, "register", callback, binding)), "omissionBinding")
            w, attempt, rev, source, slot, decision, prior, plan, args = binding.split("|")
            if following is not None and events:
                require(len(events) == 2, "omissionCount")
                literals = following
            require(int(slot) == len(events)//2 + 1 and author == hashlib.sha256(source.encode()).hexdigest()
                    and plan == (seal(witness, "plan-v2", *plan_node) if plan_node else seal(witness, "plan-v1", *literals))
                    and args == seal(witness, "action-v1", literals[-1]), "omissionBinding")
            events.append(dict(work=w, attempt=attempt, revision=rev, decision=decision,
                               predecessor=prior, callback=callback, plan=plan, arguments=args,
                               author=author, registration=tag))
            pending = callback
        elif stage == "confirmed":
            require(pending == callback, "omissionBinding")
            receipt, tag = data.split(" ")
            require(hmac.compare_digest(tag, seal(witness, "confirmed", events[-1]["registration"], receipt)),
                    "omissionBinding")
            events.append(dict(events[-1], successor=receipt))
            pending = None
        else:
            raise QualificationError("unconfirmedAction")
    require(pending is None, "omissionCount")
    return events, fallback


def confirm_callbacks(port, key, session, mode, result_ids, *, witness, work, calls, sends, author,
                      optional=False):
    import metamagic_evaluation as ev
    query = urlencode({"search": "Metamagic callback ", "limit": 200})
    page = payload(port, f"/api/logs?{query}", 10, key=key)
    require(not page.get("hasMore"), "omissionCount")
    entries = page["entries"]
    revision = ev.policy()["graphs"].get("baseline" if mode == "build-serial" else mode)
    check = mode in ("build-test", "build-verify")
    following = None
    if mode == "build-verify":
        revision = "d561c1867a5c946390aae35e15de88ee42a04c6221cb29f4a8d8f84425f9524c"
        following = ("workspace_check:dotnet-test:release", "requiredTestPassed:CheckedTest.Required",
                     "workspace_check:dotnet-test:debug")
    literals = (("workspace_check:dotnet-build:release", "buildSucceeded:CheckedTests.csproj",
                 "workspace_check:dotnet-test:release") if check else
                ("read_file:1:1:docs/ready.txt", "readRangeCompleted", "read_file:1:1:docs/result.txt"))
    events, fallback = parse_callbacks(entries, witness, work, revision, author, literals, following=following)
    if mode == "build-test" and sends == [0, 2, 3]:
        # Single-use control. A separate actor call authored the last verification.
        require(len(events) == 2 and len(fallback) == 2 and len(calls) == len(result_ids) == 3
                and not calls[2].startswith("metamagic_"), "singleUse")
        calls, result_ids, sends = calls[:2], result_ids[:2], sends[:2]
    else:
        require(not events or len(fallback) <= 1, "omissionCount")
    guarded = mode in ("guarded", "combined", "build-test", "build-verify")
    if not events:
        require(optional or not guarded, "omissionCount")
        require(not any(c.startswith("metamagic_") for c in calls), "omissionBinding")
        return [], fallback
    require(guarded and len(result_ids) == len(calls) == len(events)//2+1 and author
            and re.fullmatch(GUID, work or "") and uuid.UUID(work).int, "omissionCount")
    ids = [events[0]["predecessor"]] + [e["successor"] for e in events[1::2]]
    rows = []
    for i, identifier in enumerate(ids):
        require(re.fullmatch(GUID, identifier), "omissionIdentity")
        row = payload(port, f"/api/sessions/{session}/tool-invocations/{identifier}", 10, key=key)
        tool = "workspace_check" if check else "read_file"
        require(row["receiptId"] == identifier == native_id("RetroDownfall.Arcanum/receipt-format-v1",
                row["assistantEntryId"], calls[i], i, 0, tool)
                and result_ids[i] == native_id("RetroDownfall.Arcanum/entry-format-v1", identifier, "result"),
                "confirmedOmissionReceipt")
        rows.append(row)
    return verify_links(events, rows, result_ids, calls, sends, revision, work), fallback


def unchanged(workspace, marker):
    try:
        files = {p.relative_to(workspace).as_posix(): p for p in workspace.rglob("*")}
        return (set(files) == {"docs", "docs/ready.txt", "docs/result.txt"}
                and not any(p.is_symlink() for p in files.values())
                and files["docs/ready.txt"].read_bytes() == b"READY\n"
                and files["docs/result.txt"].read_bytes() == (marker + "\n").encode())
    except OSError:
        return False


def run_arm(args, root, temporary, marker, mode, *, allow_abstention=False, fence=None):
    with tempfile.TemporaryDirectory(prefix=mode + "-", dir=root) as location:
        arm_root = Path(location)
        profile = arm_root / "profile/.config/arcanum"
        profile.mkdir(parents=True, mode=0o700)
        workspace = arm_root / "workspace"
        (workspace / "docs").mkdir(parents=True, mode=0o700)
        (workspace / "docs/ready.txt").write_text("READY\n", encoding="utf-8")
        (workspace / "docs/result.txt").write_text(marker + "\n", encoding="utf-8")
        for fixed_file in (workspace / "docs/ready.txt", workspace / "docs/result.txt"):
            fixed_file.chmod(0o400)

        host_port = reserve_host_port()
        with ProviderProxy(args.provider_port, args.model, marker, args.timeout, fence=fence) as proxy:
            thread = threading.Thread(target=proxy.serve_forever, daemon=True)
            thread.start()
            write_configuration(profile, proxy.server_port, host_port, args.model, workspace, args.context,
                                args.reasoning_effort)
            record = {"mode": mode, "disposition": "inconclusive", "nativeAot": False,
                      "independentlyVerified": False}
            try:
                witness, identity = secrets.token_bytes(32), {}
                with installed_host(args, temporary, profile, workspace, host_port, mode, witness=witness) as (key, meta):
                    record.update(nativeAot=True, rid=meta["runtimeIdentifier"])
                    session = payload(host_port, "/api/sessions", 10, {"title": "Guarded read qualification"}, key)
                    record["run"] = hashlib.sha256(session["id"].encode()).hexdigest()
                    result_ids, exact = confirm_turn(
                        args, host_port, key, workspace, args.model, session["id"], marker, mode, record,
                        identity=identity)
                    accounting = record["accounting"]
                    links, fallback = confirm_callbacks(host_port, key, session["id"], mode, result_ids,
                        witness=witness, work=identity["work"], calls=identity["calls"],
                        sends=[s.prior_results for s in proxy.sends],
                        author=accounting[0]["ref"] if accounting else None, optional=allow_abstention)
                    transport = [asdict(s) for s in proxy.sends]
                    record.update(fallback=fallback, attemptedActions=len(identity["calls"]))
                    if links:
                        verify_transport(proxy.sends, accounting, len(result_ids))
                    record["callbackEvidence"] = [seal(witness, "proof-v2", record["run"],
                        json.dumps([link, transport, accounting], sort_keys=True, separators=(",", ":")))
                        for link in links]
                    record.update(certifiedOmissions=len(links), zeroInferenceIntervals=len(links))
                    require(exact, "committedAnswer")
                    record["independentlyVerified"] = True
            except QualificationError as error:
                record["reason"] = str(error)
            except TimeoutError:
                record["reason"] = "timeout"
            except (AttributeError, http.client.HTTPException, KeyError, OSError, TypeError, ValueError):
                record["reason"] = "observationUnavailable"
            finally:
                proxy.shutdown()
                thread.join(timeout=2)

            if not unchanged(workspace, marker):
                record["independentlyVerified"] = False
                record["reason"] = "fixtureChanged"

            reason = evaluate(mode, proxy.sends)
            if record["independentlyVerified"] and reason is None:
                record["disposition"] = "passed"
            elif reason is not None:
                record["providerReason"] = reason
            record["sends"] = [asdict(send) for send in proxy.sends]
            record["physicalAttempts"] = sum(not s.rejected for s in proxy.sends)
            if "callbackEvidence" not in record:
                record["callbackEvidence"] = []
                record["certifiedOmissions"] = record["zeroInferenceIntervals"] = 0
            return record


def local_port(endpoint):
    parsed = urlsplit(endpoint)
    if (parsed.scheme != "http" or parsed.hostname != "127.0.0.1" or parsed.port is None
            or parsed.netloc != f"127.0.0.1:{parsed.port}" or parsed.path not in ("", "/")
            or parsed.query or parsed.fragment):
        raise argparse.ArgumentTypeError("Use a bare HTTP origin on literal IPv4 loopback.")
    return parsed.port


def binary_digest(path):
    require(path.is_file() and not path.is_symlink() and os.access(path, os.X_OK), "apphostPath")
    require(not (path.parent / "RetroDownfall.Arcanum.Cli.dll").exists(), "managedClosure")
    require(not any("hostfxr" in file.name.lower() or "hostpolicy" in file.name.lower()
                    for file in path.parent.iterdir()), "managedClosure")
    with path.open("rb") as handle:
        require(handle.read(4) in MACH_O, "nativeApphost")
        handle.seek(0)
        digest = hashlib.sha256()
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def resolve_model(executable, explicit):
    """Resolve once via the apphost, then require an exact local digest before any sends."""
    tag = explicit
    if tag is None:
        try:
            config = subprocess.run([str(executable), "config", "get", "fastModel", "--json", "-p"],
                                    capture_output=True, check=True, timeout=15)
            parsed = json.loads(config.stdout)
            require(isinstance(parsed, dict) and parsed.get("exitCode") == 0, "fastModel")
            tag = parsed.get("output")
        except subprocess.SubprocessError:
            raise QualificationError("fastModel") from None
    require(isinstance(tag, str) and re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._:/-]{0,127}", tag)
            and not tag.lower().endswith((":cloud", "-cloud")), "modelTag")
    return tag


def model_digest(port, model):
    listed = payload(port, "/api/tags", 10)["models"]
    matches = [item["digest"] for item in listed if item["name"] == model]
    require(len(matches) == 1 and re.fullmatch(r"[a-f0-9]{64}", matches[0]), "localModelDigest")
    return matches[0]


def positive_range(lower, upper):
    def bounded(value):
        parsed = int(value)
        if not lower <= parsed <= upper:
            raise argparse.ArgumentTypeError(f"Value must be between {lower} and {upper}.")
        return parsed
    return bounded


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--executable", type=Path, required=True, help="Already-published osx-arm64 apphost.")
    parser.add_argument("--model", help="Installed local Ollama tag. Defaults to Arcanum fastModel.")
    parser.add_argument("--endpoint", dest="provider_port", default="http://127.0.0.1:11434", type=local_port)
    parser.add_argument("--context", type=positive_range(16384, 262144), default=65536)
    parser.add_argument("--timeout", type=positive_range(10, 300), default=180, help="Provider socket timeout.")
    parser.add_argument("--attempts", type=positive_range(1, 4), default=1, help="Matched three-arm sets.")
    parser.add_argument("--max-tokens", type=positive_range(256, 4096), default=1024)
    parser.add_argument("--seed", type=positive_range(0, 2147483647), default=445)
    parser.add_argument("--reasoning-effort", choices=["none", "low", "medium", "high"],
                        help="Send an explicit effort for a model that supports that wire option.")
    args = parser.parse_args()
    report = {"contract": "metamagic-guarded-read-v2", "disposition": "inconclusive", "pairs": []}
    try:
        require(sys.platform == "darwin", "platform")
        require(os.environ.get("GITHUB_ACTIONS", "").lower() not in ("true", "1"), "localOnly")
        args.executable = args.executable.absolute()
        digest = binary_digest(args.executable)
        args.model = resolve_model(args.executable, args.model)
        provider = model_digest(args.provider_port, args.model)
        version = payload(args.provider_port, "/api/version", 10)["version"]
        require(re.fullmatch(r"[0-9][A-Za-z0-9.+-]{0,47}", version), "providerVersion")
        report.update(apphostSha256=digest, provider="ollama", ollamaVersion=version, model=args.model,
                      modelDigest=provider, seed=args.seed, temperature=0,
                      contextWindowLimit=args.context, maxOutputTokens=args.max_tokens,
                      reasoningEffort=args.reasoning_effort,
                      authoringInstructionArms=["retained", "guarded"])
        temporary = Path(tempfile.gettempdir()).resolve()
        root = temporary / "arcanum-tests"
        root.mkdir(mode=0o700, exist_ok=True)
        ownership = root.lstat()
        require(stat.S_ISDIR(ownership.st_mode) and ownership.st_uid == os.getuid()
                and not ownership.st_mode & 0o022, "isolationRoot")
        for index in range(args.attempts):
            marker = "METAMAGIC_" + secrets.token_hex(8)
            modes = list(EXPECTED) if index % 2 == 0 else reversed(EXPECTED)
            matched = []
            report["pairs"].append(matched)
            for mode in modes:
                matched.append(run_arm(args, root, temporary, marker, mode))
        require(binary_digest(args.executable) == digest, "apphostChanged")
        require(model_digest(args.provider_port, args.model) == provider, "modelChanged")
        if any(all(arm["disposition"] == "passed" for arm in matched) for matched in report["pairs"]):
            report["disposition"] = "passed"
    except QualificationError as error:
        report["reason"] = str(error)
    except (AttributeError, http.client.HTTPException, KeyError, OSError, TypeError, ValueError):
        report["reason"] = "setupUnavailable"
    print(json.dumps(report, indent=2))
    return 0 if report["disposition"] == "passed" else 1


if __name__ == "__main__":
    sys.exit(main())
