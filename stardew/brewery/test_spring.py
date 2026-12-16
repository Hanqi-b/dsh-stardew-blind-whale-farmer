"""Regressions for the early return to bed and spending the walk-home reserve."""

import json
import subprocess
import unittest
from concurrent.futures import Future
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch

from spring import Spring, settled_harvest
from spring_field import finish_berries, sow_berries
from spring_memory import History
from spring_plan import propose
from spring_work import LAST_JOB, RESERVE, daytime, finish, try_area, work_order


class EveningTest(unittest.TestCase):
    def test_old_1420_save_uses_food_from_chest_and_goes_back_to_work(self):
        game = Spring.__new__(Spring)
        game.day = 1
        game.history = History()
        game.state = {"loc": "Farm", "t": 860, "stamina": 52, "slots": 11, "bag": {"0": ("喷壶", 1, 0)}}
        game.record = lambda **kw: None
        onions = 13
        actions = []

        def act(command, **kw):
            nonlocal onions
            actions.append(command)
            s = game.state.copy()
            bag = s["bag"].copy()
            s["bag"] = bag
            if command == "take_items":
                for name in kw["items"].split(","):
                    if name == "大葱":
                        bag["5"] = (name, onions, 13)
                        onions = 0
                    else:
                        bag[str(len(bag))] = (name, 1, 0)
            elif command == "eat":
                name, n, energy = bag.pop(kw["item"])
                if n > 1:
                    bag[kw["item"]] = (name, n - 1, energy)
                s["stamina"] += energy
                s["t"] += 10
            elif command == "fell_trees":
                s["stamina"] -= 30 * kw["max"]
                s["t"] += 50 * kw["max"]
            elif command == "clear_area":
                if kw["x2"] - kw["x1"] < 7:
                    s["stamina"] -= min(4, s["stamina"] - RESERVE)
                s["t"] += 10
            else:
                self.assertEqual(command, "tidy_backpack")
            self.assertGreaterEqual(s["stamina"], RESERVE)
            game.state = s
            return "成功"

        game.step = act
        with patch("spring_work.tool", return_value="农场箱：大葱 x13"):
            daytime(game)
            finish(game)
        self.assertGreater(actions.count("fell_trees"), 1)
        self.assertIn("eat", actions)
        self.assertGreater(game.state["t"], 1200)
        self.assertLess(game.state["t"], 1500)
        self.assertNotIn("sleep", actions)

    def test_close_to_bed_no_unnecessary_food_or_long_trip(self):
        self.assertEqual(work_order(1, LAST_JOB, 90, True, 0, 0, set())[0], "home")
        self.assertEqual(work_order(1, LAST_JOB - 5, 8, True, 0, 0, set())[0], "home")
        self.assertEqual(work_order(1, 1000, 10, False, 0, 0, set())[0], "home")

    def test_dry_strawberries_before_field_expansion_and_tree_cutting(self):
        job, n = work_order(14, 1200, 46, False, 61, 90, set())
        self.assertEqual(job, "water")
        self.assertLessEqual(n * 2, 46 - RESERVE)
        self.assertEqual(work_order(14, 1200, 5, True, 61, 90, set())[0], "eat")


