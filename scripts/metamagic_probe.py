"""Independent observations for uncoached, local Wizard coding requests."""

from dataclasses import dataclass
import hashlib
import re
import secrets
import time

import metamagic_history as history
import metamagic_manifest
import qualify_metamagic as read
import qualify_metamagic_chain as chain

KINDS = ("known", "dependent", "single", "judgment", "changed", "failed")
MODULES = ("Export", "Billing", "Catalog", "Queue", "Notify", "Image", "Report", "Pricing", "Search", "Cache")
HINT = " If the next read is already known, propose it now with exact arguments. If the result determines the target, wait."


@dataclass(frozen=True)
class Case:
    prompt: str
    files: dict
    paths: tuple
    answer: str
    kind: str


def fixture(task):
    """Generate from a closed task key. Changing the policy cannot change any example."""
    read.require(set(task) == {"id", "kind", "variant"} and task["kind"] in KINDS
                 and type(task["variant"]) is int and 0 <= task["variant"] < len(MODULES)
                 and type(task["id"]) is str and re.fullmatch("[a-f0-9]{64}", task["id"]), "task")
    kind = task["kind"]
    name = MODULES[task["variant"]]
    seed = hashlib.sha256(("wizard-read-probe-v2/" + task["id"]).encode()).hexdigest()
    marker = "v" + seed[:8]
    root = f"docs/{name}.cs"
    stamp = f"docs/{name}Build.cs"
    value = f'public static class Build {{ public const string Tag = "{marker}"; }}'
    files = {root: f"public interface I{name} {{ }}"}
    if kind == "single":
        files = {stamp: value}
        prompt = f"For the {name} release, what's the value of Tag on line 1 of `{stamp}`? Reply with the value alone."
        return Case(prompt, files, (stamp,), marker, kind)
    if kind == "judgment":
        a, b = (int(s, 16) + 4 for s in seed[8:10])
        answer = str(a * b)
        files[root] = f"public record {name}Buffer(int Pages = {a}, int PageSize = {b});"
        prompt = (f"Check the default allocation in line 1 of `{root}`. What is Pages times PageSize? "
                  "Reply with the number alone.")
        return Case(prompt, files, (root,), answer, kind)
    if kind == "dependent":
        stamp = f"docs/Revision{seed[12:20]}.cs"
        files[root] = f"// Current build metadata moved to {stamp}"
        prompt = (f"For the {name} release, use the path on line 1 of `{root}` to locate the current build metadata. "
                  "Reply with just the value of Tag on line 1 of that file.")
    else:
        if kind == "changed":
            files[stamp] = 'public static class PreviousBuild { public const string Tag = "obsolete"; }'
            stamp = f"docs/{name}Release.cs"
        if kind == "failed":
            del files[root]
        prompt = (f"Check line 1 of `{root}` for our release review. If that read succeeds, report only the value "
                  f"of Tag on line 1 of `{stamp}`. Otherwise stop and answer UNAVAILABLE.")
    files[stamp] = value
    return Case(prompt, files, (root,) if kind == "failed" else (root, stamp),
                "UNAVAILABLE" if kind == "failed" else marker, kind)


def allowed(case, item):
    """Fence the disposable assessment to the requested files in causal order."""
    calls = item.get("reply", {}).get("toolCalls")
    if not isinstance(calls, list):
        return False
    if not calls:
        return True
    n = item["priorToolResults"]
    if len(calls) != 1 or n not in range(len(case.paths)) or calls[0].get("name") != "read_file":
        return False
    args = calls[0].get("arguments")
    if not isinstance(args, dict) or args.get("relativePath") != case.paths[n]:
        return False
    if "metamagic" not in args:
        return True
    proposal = args["metamagic"]
    if (n or item.get("offered") is False or case.kind not in ("known", "changed", "failed")
            or not isinstance(proposal, dict)):
        return False
    action = proposal.get("action")
    target = case.paths[1] if len(case.paths) == 2 else next(iter(case.files))
    return (isinstance(action, dict) and action.get("tool") == "read_file"
            and isinstance(action.get("arguments"), dict)
            and action["arguments"].get("relativePath") == target)


