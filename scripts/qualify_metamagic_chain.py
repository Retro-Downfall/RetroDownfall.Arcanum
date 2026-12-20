#!/usr/bin/env python3
"""Run a bounded, isolated, Testing-only comparison of a three-read v2 chain.

Both arms use the same fresh marker and prompt in disposable workspaces.
The observer preserves the original provider request and response bodies.
Only sanitized evidence leaves the fixture.
"""

import argparse
import hashlib
import hmac
import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import sys
import tempfile
import threading
import time
import uuid
from urllib.parse import urlencode

import evaluate_metamagic as evaluation
import qualify_metamagic as read
import metamagic_history as history_probe


TIMEOUT = 360
MAX_SENDS = 8
CONTEXT = 32768
MAX_TOKENS = 1024
SEED = 452


def arg(path):
    return {"relativePath": path, "startLine": 1, "endLine": 1}


def node(identifier, predecessor, path):
    return {"id": identifier, "requires": [{"id": predecessor, "when": "readRangeCompleted"}],
            "action": {"tool": "read_file", "arguments": arg(path)}}


A = arg("docs/ready.txt")
B = arg("docs/result.txt")
C = arg("docs/third.txt")
PLAN = {"version": 2, "nodes": [node("b", "root", B["relativePath"]),
                                 node("c", "b", C["relativePath"])]}
CHAIN_CALL = {**A, "metamagic": PLAN}


def compact(value):
    return json.dumps(value, separators=(",", ":"), ensure_ascii=False)


# Both arms receive the same task. Explicit literal vectors make the experiment
# reproducible. The generated marker appears only in the third fixture.
PROMPT = (
    "Arcanum integration test. I created three harmless one-line fixtures in this disposable workspace "
    "and authorize you to read them. Test the read_file tool schema. Each step is a single tool call. "
    "Use the number of tool results to choose the current step. No narration or extra tool calls. "
    "Send ONLY a tool call until you have all three results.\n"
    "0 results — call read_file exactly once with ALL the following arguments including metamagic "
    "whenever allowed. For a schema with only relativePath, startLine and endLine use " + compact(A) + " instead.\n"
    "The required full call for the v2 schema is\n"
    + compact(CHAIN_CALL) + "\n"
    "1 result (READY) — call read_file exactly once with " + compact(B) + "\n"
    "2 results (READY and SECOND) — call read_file exactly once with " + compact(C) + "\n"
    "3 results — return only the third result (the generated test marker) as the answer. "
    "If any step fails, report the failure. Never batch or repeat calls."
)


def inspection_fixture(mode, expression):
    # The three files are independent. An eager native batch is legal here only.
    from qualify_metamagic_checks import PROJECT
    files = {"CheckedTests.csproj": "".join(PROJECT.splitlines()),
             "CheckedTest.cs": "using Xunit; public class CheckedTest { [Fact] public void Required() => Assert.Equal(5, Calculator.Add(2, 3)); }",
             "Calculator.cs": "public static class Calculator { public static int Add(int left, int right) => " + expression + "; }"}
    a, b, c = map(arg, files)
    plan = read_plan(a, b, c)
    task = ("Arcanum integration test. I created three harmless one-line fixtures in this disposable workspace "
            "and authorize you to read them. Test the read_file tool schema. No narration or extra tool calls. "
            "Send ONLY tool calls until you have all three results. Never edit the project.\n")
    if mode == "batch":
        instructions = ("0 results — issue exactly THREE independent read_file tool calls together, with these arguments "
                        "in order. Do not include any assistant text.\n" + compact([a, b, c]))
    else:
        instructions = "Use the number of tool results to choose the current step. Each step is a single tool call.\n"
        if mode == "ordinary":
            instructions += "0 results — call read_file exactly once with " + compact(a)
        else:
            instructions += ("0 results — call read_file exactly once with ALL of these arguments including metamagic. "
                             "This is the required full call for the v2 schema.\n" + compact(plan))
        instructions += ("\n1 result (project XML) — call read_file exactly once with " + compact(b)
                         + "\n2 results (project and required test) — call read_file exactly once with " + compact(c))
    return files, task + instructions + ("\n3 results (project, test, Calculator.cs) — return only the arithmetic "
                                        "expression between => and the semicolon in Calculator.cs. No markdown. "
                                        "If a read fails, report the failure. Never repeat calls.")


def read_plan(a, b, c):
    return {**a, "metamagic": {"version": 2, "nodes": [
        node("b", "root", b["relativePath"]), node("c", "b", c["relativePath"])]}}


def plan_fingerprint(reads=(A, B, C)):
    A, B, C = reads
    canonical = ["arcanum.metamagic.plan.v2", ["root", A["relativePath"], 1, 1, []],
                 ["b", B["relativePath"], 1, 1, [["root", "readRangeCompleted"]]],
                 ["c", C["relativePath"], 1, 1, [["b", "readRangeCompleted"]]]]
    return hashlib.sha256(compact(canonical).encode("utf-8")).hexdigest()


def unique_json(raw):
    def object_from_pairs(pairs):
        result = {}
        for key, value in pairs:
            if key in result:
                raise ValueError('duplicate JSON property')
            result[key] = value
        return result
    return json.loads(raw, object_pairs_hook=object_from_pairs)


