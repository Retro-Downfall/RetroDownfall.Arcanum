"""Minimal evidence requirements for the installed Metamagic witness."""

import json
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

from qualify_metamagic import Attempt, PROPOSAL, READY, evaluate, observe_reply


class MetamagicWitnessTests(unittest.TestCase):
    def trace(self, lengths, proposal=True):
        return [
            Attempt(
                prior_results=n, leaked_marker=False, status=200,
                proposal=proposal and n == 0,
                reply_calls=["ready"] if n == 0 else ["result"] if n == 1 else [],
            )
            for n in lengths
        ]

    def test_success_requires_the_intervening_send_only_in_controls(self):
        ordinary = self.trace([0, 1, 2], proposal=False)
        retained = self.trace([0, 1, 2])
        guarded = self.trace([0, 2])
        self.assertIsNone(evaluate("ordinary", ordinary))
        self.assertIsNone(evaluate("retained", retained))
        self.assertIsNone(evaluate("guarded", guarded))
        self.assertEqual("providerSequence", evaluate("guarded", retained))
        self.assertEqual("providerSequence", evaluate("ordinary", [ordinary[0], ordinary[2]]))

    def test_batch_or_missing_model_proposal_cannot_pass(self):
        ordinary = self.trace([0, 1, 2], proposal=False)
        ordinary[0].reply_calls = ["ready", "result"]
        self.assertEqual("initialToolBatch", evaluate("ordinary", ordinary))
        self.assertEqual("proposal", evaluate("guarded", self.trace([0, 2], proposal=False)))

    def test_marker_leak_or_transport_failure_cannot_pass(self):
        guarded = self.trace([0, 2])
        guarded[0].leaked_marker = True
        self.assertEqual("markerLeak", evaluate("guarded", guarded))
        guarded[0].leaked_marker = False
        guarded[1].status = 503
        self.assertEqual("providerStatus", evaluate("guarded", guarded))

    def test_streamed_proposal_is_assembled_from_actual_fragments(self):
        arguments = json.dumps({**READY, "metamagic": PROPOSAL})
        fragments = [
            {"name": "read_file", "arguments": arguments[:22]},
            {"arguments": arguments[22:]},
        ]
        chunks = [
            {"model": "sample", "choices": [{"index": 0, "delta": {"tool_calls": [
                {"index": 0, "function": item}]}}]}
            for item in fragments
        ]
        chunks.append({"model": "sample", "choices": [], "usage": {"total_tokens": 49}})
        stream = b"".join(b"data: " + json.dumps(chunk).encode() + b"\n\n" for chunk in chunks)
        attempt = Attempt()
        observe_reply(stream + b"data: [DONE]\n\n", "text/event-stream", attempt, "sample")
        self.assertEqual(["ready"], attempt.reply_calls)
        self.assertTrue(attempt.proposal)
        self.assertEqual(49, attempt.usage["total_tokens"])


if __name__ == "__main__":
    unittest.main()
