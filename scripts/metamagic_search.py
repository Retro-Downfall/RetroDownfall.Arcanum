"""Bounded offline search over the Core-compiled, non-executable Metamagic edit menu."""
import hashlib
import json
import math
from decimal import Decimal

import metamagic_evaluation as ev
from metamagic_evaluation import digest, require

# Keep the original six-arm protocol independent from the manifest-bound read search.
from metamagic_generations import freeze as freeze_v2, run as run_v2, handoff as handoff_v2

CONTRACT = ev.PROTOCOL.with_name("Metamagic.Search.v1.json")


def wire(value):
    return json.dumps(value, separators=(",", ":"), allow_nan=False)


def core_digest(kind, value):
    return hashlib.sha256(f"arcanum.metamagic.{kind}.v1\0{wire(value)}".encode()).hexdigest()


def catalogue():
    raw = CONTRACT.read_text(encoding="utf-8")
    require(hashlib.sha256(raw.encode()).hexdigest() ==
            "c2639ea2083563f5b2b064d854ba831e5c4c309a97b81612ec81f8a74148465c", "menuChanged")
    data = json.loads(raw)
    graphs = ev.policy()["graphs"]
    for name, graph in data["graphs"].items():
        require(core_digest("revision", graph) == graphs[name], "uncompiledGraph")
    return data


def menu(parent, feedback):
    data = catalogue()
    require(parent in data["options"], "terminalParent")
    require(type(feedback) is list and len(feedback) <= 4, "feedback")
    for row in feedback:
        require(set(row) == {"choice", "decision"} and row["choice"] in data["graphs"]
                and row["decision"] in ("pass", "fail", "inconclusive"), "feedback")
    return dict(version=1, parent=ev.policy()["graphs"][parent], graph=data["graphs"][parent],
                choices=list(data["options"][parent]), feedback=feedback)


def resolve(request, choice):
    data = catalogue()
    parent = next((p for p in data["options"] if ev.policy()["graphs"][p] == request["parent"]), None)
    require(request == menu(parent, request["feedback"]) and choice in request["choices"], "invalidProposal")
    require(choice != "redirect", "missingGuard")
    patch = data["options"][parent][choice]
    require(patch["parentDigest"] == request["parent"], "staleParent")
    return patch


def freeze(search, validation=None, *, rounds=1):
    """Only the trusted experiment owner supplies plans. No task enters a model request."""
    require(type(rounds) is int and 1 <= rounds <= 2, "rounds")
    if search["split"] == "pilot":
        require(validation is None and rounds == 1, "pilot")
    else:
        require(search["split"] == "search" and validation and validation["split"] == "validation"
                and all(search[k] == validation[k] for k in
                        ("catalog", "policy", "environment", "cache", "partitioned"))
                and search["partitioned"], "partition")
        for k in ("id", "family", "repository", "workspace", "duplicates"):
            require({t[k] for t in search["tasks"]}.isdisjoint(t[k] for t in validation["tasks"]), "overlap")
    for plan in (search, validation):
        if plan:
            require(plan["policy"] == digest(ev.policy()) and plan["incumbent"] == "baseline"
                    and plan["candidate"] == "combined", "policy")
    return dict(version=1, search=search, validation=validation, rounds=rounds, menu=digest(catalogue()),
                selection="one-champion-lower-saving-quality-digest-v1", comparisons=3*rounds+1)


def proposal(choices, calls, tokens, usd):
    require(ev.count(calls) and calls <= 1 and (tokens is None or ev.count(tokens)), "proposalUsage")
    ev.money(usd)
    return dict(choices=choices, calls=calls, tokens=tokens, usd=usd)


def fixture(request):
    return proposal(request["choices"], 0, 0, "0")


def _sum(values):
    return None if None in values else sum(values)


def _checkpoint(fence):
    if not fence():
        raise InterruptedError("lostOwnershipOrStopped")


