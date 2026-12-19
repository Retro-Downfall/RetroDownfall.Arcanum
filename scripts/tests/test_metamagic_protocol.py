"""V2 locks accept only opaque owner commitments. Fixtures never expose final examples."""
from copy import deepcopy
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
import metamagic_evaluation as v1
import metamagic_protocol as protocol


class MeasurementProtocolTests(unittest.TestCase):
    def setUp(self):
        self.rules = protocol.policy()
        self.environment = {key: protocol.digest(key) for key in protocol.BINDINGS}
        self.members = []
        for split in self.rules["splits"]:
            for stratum in self.rules["strata"]:
                item = {k: protocol.digest([split, stratum, k]) for k in protocol.COMMITMENTS}
                self.members.append(dict(item, split=split, stratum=stratum))

    def freeze(self):
        return protocol.freeze(self.members, self.environment)

    def test_v2_is_pinned_to_the_pre_tuning_design_and_existing_release_gate(self):
        self.assertEqual(2, self.rules["version"])
        self.assertEqual("e7173b194342fd37714fc4e3dd09e94ec68bcc40", self.rules["ordinaryCommit"])
        self.assertEqual(v1.digest(v1.policy()), self.rules["releaseGateV1"])
        self.assertEqual(protocol.PIN, protocol.digest(self.rules))
        self.assertNotEqual(v1.digest(self.rules), protocol.digest(self.rules))
        lock = self.freeze()
        self.assertEqual(lock, protocol.verify(lock, protocol.digest(lock)))
        self.members.reverse()
        self.assertEqual(lock, self.freeze())
        self.assertNotIn("members", lock)
        self.assertNotIn(self.members[0]["id"], str(lock))
        self.assertFalse(lock["meetsFamilyFloor"])
        self.assertEqual(7, lock["counts"]["final"]["families"])

    def test_each_leakage_identity_stays_in_one_family_and_partition(self):
        for key in protocol.COMMITMENTS:
            with self.subTest(key=key):
                other = self.members[-1]
                before = other[key]
                other[key] = self.members[0][key]
                with self.assertRaises(ValueError):
                    self.freeze()
                other[key] = before

    def test_equivalent_wordings_share_a_cluster_without_inflating_the_sample(self):
        self.members.append(dict(self.members[-1], id=protocol.digest("paraphrase")))
        final = self.freeze()["counts"]["final"]
        self.assertEqual(7, final["families"])
        self.assertEqual(8, final["tasks"])
        self.members[-1]["family"] = protocol.digest("inflated")
        with self.assertRaises(ValueError):
            self.freeze()

    def test_missing_final_stratum_or_raw_content_or_empty_bindings_are_refused(self):
        final = self.members.pop()
        with self.assertRaises(ValueError):
            self.freeze()
        self.members.append(dict(final, prompt="private"))
        with self.assertRaises(ValueError):
            self.freeze()
        self.members[-1] = dict(final, id="raw text")
        with self.assertRaises(ValueError):
            self.freeze()
        self.members[-1] = final
        self.environment.pop("model")
        with self.assertRaises(ValueError):
            self.freeze()

    def test_changed_measurements_or_membership_cannot_reuse_the_pin(self):
        lock = self.freeze()
        pin = protocol.digest(lock)
        for key in ("ordinaryCommit", "policy", "environment"):
            altered = deepcopy(lock)
            altered[key] = protocol.digest("other")
            with self.assertRaises(ValueError):
                protocol.verify(altered, pin)
        self.members[-1]["id"] = protocol.digest("replacement")
        with self.assertRaises(ValueError):
            protocol.verify(self.freeze(), pin)
        with self.assertRaises(ValueError):
            protocol.verify(dict(lock, policy=protocol.digest("new hypothesis")),
                            protocol.digest(dict(lock, policy=protocol.digest("new hypothesis"))))

    def test_family_floor_must_hold_in_every_final_stratum(self):
        floor = self.rules["sampling"]["minimumFamiliesPerCriticalStratum"]
        for stratum in self.rules["strata"]:
            for i in range(1, floor):
                row = {k: protocol.digest([stratum, k, i]) for k in protocol.COMMITMENTS}
                self.members.append(dict(row, split="final", stratum=stratum))
        self.assertTrue(self.freeze()["meetsFamilyFloor"])
        self.members.pop()
        self.assertFalse(self.freeze()["meetsFamilyFloor"])

    def test_malformed_lock_is_rejected_even_if_supplied_with_its_own_digest(self):
        for mutate in (lambda lock: lock["counts"]["final"].update(families=1),
                       lambda lock: lock["counts"]["final"].update(tasks=0),
                       lambda lock: lock.update(meetsFamilyFloor=True),
                       lambda lock: lock.update(partitions=None),
                       lambda lock: lock.update(version=2.0)):
            lock = self.freeze()
            mutate(lock)
            with self.assertRaises(ValueError):
                protocol.verify(lock, protocol.digest(lock))

    def test_archived_single_use_report_is_diagnostic_only(self):
        report = dict(contract="metamagic-guarded-read-v1", disposition="passed",
                      pairs=[[dict(mode="guarded", certifiedOmissions=1, sends=[{}, {}])]])
        self.assertEqual([dict(mode="guarded", reportedOmissions=1, physicalAttempts=2)],
                         protocol.read_v1(report))
        with self.assertRaises(ValueError):
            protocol.verify(report, protocol.digest(report))
        with self.assertRaises(ValueError):
            protocol.read_v1(dict(report, contract="metamagic-guarded-read-v2"))
        report["pairs"][0][0]["certifiedOmissions"] = 2
        with self.assertRaises(ValueError):
            protocol.read_v1(report)
