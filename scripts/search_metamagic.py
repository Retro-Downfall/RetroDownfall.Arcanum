#!/usr/bin/env python3
"""One explicitly authorized local Metamagic proposal and a cold six-arm pilot."""
import argparse
import http.client
import json
from pathlib import Path
import sys
import tempfile
import threading
import xml.etree.ElementTree as ET

import evaluate_metamagic as live
import metamagic_evaluation as ev
import metamagic_receipt as receipt
import metamagic_search as search
import qualify_metamagic as read

INSTRUCTIONS = (
    "Choose one applicable graph edit to save provider calls and tokens while preserving task completion. "
    "context compacts optional workspace context after tool use. guarded redirects a confirmed continuation "
    "through guarded reuse with a fallback. combined composes both. "
    'Output a JSON object with exactly one field "choice". Use an exact choice from choices or "abstain".'
)


def proposer_turn(model, request):
    # Negative Core control stays available to the fixture, never advertise it as executable.
    offered = dict(request, choices=[name for name in request["choices"] if name != "redirect"],
                   capabilities=dict(native="read_file", continuation="conditional", workspaceRetrieval=False))
    messages = [dict(role="system", content=INSTRUCTIONS), dict(role="user", content=search.wire(offered))]
    return dict(prompt="", statelessMessages=messages, model=model, disableMcpTools=True, skipSpellRouting=True,
                temperature=0, seed=449, maxOutputTokens=64, reasoning=dict(effort="none", output="none"))


def decode_choice(text, events, request):
    ev.require(len(events) == 1 and not events[0].rejected, "proposalTransport")
    event = events[0]
    usage = ev.send(ev.digest(request), 0, "selection", event.usage)
    choice = None
    if type(text) is str:
        try:
            fields = json.loads(text, object_pairs_hook=lambda items: tuple(items))
            if type(fields) is tuple and len(fields) == 1 and fields[0][0] == "choice":
                choice = fields[0][1]
        except (ValueError, RecursionError):
            pass
    valid = (event.status == 200 and not event.unreadable and not event.refused and not event.reply_calls
             and choice in request["choices"] and choice != "redirect")
    result = search.proposal([choice] if valid else [], 1, usage["tokens"], None)
    if not valid and choice != "abstain":
        result["invalid"] = True
    return result


def propose(args, provider, version, weights, request, fence):
    turn = proposer_turn(args.model, request)
    with tempfile.TemporaryDirectory(prefix="proposal-") as tmp:
        base = Path(tmp).resolve()
        workspace = base / "workspace"
        workspace.mkdir(mode=0o700)
        profile = base / "arcanum-tests/proposer/.config/arcanum"
        profile.mkdir(mode=0o700, parents=True)
        port = read.reserve_host_port()
        with live.isolated_provider(provider, args.models, base) as (upstream, current):
            ev.require(current == version and read.model_digest(upstream, args.model) == weights, "changedProvider")
            with read.ProviderProxy(upstream, args.model, "unused", args.timeout, fence=fence,
                                    proposer=turn["statelessMessages"]) as proxy:
                read.write_configuration(profile, proxy.server_port, port, args.model, workspace, args.context,
                                         args.reasoning_effort)
                thread = threading.Thread(target=proxy.serve_forever, daemon=True)
                thread.start()
                try:
                    with read.installed_host(args, base, profile, workspace, port, "ordinary") as (key, _):
                        reply = read.payload(port, "/api/intelligence/ping", args.timeout, turn, key)
                finally:
                    proxy.shutdown()
                    thread.join()
                ev.require(read.model_digest(upstream, args.model) == weights, "changedProvider")
                return decode_choice(reply["text"], proxy.sends, request)


def controls(trx):
    expected = {
        "RetroDownfall.Arcanum.Tests.Intelligence.MetamagicSearchTests.Search_menu_is_closed_under_Core_compilation",
        "RetroDownfall.Arcanum.Tests.Api.MetamagicQualificationEndpointTests."
        "Search_compacts_only_later_context_and_reuses_the_confirmed_action",
    }
    rows = [(r.get("testName"), r.get("outcome")) for r in ET.parse(trx).getroot().findall(".//{*}UnitTestResult")
            if r.get("testName") in expected]
    ev.require(len(rows) == len(expected) and set(rows) == {(k, "Passed") for k in expected}, "searchControls")


def select_proposer(kind, model):
    ev.require(kind in ("fixture", "model"), "proposer")
    return search.fixture if kind == "fixture" else model


def experiment(args, prepared, fence):
    plan, holds, calls, provider, version, weights, _ = prepared
    ev.require(holds == dict.fromkeys(ev.policy()["invariants"], True), "missingControls")
    spec = search.freeze(plan)
    pin = ev.digest(spec)

    def observe(assigned, generation):
        ev.require(assigned == plan and generation == 1, "pilotOnly")
        rows, _ = live.measure(args, prepared, fence=fence)
        return rows, holds, None

    def proposer(request):
        return propose(args, provider, version, weights, request, fence)

    result = search.run(spec, pin, select_proposer(args.proposer, proposer), observe, fence=fence)
    result.update(proposer=args.proposer, modelDigest=weights, ollamaVersion=version, protocol=plan,
                  scriptedCheckCalls=calls, controls=holds)
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--state", type=Path, required=True, help="New private run directory. Reuse to reconcile.")
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--live", action="store_true")
    mode.add_argument("--inspect", action="store_true", help="Read an existing result without a provider.")
    parser.add_argument("--executable", type=Path)
    parser.add_argument("--proposer", choices=("fixture", "model"))
    parser.add_argument("--model", help="Exact local Ollama tag. Defaults to Arcanum fastModel.")
    parser.add_argument("--models", type=Path, default=Path.home()/".ollama/models")
    parser.add_argument("--trx", type=Path)
    parser.add_argument("--checks", type=Path)
    args = parser.parse_args()
    try:
        if args.inspect:
            print(json.dumps(receipt.inspect_result(args.state), indent=2, allow_nan=False))
            return 0
        if not (args.executable and args.proposer and args.trx and args.checks):
            parser.error("--live requires --executable, --proposer, --trx and --checks")
        controls(args.trx)
        prepared = live.prepare(args)
        plan = prepared[0]
        pin = ev.digest([args.proposer, plan["environment"], plan["policy"], ev.digest(search.catalogue()),
                         live.file_hash(args.trx), live.file_hash(args.checks),
                         *[live.file_hash(Path(file)) for file in (__file__, ev.__file__, search.__file__, receipt.__file__)]])
        report = receipt.execute(args.state, pin, lambda fence: experiment(args, prepared, fence))
        print(json.dumps(report, indent=2, allow_nan=False))
        return 0 if report["outcome"] == "noSelection" and (
            report["attempted"] or any(r["reason"] == "abstained" for r in report["rejections"])) else 1
    except KeyboardInterrupt:
        return 130
    except (ValueError, OSError, KeyError, TypeError, ET.ParseError, http.client.HTTPException):
        print(json.dumps(dict(outcome="inconclusive", reason="unavailableOrUnsettled")))
        return 2


if __name__ == "__main__":
    sys.exit(main())
