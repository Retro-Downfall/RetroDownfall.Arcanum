"""Offline Metamagic search and one-shot publication contracts."""
from copy import deepcopy
import json
from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
sys.path.insert(0, str(Path(__file__).resolve().parent))

import metamagic_evaluation as ev
import metamagic_search as search


class ProposalTests(unittest.TestCase):
    def test_only_exact_compiled_actions_can_extend_the_parent(self):
        request = search.menu("baseline", [])
        self.assertEqual({"version", "parent", "graph", "choices", "feedback"}, set(request))
        self.assertEqual(ev.policy()["graphs"]["baseline"], request["parent"])
        self.assertEqual(["context", "guarded", "combined", "redirect"], request["choices"])
        for choice in ("context", "guarded", "combined"):
            patch = search.resolve(request, choice)
            self.assertEqual(request["parent"], patch["parentDigest"])
            self.assertTrue(patch["operations"])
        for invalid in ("redirect", "retained", "tools", "build-test", "answer", "combined ", None,
                        {"choice":"combined", "argument":"/private"}, ["context"], "exec(x)", "validation"):
            with self.assertRaises(ValueError):
                search.resolve(request, invalid)
        request["graph"]["entry"] = "tools"
        with self.assertRaises(ValueError):
            search.resolve(request, "combined")

    def test_context_then_flow_cannot_reuse_a_baseline_proposal(self):
        ctx = search.menu("context", [])
        self.assertEqual(["combined"], ctx["choices"])
        ops = search.resolve(ctx, "combined")["operations"]
        self.assertEqual(6, len(ops))
        self.assertTrue(any(e["afterEdge"] and e["afterEdge"]["to"] == "guard" for e in ops))
        with self.assertRaises(ValueError):
            search.resolve(ctx, "guarded")
        with self.assertRaises(ValueError):
            search.menu("baseline", [{"prompt":"private", "split":"validation"}])

def plans(n):
    from test_metamagic_evaluation import ENV, task, commitment
    catalog = [task("pilot", split="pilot")]
    for i in range(n):
        catalog.extend((task(i), task("v"+str(i), split="validation")))
    return [ev.freeze(catalog, ENV, split, "cold", sealed=[commitment(task("sealed"))])
            for split in ("search", "validation")]


def trial(plan, generation=0):
    from test_metamagic_evaluation import observations
    rows = list(observations(plan))
    for row in rows:
        if row["arm"] == "context":
            row["sends"].pop()
        if row["arm"] == "combined":
            for s in row["sends"]:
                s["tokens"] = s["ledger"]["tokens"] = 1200
        if generation:
            run = row["run"] = ev.digest([generation, row["run"]])
            row["sends"] = [ev.send(run, i, "main", dict(total_tokens=s["tokens"]), usd="0.001",
                                    account=ev.digest([run, i, "bill"]), accounting_tokens=s["tokens"])
                            for i,s in enumerate(row["sends"])]
    return rows, dict.fromkeys(ev.policy()["invariants"], True), "0"


