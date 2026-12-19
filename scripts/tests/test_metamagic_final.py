"""The independent owner decides which effect facts prove success."""
from copy import deepcopy
from pathlib import Path
import sys
import unittest

sys.path[:0] = [str(Path(__file__).resolve().parent), str(Path(__file__).resolve().parents[1])]

import metamagic_evaluation as ev
import metamagic_search as search
from test_metamagic_evaluation import task, ENV, commitment
from test_metamagic_search import trial
import metamagic_final as final


class Qualification(unittest.TestCase):
    def test_identity_bound_results_and_complete_independent_process_evidence(self):
        expected = dict(kind="read", workspace=ev.digest("source"), marker="ok", reads=["first", "second"])
        observed = dict(expected, run="run", assignment="cell", grader="owner")
        self.assertTrue(final.grade(expected, observed, "run", "cell", "owner"))
        for change in (dict(run="other"), dict(grader="actor"), dict(assignment="stale"), dict(marker="ok!"),
                       dict(workspace="wrong"), dict(reads=["second", "first"]), dict(reads=["second"])):
            self.assertFalse(final.grade(expected, dict(observed, **change), "run", "cell", "owner"))
        check = dict(kind="process", workspace=expected["workspace"], exit=0, required=["one", "two"])
        result = dict(check, run="run", assignment="cell", grader="owner", completed=True, complete=True,
                      passed=["one", "two"], skipped=0, failed=0, independent=True)
        self.assertTrue(final.grade(check, result, "run", "cell", "owner"))
        for change in (dict(complete=False), dict(completed=False), dict(exit=1), dict(skipped=1),
                       dict(independent=False), dict(passed=["one"]), dict(failed=1)):
            self.assertFalse(final.grade(check, dict(result, **change), "run", "cell", "owner"))

    def test_final_evidence_preserves_only_matching_single_use_commitments(self):
        # A one-family sample exercises the evidence shape without claiming release eligibility.
        plan = dict(ev.freeze([task(1)], ENV, "search", "cold"), split="final")
        rows, holds, _ = trial(plan)
        t = plan["tasks"][0]
        expected = dict(kind="read", workspace=t["workspace"], marker="private", reads=["a", "b"])
        facts = [dict(expected, run=row["run"], assignment=row["id"], grader=ENV["grader"]) for row in rows]

        def score(spec=plan):
            return final.score(spec, ev.digest(spec), rows, holds, {t["id"]: expected}, facts, None, None)

        original = score()
        self.assertTrue(all("callbackEvidence" not in e for e in original["evidence"]))
        for row, observed in zip(rows, facts, strict=True):
            links = [ev.digest(["callback", row["id"]])] if row["guard"] == "hit" else []
            observed["callbackEvidence"] = links
            row["callbackEvidence"] = links.copy()

        report = score()
        self.assertEqual(original["overall"], report["overall"])
        self.assertNotEqual(original["evidenceRoot"], report["evidenceRoot"])
        self.assertNotIn("private", str(report))
        for row, evidence in zip(rows, report["evidence"], strict=True):
            self.assertEqual(row["callbackEvidence"], evidence["callbackEvidence"])
            self.assertEqual((row["id"], row["run"]), (evidence["assignment"], evidence["run"]))

        first, second, *_ = [i for i, row in enumerate(rows) if row["guard"] == "hit"]
        good = rows[first]["callbackEvidence"].copy()
        facts[first]["callbackEvidence"].clear()
        self.assertEqual(good, report["evidence"][first]["callbackEvidence"])
        with self.assertRaisesRegex(ValueError, "callbackEvidence"):
            score()
        facts[first]["callbackEvidence"] = good
        facts[first], facts[second] = (dict(facts[first], callbackEvidence=facts[second]["callbackEvidence"]),
                                       dict(facts[second], callbackEvidence=good))
        with self.assertRaisesRegex(ValueError, "callbackEvidence"):
            score()
        facts[second]["callbackEvidence"] = rows[second]["callbackEvidence"]
        for bad in (None, good[0], [], [good[0].upper()], ["raw argument"], [1], good * 2,
                    [good[0], ev.digest("other")], rows[second]["callbackEvidence"]):
            rows[first]["callbackEvidence"] = facts[first]["callbackEvidence"] = bad
            with self.assertRaisesRegex(ValueError, "callbackEvidence"):
                score()

        rows[first]["callbackEvidence"] = facts[first]["callbackEvidence"] = good
        with self.assertRaisesRegex(ValueError, "pin"):
            score(dict(plan, version=2))
        rows[0]["callbackEvidence"] = facts[0]["callbackEvidence"] = [ev.digest("ordinary")]
        with self.assertRaisesRegex(ValueError, "callbackEvidence"):
            score()

    def test_final_membership_and_seal_cannot_be_substituted(self):
        catalog = [task("p", split="pilot")]
        for i in range(1024):
            catalog.extend([task(i), task("v"+str(i), split="validation")])
        reserved = [task("sealed", split="final")]
        spec = search.freeze(*(ev.freeze(catalog, ENV, split, "cold", sealed=list(map(commitment, reserved)))
                               for split in ("search", "validation")))
        result = search.run(spec, ev.digest(spec), search.fixture, trial)
        parent = ev.policy()["graphs"]["baseline"]
        receipt = ev.digest(result)
        def freeze(tasks=reserved, candidate=result, pin=receipt):
            return final.freeze(candidate, pin, spec, parent, catalog, tasks)
        plan = freeze()
        self.assertEqual("final", plan["split"])
        rows, holds, _ = trial(plan)
        checks = {t["id"]: dict(kind="read", workspace=t["workspace"], marker="ok", reads=["a","b"])
                  for t in reserved}
        facts = [dict(checks[r["task"]], run=r["run"], assignment=r["id"], grader=ENV["grader"]) for r in rows]
        report = final.score(plan, ev.digest(plan), rows, holds, checks, facts, result["totalUsd"], "0")
        self.assertEqual("inconclusive", report["decision"])
        self.assertEqual(12, len(report["evidence"]))
        witness = report["evidence"][0]
        self.assertEqual(witness["expectedFacts"], witness["observedFacts"])
        self.assertEqual([ev.digest("a"), ev.digest("b")], witness["expectedFacts"]["reads"])
        self.assertEqual(rows[0]["sends"][0]["account"], witness["accounting"][0]["account"])
        changed = deepcopy(facts)
        changed[0]["marker"] = "private-wrong"
        failed = final.score(plan, ev.digest(plan), rows, holds, checks, changed, None, None)
        self.assertEqual("failed", failed["evidence"][0]["outcome"])
        self.assertNotIn("private-wrong", str(failed))
        self.assertNotEqual(failed["evidenceRoot"], report["evidenceRoot"])
        import tempfile
        events = []
        def send(envelope):
            import base64, json
            body = json.loads(base64.b64decode(envelope["payload"]))
            events.append(body["stage"])
            self.assertEqual(ENV["runtime"], body["binding"]["contract"])
            if body["stage"] == "complete":
                self.assertEqual("inconclusive", body["measurement"]["decision"])
                self.assertIn("evidence", envelope)
        def observe(active, fence):
            self.assertTrue(fence())
            self.assertEqual(plan, active)
            events.append("observe")
            return rows, holds, facts, "0"
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "owner"
            def qualify(call):
                return final.execute(path, result, receipt, spec, parent, catalog, reserved, checks,
                                     ENV["runtime"], lambda payload: b"test", send, call)
            winner = qualify(observe)
            self.assertEqual(["reserve", "expose", "observe", "complete"], events)
            self.assertEqual(winner, qualify(observe))
            self.assertEqual(4, len(events))
            path = Path(tmp) / "interrupted"
            with self.assertRaises(InterruptedError):
                qualify(lambda *_: (_ for _ in ()).throw(InterruptedError()))
            self.assertEqual("reconciliationRequired", qualify(observe)["outcome"])
            self.assertEqual(6, len(events))
        with self.assertRaises(ValueError):
            freeze([task("other", split="final")])
        edited = deepcopy(result)
        edited["finalist"]["patch"] = ev.digest("edited")
        with self.assertRaises(ValueError):
            freeze(candidate=edited, pin=ev.digest(edited))
        with self.assertRaises(ValueError):
            freeze(pin=ev.digest("old"))
        with self.assertRaises(ValueError):
            final.score(plan, ev.digest(plan), rows, holds, checks, facts[::-1], None, None)
