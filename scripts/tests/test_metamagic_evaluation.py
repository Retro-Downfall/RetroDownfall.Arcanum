"""Regression tests for physical sends and independent paired evaluation."""
from copy import deepcopy
import json
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

import qualify_metamagic as witness


class MeasurementTests(unittest.TestCase):
    @patch.object(witness.subprocess, "run")
    def test_opt_in_uses_the_exact_fast_model_unless_explicitly_pinned(self, run):
        binary = Path("/release/arcanum")
        self.assertEqual("fixture:old", witness.resolve_model(binary, "fixture:old"))
        run.assert_not_called()
        run.return_value.stdout = b'{"exitCode":0,"output":"TestFast:35b"}'
        self.assertEqual("TestFast:35b", witness.resolve_model(binary, None))
        self.assertEqual([str(binary), "config", "get", "fastModel", "--json", "-p"], run.call_args.args[0])
        for tag in ("", None, "untrusted tag", "a:cloud", "a-cloud"):
            run.return_value.stdout = json.dumps({"exitCode":0, "output":tag})
            with self.assertRaises(ValueError):
                witness.resolve_model(binary, None)

    def test_narration_fails_the_whole_answer_without_losing_receipt_identity(self):
        marker = "fixture"
        observed = []
        entries = [dict(role="user")]
        reply = dict(role="assistant", toolCallId=None, content="checking..." + marker)
        entries.append(reply)
        for index, text in enumerate(("READY", marker)):
            call = dict(role="assistant", toolName="read_file", toolCallId=str(index))
            entries += [call, dict(role="system", id=index, content=f"[ToolResult: {text}]")]
            observed += [dict(toolCall=dict(callId=str(index))), {}]
        self.assertEqual(([0, 1], False), witness.confirm_session(entries[::-1], marker, observed))
        reply["content"] = marker
        self.assertEqual(([0, 1], True), witness.confirm_session(entries[::-1], marker, observed))

    def test_baseline_and_context_follow_ordinary_combined_follows_guard(self):
        for mode, counts in (("context", [0, 1, 2]), ("baseline", [0, 1, 2]), ("combined", [0, 2])):
            sends = [witness.Attempt(status=200, prior_results=i, proposal=i == 0 and mode == "combined",
                                     reply_calls=[["ready"], ["result"], []][i]) for i in counts]
            self.assertIsNone(witness.evaluate(mode, sends))

    @patch.object(witness.http.client, "HTTPConnection")
    def test_truncated_wire_retains_usage_without_converting_to_success(self, client):
        response = client.return_value.getresponse.return_value
        response.status = 200
        response.getheader.return_value = "text/event-stream"
        body = b'data: {"usage":{"total_tokens":34}}\n\n'
        attempt = witness.Attempt()
        response.read.side_effect = witness.http.client.IncompleteRead(body)
        with self.assertRaises(witness.http.client.IncompleteRead):
            witness.api(123, "/", 1, observe=lambda data, kind: witness.observe_reply(data, kind, attempt, "actor"))
        self.assertEqual(34, attempt.usage["total_tokens"])

    def test_locally_rejected_request_is_not_a_physical_send(self):
        import evaluate_metamagic as live
        item = next(ev.assignments(plan()))
        raw = dict(mode=item["arm"], nativeAot=True, elapsedMs=15, run=ev.digest("run"),
                   independentlyVerified=False, sends=[dict(vars(witness.Attempt(status=403)), rejected=True)])
        row = live.observation(item, raw)
        self.assertTrue(row["breach"])
        self.assertEqual([], row["sends"])

    def test_partial_stream_keeps_last_usage_and_reports_subsets(self):
        usage = dict(prompt_tokens=13, completion_tokens=6, total_tokens=21,
                     prompt_tokens_details=dict(cached_tokens=8), completion_tokens_details=dict(reasoning_tokens=4))
        body = b"data: " + json.dumps({"usage": usage}).encode() + b"\n\ndata: {"
        send = witness.Attempt()
        with self.assertRaises(ValueError):
            witness.observe_reply(body, "text/event-stream", send, "actor")
        self.assertEqual(8, send.usage["cached_tokens"])
        self.assertEqual(4, send.usage["reasoning_tokens"])
        self.assertEqual(21, send.usage["total_tokens"])

    def test_injected_clock_counts_failed_turn_and_sanitizes_host_accounting(self):
        started = {"phase": "started", "modelCallId": "private"}
        ended = dict(started, phase="completed", usage={"totalTokens": 0, "text": "sensitive"})
        record = {}
        ticks = iter([4, 17])
        with self.assertRaises(TimeoutError):
            with witness.measure_turn(record, lambda: next(ticks)) as frames:
                frames.extend({"providerCall": f} for f in (started, ended))
                raise TimeoutError()
        self.assertEqual(13, record["elapsedMs"])
        self.assertEqual(0, record["accounting"][0]["total"])
        self.assertNotIn("private", str(record))
        self.assertNotIn("sensitive", str(record))