class RecoveryTest(unittest.TestCase):
    def test_interrupted_batch_resumes_only_the_saved_field(self):
        g = Spring.__new__(Spring)
        calls = []
        g.eat = lambda: calls.append("eat") or True
        g.step = lambda name, **args: calls.append((name, args)) or "成功"
        finish_berries(g, "失败：锄地会让体力低于约 10 点（prepare_field mode=resume plan_id=5）")
        self.assertEqual(calls, ["eat", ("prepare_field", {"mode": "resume", "plan_id": 5})])
        with self.assertRaisesRegex(RuntimeError, "稻草人"):
            finish_berries(g, "失败：缺少稻草人（prepare_field mode=resume plan_id=6）")
        self.assertEqual(len(calls), 2)

    def test_missing_scarecrow_replans_only_inside_existing_coverage(self):
        with TemporaryDirectory() as folder:
            g = Spring.__new__(Spring)
            g.folder = Path(folder)
            g.save = g.folder / "save"
            g.day = 13
            g.state = {"bag": {"1": ("草莓种子", 2, 0)}, "stamina": 14}
            g.record = lambda **kw: None
            path = g.folder / "strawberry-field.json"
            path.write_text(json.dumps({"locked": True, "protected_tiles": [[1, 0], [9, 0]]}))
            calls = []

            def step(name, **kw):
                calls.append((name, kw["mode"], kw["layout"]))
                return "成功"

            g.step = step
            candidate = {
                "protected_tiles": [(1, 0), (2, 0)],
                "scarecrows_to_place": [(9, 1)],
                "prepare_field": {"x1": 0, "y1": 0, "layout": ".++", "mode": "preview", "scarecrow": True},
            }
            with (
                patch("spring_field.layout", return_value={"soil": ["bbbbbbbbbb"]}),
                patch("spring_field.saved_field", return_value=(set(), {(0, 0)})),
                patch("spring_field.design", return_value=candidate),
            ):
                with self.assertRaisesRegex(RuntimeError, "缺少稻草人"):
                    sow_berries(g, 2)
                self.assertFalse(calls)
                candidate["scarecrows_to_place"] = []
                sow_berries(g, 2)
            self.assertEqual(calls, [("prepare_field", "preview", ".++"), ("prepare_field", "execute", ".++")])
            self.assertEqual(json.loads(path.read_text())["protected_tiles"], [[1, 0], [2, 0]])

    @patch("spring.time.sleep")
    def test_delayed_berry_before_shipping(self, _sleep):
        first = {"cash": 25580, "slots": 16, "bag": {"3": ("草莓", 132, 50), "4": ("沙拉", 2, 113)}}
        last = dict(first, bag={**first["bag"], "3": ("草莓", 133, 50)})
        with patch("spring.read", side_effect=[last, last]):
            self.assertEqual(settled_harvest(first), last)
        for suspect in [
            dict(last, cash=25570),
            dict(last, bag={"3": ("草莓", 133, 50)}, slots=17),
            dict(last, bag={**last["bag"], "4": ("沙拉", 1, 113)}),
            dict(last, bag={**last["bag"], "3": ("草莓", 133, 90)}),
        ]:
            with patch("spring.read", return_value=suspect), self.assertRaises(RuntimeError):
                settled_harvest(first)

    def test_missing_axe_is_retryable_after_collecting_it(self):
        game = Spring.__new__(Spring)
        game.history = History()
        game.day = 11
        game.state = {"loc": "Farm", "day": 11, "bag": {"0": ("镰刀", 1, 0)}}
        game.record = lambda **kw: None
        calls = []
        game.step = lambda name, **kw: calls.append(name)
        area = {"x1": 62, "y1": 18, "x2": 69, "y2": 21, "include_trees": False}
        game.history.update(
            "clear_area", area, game.state, game.state, "区域内没有可以清理的东西（背包里缺少：斧头）"
        )
        try_area(game, "clear_area", **area)
        self.assertFalse(calls)
        game.state["bag"]["1"] = ("斧头", 1, 0)
        try_area(game, "clear_area", **area)
        self.assertEqual(calls, ["clear_area"])

    def test_restart_skips_failed_gate_and_keeps_the_river(self):
        town = {"loc": "Town", "day": 7}
        history = [
            {"command": "fish", "args": {}, "before": town},
            {"result": "成功：在 Town (73,101) 朝右抛，钓到 4 次", "after": town},
            {"command": "travel_to", "args": {}, "before": dict(town, loc="Farm")},
            {"result": "成功：已到达 Town，位置 (0,54)", "after": town},
            {"command": "fish", "args": {}, "before": town},
            {"result": "失败：附近 30 格内找不到能钓鱼的岸边", "after": town},
        ]
        game = Spring.__new__(Spring)
        with TemporaryDirectory() as folder:
            path = Path(folder) / "trace.jsonl"
            path.write_text("\n".join(map(json.dumps, history)))
            game.history = History.load(path, 8)
        game.unproductive = set()
        game.state = dict(
            town,
            day=8,
            position=(0, 54),
            t=370,
            slots=16,
            stamina=173,
            menu="无（可以自由行动）",
            bag={"2": ("玻璃纤维棒", 1, 0)},
        )
        game.adopt = lambda: {"casts": 4}
        actions = []

        def step(name, **args):
            actions.append((name, game.state["position"]))
            if name == "move_to":
                game.state["position"] = (args["x"], args["y"])
            else:
                game.state["t"] = 840
            return "成功"

        game.step = step
        game.fish(840)
        self.assertEqual(actions, [("move_to", (0, 54)), ("fish", (73, 101))])

    def test_0730_reassigns_fishing_instead_of_closing(self):
        game = Spring.__new__(Spring)
        game.day = 8
        game.unproductive = {"Town"}
        game.state = {"loc": "Farm", "t": 450, "stamina": 173, "bag": {"2": ("玻璃纤维棒", 1, 0)}}
        route = []
        game.record = lambda **kw: None
        game.step = lambda name, **kw: self.assertEqual(name, "tidy_backpack")
        game.ship = lambda: None

        def travel(loc):
            route.append(loc)
            game.state["loc"] = loc

        def fish(until):
            game.state["t"] = until

        game.travel, game.fish = travel, fish
        with self.assertRaisesRegex(RuntimeError, "白天不能"):
            finish(game)
        daytime(game)
        self.assertEqual(route, ["Beach", "Farm"])
        self.assertGreaterEqual(game.state["t"], 1080)

    def test_cave_choice_uses_the_displayed_index_once(self):
        game = Spring.__new__(Spring)
        game.state = {
            "menu": "正在播放剧情/节日事件。剧情中出现对话时用 dialogue 推进。\n对话框：你喜欢哪个？\n选项（用 dialogue 并传 choice 序号回答）：\n  0: 蝙蝠\n  1: 蘑菇",
            "loc": "Farm",
        }
        calls = []

        def step(name, **kw):
            calls.append((name, kw))
            return "成功"

        game.step = step
        with self.assertRaisesRegex(RuntimeError, "待确认"):
            game.resolve()
        self.assertEqual(calls, [("dialogue", {"choice": 1})])

    def test_town_gate_without_water_switches_to_lake(self):
        game = Spring.__new__(Spring)
        game.unproductive = set()
        game.history = History()
        game.state = {
            "loc": "Town",
            "t": 370,
            "slots": 23,
            "stamina": 270,
            "menu": "无（可以自由行动）",
            "bag": {"2": ("玻璃纤维棒", 1, 0)},
        }
        game.adopt = lambda: {"casts": 4}
        spots = []

        def step(name, **kw):
            if name == "travel_to":
                game.state["loc"] = kw["location"]
                return "成功"
            spots.append(game.state["loc"])
            if game.state["loc"] == "Town":
                return "失败：附近 30 格内找不到能钓鱼的岸边"
            game.state["t"] = 840
            return "成功：钓到 4 次"

        game.step = step
        game.fish(840)
        self.assertEqual(spots, ["Town", "Mountain"])


