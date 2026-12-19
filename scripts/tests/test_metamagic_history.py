import io
import json
import time
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

import metamagic_history as history
import qualify_metamagic_chain as chain


class HistoryTests(unittest.TestCase):
    def test_wire_replay_and_retry_do_not_leak_payloads(self):
        observe = history.Wire()
        request = {"tools": [{"function": {"description": "secret"}}],
                   "messages": [{"role": "system", "content": "secret"},
                                {"role": "user", "content": "run"},
                                {"role": "tool", "content": "secret", "tool_call_id": "r1"}]}
        first = observe.measure(request)
        self.assertEqual(first["prefixBytes"], 0)
        again = observe.measure(request)
        self.assertTrue(again["exactReplay"])
        self.assertGreater(again["reusedBytes"]["toolHistory"], 0)
        self.assertGreater(again["reusedBytes"]["declarations"], 0)
        request["messages"][-1]["content"] = "changed"
        last = observe.measure(request)
        self.assertLess(last["prefixBytes"], again["prefixBytes"])
        self.assertEqual(last["reusedBytes"]["toolHistory"], 0)
        self.assertNotIn("secret", json.dumps([first, again, last]))

    def test_incomplete_answers_or_unknown_usage_never_win(self):
        arm = {"disposition": "passed", "costs": {"forwarded": 6, "totalTokens": 100}}
        for disposition, total in [("inconclusive", 50), ("passed", None)]:
            other = {"disposition": disposition, "costs": {"forwarded": 6, "totalTokens": total}}
            self.assertIsNone(history.savings(arm, other))
        self.assertEqual(0, history.savings(arm, arm))

    def test_first_token_ignores_role_and_preserves_original_sse_bytes(self):
        item = {}
        data = (b'data: {"choices":[{"delta":{"role":"assistant"}}]}\n\n'
                b'data: {"choices":[{"delta":{"content":"answer"}}]}\n\ndata: [DONE]\n\n')
        self.assertEqual(data, history.observe_response(io.BytesIO(data), item, time.monotonic()))
        self.assertIn("firstTokenMs", item)
        self.assertNotIn("answer", json.dumps(item))

    def test_retry_cost_is_retained_with_unknown_usage_and_no_misaligned_completion(self):
        wire = history.Wire()
        request = {"messages": [{"role": "user", "content": "secret"}]}
        attempts = [dict(status=503, attempted=True, forwarded=True, wire=wire.measure(request)),
                    dict(status=200, attempted=True, forwarded=True, wire=wire.measure(request),
                         reply={"usage": {"total_tokens": 120, "prompt_tokens_details": {"cached_tokens": 10},
                                          "completion_tokens_details": {"reasoning_tokens": 5}}})]
        costs = chain.summarize_sends(attempts, [{"usage": {"totalTokens": 120}}])
        self.assertEqual(costs["observedTotalTokens"], 120)
        self.assertIsNone(costs["totalTokens"])
        self.assertIsNone(costs["sends"][0]["hostUsage"]["total"])
        self.assertTrue(costs["sends"][1]["attribution"]["exactReplay"])
        self.assertEqual(costs["sends"][1]["usage"]["cached"], 10)
        self.assertEqual(costs["sends"][1]["usage"]["reasoning"], 5)
        self.assertNotIn("secret", json.dumps(costs))

    def test_fixture_cannot_retrieve_the_decisive_answer(self):
        files, prompt = history.fixture("HIDDEN")
        self.assertNotIn("HIDDEN", prompt)
        inputs = [prompt, history.INDEX, files["docs/result.txt"]]
        wire = history.Wire()
        response = wire.embedding(history.encode({"input": inputs, "model": "fixture-vector"}))
        vectors = [item["embedding"] for item in json.loads(response)["data"]]
        self.assertEqual(vectors[0], vectors[1])
        self.assertNotEqual(vectors[1], vectors[2])
        self.assertNotIn("HIDDEN", json.dumps(wire.embeddings))

    def test_summary_and_retrieval_reuse_do_not_copy_text(self):
        wire = history.Wire()
        request = {"messages": [{"role": "system", "content": "### Session Summary (compressed context)\nstale\n"
                                "### Data\n" + history.INDEX}]}
        wire.measure(request)
        again = wire.measure(request)
        self.assertGreater(again["reusedBytes"]["summaries"], 0)
        self.assertGreater(again["reusedBytes"]["retrieval"], 0)
        self.assertNotIn("stale", json.dumps(again))