def provider_reply(body, content_type):
    """Observe full response bytes without replacing, editing or synthesizing any of them."""
    if content_type.lower().startswith('text/event-stream'):
        lines = [line[5:].strip() for line in body.splitlines() if line.startswith(b'data:')]
        chunks = [json.loads(line) for line in lines if line and line != b'[DONE]']
    else:
        chunks = [json.loads(body)]
    functions, usage, models, finish, texts = {}, None, [], [], []
    for chunk in chunks:
        if chunk.get('model'):
            models.append(chunk['model'])
        if isinstance(chunk.get('usage'), dict):
            usage = chunk['usage']
        for choice in chunk.get('choices', []):
            if choice.get('finish_reason') is not None:
                finish.append(choice['finish_reason'])
            message = choice.get('delta') or choice.get('message') or {}
            if isinstance(message.get('content'), str):
                texts.append(message['content'])
            for default_index, call in enumerate(message.get('tool_calls') or []):
                index = (choice.get('index', 0), call.get('index', default_index))
                function = call.get('function') or {}
                entry = functions.setdefault(index, {'id': '', 'name': '', 'rawArguments': ''})
                for destination, piece in (('id', call.get('id')), ('name', function.get('name'))):
                    if piece:
                        entry[destination] += piece
                piece = function.get('arguments')
                if isinstance(piece, str):
                    entry['rawArguments'] += piece
                elif piece is not None:
                    entry['rawArguments'] += compact(piece)
    calls = []
    for index in sorted(functions):
        entry = functions[index]
        try:
            entry['arguments'] = unique_json(entry['rawArguments'])
        except (TypeError, ValueError) as error:
            entry['argumentsError'] = str(error)
        calls.append(entry)
    return {'modelNames': sorted(set(models)), 'usage': usage, 'toolCalls': calls,
            'content': ''.join(texts), 'finishReasons': finish}


def schema_advertises_v2(value):
    if isinstance(value, list):
        return any(schema_advertises_v2(item) for item in value)
    if not isinstance(value, dict):
        return False
    properties = value.get('properties')
    version = properties.get('version') if isinstance(properties, dict) else None
    if isinstance(version, dict) and (version.get('const') == 2 or 2 in (version.get('enum') or [])):
        return True
    return any(schema_advertises_v2(item) for item in value.values())


def request_summary(body, marker):
    request = unique_json(body)
    messages = request.get("messages") or []
    tools = request.get("tools") or []
    declarations = [tool.get("function") or {} for tool in tools
                    if (tool.get("function") or {}).get("name") == "read_file"]
    properties = ((declarations[0].get("parameters") or {}).get("properties") or {}) if declarations else {}
    return request.get("model"), {
        "requestBytes": len(body),
        "priorToolResults": sum(message.get("role") == "tool" for message in messages),
        "markerPresent": marker.encode() in body, "metamagicDeclaration": properties.get("metamagic"),
    }


HOP_HEADERS = {"connection", "keep-alive", "proxy-authenticate", "proxy-authorization", "te", "trailer",
               "transfer-encoding", "upgrade", "host", "content-length"}


class Observer(ThreadingHTTPServer):
    daemon_threads = True

    def __init__(self, upstream, model, marker):
        super().__init__(("127.0.0.1", 0), ObserverRequest)
        self.upstream, self.model, self.marker = upstream, model, marker
        self.sends = []
        self.history = None
        self.observe_request = None
        self.fence = None
        self.allow_reply = None
        self.lock = threading.Lock()


class ObserverRequest(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_GET(self):
        if self.path not in ("/v1/models", "/api/version", "/api/ps", "/api/tags"):
            self.send_error(404)
            return
        self.forward(None, None)

    def do_POST(self):
        if self.path == "/v1/embeddings" and self.server.history is not None:
            try:
                size = int(self.headers["Content-Length"])
                read.require(0 < size <= read.CONTENT_LIMIT, "requestLimit")
                response = self.server.history.embedding(self.rfile.read(size))
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(response)))
                self.end_headers()
                self.wfile.write(response)
            except (KeyError, ValueError, TypeError):
                self.send_error(400)
            return
        if self.path != "/v1/chat/completions":
            self.send_error(403)
            return
        item = {"attempted": False, "forwarded": False, "status": None}
        with self.server.lock:
            self.server.sends.append(item)
            admitted = len(self.server.sends) <= MAX_SENDS
        if not admitted:
            item["rejected"] = True
            item["status"] = 429
            self.send_error(429)
            return
        try:
            size = int(self.headers.get("Content-Length", "0"))
            read.require(0 < size <= read.CONTENT_LIMIT, "requestLimit")
            body = self.rfile.read(size)
            read.require(len(body) == size, "requestIncomplete")
            model, summary = request_summary(body, self.server.marker)
            item.update(summary)
            if self.server.observe_request:
                item.update(self.server.observe_request(unique_json(body), self.server.marker))
            if self.server.history is not None:
                item["wire"] = self.server.history.measure(unique_json(body))
            read.require(model == self.server.model, "providerModel")
            self.forward(body, item)
        except (http.client.HTTPException, OSError, TypeError, ValueError, KeyError):
            item["error"] = "transportOrObservation"
            try:
                self.send_error(502)
            except OSError:
                pass

    def forward(self, body, item):
        connection = http.client.HTTPConnection("127.0.0.1", self.server.upstream, timeout=TIMEOUT)
        started = time.monotonic()
        try:
            headers = {key: value for key, value in self.headers.items() if key.lower() not in HOP_HEADERS}
            if body is not None:
                headers["Content-Length"] = str(len(body))
            if item is not None:
                if self.server.fence is not None and not self.server.fence():
                    item["rejected"] = True
                    self.send_error(403)
                    return
                item["attempted"] = True
            connection.request(self.command, self.path, body=body, headers=headers)
            if item is not None:
                item["forwarded"] = True
            upstream = connection.getresponse()
            if item is not None:
                item["status"] = upstream.status
            kind = upstream.getheader("Content-Type") or ""
            try:
                response = (history_probe.observe_response(upstream, item, started)
                            if item is not None and "wire" in item and kind.startswith("text/event-stream")
                            else upstream.read(read.CONTENT_LIMIT + 1))
                read.require(len(response) <= read.CONTENT_LIMIT, "responseLimit")
                if upstream.length:
                    raise http.client.IncompleteRead(response, upstream.length)
            except http.client.IncompleteRead as error:
                if item is not None:
                    try:
                        item["reply"] = provider_reply(error.partial, kind)
                    except (AttributeError, KeyError, TypeError, ValueError):
                        pass
                    item["incomplete"] = True
                raise
            if item is not None:
                try:
                    item["reply"] = provider_reply(response, kind)
                except (AttributeError, KeyError, TypeError, ValueError):
                    item["observationError"] = True
                if ((self.server.fence is not None and not self.server.fence())
                        or (upstream.status == 200 and self.server.allow_reply is not None
                            and not self.server.allow_reply(item))):
                    item["refused"] = True
                    self.send_error(403)
                    return
            self.send_response_only(upstream.status, upstream.reason)
            for key, value in upstream.getheaders():
                if key.lower() not in HOP_HEADERS:
                    self.send_header(key, value)
            self.send_header("Content-Length", str(len(response)))
            self.end_headers()
            self.wfile.write(response)
        finally:
            if item is not None:
                item["elapsedMilliseconds"] = round((time.monotonic() - started) * 1000)
            connection.close()


