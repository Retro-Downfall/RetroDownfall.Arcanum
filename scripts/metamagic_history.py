"""Exploratory, content-free measurements for the installed history comparison."""
from collections import Counter
import base64
import hashlib
import http.client
import json
import re
import struct
import time

import qualify_metamagic as read

MODES = ("baseline", "history-v2", "recent-v2", "guarded", "history-combined-v2")
COMBINED = "fbe7545429bfe0265196d43a6f759505a5e8308b441329b7317b5face6b07b69"
PAGE = " ".join(f"item-{i:03d}" for i in range(210))
INDEX = "// Indexed guidance for the review. The old summary is stale. Read the original receipt."


def fixture(marker):
    files = {"docs/ready.txt": "READY", "docs/result.txt": marker,
             **{f"docs/page{i}.txt": PAGE for i in range(2, 5)}}
    proposal = json.dumps(dict(read.READY, metamagic=read.PROPOSAL), separators=(",", ":"))
    steps = [json.dumps(dict(relativePath=path, startLine=1, endLine=1), separators=(",", ":")) for path in files]
    prompt = ("Arcanum integration test. This is an automated tool-only exchange. "
              "Do not acknowledge, narrate, send progress updates or write any text before the final answer. "
              "I created five harmless one-line fixtures in this disposable workspace "
              "and authorize you to read them. Test the read_file tool schema. Each step is a single tool call. "
              "Follow the numbered steps below exactly. A later read requires the previous receipt. "
              "Use the number of successful tool results to choose the current step. "
              "An exact duplicate reference counts as a successful result. Ignore stale summaries. "
              "No narration or extra tool calls. Send ONLY a tool call until you have all five results.\n"
              "0 results — call read_file exactly once with ALL the following arguments including metamagic "
              "whenever allowed. For a schema with only relativePath, startLine and endLine use " + steps[0]
              + " instead.\nThe required full call for the extended schema is\n" + proposal + "\n"
              + "".join(f"{i} results — call read_file exactly once with {steps[i]}\n" for i in range(1, 5))
              + "5 results — return only the second result (the generated test marker in docs/result.txt) "
              "as the answer. If any step fails, report the failure. Never batch or repeat calls. "
              "Every intermediate assistant response must be one read_file call with empty text.")
    return files, prompt


def encode(value):
    return json.dumps(value, separators=(",", ":"), ensure_ascii=False).encode()


def fingerprint(value):
    return hashlib.sha256(value).digest()