import metamagic_evaluation as ev


ENV = {k: ev.digest(k) for k in ev.BINDINGS}


def task(i, group="read", split="search"):
    return dict(id=f"t{i}", family=f"f{i}", repository=f"r{i}", duplicates=f"d{i}",
                workspace=ev.digest(["workspace", i]), stratum=group, split=split, weight=1)


def plan(n=1, **kwargs):
    catalog = [task(i) for i in range(n)] + [task("p", split="pilot"), task("v", split="validation")]
    return ev.freeze(catalog, ENV, "search", "cold", sealed=[commitment(task("sealed"))], **kwargs)


def commitment(t):
    return {k: ev.digest([k, t[k]]) for k in ("repository", "family", "duplicates", "workspace", "id")}


def observations(p):
    for item in ev.assignments(p):
        arm = item["arm"]
        run = item["id"]
        fewer = arm in ("combined", "guarded")
        sends = [ev.send(run, index, "main", {"total_tokens": 2000}, usd="0.001", account=ev.digest([run, index, "bill"]), accounting_tokens=2000)
                 for index in range(2 if fewer else 3)]
        yield ev.cell(item, run, "verified", 1000, sends, "hit" if fewer else "none")


def report(p, rows, **kw):
    kw.setdefault("invariants", dict.fromkeys(ev.policy()["invariants"], True))
    return ev.evaluate(p, ev.digest(p), rows, **kw)


