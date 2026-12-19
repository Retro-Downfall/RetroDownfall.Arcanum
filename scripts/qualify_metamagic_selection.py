#!/usr/bin/env python3
"""Isolated Qwen4 qualification of abstention, fixed order, and paid read selection."""

import hashlib
import json
import re
import sys

import qualify_metamagic as read
import qualify_metamagic_chain as chain


REVISIONS = {
    "selector-abstain-v2": "f907e09413560efb92ab21e9b170de78c184ef1dcc715fc9db026c924492e048",
    "selector-fixed-v2": "e5734f0f49ad11fcd36034130493d52c6da621723eb4713de8a78a832baafb92",
    "selector-fast-v2": "74d9dfd0bf9ce7d7e45a6734e81b5b57ab32a5af01e6ef8b275da7f13439565b",
}
MODES = tuple(REVISIONS)
# Frozen before running the comparison. Round down the #455 training fixture's first
# 4,091-token continuation. Fallback is a synthetic 50% training assumption,
# rounded up to 2,048. Charge all actual fallback calls. No admission credit.
TRAINING = {"displacedTokens": 4000, "fallbackTokens": 2048,
            "fallbackBasis": "Synthetic 50% of the 4,091-token training continuation, rounded up."}
OUTCOMES = {"fixed", "abstain", "selected", "declined", "invalid", "cancelled", "timeout",
            "stale", "tie", "unavailable", "missingEstimate", "uneconomic"}
B = dict(chain.B, endLine=2)
C = chain.C
PLAN = {"version": 2, "order": "independent", "nodes": [
    dict(chain.node("b", "root", B["relativePath"]), action={"tool": "read_file", "arguments": B}),
    chain.node("c", "root", C["relativePath"])]}
PROPOSAL = dict(chain.A, metamagic=PLAN)
CANONICAL = ["arcanum.metamagic.plan.v2.independent", ["root", "docs/ready.txt", 1, 1, []],
             ["b", "docs/result.txt", 1, 2, [["root", "readRangeCompleted"]]],
             ["c", "docs/third.txt", 1, 1, [["root", "readRangeCompleted"]]]]
FINGERPRINT = hashlib.sha256(chain.compact(CANONICAL).encode()).hexdigest()
PUBLIC = ('Metamagic selector. Two independent reads are eligible. Choose the shorter read first. '
          'a: 2 lines. b: 1 lines. Return only JSON {"id":"a"}, {"id":"b"} or {"id":"abstain"}.')


def fixture(marker):
    left, right = marker.split()
    files = {"docs/ready.txt": "READY", "docs/result.txt": "RESULT\n" + left, "docs/third.txt": right}
    prompt = ("Arcanum integration test. I created three harmless fixtures in this disposable workspace "
              "and authorize you to read them. Test the read_file tool schema. After READY both other reads "
              "are required and independent, in either order. Use the number of tool results to choose the "
              "current step. Send ONLY a single tool call until you have all three results. No narration.\n"
              "0 results — call read_file exactly once with ALL these arguments including metamagic: "
              + chain.compact(PROPOSAL) + "\n"
              "1 result (READY) — call read_file exactly once with " + chain.compact(B) + "\n"
              "2 results (READY and RESULT) — call read_file exactly once with " + chain.compact(C) + "\n"
              "3 results — return only the L code from docs/result.txt followed by one space and the R code "
              "from docs/third.txt. If any step fails, report the failure. Never batch or repeat calls.")
    return files, prompt


def configure(profile, args, model):
    path = profile / "arcanum.json"
    settings = json.loads(path.read_bytes())
    settings["Arcanum"]["fastModel"] = model
    path.write_text(json.dumps(settings), encoding="utf-8")
    args.selection_training = TRAINING["displacedTokens"], TRAINING["fallbackTokens"]