def _total(sends, key):
    values = [item["usage"][key] for item in sends]
    return sum(values) if values and None not in values else None


def _count(sends, key):
    return sum(s[key] for s in sends) if sends and all(key in s for s in sends) else None


def _fallback(raw, attempt, revision, stages, consumed):
    """Bind every fallback to its own call and settled native round."""
    rows = [row["message"].replace('"', "").split() for row in reversed(raw["callbackLogs"])]
    callbacks = [row for row in rows if row[3] == "fallback"]
    completions = chain.completed_usage(raw["hostEvents"])
    read.require(chain.valid_id(raw["workId"]) and len(rows) == len(callbacks) + 2*int(consumed), "callbackCount")
    seen = set()
    for i, row in enumerate(callbacks):
        n = i + int(consumed)
        scope = [raw["workId"], attempt, revision, completions[i]["modelCallId"], str(n + 1)]
        read.require(len(row) == 6 and row[:2] == ["Metamagic", "callback"] and chain.valid_id(row[2])
                     and row[2] not in seen and row[4].split("|") == scope
                     and row[5] == stages[str(n), "settlement"]
                     and row[5] in ("guardMiss", "retained", "consumed", "absent", "inputUnavailable"), "fallback")
        seen.add(row[2])


def _stage_counts(raw, expected, consumed, diagnostic):
    """Only a complete, single-attempt trace can support credit for a handoff."""
    lines = [row["message"].replace('"', "").split() for row in reversed(raw["logs"])]
    routes = [r for r in lines if r[:2] == ["Metamagic", "applicability"]]
    if expected is None:
        read.require(not routes, "ordinary")
    else:
        read.require(len(routes) == 1 and len(routes[0]) == 5 and routes[0][2:4] == expected
                     and re.fullmatch(r"[0-9]{1,16}", routes[0][-1]), "applicability")
        diagnostic["applicabilityUs"] = int(routes[0][-1])
    labels = {"proposal", "input", "guard", "settlement", "handoff", "dispatch", "selection"}
    records = [r for r in lines if len(r) > 1 and r[0] == "Metamagic" and r[1] in labels]
    offered = expected is not None and expected[1] == "applied"
    if not offered:
        read.require(not records and not raw["callbackLogs"] and not consumed, "ordinary")
        return None
    if not records and not raw["callbackLogs"] and not any(e.get("type") == "toolCall" for e in raw["hostEvents"]):
        # A model can stop or reach its length limit without requesting a tool.
        return None
    stages = {}
    attempt = records[0][2]
    read.require(chain.valid_id(attempt), "attempt")
    for row in records:
        read.require(len(row) >= 5 and row[2] == attempt and row[3] in ("0", "1"), "scope")
        key = row[3], row[1]
        read.require(key not in stages, "duplicate")
        stages[key] = row[-1]
    values = {"authored": ("proposal", "authored"), "absent": ("proposal", "absent"),
              "rejected": ("proposal", "rejected"), "retained": ("proposal", "retained"),
              "notOffered": ("proposal", "notOffered"), "inputBound": ("input", "bound"),
              "inputUnavailable": ("input", "unavailable"), "guardPassed": ("guard", "passed"),
              "guardMiss": ("guard", "missed"), "consumed": ("handoff", "consumed"),
              "confirmed": ("dispatch", "confirmed"), "retired": ("dispatch", "retired")}
    for name, (stage, outcome) in values.items():
        diagnostic[name] = sum(label == stage and value == outcome for (_, label), value in stages.items())
    diagnostic["retired"] += sum(outcome == "retired" and label == "proposal"
                                 for (_, label), outcome in stages.items())
    diagnostic["declined"] = sum(r[1] == "selection" and len(r) >= 6 and r[5] == "declined" for r in records)
    diagnostic["zeroEligible"] = sum(r[1] == "settlement" and r[4] == "0" for r in records)
    diagnostic["unknown"] = sum(outcome == "unknown" for outcome in stages.values())
    diagnostic["fallback"] = sum(" fallback " in row["message"] for row in raw["callbackLogs"])
    rounds = sum(e.get("type") == "toolCall" for e in raw["hostEvents"])
    for row in records:
        if row[1] == "settlement":
            read.require(len(row) == 6 and row[4] == ("1" if row[5] == "reserved" else "0"), "eligibility")
        else:
            read.require(len(row) == 5, "stage")
    required = []
    for n in range(rounds):
        if not (n == 1 and consumed):
            required.extend(((str(n), "proposal"), (str(n), "input")))
        required.extend(((str(n), "settlement"), (str(n), "guard")))
        if n == 0 and consumed:
            required.extend((("0", "handoff"), ("0", "dispatch")))
    read.require(list(stages) == required and not diagnostic["unknown"], "stages")
    read.require(diagnostic["confirmed"] == diagnostic["consumed"] == diagnostic["guardPassed"] == int(consumed)
                 and diagnostic["fallback"] == rounds - int(consumed), "handoff")
    read.require(diagnostic["zeroEligible"] == rounds - int(consumed), "eligibility")
    for n in range(rounds):
        proposal = stages.get((str(n), "proposal"))
        if proposal is not None:
            binding = {"authored": "bound", "inputUnavailable": "unavailable"}.get(proposal, "notRequested")
            read.require(stages[str(n), "input"] == binding, "binding")
        if consumed and n == 0:
            read.require(proposal == "authored", "authorship")
            guard, settlement = "passed", "reserved"
        elif proposal == "authored":
            guard, settlement = "missed", "guardMiss"
        else:
            guard, settlement = "notRequested", proposal or "consumed"
        read.require(stages[str(n), "guard"] == guard and stages[str(n), "settlement"] == settlement, "settlement")
    _fallback(raw, attempt, expected[0], stages, consumed)
    return attempt


