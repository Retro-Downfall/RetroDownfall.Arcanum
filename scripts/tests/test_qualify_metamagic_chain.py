"""Offline witnesses for the live three-read Metamagic chain proof."""

from copy import deepcopy
import json
from pathlib import Path
import sys
import tempfile
import unittest
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

import qualify_metamagic as read
import qualify_metamagic_chain as chain
import evaluate_metamagic as evaluation
from unittest.mock import patch


def uid(number):
    return str(uuid.UUID(int=number))


def evidence():
    witness = b"w" * 32
    work, attempt, author, assistant = uid(1), uid(2), uid(3), uid(4)
    decisions = [uid(10), uid(11)]
    callbacks = [uid(20), uid(21)]
    calls = ["provider_call", *["metamagic_" + uuid.UUID(d).hex for d in decisions]]
    receipts = []
    for i, call in enumerate(calls):
        receipt = read.native_id("RetroDownfall.Arcanum/receipt-format-v1", assistant, call, i, 0, "read_file")
        result = read.native_id("RetroDownfall.Arcanum/entry-format-v1", receipt, "result")
        receipts.append(dict(state="completed", receiptId=receipt, round=i, call=0,
                             assistantEntryId=assistant, resultEntryId=result))
    result_ids = [r["resultEntryId"] for r in receipts]
    records = []
    for i in range(2):
        records.append(dict(callbackId=callbacks[i], work=work, attempt=attempt, revision="revision",
                            author=author, round=i + 1, decision=decisions[i],
                            predecessorReceipt=receipts[i]["receiptId"],
                            successorReceipt=receipts[i + 1]["receiptId"],
                            planSeal=read.seal(witness, "plan-v2", chain.plan_fingerprint(), "bc"[i]),
                            actionSeal=read.seal(witness, "action-v1", f"read_file:1:1:docs/{['result', 'third'][i]}.txt")))
    sends = [dict(attempted=True, forwarded=True, status=200, priorToolResults=n, markerPresent=n == 3,
                  reply=dict(modelNames=["qwen4:35b"], usage={"total_tokens": 12},
                             toolCalls=[dict(id=calls[0], name="read_file", arguments=deepcopy(chain.CHAIN_CALL))]
                             if i == 0 else [])) for i, n in enumerate((0, 3))]
    return dict(witness=witness, work=work, author=author, calls=calls, result_ids=result_ids,
                receipts=receipts, records=records, sends=sends)


def signed_logs(records, witness):
    lines = []
    for c in records:
        binding = "|".join(str(c[k]) for k in ("work", "attempt", "revision", "author", "round", "decision",
                                                     "predecessorReceipt", "planSeal", "actionSeal"))
        tag = read.seal(witness, "register", c["callbackId"], binding)
        confirmation = read.seal(witness, "confirmed", tag, c["successorReceipt"])
        lines += [dict(message=f"Metamagic callback {c['callbackId']} register {binding}|{tag}"),
                  dict(message=f"Metamagic callback {c['callbackId']} confirmed {c['successorReceipt']} {confirmation}")]
    scope = "|".join(records[0][k] for k in ("work", "attempt", "revision", "author"))
    lines.append(dict(message=f"Metamagic callback {uid(30)} fallback {scope}|3 planComplete"))
    return lines[::-1]


def certify(case):
    return chain.certify_chain(signed_logs(case["records"], case["witness"]),
                               case["witness"], case["work"], case["author"], case["calls"],
                               case["result_ids"], case["receipts"], case["sends"])