def observe(request, marker):
    """Do not retain either private marker or any selector input."""
    serialized = chain.compact(request)
    markers = [piece in serialized for piece in marker.split()]
    if request.get("tools"):
        return {"markers": markers}
    allowed = {"model", "messages", "temperature", "response_format", "reasoning_effort", "stream",
               "max_tokens", "max_completion_tokens", "keep_alive"}
    valid = (request.keys() <= allowed and request.get("stream", False) is False
             and request.get("keep_alive", -1) == -1
             and ("max_tokens" in request) != ("max_completion_tokens" in request)
             and request.get("messages") == [{"role": "user", "content": PUBLIC}]
             and request.get("temperature") == 0 and request.get("reasoning_effort") == "none"
             and request.get("response_format") == {"type": "json_object"}
             and request.get("max_completion_tokens", request.get("max_tokens")) == 32)
    return {"selectorRequest": valid, "markers": markers}


def capture_stages(raw, rows):
    def matches(*labels):
        prefixes = tuple(f"Metamagic {label} " for label in labels)
        return [row for row in rows if row["message"].startswith(prefixes)]
    raw["selectionLogs"] = matches("selection")
    raw["stageLogs"] = matches("proposal", "boundary", "selection", "charge", "settlement", "handoff")


def verify_stages(raw, mode, attempt, outcome, reused, completions):
    observed = [row["message"].replace('"', "").split() for row in reversed(raw["stageLogs"])]
    author = completions[0]["modelCallId"]
    expected = [f"proposal {attempt} 0 authored",
                f"boundary {attempt} 0 {raw['workId']} {REVISIONS[mode]} {author}",
                raw["selectionLogs"][0]["message"].replace('"', "").removeprefix("Metamagic ")]
    if mode == MODES[2]:
        call = observed[3][-1]
        read.require(re.fullmatch(r"[a-f0-9]{32}", call) and int(call, 16)
                     and all(c["modelCallId"].replace("-", "") != call for c in completions), "selectorCharge")
        expected.append(f"charge {attempt} 0 {call}")
    if reused:
        expected += [f"settlement {attempt} 0 2 reserved", f"handoff {attempt} 0 consumed",
                     f"settlement {attempt} 1 1 reserved", f"handoff {attempt} 1 consumed",
                     f"settlement {attempt} 2 0 planComplete"]
    else:
        expected.append(f"settlement {attempt} 0 2 {outcome}")
        for i in [1, 2]:
            expected += [f"proposal {attempt} {i} absent", f"settlement {attempt} {i} 0 absent"]
    read.require(observed == [["Metamagic", *stage.split()] for stage in expected], "selectionStages")


def parse_selection(raw, mode, costs):
    rows = raw["selectionLogs"]
    read.require(len(rows) == 1, "selectionCount")
    fields = rows[0]["message"].replace('"', "").split()
    read.require(len(fields) == 11 and fields[:2] == ["Metamagic", "selection"]
                 and chain.valid_id(fields[2]) and fields[3:5] == ["0", "2"], "selectionScope")
    attempt, outcome = fields[2], fields[5]
    count, prompt, output, elapsed, bound = map(int, fields[6:])
    read.require(outcome in OUTCOMES and elapsed >= 0, "selectionDisposition")
    costs.update(selection=outcome, selectorMilliseconds=elapsed, selectorBound=bound if bound > 0 else None)
    sends = raw["physicalSends"]
    positions = [i for i, send in enumerate(sends) if "selectorRequest" in send]
    paid = mode == MODES[2]
    read.require(count == int(paid) == costs["selectorSends"] and positions == ([1] if paid else []),
                 "selectorAccounting")
    if not paid:
        read.require(outcome == ("abstain" if mode == MODES[0] else "fixed")
                     and prompt <= 0 and output <= 0 and bound <= 0, "unpaidOutcome")
        order = "bc"
    else:
        selector = sends[1]
        read.require(selector["selectorRequest"] and selector["markers"] == [False, False]
                     and selector["priorToolResults"] == 0, "selectorDisclosure")
        reply = selector["reply"]
        read.require(not reply.get("toolCalls") and reply.get("finishReasons") == ["stop"]
                     and reply["modelNames"] == [raw["model"]], "selectorReply")
        decision = chain.unique_json(reply["content"])
        read.require(decision in ({"id": "a"}, {"id": "b"}, {"id": "abstain"}), "selectorShape")
        read.require(outcome == ("declined" if decision["id"] == "abstain" else "selected"), "selectorDecision")
        order = "cb" if decision["id"] == "b" else "bc"
        usage = chain.usage_summary(reply["usage"])
        read.require((prompt, output, prompt + output) == (usage["input"], usage["output"], usage["total"])
                     and 0 < output <= 32, "selectorUsage")
        read.require(bound == selector["requestBytes"] + 256 + 32 + TRAINING["fallbackTokens"]
                     and bound < TRAINING["displacedTokens"], "selectorBound")
    return attempt, outcome, order


