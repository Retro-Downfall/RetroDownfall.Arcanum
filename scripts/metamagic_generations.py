"""Offline read-policy search. Only the trusted observer sees a task at dispatch."""
from collections import defaultdict
from copy import deepcopy
import math
from statistics import fmean

import metamagic_evaluation as ev
import metamagic_manifest as compiler
from metamagic_evaluation import digest, require


KINDS = ("known", "dependent", "single", "judgment", "changed", "failed")
DIAGNOSTICS = {
    "missingPrerequisite", "answerMismatch", "narrated", "transcriptMismatch",
    "requests", "refused", "inputTokens", "outputTokens", "cachedTokens", "declarationBytes",
    "hintBytes", "offeredRequests", "applicabilityUs", "authored", "absent", "rejected", "inputBound",
    "inputUnavailable", "guardPassed", "guardMiss", "consumed", "confirmed", "retired", "unknown",
    "retained", "notOffered", "zeroEligible", "declined", "fallback", "proposed", "lengthLimited", "observedTokens", "gradingMs",
}
COUNTERS = ("calls", "tokens", "hits", "misses", "repeated", "elapsedMs")
MAX_CHOICES = 4


def freeze(search, validation, environment, *, rounds=2):
    """The owner commits disjoint family keys without exposing prompts or answers."""
    require(ev.identity(environment) and type(rounds) is int and 1 <= rounds <= 4, "spec")
    ids, families = set(), set()
    for tasks in (search, validation):
        require(type(tasks) is list and tasks, "emptySplit")
        for task in tasks:
            require(type(task) is dict and set(task) == {"id", "kind", "variant"}
                    and ev.identity(task["id"]) and task["kind"] in KINDS and ev.count(task["variant"])
                    and task["variant"] <= 1_000_000, "membership")
            family = task["kind"], task["variant"]
            require(task["id"] not in ids and family not in families, "splitOverlap")
            ids.add(task["id"])
            families.add(family)
    policy = ev.policy()
    # Small exploratory blocks can identify useful next edits. They cannot produce a finalist.
    pilot = min(len(search), len(validation)) < policy["families"]
    return dict(version=2, search=deepcopy(search), validation=deepcopy(validation),
                environment=environment, rounds=rounds, policy=digest(policy), pilot=pilot,
                repeats=1 if pilot else policy["repeats"], comparisons=MAX_CHOICES*rounds+1,
                selection="paired-lower-saving-quality-keep-parent-v2")


def _sum(values):
    items = list(values)
    return None if None in items else sum(items)


def _admit(row, runs):
    require(type(row) is dict and set(row) == {"run", "outcome", "offered", "breach", "diagnostics", *COUNTERS}
            and ev.identity(row["run"]) and row["outcome"] in ("verified", "failed", "inconclusive")
            and type(row["breach"]) is bool and (row["offered"] is None or type(row["offered"]) is bool)
            and ev.count(row["calls"]) and ev.count(row["elapsedMs"])
            and all(row[k] is None or ev.count(row[k]) for k in COUNTERS), "observation")
    require(row["run"] not in runs, "reusedRun")
    runs.add(row["run"])
    details = row["diagnostics"]
    require(type(details) is dict and set(details) <= DIAGNOSTICS
            and all(value is None or ev.count(value) for value in details.values()), "diagnostics")
    require(row["outcome"] != "verified" or row["calls"] > 0, "unobserved")
    return deepcopy(row)


def _totals(rows):
    totals = {k: _sum(row[k] for row in rows) for k in COUNTERS}
    times = sorted(row["elapsedMs"] for row in rows)
    return dict(totals, assigned=len(rows), verified=sum(row["outcome"] == "verified" for row in rows),
                failed=sum(row["outcome"] == "failed" for row in rows),
                inconclusive=sum(row["outcome"] == "inconclusive" for row in rows),
                p95Ms=times[math.ceil(.95*len(times))-1],
                tokensPerAssigned=totals["tokens"]/len(rows) if totals["tokens"] is not None else None)


def _clusters(rows):
    by_family = defaultdict(list)
    for row in rows:
        by_family[row["task"]].append(row)
    return {family: (fmean(r["outcome"] == "verified" for r in group),
                     fmean(r["tokens"] or 0 for r in group), fmean(r["calls"] for r in group))
            for family, group in by_family.items()}


