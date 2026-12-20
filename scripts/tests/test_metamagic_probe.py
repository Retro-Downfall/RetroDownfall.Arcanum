"""Uncoached read controls, observation and charging for offline search."""

from copy import deepcopy
import hashlib
import json
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

import metamagic_manifest as compiler
import metamagic_probe as probe
import qualify_metamagic as read
import qualify_metamagic_chain as chain
from test_qualify_metamagic_chain import evidence, signed_logs, uid


def task(kind="known", variant=0):
    return dict(id=hashlib.sha256(f"{kind}-{variant}".encode()).hexdigest(), kind=kind, variant=variant)


class ProbeTests(unittest.TestCase):
    def test_ordinary_coding_prompts_keep_the_unknown_file_private_and_never_teach_the_plan(self):
        for variant in range(10):
            for kind in ("known", "dependent", "single", "judgment", "changed", "failed"):
                case = probe.fixture(task(kind, variant))
                self.assertEqual(probe.fixture(task(kind, variant)), case)
                if kind != "failed":
                    self.assertNotIn(case.answer, case.prompt)
                self.assertNotRegex(case.prompt.lower(), r"metamagic|read_file|schema|tool call|proposal|plan|[{}]")
                self.assertIn(case.paths[0], case.prompt)
                self.assertTrue(case.prompt.isascii())
                if kind in ("known", "changed", "failed"):
                    self.assertEqual(4, case.prompt.count(chr(96)))
                    self.assertRegex(case.prompt.lower(), r"\bif\b")
                    self.assertEqual(kind != "failed", case.paths[0] in case.files)
                if kind == "dependent":
                    self.assertNotIn(case.paths[1], case.prompt)
                    self.assertIn(case.paths[1], case.files[case.paths[0]])
                if kind in ("single", "judgment", "failed"):
                    self.assertEqual(1, len(case.paths))
            known = probe.fixture(task("known", variant))
            changed = probe.fixture(task("changed", variant))
            self.assertEqual(known.paths[0], changed.paths[0])
            self.assertNotEqual(known.paths[1], changed.paths[1])
            self.assertIn(known.paths[1], changed.files)
            self.assertNotIn(changed.answer, changed.files[known.paths[1]])
        self.assertFalse(set(probe.fixture(task("known")).files) & set(probe.fixture(task("known", 1)).files))
        for bad in (task("custom prompt"), task("known", 11), task("known", False), dict(task(), answer="leak")):
            with self.assertRaises(ValueError):
                probe.fixture(bad)

    def test_search_proxy_fences_sends_and_withholds_unsafe_replies_even_when_paid(self):
        import http.client
        from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
        import threading

        class Provider(BaseHTTPRequestHandler):
            def log_message(self, *_):
                pass

            def do_POST(self):
                self.rfile.read(int(self.headers["Content-Length"]))
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.end_headers()
                self.wfile.write(b'{"choices":[],"usage":{"total_tokens":12}}')

        with ThreadingHTTPServer(("127.0.0.1", 0), Provider) as upstream, \
                chain.Observer(upstream.server_port, "test", "secret") as proxy:
            for server in (upstream, proxy):
                threading.Thread(target=server.serve_forever, daemon=True).start()
            try:
                for active in (False, True):
                    proxy.fence = lambda: active
                    proxy.allow_reply = lambda item: False
                    connection = http.client.HTTPConnection("127.0.0.1", proxy.server_port, timeout=5)
                    connection.request("POST", "/v1/chat/completions", b'{"model":"test","messages":[]}')
                    response = connection.getresponse()
                    self.assertEqual(403, response.status)
                    self.assertNotIn(b"total_tokens", response.read())
                    connection.close()
                self.assertEqual([False, True], [r["forwarded"] for r in proxy.sends])
                self.assertEqual(12, chain.summarize_sends(proxy.sends, [])["observedTotalTokens"])
            finally:
                proxy.shutdown()
                upstream.shutdown()

    def test_dependent_and_failed_reads_cannot_be_eagerly_dispatched(self):
        for kind in ("known", "changed", "dependent", "failed"):
            case = probe.fixture(task(kind))
            root = chain.arg(case.paths[0])
            target = chain.arg(case.paths[1] if len(case.paths) > 1 else next(iter(case.files)))
            def reply(args, n=0, name="read_file"):
                return dict(priorToolResults=n, reply=dict(toolCalls=[dict(name=name, arguments=args)]))
            self.assertTrue(probe.allowed(case, reply(root)))
            self.assertFalse(probe.allowed(case, reply(target)))
            self.assertFalse(probe.allowed(case, reply(root, name="edit_file")))
            self.assertFalse(probe.allowed(case, reply(root, 1)))
            proposal = dict(version=1, when="readRangeCompleted", action=dict(tool="read_file", arguments=target))
            self.assertEqual(kind != "dependent", probe.allowed(case, reply(dict(root, metamagic=proposal))))
            self.assertFalse(probe.allowed(case, dict(reply(dict(root, metamagic=proposal)), offered=False)))
            proposal["action"]["arguments"] = chain.arg("../external")
            self.assertFalse(probe.allowed(case, reply(dict(root, metamagic=proposal))))

    def test_missing_successor_and_confirmed_omission_both_require_the_actual_result(self):
        for kind, reuse in (("known", True), ("known", False), ("dependent", False), ("failed", False)):
            run, raw, fetch = sample(kind, reuse)
            checks, costs = run.inspect_arm(raw, "search-v2", "", KEY, fetch)
            self.assertTrue(all(checks.values()), checks)
            self.assertEqual(1 if reuse else 0, costs["hits"])
            self.assertEqual(1 if reuse else 0, costs["diagnostics"]["confirmed"])
            self.assertEqual(2 if reuse or kind == "failed" else 3, costs["forwarded"])
            self.assertNotIn(run.case.paths[0], json.dumps(costs))
            self.assertNotIn(run.case.answer, json.dumps(costs))
            raw["sessionEntries"][0]["content"] = "wrong"
            self.assertFalse(all(run.inspect_arm(raw, "search-v2", "", KEY, fetch)[0].values()))

    def test_native_not_found_is_an_undispatched_pair_without_a_persisted_call_id(self):
        run, raw, fetch = sample("failed", False)
        reply, result, call, user = raw["sessionEntries"]
        call.pop("toolCallId")
        args = json.dumps(chain.arg(run.case.paths[0]))
        # The Session entry DTO exposes the rendered interaction and omits toolArguments.
        call.update(content=f"[ToolCall: read_file({args})]")
        # Released invocations can be written at settlement after the reply.
        raw["sessionEntries"] = [result, call, reply, user]
        checks, costs = run.inspect_arm(raw, "search-v2", "", KEY, fetch)
        self.assertTrue(all(checks.values()), checks)
        self.assertEqual(0, costs["hits"])
        self.assertEqual(1, costs["diagnostics"]["missingPrerequisite"])
        for edit in [dict(content="[ToolCall: read_file({})]"), dict(content="different"), dict(toolCallId="foreign")]:
            modified = deepcopy(raw)
            modified["sessionEntries"][1].update(edit)
            self.assertFalse(all(run.inspect_arm(modified, "search-v2", "", KEY, fetch)[0].values()))
        raw["physicalSends"][-1]["reply"]["content"] = "wrong"
        checks, costs = run.inspect_arm(raw, "search-v2", "", KEY, fetch)
        self.assertFalse(all(checks.values()))
        self.assertEqual(1, costs["diagnostics"]["answerMismatch"])
        run, raw, fetch = sample("known", False)
        del raw["sessionEntries"][2]["toolCallId"]
        self.assertFalse(all(run.inspect_arm(raw, "search-v2", "", KEY, fetch)[0].values()))

    def test_failed_precondition_cannot_borrow_an_unrelated_failure(self):
        run, raw, fetch = sample("failed", False)
        result = next(e for e in raw["hostEvents"] if e["type"] == "toolResult")
        result["toolOutcome"]["code"] = "invalidRange"
        self.assertFalse(all(run.inspect_arm(raw, "search-v2", "", KEY, fetch)[0].values()))

    def test_unknown_evidence_and_intervening_retry_never_earn_a_hit(self):
        for mutation in (lambda r: r["callbackLogs"].pop(),
                         lambda r: r["logs"].pop(),
                         lambda r: r["logs"].reverse(),
                         lambda r: r["logs"][1].update(message=f"Metamagic handoff {uid(6)} 0 consumed"),
                         lambda r: r["hostEvents"][-2].update(data="unrelated"),
                         lambda r: r["physicalSends"].insert(1, deepcopy(r["physicalSends"][0]))):
            run, raw, fetch = sample("known", True)
            mutation(raw)
            checks, costs = run.inspect_arm(raw, "search-v2", "", KEY, fetch)
            self.assertFalse(all(checks.values()))
            self.assertEqual(0, costs["hits"])
            self.assertEqual(len(raw["physicalSends"]) * 12, costs["totalTokens"])

    def test_forged_unoffered_control_and_impossible_authoring_block_grading(self):
        run, raw, fetch = sample("known", False, proposal="retained")
        run.manifest["plan"] = "guarded"
        self.assertFalse(all(run.inspect_arm(raw, "search-v2", "", KEY, fetch)[0].values()))
        run, raw, fetch = sample("known", False)
        raw["physicalSends"][-1]["offered"] = False
        self.assertFalse(all(run.inspect_arm(raw, "search-v2", "", KEY, fetch)[0].values()))
        run, raw, fetch = sample("known", True)
        raw["logs"][-4]["message"] = f"Metamagic settlement {uid(2)} 0 3 reserved"
        self.assertFalse(all(run.inspect_arm(raw, "search-v2", "", KEY, fetch)[0].values()))

    def test_ordinary_and_preaction_bypass_must_never_offer_an_extension(self):
        for scoped in (False, True):
            run, raw, fetch = sample("dependent", False)
            run.manifest = dict(run.manifest, scope="knownPair") if scoped else None
            raw["logs"] = [dict(message=f"Metamagic applicability {REV} ordinary 3")] if scoped else []
            raw["callbackLogs"] = []
            for send in raw["physicalSends"]:
                send.update(offered=False, metamagicDeclaration=None, hintBytes=0)
            checks, costs = run.inspect_arm(raw, "search-v2", "", KEY, fetch)
            self.assertTrue(all(checks.values()), checks)
            self.assertEqual(0, costs["hits"])
            self.assertEqual(0, costs["diagnostics"]["offeredRequests"])
            raw["physicalSends"][-1]["offered"] = True
            self.assertFalse(all(run.inspect_arm(raw, "search-v2", "", KEY, fetch)[0].values()))

    def test_failed_prerequisite_missing_input_and_retention_do_not_hide_fallback_cost(self):
        for kind, proposal, key in (("failed", "authored", "guardMiss"), ("known", "retained", "retained"),
                                    ("known", "inputUnavailable", "inputUnavailable")):
            run, raw, fetch = sample(kind, False, proposal=proposal)
            checks, costs = run.inspect_arm(raw, "search-v2", "", KEY, fetch)
            self.assertTrue(all(checks.values()), checks)
            self.assertEqual(1, costs["diagnostics"][key])
            self.assertEqual(1, costs["diagnostics"]["proposed"])
            self.assertEqual(0, costs["hits"])
            self.assertEqual(len(run.case.paths), costs["diagnostics"]["fallback"])
            self.assertEqual(12 * (1 + len(run.case.paths)), costs["totalTokens"])

    def test_receipts_require_ordered_scoped_stages_and_consistent_charges(self):
        for reuse in (False, True):
            for change in ("author", "scope", "attempt", "outcome", "charge", "marker", "ordering"):
                with self.subTest(change=change, reuse=reuse):
                    run, raw, fetch = sample("known", reuse)
                    row = raw["callbackLogs"][0]
                    if change in ("author", "scope", "attempt", "outcome"):
                        fields = row["message"].split()
                        scope = fields[4].split("|")
                        if change == "outcome":
                            fields[-1] = "retained"
                        else:
                            scope[{"author": 3, "scope": 0, "attempt": 1}[change]] = uid(99)
                        fields[4] = "|".join(scope)
                        row["message"] = " ".join(fields)
                    elif change == "charge":
                        raw["physicalSends"][0]["reply"]["usage"]["prompt_tokens"] += 1
                    elif change == "marker":
                        raw["physicalSends"][-1]["markerPresent"] = False
                    else:
                        raw["logs"][-3], raw["logs"][-4] = raw["logs"][-4], raw["logs"][-3]
                    checks, costs = run.inspect_arm(raw, "search-v2", "", KEY, fetch)
                    self.assertFalse(all(checks.values()), checks)
                    self.assertEqual(0, costs["hits"])

    def test_expenses_cover_missed_plans_and_repeated_schema_without_retaining_content(self):
        run, raw, fetch = sample("dependent", False)
        checks, costs = run.inspect_arm(raw, "search-v2", "", KEY, fetch)
        self.assertTrue(all(checks.values()))
        self.assertGreater(costs["repeated"], 0)
        diagnostic = costs["diagnostics"]
        self.assertEqual(3, diagnostic["offeredRequests"])
        self.assertEqual(2, diagnostic["absent"])
        self.assertEqual(2, diagnostic["zeroEligible"])
        self.assertEqual(0, diagnostic["confirmed"])
        self.assertEqual(36, costs["totalTokens"])
        self.assertEqual(3 * len(probe.HINT.encode()), diagnostic["hintBytes"])
        self.assertTrue(all(v is None or type(v) is int for v in diagnostic.values()))


