"""Independent fixture grader for native Metamagic checks."""

import hashlib
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
from qualify_metamagic_checks import verified, transcript_valid


class CheckWitnessTests(unittest.TestCase):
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
