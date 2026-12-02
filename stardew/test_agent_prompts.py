import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from agent_prompts import execution_prompt, plan_prompt, planning_goals
from daily_journal import prepare_journal, route_for
from season_progress import completed_harvest_goals


class AgentPromptTests(unittest.TestCase):
    def setUp(self):
        self.day = "第1年春13日"
        self.current = {"day": self.day, "hour": "06:00", "cash": 9178, "inventory": [],
                        "free_slots": 9, "capacity": 24,
                        "completed_season_goals": ["backpack_24", "farm_chest", "spring_foraging"]}

    def test_commander_gets_today_and_unfinished_season_goals(self):
        prompt = plan_prompt(self.day, self.current, None)
        today, _ = route_for(self.day)
        self.assertIn(today, prompt)
        self.assertIn("## 春季未完成或待核目标", prompt)
        self.assertIn("春末前解锁矿洞电梯 40 层", prompt)
        self.assertIn("春末按可照料田格留足夏季播种款", prompt)
        self.assertNotIn("办理 24 格背包升级", prompt)
        self.assertNotIn("春末前完成春采集包", prompt)
        self.assertNotIn("<!-- goal:", prompt)
        self.assertIn("没有合适的下矿目标", prompt)
        self.assertNotIn("tidy_backpack", prompt)
        self.assertIn("快捷栏的近战武器和计划食用的补给", prompt)

    def test_draft_labels_baseline_and_uses_the_target_season(self):
        prompt = plan_prompt("第1年夏1日", {**self.current, "day": "第1年春28日"}, None, draft=True)
        self.assertIn("来自今天早晨", prompt)
        self.assertIn("## 第1年夏1日路线", prompt)
        self.assertIn("## 夏季未完成或待核目标", prompt)
        self.assertIn("夏末前解锁矿洞电梯 80 层", prompt)
        self.assertNotIn("## 春季未完成或待核目标", prompt)
        self.assertIn("路线", planning_goals("第1年夏3日", self.current))
        self.assertIn("夏末前解锁矿洞电梯 80 层", planning_goals("第1年夏3日", self.current))
        self.assertIn("没有合适的下矿目标", planning_goals("第1年夏3日", self.current))

    def test_executor_gets_one_pack_checklist_and_recovery_choices(self):
        with TemporaryDirectory() as temp:
            journal = Path(temp)
            prepare_journal(self.day, root=journal)
            prompt = execution_prompt(self.day, journal=journal, assignment={"date": self.day, "objectives": []})
        self.assertEqual(prompt.count("## 出发前清包"), 1)
        self.assertLess(prompt.index("tidy_backpack"), prompt.index('section="inventory"'))
        self.assertLess(prompt.index('section="inventory"'), prompt.index("store_items"))
        self.assertIn("第一排快捷栏（状态里的槽位 0–11）", prompt)
        self.assertIn("食物只带这趟预计会吃的种类和份数", prompt)
        self.assertIn("可以只带一根合用鱼竿", prompt)
        self.assertIn("普通采矿和定向采集都在体力低于 15 点时暂停本段", prompt)
        self.assertIn("条件恢复就从当前层继续", prompt)
        self.assertIn("体力降到 10 点或以下时停当前批次", prompt)
        self.assertIn("优先用 `eat` 补体力再继续钓", prompt)
        self.assertIn("没有合适的下矿目标", prompt)
        self.assertNotIn("六成血量", prompt)

    def test_harvest_evidence_does_not_use_seed_purchases_or_shipment(self):
        with TemporaryDirectory() as temp:
            receipts = Path(temp)
            spring = receipts / "第1年春22日.jsonl"
            rows = [{"tool": "buy", "outcome": "true", "text": "这次拿到了：草莓种子x70"},
                    {"tool": "ship_items", "outcome": "true", "text": "已把 69 个 草莓 放进出货箱"}]
            spring.write_text("\n".join(json.dumps(row) for row in rows), encoding="utf-8")
            self.assertEqual(completed_harvest_goals(receipts), [])
            rows.append({"tool": "harvest_crops", "outcome": "true",
                         "text": "收获了作物。\n这次拿到了：花椰菜x7、草莓（银星）x7、草莓x56"})
            spring.write_text("\n".join(json.dumps(row) for row in rows), encoding="utf-8")
            self.assertEqual(completed_harvest_goals(receipts), ["spring_strawberries"])