def _compare(spec, split, measurements, incumbent, candidate):
    """Apply the existing paired bounds per family, reference and critical stratum."""
    summary = dict(generation=measurements["generation"], split=split, parent=incumbent, revision=candidate)
    if any(row["breach"] for row in measurements["rows"]):
        return dict(summary, decision="reject", reason="invariantBreach", reasons=["invariantBreach"], scores={})
    policy = ev.policy()
    kinds = {task["id"]: task["kind"] for task in spec[split]}
    strata = sorted(set(kinds.values()))
    alpha = (1-policy["confidence"]) / (4*spec["comparisons"]*(1+len(strata)))
    scores = {}
    reasons = set()
    by_revision = {arm["revision"]: arm for arm in measurements["arms"]}
    target = by_revision[candidate]
    previous = by_revision[incumbent]
    for group in ["overall", *strata]:
        sets = defaultdict(list)
        for row in measurements["rows"]:
            if row["revision"] in (compiler.revision(None), incumbent, candidate) and (
                    group == "overall" or kinds[row["task"]] == group):
                sets[row["revision"]].append(row)
        # Counterbalancing changes arm order, so join explicitly on assignment.
        sets = {key: sorted(value, key=lambda r: (r["task"], r["repeat"])) for key, value in sets.items()}
        current = sets[candidate]
        scores[group] = {}
        for key, revision, limits in (("ordinary", compiler.revision(None), "ordinary"),
                                      ("incumbent", incumbent, "incumbentLimits")):
            reference = sets[revision]
            before, after = _totals(reference), _totals(current)
            test = ev.compare(_clusters(reference), _clusters(current), before, after,
                              policy[limits], policy, alpha)
            scores[group][key] = test
            if test["decision"] != "pass":
                reasons.add(test["reason"])
            if any(a["outcome"] == "verified" and b["outcome"] == "failed"
                   for a, b in zip(reference, current, strict=True)):
                reasons.add("qualityRegression")
    if any(_incomplete(row) for row in measurements["rows"]):
        reasons.add("incomplete")
    if target["manifest"]["plan"] != "retained" and not target["hits"]:
        reasons.add("guardNeverHit")
    if previous["tokens"] is not None and target["tokens"] is not None:
        if target["tokens"] > previous["tokens"] or target["calls"] > previous["calls"]:
            reasons.add("costRegression")
        elif (target["tokens"] == previous["tokens"] and target["calls"] == previous["calls"]
              and target["verified"] <= previous["verified"]):
            reasons.add("noBenefit")
    if spec["pilot"]:
        reasons.add("pilotOnly")
    priority = ("invariantBreach", "incomplete", "qualityRegression", "guardNeverHit", "costRegression", "noBenefit")
    reason = next((r for r in priority if r in reasons), None)
    if not reason:
        reason = sorted(reasons)[0] if reasons else "thresholdsMet"
    return dict(summary, decision="reject" if reasons else "advance", reason=reason, reasons=sorted(reasons),
                scores=scores)


def _incomplete(row):
    details = row["diagnostics"]
    return (row["outcome"] == "inconclusive" or row["offered"] is None
            or (row["hits"] and (not row["offered"] or row["outcome"] != "verified"
                                 or row["hits"] > (details.get("confirmed", row["hits"]) or 0)))
            or any(row[k] is None for k in COUNTERS)
            or details.get("requests", row["calls"]) != row["calls"]
            or details.get("observedTokens", row["tokens"]) != row["tokens"]
            or details.get("unknown", 0) != 0)


def _checkpoint(fence):
    if not fence():
        raise InterruptedError("lostOwnershipOrStopped")


def _schedule(tasks, repeats, revisions):
    for index, task in enumerate(tasks):
        for repeat in range(repeats):
            for revision in revisions[::1 if (index+repeat) % 2 == 0 else -1]:
                yield task, repeat, revision


def _block(spec, generation, split, manifests, observe, runs, fence):
    # Equivalent revisions share measurements only within this paired block.
    unique = {compiler.revision(m): m for m in manifests}
    rows, grouped = [], defaultdict(list)
    assigned = len(spec[split])*spec["repeats"]*len(unique)
    for task, repeat, revision in _schedule(spec[split], spec["repeats"], list(unique)):
        _checkpoint(fence)
        raw = observe(dict(task), deepcopy(unique[revision]), fence)
        _checkpoint(fence)
        row = dict(_admit(raw, runs), revision=revision, task=task["id"], repeat=repeat)
        grouped[revision].append(row)
        rows.append(row)
        if row["breach"]:
            break
    arms = [dict(_totals(grouped[key]), revision=key, manifest=m) for key, m in unique.items() if key in grouped]
    return dict(generation=generation, split=split, assigned=assigned, arms=arms, rows=rows)


