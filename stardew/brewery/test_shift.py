"""Exercise the real scheduler and ledger against a small fake SMAPI farm."""

import json
import subprocess
import unittest
from concurrent.futures import Future
from contextlib import ExitStack, redirect_stdout
from io import StringIO
from tempfile import TemporaryFile
from threading import Event
from unittest.mock import patch

import live
import shift
from audit import replay
from shift import Order, ProductionDay


class ShiftTest(unittest.TestCase):
    def setUp(self):
        self.stack = ExitStack()
        self.addCleanup(self.stack.close)
        self.stack.enter_context(redirect_stdout(StringIO()))
        self.log = self.stack.enter_context(TemporaryFile(mode="w+"))  # noqa: SIM115
        self.state = {
            "day": "第1年夏27日",
            "time": "06:00",
            "cash": 500,
            "location": "FarmHouse",
            "free": True,
            "ready": 4,
            "slots": 8,
            "stamina": 25,
            "position": [0, 0],
            "bag": [],
        }
        self.dry = 0
        self.bins = {(1, 0): "空闲", (4, 0): "空闲"}
        self.actions = []
        self.control = False
        self.first_move = Event()
        self.stuck = False
        self.record_fill = True
        self.planner = lambda facts: (Order("harvest", 48, 120), ["test"])
        for module in (live, shift):
            self.stack.enter_context(
                patch.object(module, "observe", side_effect=lambda: self.state.copy())
            )
            self.stack.enter_context(patch.object(module, "request", side_effect=self.status))
        self.stack.enter_context(patch.object(live, "tool", side_effect=self.act))
        self.stack.enter_context(patch.object(shift, "kegs", side_effect=self.bins.copy))
        self.stack.enter_context(
            patch.object(
                shift, "layout", side_effect=lambda: {"walkable": ["10100"], "dry": [0] * self.dry}
            )
        )

    def status(self, path):
        return {
            "saveSlot": "test",
            "playerInControl": self.control,
            "instance": "a",
            "agentRunning": False,
            "settings": {"freezeTime": True, "sessionDays": 1},
            "sessionEnded": False,
        }

    def act(self, name, **args):
        self.actions.append((name, args))
        s = self.state
        if name == "travel_to":
            self.first_move.set()
            s["location"] = "Farm"
        elif name == "harvest_crops":
            if self.stuck:
                return "失败：不可达"
            n = min(2, s["ready"])
            s["ready"] -= n
            self.dry += n
            s["bag"] = (
                [("2", "啤酒花", "", 2)]
                if s["ready"]
                else [("2", "啤酒花", "", 2), ("3", "啤酒花", "金星", 2)]
            )
            return "失败：动作超时，已中止" if s["ready"] else "成功：收获了：作物 2 株"
        elif name == "eat":
            s.update(stamina=106, bag=[("2", "啤酒花", "", 2), ("3", "啤酒花", "金星", 1)])
        elif name == "water_crops":
            self.dry = 0
        elif name == "interact":
            s["bag"] = [("2", "啤酒花", "", 1), *s["bag"][1:]]
            if self.record_fill:
                self.bins[args["x"], args["y"]] = "加工中"
            return "成功：把 啤酒花 放进了小桶，正在做淡啤酒"
        elif name == "ship_items":
            s["bag"] = s["bag"][:1]
            return "成功：已把 1 个 啤酒花 放进出货箱（预计今晚结算约 40g）"
        elif name == "sleep":
            s.update(day="第1年夏28日", cash=540, time="06:00", location="FarmHouse")
        else:
            self.fail("unexpected " + name)
        return "成功"

    def test_model_can_wait_for_first_move_without_blocking_executor(self):
        def timed_out(facts):
            self.assertTrue(self.first_move.wait(1))
            raise subprocess.TimeoutExpired("planner", 18)

        day = ProductionDay(self.log, "test", timed_out)
        day.work()
        result = day.report()
        self.assertEqual([args["max"] for name, args in self.actions if name == "harvest_crops"], [4, 2])
        self.assertEqual(result["decisions"][0]["source"], "local")
        self.assertEqual(
            (result["picked"], result["eaten_hops"], result["filled"], result["received"]), (4, 1, 1, 40)
        )
        self.assertEqual(result["blocked"], [(4, 0)])
        self.assertEqual(self.dry, 0)

    def test_no_progress_has_a_limit_and_does_not_end_day(self):
        self.stuck = True
        day = ProductionDay(self.log, "test", self.planner)
        with self.assertRaisesRegex(RuntimeError, "农务未完成"):
            day.work()
        names = [name for name, _ in self.actions]
        self.assertEqual(names.count("harvest_crops"), 2)
        self.assertNotIn("sleep", names)

    def test_unconfirmed_keg_cannot_be_counted(self):
        self.record_fill = False
        day = ProductionDay(self.log, "test", self.planner)
        with self.assertRaisesRegex(RuntimeError, "投料未确认"):
            day.work()
        self.assertEqual(day.ledger.summary()["filled"], 0)

    def test_stale_inventory_and_takeover_block_writes(self):
        day = ProductionDay(self.log, "test", self.planner)
        self.control = True
        with self.assertRaisesRegex(RuntimeError, "控制权"):
            day.step("travel_to", location="Farm")
        self.control = False
        self.state["bag"] = [("2", "啤酒花", "", 2)]
        with self.assertRaisesRegex(RuntimeError, "现场已变化"):
            day.step("ship_items", item="2", count=1)
        self.assertEqual(self.actions, [])

    def test_invalid_plan_cannot_add_unapproved_actions(self):
        with self.assertRaises(ValueError):
            Order.parse({"first": "brew", "batch": 48, "review_minutes": 180, "sleep": True})

    def test_expired_order_does_not_override_local_work(self):
        day = ProductionDay(self.log, "test", self.planner)
        morning = day.state.copy()
        current = day.order
        for change in ({"time": "10:10"}, {"cash": 501}, {"day": "第1年夏28日"}, {"free": False}):
            with self.subTest(change=change):
                day.state = {**morning, **change}
                day.pending_plan = Future()
                day.pending_plan.set_result((morning, Order("brew", 72, 240), {}))
                self.assertFalse(day.adopt())
                self.assertFalse(day.decisions[-1]["applied"])
                self.assertEqual(day.order, current)

    def test_lost_shipping_reply_stops_before_repeating_or_sleeping(self):
        def disconnect(name, **args):
            result = self.act(name, **args)
            if name == "ship_items":
                raise TimeoutError("lost reply")
            return result

        day = ProductionDay(self.log, "test", self.planner)
        with patch.object(live, "tool", side_effect=disconnect), self.assertRaises(TimeoutError):
            day.work()
        names = [name for name, _ in self.actions]
        self.assertEqual(names.count("ship_items"), 1)
        self.assertNotIn("sleep", names)
        self.assertEqual(day.ledger.summary()["shipped_hops"], 0)
        self.log.seek(0)
        events = list(map(json.loads, self.log))
        with self.assertRaisesRegex(RuntimeError, "ship_items 缺少回执"):
            replay(events, {}, {})

    def test_replay_rejects_inflated_summary_and_missing_receipt(self):
        day = ProductionDay(self.log, "test", self.planner)
        day.work()
        day.record(event="settled", **day.report())
        self.log.seek(0)
        events = list(map(json.loads, self.log))
        opening = {"cash": 500, "shipped_hops": 6, "shipped_ale": 0}
        closing = {"cash": 540, "shipped_hops": 7, "shipped_ale": 0}
        self.assertEqual(replay(events, opening, closing)["confirmed"]["picked"], 4)
        with self.assertRaisesRegex(RuntimeError, "回执"):
            replay(events[:-2], opening, closing)
        events[-1]["picked"] = 500
        with self.assertRaisesRegex(RuntimeError, "回放不符"):
            replay(events, opening, closing)