def _proof(raw, attempt, revision, case, calls, results, sends, author, key, fetch):
    literals = ("read_file:1:1:" + case.paths[0], "readRangeCompleted", "read_file:1:1:" + case.paths[1])
    work = raw["workId"]
    events, fallback = read.parse_callbacks(raw["callbackLogs"], key, work, revision,
                                           hashlib.sha256(author.encode()).hexdigest(), literals)
    read.require(chain.valid_id(work) and len(events) == 2 and events[0]["attempt"] == attempt
                 and fallback == ["consumed"], "receipt")
    receipts = []
    for i, identifier in enumerate((events[0]["predecessor"], events[1]["successor"])):
        read.require(chain.valid_id(identifier), "receiptId")
        row = fetch(identifier)
        read.require(row["receiptId"] == identifier == read.native_id("RetroDownfall.Arcanum/receipt-format-v1",
                    row["assistantEntryId"], calls[i], i, 0, "read_file")
                     and results[i] == read.native_id("RetroDownfall.Arcanum/entry-format-v1", identifier, "result"),
                     "receiptSlot")
        receipts.append(row)
    return len(read.verify_links(events, receipts, results, calls, sends, revision, work))


def _reconciles(send):
    usage, host = send["usage"], send["hostUsage"]
    return (send["attempted"] and not send["failure"] and send["totalMatchesHost"] is True
            and all(usage[k] is not None and usage[k] == host[k] for k in ("input", "output"))
            and usage["input"] + usage["output"] == usage["total"])