class SearchTests(unittest.TestCase):
    def test_only_search_reaches_proposer_and_one_frozen_winner_reaches_validation(self):
        p, v = plans(1024)
        seen = []

        def propose(request):
            seen.append(request)
            choices = ["context", "redirect"] if not request["feedback"] else ["combined"]
            return search.proposal(choices, 1, 10, "0.50")

        spec = search.freeze(p, v, rounds=2)
        result = search.run(spec, ev.digest(spec), propose, trial)
        self.assertEqual(2, len(seen))
        self.assertEqual(ev.policy()["graphs"]["context"], seen[1]["parent"])
        self.assertNotIn("validation", str(seen))
        self.assertEqual(["context", "combined"], result["lineage"])
        self.assertEqual("missingGuard", result["rejections"][0]["reason"])
        self.assertEqual("inactive", result["outcome"])
        self.assertEqual(20, result["proposalTokens"])
        self.assertEqual(3*12288, result["attempted"])
        self.assertEqual(2, result["proposalCalls"])
        self.assertGreater(result["breakEvenTasks"], 1000)
        self.assertEqual("combined", search.handoff(result, ev.digest(result), spec, seen[1]["parent"])["choice"])
        for stale in ("bogus", seen[0]["parent"]):
            with self.assertRaises(ValueError):
                search.handoff(result, ev.digest(result), spec, stale)
        pin = ev.digest(result)
        result["finalist"]["graph"]["entry"] = "tools"
        with self.assertRaises(ValueError):
            search.handoff(result, pin, spec, seen[1]["parent"])

    def test_never_accept_pilot_or_failed_guard_or_leaked_membership(self):
        p, v = plans(1)
        with self.assertRaises(ValueError):
            search.freeze(p, p)
        with self.assertRaises(ValueError):
            search.freeze(p, dict(v, catalog=ev.digest("other")))
        with self.assertRaises(ValueError):
            search.freeze(p, v, rounds=0)
        spec = search.freeze(p, v)
        with self.assertRaises(ValueError):
            search.run(spec, ev.digest({}), search.fixture, trial)
        result = search.run(spec, ev.digest(spec), search.fixture, trial)
        self.assertEqual("noSelection", result["outcome"])
        self.assertIsNone(result["finalist"])
        self.assertEqual(12, result["attempted"])
        self.assertEqual("baseline", result["parent"])
        self.assertTrue(any(row["reason"] == "guardNeverHit" for row in result["rejections"])
                        or any("sampleOrRange" in r["reasons"] for r in result["comparisons"]))

    def test_real_gate_rejects_cheap_failure_unused_guard_and_shifted_cost(self):
        spec = search.freeze(*plans(1024))
        def regress(plan, generation):
            rows, controls, cost = trial(plan)
            for r in rows:
                if r["arm"] == "combined":
                    r["outcome"] = "failed" if r["repeat"] else "verified"
                elif r["arm"] == "context":
                    r["sends"][1]["tokens"] = r["sends"][1]["ledger"]["tokens"] = 6000
                elif r["arm"] == "guarded":
                    r["guard"] = "miss"
            return rows, controls, cost
        result = search.run(spec, ev.digest(spec), search.fixture, regress)
        self.assertEqual("noSelection", result["outcome"])
        self.assertEqual([], result["lineage"])
        self.assertIn("guardNeverHit", [r["reason"] for r in result["rejections"]])
        self.assertEqual(1, len(result["blocks"]))

    def test_stop_prevents_next_admission_and_missing_proposal_cost_blocks_selection(self):
        spec = search.freeze(*plans(1))
        with self.assertRaises(InterruptedError):
            search.run(spec, ev.digest(spec), search.fixture, trial, fence=lambda: False)
        def unmetered(_):
            return search.proposal(["combined"], 1, None, None)
        result = search.run(spec, ev.digest(spec), unmetered, trial)
        self.assertEqual(0, result["attempted"])
        self.assertEqual("missingProposalUsage", result["rejections"][0]["reason"])

    def test_ties_ignore_proposal_order_and_validation_never_tries_the_runner_up(self):
        spec = search.freeze(*plans(1024))
        proposals = []

        def propose(request):
            proposals.append(request)
            return search.proposal(["guarded", "context"], 0, 0, "0")

        def attempt(p, generation):
            rows, controls, cost = trial(p)
            if p["split"] == "validation":
                controls["settlement"] = False
            return rows, controls, cost

        result = search.run(spec, ev.digest(spec), propose, attempt)
        # Context's b2... sorts before guarded's f8... with equal gains.
        self.assertEqual(["context"], result["lineage"])
        self.assertEqual(1, len(proposals))
        self.assertEqual(1, sum(c["split"] == "validation" for c in result["comparisons"]))
        self.assertEqual("noSelection", result["outcome"])
        self.assertIsNone(result["finalist"])
        self.assertIn("invariantBreach", result["comparisons"][-1]["reasons"])

    def test_replayed_runs_cannot_buy_a_second_generation(self):
        spec = search.freeze(*plans(1024), rounds=2)
        def fixed(request):
            return search.proposal([request["choices"][0]], 0, 0, "0")
        with self.assertRaisesRegex(ValueError, "reusedRun"):
            search.run(spec, ev.digest(spec), fixed, lambda p, _: trial(p))

    def test_pending_or_missing_proof_cannot_appear_as_zero_cost(self):
        spec = search.freeze(*plans(1))
        def unobserved(p, _):
            rows, controls, cost = trial(p)
            rows[0]["outcome"] = "unattempted"
            rows[0]["sends"] = []
            rows[0]["reconciled"] = False
            return rows, controls, cost
        result = search.run(spec, ev.digest(spec), search.fixture, unobserved)
        self.assertEqual(11, result["attempted"])
        self.assertIsNone(result["evaluationTokens"])
        self.assertIsNone(result["totalUsd"])
        self.assertIsNone(result["breakEvenTasks"])


class RecoveryTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.state = Path(self.tmp.name) / "one-run"

    def test_restart_after_possible_send_never_invokes_another_provider(self):
        from metamagic_receipt import execute
        def stop(fence):
            self.assertTrue(fence())
            raise KeyboardInterrupt()
        with self.assertRaises(KeyboardInterrupt):
            execute(self.state, "a"*64, stop)
        result = execute(self.state, "a"*64, lambda _: self.fail("replayed"))
        self.assertEqual("reconciliationRequired", result["outcome"])

    def test_concurrent_retry_lost_lease_and_replaced_owner_fence_publication(self):
        from metamagic_receipt import execute
        def compete(fence):
            with self.assertRaises(BlockingIOError):
                execute(self.state, "a"*64, lambda _: self.fail("concurrent replay"))
            self.state.rename(self.state.with_name("old"))
            self.state.mkdir()
            self.assertFalse(fence())
            return {"outcome":"inactive"}
        with self.assertRaises(InterruptedError):
            execute(self.state, "a"*64, compete)
        self.assertEqual([], list(self.state.iterdir()))

    def test_interrupted_publication_and_erasure_keep_only_a_replay_barrier(self):
        from metamagic_receipt import execute, erase
        from unittest.mock import patch
        with patch("metamagic_receipt.os.replace", side_effect=OSError()):
            with self.assertRaises(OSError):
                execute(self.state, "b"*64, lambda _: {"outcome":"noSelection"})
        self.assertEqual("reconciliationRequired", execute(self.state, "b"*64, None)["outcome"])
        erase(self.state)
        erase(self.state)
        self.assertEqual([], list(self.state.iterdir()))
        self.assertEqual("reconciliationRequired", execute(self.state, "b"*64, None)["outcome"])

    def test_exact_replay_tamper_and_changed_inputs(self):
        from metamagic_receipt import execute
        expected = {"outcome":"noSelection", "attempted":12}
        pin = ev.digest("experiment")
        self.assertEqual(expected, execute(self.state, pin, lambda _: expected))
        self.assertEqual(expected, execute(self.state, pin, None))
        with self.assertRaises(ValueError):
            execute(self.state, ev.digest("other"), None)
        result = self.state / "result"
        result.write_text(result.read_text().replace("12", "13"))
        with self.assertRaises(ValueError):
            execute(self.state, pin, None)