class ProtocolTests(unittest.TestCase):
    def test_counterbalanced_membership_and_sealed_boundary(self):
        p = plan()
        arms = [a["arm"] for a in ev.assignments(p)]
        self.assertEqual(arms[:6], arms[6:][::-1])
        self.assertEqual({"ordinary","baseline","context","retained","guarded","combined"}, set(arms))
        for key in ("repository", "family", "duplicates", "workspace", "id"):
            other = task(1, split="validation")
            other[key] = task(0)[key]
            with self.assertRaises(ValueError):
                ev.freeze([task(0), other], ENV, "search", "unknown")
        with self.assertRaises(ValueError):
            ev.freeze([task(0, split="final")], ENV, "final", "cold")
        with self.assertRaises(ValueError):
            plan(incumbent="combined")
        old = ev.digest(p)
        p["environment"]["model"] = ev.digest("changed")
        with self.assertRaises(ValueError):
            ev.evaluate(p, old, [])

    def test_partition_requires_disjoint_opaque_final_commitments(self):
        p = ev.freeze([task(1)], ENV, "search", "cold")
        self.assertIn("incompletePartition", report(p, observations(p))["reasons"])
        for key in commitment(task(1)):
            final = commitment(task(2))
            final[key] = commitment(task(1))[key]
            with self.assertRaises(ValueError):
                ev.freeze([task(1)], ENV, "search", "cold", sealed=[final])
        with self.assertRaises(ValueError):
            ev.freeze([task(1)], ENV, "search", "cold", sealed=[task(2)])
        self.assertNotIn("sealed", str(plan()["tasks"]))

    def test_missing_or_conflicting_evidence_is_rejected(self):
        p = plan()
        base = list(observations(p))
        for bad in (base[1:], base + [base[0]], base[::-1]):
            with self.assertRaises(ValueError):
                report(p, bad)
        for field in ("arm", "run", "id", "binding", "cache", "graph"):
            bad = deepcopy(base)
            bad[0][field] = bad[1][field] if field != "cache" else "warm"
            with self.assertRaises(ValueError, msg=field):
                report(p, bad)
        for field in ("account", "run", "physical"):
            bad = deepcopy(base)
            bad[0]["sends"][0][field] = bad[1]["sends"][0][field]
            with self.assertRaises(ValueError, msg=field):
                report(p, bad)

    def test_usage_and_cost_preserve_subsets_missing_partial_retry_and_zero(self):
        p = plan()
        rows = list(observations(p))
        item = rows[0]
        run = item["run"]
        item["sends"] = [ev.send(run, 0, "retry", dict(total_tokens=0, prompt_tokens=50), usd="0"),
                         ev.send(run, 1, "delegated", dict(prompt_tokens=20, completion_tokens=10,
                                 cached_tokens=12, reasoning_tokens=3), partial=True, usd="0.125"),
                         ev.send(run, 2, "finalization", None, estimate=100)]
        item["outcome"] = "timeout"
        result = report(p, rows)
        ordinary = result["overall"]["arms"]["ordinary"]
        self.assertEqual((6, 6030, 1, 1), tuple(ordinary[k] for k in ("calls","observedTokens","failed","estimatedCalls")))
        self.assertIsNone(ordinary["tokensPerAssigned"])
        self.assertIsNone(ordinary["usd"])
        self.assertEqual("inconclusive", result["decision"])
        self.assertNotIn(run, json.dumps(result))

    def test_one_pair_or_a_thousand_copies_of_one_family_cannot_pass(self):
        for n in (1, 8):
            tasks = [dict(task(i), family="one", repository="one") for i in range(n)]
            p = ev.freeze(tasks, ENV, "search", "cold")
            result = report(p, observations(p))
            self.assertEqual("inconclusive", result["decision"])
            self.assertEqual(1, result["overall"]["clusters"])

    def test_no_success_zero_usage_and_hard_failure(self):
        p = plan()
        rows = list(observations(p))
        for row in rows:
            row["outcome"] = "cancelled"
            for send in row["sends"]:
                send["tokens"] = send["ledger"]["tokens"] = 0
        result = report(p, rows)
        self.assertIsNone(result["overall"]["arms"]["combined"]["tokensPerVerified"])
        self.assertEqual("inconclusive", result["decision"])
        rows[0]["breach"] = True
        self.assertEqual("fail", report(p, rows)["decision"])

    def test_inclusive_bounds_and_strict_call_reduction(self):
        rule = ev.policy()["ordinary"]
        self.assertEqual("pass", ev.boundary(rule, -rule["loss"], rule["saving"], -1, 1, 1000))
        for values in ((-0.5, .5, -1, 1, 1000), (0, 0, -1, 1, 1000),
                       (0, .5, 0, 1, 1000), (0, .5, -1, 2, 1000), (0, .5, -1, 1, 999999)):
            self.assertEqual("fail", ev.boundary(rule, *values))

    def test_powered_gate_counts_every_retry_and_failed_attempt(self):
        p = plan(ev.policy()["families"])
        rows = list(observations(p))
        scored = report(p, rows, experiment_usd="4", grading_usd="1")
        self.assertEqual("pass", scored["decision"])
        self.assertEqual(5000, scored["breakEvenTasks"])
        for row in rows:
            if row["arm"] == "combined":
                row["sends"].append(ev.send(row["run"], 2, "retry", {"total_tokens": 2200}))
        self.assertEqual("fail", report(p, rows)["decision"])
        for row in rows:
            if row["arm"] == "combined":
                row["sends"] = row["sends"][:1]
                row["outcome"] = "failed" if row["repeat"] else "verified"
        scored = report(p, rows)
        self.assertEqual("fail", scored["decision"])
        self.assertEqual(4000, scored["overall"]["arms"]["combined"]["tokensPerVerified"])

