import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "Emulators" / "UnisenderGo"))
from emulator import API_KEY, DEDUP_WINDOW, Emulator


def payload(email, key="key-1"):
    return {"message": {"recipients": [{"email": email}], "body": {"plaintext": "text"},
                        "subject": "subject", "from_email": "from@example.test", "idempotence_key": key}}


class UnisenderGoEmulatorTests(unittest.TestCase):
    def setUp(self):
        self.emulator = Emulator()

    def send(self, email, key="key-1", api_key=API_KEY):
        return self.emulator.send(api_key, payload(email, key))

    def test_success_accepts_address_and_records_journal(self):
        status, body, _ = self.send("ok@example.test")
        self.assertEqual(status, 200)
        self.assertEqual(body["status"], "success")
        self.assertTrue(body["job_id"])
        self.assertEqual(body["emails"], ["ok@example.test"])
        self.assertEqual(body["failed_emails"], {})
        self.assertEqual(self.emulator.requests,
                         [{"email": "ok@example.test", "idempotence_key": "key-1"}])

    def test_unknown_local_part_behaves_as_success(self):
        status, body, _ = self.send("snapshot-abc@example.test")
        self.assertEqual(status, 200)
        self.assertEqual(body["emails"], ["snapshot-abc@example.test"])

    def test_fail_puts_our_address_into_failed_emails(self):
        status, body, _ = self.send("fail@example.test")
        self.assertEqual(status, 200)
        self.assertEqual(body["status"], "success")
        self.assertEqual(body["failed_emails"], {"fail@example.test": "invalid"})
        self.assertEqual(body["emails"], [])

    def test_fail_records_dedup_key_within_window(self):
        self.assertEqual(self.send("fail@example.test")[0], 200)
        self.emulator.advance(DEDUP_WINDOW - 1)
        status, body, _ = self.send("fail@example.test")
        self.assertEqual(status, 400)
        self.assertEqual(body["code"], 1573)
        self.emulator.advance(1)
        status, body, _ = self.send("fail@example.test")
        self.assertEqual(status, 200)
        self.assertEqual(body["status"], "success")

    def test_reject_returns_400_with_code_204(self):
        status, body, _ = self.send("reject@example.test")
        self.assertEqual(status, 400)
        self.assertEqual(body["status"], "error")
        self.assertEqual(body["code"], 204)

    def test_rate_limits_once_per_key_with_retry_after(self):
        status, _, headers = self.send("rate@example.test")
        self.assertEqual(status, 429)
        self.assertEqual(headers.get("Retry-After"), "2")
        status, body, _ = self.send("rate@example.test")
        self.assertEqual(status, 200)
        self.assertEqual(body["status"], "success")

    def test_ratenoheader_repeats_429_without_header(self):
        for _ in range(2):
            status, _, headers = self.send("ratenoheader@example.test")
            self.assertEqual(status, 429)
            self.assertNotIn("Retry-After", headers)

    def test_lost_accepts_request_then_duplicate_within_window(self):
        status, body, _ = self.send("lost@example.test")
        self.assertIsNone(status)
        self.assertIsNone(body)
        status, body, _ = self.send("lost@example.test")
        self.assertEqual(status, 400)
        self.assertEqual(body["code"], 1573)

    def test_lost_succeeds_after_window_expires(self):
        self.assertIsNone(self.send("lost@example.test")[0])
        self.emulator.advance(DEDUP_WINDOW)
        status, body, _ = self.send("lost@example.test")
        self.assertEqual(status, 200)
        self.assertEqual(body["status"], "success")
        self.assertEqual(body["emails"], ["lost@example.test"])

    def test_duplicate_window_expires_after_exact_minute(self):
        first = self.send("ok@example.test")[1]["job_id"]
        self.emulator.advance(DEDUP_WINDOW - 1)
        status, body, _ = self.send("ok@example.test")
        self.assertEqual(status, 400)
        self.assertEqual(body["code"], 1573)
        self.emulator.advance(1)
        status, body, _ = self.send("ok@example.test")
        self.assertEqual(status, 200)
        self.assertNotEqual(body["job_id"], first)

    def test_different_keys_are_independent(self):
        self.assertEqual(self.send("ok@example.test", key="key-1")[0], 200)
        self.assertEqual(self.send("ok@example.test", key="key-2")[0], 200)

    def test_wrong_api_key_is_unauthorized_without_journal(self):
        status, body, _ = self.send("ok@example.test", api_key="wrong-marker")
        self.assertEqual(status, 401)
        self.assertEqual(body["status"], "error")
        self.assertEqual(self.emulator.requests, [])

    def test_invalid_requests_are_rejected(self):
        for bad in (
            {},
            {"message": {}},
            {"message": {"recipients": [], "body": {"plaintext": "t"}, "subject": "s",
                         "from_email": "f@example.test", "idempotence_key": "k"}},
            {"message": {"recipients": [{"email": "no-at-sign"}], "body": {"plaintext": "t"},
                         "subject": "s", "from_email": "f@example.test", "idempotence_key": "k"}},
            {"message": {"recipients": [{"email": "ok@example.test"}], "body": {"plaintext": ""},
                         "subject": "s", "from_email": "f@example.test", "idempotence_key": "k"}},
        ):
            status, body, _ = self.emulator.send(API_KEY, bad)
            self.assertEqual(status, 400, bad)
            self.assertEqual(body["status"], "error")
        self.assertEqual(self.emulator.requests, [])

    def test_idempotence_key_length_boundary(self):
        self.assertEqual(self.send("ok@example.test", key="k" * 64)[0], 200)
        status, _, _ = self.send("ok@example.test", key="k" * 65)
        self.assertEqual(status, 400)
        status, _, _ = self.send("ok@example.test", key="")
        self.assertEqual(status, 400)

    def test_journal_records_every_valid_request(self):
        self.send("ok@example.test", key="key-ok")
        self.send("reject@example.test", key="key-reject")
        self.send("ratenoheader@example.test", key="key-rate")
        self.assertEqual([entry["idempotence_key"] for entry in self.emulator.requests],
                         ["key-ok", "key-reject", "key-rate"])

    def test_advance_moves_virtual_clock_only(self):
        self.assertEqual(self.emulator.now, 0)
        self.emulator.advance(30)
        self.assertEqual(self.emulator.now, 30)
        self.emulator.advance(0.5)
        self.assertEqual(self.emulator.now, 30.5)


if __name__ == "__main__":
    unittest.main()