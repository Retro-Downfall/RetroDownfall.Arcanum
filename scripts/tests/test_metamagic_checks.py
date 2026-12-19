"""Independent fixture grader for native Metamagic checks."""

import hashlib
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
import qualify_metamagic_checks as checks
from qualify_metamagic_checks import verified, transcript_valid


class CheckWitnessTests(unittest.TestCase):
    def test_field_comparison_accepts_only_unique_typed_owner_data(self):
        receipt = checks.RangeReceipt("read-1", "native.read.v2", "completed", 17, False)
        source = ("read-1", "native.read.v2", "completedEndLine")
        target = ("native.read.v2", "endLine")

        def compare(rows, origin=source, destination=target):
            return checks.compare_field(rows, origin, destination, 17)

        self.assertTrue(compare([receipt]))
        self.assertFalse(compare([]))
        self.assertFalse(compare([receipt, receipt]))
        self.assertFalse(compare([receipt], destination=("native.read.v2", "startLine")))
        self.assertFalse(compare([receipt], origin=("read-2", *source[1:])))
        self.assertFalse(compare([receipt], origin=(*source[:2], "text")))
        self.assertFalse(checks.compare_field([receipt], source, target, 18))
        from dataclasses import replace
        for change in (dict(tainted=True), dict(status="failed"), dict(status="unknown"), dict(status="replayed"),
                       dict(completed_end_line="17"), dict(completed_end_line=True), dict(completed_end_line=None),
                       dict(owner="external.mcp")):
            self.assertFalse(compare([replace(receipt, **change)]))

    def test_independent_terminal_transcript_never_supplies_native_authority(self):
        # Even an external tool with the same name, a plausible receipt and exit zero cannot qualify.
        transcript = [{"event": "request", "tool": "read_file", "id": "read-1"},
                      {"event": "terminal", "id": "read-1", "exit": 0, "stdout": "completedEndLine=17",
                       "owner": "native.read.v2", "status": "completed", "completedEndLine": 17}]
        self.assertFalse(checks.compare_field(transcript, ("read-1", "native.read.v2", "completedEndLine"),
                                              ("native.read.v2", "endLine"), 17))

    def test_coding_work_never_batches_dependent_checks(self):
        self.assertTrue(transcript_valid("build-verify", [0, 3], "verified"))
        self.assertTrue(transcript_valid("build-test", [0, 2, 3], "verified"))
        self.assertTrue(transcript_valid("build-serial", [0, 1, 2, 3], "verified"))
        self.assertTrue(transcript_valid("build-verify", [0, 2], "required-fail"))
        self.assertTrue(transcript_valid("build-verify", [0, 0], "partial"))
        self.assertFalse(transcript_valid("build-verify", [0, 0], "verified"))
        self.assertFalse(transcript_valid("build-verify", [0, 0, 1], "partial"))
        for case in ("required-fail", "partial", "misleading", "skip", "zero"):
            self.assertFalse(transcript_valid("build-verify", [0, 3], case))

    def test_live_observer_binds_the_actor_call_and_grade_to_the_project(self):
        proposal = dict(checks.BUILD, metamagic=checks.VERIFY_CONTROL)
        call = dict(id="root", name="workspace_check", arguments=proposal)
        sends = [dict(reply=dict(toolCalls=[call], modelNames=["fixture"], content="")),
                 dict(reply=dict(toolCalls=[], modelNames=["fixture"], content="FAIL"))]
        calls = [dict(callId="root")]
        history = [dict(role="assistant", content="FAIL")]
        self.assertTrue(checks.live_grade(sends, "fixture", calls, history, "required-fail"))
        self.assertFalse(checks.live_grade(sends, "fixture", calls, history, "verified"))
        self.assertFalse(checks.live_grade(sends, "fixture", calls, [], "required-fail"))
        call["arguments"] = checks.BUILD
        self.assertFalse(checks.live_grade(sends, "fixture", calls, history, "required-fail"))

    def test_success_requires_an_exact_result_and_an_explicit_exit(self):
        observed = hashlib.sha256(b"CheckedTest.Required|Passed").hexdigest()
        valid = dict(status="ok", exit=0, total=1, passed=1, failed=0, skipped=0, identity=observed)
        self.assertTrue(verified(valid))
        for key in valid:
            self.assertFalse(verified({k: v for k, v in valid.items() if k != key}))
        for change in (dict(exit=1), dict(status="failed"), dict(total=0, passed=0), dict(skipped=1),
                       dict(failed=1), dict(identity="Passed"), dict(identity=hashlib.sha256(b"Other|Passed").hexdigest())):
            self.assertFalse(verified(valid | change))

    def test_the_two_real_exchanges_must_bracket_the_missing_send(self):
        self.assertTrue(transcript_valid("build-test", [0, 2]))
        self.assertTrue(transcript_valid("build-serial", [0, 1, 2]))
        self.assertFalse(transcript_valid("build-test", [0, 1, 2]))
        self.assertFalse(transcript_valid("build-test", [0, 1]))
        self.assertFalse(transcript_valid("build-serial", [0, 2]))