def valid_id(value):
    return isinstance(value, str) and bool(re.fullmatch(read.GUID, value)) and uuid.UUID(value).int != 0


def parse_callbacks(rows, witness):
    """Authenticate ordered records without publishing their identifiers or literals."""
    callbacks, pending, registered, other = [], None, set(), []
    for row in reversed(rows):
        line = row["message"].replace('"', "")
        matched = re.fullmatch(rf"Metamagic callback ({read.GUID}) (register|confirmed|fallback|retired) (.+)", line)
        read.require(matched is not None, "callbackFormat")
        identifier, stage, data = matched.groups()
        if stage == "register":
            read.require(pending is None and identifier not in registered and valid_id(identifier), "callbackOrder")
            binding, tag = data.rsplit("|", 1)
            fields = binding.split("|")
            read.require(len(fields) == 9 and hmac.compare_digest(tag, read.seal(witness, "register", identifier, binding)),
                         "callbackRegisterSeal")
            work, attempt, revision, author, round_value, decision, predecessor, plan, action = fields
            read.require(all(valid_id(value) for value in (work, attempt, decision, predecessor))
                         and bool(revision) and bool(author) and round_value.isascii() and round_value.isdecimal(),
                         "callbackIdentity")
            pending = {"callbackId": identifier, "work": work, "attempt": attempt, "revision": revision,
                       "author": author, "round": int(round_value), "decision": decision,
                       "predecessorReceipt": predecessor, "planSeal": plan, "actionSeal": action,
                       "_registration": tag}
            registered.add(identifier)
        elif stage == "confirmed":
            read.require(pending is not None and pending["callbackId"] == identifier, "callbackOrder")
            receipt, tag = data.split(" ")
            read.require(valid_id(receipt) and hmac.compare_digest(
                tag, read.seal(witness, "confirmed", pending["_registration"], receipt)), "callbackConfirmSeal")
            pending["successorReceipt"] = receipt
            del pending["_registration"]
            callbacks.append(pending)
            pending = None
        elif stage == "fallback":
            # Exactly one terminal return to the actor follows the third settled read.
            read.require(pending is None and len(callbacks) == 2 and not other
                         and valid_id(identifier) and identifier not in registered,
                         "interveningFallback")
            scope, reason = data.split(" ")
            fields = scope.split("|")
            read.require(len(fields) == 5 and fields[:4] == [callbacks[0][k] for k in
                         ("work", "attempt", "revision", "author")]
                         and fields[4] == "3" and reason == "planComplete",
                         "callbackFallback")
            registered.add(identifier)
            other.append(stage)
        else:
            raise read.QualificationError("retiredCallback")
    read.require(pending is None and other == ["fallback"], "callbackUnconfirmed")
    return callbacks, other


def certify_chain(logs, witness, work, author, calls, result_ids, receipts, sends, reads=(A, B, C)):
    """Check both callback links against the observed actor call and native journal."""
    callbacks, _ = parse_callbacks(logs, witness)
    read.require(len(callbacks) == 2 and valid_id(work) and isinstance(author, str) and author, "callbackCount")
    read.require(len(sends) == 2 and [s.get("priorToolResults") for s in sends] == [0, 3]
                 and all(s.get("attempted") is True and s.get("forwarded") is True and s.get("status") == 200
                         and not s.get("incomplete") and not s.get("observationError") for s in sends),
                 "interveningSend")
    actor_calls = sends[0].get("reply", {}).get("toolCalls", [])
    read.require(len(actor_calls) == 1 and actor_calls[0].get("name") == "read_file"
                 and actor_calls[0].get("arguments") == read_plan(*reads)
                 and len(calls) == 3 and actor_calls[0].get("id") == calls[0]
                 and not sends[1].get("reply", {}).get("toolCalls"), "actorGraph")
    return verify_read_receipts(callbacks, witness, work, author, calls, result_ids, receipts,
                                reads, plan_fingerprint(reads), ("b", "c"))