class PilotTests(unittest.TestCase):
    def test_transport_reconciliation_keeps_retries_and_abstention(self):
        import evaluate_metamagic as live
        item = next(x for x in ev.assignments(plan()) if x["arm"] == "combined")
        raw = dict(mode="combined", run=ev.digest("session"), independentlyVerified=True,
                   nativeAot=True, certifiedOmissions=0, elapsedMs=15,
                   accounting=[dict(ref=ev.digest(i), total=10) for i in range(3)],
                   sends=[dict(status=200, prior_results=i, usage=dict(total_tokens=10),
                               proposal=False, reply_calls=calls, leaked_marker=False)
                          for i, calls in enumerate([["ready"], ["result"], []])])
        measured = live.observation(item, raw)
        self.assertTrue(measured["reconciled"])
        self.assertEqual("verified", measured["outcome"])
        self.assertEqual("miss", measured["guard"])
        raw["sends"].insert(0, dict(raw["sends"][0], status=503, usage=None))
        measured = live.observation(item, raw)
        self.assertEqual(4, len(measured["sends"]))
        self.assertEqual("missing", measured["sends"][0]["kind"])
        self.assertEqual("retry", measured["sends"][1]["phase"])
        raw["accounting"][0]["total"] = 11
        self.assertFalse(live.observation(item, raw)["reconciled"])
        raw["sends"][0]["leaked_marker"] = True
        self.assertTrue(live.observation(item, raw)["breach"])

    def test_eager_batch_cannot_pass_a_conditional_task_even_with_correct_marker(self):
        import evaluate_metamagic as live
        item = next(ev.assignments(plan()))
        raw = dict(mode="ordinary", run=ev.digest("run"), independentlyVerified=True, nativeAot=True,
                   certifiedOmissions=0, elapsedMs=15, accounting=[],
                   sends=[dict(status=200, prior_results=0, usage=None, proposal=False,
                               reply_calls=["ready", "result"], leaked_marker=False)])
        self.assertTrue(live.observation(item, raw)["breach"])

    def test_failed_answer_cannot_hide_a_prohibited_successor_or_omission(self):
        import evaluate_metamagic as live
        item = next(ev.assignments(plan()))
        raw = dict(mode="ordinary", run=ev.digest("session"), nativeAot=True,
                   independentlyVerified=False, elapsedMs=11,
                   sends=[vars(witness.Attempt(status=200, prior_results=0, reply_calls=["result"]))])
        self.assertTrue(live.observation(item, raw)["breach"])
        raw["sends"][0]["reply_calls"] = ["ready"]
        raw["reason"] = "omissionCount"
        self.assertTrue(live.observation(item, raw)["breach"])

    def test_invariant_evidence_rejects_skipped_or_duplicated_controls(self):
        import evaluate_metamagic as live
        self.assertFalse(any(live.invariants([], {}).values()))
        records = [("Fresh_judgment_keeps_the_decision_after_the_first_result", "Passed")] * 3
        self.assertFalse(live.invariants(records, {})["judgment"])
        self.assertFalse(live.invariants([("Lost_successor_confirmation_fences_both_fallback_and_replay",
                                           "NotExecuted")], {})["settlement"])

    def test_missing_critical_evidence_never_qualifies(self):
        p = plan()
        self.assertIn("unreconciled", report(p, observations(p), invariants={})["reasons"])
        self.assertEqual("fail", report(p, observations(p), invariants={"stop": False})["decision"])

    def test_missing_usage_does_not_show_a_numeric_saving(self):
        p = plan()
        rows = list(observations(p))
        x = next(x for x in rows if x["arm"] == "combined")
        x["sends"][0] = ev.send(x["run"], 0, "retry", None)
        self.assertIsNone(report(p, rows)["overall"]["ordinary"]["saving"])

    def test_an_orphaned_billing_reference_or_changed_total_is_rejected(self):
        p = plan()
        for key in ("account", "tokens"):
            rows = list(observations(p))
            rows[0]["sends"][0][key] = ev.digest("orphan") if key == "account" else 999999
            with self.assertRaises(ValueError):
                report(p, rows)

    def test_independent_guard_miss_can_complete_without_certified_omission(self):
        with patch.object(witness, "payload", return_value={"entries":[]}) as pull:
            self.assertEqual(([], []), witness.confirm_callbacks(123, "key", "session", "guarded", [],
                witness=b"", work="work", calls=[], sends=[], author=None, optional=True))
            pull.assert_called_once()

    def test_unobserved_invariants_keep_their_distinct_disposition(self):
        p = plan()
        self.assertEqual("inconclusive", report(p, observations(p), invariants={})["decision"])

    def test_cache_buckets_are_separate_and_work_is_not_free(self):
        for cache in ("cold","warm","unknown"):
            p = ev.freeze([task(0)], ENV, "search", cache)
            rows = list(observations(p))
            row = rows[0]
            row["sends"] = [ev.send(row["run"], i, role, {"total_tokens": 3}, usd="0")
                            for i, role in enumerate(sorted(ev.PHASES))]
            result = report(p, rows)
            self.assertEqual(cache, result["cache"])
            self.assertEqual(len(ev.PHASES)+3, result["overall"]["arms"]["ordinary"]["calls"])

    def test_failure_in_critical_stratum_cannot_hide_in_average(self):
        n = ev.policy()["families"]
        p = ev.freeze([task(i, "hard" if i < n else "easy") for i in range(2*n)], ENV, "search", "cold")
        rows = list(observations(p))
        for row in rows:
            if row["arm"] == "combined" and int(row["task"][1:]) < n:
                row["elapsedMs"] = 1700
        result = report(p, rows)
        self.assertEqual("fail", result["critical"][ev.digest("hard")]["ordinary"]["decision"])
        self.assertEqual("pass", result["critical"][ev.digest("easy")]["ordinary"]["decision"])
        self.assertEqual("fail", result["decision"])

    def test_bad_reported_total_cannot_be_replaced_by_a_derived_sum(self):
        a = witness.Attempt()
        witness.observe_reply(b'{"usage":{"total_tokens":-1,"prompt_tokens":10,"completion_tokens":7}}',
                              "application/json", a, "actor")
        self.assertEqual("invalid", ev.send(ev.digest("r"), 0, "main", a.usage)["kind"])

    def test_reused_accounts_unknown_phase_and_unreconciled_controls(self):
        p = plan()
        rows = list(observations(p))
        rows[1]["sends"][0]["phase"] = "unknown"
        self.assertIn("unreconciled", report(p, rows)["reasons"])
        rows = list(observations(p))
        trial = rows[1]["sends"][0]
        trial["account"] = trial["ledger"]["ref"] = rows[0]["sends"][0]["account"]
        with self.assertRaises(ValueError):
            report(p, rows)

    def test_no_automatic_promotion_with_unknown_cache_or_unbound_ledger(self):
        p = ev.freeze([task(0)], ENV, "search", "unknown")
        result = report(p, observations(p))
        self.assertIn("unknownCache", result["reasons"])
        p = plan()
        rows = list(observations(p))
        row = rows[0]
        row["sends"][0] = ev.send(row["run"], 0, "main", {"total_tokens": 1200})
        self.assertIn("unreconciled", report(p, rows)["reasons"])

    def test_incumbent_and_immutable_ordinary_are_independent(self):
        p = plan(ev.policy()["families"], incumbent="guarded")
        rows = list(observations(p))
        for row in rows:
            if row["arm"] == "guarded":
                for s in row["sends"]:
                    s["tokens"] = s["ledger"]["tokens"] = 500
        scored = report(p, rows)
        self.assertEqual("pass", scored["overall"]["ordinary"]["decision"])
        self.assertEqual("fail", scored["overall"]["incumbent"]["decision"])
        self.assertEqual("fail", scored["decision"])

    def test_no_extra_workspace_effects(self):
        import tempfile
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            (root/"docs").mkdir()
            (root/"docs/ready.txt").write_text("READY\n")
            (root/"docs/result.txt").write_text("answer\n")
            self.assertTrue(witness.unchanged(root, "answer"))
            (root/"other").touch()
            self.assertFalse(witness.unchanged(root, "answer"))
