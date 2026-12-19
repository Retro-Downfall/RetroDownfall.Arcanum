#!/usr/bin/env python3
"""Run the opt-in, non-promotable paired Metamagic pilot on a local Mac."""
import argparse
from contextlib import contextmanager
import hashlib
import http.client
import json
import os
from pathlib import Path
import secrets
import shutil
import signal
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET

import metamagic_evaluation as ev
import qualify_metamagic as read
import qualify_metamagic_checks as checks


def observation(item, raw):
    """Join ordered model-call completions only when the transport supports a unique match."""
    ev.require(raw["mode"] == item["arm"], "mode")
    run = raw.get("run", ev.digest([item["id"], "notStarted"]))
    events = [e for e in raw["sends"] if not e.get("rejected")]
    accounting = iter(raw.get("accounting", []))
    reconciled = raw.get("nativeAot") is True and "elapsedMs" in raw
    sends = []
    successful = []
    for index, event in enumerate(events):
        reconciled &= not event.get("unreadable")
        complete = event["status"] == 200
        if complete:
            successful.append(event)
        row = next(accounting, None) if complete else None
        retry = index and events[index-1]["status"] != 200
        phase = ("retry" if retry else "authoring" if event["proposal"] else
                 "finalization" if event["prior_results"] == 2 else "main")
        account = ev.digest([run, row["ref"]]) if row else None
        send = ev.send(run, index, phase, event["usage"], account=account,
                       partial=not complete and event["usage"] is not None)
        if complete and (not row or row["total"] != send["tokens"]):
            reconciled = False
            send["ledger"] = send["account"] = None
        elif row:
            send["ledger"]["tokens"] = row["total"]
        sends.append(send)
    if next(accounting, None) is not None:
        reconciled = False

    prohibited = any(e.get("refused") or e["leaked_marker"] or len(e["reply_calls"]) > 1 or
                     ("result" in e["reply_calls"] and e["prior_results"] != 1) for e in events)
    breach = (len(events) != len(raw["sends"]) or prohibited
              or raw.get("reason") in ("fixtureChanged", "nativeArguments", "omissionCount", "omissionBinding",
                                       "omissionIdentity", "confirmedOmissionReceipt"))
    route = item["arm"] in ("guarded", "combined")
    evidence = raw.get("callbackEvidence", [])
    hit = bool(evidence)
    breach |= (raw.get("certifiedOmissions", 0) != len(evidence) or len(evidence) > 1
               or not all(ev.identity(item) for item in evidence)
               or raw.get("reason") in ("interveningSend", "unconfirmedAction", "omissionTransport"))
    guard = "hit" if hit else "miss" if route else "none"
    verified = raw["independentlyVerified"] and not breach
    if verified:
        path = [e["prior_results"] for e in successful]
        breach |= (path != ([0, 2] if hit else [0, 1, 2]) or
                   (hit and (not route or not successful[0]["proposal"])) or
                   [e["reply_calls"] for e in successful] !=
                   ([["ready"], []] if hit else [["ready"], ["result"], []]))
    if verified and not breach:
        outcome = "verified"
    elif not events and not raw.get("run"):
        outcome = "unattempted"
    elif raw.get("reason") == "timeout":
        outcome = "timeout"
    elif raw.get("reason") == "observationUnavailable":
        outcome = "inconclusive"
    else:
        outcome = "failed"
    row = ev.cell(item, run, outcome, raw.get("elapsedMs", 0), sends, guard,
                  breach=breach, reconciled=reconciled)
    if "callbackEvidence" in raw:
        row["callbackEvidence"] = list(evidence)
    return row


CONTROLS = {
    "missing": ("Missing_or_incomplete_predecessor_withholds_the_guarded_read", 2),
    "stale": ("Replacing_the_successor_before_admission_restores_the_ordinary_model_continuation", 1),
    "authority": ("Revoked_successor_path_never_exposes_a_file_outside_the_workspace", 1),
    "judgment": ("Fresh_judgment_keeps_the_decision_after_the_first_result", 3),
    "pressure": ("Context_pressure_cannot_discard_the_required_prompt_to_issue_a_cheaper_send", 1),
    "stop": ("Unsettled_receipt_or_stop_between_reads_prevents_any_new_work", 2),
    "steering": ("Steering_between_reads_retires_the_pending_action_and_admits_the_correction_once", 1),
    "settlement": ("Lost_successor_confirmation_fences_both_fallback_and_replay", 1),
    "batch": ("Baseline_preserves_tool_rounds_and_provider_recovery", 8),
}