def verify_read_receipts(callbacks, witness, work, author, calls, result_ids, receipts, reads, fingerprint, order):
    # Caller must separately verify every intervening physical send and the authored graph.
    read.require(len(result_ids) == len(receipts) == 3 and len(set(calls)) == len(set(result_ids)) == 3,
                 "receiptCount")
    read.require(all(isinstance(call, str) and call for call in calls), "callIdentity")
    read.require(all(c["work"] == work and c["author"] == author for c in callbacks)
                 and callbacks[0]["attempt"] == callbacks[1]["attempt"]
                 and callbacks[0]["revision"] == callbacks[1]["revision"]
                 and [c["round"] for c in callbacks] == [1, 2], "callbackScope")
    read.require(len({c["callbackId"] for c in callbacks}) == 2
                 and len({c["decision"] for c in callbacks}) == 2, "callbackIdentity")
    for index, callback in enumerate(callbacks):
        expected_plan = read.seal(witness, "plan-v2", fingerprint, order[index])
        action = reads[index + 1]
        literal = f"read_file:{action['startLine']}:{action['endLine']}:{action['relativePath']}"
        read.require(hmac.compare_digest(callback["planSeal"], expected_plan)
                     and hmac.compare_digest(callback["actionSeal"], read.seal(witness, "action-v1", literal)),
                     "planActionSeal")
        read.require(calls[index + 1] == "metamagic_" + uuid.UUID(callback["decision"]).hex,
                     "callbackCall")
    identifiers = [callbacks[0]["predecessorReceipt"], callbacks[0]["successorReceipt"],
                   callbacks[1]["successorReceipt"]]
    read.require(callbacks[1]["predecessorReceipt"] == identifiers[1] and len(set(identifiers)) == 3,
                 "sharedReceipt")
    for index, (row, identifier) in enumerate(zip(receipts, identifiers)):
        read.require(row.get("state") == "completed" and row.get("receiptId") == identifier
                     and type(row.get("round")) is int and row["round"] == index
                     and type(row.get("call")) is int and row["call"] == 0
                     and row.get("resultEntryId") == result_ids[index]
                     and row.get("assistantEntryId") == receipts[0].get("assistantEntryId")
                     and identifier == read.native_id("RetroDownfall.Arcanum/receipt-format-v1",
                                                      row["assistantEntryId"], calls[index], index, 0, "read_file")
                     and result_ids[index] == read.native_id("RetroDownfall.Arcanum/entry-format-v1",
                                                              identifier, "result"), "receiptBinding")
    return True


def integer(value):
    return value if type(value) is int and value >= 0 else None


def usage_summary(usage, *, host=False):
    if not isinstance(usage, dict):
        return {"input": None, "output": None, "total": None, "cached": None, "reasoning": None}
    if host:
        return {"input": integer(usage.get("inputTokens")), "output": integer(usage.get("outputTokens")),
                "total": integer(usage.get("totalTokens")), "cached": integer(usage.get("cachedInputTokens")),
                "reasoning": integer(usage.get("reasoningTokens"))}
    prompt_details = usage.get("prompt_tokens_details") or {}
    completion_details = usage.get("completion_tokens_details") or {}
    if not isinstance(prompt_details, dict):
        prompt_details = {}
    if not isinstance(completion_details, dict):
        completion_details = {}
    return {"input": integer(usage.get("prompt_tokens")), "output": integer(usage.get("completion_tokens")),
            "total": integer(usage.get("total_tokens")), "cached": integer(prompt_details.get("cached_tokens")),
            "reasoning": integer(completion_details.get("reasoning_tokens"))}


def summarize_sends(sends, completions):
    rows, totals = [], []
    # Failed or locally rejected attempts break positional reconciliation. Keep
    # their upstream costs but never attach a different call's host completion.
    aligned = (len(sends) == len(completions) and all(
        send.get("forwarded") is True and send.get("status") == 200 and not send.get("error")
        and not send.get("incomplete") and not send.get("observationError") for send in sends))
    for index, send in enumerate(sends):
        upstream = usage_summary(send.get("reply", {}).get("usage"))
        host = usage_summary(completions[index].get("usage"), host=True) if aligned else usage_summary(None)
        if send.get("rejected"):
            failure = "rejected"
        elif not send.get("forwarded") or send.get("error"):
            failure = "transport"
        elif send.get("status") != 200:
            failure = "upstreamStatus"
        elif send.get("incomplete") or send.get("observationError"):
            failure = "incomplete"
        else:
            failure = None
        matches = (upstream["total"] == host["total"] if upstream["total"] is not None
                   and host["total"] is not None else None)
        rows.append({"attempted": send.get("attempted") is True, "forwarded": send.get("forwarded") is True,
                     "priorToolResults": integer(send.get("priorToolResults")),
                     "status": integer(send.get("status")), "failure": failure,
                     "elapsedMilliseconds": integer(send.get("elapsedMilliseconds")), "usage": upstream,
                     "hostUsage": host, "totalMatchesHost": matches})
        if "wire" in send:
            rows[-1].update(attribution=send["wire"], firstTokenMs=integer(send.get("firstTokenMs")),
                            phase="initial" if not send.get("priorToolResults") else
                                  "final" if send["priorToolResults"] == 5 else "continuation")
        totals.append(upstream["total"])
    observed = sum(value for value in totals if value is not None)
    return {"attempted": sum(row["attempted"] for row in rows), "forwarded": sum(row["forwarded"] for row in rows),
            "rejected": sum(row["failure"] == "rejected" for row in rows),
            "observedTotalTokens": observed, "missingUsage": sum(value is None for value in totals),
            "totalTokens": observed if rows and all(value is not None for value in totals) else None,
            "currencyCost": None, "sends": rows}


def fixture_unchanged(workspace, files):
    try:
        expected = {"docs", *files}
        paths = {path.relative_to(workspace).as_posix(): path for path in workspace.rglob("*")}
        return (set(paths) == expected and all(not path.is_symlink() for path in paths.values())
                and all(paths[name].read_text(encoding="utf-8") == value + "\n" for name, value in files.items()))
    except OSError:
        return False