def run(spec, pin, propose, observe, *, fence=lambda: True):
    """Run finite generations. Only observe receives a plan, never the proposer."""
    require(pin == digest(spec) and spec == freeze(spec["search"], spec["validation"], rounds=spec["rounds"]),
            "experimentChanged")
    graphs = ev.policy()["graphs"]
    parent = "baseline"
    feedback, lineage, rejected, proposals, blocks, comparisons = [], [], [], [], [], []
    runs = set()
    charges = []

    def evaluate(plan, generation, options, incumbent):
        _checkpoint(fence)
        anchor = digest(plan)
        cells, controls, grading = observe(plan, generation)
        _checkpoint(fence)
        rows = list(cells)
        ev.validate(plan, anchor, rows)
        require(runs.isdisjoint(r["run"] for r in rows), "reusedRun")
        runs.update(r["run"] for r in rows)
        charges.append(ev.money(grading))
        sends = [s for row in rows for s in row["sends"]]
        complete = all(r["reconciled"] and r["outcome"] not in ("unattempted", "inconclusive") for r in rows)
        charges.append(_sum([ev.money(s["usd"]) for s in sends]) if complete else None)
        block = dict(generation=generation, split=plan["split"], manifest=anchor,
                     assigned=len(rows), attempted=sum(r["outcome"] != "unattempted" for r in rows),
                     calls=len(sends), tokens=_sum([s["tokens"] for s in sends]) if complete else None,
                     observedTokens=sum(s["tokens"] or 0 for s in sends), gradingUsd=grading,
                     evaluationUsd=None if charges[-1] is None else str(charges[-1]))
        blocks.append(block)
        winners = []
        for choice in options:
            # Assignments are shared by all six arms. Never rebind a row or run a new trial for each comparison.
            score = ev.score_validated(dict(plan, incumbent=incumbent, candidate=choice), anchor,
                                       rows, controls, None, grading, comparisons=spec["comparisons"])
            arm = score["overall"]["arms"][choice]
            ordinary = score["overall"]["ordinary"]
            block["arms"] = score["overall"]["arms"]
            decision = score["decision"]
            if choice in ("combined", "guarded") and not arm["hits"]:
                decision = "fail"
                score["reasons"].append("guardNeverHit")
            patch = resolve(menu(incumbent, []), choice)
            item = dict(generation=generation, split=plan["split"], choice=choice, parent=graphs[incumbent],
                        patch=core_digest("patch", patch), revision=graphs[choice], decision=decision,
                        reasons=score["reasons"], ordinary=ordinary, incumbent=score["overall"]["incumbent"],
                        critical={k: [v["ordinary"], v["incumbent"]] for k,v in score["critical"].items()})
            comparisons.append(item)
            if decision == "pass":
                winners.append(item)
            else:
                rejected.append(dict(generation=generation, choice=choice, reason=score["reasons"][-1]))
        winners.sort(key=lambda x: (-x["ordinary"]["lowerSaving"], -x["ordinary"]["lowerCompletion"],
                                    x["revision"]))
        for other in winners[1:]:
            rejected.append(dict(generation=generation, choice=other["choice"], reason="lowerRank"))
        return winners[0] if winners else None

    champion = None
    for generation in range(1, spec["rounds"]+1):
        _checkpoint(fence)
        request = menu(parent, feedback)
        reply = propose(request)
        _checkpoint(fence)
        proposals.append(dict(generation=generation, parent=graphs[parent], calls=reply["calls"],
                              tokens=reply["tokens"], usd=reply["usd"]))
        charges.append(ev.money(reply["usd"]))
        if reply["tokens"] is None:
            rejected.append(dict(generation=generation, reason="missingProposalUsage"))
            break
        choices = reply["choices"]
        if type(choices) is not list or len(choices) > 4:
            rejected.append(dict(generation=generation, reason="invalidProposal"))
            break
        accepted = []
        for choice in choices:
            try:
                resolve(request, choice)
                require(choice not in accepted, "duplicateProposal")
                accepted.append(choice)
            except ValueError as error:
                reason = str(error)
                entry = dict(generation=generation, reason=reason)
                if reason == "missingGuard":
                    entry["patch"] = core_digest("patch", catalogue()["options"][parent]["redirect"])
                rejected.append(entry)
        if not accepted:
            if not choices:
                reason = "invalidProposal" if reply.get("invalid") else "abstained"
                rejected.append(dict(generation=generation, reason=reason))
            break
        best = evaluate(spec["search"], generation, accepted, parent)
        if not best:
            break
        champion = best
        parent = best["choice"]
        lineage.append(parent)
        if parent == "combined":
            break
        feedback = [dict(choice=x["choice"], decision=x["decision"])
                    for x in comparisons if x["generation"] == generation]

    # Freeze exactly one survivor before opening the holdout. No runner-up or later proposal.
    finalist = None
    shortlist = digest([pin, lineage, champion])
    volume = None
    if champion and spec["validation"]:
        previous = lineage[-2] if len(lineage) > 1 else "baseline"
        verified = evaluate(spec["validation"], len(blocks)+1, [parent], previous)
        if verified:
            finalist = dict(choice=parent, graph=catalogue()["graphs"][parent], parent=graphs[previous],
                            revision=graphs[parent], patch=verified["patch"], shortlist=shortlist,
                            environment=spec["search"]["environment"], workload=spec["search"]["catalog"],
                            scoring=spec["search"]["policy"], validation=blocks[-1]["manifest"])
            arms = blocks[-1]["arms"]
            prices = [ev.money(arms[a]["usd"]) for a in ("ordinary", parent)]
            if None not in charges + prices and prices[0] > prices[1]:
                volume = math.ceil(sum(charges) * arms[parent]["assigned"] / (prices[0]-prices[1]))
    _checkpoint(fence)
    require(pin == digest(spec), "experimentChanged")
    return dict(version=1, experiment=pin, parent=parent, lineage=lineage, shortlist=shortlist,
                outcome="inactive" if finalist else "noSelection", finalist=finalist,
                proposals=proposals, comparisons=comparisons, blocks=blocks, rejections=rejected,
                proposalCalls=sum(r["calls"] for r in proposals),
                proposalTokens=_sum([r["tokens"] for r in proposals]),
                attempted=sum(b["attempted"] for b in blocks),
                evaluationCalls=sum(b["calls"] for b in blocks),
                evaluationTokens=_sum([b["tokens"] for b in blocks]),
                totalUsd=None if None in charges else str(sum(charges, Decimal())),
                breakEvenTasks=volume)


def handoff(result, receipt, spec, current_parent):
    """The receipt and current parent come from the independent qualification owner."""
    require(digest(result) == receipt and result["experiment"] == digest(spec)
            and result["outcome"] == "inactive", "invalidSeal")
    candidate = result["finalist"]
    require(candidate["parent"] == current_parent and candidate["graph"] == catalogue()["graphs"][candidate["choice"]]
            and candidate["revision"] == core_digest("revision", candidate["graph"])
            and candidate["environment"] == spec["search"]["environment"]
            and candidate["workload"] == spec["search"]["catalog"]
            and candidate["validation"] == digest(spec["validation"])
            and candidate["scoring"] == digest(ev.policy()), "staleFinalist")
    return candidate