def complete_observation(mode):
    case = evidence()
    marker = "MARKER_ONLY_IN_DISPOSABLE_FIXTURE"
    calls = case["calls"] if mode == "chain-v2" else ["ordinary-1", "ordinary-2", "ordinary-3"]
    expected = [chain.A, chain.B, chain.C]
    sends = deepcopy(case["sends"]) if mode == "chain-v2" else [
        dict(attempted=True, forwarded=True, status=200, priorToolResults=i, markerPresent=i == 3,
             reply=dict(modelNames=["qwen4:35b"], usage={"total_tokens": 12},
                        toolCalls=[dict(id=calls[i], name="read_file", arguments=expected[i])]
                        if i < 3 else [])) for i in range(4)]
    if mode == "chain-v2":
        sends[0]["metamagicDeclaration"] = {"properties": {"version": {"const": 2}}}
    for send in sends:
        send["reply"]["content"] = ""
    sends[-1]["reply"]["content"] = marker
    events, history = [], [dict(role="user", content="task")]
    values = ["READY", "SECOND", marker]
    for i, (call, args, value) in enumerate(zip(calls, expected, values)):
        events += [dict(type="toolCall", toolCall=dict(callId=call, name="read_file", argumentsJson=json.dumps(args))),
                   dict(type="toolResult", toolCall=dict(callId=call), data=value)]
        history += [dict(role="assistant", toolName="read_file", toolCallId=call),
                    dict(role="system", id=case["result_ids"][i], content=f"[ToolResult: {value}]")]
    history.append(dict(role="assistant", content=marker))
    completions = [dict(type="providerCall", providerCall=dict(phase="completed",
                   modelCallId=case["author"] if i == 0 else uid(100 + i),
                   usage=dict(totalTokens=12))) for i in range(len(sends))]
    raw = dict(model="qwen4:35b", physicalSends=sends, turnHttpStatus=200, workId=case["work"],
               hostEvents=completions + events + [dict(type="result")], sessionEntries=history[::-1],
               callbackLogs=signed_logs(case["records"], case["witness"]) if mode == "chain-v2" else [])
    receipt_map = {r["receiptId"]: r for r in case["receipts"]}
    return raw, marker, case["witness"], receipt_map