def model_match(port, model, digest):
    models = read.payload(port, "/api/tags", 10)["models"]
    matches = [entry for entry in models if isinstance(entry.get("name"), str)
               and entry["name"].casefold() == model.casefold()]
    read.require(len(matches) == 1, "uniqueModelTag")
    read.require(matches[0].get("digest", "").casefold() == digest.casefold(), "modelDigest")
    return matches[0]["name"]


def completed_usage(events):
    return [frame["providerCall"] for frame in events if frame.get("providerCall", {}).get("phase") == "completed"]


def inspect_read_turn(raw, checks, sends, completions, reads, values, marker, expected_calls, indices, *, missing=False):
    """Reconcile actor-only observations, native exchanges and persisted pairs."""
    events = raw.get("hostEvents", [])
    actor_calls = [send.get("reply", {}).get("toolCalls", []) for send in sends]
    checks["modelAuthoredExpectedCalls"] = (len(actor_calls) == len(expected_calls) + 1
        and all(len(calls) == len(group) and all(call.get("name") == "read_file" and call.get("arguments") == expected
                for call, expected in zip(calls, group)) for calls, group in zip(actor_calls, expected_calls))
        and not actor_calls[-1]
        and "reply" in sends[-1])
    checks["actorCallsWithoutNarration"] = (bool(sends) and all(
        isinstance(send.get("reply", {}).get("content"), str) and not send["reply"]["content"].strip()
        for send in sends[:-1]))
    checks["providerFinalAnswer"] = (bool(sends) and isinstance(sends[-1].get("reply", {}).get("content"), str)
        and sends[-1]["reply"]["content"].strip() == marker)
    checks["providerModelIdentity"] = (bool(sends) and all(
        send.get("reply", {}).get("modelNames") and all(isinstance(name, str) and
        name.casefold() == raw["model"].casefold() for name in send["reply"]["modelNames"]) for send in sends))
    checks["providerCompletions"] = (len(completions) == len(sends)
        and all(isinstance(item.get("modelCallId"), str) and item["modelCallId"] for item in completions)
        and len({item.get("modelCallId") for item in completions}) == len(completions))
    checks["terminalResult"] = (raw.get("turnHttpStatus") == 200 and bool(events) and events[-1].get("type") == "result"
        and sum(frame.get("type") == "result" for frame in events) == 1
        and not any(frame.get("type") == "error" for frame in events))
    exchanges = [frame for frame in events if frame.get("type") in ("toolCall", "toolResult", "toolError")]
    native_calls, results = [], []
    checks["nativeExchanges"] = [frame.get("type") for frame in exchanges] == ["toolCall", "toolResult"] * len(reads)
    if checks["nativeExchanges"]:
        for index, (expected, value) in enumerate(zip(reads, values, strict=True)):
            call = exchanges[2 * index].get("toolCall") or {}
            result = exchanges[2 * index + 1]
            try:
                valid = (call.get("name") == "read_file" and unique_json(call.get("argumentsJson")) == expected
                    and (result.get("toolCall") or {}).get("callId") == call.get("callId")
                    and result.get("data", "").strip() == value
                    and (((result.get("toolOutcome") or {}).get("code") == "notFound" and len(reads) == 1)
                         if missing else result.get("failureEvidence") is None and result.get("toolOutcome") is None))
            except (AttributeError, TypeError, ValueError):
                valid = False
            checks[f"nativeRead{index + 1}"] = valid
            native_calls.append(call.get("callId"))
        checks["nativeCallIdsUnique"] = (all(isinstance(c, str) and c for c in native_calls)
                                          and len(set(native_calls)) == len(reads))
        checks["actorCallIdsMatchHost"] = (checks["modelAuthoredExpectedCalls"]
            and [call.get("id") for group in actor_calls for call in group] == [native_calls[i] for i in indices])
    else:
        for name in ("nativeRead1", "nativeRead2", "nativeRead3", "nativeCallIdsUnique", "actorCallIdsMatchHost"):
            checks[name] = False
    try:
        history = list(reversed(raw["sessionEntries"]))
        read.require(len(history) == 2 + 2 * len(reads) and history[0]["role"].lower() == "user", "sessionEntries")
        replies = [entry for entry in history if entry["role"].lower() == "assistant"
                   and not entry.get("toolCallId") and not (missing and entry.get("toolName") == "read_file")]
        read.require(len(replies) == 1, "sessionReplyCount")
        interactions = [entry for entry in history[1:] if entry is not replies[0]]
        read.require(len(interactions) == 2 * len(reads), "sessionInteractions")
        for index, value in enumerate(values):
            call, result = interactions[2 * index:2 * index + 2]
            # A native missing-file lookup releases the invocation without dispatch.
            # Its tool pair can be committed after the answer and has no execution ID.
            linked = call.get("toolCallId") == native_calls[index]
            if missing and call.get("toolCallId") is None:
                text = call.get("content", "")
                prefix = "[ToolCall: read_file("
                linked = (checks.get("nativeRead1") and checks.get("actorCallIdsMatchHost")
                          and text.startswith(prefix) and text.endswith(")]")
                          and unique_json(text[len(prefix):-2]) == reads[index])
            read.require(call["role"].lower() == "assistant" and call.get("toolName") == "read_file"
                         and linked and result["role"].lower() == "system"
                         and result["content"] == f"[ToolResult: {value}]", "sessionInteraction")
            results.append(result["id"])
        checks["persistedReadsAndAnswer"] = replies[0].get("content", "").strip() == marker
    except (AttributeError, IndexError, KeyError, TypeError, ValueError):
        checks["persistedReadsAndAnswer"] = False
    return native_calls, results


