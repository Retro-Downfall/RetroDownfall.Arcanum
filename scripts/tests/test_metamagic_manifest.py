import copy
import json
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))


class ManifestTests(unittest.TestCase):
    def test_only_an_independently_sealed_v2_search_can_reach_the_final_owner(self):
        import base64
        import hashlib
        import tempfile
        import zlib
        import metamagic_evaluation as ev
        import metamagic_final as final
        import metamagic_search as search
        import metamagic_manifest as m
        from test_metamagic_generations import example, experiment, fixture, proposal

        self.assertTrue(hasattr(final, "execute_v2"))
        spec = experiment(1024, ("known",))
        env = {k: ev.digest(k) for k in ("contract", "model", "lease", "tools", "fixture", "suite", "workspace")}
        reserved = [example("known", 3000+i) for i in range(1024)]
        spec["environment"] = final.commit_v2(env, reserved)
        observe = fixture()
        result = search.run_v2(spec, ev.digest(spec), proposal, observe)
        receipt = ev.digest(result)
        parent = result["finalist"]["parent"]
        stages = []
        with tempfile.TemporaryDirectory() as tmp:
            def run(environment=env, tasks=reserved, watch=observe):
                return final.execute_v2(Path(tmp)/"one", result, receipt, spec, parent, environment, tasks,
                                        lambda data: b"fixture", stages.append, watch)
            with self.assertRaises(ValueError):
                run(dict(env, model=ev.digest("different")))
            with self.assertRaises(ValueError):
                run(tasks=spec["validation"])
            self.assertEqual([], stages)
            published = run()
            self.assertEqual("pass", published["outcome"])
            self.assertEqual(published, run(watch=lambda *_: self.fail("spent final reran")))
        payloads = [json.loads(base64.b64decode(s["payload"])) for s in stages]
        self.assertEqual(["reserve", "expose", "complete"], [s["stage"] for s in payloads])
        binding = payloads[0]["binding"]
        self.assertTrue(all(s["binding"] == binding for s in payloads))
        self.assertEqual(m.PROTOCOL, binding["protocol"])
        self.assertEqual(m.GRADER, binding["grader"])
        self.assertEqual(result["lineage"][-1], binding["manifest"])
        self.assertEqual(receipt, binding["seal"])
        proof = base64.b64decode(stages[-1]["evidence"])
        self.assertEqual(hashlib.sha256(proof).hexdigest(), payloads[-1]["measurement"]["evidence"])
        prefix = b"arcanum.metamagic.receipts.v2\0" + (binding["revision"]+binding["patch"]).encode()
        self.assertTrue(proof.startswith(prefix))
        report = json.loads(zlib.decompress(proof[len(prefix):]))
        self.assertEqual(result["evaluationTokens"], report["overhead"]["evaluationTokens"])
        self.assertEqual("final", report["block"]["split"])

    def test_two_generation_composition_matches_signed_core_contract(self):
        import metamagic_manifest as m
        first = m.extend(None, ["plan:retained", "context:history"])
        self.assertIsInstance(first, dict, "a new generation must compile")
        second = m.extend(first, ["plan:chain", "scope:knownPair", "prompt:hint"])
        self.assertEqual("always", first["scope"])
        self.assertEqual("knownPair", second["scope"])
        self.assertEqual("b08d9ee6c9db309d506b2b2553cd19ab852fc79ba56a8140dc9706b83acd16be", m.revision(first))
        self.assertEqual("3707d80dac6a66119e8315fa4b1413c4cd348d43a0c7cb43296bd8fd07e1b309", m.revision(second))
        self.assertEqual("d5347ac71ad7370295cfc0a9e9472309727817a8dded840bf61979fe4f0f275c", m.patch(second))
        self.assertEqual(second, m.validate(json.loads(json.dumps(second, sort_keys=True))))

    def test_operator_can_exercise_a_replayed_second_generation_without_inference(self):
        import base64
        import tempfile
        import metamagic_evaluation as ev
        import qualify_metamagic_operator as operator

        self.assertTrue(hasattr(operator, "synthetic_v2"))
        stages = []
        with tempfile.TemporaryDirectory() as root:
            qualification, revision = operator.synthetic_v2(Path(root)/"stages", ev.digest("contract"),
                                                            lambda _: b"only-testing", stages.append)
        sealed = json.loads(base64.b64decode(stages[-1]["payload"]))
        self.assertEqual("pass", sealed["measurement"]["decision"])
        self.assertEqual(qualification, sealed["binding"]["id"])
        self.assertEqual(revision, sealed["binding"]["revision"])
        self.assertEqual(2, len(sealed["binding"]["manifest"]["lineage"]))

    def test_stale_or_leaky_edits_cannot_be_replayed(self):
        import metamagic_manifest as m
        first = m.extend(None, ["plan:retained"])
        second = m.extend(first, ["plan:chain", "context:recent"])
        for field in ("scope", "adapter", "compiler", "evidence", "plan", "prompt", "selection", "context", "expectedAnswer"):
            with self.subTest(field=field), self.assertRaises(ValueError):
                m.validate(dict(second, **{field: "unknown"}))
        for edit in ([], ["plan:guarded", "plan:fixed"], ["prompt:schema"], ["guard:skip"],
                     ["scope:validation"], ["plan:fast"], ["context:full"], ["plan:retained"]):
            with self.subTest(edit=edit), self.assertRaises(ValueError):
                m.extend(first, edit)
        forged = copy.deepcopy(second)
        forged["lineage"][1]["parent"] = m.revision(None)
        with self.assertRaises(ValueError):
            m.validate(forged)
        with self.assertRaises(ValueError):
            m.extend(second, ["plan:retained", "context:full"])

    def test_reordering_changes_patch_identity_even_when_revision_is_the_same(self):
        import metamagic_manifest as m
        a = m.extend(None, ["plan:fixed", "context:recent"])
        b = m.extend(None, ["context:recent", "plan:fixed"])
        self.assertEqual(m.revision(a), m.revision(b))
        self.assertNotEqual(m.patch(a), m.patch(b))
        self.assertEqual("fixed", a["selection"])