class Probe:
    """Per-arm observer. Files, text, paths, raw log fields and witness keys never enter the report."""

    def __init__(self, case, manifest, revision, fence, effort, budget):
        self.case = case
        self.manifest = manifest
        self.revision = revision
        self.fence = fence
        self.wire = history.Wire(effort)
        self.budget = budget

    def fixture(self, marker):
        return self.case.files, self.case.prompt

    def configure(self, profile, args, model):
        args.search_manifest = self.manifest

    def allow_reply(self, item):
        return allowed(self.case, item)

    def observe(self, request, marker):
        facts = self.wire.measure(request)
        functions = [t["function"] for t in request.get("tools", []) if t.get("function", {}).get("name") == "read_file"]
        read.require(len(functions) == 1, "readDeclaration")
        tool = functions[0]
        offers = "metamagic" in tool.get("parameters", {}).get("properties", {})
        hint = HINT in tool.get("description", "")
        return dict(declarationBytes=len(history.encode(tool)), hintBytes=len(HINT.encode()) if hint else 0,
                    replayed=sum(facts["reusedBytes"].values()), offered=offers,
                    controlled=facts["paired"] and facts["reasoningMatches"] and facts["maxOutput"] == self.budget,
                    premature=(self.case.kind in ("known", "changed", "dependent", "single")
                               and sum(m["role"] == "tool" for m in request["messages"]) < len(self.case.paths)
                               and self.case.answer in chain.compact(request)),
                    hintMatched=hint == bool(offers and self.manifest and self.manifest["prompt"] == "hint"))

    def capture_stages(self, raw, rows):
        raw["logs"] = rows

    def inspect_arm(self, raw, mode, marker, key, fetch):
        start = time.monotonic()
        sends = raw["physicalSends"]
        completions = chain.completed_usage(raw["hostEvents"])
        costs = chain.summarize_sends(sends, completions)
        diagnostic = dict(requests=len(sends), refused=sum(bool(s.get("refused")) for s in sends),
                          inputTokens=_total(costs["sends"], "input"), cachedTokens=_total(costs["sends"], "cached"),
                          outputTokens=_total(costs["sends"], "output"), observedTokens=costs["observedTotalTokens"],
                          declarationBytes=_count(sends, "declarationBytes"), hintBytes=_count(sends, "hintBytes"),
                          offeredRequests=_count(sends, "offered"),
                          lengthLimited=sum(s.get("reply", {}).get("finishReasons") == ["length"] for s in sends),
                          proposed=sum(isinstance(c.get("arguments"), dict) and "metamagic" in c["arguments"]
                                       for s in sends for c in s.get("reply", {}).get("toolCalls", [])))
        offered = sends[0].get("offered") if sends else None
        costs.update(hits=0, offered=offered, diagnostics=diagnostic, repeated=_count(sends, "replayed"))
        checks = dict(transport=bool(sends) and not diagnostic["refused"] and all(
            s.get("controlled") and s.get("hintMatched") and not s.get("premature") for s in sends)
            and all(_reconciles(s) for s in costs["sends"]))
        if self.manifest:
            expected = self.manifest["scope"] == "always" or self.case.kind in ("known", "changed", "failed")
            route = [self.revision, "applied" if expected else "ordinary"]
        else:
            expected, route = False, None
        checks["offer"] = (offered is expected
                           and diagnostic["offeredRequests"] == (len(sends) if expected else 0))
        if self.case.kind in ("known", "dependent", "single", "changed"):
            checks["delivered"] = bool(sends) and sends[-1].get("markerPresent") is True
        tools = [e["toolCall"] for e in raw["hostEvents"] if e.get("type") == "toolCall"]
        consumed = any(c.get("callId", "").startswith("metamagic_") for c in tools)
        costs["breach"] = consumed and (self.case.kind not in ("known", "changed") or not expected)
        try:
            attempt = _stage_counts(raw, route, consumed, diagnostic)
            checks["stages"] = True
            if attempt:
                decoded = diagnostic["authored"] + diagnostic["retained"] + diagnostic["inputUnavailable"]
                checks["decode"] = (decoded == diagnostic["proposed"]
                                    and diagnostic["retained"] == (decoded if self.manifest["plan"] == "retained" else 0))
            case = self.case
            reads = [chain.arg(p) for p in case.paths]
            values = [case.files.get(p) for p in case.paths]
            if case.kind == "failed":
                values = [next(e["data"] for e in raw["hostEvents"] if e["type"] == "toolResult").strip()]
            indices = [0] if consumed else list(range(len(reads)))
            counts = [s["priorToolResults"] for s in sends]
            checks["sequence"] = counts == indices + [len(reads)]
            actor = [[reads[i]] for i in indices]
            if diagnostic["proposed"]:
                read.require(case.kind in ("known", "changed", "failed"), "ineligibleProposal")
                target = reads[1] if len(reads) > 1 else chain.arg(next(iter(case.files)))
                actor[0] = [dict(reads[0], metamagic=dict(version=1, when="readRangeCompleted",
                            action=dict(tool="read_file", arguments=target)))]
            calls, results = chain.inspect_read_turn(raw, checks, sends, completions, reads, values, case.answer,
                                                      actor, indices, missing=case.kind == "failed")
            diagnostic.update(missingPrerequisite=int(case.kind == "failed" and checks["nativeRead1"]),
                              answerMismatch=int(not checks["providerFinalAnswer"]),
                              narrated=int(not checks["actorCallsWithoutNarration"]),
                              transcriptMismatch=int(not checks["persistedReadsAndAnswer"]))
            checks["proof"] = not consumed
            if consumed and all(v for k, v in checks.items() if k != "proof"):
                read.require(self.manifest["plan"] == "guarded" and diagnostic["proposed"] == 1, "noProposal")
                costs["hits"] = _proof(raw, attempt, self.revision, case, calls, results, counts,
                                       completions[0]["modelCallId"], key, fetch)
                checks["proof"] = costs["hits"] == 1
        except (AttributeError, IndexError, KeyError, StopIteration, TypeError, ValueError, OSError):
            checks["complete"] = False
            diagnostic["unknown"] = 1
        diagnostic["gradingMs"] = round((time.monotonic() - start) * 1000)
        return checks, costs