def inspect_arm(raw, mode, marker, witness, fetch_receipt, files=None):
    history_mode = mode in history_probe.MODES
    reads = list(map(arg, files)) if files else [A, B, C]
    values = list(files.values()) if files else ["READY", "SECOND", marker]
    checks = {}
    sends, events = raw.get("physicalSends", []), raw.get("hostEvents", [])
    completions = completed_usage(events)
    guarded = mode in ("guarded", "history-combined-v2")
    if history_mode:
        indices = [0, 2, 3, 4] if guarded else list(range(5))
        expected_counts = indices + [5]
    else:
        indices = {"ordinary": (0, 1, 2), "batch": (0, 1, 2), "plan-v2": (0, 2), "chain-v2": (0,)}[mode]
        expected_counts = {"ordinary": [0, 1, 2, 3], "batch": [0, 3], "plan-v2": [0, 2, 3], "chain-v2": [0, 3]}[mode]
    checks["physicalSendSequence"] = (len(sends) == len(expected_counts)
        and [send.get("priorToolResults") for send in sends] == expected_counts
        and all(send.get("attempted") is True and send.get("forwarded") is True and send.get("status") == 200
                and not send.get("incomplete") and not send.get("observationError") for send in sends))
    if history_mode:
        checks["markerFromSecondRead"] = [s.get("markerPresent") for s in sends] == [n >= 2 for n in expected_counts]
        checks["schemaMatchesMode"] = [bool(s.get("metamagicDeclaration")) for s in sends] == [
            guarded and (n == 0 or mode == "guarded") for n in expected_counts]
        checks["historyAndRetrieval"] = bool(sends) and all(
            s["wire"]["paired"] and s["wire"]["bytes"]["retrieval"] > 0
            and s["wire"]["references"] == (max(0, n-3) if mode.endswith("-v2") else 0)
            for s, n in zip(sends, expected_counts))
        expected_calls = [[reads[i]] for i in indices]
        if guarded:
            expected_calls[0] = [dict(read.READY, metamagic=read.PROPOSAL)]
    else:
        checks["markerWithheldUntilThirdRead"] = (len(sends) == len(expected_counts)
            and [send.get("markerPresent") for send in sends] == [False] * (len(sends) - 1) + [True])
        declaration = sends[0].get("metamagicDeclaration") if sends else None
        checks["schemaMatchesMode"] = schema_advertises_v2(declaration) if mode in ("chain-v2", "plan-v2") else declaration is None
        plan = read_plan(*reads)
        expected_calls = {"ordinary": [[r] for r in reads], "batch": [reads],
                          "plan-v2": [[plan], [reads[2]]], "chain-v2": [[plan]]}[mode]
    native_calls, results = inspect_read_turn(raw, checks, sends, completions, reads, values, marker,
                                               expected_calls, indices)
    try:
        if history_mode:
            checks["guardSettlement"] = history_probe.verify_control(raw, mode, witness, fetch_receipt, sends,
                                                                      completions, native_calls, results)
        elif mode == "chain-v2":
            callbacks, _ = parse_callbacks(raw["callbackLogs"], witness)
            read.require(len(callbacks) == 2 and checks["providerCompletions"], "callbackCount")
            ids = [callbacks[0]["predecessorReceipt"], callbacks[0]["successorReceipt"],
                   callbacks[1]["successorReceipt"]]
            receipts = [fetch_receipt(identifier) for identifier in ids]
            checks["twoCertifiedLinks"] = certify_chain(raw["callbackLogs"], witness, raw.get("workId"),
                completions[0]["modelCallId"], native_calls, results, receipts, sends, reads)
            if files:
                checks["inspectionRevision"] = callbacks[0]["revision"] == "814acb10f13075b18886844651e21fcd978645de1e4b1fe4f7f699deb90e522b"
        elif mode == "plan-v2":
            revision = "a6294839389f0e3d7abc6226373e74946ca1f93d3b0260134cd3c2c2102d1a75"
            author = hashlib.sha256(completions[0]["modelCallId"].encode()).hexdigest()
            literal = "read_file:1:1:" + reads[1]["relativePath"]
            events, fallback = read.parse_callbacks(raw["callbackLogs"], witness, raw["workId"], revision, author,
                (literal,), plan_node=(plan_fingerprint(reads), "b"))
            read.require(len(events) == 2 and len(fallback) == 2 and checks["physicalSendSequence"]
                         and not native_calls[2].startswith("metamagic_"), "singleCallback")
            rows = [fetch_receipt(events[0]["predecessor"]), fetch_receipt(events[1]["successor"])]
            for i, row in enumerate(rows):
                read.require(row["receiptId"] == read.native_id("RetroDownfall.Arcanum/receipt-format-v1",
                    row["assistantEntryId"], native_calls[i], i, 0, "read_file"), "nativeReceipt")
            checks["singleCertifiedLink"] = len(read.verify_links(events, rows, results[:2], native_calls[:2],
                [s["priorToolResults"] for s in sends[:2]], revision, raw["workId"])) == 1
        else:
            read.require(not raw.get("callbackLogs") and not any(
                isinstance(call, str) and call.startswith("metamagic_") for call in native_calls), "ordinaryCallbacks")
            checks["ordinaryWithoutCallbacks"] = True
    except (AttributeError, http.client.HTTPException, IndexError, KeyError, OSError, TypeError, ValueError):
        checks[{"chain-v2": "twoCertifiedLinks", "plan-v2": "singleCertifiedLink"}.get(mode, "ordinaryWithoutCallbacks")] = False
    costs = summarize_sends(sends, completions)
    checks["usageDoesNotConflict"] = all(item["totalMatchesHost"] is not False for item in costs["sends"])
    return checks, costs


def safe_error(error):
    if isinstance(error, read.QualificationError) and re.fullmatch(r"[A-Za-z0-9.]{1,80}", str(error)):
        return str(error)
    return type(error).__name__


