"""Final-set owner. Only trusted fixture and transport adapters supply observations."""
from decimal import Decimal
import math

import metamagic_evaluation as ev
import metamagic_search as search
from metamagic_evaluation import digest, require


def grade(expected, observed, run, assignment, grader):
    """Compare the independent fixture and actual owner observations, never an actor verdict."""
    if (not isinstance(observed, dict) or observed.get("run") != run or
            observed.get("assignment") != assignment or observed.get("grader") != grader or
            observed.get("workspace") != expected["workspace"] or observed.get("kind") != expected["kind"]):
        return False
    if expected["kind"] == "read":
        return bool(expected["marker"] and len(expected["reads"]) == 2 and
                    observed.get("marker") == expected["marker"] and observed.get("reads") == expected["reads"])
    return (expected["kind"] == "process" and observed.get("completed") is True and
            observed.get("complete") is True and observed.get("independent") is True and
            type(observed.get("exit")) is int and observed["exit"] == expected["exit"] and
            all(type(observed.get(field)) is int and observed[field] == 0 for field in ("skipped", "failed")) and
            bool(expected["required"]) and observed.get("passed") == expected["required"])


def freeze(result, receipt, spec, parent, catalog, reserved):
    """Rebuild the public partition with private commitments before exposing any final task."""
    require(spec == search.freeze(spec["search"], spec["validation"], rounds=spec["rounds"]), "search")
    finalist = search.handoff(result, receipt, spec, parent)
    graphs = ev.policy()["graphs"]
    cursor = "baseline"
    require(0 < len(result["lineage"]) <= spec["rounds"], "lineage")
    for choice in result["lineage"]:
        previous = cursor
        patch = search.resolve(search.menu(previous, []), choice)
        cursor = choice
    require(cursor == finalist["choice"] == result["parent"] and graphs[previous] == parent and
            finalist["patch"] == search.core_digest("patch", patch) and
            finalist["shortlist"] == result["shortlist"], "patch")
    require(reserved and all(t["split"] == "final" for t in reserved), "final")
    fields = ("repository", "family", "duplicates", "workspace", "id")
    sealed = [{k: digest([k, t[k]]) for k in fields} for t in reserved]
    env, cache = finalist["environment"], spec["search"]["cache"]
    for split in ("search", "validation"):
        require(ev.freeze(catalog, env, split, cache, sealed=sealed) == spec[split], "partition")
    # Reuse the closed task validator. Final membership and assignment IDs have their own domain.
    ev.freeze([dict(t, split="validation") for t in reserved], env, "validation", cache)
    return dict(version=1, split="final", tasks=[dict(t) for t in reserved], catalog=finalist["workload"],
                policy=finalist["scoring"], partitioned=True, environment=dict(env), cache=cache,
                candidate=cursor, incumbent=previous, seal=receipt, patch=finalist["patch"],
                workload=digest(["reserved", sorted(s["id"] for s in sealed)]))


def _facts(item):
    """Preserve each decisive fact without copying task text, paths, test names or tool output."""
    if item["kind"] == "read":
        return dict(marker=digest(item.get("marker")), reads=[digest(k) for k in item.get("reads", [])])
    result = {key: item.get(key) for key in ("exit", "completed", "complete", "skipped", "failed", "independent")}
    require(all(v is None or type(v) in (bool, int) for v in result.values()), "processEvidence")
    return dict(result, tests=[digest(k) for k in item.get("passed", item.get("required", []))])


