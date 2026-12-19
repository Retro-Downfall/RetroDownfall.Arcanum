"""Behavioral checks for the independent continuation witness."""
from pathlib import Path
import hashlib
from unittest.mock import patch
import sys
import unittest
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
import qualify_metamagic as read
import metamagic_evaluation as ev


def uid(n):
    return str(uuid.UUID(int=n))


class ContinuationTests(unittest.TestCase):
    def setUp(self):
        self.events = []
        self.rows = []
        self.sends = [0, 3]
        for i in range(3):
            self.rows.append(dict(receiptId=uid(10+i), assistantEntryId=uid(4), round=i, call=0,
                                  state="completed", resultEntryId=uid(20+i)))
            if i:
                link = dict(work=uid(1), attempt=uid(2), revision="b"*64, decision=uid(30+i),
                            predecessor=uid(9+i), callback=uid(40+i))
                self.events.extend([link, dict(link, successor=uid(10+i))])

    def verify(self):
        return read.verify_links(self.events, self.rows, [uid(20+i) for i in range(3)],
                                 ["first", *["metamagic_"+uuid.UUID(int=30+i).hex for i in (1,2)]],
                                 self.sends, "b"*64, uid(1))

    def test_two_skips_cannot_share_a_callback_identity(self):
        for event in self.events[2:]:
            event["callback"] = self.events[0]["callback"]
        with self.assertRaisesRegex(read.QualificationError, "omissionIdentity"):
            self.verify()

    def test_distinct_links_accept_a_shared_middle_receipt(self):
        self.assertEqual([uid(41), uid(42)], [link["callback"] for link in self.verify()])

    def test_intervening_send_including_retry_disqualifies_the_link(self):
        for sends in ([0, 1, 3], [0, 2, 2, 3], [0], [0, 4], [0, -1, 3]):
            self.sends = sends
            with self.assertRaises(read.QualificationError):
                self.verify()

    def test_partial_stale_forged_or_reordered_pairs_never_certify(self):
        for index, field, value in [(0,"callback",uid(98)), (1,"revision","c"*64), (3,"decision",uid(31)),
                                     (2,"attempt",uid(5)), (1,"successor",uid(12)), (0,"work",uid(9))]:
            before = self.events[index][field]
            self.events[index][field] = value
            with self.assertRaises(read.QualificationError):
                self.verify()
            self.events[index][field] = before
        self.events.pop()
        with self.assertRaises(read.QualificationError):
            self.verify()

    def test_owner_must_match_transcript_and_complete_in_order(self):
        for field,value in [("round",2),("call",1),("state","prepared"),("resultEntryId",uid(22)),
                            ("receiptId",uid(10)),("assistantEntryId",uid(5))]:
            before = self.rows[1][field]
            self.rows[1][field] = value
            with self.assertRaises(read.QualificationError):
                self.verify()
            self.rows[1][field] = before