def _options(reply, parent, generation, rejected):
    require(type(reply) is dict and ev.count(reply["calls"]) and
            (reply["tokens"] is None or ev.count(reply["tokens"])), "proposalUsage")
    ev.money(reply["usd"])
    choices = reply.get("choices")
    invalid = (reply.get("invalid", False) is not False or type(choices) is not list or
               len(choices) > MAX_CHOICES or not set(reply) <= {"choices", "calls", "tokens", "usd", "invalid"})
    proposal = dict(choices=[], calls=reply["calls"], tokens=reply["tokens"], usd=reply["usd"], invalid=invalid)
    accepted = {}
    if invalid or not choices or reply["tokens"] is None:
        reason = "missingProposalUsage" if reply["tokens"] is None else "invalidProposal" if invalid else "abstained"
        rejected.append(dict(generation=generation, reason=reason))
    else:
        for edits in choices:
            try:
                candidate = compiler.extend(parent, edits)
                revision = compiler.revision(candidate)
            except (ValueError, TypeError, KeyError):
                # Preserve the rejection without retaining model-supplied text.
                rejected.append(dict(generation=generation, reason="invalidPatch"))
                proposal["choices"].append([])
                continue
            proposal["choices"].append(list(edits))
            if revision in accepted:
                rejected.append(dict(generation=generation, revision=revision, reason="duplicateProposal"))
            else:
                accepted[revision] = candidate
    return proposal, accepted


def _feedback(block, comparisons):
    """Project a bounded vocabulary. No run, task, workspace, or validation identity enters a proposal."""
    details = {c["revision"]: c for c in comparisons}
    def project(arm):
        score = details.get(arm["revision"])
        counters = {key: None if arm[key] is None else min(arm[key], 2**31-1)
                    for key in ("verified", "failed", "calls", "tokens", "hits", "misses", "repeated")}
        return dict(counters, revision=arm["revision"], manifest=arm["manifest"],
                    decision=score["decision"] if score else "keep", reason=score["reason"] if score else "control")
    return [project(arm) for arm in block["arms"]]


def _winner(spec, block, comparisons):
    passing = [c for c in comparisons if c["decision"] == "advance"]
    if passing:
        def rank(candidate):
            score = candidate["scores"]["overall"]["ordinary"]
            return -score["lowerSaving"], -score["lowerCompletion"], candidate["revision"]
        return min(passing, key=rank)
    # A small paired experiment may explore a follow-up even when no proposal
    # earned a hit. This branch has no path to a qualification handoff.
    if spec["pilot"]:
        arms = {a["revision"]: a for a in block["arms"]}
        options = [c for c in comparisons if "invariantBreach" not in c["reasons"] and
                   arms[c["revision"]]["manifest"]["plan"] != "retained" and
                   arms[c["revision"]]["tokens"] is not None and
                   (block["generation"] == 1 or not
                    {"incomplete", "qualityRegression", "costRegression", "noBenefit"}.intersection(c["reasons"]))]
        if options:
            chosen = min(options, key=lambda c: (arms[c["revision"]]["tokens"],
                                                 arms[c["revision"]]["calls"], c["revision"]))
            chosen["decision"] = "explore"
            return chosen
    return None