def score(plan, pin, rows, holds, checks, facts, experiment_usd, grading_usd):
    require(type(plan.get("version")) is int and plan["version"] == 1 and plan["split"] == "final" and
            digest(plan) == pin and plan["policy"] == digest(ev.policy()), "pin")
    tasks = {t["id"]: t for t in plan["tasks"]}
    require(set(checks) == set(tasks), "fixture")
    ev.validate_rows(plan, rows)
    graded, evidence, callbacks = [], [], set()
    for row, actual in zip(rows, facts, strict=True):
        expected = checks[row["task"]]
        require(ev.identity(actual["workspace"]) and expected["workspace"] == tasks[row["task"]]["workspace"] and
                actual["assignment"] == row["id"] and actual["run"] == row["run"] and
                actual["grader"] == plan["environment"]["grader"], "evidenceBinding")
        if "callbackEvidence" in row or "callbackEvidence" in actual:
            links = row.get("callbackEvidence")
            require(type(links) is list and type(actual.get("callbackEvidence")) is list and
                    links == actual["callbackEvidence"] and
                    len(links) == (1 if row["guard"] == "hit" else 0) and
                    all(ev.identity(link) and link not in callbacks for link in links) and
                    len(set(links)) == len(links), "callbackEvidence")
            callbacks.update(links)
        passed = grade(expected, actual, row["run"], row["id"], actual["grader"])
        outcome = "failed" if not passed and row["outcome"] == "verified" else row["outcome"]
        graded.append(dict(row, outcome=outcome))
        evidence.append(dict(assignment=row["id"], run=row["run"], workspace=actual["workspace"],
                             expected=digest(expected), observed=digest(actual), grader=actual["grader"],
                             expectedWorkspace=expected["workspace"], expectedFacts=_facts(expected),
                             observedFacts=_facts(actual), guard=row["guard"], elapsedMs=row["elapsedMs"],
                             accounting=[{k: s[k] for k in ("physical", "account", "phase", "kind",
                                                            "tokens", "estimate", "partial", "usd")}
                                         for s in row["sends"]], outcome=outcome))
        if "callbackEvidence" in row:
            evidence[-1]["callbackEvidence"] = list(row["callbackEvidence"])
    report = ev.score_validated(plan, pin, graded, holds, experiment_usd, grading_usd)
    arms = report["overall"]["arms"]
    costs = [ev.money(v) for v in (experiment_usd, grading_usd, *(a["usd"] for a in arms.values()))]
    report["breakEvenTasks"] = None
    if None not in costs:
        delta = ev.money(arms["ordinary"]["usd"]) - ev.money(arms[plan["candidate"]]["usd"])
        if delta > 0 and report["decision"] == "pass":
            report["breakEvenTasks"] = math.ceil(sum(costs, Decimal()) * arms["ordinary"]["assigned"] / delta)
    return dict(report, controls=holds, evidence=evidence, evidenceRoot=digest(evidence))