class HostWitnessTests(unittest.TestCase):
    def setUp(self):
        self.key = bytes(range(32))
        self.work, self.attempt, self.callback, self.decision, self.assistant = map(uid, range(10,15))
        self.calls = ["native-1", "metamagic_" + uuid.UUID(self.decision).hex]
        self.rows = {}
        self.results = []
        for i, call in enumerate(self.calls):
            receipt = read.native_id("RetroDownfall.Arcanum/receipt-format-v1", self.assistant, call, i, 0, "read_file")
            result = read.native_id("RetroDownfall.Arcanum/entry-format-v1", receipt, "result")
            self.rows[receipt] = dict(receiptId=receipt, round=i, call=0, assistantEntryId=self.assistant,
                                      state="completed", resultEntryId=result)
            self.results.append(result)
        self.revision = ev.policy()["graphs"]["guarded"]
        self.source = uuid.UUID(int=17).hex
        self.author = hashlib.sha256(self.source.encode()).hexdigest()
        self.logs = self.events()

    def events(self, target="read_file:1:1:docs/result.txt", slot="1", rev=None):
        prior, receipt = self.rows
        plan = read.seal(self.key, "plan-v1", "read_file:1:1:docs/ready.txt", "readRangeCompleted", target)
        action = read.seal(self.key, "action-v1", target)
        binding = "|".join([self.work, self.attempt, rev or self.revision, self.source, slot, self.decision,
                            prior, plan, action])
        start = read.seal(self.key, "register", self.callback, binding)
        end = read.seal(self.key, "confirmed", start, receipt)
        return [dict(message=f'Metamagic callback {self.callback} confirmed {receipt} "{end}"'),
                dict(message=f'Metamagic callback {self.callback} register "{binding}|{start}"')]

    def check(self, **kwargs):
        def fetch(port, path, *args, **kw):
            if path.startswith("/api/logs"):
                return {"entries": self.logs}
            return self.rows[path.split("/")[-1]]
        options = dict(witness=self.key, work=self.work, calls=self.calls, sends=[0,2], author=self.author)
        with patch.object(read, "payload", side_effect=fetch):
            return read.confirm_callbacks(123, "key", "session", "guarded", self.results, **(options | kwargs))

    def test_proof_requires_exact_cardinality_and_matching_work(self):
        self.assertEqual(1, len(self.check()[0]))
        for results in ([], self.results[:1], self.results + [uid(555)], self.results[::-1]):
            self.results = results
            with self.assertRaises(read.QualificationError):
                self.check()

    def test_forgery_or_changed_literal_cannot_certify(self):
        for options in [dict(witness=b"wrong"), dict(work=uid(55)),dict(author="a"*64),
                        dict(calls=["other", self.calls[1]]),dict(sends=[0,1,2])]:
            with self.assertRaises(read.QualificationError):
                self.check(**options)
        for logs in (self.events("read_file:2:2:docs/result.txt"), self.events(slot="2"),
                     self.events(rev="a"*64), self.logs[::-1], self.logs[1:], self.logs*2):
            self.logs = logs
            with self.assertRaises(read.QualificationError):
                self.check()

    def test_missing_logs_cannot_disguise_host_call_as_abstention(self):
        self.logs = []
        with self.assertRaises(read.QualificationError):
            self.check(optional=True)

    def test_only_explicitly_confirmed_traffic_is_credited(self):
        self.logs[0]["message"] = f'Metamagic callback {self.callback} retired "unconfirmed"'
        with self.assertRaises(read.QualificationError):
            self.check()

    def test_truncated_log_page_never_certifies(self):
        with patch.object(read, "payload", return_value={"entries":self.logs, "hasMore":True}):
            with self.assertRaisesRegex(read.QualificationError, "omissionCount"):
                read.confirm_callbacks(123, "key", "session", "guarded", self.results, witness=self.key,
                    work=self.work, calls=self.calls, sends=[0,2], author=self.author)

    def test_duplicate_fallback_id_is_invalid(self):
        self.logs.insert(0, dict(message=f'Metamagic callback {self.callback} fallback '
            f'"{self.work}|{self.attempt}|{self.revision}|{self.source}|2" "consumed"'))
        with self.assertRaises(read.QualificationError):
            self.check()


class TransportTests(unittest.TestCase):
    def test_failed_attempt_cannot_hide_after_the_author(self):
        author = read.Attempt(status=200, prior_results=0, proposal=True, reply_calls=["ready"])
        retry = read.Attempt(status=503, prior_results=0, usage=None)
        answer = read.Attempt(status=200, prior_results=2)
        ledger = [{"ref": "1"*64}, {"ref": "2"*64}]
        read.verify_transport([retry, author, answer], ledger, 2)
        self.assertIsNone(retry.usage)
        for sends in ([author, retry, answer], [author, answer, answer], [author, answer, retry]):
            with self.assertRaises(read.QualificationError):
                read.verify_transport(sends, ledger, 2)
        with self.assertRaises(read.QualificationError):
            read.verify_transport([author, answer], [ledger[0], ledger[0]], 2)