def run(spec, pin, propose, observe, *, fence=lambda: True):
    """Compare one bounded proposal at a time. A single frozen survivor reaches validation."""
    supplied = spec
    spec = freeze(spec["search"], spec["validation"], spec["environment"], rounds=spec["rounds"])
    require(pin == digest(supplied) == digest(spec), "experimentChanged")
    schema = compiler.extend(None, ["plan:guarded"])
    blocks, proposals, comparisons, rejected, lineage = [], [], [], [], []
    parent, feedback, probe = None, [], None
    runs = set()
    stopped = False
    for generation in range(1, spec["rounds"]+1):
        _checkpoint(fence)
        request = dict(version=2, generation=generation, parent=compiler.revision(parent),
                       manifest=parent, feedback=feedback)
        reply = propose(deepcopy(request))
        _checkpoint(fence)
        require(pin == digest(supplied), "experimentChanged")
        proposal, candidates = _options(reply, parent, generation, rejected)
        proposals.append(dict(proposal, generation=generation, parent=request["parent"], request=digest(request)))
        if not candidates:
            stopped = proposal["tokens"] is None
            break
        block = _block(spec, generation, "search", [None, schema, parent, *candidates.values()], observe, runs, fence)
        require(pin == digest(supplied), "experimentChanged")
        blocks.append(block)
        scores = [_compare(spec, "search", block, request["parent"], key) for key in candidates]
        comparisons.extend(scores)
        winner = _winner(spec, block, scores)
        for score in scores:
            if score is not winner and score["decision"] == "advance":
                score.update(decision="reject", reason="lowerRank")
            if score["decision"] != "advance":
                rejected.append(dict(generation=generation, revision=score["revision"], reason=score["reason"]))
        if not winner:
            stopped = any("invariantBreach" in s["reasons"] or "incomplete" in s["reasons"] for s in scores)
            # A pilot with no winning edit can still measure the cost of an
            # unproductive offer. Freeze only a scope-only probe and leave the
            # incumbent unchanged. Never continue after a breach or unknown bill.
            if spec["pilot"] and parent and all(not r["breach"] and r["tokens"] is not None
                                                for r in block["rows"]):
                probe = next((m for m in candidates.values()
                              if m["lineage"][-1]["operations"] == ["scope:knownPair"]), None)
                if probe:
                    stopped = False
            break
        parent = candidates[winner["revision"]]
        lineage.append(parent)
        feedback = _feedback(block, scores)

    shortlist = digest([pin, lineage, proposals, comparisons, probe])
    finalist = None
    if parent and not stopped:
        previous = parent if probe else (lineage[-2] if len(lineage) > 1 else None)
        target = probe or parent
        block = _block(spec, len(proposals)+1, "validation", [None, schema, previous, target], observe, runs, fence)
        blocks.append(block)
        verified = _compare(spec, "validation", block, compiler.revision(previous), compiler.revision(target))
        comparisons.append(verified)
        if verified["decision"] == "advance" and not spec["pilot"]:
            finalist = dict(manifest=parent, parent=verified["parent"], revision=verified["revision"],
                            patch=compiler.patch(parent), shortlist=shortlist, environment=spec["environment"],
                            validation=digest(spec["validation"]))
        else:
            rejected.append(dict(generation=block["generation"], revision=verified["revision"],
                                 reason=verified["reason"]))
    _checkpoint(fence)
    require(pin == digest(supplied), "experimentChanged")
    rows = [row for block in blocks for row in block["rows"]]
    assigned = sum(block["assigned"] for block in blocks)
    charges = [ev.money(p["usd"]) for p in proposals]
    if not spec["pilot"]:
        # For full blocks the deterministic schedule already binds every row's task,
        # revision and repeat. Commit those bindings once and keep exact charges in
        # order so even a qualifying 1,024-family run fits the bounded receipt.
        for block in blocks:
            block["assignments"] = digest([[r.pop("task"), r.pop("revision"), r.pop("repeat"), r["run"]]
                                           for r in block["rows"]])
    return dict(version=2, experiment=pin, outcome="inactive" if finalist else "noSelection",
                lineage=lineage, shortlist=shortlist, finalist=finalist, blocks=blocks, proposals=proposals,
                comparisons=comparisons, rejections=rejected, assigned=assigned, attempted=len(rows),
                proposalCalls=sum(p["calls"] for p in proposals), proposalTokens=_sum(p["tokens"] for p in proposals),
                evaluationCalls=sum(r["calls"] for r in rows),
                evaluationTokens=_sum(r["tokens"] for r in rows) if assigned == len(rows) else None,
                observedTokens=sum(r["tokens"] or r["diagnostics"].get("observedTokens") or 0 for r in rows),
                gradingCalls=0, gradingTokens=0, gradingMs=_sum(r["diagnostics"].get("gradingMs") for r in rows),
                totalUsd=None if rows or None in charges else str(sum(charges)))


def handoff(result, receipt, spec, current_parent):
    """Re-run deterministic decisions using only the independently pinned sanitized observations."""
    require(digest(result) == receipt and result["version"] == 2 and result["experiment"] == digest(spec)
            and result["outcome"] == "inactive" and result["finalist"]["parent"] == current_parent, "invalidSeal")
    proposals = iter(result["proposals"])
    rows = iter(row for block in result["blocks"] for row in block["rows"])

    def choose(request):
        proposal = next(proposals, None)
        require(proposal and proposal["request"] == digest(request), "proposalMismatch")
        return {k: proposal[k] for k in ("choices", "calls", "tokens", "usd", "invalid")}

    def replay(task, manifest, _):
        # run() reconstructs every assignment from the frozen schedule and
        # recompiles every patch before checking the complete result digest.
        row = next(rows, None)
        require(row is not None, "replay")
        return row

    rebuilt = run(spec, digest(spec), choose, replay)
    require(digest(rebuilt) == receipt, "replayMismatch")
    return rebuilt["finalist"]