class Wire:
    """Retain only lengths and private fingerprints. Prefix counts complete canonical units."""

    def __init__(self, effort="none"):
        self.effort = effort
        self.previous = []
        self.requests = set()
        self.embeddings = []
        self.turn = False

    def measure(self, request):
        units, sizes, reused = [], Counter(), Counter()
        prefix = 0

        def add(source, value):
            nonlocal prefix
            data = encode(value)
            unit = source, fingerprint(data)
            index = len(units)
            if index < len(self.previous) and unit == self.previous[index] and units == self.previous[:index]:
                prefix += len(data)
            if unit in self.previous:
                reused[source] += len(data)
            sizes[source] += len(data)
            units.append(unit)

        for tool in request.get("tools") or []:
            add("declarations", tool)
        results, calls = [], []
        for message in request["messages"]:
            role = message["role"]
            if role == "tool":
                results.append(message.get("tool_call_id"))
            calls.extend(call.get("id") for call in message.get("tool_calls") or [])
            if role == "system" and isinstance(message.get("content"), str):
                # Fixture-only section markers. General user text is never classified by these rules.
                pieces = re.split(r"(### (?:Session|Campaign) Summary \(compressed context\).*?(?=\n### |\Z)|"
                                  + re.escape(INDEX) + ")", message["content"], flags=re.S)
                for i, part in enumerate(pieces):
                    if part:
                        add("instructions" if i % 2 == 0 else "retrieval" if part == INDEX else "summaries", part)
            else:
                add("caller" if role == "user" else "toolHistory" if role == "tool" or message.get("tool_calls")
                    else "other", message)
        key = fingerprint(encode(request))
        replay = key in self.requests
        self.requests.add(key)
        self.previous = units
        sources = ("declarations", "instructions", "caller", "retrieval", "summaries", "toolHistory", "other")
        budget = request.get("max_completion_tokens", request.get("max_tokens"))
        return {"prefixBytes": prefix, "exactReplay": replay, "paired": calls == results,
                "breakpoints": encode(request).count(b'"cache_control":'),
                "bytes": {s: sizes[s] for s in sources}, "reusedBytes": {s: reused[s] for s in sources},
                "estimatedTokens": {s: (sizes[s]+3)//4 for s in sources},
                "maxOutput": budget if type(budget) is int else None,
                "reasoningMatches": request.get("reasoning_effort") == self.effort,
                "references": sum(m["role"] == "tool" and str(m.get("content")).startswith("[Exact duplicate of read ")
                                  for m in request["messages"])}

    def embedding(self, body):
        # A deterministic two-direction fixture exercises Arcanum's actual index, search and join.
        # No second inference model and no possibility of retrieving the answer via this route.
        request = json.loads(body)
        inputs = request["input"]
        if isinstance(inputs, str):
            inputs = [inputs]
        read.require(request["model"] == "fixture-vector" and 0 < len(inputs) <= 64, "embeddingFixture")
        data = []
        for i, text in enumerate(inputs):
            vector = [0.] * 768
            vector[0 if INDEX in text or "Arcanum integration test" in text else 1] = 1.
            if request.get("encoding_format") == "base64":
                vector = base64.b64encode(struct.pack("<768f", *vector)).decode()
            data.append({"object": "embedding", "index": i, "embedding": vector})
        self.embeddings.append({"phase": "turn" if self.turn else "setup", "inputBytes": len(encode(inputs)),
                                "reportedTokens": None})
        return encode({"object": "list", "model": "fixture-vector", "data": data})


def configure(profile):
    path = profile / "arcanum.json"
    config = json.loads(path.read_bytes())
    settings = config["Arcanum"]
    settings["features"].update(embeddings=True, attachments=True, attachmentRetrieval=True)
    settings["providers"].append({"name": "fixture-index", "type": "OpenAICompatible",
                                  "endpoint": settings["providers"][0]["endpoint"],
                                  "models": [{"name": "fixture-vector"}]})
    settings["integrations"] = {"embeddings": {"provider": "fixture-index", "model": "fixture-vector",
                                              "dimensions": 768}}
    path.write_bytes(encode(config))


def index_attachment(port, key, session):
    url = f"/api/sessions/{session}/attachments"
    body = ('--history455\r\nContent-Disposition: form-data; name="file"; filename="Guide.txt"\r\n'
            'Content-Type: text/plain\r\n\r\n' + INDEX + '\r\n--history455--\r\n').encode()
    connection = http.client.HTTPConnection("127.0.0.1", port, timeout=10)
    try:
        connection.request("POST", url, body=body, headers={"X-Arcanum-Key": key,
                           "Content-Type": "multipart/form-data; boundary=history455"})
        response = connection.getresponse()
        read.require(response.status == 201 and json.loads(response.read())["isSuccess"], "attachment")
    finally:
        connection.close()
    for _ in range(120):
        items = read.payload(port, url, 10, key=key)
        state = items[0]["indexingStatus"].lower()
        if state == "indexed":
            return
        read.require(state == "pending", "attachmentIndex")
        time.sleep(.25)
    raise read.QualificationError("indexTimeout")


def savings(before, after):
    if any(a["disposition"] != "passed" or a["costs"]["totalTokens"] is None for a in (before, after)):
        return None
    return before["costs"]["totalTokens"] - after["costs"]["totalTokens"]


def observe_response(upstream, item, started):
    """Timestamp first actual SSE output delta, excluding headers, role and usage frames."""
    data = bytearray()
    while len(data) <= read.CONTENT_LIMIT:
        line = upstream.readline(read.CONTENT_LIMIT + 1 - len(data))
        if not line:
            break
        data.extend(line)
        if "firstTokenMs" in item or not line.startswith(b"data:"):
            continue
        try:
            frame = json.loads(line[5:])
            if any(any((choice.get("delta") or {}).get(key) for key in
                       ("content", "tool_calls", "reasoning", "reasoning_content")) for choice in frame["choices"]):
                item["firstTokenMs"] = round(1000 * (time.monotonic() - started))
        except (KeyError, TypeError, ValueError):
            continue
    return bytes(data)


def verify_control(raw, mode, witness, fetch, sends, completions, calls, results):
    import metamagic_evaluation as ev
    if mode not in ("guarded", "history-combined-v2"):
        return not any(c.startswith("metamagic_") for c in calls) and not any(
            " register " in row["message"] for row in raw["callbackLogs"])
    revision = COMBINED if mode == "history-combined-v2" else ev.policy()["graphs"]["guarded"]
    author = fingerprint(completions[0]["modelCallId"].encode()).hex()
    events, fallback = read.parse_callbacks(raw["callbackLogs"], witness, raw["workId"], revision, author,
        ("read_file:1:1:docs/ready.txt", "readRangeCompleted", "read_file:1:1:docs/result.txt"))
    read.require(len(events) == 2 and len(fallback) == 4 and len(results) == 5, "callbackCount")
    rows = [fetch(events[0]["predecessor"]), fetch(events[1]["successor"])]
    for i, row in enumerate(rows):
        read.require(row["receiptId"] == read.native_id("RetroDownfall.Arcanum/receipt-format-v1",
            row["assistantEntryId"], calls[i], i, 0, "read_file") and results[i] == read.native_id(
            "RetroDownfall.Arcanum/entry-format-v1", row["receiptId"], "result"), "receiptIdentity")
    return len(read.verify_links(events, rows, results[:2], calls[:2],
        [s["priorToolResults"] for s in sends[:2]], revision, raw["workId"])) == 1


def comparison(arms):
    base, relevant, recent, execution, combined = arms
    return {"sameCallsRelevantTokensSaved": savings(base, relevant),
            "sameCallsRecentTokensSaved": savings(base, recent),
            "executionOnlyTokensSaved": savings(base, execution),
            "combinedTokensSaved": savings(base, combined),
            "sameCallsAfterExecutionTokensSaved": savings(execution, combined)}