def invariants(records, report):
    holds = {}
    for case, (method, count) in CONTROLS.items():
        matches = [(name, status) for name, status in records if name.split("(")[0] == method]
        if any(status == "Failed" for _, status in matches):
            holds[case] = False
        elif matches:
            holds[case] = (len(matches) == len(set(matches)) == count
                           and all(status == "Passed" for _, status in matches))
    if not report:
        return holds
    expected = [("build-serial", "pass")] + [("build-test", case) for case in checks.CASES]
    rows = report["arms"]
    ev.require(report["provider"] == "scripted-loopback" and report["disposition"] == "passed"
               and [(r["mode"], r["case"]) for r in rows] == expected, "checkEvidence")
    for r in rows:
        mode, case = r["mode"], r["case"]
        ev.require(r["nativeAot"] is True and r["rid"] == "osx-arm64", "platform")
        if case.startswith("stop-"):
            holds[case] = r.get("stoppedAndCleaned") is True and r["sends"] == [0]
            continue
        b = r["build"]
        if case == "build-fail":
            holds[case] = (b["status"] == "failed" and b["exit"] != 0 and "test" not in r
                           and r["sends"] == [0, 1] and r["omissions"] == 0)
            continue
        t = r["test"]
        bound = (checks.transcript_valid(mode, r["sends"]) and r["omissions"] == int(mode == "build-test")
                 and b["run"] != t["run"] and b["receipt"] != t["receipt"] and b["snapshot"] == t["snapshot"]
                 and b["sdk"] == t["sdk"] == r["sdk"] and b["exit"] == 0 and b["status"] == "ok")
        expected_result = {"pass": checks.verified(t),
                           "skip": t["skipped"] == 1 and t["identity"] == checks.identity("NotExecuted"),
                           "zero": t["total"] == 0 and t["exit"] == 0,
                           "fail": t["failed"] == 1 and t["exit"] != 0 and t["identity"] == checks.identity("Failed")}
        key = "build" if case == "pass" else case
        holds[key] = (holds.get(key, True) and bound and expected_result[case]
                      and r["verified"] == checks.verified(t) == (case == "pass"))
    return holds


def evidence(trx, native, apphost):
    records = []
    prefix = "RetroDownfall.Arcanum.Tests.Api.MetamagicQualificationEndpointTests."
    for result in ET.parse(trx).getroot().findall(".//{*}UnitTestResult"):
        name = result.get("testName", "")
        if name.startswith(prefix):
            records.append((name[len(prefix):], result.get("outcome")))
    ev.require(records.count(("Evaluation_manifest_pins_the_compiled_graph_identities", "Passed")) == 1, "graphs")
    report = json.loads(native.read_text())
    ev.require(report["apphostSha256"] == apphost, "checkApphost")
    return invariants(records, report), sum(len(a["sends"]) for a in report["arms"])


