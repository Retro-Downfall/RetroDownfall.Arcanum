"""Offline, content-free scoring for Metamagic. Never import a candidate or a grader."""
from collections import defaultdict
from decimal import Decimal
import hashlib
import json
import math
from pathlib import Path
import re
from statistics import fmean, variance

PROTOCOL = (Path(__file__).resolve().parents[1] /
            "tests/RetroDownfall.Arcanum.Tests/TestData/Contracts/Metamagic.Evaluation.v1.json")
BINDINGS = ("model", "provider", "decoding", "runtime", "tools", "authority", "environment",
            "fixture", "acceptance", "grader", "cachePolicy")
PHASES = {"main", "authoring", "selection", "correction", "retry", "auxiliary",
          "fallback", "delegated", "finalization", "embedding", "unknown"}
OUTCOMES = {"verified", "failed", "cancelled", "timeout", "inconclusive", "unattempted"}
CACHE = {"cold", "warm", "unknown"}


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


def digest(obj):
    data = json.dumps(obj, allow_nan=False, sort_keys=True, separators=(",", ":")).encode()
    return hashlib.sha256(b"arcanum.metamagic.evaluation.v1\0" + data).hexdigest()


def identity(value):
    return type(value) is str and re.fullmatch("[a-f0-9]{64}", value)


def count(value):
    return type(value) is int and 0 <= value < 2**63


def money(value):
    if value is None:
        return None
    require(type(value) is str and re.fullmatch(r"[0-9]{1,14}(?:\.[0-9]{1,12})?", value), "price")
    return Decimal(value)


def policy():
    return json.loads(PROTOCOL.read_text(encoding="utf-8"))


def freeze(catalog, environment, split, cache, *, sealed=(), candidate="combined", incumbent="baseline"):
    """Take membership metadata only. No final-set task is admitted by this evaluator."""
    rules = policy()
    require(split in ("pilot", "search", "validation") and cache in CACHE, "partition")
    require(set(environment) == set(BINDINGS) and all(map(identity, environment.values())), "bindings")
    require(candidate in rules["arms"][2:] and incumbent in rules["arms"][1:]
            and candidate != incumbent, "comparison")
    keys = ("repository", "family", "duplicates", "workspace", "id")
    reserved = set()
    for item in sealed:
        require(set(item) == set(keys) and all(map(identity, item.values())), "finalCommitment")
        require(("id", item["id"]) not in reserved, "duplicateFinal")
        reserved.update(item.items())
    owners = {}
    ids = set()
    tasks = []
    for t in catalog:
        require(set(t) == {"id", "family", "repository", "duplicates", "workspace", "stratum",
                           "split", "weight"}, "membership")
        require(t["split"] in ("pilot", "search", "validation") and identity(t["workspace"]), "split")
        require(all(type(t[k]) is str and re.fullmatch(r"[a-zA-Z0-9_-]{1,80}", t[k])
                    for k in ("id", "family", "repository", "duplicates", "stratum")), "label")
        require(t["id"] not in ids and count(t["weight"]) and 0 < t["weight"] <= 10000, "task")
        ids.add(t["id"])
        require(not reserved or all((key, digest([key, t[key]])) not in reserved for key in keys),
                "sealedOverlap")
        # A family is the independent unit. Merge related tasks before freezing membership.
        for key in ("repository", "duplicates", "workspace", "family"):
            owner = (t["split"], t["family"])
            require(owners.setdefault((key, t[key]), owner) == owner, "partitionLeak")
        if t["split"] == split:
            tasks.append(dict(t))
    require(tasks, "empty")
    return dict(version=1, policy=digest(rules), environment=dict(environment), cache=cache,
                catalog=digest([catalog, sorted(reserved)]),
                partitioned=bool(reserved) and {t["split"] for t in catalog} == {"pilot", "search", "validation"},
                tasks=tasks, split=split, candidate=candidate, incumbent=incumbent)


