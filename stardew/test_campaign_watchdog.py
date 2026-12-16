import json
import os
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, mock

import campaign_watchdog as watchdog


SLOT = "WillowCreek_123"
DAY = "第1年春23日"
RUN = "a" * 32


class CampaignWatchdogTests(TestCase):
    def test_three_stale_ticks_required_when_thinking_and_takeover_interrupt_streaks(self):
        healthy = {"saveSlot": SLOT, "mainThreadAgeMs": 10, "playerInControl": False}
        stale = {**healthy, "mainThreadAgeMs": 66_000}
        takeover = {**stale, "playerInControl": True}
        wrong_slot = {**stale, "saveSlot": "Other_456"}
        samples = [stale, healthy, stale, stale, takeover, stale, wrong_slot, stale, stale, stale]
        cmd = ["/usr/bin/python3", "claude-play-day.py", "--new-farm", "--days", "28"]
        first = mock.Mock()
        first.wait.side_effect = subprocess.TimeoutExpired(cmd, 10)
        second = mock.Mock()
        second.wait.return_value = 0

        def launch(*args, **kwargs):
            Path(kwargs["env"][watchdog.WORKER_SLOT]).write_text(SLOT, encoding="utf-8")
            return first if args[0] == cmd else second

        with TemporaryDirectory() as directory, mock.patch.dict(os.environ, {"XDG_RUNTIME_DIR": directory}), \
                mock.patch.object(watchdog.subprocess, "Popen", side_effect=launch) as popen, \
                mock.patch.object(watchdog, "request", side_effect=samples) as read_health, \
                mock.patch.object(watchdog, "stop_worker"), \
                mock.patch.object(watchdog, "checkpoint", return_value=(None, {}, DAY)), \
                mock.patch.object(watchdog, "recover") as recover:
            journal = Path(directory) / "journal"
            self.assertEqual(watchdog.supervise(cmd, journal, 7), 0)
            self.assertEqual(read_health.call_count, len(samples))
            recover.assert_called_once_with(journal, SLOT, Path(directory))
        self.assertEqual(popen.call_args.args[0], [*cmd[:2], "--save-slot", SLOT, "--resume"])

    def test_same_day_rollback_archives_receipts_and_day_after_save_keeps_them(self):
        for saved_day_file, expected in [(23, True), (24, False)]:
            with self.subTest(saved_day=saved_day_file), TemporaryDirectory() as directory:
                home = Path(directory)
                journal = home / "journal"
                root = journal / "存档" / SLOT
                receipts = root / "行程回执" / RUN
                receipts.mkdir(parents=True)
                progress_file = root / "行程.json"
                watchdog.write_progress(progress_file, {"day": DAY, "remaining": 6, "pending": True,
                                                        "status": "running", "id": RUN, "history": ["earlier days"]})
                actions = receipts / f"{DAY}.jsonl"
                actions.write_text('{"tool":"fight"}\n', encoding="utf-8")
                messages = receipts / "通信.jsonl"
                records = [{"day": DAY, "from": "指挥 agent"}, {"day": DAY, "from": "执行 agent"},
                           {"day": "第1年春22日", "from": "执行 agent"}]
                original = "".join(json.dumps(row, ensure_ascii=False) + "\n" for row in records)
                messages.write_text(original, encoding="utf-8")
                save = home / ".config/StardewValley/Saves" / SLOT
                save.mkdir(parents=True)
                (save / SLOT).write_text("<SaveGame><year>1</year><currentSeason>spring</currentSeason>"
                                         f"<dayOfMonth>{saved_day_file}</dayOfMonth></SaveGame>", encoding="utf-8")
                health = {"saveSlot": SLOT, "playerInControl": False, "mainThreadAgeMs": 20}
                state = {"result": {"content": [{"text": f"时间：第1年春{saved_day_file}日 06:00（Tue）"}]}}

                def restart(command, **kwargs):
                    self.assertEqual(command, ["systemctl", "--user", "restart", "stardew-game.service"])
                    self.assertEqual((home / watchdog.RESTORE_SLOT).read_text().strip(), SLOT)

                with mock.patch.object(Path, "home", return_value=home), \
                        mock.patch.object(watchdog.subprocess, "run", wraps=restart) as systemctl, \
                        mock.patch.object(watchdog, "request", side_effect=[health, state]):
                    watchdog.recover(journal, SLOT, home)
                    systemctl.assert_called_once()
                self.assertFalse((home / watchdog.RESTORE_SLOT).exists())
                backup, = (root / "归档" / "故障恢复").iterdir()
                self.assertEqual((backup / SLOT / SLOT).read_bytes(), (save / SLOT).read_bytes())
                progress = json.loads(progress_file.read_text())
                self.assertEqual((progress["pending"], progress["remaining"], progress["history"]),
                                 (not expected, 6, ["earlier days"]))
                self.assertEqual(actions.exists(), not expected)
                if expected:
                    self.assertEqual((backup / messages.name).read_text(), original)
                    self.assertEqual([json.loads(line) for line in messages.read_text().splitlines()],
                                     [records[0], records[2]])
                    self.assertEqual((backup / actions.name).read_text(), '{"tool":"fight"}\n')
                else:
                    self.assertEqual(messages.read_text(), original)
