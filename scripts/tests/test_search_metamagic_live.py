"""Predeclared policy and identity of the live, offline two-generation comparison."""
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import metamagic_evaluation as ev
import metamagic_manifest as compiler
import search_metamagic as live


class LiveTests(unittest.TestCase):
    def test_disjoint_uncoached_population_is_frozen_before_feedback(self):
        self.assertTrue(hasattr(live, "population"))
        spec = live.population(ev.digest("runtime"))
        self.assertEqual(2, spec["rounds"])
        self.assertTrue(spec["pilot"])
        for split in ("search", "validation"):
            tasks = spec[split]
            self.assertEqual({"known", "dependent", "changed", "failed", "single", "judgment"},
                             {t["kind"] for t in tasks})
            self.assertEqual(6, len({t["id"] for t in tasks}))
        self.assertTrue({t["variant"] for t in spec["search"]}.isdisjoint(t["variant"] for t in spec["validation"]))

    def test_second_edit_requires_observed_avoidable_work_from_this_parent(self):
        self.assertTrue(hasattr(live, "propose_edits"))
        first = live.propose_edits(dict(generation=1, manifest=None, feedback=[]))
        self.assertEqual([["plan:guarded", "prompt:hint"]], first["choices"])
        self.assertEqual((0, 0), (first["calls"], first["tokens"]))
        parent = compiler.extend(None, first["choices"][0])
        def second(misses, repeated, revision):
            return live.propose_edits(dict(generation=2, manifest=parent, parent=compiler.revision(parent),
                feedback=[dict(revision=revision, misses=misses, repeated=repeated, hits=1)]))["choices"]
        self.assertEqual([], second(0, 0, compiler.revision(parent)))
        self.assertEqual([], second(2, 10, compiler.revision(None)))
        for values in ((2, 0), (0, 1000)):
            choices = second(*values, compiler.revision(parent))
            self.assertIn(["scope:knownPair"], choices)
            self.assertIn(["plan:retained"], choices)

    def test_live_schedule_retains_all_controls_and_never_selects_from_a_pilot(self):
        from test_metamagic_generations import fixture

        spec = live.population(ev.digest("runtime"))
        pilot = live.search.run_v2(spec, ev.digest(spec), live.propose_edits, fixture())
        self.assertEqual("noSelection", pilot["outcome"])
        self.assertEqual([18, 30, 24], [b["assigned"] for b in pilot["blocks"]])
        self.assertEqual(72, pilot["attempted"])
        for block in pilot["blocks"]:
            self.assertIsNone(block["arms"][0]["manifest"])
            self.assertEqual(compiler.extend(None, ["plan:guarded"]), block["arms"][1]["manifest"])