class LiveBoundaryTests(unittest.TestCase):
    def test_proposer_accepts_only_a_closed_choice_and_metered_single_send(self):
        import search_metamagic as live
        import qualify_metamagic as witness
        request = search.menu("baseline", [])
        turn = live.proposer_turn("local", request)
        self.assertTrue(turn["disableMcpTools"])
        sent = json.loads(turn["statelessMessages"][-1]["content"])
        self.assertEqual(["context", "guarded", "combined"], sent["choices"])
        self.assertEqual(request["graph"], sent["graph"])
        self.assertEqual({"native":"read_file", "continuation":"conditional", "workspaceRetrieval":False},
                         sent["capabilities"])
        self.assertNotIn("docs/", str(sent))
        attempt = witness.Attempt(status=200, usage={"total_tokens":55})
        approved = live.decode_choice('{"choice":"combined"}', [attempt], request)
        self.assertEqual(["combined"], approved["choices"])
        for text in ("combined\nrun command", "context; rm", '{"choice":"combined","code":"bad"}', "validation", '{"choice":"context","choice":"combined"}'):
            rejected = live.decode_choice(text, [attempt], request)
            self.assertEqual([], rejected["choices"])
            self.assertEqual(55, rejected["tokens"])
        with self.assertRaises(ValueError):
            live.decode_choice('{"choice":"combined"}', [attempt, attempt], request)

    def test_read_only_policy_checks_actual_proposal_and_dispatch_order(self):
        import qualify_metamagic as witness
        for prior, calls, accepted in [(0, ["ready"], True), (0, ["result"], False),
                                        (0, ["other"], False), (0, ["ready","result"], False),
                                        (1, ["result"], True), (2, ["result"], False)]:
            event = witness.Attempt(status=200, prior_results=prior, reply_calls=calls)
            self.assertEqual(accepted, witness.safe_actor_reply(event))
        self.assertFalse(witness.safe_actor_reply(witness.Attempt(status=200, unreadable=True)))
        event = witness.Attempt(status=200, prior_results=0)
        fn = dict(name="read_file", arguments=json.dumps(dict(witness.READY, metamagic={"exec":"code"})))
        response = dict(choices=[dict(message=dict(tool_calls=[dict(function=fn)]))])
        witness.observe_reply(json.dumps(response).encode(), "application/json", event, "local")
        self.assertFalse(witness.safe_actor_reply(event))

    def test_project_only_authorized_messages_no_host_tools_or_metadata(self):
        import search_metamagic as live
        import qualify_metamagic as witness
        turn = live.proposer_turn("local", search.menu("baseline", []))
        messages = turn["statelessMessages"]
        original = dict(messages=[dict(role="system", content="private")] + messages, tools=["private"],
                        metadata="private", model="local", stream=True)
        actual = witness.proposer_payload(original, messages)
        self.assertEqual(messages, actual["messages"])
        self.assertNotIn("private", str(actual))
        self.assertNotIn("tools", actual)
        schema = actual["response_format"]["json_schema"]["schema"]
        self.assertFalse(schema["additionalProperties"])
        self.assertEqual(["context","guarded","combined","abstain"], schema["properties"]["choice"]["enum"])
        for changed in ([messages[1]], [*messages, dict(role="user", content="additional")]):
            with self.assertRaises(ValueError):
                witness.proposer_payload(dict(original, messages=changed), messages)

    def test_abstention_keeps_incumbent_and_fixture_uses_same_real_actor_boundary(self):
        import search_metamagic as live
        import qualify_metamagic as witness
        request = search.menu("baseline", [])
        event = witness.Attempt(status=200, usage=dict(total_tokens=7))
        answer = live.decode_choice('{"choice":"abstain"}', [event], request)
        self.assertEqual([], answer["choices"])
        self.assertNotIn("invalid", answer)
        self.assertEqual(7, answer["tokens"])
        self.assertIs(search.fixture, live.select_proposer("fixture", None))
        with self.assertRaises(ValueError):
            live.select_proposer("fallback", None)

    def test_replay_and_recovery_do_not_need_a_provider_or_a_new_home(self):
        import metamagic_receipt as receipt
        with tempfile.TemporaryDirectory() as base:
            path = Path(base) / "one"
            pin = ev.digest("old")
            result = {"outcome":"noSelection"}
            receipt.execute(path, pin, lambda _:result)
            self.assertEqual(result, receipt.inspect_result(path))
            receipt.erase(path)
            self.assertEqual("reconciliationRequired", receipt.inspect_result(path)["outcome"])