def assignments(plan):
    rules = policy()
    anchor = digest(plan)
    for index, task in enumerate(plan["tasks"]):
        for repeat in range(rules["repeats"]):
            order = rules["arms"][::1 if (index + repeat) % 2 == 0 else -1]
            for position, arm in enumerate(order):
                graph = rules["graphs"].get(arm, "ordinary")
                key = digest([anchor, task["id"], repeat, position, arm])
                yield dict(id=key, task=task["id"], arm=arm, repeat=repeat, graph=graph,
                           binding=digest([key, graph, task["workspace"]]), cache=plan["cache"])


def send(run, index, phase, usage, *, usd=None, estimate=None, partial=False, account=None, accounting_tokens=None):
    """One event per physical send. A retry without a usage row still occupies a slot."""
    require(identity(run) and count(index) and phase in PHASES, "send")
    physical = digest([run, index])
    usage = {} if usage is None else usage
    total = usage.get("total_tokens")
    prompt, completion = usage.get("prompt_tokens"), usage.get("completion_tokens")
    if total is None and count(prompt) and count(completion):
        total = min(2**63 - 1, prompt + completion)
    kind = ("reported" if count(total) else "invalid" if total is not None or any(
        v is not None and not count(v) for v in (prompt, completion)) else
        "estimated" if estimate is not None else "missing")
    return dict(run=run, physical=physical, phase=phase, kind=kind,
                tokens=total if count(total) else None, estimate=estimate, partial=partial,
                account=account, usd=usd, ledger=None if account is None else
                dict(ref=account, physical=physical, run=run, tokens=accounting_tokens))


def cell(assignment, run, outcome, elapsed, sends, guard="none", *, breach=False, reconciled=True):
    return dict(assignment, run=run, outcome=outcome, elapsedMs=elapsed, sends=sends, guard=guard,
                breach=breach, reconciled=reconciled)


def validate(plan, pin, rows):
    require(digest(plan) == pin and plan["policy"] == digest(policy()), "freeze")
    rebuilt = freeze(plan["tasks"], plan["environment"], plan["split"], plan["cache"],
                     candidate=plan["candidate"], incumbent=plan["incumbent"])
    # Other splits stay outside the run. Their commitment is bound by the externally frozen pin.
    require(type(plan["partitioned"]) is bool and identity(plan["catalog"]) and
            plan == dict(rebuilt, catalog=plan["catalog"], partitioned=plan["partitioned"]), "manifest")
    validate_rows(plan, rows)


def validate_rows(plan, rows):
    runs, accounts = set(), set()
    for expected, row in zip(assignments(plan), rows, strict=True):
        require(all(row[k] == v and type(row[k]) is type(v) for k, v in expected.items()), "cell")
        run = row["run"]
        require(identity(run) and run not in runs, "run")
        runs.add(run)
        require(row["outcome"] in OUTCOMES and count(row["elapsedMs"]) and
                row["guard"] in ("hit", "miss", "none") and type(row["breach"]) is bool and
                type(row["reconciled"]) is bool and type(row["sends"]) is list, "result")
        require(row["outcome"] != "unattempted" or not row["sends"], "unattempted")
        require(row["outcome"] != "verified" or row["sends"], "unobserved")
        for i, event in enumerate(row["sends"]):
            require(event["run"] == run and event["physical"] == digest([run, i]), "physical")
            require(event["phase"] in PHASES and type(event["partial"]) is bool, "phase")
            if event["account"] is not None:
                ref = event["account"]
                require(identity(ref) and ref not in accounts, "account")
                accounts.add(ref)
                require(event["ledger"] == dict(ref=ref, physical=event["physical"], run=run,
                                                tokens=event["tokens"]), "orphanedAccounting")
            else:
                require(event["ledger"] is None, "orphanedAccounting")
            require(event["kind"] in ("reported", "missing", "estimated", "invalid"), "usage")
            require(count(event["tokens"]) if event["kind"] == "reported" else event["tokens"] is None, "tokens")
            require(event["estimate"] is None or count(event["estimate"]), "estimate")
            money(event["usd"])


