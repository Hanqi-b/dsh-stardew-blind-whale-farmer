import json
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import watch_spring as watch


class StopMailTest(unittest.TestCase):
    @patch("watch_spring.server")
    def test_midnight_and_verified_summer_completion_do_not_queue_mail(self, server):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            for status, event in (("running", "sleep"), ("finished", "hops_done")):
                server.return_value = dict(status=status, event=event, time=1, game=["summer", 3, "00:00", 19492])
                watch.check(folder, "test", folder / "mail.json")
            self.assertFalse((folder / "stop-mail.json").exists())

    @patch("watch_spring.api")
    @patch("watch_spring.server")
    def test_lost_receipt_then_recovery_and_second_stop(self, server, api):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            cfg = folder / "mail.json"
            state = folder / "stop-mail.json"
            info = dict(game=["spring", 14, "10:20", 13206], status="stalled", time=1, event="错误\n后续日志")
            server.return_value = info
            watch.check(folder, "test", cfg)
            self.assertFalse(state.exists())
            info["status"] = "paused"
            for _ in range(2):
                watch.check(folder, "test", cfg)
            self.assertEqual(len(json.loads(state.read_text())["pending"]), 1)
            cfg.write_text(json.dumps(dict(api_key="test")))
            cfg.chmod(0o600)
            info.update(status="running", time=2)
            before = dict(resets_at="midnight", sent_today=0)
            after = dict(resets_at="midnight", sent_today=1)
            api.side_effect = [before, TimeoutError(), after, after, {"status": "sent", "id": "ok"}]
            with self.assertRaises(TimeoutError):
                watch.check(folder, "test", cfg)
            msg = api.call_args.args[2]
            self.assertEqual(msg["to"], watch.RECIPIENT)
            self.assertNotIn("后续日志", msg["text"])
            self.assertIn("补发", msg["text"])
            watch.check(folder, "test", cfg)
            self.assertEqual(api.call_count, 2)
            with patch("watch_spring.time.time", return_value=9999999999):
                watch.check(folder, "test", cfg)
            self.assertEqual(json.loads(state.read_text())["receipt"], "account-counter")
            info.update(status="finished", time=3, game=["summer", 1, "06:00", 30000])
            for _ in range(2):
                watch.check(folder, "test", cfg)
            self.assertEqual(api.call_count, 5)
            self.assertIn("已完成", api.call_args.args[2]["subject"])
            self.assertFalse(json.loads(state.read_text())["pending"])