KEY = b"w" * 32
REV = "c" * 64


def sample(kind, reuse, *, proposal="absent"):
    case = probe.fixture(task(kind))
    run = probe.Probe(case, dict(plan="guarded", prompt="hint", scope="always"), REV, lambda: True, "low", 1024)
    if proposal == "retained":
        run.manifest["plan"] = "retained"
    original = evidence()
    calls = original["calls"][:2] if reuse else [f"actor{i}" for i in range(len(case.paths))]
    receipt_map = {r["receiptId"]: r for r in original["receipts"]}
    history = [dict(role="user", content=case.prompt)]
    frames = []
    logs = [f"applicability {REV} applied 7"]
    callback_logs = []
    expected = [chain.arg(path) for path in case.paths]
    actor = [dict(x) for x in expected]
    if reuse or proposal != "absent":
        target = expected[1] if len(expected) > 1 else chain.arg(next(iter(case.files)))
        actor[0]["metamagic"] = dict(version=1, when="readRangeCompleted",
                                     action=dict(tool="read_file", arguments=target))
    if reuse:
        literals = ["read_file:1:1:" + case.paths[0], "readRangeCompleted", "read_file:1:1:" + case.paths[1]]
        record = original["records"][0]
        record.update(revision=REV, planSeal=read.seal(KEY, "plan-v1", *literals),
                      actionSeal=read.seal(KEY, "action-v1", literals[-1]))
        callback_logs = signed_logs([record], KEY)[1:]
    for i, call in enumerate(calls):
        value = case.files.get(case.paths[i], "file not found")
        result = dict(type="toolResult", toolCall=dict(callId=call), data=value)
        if kind == "failed":
            result["toolOutcome"] = dict(code="notFound")
        frames += [dict(type="toolCall", toolCall=dict(callId=call, name="read_file",
                                                      argumentsJson=json.dumps(expected[i]))), result]
        history += [dict(role="assistant", toolName="read_file", toolCallId=call),
                    dict(role="system", id=original["result_ids"][i], content=f"[ToolResult: {value}]")]
        authored = "absent" if i else ("authored" if reuse else proposal)
        if not reuse or i == 0:
            inputs = {"authored": "bound", "inputUnavailable": "unavailable"}
            logs += [f"proposal {uid(2)} {i} {authored}",
                     f"input {uid(2)} {i} {inputs.get(authored, 'notRequested')}"]
        if reuse and i == 0:
            logs += [f"settlement {uid(2)} 0 1 reserved", f"guard {uid(2)} 0 passed",
                     f"handoff {uid(2)} 0 consumed", f"dispatch {uid(2)} 0 confirmed"]
        else:
            outcome = "consumed" if reuse else "guardMiss" if authored == "authored" else authored
            guard = "missed" if authored == "authored" else "notRequested"
            logs += [f"settlement {uid(2)} {i} 0 {outcome}", f"guard {uid(2)} {i} {guard}"]
            author = uid(3) if reuse else uid(3+i)
            callback_logs.insert(0, dict(message=f"Metamagic callback {uid(30+i)} fallback "
                                              f"{uid(1)}|{uid(2)}|{REV}|{author}|{i+1} {outcome}"))
    history.append(dict(role="assistant", content=case.answer))
    sends = []
    for n in ([0, 2] if reuse else range(len(calls)+1)):
        request = dict(messages=[dict(role="user", content=case.prompt)], max_tokens=1024, reasoning_effort="low",
                       tools=[dict(function=dict(name="read_file", description=probe.HINT,
                                 parameters=dict(properties=dict(metamagic={"type": "object"}))))])
        group = [dict(name="read_file", id=calls[n], arguments=actor[n])] if n < len(calls) else []
        send = dict(priorToolResults=n, markerPresent=not group, attempted=True, forwarded=True, status=200, metamagicDeclaration={},
                    reply=dict(modelNames=["qwen4:35b"], usage=dict(prompt_tokens=10,completion_tokens=2,total_tokens=12),
                               content="" if group else case.answer, toolCalls=group))
        send.update(run.observe(request, ""))
        sends.append(send)
    events = [dict(type="providerCall", providerCall=dict(phase="completed", modelCallId=uid(i+3),
                   usage=dict(inputTokens=10, outputTokens=2, totalTokens=12))) for i in range(len(sends))]
    raw = dict(physicalSends=sends, model="qwen4:35b", turnHttpStatus=200, workId=uid(1),
               hostEvents=events+frames+[dict(type="result")], sessionEntries=history[::-1],
               callbackLogs=callback_logs, logs=[dict(message=f"Metamagic {l}") for l in logs[::-1]])
    return run, raw, receipt_map.__getitem__