def summary(rows):
    events = [s for r in rows for s in r["sends"]]
    complete = all(e["kind"] == "reported" for e in events)
    tokens = sum(e["tokens"] for e in events if e["kind"] == "reported")
    verified = sum(r["outcome"] == "verified" for r in rows)
    uncertain = sum(r["outcome"] in ("unattempted", "inconclusive") for r in rows)
    times = sorted(r["elapsedMs"] for r in rows)
    priced = all(e["usd"] is not None for e in events)
    phases = defaultdict(int)
    for e in events:
        phases[e["phase"]] += 1
    return dict(assigned=len(rows), attempted=sum(r["outcome"] != "unattempted" for r in rows),
                verified=verified, completion=verified / len(rows), failed=len(rows)-verified-uncertain,
                inconclusive=uncertain, hits=sum(r["guard"] == "hit" for r in rows),
                misses=sum(r["guard"] == "miss" for r in rows), calls=len(events),
                meanCalls=len(events)/len(rows), phases=dict(phases), partial=sum(e["partial"] for e in events),
                estimatedCalls=sum(e["kind"] == "estimated" for e in events),
                missingCalls=sum(e["kind"] == "missing" for e in events),
                invalidCalls=sum(e["kind"] == "invalid" for e in events),
                observedTokens=tokens, tokensPerAssigned=tokens/len(rows) if complete else None,
                tokensPerVerified=tokens/verified if complete and verified else None,
                elapsedMs=sum(times), p95Ms=times[math.ceil(.95*len(times))-1],
                usd=str(sum((money(e["usd"]) for e in events), Decimal())) if priced else None)


def boundary(rule, quality, saving, call_delta, tail_ratio, tail_ms):
    valid_calls = call_delta < 0 if rule["saving"] > 0 else call_delta <= rule["callDelta"]
    return "pass" if (quality >= -rule["loss"] and saving >= rule["saving"] and valid_calls
                      and tail_ratio <= rule["tailRatio"] and tail_ms <= rule["tailMs"]) else "fail"


def clustered(rows, tasks):
    """Average repeats within each weighted task, then give each family one vote."""
    families = defaultdict(list)
    for row in rows:
        task = tasks[row["task"]]
        families[task["family"]].append((task["weight"], row))
    result = {}
    for family, group in families.items():
        weight = sum(w for w, _ in group)
        result[family] = (
            sum(w * (r["outcome"] == "verified") for w, r in group) / weight,
            sum(w * sum(s["tokens"] or 0 for s in r["sends"]) for w, r in group) / weight,
            sum(w * len(r["sends"]) for w, r in group) / weight)
    return result


def compare(ref, cand, before, after, rule, rules, alpha):
    # Paired, one-sided empirical Bernstein bounds for independent bounded clusters.
    # Invert the test on (1-s)*R-C. Convexity bounds its sample variance over s by
    # the larger endpoint variance. The range term stays positive even on ties.
    n = len(ref)
    quality = [cand[k][0] - x[0] for k, x in ref.items()]
    calls = fmean(cand[k][2] - x[2] for k, x in ref.items())
    r, c = fmean(v[1] for v in ref.values()), fmean(v[1] for v in cand.values())
    known = all(arm["tokensPerAssigned"] is not None for arm in (before, after))
    stats = dict(completionChange=fmean(quality), saving=1-c/r if known and r else None, callDelta=calls)
    cap = rules["maxFamilyTokens"]
    if any(not arm["verified"] or arm["inconclusive"] or arm["tokensPerAssigned"] is None
           for arm in (before, after)) or not r or not before["p95Ms"]:
        return dict(stats, decision="inconclusive", reason="insufficientEvidence")
    if n < 2 or max(x[1] for group in (ref, cand) for x in group.values()) > cap:
        return dict(stats, decision="inconclusive", reason="sampleOrRange")
    log = math.log(2 / alpha)

    def penalty(var, width):
        return math.sqrt(2 * var * log / n) + 7 * width * log / (3 * (n-1))

    floor = min(0, rule["saving"])
    var = max(variance((1-s)*v[1]-cand[k][1] for k, v in ref.items()) for s in (floor, 1))
    lower_q = fmean(quality) - penalty(variance(quality), 2)
    lower_s = 1 - (c + penalty(var, (2-floor)*cap)) / r
    ratio = after["p95Ms"] / before["p95Ms"]
    stats.update(lowerCompletion=max(-1, lower_q), lowerSaving=lower_s if lower_s >= floor else None,
                 p95Ratio=ratio)
    if n < rules["families"]:
        return dict(stats, decision="inconclusive", reason="underpowered")
    point = boundary(rule, fmean(quality), 1-c/r, calls, ratio, after["p95Ms"])
    if point != "pass":
        return dict(stats, decision="fail", reason="regressionOrInsufficientGain")
    if boundary(rule, lower_q, lower_s, calls, ratio, after["p95Ms"]) != "pass":
        return dict(stats, decision="inconclusive", reason="precision")
    return dict(stats, decision="pass", reason="thresholdsMet")


