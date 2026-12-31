import sys
import unittest
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "Emulators" / "Telegram"))
from emulator import Quotas


class TelegramQuotaTests(unittest.TestCase):
    def setUp(self):
        self.now = 0
        self.quotas = Quotas(paid=True, clock=lambda: self.now)

    def send(self, chat_id, paid=False):
        status, body = self.quotas.accept(chat_id, paid)
        return status, body.get("parameters", {}).get("retry_after")

    def test_free_bot_quota_is_shared_by_concurrent_senders(self):
        with ThreadPoolExecutor(max_workers=2) as workers:
            statuses = list(workers.map(self.send, range(1, 41)))
        self.assertEqual(statuses.count((200, None)), 30)
        self.assertEqual(statuses.count((429, 1)), 10)
        self.now = 1
        self.assertEqual(self.send(41), (200, None))

    def test_paid_request_uses_higher_limit_and_charges_only_accepted_overage(self):
        for chat in range(1, 31):
            self.assertEqual(self.send(chat), (200, None))
        self.assertEqual(self.send(31), (429, 1))
        for chat in range(31, 1001):
            self.assertEqual(self.send(chat, paid=True), (200, None))
        self.assertEqual(self.send(1001, paid=True), (429, 1))
        self.assertEqual(self.quotas.tenths_of_stars, 970)
        self.now = 1
        self.assertEqual(self.send(1001, paid=True), (200, None))
        self.assertEqual(self.quotas.tenths_of_stars, 970)

    def test_same_chat_still_has_a_limit_in_both_profiles(self):
        self.assertEqual(self.send(100), (200, None))
        self.now = 0.5
        self.assertEqual(self.send(100, paid=True), (429, 1))
        self.now = 1
        self.assertEqual(self.send(100, paid=True), (200, None))

    def test_exactly_one_request_takes_the_recovery_probe(self):
        with ThreadPoolExecutor(max_workers=2) as workers:
            held = list(workers.map(lambda _: self.quotas.hold_first_recovery_probe(), range(2)))
        self.assertCountEqual(held, [True, False])

    def test_group_has_a_rolling_minute_limit(self):
        for self.now in range(20):
            self.assertEqual(self.send(-101, paid=True), (200, None))
        self.now = 20
        self.assertEqual(self.send(-101), (429, 40))
        self.now = 59
        self.assertEqual(self.send(-101), (429, 1))
        self.now = 60
        self.assertEqual(self.send(-101), (200, None))