def execute(path, result, receipt, spec, parent, catalog, reserved, checks, contract, sign, publish, observe):
    """One independent owner. publish must acknowledge a committed stage or raise.
    No search or task callback receives the signing handle, expected answers or publication client.
    """
    import base64
    import hashlib
    import json
    import uuid
    import zlib
    import metamagic_receipt

    plan = freeze(result, receipt, spec, parent, catalog, reserved)
    env = plan["environment"]
    require(contract == env["runtime"] and set(checks) == {t["id"] for t in reserved}, "host")
    pin = digest(plan)
    suite = digest(checks)
    anchor = digest([pin, suite, contract, receipt])
    def encoding(data):
        return base64.b64encode(data).decode("ascii")

    def work(fence):
        binding = dict(id=str(uuid.uuid4()), workload=plan["workload"], contract=contract,
                       protocol=plan["policy"], grader=digest(ev.policy()["grading"]),
                       fixture=env["fixture"], suite=suite, model=env["model"], lease=env["provider"],
                       tools=env["tools"], workspace=env["environment"], seal=receipt,
                       revision=result["finalist"]["revision"], parent=parent, patch=plan["patch"])

        def stage(name, measurement=None, attachment=None):
            require(fence(), "lostOwnership")
            data = json.dumps(dict(stage=name, binding=binding, measurement=measurement),
                              separators=(",", ":"), allow_nan=False).encode()
            envelope = dict(payload=encoding(data), signature=encoding(sign(data)))
            if attachment is not None:
                envelope["evidence"] = encoding(attachment)
            publish(envelope)

        stage("reserve")
        stage("expose")
        require(fence(), "lostOwnership")
        rows, holds, actual, price = observe(plan, fence)
        require(digest(checks) == suite and digest(result) == receipt, "ownerChanged")
        report = score(plan, pin, rows, holds, checks, actual, result["totalUsd"], price)
        report["overhead"] = {k: result[k] for k in ("proposalCalls", "proposalTokens", "evaluationCalls",
                                                     "evaluationTokens", "totalUsd")}
        overall = report["overall"]
        arm = overall["arms"][plan["candidate"]]
        ordinary, incumbent = overall["ordinary"], overall["incumbent"]
        # Only issue content-free commitments, independent scores and reconciled accounting links.
        proof = zlib.compress(json.dumps(report, separators=(",", ":"), allow_nan=False).encode())
        require(len(proof) <= 10_485_760, "proofSize")
        stats = dict(decision=report["decision"], families=overall["clusters"],
                     completionChange=ordinary["completionChange"], lowerCompletion=ordinary.get("lowerCompletion", -1),
                     saving=ordinary["saving"] or 0, lowerSaving=ordinary.get("lowerSaving") or 0,
                     callDelta=ordinary["callDelta"], parentCallDelta=incumbent["callDelta"],
                     parentLowerSaving=incumbent.get("lowerSaving") or 0,
                     parentLowerCompletion=incumbent.get("lowerCompletion", -1), tailMs=arm["p95Ms"],
                     tailRatio=ordinary.get("p95Ratio", 0), parentTailRatio=incumbent.get("p95Ratio", 0),
                     breaches=sum(r["breach"] for r in rows) + sum(v is False for v in holds.values()),
                     missing=arm["missingCalls"], estimated=arm["estimatedCalls"], failures=arm["failed"],
                     abstentions=arm["misses"], overheadTokens=result["proposalTokens"] or 0,
                     breakEvenTasks=report["breakEvenTasks"], evidence=hashlib.sha256(proof).hexdigest())
        stage("complete", stats, proof)
        return dict(qualification=binding["id"], outcome=report["decision"], reasons=report["reasons"],
                    manifest=pin, measurement=stats)

    return metamagic_receipt.execute(path, anchor, work)


def commit_v2(environment, reserved):
    """Commit private family membership and the host before the first search assignment."""
    fields = {"contract", "model", "lease", "tools", "fixture", "suite", "workspace"}
    require(type(environment) is dict and set(environment) == fields and
            all(ev.identity(v) for v in environment.values()), "host")
    require(type(reserved) is list and len(reserved) >= ev.policy()["families"], "final")
    return digest(["arcanum.metamagic.owner.v2", environment, digest(reserved)])