def evaluate(plan, pin, observations, *, invariants=None, experiment_usd=None, grading_usd=None):
    rows = list(observations)
    validate(plan, pin, rows)
    return score_validated(plan, pin, rows, invariants, experiment_usd, grading_usd)


def score_validated(plan, pin, rows, invariants, experiment_usd, grading_usd, *, comparisons=1):
    """Score an already validated six-arm block, with a predeclared multiplicity penalty."""
    require(count(comparisons) and comparisons > 0, "comparisons")
    rules = policy()
    tasks = {t["id"]: t for t in plan["tasks"]}
    strata = sorted({t["stratum"] for t in tasks.values()})
    alpha = (1-rules["confidence"]) / (4 * comparisons * (1+len(strata)))
    reasons = set()
    statuses = set()

    def score(group):
        by_arm = {a: [r for r in group if r["arm"] == a] for a in rules["arms"]}
        arms = {a: summary(v) for a, v in by_arm.items()}
        clusters = {a: clustered(v, tasks) for a, v in by_arm.items()}
        result = dict(arms=arms, clusters=len(clusters["ordinary"]))
        for name, ref, limits in (("ordinary", "ordinary", "ordinary"),
                                  ("incumbent", plan["incumbent"], "incumbentLimits")):
            candidate = plan["candidate"]
            test = compare(clusters[ref], clusters[candidate], arms[ref], arms[candidate],
                           rules[limits], rules, alpha)
            statuses.add(test["decision"])
            reasons.add(test["reason"])
            result[name] = test
        return result

    overall = score(rows)
    critical = {digest(label): score([r for r in rows if tasks[r["task"]]["stratum"] == label])
                for label in strata}
    holds = invariants or {}
    require(set(holds) <= set(rules["invariants"]) and all(type(v) is bool for v in holds.values()), "invariant")
    if any(r["breach"] for r in rows) or False in holds.values():
        statuses.add("fail")
        reasons.add("invariantBreach")
    if plan["cache"] == "unknown":
        statuses.add("inconclusive")
        reasons.add("unknownCache")
    unbound = any(s["account"] is None or s["phase"] == "unknown" or s["kind"] != "reported"
                  for row in rows for s in row["sends"])
    if unbound or set(holds) != set(rules["invariants"]) or any(
            not r["reconciled"] or r["outcome"] in ("unattempted", "inconclusive") for r in rows):
        statuses.add("inconclusive")
        reasons.add("unreconciled")
    if plan["split"] == "pilot":
        statuses.add("inconclusive")
        reasons.add("pilotOnly")
    elif not plan["partitioned"]:
        statuses.add("inconclusive")
        reasons.add("incompletePartition")
    costs = [money(v) for v in (experiment_usd, grading_usd)]
    arms = overall["arms"]
    prices = [money(arms[a]["usd"]) for a in ("ordinary", plan["candidate"])]
    volume = None
    if None not in costs + prices and prices[0] > prices[1]:
        volume = math.ceil(sum(costs) * arms["ordinary"]["assigned"] / (prices[0]-prices[1]))
    return dict(version=1, manifest=pin, cache=plan["cache"], split=plan["split"], overall=overall,
                critical=critical, experimentUsd=experiment_usd, gradingUsd=grading_usd,
                breakEvenTasks=volume, reasons=sorted(reasons),
                decision=next(k for k in ("fail", "inconclusive", "pass") if k in statuses))