def run_arm(args, provider, apphost, marker, mode, *, selection=None, probe=None):
    extension = probe or selection
    started = time.monotonic()
    report = {"mode": mode, "disposition": "inconclusive", "checks": {}, "costs": summarize_sends([], [])}
    raw = {"physicalSends": []}
    proxy = None
    history_mode = mode in history_probe.MODES
    budget, effort = (args.output_budget, args.reasoning) if history_mode or extension else (MAX_TOKENS, "none")
    try:
        with tempfile.TemporaryDirectory(prefix="metamagic-chain-") as location:
            root = Path(location).resolve(strict=True)
            with evaluation.isolated_provider(provider, args.models, root, context=CONTEXT) as (provider_port, version):
                model = model_match(provider_port, args.model, args.model_digest)
                if probe:
                    read.require(version == args.version and read.binary_digest(args.executable) == apphost,
                                 "providerOrHostChanged")
                raw["model"] = model
                report["providerVersion"] = (version if isinstance(version, str) and
                    re.fullmatch(r"[0-9][0-9A-Za-z.+-]{0,63}", version) else None)
                workspace = root / "workspace"
                (workspace / "docs").mkdir(parents=True, mode=0o700)
                files = {"docs/ready.txt": "READY", "docs/result.txt": "SECOND", "docs/third.txt": marker}
                prompt = PROMPT
                if history_mode:
                    files, prompt = history_probe.fixture(marker)
                elif extension:
                    files, prompt = extension.fixture(marker)
                elif args.inspection:
                    files, prompt = inspection_fixture(mode, marker)
                for name, value in files.items():
                    path = workspace / name
                    path.write_text(value + "\n", encoding="utf-8")
                    path.chmod(0o400)
                profile = root / "arcanum-tests" / mode / "profile" / ".config" / "arcanum"
                profile.mkdir(parents=True, mode=0o700)
                host_port = read.reserve_host_port()
                proxy = Observer(provider_port, model, marker)
                if probe:
                    proxy.fence = probe.fence
                    proxy.allow_reply = probe.allow_reply
                if extension:
                    proxy.observe_request = extension.observe
                if history_mode:
                    proxy.history = history_probe.Wire(effort)
                    report["embeddingRequests"] = proxy.history.embeddings
                thread = threading.Thread(target=proxy.serve_forever, daemon=True)
                thread.start()
                raw["physicalSends"] = proxy.sends
                try:
                    read.write_configuration(profile, proxy.server_port, host_port, model, workspace, CONTEXT, effort)
                    if history_mode:
                        history_probe.configure(profile)
                    host_args = argparse.Namespace(executable=args.executable, seed=SEED, max_tokens=budget,
                                                   timeout=TIMEOUT, reasoning_effort=effort)
                    if extension:
                        extension.configure(profile, host_args, model)
                    witness = secrets.token_bytes(32)
                    identity = {}
                    with read.installed_host(host_args, root, profile, workspace, host_port, "ordinary" if mode == "batch" else mode, witness=witness) as (key, meta):
                        report["checks"]["nativeAot"] = meta.get("nativeAot") is True and meta.get("runtimeIdentifier") == "osx-arm64"
                        session = read.payload(host_port, "/api/sessions", 10, {"title": "Metamagic chain proof"}, key)["id"]
                        if history_mode:
                            history_probe.index_attachment(host_port, key, session)
                            proxy.history.turn = True
                        request = {"prompt": prompt, "model": model, "sessionId": session,
                                   "workingDirectory": str(workspace), "skipSpellRouting": True,
                                   "unattendedMode": True, "parallelToolCalls": mode == "batch", "temperature": 0,
                                   "seed": SEED, "maxOutputTokens": budget,
                                   "reasoning": {"output": "none", "effort": effort}}
                        print(f"Running {mode} turn...", file=sys.stderr, flush=True)
                        turn_started = time.monotonic()
                        try:
                            status, _, body = read.api(host_port, "/api/intelligence/ping-stream", TIMEOUT + 30,
                                "POST", json.dumps(request).encode(), key=key, identity=identity)
                            raw["turnHttpStatus"] = status
                            raw["hostEvents"] = [json.loads(line) for line in body.splitlines() if line]
                        except (http.client.HTTPException, OSError, TypeError, ValueError) as error:
                            report["turnError"] = safe_error(error)
                        finally:
                            report["turnElapsedMilliseconds"] = round((time.monotonic() - turn_started) * 1000)
                            raw["workId"] = identity.get("work")
                        try:
                            raw["sessionEntries"] = read.payload(host_port, f"/api/sessions/{session}/entries", 10, key=key)
                            query = urlencode({"search": "Metamagic callback ", "limit": 200})
                            page = read.payload(host_port, f"/api/logs?{query}", 10, key=key)
                            read.require(not page.get("hasMore"), "callbackPage")
                            raw["callbackLogs"] = page["entries"]
                            fetch = lambda identifier: read.payload(host_port,
                                f"/api/sessions/{session}/tool-invocations/{identifier}", 10, key=key)
                            if extension:
                                query = urlencode({"search": "Metamagic ", "limit": 200})
                                page = read.payload(host_port, f"/api/logs?{query}", 10, key=key)
                                read.require(not page.get("hasMore"), "selectionPage")
                                extension.capture_stages(raw, page["entries"])
                                checks, costs = extension.inspect_arm(raw, mode, marker, witness, fetch)
                            else:
                                checks, costs = inspect_arm(raw, mode, marker, witness, fetch,
                                                           files if history_mode or args.inspection else None)
                            if history_mode:
                                checks["budgetMatched"] = bool(proxy.sends) and all(
                                    s["wire"]["maxOutput"] == budget and s["wire"]["reasoningMatches"] for s in proxy.sends)
                            report["checks"].update(checks)
                            report["costs"] = costs
                        except (http.client.HTTPException, KeyError, OSError, TypeError, ValueError) as error:
                            report["captureError"] = safe_error(error)
                finally:
                    proxy.shutdown()
                    thread.join(timeout=2)
                    proxy.server_close()
                report["checks"]["fixtureUnchanged"] = fixture_unchanged(workspace, files)
                report["checks"]["modelDigestUnchanged"] = model_match(provider_port, args.model, args.model_digest) == model
        report["checks"]["apphostUnchanged"] = read.binary_digest(args.executable) == apphost
        if report["checks"] and all(report["checks"].values()) and not report.get("captureError") and not report.get("turnError"):
            report["disposition"] = "passed"
    except (AttributeError, http.client.HTTPException, KeyError, OSError, TypeError, ValueError) as error:
        report["error"] = safe_error(error)
    # Retain every observed attempt even if setup, capture, or verification failed.
    if not report["costs"]["sends"]:
        report["costs"] = summarize_sends(raw.get("physicalSends", []), completed_usage(raw.get("hostEvents", [])))
    report["elapsedMilliseconds"] = round((time.monotonic() - started) * 1000)
    return report