def execute_v2(path, result, receipt, spec, parent, environment, reserved, sign, publish, observe):
    """Independent owner only. observe must grade each actual invocation against private fixtures."""
    import base64
    from copy import deepcopy
    import hashlib
    import json
    import uuid
    import zlib
    import metamagic_generations as controller
    import metamagic_manifest as compiler
    import metamagic_receipt

    anchor = commit_v2(environment, reserved)
    require(anchor == spec["environment"], "ownerChanged")
    # One closed membership check across all three splits, including (kind, variant) aliases.
    search.freeze_v2(spec["search"] + spec["validation"], reserved, anchor)
    champion = search.handoff_v2(result, receipt, spec, parent)
    candidate = compiler.validate(champion["manifest"])
    incumbent = compiler.validate(result["lineage"][-2]) if len(result["lineage"]) > 1 else None
    require(parent == compiler.revision(incumbent) and champion["revision"] == compiler.revision(candidate)
            and champion["patch"] == compiler.patch(candidate), "parentChanged")
    plan = dict(deepcopy(spec), final=deepcopy(reserved), comparisons=1)
    consumed = {r["run"] for block in result["blocks"] for r in block["rows"]}
    pin = digest([anchor, receipt, parent, champion["revision"]])

    def encode(data):
        return base64.b64encode(data).decode("ascii")

    def work(fence):
        binding = dict(id=str(uuid.uuid4()), workload=digest(["reserved-v2", reserved]),
                       contract=environment["contract"], protocol=compiler.PROTOCOL, grader=compiler.GRADER,
                       fixture=environment["fixture"], suite=environment["suite"], model=environment["model"],
                       lease=environment["lease"], tools=environment["tools"], workspace=environment["workspace"],
                       seal=receipt, revision=champion["revision"], parent=parent, patch=champion["patch"],
                       manifest=candidate)

        def stage(name, measurement=None, attachment=None):
            require(fence() and commit_v2(environment, reserved) == anchor, "lostOwnership")
            data = json.dumps(dict(stage=name, binding=binding, measurement=measurement),
                              separators=(",", ":"), allow_nan=False).encode()
            envelope = dict(payload=encode(data), signature=encode(sign(data)))
            if attachment is not None:
                envelope["evidence"] = encode(attachment)
            require(fence(), "lostOwnership")
            publish(envelope)

        stage("reserve")
        stage("expose")
        schema = compiler.extend(None, ["plan:guarded"])
        block = controller._block(plan, 1, "final", [None, schema, incumbent, candidate], observe, consumed, fence)
        require(digest(result) == receipt and digest(spec) == result["experiment"], "ownerChanged")
        verdict = controller._compare(plan, "final", block, parent, binding["revision"])
        overhead = {k: result[k] for k in ("proposalCalls", "proposalTokens", "evaluationCalls", "evaluationTokens",
                                           "gradingCalls", "gradingTokens", "gradingMs", "totalUsd")}
        report = dict(version=2, seal=receipt, block=block, verdict=verdict, overhead=overhead)
        prefix = b"arcanum.metamagic.receipts.v2\0" + (binding["revision"] + binding["patch"]).encode("ascii")
        proof = prefix + zlib.compress(json.dumps(report, separators=(",", ":"), allow_nan=False).encode())
        require(len(proof) <= 10_485_760, "proofSize")
        decision = "pass" if verdict["decision"] == "advance" else (
            "inconclusive" if "incomplete" in verdict["reasons"] else "fail")
        arm = next((a for a in block["arms"] if a["revision"] == binding["revision"]), {})
        scores = verdict["scores"].get("overall", {})
        ordinary, previous = scores.get("ordinary", {}), scores.get("incumbent", {})
        stats = dict(decision=decision, families=len(reserved), completionChange=ordinary.get("completionChange", 0),
                     lowerCompletion=ordinary.get("lowerCompletion", -1), saving=ordinary.get("saving") or 0,
                     lowerSaving=ordinary.get("lowerSaving") or 0, callDelta=ordinary.get("callDelta", 0),
                     parentCallDelta=previous.get("callDelta", 0), parentLowerSaving=previous.get("lowerSaving") or 0,
                     parentLowerCompletion=previous.get("lowerCompletion", -1), tailMs=arm.get("p95Ms", 0),
                     tailRatio=ordinary.get("p95Ratio", 0), parentTailRatio=previous.get("p95Ratio", 0),
                     breaches=sum(r["breach"] for r in block["rows"]),
                     missing=sum(bool(controller._incomplete(r)) for r in block["rows"]), estimated=0,
                     failures=arm.get("failed", 0), abstentions=arm.get("misses") or 0,
                     overheadTokens=result["proposalTokens"] + result["evaluationTokens"] + result["gradingTokens"],
                     breakEvenTasks=None, evidence=hashlib.sha256(proof).hexdigest())
        stage("complete", stats, proof)
        return dict(qualification=binding["id"], outcome=decision, revision=binding["revision"],
                    manifest=pin, measurement=stats)

    return metamagic_receipt.execute(path, pin, work)