class DecisionTest(unittest.TestCase):
    @patch("spring_plan.ask")
    def test_zero_casts_only_before_rod(self, ask):
        ask.return_value = ({"destination": "Beach", "casts": 0, "field": 24}, ["deepseek-v4.1-flash"])
        self.assertEqual(propose({"day": 1})["source"], "claude-ds")
        self.assertEqual(propose({"day": 2})["source"], "local")

    @patch("claude_day.subprocess.run", side_effect=subprocess.TimeoutExpired("claude-ds", 180))
    def test_deadline_and_local_fallback(self, run):
        decision = propose({"day": 8})
        self.assertEqual(run.call_args.kwargs["timeout"], 180)
        command = run.call_args.args[0]
        self.assertEqual(command[command.index("--effort") + 1], "high")
        env = run.call_args.kwargs["env"]
        self.assertEqual(env["CLAUDE_CODE_AUTO_COMPACT_WINDOW"], "300000")
        self.assertNotIn("DISABLE_AUTO_COMPACT", env)
        self.assertNotIn("CLAUDE_AUTOCOMPACT_PCT_OVERRIDE", env)
        self.assertIn("必须在 180 秒内输出最终 JSON 答案", run.call_args.kwargs["input"])
        self.assertEqual((decision["source"], decision["error"]), ("local", "TimeoutExpired"))

    def test_takeover_during_wait_invalidates_decision(self):
        game = Spring.__new__(Spring)
        game.instance = "game"
        game.slot = "save"
        game.pending = Future()
        game.pending.set_result({"order": {"casts": 4}})
        settings = {
            "instance": "game",
            "playerInControl": True,
            "agentRunning": False,
            "settings": {"freezeTime": True},
        }
        with (
            patch("spring.request", side_effect=[settings, {"saveSlot": "save"}]),
            self.assertRaisesRegex(RuntimeError, "控制权"),
        ):
            game.adopt()