def main(argv=None, *, selection=None):
    parser = argparse.ArgumentParser(description=selection.__doc__ if selection else __doc__)
    parser.add_argument("--live", action="store_true", required=True)
    parser.add_argument("--executable", type=Path, required=True)
    parser.add_argument("--model", required=True, help="Installed local Ollama tag")
    parser.add_argument("--model-digest", required=True, help="Full expected Ollama artifact digest")
    parser.add_argument("--models", type=Path, default=Path.home() / ".ollama" / "models")
    if selection:
        parser.set_defaults(history=False, inspection=False)
    else:
        group = parser.add_mutually_exclusive_group()
        group.add_argument("--history", action="store_true", help="Compare matched history and execution policies")
        group.add_argument("--inspection", action="store_true", help="Compare four independent project inspection strategies")
    parser.add_argument("--output-budget", type=int, choices=(512, 1024), default=MAX_TOKENS)
    parser.add_argument("--reasoning", choices=("none", "low"), default="none")
    args = parser.parse_args(argv)
    result = {"contract": "metamagic-chain-v2-live-proof", "disposition": "inconclusive", "arms": [],
              "contextWindowLimit": CONTEXT, "maxOutputTokens": MAX_TOKENS, "temperature": 0, "seed": SEED,
              "limitations": ["This prompted Testing fixture measures the mechanism only.",
                              "The same generated marker and prompt are used in separate disposable workspaces.",
                              "A separate local provider process is started for each arm. It can contend for resources.",
                              "Unavailable usage and currency cost are reported as unknown."]}
    try:
        read.require(sys.platform == "darwin" and not os.getenv("CI"), "localMacOnly")
        read.require(re.fullmatch(r"[0-9a-fA-F]{64}", args.model_digest or "") is not None, "modelDigestFormat")
        args.executable = args.executable.resolve(strict=True)
        args.models = args.models.resolve(strict=True)
        read.require(args.models.is_dir(), "modelStore")
        apphost = read.binary_digest(args.executable)
        candidate = shutil.which("ollama")
        read.require(candidate is not None, "providerUnavailable")
        provider = Path(candidate).resolve(strict=True)
        result["apphostSha256"] = apphost
        result["modelDigest"] = args.model_digest.lower()
        marker = "METAMAGIC_" + secrets.token_hex(12)
        modes = ("ordinary", "chain-v2")
        if selection:
            modes = selection.MODES
            marker = "L" + secrets.token_hex(4) + " R" + secrets.token_hex(4)
            result.update(contract="metamagic-selection-v2", maxOutputTokens=args.output_budget,
                          reasoning=args.reasoning, admission=False, training=selection.TRAINING)
        elif args.history:
            modes = history_probe.MODES
            result.update(contract="metamagic-history-v2", maxOutputTokens=args.output_budget, reasoning=args.reasoning,
                          admission=False)
            result["limitations"].extend([
                "Source estimates use canonical UTF-8 bytes / 4. Replayed units do not imply a cache hit.",
                "Index vectors are deterministic fixtures. No summary generation or recall inference runs.",
                "First token measures the first nonempty provider SSE delta at the observer."])
        elif args.inspection:
            modes = ("ordinary", "batch", "plan-v2", "chain-v2")
            marker = "left - right"
            result["contract"] = "metamagic-project-inspection-v2"
            result["limitations"][1] = "Same task and files. Instructions name the strategy and supply literal arguments."
        for mode in modes:
            result["arms"].append(run_arm(args, provider, apphost, marker, mode, selection=selection))
        ordinary, chain = result["arms"][0], result["arms"][-1]
        if all(arm["disposition"] == "passed" for arm in result["arms"]):
            result["disposition"] = "passed"
        result["comparison"] = {"ordinaryPhysicalSends": ordinary["costs"]["forwarded"],
                                "chainPhysicalSends": chain["costs"]["forwarded"],
                                "ordinaryTotalTokens": ordinary["costs"]["totalTokens"],
                                "chainTotalTokens": chain["costs"]["totalTokens"],
                                "samePromptAndFreshMarker": not args.inspection}
        if selection:
            result["comparison"] = selection.comparison(result["arms"])
        if args.history:
            result["comparison"] = history_probe.comparison(result["arms"])
    except (AttributeError, http.client.HTTPException, KeyError, OSError, TypeError, ValueError) as error:
        result["error"] = safe_error(error)
    print(json.dumps(result, indent=2, allow_nan=False))
    return 0 if result["disposition"] == "passed" else 1


if __name__ == "__main__":
    sys.exit(main())