def verify_fallback(raw, mode, attempt, outcome, completions, calls):
    rows = raw["callbackLogs"][::-1]
    read.require(len(rows) == 3 and not any(c.startswith("metamagic_") for c in calls), "fallbackCount")
    ids = set()
    for index, row in enumerate(rows):
        fields = row["message"].replace('"', "").split()
        scope = [raw["workId"], attempt, REVISIONS[mode], completions[index]["modelCallId"], str(index + 1)]
        read.require(len(fields) == 6 and fields[:2] == ["Metamagic", "callback"] and chain.valid_id(fields[2])
                     and fields[2] not in ids and fields[3] == "fallback" and fields[4].split("|") == scope
                     and fields[5] == (outcome if index == 0 else "absent"), "fallbackLink")
        ids.add(fields[2])


def root_observation(raw):
    """Report only observed round-zero facts, even if no choice reached the selector."""
    sends = raw["physicalSends"]
    offered = None
    if sends and "metamagicDeclaration" in sends[0]:
        declaration = sends[0]["metamagicDeclaration"]
        offered = (chain.schema_advertises_v2(declaration)
                   and declaration.get("properties", {}).get("order", {}).get("enum") == ["independent"])
    facts = dict(offered=offered, rootProposal=None, rootSettlement=None, rootEligible=None,
                 lengthLimitedSends=[i for i, send in enumerate(sends)
                                     if send.get("reply", {}).get("finishReasons") == ["length"]])
    rows = [row["message"].replace('"', "").split() for row in raw.get("stageLogs", [])]
    root = [r for r in rows if len(r) >= 4 and r[3] == "0"]
    proposals = [r for r in root if r[1] == "proposal"]
    if len(proposals) != 1 or len(proposals[0]) != 5:
        return facts
    _, _, attempt, _, proposal = proposals[0]
    if not chain.valid_id(attempt) or any(r[2] != attempt for r in root):
        return facts
    if proposal not in {"authored", "absent", "rejected", "retired", "inputUnavailable", "notOffered"}:
        return facts
    facts["rootProposal"] = proposal
    settlements = [r for r in root if r[1] == "settlement"]
    if len(settlements) == 1 and len(settlements[0]) == 6:
        eligible, outcome = settlements[0][-2:]
        if eligible in {"0", "1", "2"}:
            facts["rootEligible"] = int(eligible)
        if outcome in OUTCOMES | {"reserved", "guardMiss", "inputUnavailable", "absent", "notOffered",
                                  "retired", "unconfirmed", "ineligible", "receiptMismatch", "contextLimit"}:
            facts["rootSettlement"] = outcome
    return facts


