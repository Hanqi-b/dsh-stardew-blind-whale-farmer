from contextlib import redirect_stdout
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from campaign import PlanningTimeout, review_day, run_campaign
from commander_observation import day_receipts, receipt_topics, serve
from daily_journal import shift
from strawberry_ale_route import DAYS, END, MODE, SPRING_REVIEW, START, fallback_plan, route_prompt


DAY, TOMORROW = "第1年春8日", "第1年春9日"
SUMMER_DAWN = "第1年夏1日"


def plan(day=DAY):
    return {"days": [{"date": day, "objectives": [{"goal": "浇水", "by": "16:00", "budget": 0,
                                                   "fallback": "补水", "required": True}]}]}


class ReviewTests(unittest.TestCase):
    def test_strawberry_ale_timeouts_resume_into_the_same_route_and_stop_at_fall_dawn(self):
        current = {"day": START, "hour": "06:00", "cash": 500, "inventory": [], "capacity": 12, "free_slots": 12}
        assignments = {}

        def model(prompt, **options):
            self.assertIn("草莓", prompt)
            if options.get("review"):
                return {"review": "已核对。"}
            self.assertEqual(options["timeout"], 80 if options.get("draft") else 90)
            raise PlanningTimeout("方案超时")

        def play(assignment, path, resume, *, mode, **kwargs):
            self.assertEqual(mode, MODE)
            self.assertNotIn(assignment["date"], assignments)
            assignments[assignment["date"]] = " ".join(item["goal"] for item in assignment["objectives"])
            current["day"] = shift(current["day"], 1)
            if len(assignments) == 1:
                raise KeyboardInterrupt()

        def saved(day):
            self.assertEqual((current["day"], current["hour"]), (day, "06:00"))

        def keg_snapshot(day):
            saved(day)
            return {"placed": 0, "ready": 0}

        with tempfile.TemporaryDirectory() as folder, redirect_stdout(io.StringIO()) as log:
            root = Path(folder)
            with self.assertRaises(KeyboardInterrupt):
                run_campaign(root, current.copy, model, play, saved, days=DAYS, mode=MODE, keg_snapshot=keg_snapshot,
                             pause_at=SUMMER_DAWN)
            self.assertEqual(json.loads((root / "行程.json").read_text())["mode"], MODE)
            paused = run_campaign(root, current.copy, model, play, saved, keg_snapshot=keg_snapshot)
            self.assertEqual((paused["paused_at"], paused["remaining"], paused["pending"]), (SUMMER_DAWN, 28, False))
            self.assertEqual(len(assignments), 28)
            self.assertNotIn(SUMMER_DAWN, assignments)
            result = run_campaign(root, current.copy, model, play, saved, keg_snapshot=keg_snapshot)
        self.assertEqual((result["day"], result["remaining"], result["status"]), (END, 0, "day_limit"))
        self.assertNotIn("paused_at", result)
        self.assertEqual(len(assignments), DAYS)
        self.assertEqual(len(result["keg_checkpoints"]), DAYS + 1)
        self.assertNotIn(END, assignments)
        self.assertIn("草莓", assignments["第1年春13日"])
        self.assertIn("下午转回钓鱼", assignments["第1年春5日"])
        self.assertIn("春21日前材料够几台就制挂几台", assignments["第1年春20日"])
        self.assertIn("冲刺400株啤酒花", assignments[SUMMER_DAWN])
        self.assertIn("PLAN_FALLBACK", log.getvalue())

    def test_spring_opening_priorities_and_full_festival_budget(self):
        for number in (3, 8, 9, 10, 11, 12, 13):
            day = f"第1年春{number}日"
            objectives = fallback_plan(day, {"cash": 20000})["days"][0]["objectives"]
            if number == 3:
                self.assertIn("玻璃纤维竿", route_prompt(day))
                self.assertIn("玻璃纤维竿", objectives[0]["goal"])
                self.assertEqual(objectives[0]["budget"], 2000)
            elif number <= 12:
                self.assertIn("白天主要时间留给钓鱼", route_prompt(day))
                self.assertIn("白天主要时间留给钓鱼", objectives[0]["goal"])
                self.assertTrue(objectives[0]["required"])
                self.assertIn("200 格", objectives[1]["goal"])
            else:
                self.assertEqual(objectives[1]["budget"], 20000)
                self.assertIn("200颗", objectives[1]["goal"])

    def test_festival_pause_writes_audit_and_leaves_spring14_unplayed(self):
        current = {"day": SPRING_REVIEW, "hour": "06:00"}
        audit = {"bought": 200, "planted": 160, "unplanted": 40}

        def saved(day):
            self.assertEqual(day, SPRING_REVIEW)

        def unexpected(*args, **kwargs):
            self.fail("Paused campaign attempted to plan or play Spring 14")

        with tempfile.TemporaryDirectory() as folder, redirect_stdout(io.StringIO()):
            root = Path(folder)
            state = {"id": "test", "day": SPRING_REVIEW, "remaining": DAYS - 13, "pending": False,
                     "milestone": None, "days": [], "history": [{}] * 13, "status": "running",
                     "mode": MODE, "start_day": START, "pause_at": SPRING_REVIEW}
            (root / "行程.json").write_text(json.dumps(state), encoding="utf-8")
            with patch("strawberry_ale_metrics.strawberry_festival_planting", return_value=audit):
                result = run_campaign(root, current.copy, unexpected, unexpected, saved, save_slot="Farm_1")
            report = root / "行程回执" / "test" / "草莓采购与播种.json"
            self.assertEqual(json.loads(report.read_text(encoding="utf-8")), audit)
            self.assertEqual(result["spring13_planting"], audit)
            self.assertEqual(result["paused_at"], SPRING_REVIEW)

    def test_summer_hops_fallback_budgets_400_seeds_and_keeps_money_for_other_work(self):
        for cash, seed_budget in ((69015, 24000), (1000, 960), (0, 0)):
            with self.subTest(cash=cash):
                objectives = fallback_plan(SUMMER_DAWN, {"cash": cash})["days"][0]["objectives"]
                self.assertEqual(objectives[0]["budget"], seed_budget)
                self.assertEqual(sum(item["budget"] for item in objectives), cash)
        self.assertIn("冲刺400株啤酒花", route_prompt(SUMMER_DAWN))
        self.assertIn("补买铜铁矿", route_prompt(SUMMER_DAWN))
        self.assertIn("优先吃金星啤酒花", route_prompt("第1年夏12日"))

    def test_absent_topics_and_draft_acceptance(self):
        calls, state = [], {}

        def model(prompt, **kwargs):
            calls.append((prompt, kwargs))
            return {"review": "日记确认浇透，睡前体力未知。", "use_draft": True}

        draft = plan(TOMORROW)
        review, next_plan, _ = review_day(model, "# 今日目标 · " + DAY + "\n- 下矿并买包\n"
                                         "# 昨日遗憾 · " + DAY + "\n## 实际结果\n- 已浇透作物。\n"
                                         "- 全天没有下矿。\n"
                                         "- 没有可核实的金币扣减记录。\n- 已确认支出合计：0g。",
                                         DAY, TOMORROW, {}, draft, None, 2, state=state)
        self.assertEqual(len(calls), 1)
        self.assertEqual(calls[0][1]["timeout"], 60)
        self.assertEqual(state["sections"]["mining"]["status"], "skipped")
        self.assertEqual(state["sections"]["economy"]["status"], "skipped")
        self.assertEqual(next_plan, draft)
        self.assertIn("日记确认浇透", review)

    def test_timeout_retains_other_sections_without_claiming_milestone(self):
        state, calls, checkpoints = {}, [], []

        def model(prompt, **kwargs):
            calls.append(kwargs["timeout"])
            if len(calls) == 1:
                raise PlanningTimeout("超时")
            return {"review": "只有本段证据。", "milestone_met": True}

        handoff = "# 昨日遗憾 · " + DAY + "\n- 作物已浇透。\n- 购买种子花费100g。\n- 矿洞撤退。"
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / (DAY + ".jsonl")
            path.write_text(json.dumps({"tool": "explore_mine", "outcome": "false",
                                        "text": "失败：生命已到停止线；停在 第 11 层；请撤退"}))
            review, _, met = review_day(model, handoff, DAY, TOMORROW, {}, None, "完成目标", 1,
                                        receipt_path=path, state=state,
                                        checkpoint=lambda: checkpoints.append(json.dumps(state)))
        self.assertEqual(calls, [60, 60, 60])
        self.assertEqual(len(checkpoints), 4)
        self.assertFalse(met)
        self.assertIn("结果未知", review)
        review_day(model, handoff, DAY, TOMORROW, {}, None, "完成目标", 1, state=state)
        self.assertEqual(len(calls), 3)

    def test_mining_requires_activity_evidence(self):
        unrelated = [
            {"tool": "bundle_info", "outcome": "true", "text": "成功：矿洞收集包"},
            {"tool": "travel_to", "outcome": "false", "text": "失败：找不到从 Farm 到 Mine 的路线"},
            {"tool": "explore_mine", "outcome": "false", "text": "失败：没有骷髅钥匙，进不了骷髅洞穴"},
        ]
        actual = [
            {"tool": "travel_to", "outcome": "true", "text": "成功：已到达 Mine，位置 (18,13)"},
            {"tool": "explore_mine", "outcome": "true", "text": "成功：下了两层"},
            {"tool": "use_tool", "outcome": "false", "action_effects": {"location": "UndergroundMine11"}},
            {"event": "get_state", "state": {"location": "VolcanoDungeon5"}},
        ]
        for row in unrelated:
            self.assertNotIn("mining", receipt_topics(row))
        for row in actual:
            self.assertIn("mining", receipt_topics(row))

    def test_process_resume_skips_play_and_completed_review(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            current = {"day": DAY, "hour": "06:00", "cash": 500, "inventory": [], "capacity": 12, "free_slots": 12}
            plays, reviews = [], []

            def model(prompt, **kwargs):
                if not kwargs.get("review"):
                    return plan()
                topic = next(key for key, word in (("agriculture", "【农场"), ("economy", "【经营"), ("mining", "【下矿")) if word in prompt)
                reviews.append(topic)
                if topic == "economy" and reviews.count("economy") == 1:
                    raise KeyboardInterrupt()
                return {"review": topic + "已按证据核实。"}

            def play(assignment, path, resume, **kwargs):
                plays.append(resume)
                path.write_text("\n".join(json.dumps({"tool": name, "text": text, "day": DAY}, ensure_ascii=False)
                                          for name, text in (("water_crops", "成功：浇了10株"),
                                                             ("buy", "成功：买了 1 个 种子，花费 100g，剩余 400g"),
                                                             ("explore_mine", "成功：矿洞撤退"))), encoding="utf-8")
                current["day"] = TOMORROW

            with self.assertRaises(KeyboardInterrupt):
                run_campaign(root, lambda: current.copy(), model, play, lambda day: None, days=1)
            persisted = json.loads((root / "行程.json").read_text())
            self.assertTrue(persisted["pending"])
            self.assertEqual(persisted["review_pending"]["sections"]["agriculture"]["status"], "done")
            result = run_campaign(root, lambda: current.copy(), model, play, lambda day: None)
            self.assertEqual(plays, [False])
            self.assertEqual(reviews.count("agriculture"), 1)
            self.assertEqual(result["remaining"], 0)
            self.assertEqual(len(result["history"]), 1)
            self.assertEqual(result["status"], "day_limit")
            self.assertNotIn("review_pending", result)

    def test_compact_receipts_filter_effect_tools_and_bound_page(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            path = root / (DAY + ".jsonl")
            row = {"tool": "get_state", "text": "x" * 3000,
                   "action_effects": [{"tool": "sleep", "stamina_before": 42, "stamina_after": 270}]}
            path.write_text("\n".join([json.dumps(row)] * 5 + ["broken"]), encoding="utf-8")
            data = day_receipts(root, DAY, "sleep", limit=2)
            self.assertEqual(data["total"], 5)
            self.assertEqual(data["next_offset"], 2)
            self.assertEqual(len(data["records"][0]["text"]), 900)
            self.assertEqual(data["records"][0]["resources"][0]["stamina_before"], 42)
            self.assertEqual(len(day_receipts(root, DAY, "sleep", compact=False, limit=1)["records"][0]["text"]), 3000)

    def test_stamina_routing_and_sleep_evidence(self):
        self.assertNotIn("agriculture", receipt_topics({"tool": "buy", "action_effects": [{"stamina_before": 50, "stamina_after": 50}]}))
        self.assertIn("agriculture", receipt_topics({"tool": "fish", "action_effects": [{"stamina_before": 50, "stamina_after": 40}]}))
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / (DAY + ".jsonl")
            rows = [{"tool": "water_crops", "text": "浇水", "day": DAY} for _ in range(8)]
            rows.insert(4, {"tool": "sleep", "day": DAY, "action_effects": [{"tool": "sleep", "stamina_before": 42, "stamina_after": 270}]})
            path.write_text("\n".join(json.dumps(row) for row in rows))
            state = {}
            review_day(lambda prompt, **kwargs: {"review": "已核实睡前读数。"}, "", DAY, TOMORROW, {}, None, None, 1,
                       receipt_path=path, state=state)
            self.assertIn("sleep", [row["tool"] for row in state["sections"]["agriculture"]["evidence"]])

    def test_clearing_facts_override_prose_even_when_batch_is_not_sampled(self):
        calls, state = [], {}
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / (DAY + ".jsonl")
            rows = [{"tool": "water_crops", "text": "成功：浇了10株", "day": DAY} for _ in range(8)]
            rows.insert(4, {"tool": "clear_area", "day": DAY,
                            "text": "成功：清理了 39/60 处，剩余体力 10（普通树 5 棵已连树桩清完）；21 处体力预算不足"})
            path.write_text("\n".join(json.dumps(row, ensure_ascii=False) for row in rows), encoding="utf-8")
            for claim in ("完成60处清理。", "清障完成60处。"):
                # The first claim has no agriculture keyword and is omitted from the topic notes.
                handoff = "# 昨日遗憾 · " + DAY + "\n## 实际结果\n- " + claim + "\n## 遗憾与补救\n- 作物已浇透。"
                state = {}
                review_day(lambda prompt, **kwargs: calls.append(prompt) or {"review": "实际清理39处，目标60处。"},
                           handoff, DAY, TOMORROW, {}, None, None, 1, receipt_path=path, state=state)
        self.assertEqual(len(calls), 2)
        self.assertNotIn("clear_area", [row["tool"] for row in state["sections"]["agriculture"]["evidence"]])
        for prompt in calls:
            self.assertIn("实际清理 39 处；本批目标 60 处；本批未清理 21 处", prompt)
            self.assertIn("普通树连树桩清完 5 棵", prompt)
            self.assertIn("日记叙述与动作回执冲突时以回执为准", prompt)
            self.assertTrue(prompt.startswith("## 执行 agent 的日记（先读）"))
            self.assertLess(prompt.index("实际清理 39"), prompt.index("定点证据"))
        self.assertIn("清障完成60处。", calls[1])

    def test_server_enforces_two_read_queries(self):
        incoming = "\n".join(json.dumps({"id": index, "method": "tools/call", "params": {"name": "read_saved_state"}})
                             for index in range(3))
        output = io.StringIO()
        with patch("commander_observation.sys.stdin", io.StringIO(incoming)), redirect_stdout(output), \
                patch("commander_observation.saved_state", return_value={"cash": 100}) as read:
            serve("test", Path("unused"), max_queries=2)
        responses = [json.loads(line) for line in output.getvalue().splitlines()]
        self.assertEqual(read.call_count, 2)
        self.assertTrue(responses[-1]["result"]["isError"])
        self.assertIn("预算已用完", responses[-1]["result"]["content"][0]["text"])


if __name__ == "__main__":
    unittest.main()