class ChainProofTests(unittest.TestCase):
    def test_aliased_temporary_root_is_canonical_before_profile_binding(self):
        with tempfile.TemporaryDirectory() as folder:
            # A redundant parent component exercises the macOS /var versus /private/var case portably.
            alias = Path(folder) / ".." / Path(folder).name
            args = chain.argparse.Namespace(models=Path(folder))
            with patch.object(chain.tempfile, "TemporaryDirectory") as directory, \
                    patch.object(evaluation, "isolated_provider", side_effect=OSError) as launch:
                directory.return_value.__enter__.return_value = str(alias)
                chain.run_arm(args, "provider", "hash", "marker", "ordinary")
                self.assertEqual(Path(folder).resolve(), launch.call_args.args[2])

    def test_isolated_provider_pins_the_requested_context(self):
        with patch.object(evaluation.subprocess, "Popen") as popen, \
             patch.object(read, "reserve_host_port", return_value=12345), \
             patch.object(read, "payload", side_effect=[{"version": "1"}, {"models": []}]):
            popen.return_value.__enter__.return_value.poll.side_effect = [None, 0]
            with evaluation.isolated_provider("ollama", Path("models"), Path("tmp"), context=32768):
                self.assertEqual("32768", popen.call_args.kwargs["env"]["OLLAMA_CONTEXT_LENGTH"])

    def test_complete_synthetic_arms_require_expected_order_and_receipts(self):
        for mode in ("ordinary", "chain-v2"):
            raw, marker, witness, receipt_map = complete_observation(mode)
            checks, costs = chain.inspect_arm(raw, mode, marker, witness, receipt_map.__getitem__)
            self.assertTrue(all(checks.values()), checks)
            self.assertEqual(4 if mode == "ordinary" else 2, costs["forwarded"])
            raw["physicalSends"][0]["markerPresent"] = True
            checks, _ = chain.inspect_arm(raw, mode, marker, witness, receipt_map.__getitem__)
            self.assertFalse(checks["markerWithheldUntilThirdRead"])

    def test_batching_is_graded_as_one_actor_call_group_and_zero_omissions(self):
        raw, marker, witness, receipts = complete_observation("ordinary")
        sends = raw["physicalSends"]
        sends[0]["reply"]["toolCalls"] = [s["reply"]["toolCalls"][0] for s in sends[:3]]
        del sends[1:3]
        del raw["hostEvents"][1:3]
        checks, costs = chain.inspect_arm(raw, "batch", marker, witness, receipts.__getitem__)
        self.assertTrue(all(checks.values()), checks)
        self.assertEqual(2, costs["forwarded"])
        sends[0]["reply"]["toolCalls"].reverse()
        checks, _ = chain.inspect_arm(raw, "batch", marker, witness, receipts.__getitem__)
        self.assertFalse(checks["actorCallIdsMatchHost"])

    def test_provider_answer_and_actor_silence_are_verified_directly(self):
        for mode in ("ordinary", "chain-v2"):
            raw, marker, witness, receipts = complete_observation(mode)
            checks, _ = chain.inspect_arm(raw, mode, marker, witness, receipts.__getitem__)
            self.assertTrue(checks["providerFinalAnswer"])
            self.assertTrue(checks["actorCallsWithoutNarration"])
            raw["physicalSends"][-1]["reply"]["content"] = "wrong"
            checks, _ = chain.inspect_arm(raw, mode, marker, witness, receipts.__getitem__)
            self.assertFalse(checks["providerFinalAnswer"])
            raw["physicalSends"][0]["reply"]["content"] = "narration"
            checks, _ = chain.inspect_arm(raw, mode, marker, witness, receipts.__getitem__)
            self.assertFalse(checks["actorCallsWithoutNarration"])

    def test_extra_call_fails_sequence_without_misreporting_model_identity_or_narration(self):
        raw, marker, witness, receipts = complete_observation("chain-v2")
        raw["physicalSends"].insert(1, deepcopy(raw["physicalSends"][0]))
        checks, costs = chain.inspect_arm(raw, "chain-v2", marker, witness, receipts.__getitem__)
        self.assertFalse(checks["physicalSendSequence"])
        self.assertFalse(checks["twoCertifiedLinks"])
        self.assertTrue(checks["providerModelIdentity"])
        self.assertTrue(checks["actorCallsWithoutNarration"])
        self.assertEqual([0, 0, 3], [row["priorToolResults"] for row in costs["sends"]])

    def test_host_usage_is_not_misattributed_after_a_failed_send(self):
        sends = [dict(attempted=True, forwarded=True, status=503, reply={"usage": None}),
                 dict(attempted=True, forwarded=True, status=200, reply={"usage": {"total_tokens": 9}})]
        completions = [dict(usage={"totalTokens": 9})]
        costs = chain.summarize_sends(sends, completions)
        self.assertEqual("upstreamStatus", costs["sends"][0]["failure"])
        self.assertTrue(all(row["hostUsage"]["total"] is None for row in costs["sends"]))

    def test_the_plan_fingerprint_is_a_fixed_independent_test_vector(self):
        canonical = ["arcanum.metamagic.plan.v2", ["root", "docs/ready.txt", 1, 1, []],
                     ["b", "docs/result.txt", 1, 1, [["root", "readRangeCompleted"]]],
                     ["c", "docs/third.txt", 1, 1, [["b", "readRangeCompleted"]]]]
        import hashlib
        self.assertEqual(hashlib.sha256(json.dumps(canonical, separators=(",", ":")).encode()).hexdigest(),
                         chain.plan_fingerprint())

    def test_two_links_require_one_author_and_shared_middle_receipt(self):
        self.assertTrue(certify(evidence()))
        for field, replacement in (("work", uid(31)), ("attempt", uid(32)), ("revision", "different"),
                                   ("author", uid(33)), ("round", 3), ("decision", uid(10)),
                                   ("predecessorReceipt", uid(34)), ("planSeal", "0" * 64),
                                   ("actionSeal", "f" * 64)):
            case = evidence()
            case["records"][1][field] = replacement
            with self.subTest(field=field), self.assertRaises(ValueError):
                certify(case)

    def test_both_links_must_commit_same_plan_but_their_own_node(self):
        for index, node in ((0, "c"), (1, "b")):
            case = evidence()
            case["records"][index]["planSeal"] = read.seal(case["witness"], "plan-v2",
                                                          chain.plan_fingerprint(), node)
            with self.subTest(index=index), self.assertRaises(ValueError):
                certify(case)

    def test_receipts_are_derived_distinct_completed_native_invocations(self):
        for index, field, replacement in ((0, "state", "pending"), (1, "round", 0), (2, "call", 1),
                                          (2, "assistantEntryId", uid(99)), (1, "resultEntryId", uid(98)),
                                          (2, "receiptId", uid(97))):
            case = evidence()
            case["receipts"][index][field] = replacement
            with self.subTest(field=field), self.assertRaises(ValueError):
                certify(case)
        case = evidence()
        case["calls"][2] = case["calls"][1]
        with self.assertRaises(ValueError):
            certify(case)

    def test_no_intervening_or_rejected_provider_attempt_can_certify_the_chain(self):
        case = evidence()
        for sends in (case["sends"][:1] + [dict(case["sends"][0], priorToolResults=1)] + case["sends"][1:],
                      [dict(case["sends"][0], forwarded=False), case["sends"][1]],
                      [case["sends"][0], dict(case["sends"][1], status=503)]):
            candidate = deepcopy(case)
            candidate["sends"] = sends
            with self.assertRaises(ValueError):
                certify(candidate)

    def test_plan_complete_fallback_is_accepted_only_after_both_confirmations(self):
        case = evidence()
        logs = signed_logs(case["records"], case["witness"])
        scope = "|".join([case["work"], case["records"][0]["attempt"], "revision", case["author"], "3"])
        fallback = dict(message=f"Metamagic callback {uid(30)} fallback {scope} planComplete")
        args = (case["witness"], case["work"], case["author"], case["calls"],
                case["result_ids"], case["receipts"], case["sends"])
        self.assertEqual(fallback, logs[0])
        self.assertTrue(chain.certify_chain(logs, *args))
        for invalid in (logs[1:], logs[1:3] + [fallback] + logs[3:],
                        [dict(message=fallback["message"].replace(uid(30), uid(31)))] + logs,
                        [dict(message=fallback["message"].replace("planComplete", "guardMiss"))] + logs[1:],
                        [dict(message=fallback["message"].replace("|3 ", "|4 "))] + logs[1:]):
            with self.assertRaises(ValueError):
                chain.certify_chain(invalid, *args)

    def test_callback_logs_require_ordered_authentic_registrations_and_confirmations(self):
        case = evidence()
        logs = signed_logs(case["records"], case["witness"])
        malformed = [logs[:-1], [logs[1], logs[0], *logs[2:]], logs + [deepcopy(logs[-1])]]
        bad_seal = deepcopy(logs)
        bad_seal[1]["message"] += "0"
        malformed.append(bad_seal)
        for entries in malformed:
            with self.assertRaises(ValueError):
                chain.certify_chain(entries, case["witness"], case["work"], case["author"], case["calls"],
                                    case["result_ids"], case["receipts"], case["sends"])

    def test_private_response_and_errors_are_never_emitted_in_summary(self):
        sends = [dict(attempted=True, forwarded=True, status=200, priorToolResults=0,
                      reply=dict(content="PRIVATE-MARKER", usage={"total_tokens": 12, "secret": "PRIVATE-USAGE"})),
                 dict(attempted=True, forwarded=False, status=None, error="PRIVATE-PATH")]
        report = chain.summarize_sends(sends, [])
        rendered = json.dumps(report)
        for text in ("PRIVATE-MARKER", "PRIVATE-USAGE", "PRIVATE-PATH"):
            self.assertNotIn(text, rendered)
        self.assertEqual(2, report["attempted"])
        self.assertEqual(1, report["forwarded"])
        self.assertEqual(12, report["observedTotalTokens"])
        self.assertEqual(1, report["missingUsage"])
        self.assertIsNone(report["totalTokens"])
        self.assertEqual("transport", report["sends"][1]["failure"])

    def test_streamed_tool_arguments_are_preserved_and_duplicate_json_is_rejected(self):
        stream = (b'data: {"model":"m","choices":[{"index":0,"delta":{"tool_calls":'
                  b'[{"index":0,"id":"call_1","function":{"name":"read_file","arguments":"{\\"a\\":"}}]}}]}\n\n'
                  b'data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":'
                  b'{"arguments":"1}"}}]}}],"usage":{"total_tokens":4}}\n\n'
                  b'data: [DONE]\n\n')
        reply = chain.provider_reply(stream, "text/event-stream")
        self.assertEqual({"a": 1}, reply["toolCalls"][0]["arguments"])
        self.assertEqual(4, reply["usage"]["total_tokens"])
        with self.assertRaises(ValueError):
            chain.unique_json('{"a":1,"a":2}')


if __name__ == "__main__":
    unittest.main()
