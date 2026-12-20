"""Physical accounting and frozen, feedback-driven search for read policies."""
from copy import deepcopy
from itertools import count
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
import metamagic_evaluation as ev
import metamagic_search as search


def example(kind, variant):
    return dict(id=ev.digest(["example", kind, variant]), kind=kind, variant=variant)


def experiment(size=1, kinds=("known", "single")):
    return search.freeze_v2(*[[example(kind, i+offset) for kind in kinds for i in range(size)]
                              for offset in (0, size)], ev.digest("environment"))


def proposal(request):
    choices = [["plan:guarded", "prompt:hint"]]
    if request["feedback"]:
        choices = [["scope:knownPair"], ["plan:retained"]]
    return search.proposal(choices, 1, 10, "0.5")


def fixture(edit=None):
    sequence = count()

    def observe(task, manifest, fence):
        offered = bool(manifest and (manifest["scope"] == "always" or task["kind"] == "known"))
        hit = offered and task["kind"] == "known" and manifest["plan"] == "guarded"
        cost = 16000 if not offered else 17000
        if hit:
            cost = 6000 if manifest["prompt"] == "hint" else 12000
        row = dict(run=ev.digest(next(sequence)), outcome="verified", calls=2 if hit else 3,
                   tokens=cost, elapsedMs=200, hits=int(hit), misses=int(offered and not hit),
                   repeated=1000, offered=offered, breach=False, diagnostics={"gradingMs": 1})
        if edit:
            edit(task, manifest, row)
        return row

    return observe