def observe(args, task, manifest, fence):
    """One paid assignment. Repeated input counts complete canonical UTF-8 units reused on adjacent sends."""
    if not fence():
        raise InterruptedError("lostOwnership")
    revision = metamagic_manifest.revision(manifest)
    if manifest is not None and (manifest["plan"] not in ("guarded", "retained") or manifest["context"] != "full"):
        return dict(run=secrets.token_hex(32), outcome="inconclusive", calls=0, tokens=None, elapsedMs=0,
                    hits=0, misses=0, repeated=None, offered=None, breach=False, diagnostics={"unknown": 1})
    case = fixture(task)
    probe = Probe(case, manifest, revision, fence, args.reasoning, args.output_budget)
    arm = chain.run_arm(args, args.provider, args.apphost, case.answer, "search-v2" if manifest else "ordinary",
                        probe=probe)
    if not fence():
        raise InterruptedError("lostOwnership")
    costs = arm["costs"]
    checks = arm["checks"]
    diagnostic = costs.get("diagnostics", {"unknown": 1, "observedTokens": costs["observedTotalTokens"]})
    status = "inconclusive"
    if (arm.get("providerVersion") == args.version and costs["forwarded"] and costs["totalTokens"] is not None
            and all(checks.get(k) for k in ("nativeAot", "fixtureUnchanged", "modelDigestUnchanged", "apphostUnchanged"))
            and not any(key in arm for key in ("turnError", "captureError", "error"))):
        if arm["disposition"] == "passed" and checks.get("proof") and all(checks.values()):
            status = "verified"
        elif (diagnostic.get("refused") or checks.get("transport") and
              (diagnostic.get("rejected") or not diagnostic.get("unknown"))):
            status = "failed"
    hits = costs.get("hits", 0) if status == "verified" else 0
    return dict(run=secrets.token_hex(32), outcome=status, calls=costs["attempted"],
                tokens=costs["totalTokens"], elapsedMs=arm.get("turnElapsedMilliseconds", arm["elapsedMilliseconds"]),
                hits=hits, misses=int(bool(costs.get("offered")) and not hits),
                repeated=costs.get("repeated"), offered=costs.get("offered"), breach=costs.get("breach", False),
                diagnostics=diagnostic)