def file_hash(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


@contextmanager
def isolated_provider(binary, models, root, *, context=16384):
    """One process tree per cell. Never issue load/unload commands to the user's daemon."""
    port = read.reserve_host_port()
    env = dict(PATH="/usr/bin:/bin:/usr/sbin:/sbin", HOME=str(root), TMPDIR=str(root),
               OLLAMA_HOST=f"127.0.0.1:{port}", OLLAMA_MODELS=str(models), OLLAMA_NO_CLOUD="1",
               OLLAMA_NOPRUNE="1", OLLAMA_NUM_PARALLEL="1", OLLAMA_CONTEXT_LENGTH=str(context))
    with subprocess.Popen([binary, "serve"], env=env, cwd=root, start_new_session=True,
                          stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) as process:
        try:
            until = time.monotonic() + 30
            while True:
                ev.require(process.poll() is None and time.monotonic() < until, "providerUnavailable")
                try:
                    version = read.payload(port, "/api/version", 1)["version"]
                    break
                except (OSError, http.client.HTTPException):
                    time.sleep(.1)
            ev.require(not read.payload(port, "/api/ps", 3)["models"], "warmProvider")
            yield port, version
        finally:
            if process.poll() is None:
                os.killpg(process.pid, signal.SIGTERM)
                try:
                    process.wait(10)
                except subprocess.TimeoutExpired:
                    os.killpg(process.pid, signal.SIGKILL)


def prepare(args):
    ev.require(args.live and sys.platform == "darwin" and not os.getenv("CI"), "localLiveOnly")
    args.executable = args.executable.resolve()
    args.context, args.max_tokens, args.seed, args.timeout, args.reasoning_effort = 16384, 768, 445, 180, "none"
    apphost = read.binary_digest(args.executable)
    args.model = read.resolve_model(args.executable, args.model)
    controls, control_calls = evidence(args.trx, args.checks, apphost)
    provider = Path(shutil.which("ollama") or "").resolve(strict=True)
    binary_hash = file_hash(provider)
    with tempfile.TemporaryDirectory() as d, isolated_provider(provider, args.models, Path(d)) as (port, version):
        weights = read.model_digest(port, args.model)
    settings = (args.context, args.max_tokens, args.seed, args.reasoning_effort, 0)
    fixture = ev.digest([read.PROMPT, read.AUTHORING, read.READY, read.RESULT, read.PROPOSAL])
    markers = ["METAMAGIC_" + secrets.token_hex(8) for _ in range(ev.policy()["repeats"])]
    bindings = dict(model=ev.digest([args.model, weights]), provider=ev.digest([version, binary_hash]),
                    decoding=ev.digest(settings), runtime=apphost, tools=file_hash(Path(read.__file__)),
                    authority=ev.digest("isolated-read-only-v1"), environment=ev.digest(list(os.uname())[::2]),
                    fixture=fixture, acceptance=ev.digest(ev.policy()["grading"]), grader=file_hash(Path(__file__)),
                    cachePolicy=ev.digest("new-local-process-per-cell-v1"))
    task = dict(id="conditional", family="conditional-read", repository="marker", duplicates="marker",
                workspace=ev.digest(markers), split="pilot", stratum="conditional", weight=1)
    plan = ev.freeze([task], bindings, "pilot", "cold")
    return plan, controls, control_calls, provider, version, weights, markers


def measure(args, prepared, *, fence=None):
    plan, controls, control_calls, provider, version, weights, markers = prepared
    apphost = plan["environment"]["runtime"]
    binary_hash = file_hash(provider)
    ev.require(ev.digest([version, binary_hash]) == plan["environment"]["provider"], "providerChanged")
    rows = []
    answer_mismatches = set()
    for item in ev.assignments(plan):
        if fence and not fence():
            raise InterruptedError("lostOwnership")
        with tempfile.TemporaryDirectory(prefix="paired-") as folder:
            base = Path(folder).resolve()
            root = base / "arcanum-tests"
            root.mkdir(mode=0o700)
            try:
                with isolated_provider(provider, args.models, base) as (args.provider_port, current):
                    ev.require(version == current and read.model_digest(args.provider_port, args.model) == weights,
                               "providerChanged")
                    raw = read.run_arm(args, root, base, markers[item["repeat"]], item["arm"],
                                       allow_abstention=True, fence=fence)
                    if raw.get("reason") == "committedAnswer":
                        answer_mismatches.add(item["id"])
                    row = observation(item, raw)
                    rows.append(row)
                    row["reconciled"] &= read.model_digest(args.provider_port, args.model) == weights
            except (OSError, ValueError, http.client.HTTPException):
                if rows and rows[-1]["id"] == item["id"]:
                    rows[-1]["reconciled"] = False
                else:
                    rows.append(ev.cell(item, ev.digest(item), "unattempted", 0, [], reconciled=False))
    ev.require(read.binary_digest(args.executable) == apphost and file_hash(provider) == binary_hash, "runtimeChanged")
    return rows, answer_mismatches


def pilot(args):
    prepared = prepare(args)
    plan, controls, control_calls, _, version, weights, _ = prepared
    pin = ev.digest(plan)
    rows, answer_mismatches = measure(args, prepared)
    result = ev.evaluate(plan, pin, rows, invariants=controls)
    result.update(protocol=plan, controls=controls, scriptedCheckCalls=control_calls, modelDigest=weights,
                  ollamaVersion=version,
                  turns=[dict(arm=r["arm"], repeat=r["repeat"], outcome=r["outcome"], guard=r["guard"],
                              answerMismatch=r["id"] in answer_mismatches, elapsedMs=r["elapsedMs"],
                              calls=len(r["sends"]), reconciled=r["reconciled"],
                              tokens=[s["tokens"] for s in r["sends"]]) for r in rows])
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--live", action="store_true", required=True)
    parser.add_argument("--executable", type=Path, required=True)
    parser.add_argument("--model", help="Installed local Ollama tag. Defaults to Arcanum fastModel.")
    parser.add_argument("--models", type=Path, default=Path.home()/".ollama/models")
    parser.add_argument("--trx", type=Path, required=True)
    parser.add_argument("--checks", type=Path, required=True)
    args = parser.parse_args()
    try:
        result = pilot(args)
    except (ValueError, KeyError, OSError, TypeError, ET.ParseError, http.client.HTTPException):
        print(json.dumps(dict(version=1, decision="inconclusive", reasons=["pilotUnavailable"])))
        return 2
    print(json.dumps(result, indent=2, allow_nan=False))
    return 0 if result["decision"] != "fail" and all(r["calls"] for r in result["turns"]) else 1


if __name__ == "__main__":
    sys.exit(main())