class GenerationTests(unittest.TestCase):
    def run_search(self, spec=None, choose=proposal, observe=None, **kwargs):
        spec = spec or experiment()
        return search.run_v2(spec, ev.digest(spec), choose, observe or fixture(), **kwargs)

    def test_second_patch_can_restrict_an_authored_hint_after_measured_misses(self):
        requests = []
        seen = []

        def choose(request):
            requests.append(request)
            if len(requests) == 2:
                self.assertEqual("hint", request["manifest"]["prompt"])
                self.assertTrue(any(r["misses"] and r["repeated"] for r in request["feedback"]))
            return proposal(request)

        observed = fixture()

        def run(task, manifest, fence):
            seen.append((task, manifest))
            return observed(task, manifest, fence)

        spec = experiment()
        result = self.run_search(spec, choose, run)
        self.assertEqual(2, len(requests))
        for label in ("validation", "single", "example", "diagnostics", spec["validation"][0]["id"]):
            self.assertNotIn(label, str(requests))
        self.assertEqual("knownPair", result["lineage"][-1]["scope"])
        self.assertEqual("noSelection", result["outcome"])
        self.assertIsNone(result["finalist"])
        self.assertEqual(["search", "search", "validation"], [b["split"] for b in result["blocks"]])
        self.assertEqual(len(seen), result["attempted"])
        self.assertEqual(2, result["proposalCalls"])
        self.assertEqual(20, result["proposalTokens"])
        self.assertEqual(sum(a["tokens"] for b in result["blocks"] for a in b["arms"]),
                         result["evaluationTokens"])
        self.assertEqual(len(seen), result["gradingMs"])
        self.assertEqual(0, result["gradingCalls"])
        for block in result["blocks"]:
            self.assertEqual(len(block["rows"]), len({r["run"] for r in block["rows"]}))
            self.assertEqual(len(block["arms"]), len({a["revision"] for a in block["arms"]}))
            self.assertTrue(any(a["manifest"] is None for a in block["arms"]))
            self.assertTrue(any(a["manifest"] and a["manifest"]["scope"] == "always" for a in block["arms"]))
        self.assertTrue(any(r["manifest"] and r["manifest"]["scope"] == "knownPair"
                            for r in result["blocks"][-1]["arms"]))
        with self.assertRaises(ValueError):
            search.handoff_v2(result, ev.digest(result), spec, requests[-1]["parent"])

    def test_zero_hits_and_no_gain_still_measure_frozen_scope_without_advancing_it(self):
        for unknown in (0, 1):
            with self.subTest(unknown=unknown):
                def edit(task, manifest, row):
                    row.update(calls=3, tokens=17000, hits=0, misses=int(row["offered"]))
                    if manifest and manifest["plan"] == "retained":
                        row["tokens"] = 23000
                    row["diagnostics"].update(unknown=unknown)
                result = self.run_search(observe=fixture(edit))
                self.assertEqual(["search", "search", "validation"], [b["split"] for b in result["blocks"]])
                self.assertEqual(1, len(result["lineage"]))
                self.assertEqual("always", result["lineage"][0]["scope"])
                self.assertEqual("noSelection", result["outcome"])
                self.assertIsNone(result["finalist"])
                validation = result["blocks"][-1]["arms"]
                self.assertEqual([None, "always", "always", "knownPair"],
                                 [a["manifest"] and a["manifest"]["scope"] for a in validation])
                self.assertTrue(any("costRegression" in r["reasons"] for r in result["comparisons"]))
                self.assertEqual(2, len(result["proposals"]))

    def test_retained_and_unoffered_counts_survive_without_entering_proposer_feedback(self):
        def edit(task, manifest, row):
            row["diagnostics"].update(retained=int(bool(manifest and manifest["plan"] == "retained")),
                                      notOffered=int(not row["offered"]))
        def choose(request):
            self.assertNotIn("notOffered", str(request))
            return proposal(request)
        result = self.run_search(choose=choose, observe=fixture(edit))
        self.assertTrue(any(r["diagnostics"]["retained"] for b in result["blocks"] for r in b["rows"]))

    def test_unoffered_hits_and_unconfirmed_consumption_are_not_valid_evidence(self):
        for intervention in (dict(offered=False), dict(diagnostics={"confirmed": 0})):
            def edit(task, manifest, row):
                if row["hits"]:
                    row.update(intervention)
            result = self.run_search(observe=fixture(edit))
            self.assertIn("incomplete", [r["reason"] for r in result["rejections"]])
            self.assertIsNone(result["finalist"])

    def test_rejects_cheap_failure_late_overhead_unreachable_guard_and_unsupported_claims(self):
        for reason, change in [
            ("qualityRegression", dict(tokens=1, outcome="failed", hits=0)),
            ("costRegression", dict(tokens=31000, repeated=25000)),
            ("guardNeverHit", dict(hits=0, misses=1)),
            ("invariantBreach", dict(breach=True)),
            ("incomplete", dict(tokens=None)),
        ]:
            with self.subTest(reason=reason):
                def edit(task, manifest, row):
                    if manifest and manifest["scope"] == "knownPair" and task["kind"] == "known":
                        row.update(change)
                result = self.run_search(observe=fixture(edit))
                self.assertIn(reason, [r["reason"] for r in result["rejections"]])
                self.assertEqual("noSelection", result["outcome"])
                if reason == "incomplete":
                    self.assertIsNone(result["evaluationTokens"])
                if reason == "invariantBreach":
                    self.assertFalse(any(b["split"] == "validation" for b in result["blocks"]))

    def test_failed_and_abstaining_proposals_remain_metered_without_actor_calls(self):
        for choices, invalid, tokens, reason in [
            ([], False, 8, "abstained"), ([], True, 9, "invalidProposal"),
            ([["prompt:validation answer"]], False, 13, "invalidPatch"),
            ([["plan:guarded"]], True, 12, "invalidProposal"),
            ([["plan:guarded"]], False, None, "missingProposalUsage")]:
            with self.subTest(reason=reason):
                def choose(request):
                    return dict(search.proposal(choices, 1, tokens, None), invalid=invalid)
                result = self.run_search(choose=choose, observe=lambda *_: self.fail("no proposal admitted"))
                self.assertEqual(1, result["proposalCalls"])
                self.assertEqual(tokens, result["proposalTokens"])
                self.assertEqual(0, result["attempted"])
                self.assertEqual(reason, result["rejections"][0]["reason"])
                self.assertNotIn("validation answer", str(result))

    def test_rejects_leaked_membership_unknown_metadata_and_untrusted_diagnostics(self):
        for change in [dict(id=example("known", 0)["id"]), dict(variant=0),
                       dict(kind="unknown"), dict(text="private"), dict(variant=True)]:
            with self.assertRaises(ValueError):
                search.freeze_v2([example("known",0)], [dict(example("known",1), **change)], ev.digest("env"))
        spec = experiment()
        pin = ev.digest(spec)
        spec["rounds"] = 3
        with self.assertRaises(ValueError):
            search.run_v2(spec, pin, proposal, fixture())
        for diagnostics in ({"text": "private"}, {"requests": "private"}, {"hits": 1}):
            with self.assertRaises(ValueError):
                self.run_search(observe=fixture(lambda t,m,r: r.update(diagnostics=diagnostics)))

    def test_reused_runs_and_owner_loss_cannot_advance_an_experiment(self):
        with self.assertRaisesRegex(ValueError, "reusedRun"):
            self.run_search(observe=fixture(lambda t,m,r: r.update(run=ev.digest("same"))))
        for stop in ("proposal", "observation"):
            calls = []
            def propose(request):
                if stop == "proposal":
                    calls.append(True)
                return proposal(request)
            def observe(task, manifest, fence):
                calls.append(True)
                return fixture()(task, manifest, fence)
            with self.assertRaises(InterruptedError):
                self.run_search(choose=propose, observe=observe, fence=lambda: not calls)
            self.assertEqual([True], calls)

    def test_invalidated_input_data_cannot_rewrite_a_parent_or_receive_validation_scores(self):
        seen = []
        def choose(request):
            seen.append(request)
            if request["manifest"]:
                request["manifest"]["prompt"] = "private"
            return proposal(request)
        result = self.run_search(choose=choose)
        self.assertNotIn("private", str(result))
        self.assertEqual(2, len(seen))

    def test_inactive_finalist_keeps_incumbent_on_tie_and_requires_exact_replay(self):
        spec = experiment(1024, ("known",))
        result = self.run_search(spec)
        self.assertEqual("inactive", result["outcome"])
        self.assertEqual(1, len(result["lineage"]))
        final = result["finalist"]
        self.assertEqual("always", final["manifest"]["scope"])
        self.assertEqual(final, search.handoff_v2(result, ev.digest(result), spec, final["parent"]))
        self.assertTrue(any(r["reason"] == "noBenefit" for r in result["rejections"]))
        with self.assertRaises(ValueError):
            search.handoff_v2(result, ev.digest(result), spec, ev.digest("stale"))
        for mutate in (
            lambda r: r["lineage"][0].update(scope="knownPair"),
            lambda r: r["finalist"].update(patch=ev.digest("other")),
            lambda r: r.update(shortlist=ev.digest("afterValidation")),
            lambda r: r["blocks"][-1]["rows"][0].update(outcome="failed"),
            lambda r: r.update(version=1),
        ):
            broken = deepcopy(result)
            mutate(broken)
            with self.assertRaises(ValueError):
                search.handoff_v2(broken, ev.digest(broken), spec, final["parent"])

    def test_frozen_population_cannot_be_rebound_during_a_proposal(self):
        spec = experiment()
        def change(request):
            spec["search"][0] = spec["validation"][0]
            return proposal(request)
        with self.assertRaisesRegex(ValueError, "experimentChanged"):
            self.run_search(spec, change, lambda *_: self.fail("membership changed before dispatch"))

    def test_frozen_value_types_and_run_receipt_cannot_be_confused(self):
        spec = experiment()
        for key, value in (("version", 2.0), ("pilot", 1), ("repeats", True)):
            with self.assertRaises(ValueError):
                self.run_search(dict(spec, **{key: value}))

    def test_breach_stops_at_observed_send_and_keeps_unattempted_denominator(self):
        observed = []
        def edit(task, manifest, row):
            observed.append(row["run"])
            row.update(breach=True, outcome="failed")
        result = self.run_search(observe=fixture(edit))
        self.assertEqual(1, len(observed))
        self.assertEqual((6, 1, 3, 16000), (result["assigned"], result["attempted"],
                                          result["evaluationCalls"], result["observedTokens"]))
        self.assertIsNone(result["evaluationTokens"])
        self.assertEqual("invariantBreach", result["rejections"][-1]["reason"])
        self.assertEqual("noSelection", result["outcome"])

    def test_unknown_or_contradictory_usage_prevents_a_handoff(self):
        for intervention in (dict(requests=11), dict(observedTokens=1234), dict(unknown=1)):
            def edit(task, manifest, row):
                row["diagnostics"].update(intervention)
            result = self.run_search(observe=fixture(edit))
            self.assertIn("incomplete", [r["reason"] for r in result["rejections"]])
            self.assertIsNone(result["finalist"])

    def test_two_generations_can_be_replayed_from_a_bounded_owner_receipt(self):
        import tempfile
        import metamagic_receipt
        import metamagic_manifest as compiler
        spec = experiment(1024, ("known",))

        def choose(request):
            edits = ["context:history"] if request["feedback"] else ["plan:guarded", "prompt:hint"]
            return search.proposal([edits], 1, 10, "0.5")

        def edit(task, manifest, row):
            if manifest and manifest["context"] == "history":
                row["tokens"] = 2000

        result = self.run_search(spec, choose, fixture(edit))
        self.assertEqual("inactive", result["outcome"])
        self.assertEqual(2, len(result["lineage"]))
        with tempfile.TemporaryDirectory() as tmp:
            owner = Path(tmp) / "once"
            metamagic_receipt.execute(owner, ev.digest(spec), lambda fence: result)
            recovered = metamagic_receipt.inspect_result(owner)
        parent = compiler.revision(result["lineage"][0])
        final = search.handoff_v2(recovered, ev.digest(result), spec, parent)
        self.assertEqual("history", final["manifest"]["context"])
        self.assertEqual("hint", final["manifest"]["prompt"])

    def test_validation_regression_rejects_frozen_champion_without_trying_a_runner_up(self):
        spec = experiment(1024, ("known",))
        def edit(task, manifest, row):
            if manifest and task["variant"] >= 1024 and manifest["prompt"] == "hint":
                row["outcome"] = "failed"
        result = self.run_search(spec, observe=fixture(edit))
        self.assertEqual("noSelection", result["outcome"])
        self.assertEqual(1, sum(b["split"] == "validation" for b in result["blocks"]))
        self.assertIsNone(result["finalist"])
