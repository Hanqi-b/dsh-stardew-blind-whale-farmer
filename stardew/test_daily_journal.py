import json
from pathlib import Path
import tempfile
import unittest

from daily_journal import prepare_journal, prompt_for, receipt_clearing, route_for, update_journal


DAY, TOMORROW = "第1年春11日", "第1年春12日"
PARTIAL = "成功：清理了 39/60 处，剩余体力 10（普通树 5 棵已连树桩清完）；21 处体力预算不足，已跳过"


class JournalPromptTests(unittest.TestCase):
    def test_route_appears_once_even_with_journal_placeholder(self):
        day = "第1年春13日"
        route, _ = route_for(day)
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            prepare_journal(day, root=root)
            goals = (root / "今日目标.md").read_text(encoding="utf-8")
            prompt = prompt_for(day, root=root)
        self.assertIn(f"当日路线参考：{route}", goals)
        self.assertEqual(prompt.count(route), 1)
        self.assertIn(f"## {day}攻略\n\n{route}", prompt)


class ClearingJournalTests(unittest.TestCase):
    def write_receipts(self, root, rows):
        path = root / "receipts.jsonl"
        path.write_text("\n".join(json.dumps(row, ensure_ascii=False) for row in rows), encoding="utf-8")
        return path

    def test_partial_receipt_appended_without_rejecting_agent_review(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            path = self.write_receipts(root, [{"tool": "clear_area", "day": DAY, "text": PARTIAL}])
            result = update_journal(DAY, lambda: (TOMORROW, "06:00"),
                                    {"section": "regrets", "results": ["完成60处清理。"], "items": ["明天继续。"]},
                                    root=root, receipt_path=path)
            note = (root / "昨日遗憾.md").read_text(encoding="utf-8")
        self.assertIn("已更新", result)
        self.assertIn("完成60处清理。", note)
        self.assertIn("实际清理 39 处；本批目标 60 处；本批未清理 21 处", note)
        self.assertIn("普通树连树桩清完 5 棵", note)
        self.assertIn("以动作回执为准", note)

    def test_batches_deduplicate_receipt_and_effect_ids_without_summing_targets(self):
        effect = {"tool": "clear_area", "action_id": "game-1", "day": DAY}
        rows = [
            {"tool": "clear_area", "action_id": "receipt-1", "text": PARTIAL, "action_effects": [effect]},
            {"tool": "clear_area", "action_id": "receipt-1", "text": PARTIAL},
            {"tool": "get_state", "action_effects": [{**effect, "text": PARTIAL}]},
            {"tool": "clear_area", "action_id": "receipt-copy", "text": PARTIAL, "action_effects": [effect]},
            {"tool": "clear_area", "action_id": "receipt-copy", "text": PARTIAL},
            {"tool": "clear_area", "action_id": "receipt-2", "text": "成功：清理了 21/21 处，剩余体力 10"},
            {"tool": "clear_area", "day": TOMORROW, "text": PARTIAL},
        ]
        with tempfile.TemporaryDirectory() as folder:
            text = receipt_clearing(self.write_receipts(Path(folder), rows), DAY)
        self.assertEqual(text.count("clear_area 清障批次"), 2)
        self.assertIn("清障批次 2：实际清理 21 处；本批目标 21 处；本批未清理 0 处", text)
        self.assertIn("普通树连树桩清完数量未记录", text)
        self.assertIn("批次可能重叠", text)

    def test_legacy_text_and_malformed_records_do_not_invent_counts(self):
        rows = [
            {"tool": "clear_area", "outcome": "true", "text": "成功：清理了 8/10 处，剩余体力 5", "action_id": []},
            {"tool": "clear_area", "text": None},
            {"tool": "clear_area", "text": "成功：清理了 11/10 处，剩余体力 5"},
            {"tool": "clear_area", "text": "成功：指定区域没有可清理障碍"},
            {"tool": "get_state", "text": PARTIAL},
            {"tool": "clear_area", "text": "失败：清理了 0/3 处，剩余体力 5", "action_effects": "invalid"},
        ]
        with tempfile.TemporaryDirectory() as folder:
            text = receipt_clearing(self.write_receipts(Path(folder), rows), DAY)
        self.assertEqual(text.count("clear_area 清障批次"), 2)
        self.assertIn("实际清理 8 处；本批目标 10 处；本批未清理 2 处", text)
        self.assertIn("实际清理 0 处；本批目标 3 处；本批未清理 3 处", text)
        self.assertNotIn("普通树连树桩清完 0 棵", text)


if __name__ == "__main__":
    unittest.main()