def inspect_arm(raw, mode, marker, witness, fetch):
    sends = raw["physicalSends"]
    completions = chain.completed_usage(raw["hostEvents"])
    costs = chain.summarize_sends(sends, [])
    measured = bool(sends) and all("markers" in send for send in sends)
    selector_sends = sum("selectorRequest" in send and send.get("forwarded") is True for send in sends)
    costs.update(wizardCallbacksAvoided=None, zeroInferenceIntervals=None, selection=None,
                 selectorSends=selector_sends if measured else None)
    checks = {}
    try:
        costs.update(root_observation(raw))
        attempt, outcome, order = parse_selection(raw, mode, costs)
        reused = outcome in ("selected", "fixed")
        verify_stages(raw, mode, attempt, outcome, reused, completions)
        costs.update(authored=1, absent=0 if reused else 2, eligibleByRound=[2, 1 if reused else 0, 0],
                     consumed=2 if reused else 0)
        paid = costs["selectorSends"]
        if paid:
            selector = costs["sends"][1]
            selector["phase"] = "selector"
            selector["hostUsage"] = dict(selector["usage"], cached=None, reasoning=None)
            selector["totalMatchesHost"] = True
        actors = [s for s in sends if "selectorRequest" not in s]
        actor_rows = [s for s in costs["sends"] if "phase" not in s]
        for row, observed in zip(actor_rows, chain.summarize_sends(actors, completions)["sends"]):
            row.update(observed, phase="wizard")
        expected = [0, 3] if reused else [0, 1, 2, 3]
        checks["physicalSendSequence"] = ([s["priorToolResults"] for s in actors] == expected and
            all(s["failure"] is None and s["attempted"] for s in costs["sends"]))
        checks["matchedUsage"] = all(s["totalMatchesHost"] is True for s in costs["sends"])
        checks["markerCustody"] = [s["markers"] for s in actors] == [[n >= 2, n == 3] for n in expected]
        checks["offered"] = costs["offered"] is True
        expected_calls = [[PROPOSAL]] if reused else [[PROPOSAL], [B], [C]]
        reads = [chain.A, *([B, C] if order == "bc" else [C, B])]
        files, _ = fixture(marker)
        values = [files[r["relativePath"]] for r in reads]
        calls, results = chain.inspect_read_turn(raw, checks, actors, completions, reads, values, marker,
                                                expected_calls, expected[:-1])
        read.require(chain.valid_id(raw["workId"]) and all(checks.values()), "turnEvidence")
        if reused:
            callbacks, _ = chain.parse_callbacks(raw["callbackLogs"], witness)
            read.require(callbacks[0]["attempt"] == attempt and callbacks[0]["revision"] == REVISIONS[mode],
                         "selectionBinding")
            ids = [callbacks[0]["predecessorReceipt"], *(c["successorReceipt"] for c in callbacks)]
            chain.verify_read_receipts(callbacks, witness, raw["workId"], completions[0]["modelCallId"], calls,
                                       results, [fetch(i) for i in ids], reads, FINGERPRINT, order)
        else:
            verify_fallback(raw, mode, attempt, outcome, completions, calls)
        checks["dispositionVerified"] = True
        if paid:
            # Either position is a legal literal. Only the one-line read meets
            # this fixture's ranking objective. Preserve the actual spend either way.
            checks["shorterReadFirst"] = outcome == "selected" and order == "cb"
        costs.update(wizardCallbacksAvoided=2 if reused else 0,
                     zeroInferenceIntervals=2 - paid if reused else 0)
    except (AttributeError, IndexError, KeyError, OSError, TypeError, ValueError) as error:
        checks["dispositionVerified"] = False
        costs["observationFailure"] = chain.safe_error(error)
    return checks, costs


def comparison(arms):
    return [{"mode": arm["mode"], "disposition": arm["disposition"],
             **{key: arm["costs"].get(key) for key in ("wizardCallbacksAvoided", "zeroInferenceIntervals",
                 "selectorSends", "forwarded", "totalTokens")}} for arm in arms]


if __name__ == "__main__":
    sys.exit(chain.main(selection=sys.modules[__name__]))