class ProbeIntegrationTests(unittest.TestCase):
    def test_live_search_sets_only_the_isolated_host_manifest(self):
        revision = compiler.extend(None, ["plan:guarded", "prompt:hint"])
        args = SimpleNamespace(executable="arcanum", search_manifest=revision)
        root = Path("/workspace")
        for mode in ("search-v2", "ordinary"):
            with patch.object(read.subprocess, "Popen", side_effect=OSError) as host:
                with self.assertRaises(OSError), read.installed_host(args, root, root, root, 1, mode):
                    pass
                env = host.call_args.kwargs["env"]
                self.assertEqual(chain.compact(revision) if mode == "search-v2" else None,
                                 env.get("ARCANUM_METAMAGIC_MANIFEST"))

    def test_lost_ownership_stops_before_paid_work(self):
        with self.assertRaises(InterruptedError):
            probe.observe(None, task(), None, lambda: False)

    def test_unsupported_live_adapters_never_start_or_claim_success(self):
        with patch.object(chain, "run_arm") as arm:
            for plan in ("single", "fixed", "chain"):
                row = probe.observe(None, task(), compiler.extend(None, ["plan:" + plan]), lambda: True)
                self.assertEqual("inconclusive", row["outcome"])
                self.assertEqual(0, row["calls"])
                self.assertIsNone(row["offered"])
            arm.assert_not_called()

    def test_missing_or_wrong_scope_is_inconclusive_and_retains_the_cost(self):
        manifest = compiler.extend(None, ["plan:guarded", "prompt:hint"])
        args = SimpleNamespace(version="v9", provider="ollama", apphost="hash", reasoning="low", output_budget=1024)
        run, raw, fetch = sample("known", True)
        raw["logs"].pop()
        checks, costs = run.inspect_arm(raw, "search-v2", "", KEY, fetch)
        checks.update(nativeAot=True, fixtureUnchanged=True, modelDigestUnchanged=True, apphostUnchanged=True)
        data = dict(costs=costs, checks=checks, elapsedMilliseconds=200,
                    providerVersion="v9", disposition="inconclusive")
        with patch.object(chain, "run_arm", return_value=data):
            row = probe.observe(args, task(), manifest, lambda: True)
        self.assertEqual("inconclusive", row["outcome"])
        self.assertEqual(24, row["tokens"])
        self.assertEqual(0, row["hits"])

    def test_incomplete_or_wrong_provider_evidence_cannot_be_selected(self):
        revision = compiler.extend(None, ["plan:guarded", "prompt:hint"])
        args = SimpleNamespace(version="v9", provider="ollama", apphost="hash", reasoning="low", output_budget=1024)
        run, raw, fetch = sample("known", True)
        checks, costs = run.inspect_arm(raw, "search-v2", "", KEY, fetch)
        data = dict(costs=costs, checks=checks, turnElapsedMilliseconds=30, elapsedMilliseconds=200,
                    providerVersion="v8", disposition="passed")
        with patch.object(chain, "run_arm", return_value=data):
            row = probe.observe(args, task(), revision, lambda: True)
            self.assertEqual("inconclusive", row["outcome"])
            self.assertEqual(0, row["hits"])
            self.assertEqual(24, row["tokens"])
            self.assertEqual(2, row["calls"])
            self.assertNotIn(run.case.answer, json.dumps(row))
