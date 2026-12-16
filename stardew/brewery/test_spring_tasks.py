"""The day 14 stop, a failed trip, and the spring/summer save boundary."""

import unittest
from unittest.mock import Mock, patch

from spring import Spring
from spring_memory import History
from spring_plan import replan
from spring_tasks import expand_storage, fill_time, mine_trip, replenish, tend


def at_farm():
    g = Spring.__new__(Spring)
    g.day = 14
    g.history = History()
    g.history.visited_today.update(["BusStop", "Beach", "Town", "Forest"])
    g.unproductive = set()
    g.state = {
        "day": 14,
        "season": "spring",
        "clock": "16:30",
        "t": 990,
        "stamina": 114,
        "cash": 10751,
        "health": 100,
        "loc": "Farm",
        "weather": "晴",
        "skills": "钓鱼9",
        "crops": "生长中：草莓 x200",
        "slots": 20,
        "position": (71, 15),
        "bag": {"0": ("黄水仙", 2, 0), "3": ("镰刀", 1, 0), "13": ("沙拉", 6, 113)},
        "cave_ready": True,
        "menu": "无（可以自由行动）",
    }
    g.record = Mock()
    g.check_after_plan = Mock()
    g.ship = Mock()
    g.travel = lambda loc: g.state.update(loc=loc)
    return g


class ExtraTest(unittest.TestCase):
    @patch("spring_tasks.tool", return_value="成功：Farm (68,17) 已用 36/36 格：木材 x44、宝箱 x11")
    @patch("spring_tasks.install", return_value=False)
    def test_existing_chest_retried_without_spending_more_wood(self, install, tool):
        g = at_farm()
        g.step = Mock(side_effect=lambda *a, **kw: g.state["bag"].update({"4": ("宝箱", 1, 0)}))
        expand_storage(g)
        expand_storage(g)
        g.step.assert_called_once_with("take_items", items="宝箱", count=1)
        self.assertEqual(install.call_count, 2)

    def test_reserved_mushroom_does_not_block_salad(self):
        g = at_farm()
        g.state["bag"]["2"] = ("普通蘑菇", 1, 38)
        actions = []

        def eat(name, item):
            actions.append(item)
            if item == "2":
                return "失败：普通蘑菇 是社区中心要交的"
            g.state["stamina"] += 113
            return "成功"

        g.step = eat
        for _ in range(2):
            g.state["stamina"] = 15
            replenish(g, 65)
            self.assertEqual(g.state["stamina"], 128)
        self.assertEqual(actions, ["2", "13", "13"])

    @patch("spring_tasks.tool", return_value="玻璃纤维棒（等级2）、斧头、十字镐")
    @patch("spring_plan.ask", return_value=({"job": "fish"}, ["test"]))
    def test_1630_rod_in_chest_then_fish(self, ask, tool):
        g = at_farm()
        actions = []

        def act(name, **kw):
            actions.append(name)
            if name == "take_items":
                self.assertEqual(kw["items"], "玻璃纤维棒")
                g.state["bag"]["1"] = ("玻璃纤维棒", 1, 0)
            return "成功"

        g.step = act

        def fish(until):
            self.assertEqual(g.rod(), "玻璃纤维棒")
            self.assertEqual(g.state["loc"], "Mountain")
            g.state["t"] = until

        g.fish = fish
        fill_time(g)
        self.assertEqual(g.state["loc"], "Farm")
        self.assertIn("10751", ask.call_args.args[0])
        self.assertEqual(actions, ["tidy_backpack", "take_items", "prepare_fishing"])
        g.check_after_plan.assert_called_once()

    @patch("spring_tasks.tool", return_value="玻璃纤维棒")
    @patch("spring_tasks.replan", side_effect=[{"job": "fish"}, {"job": "cave"}])
    def test_unavailable_rod_new_choice(self, plan, tool):
        g = at_farm()

        def act(name, **kw):
            if name == "collect_machines":
                g.state["t"] = 1290
            return "失败"

        g.step = act
        fill_time(g)
        self.assertNotIn("fish", plan.call_args.args[0]["options"])
        self.assertEqual(g.state["loc"], "Farm")

    @patch("spring_plan.ask", return_value=({"job": "sleep"}, ["test"]))
    def test_invalid_plan_falls_back_to_an_available_job(self, ask):
        d = replan({"options": ["fish"]})
        self.assertEqual((d["source"], d["job"]), ("local", "fish"))

    def test_mine_returns_on_low_health(self):
        g = at_farm()
        g.state.update(t=710)
        actions = []

        def act(name, **kw):
            actions.append(name)
            if name == "take_items":
                g.state["bag"]["2"] = ("十字镐", 1, 0)
            if name == "explore_mine":
                self.assertTrue(1 <= kw["target_floor"] <= 120)
                self.assertEqual(kw["return_by"], 2030)
                g.state = {**g.state, "loc": "UndergroundMine2", "health": 49}
            if name == "retreat_mine":
                g.state.update(loc="Farm")
            return "成功"

        g.step = act
        mine_trip(g, "十字镐")
        self.assertEqual(actions[-2:], ["explore_mine", "retreat_mine"])

    @patch("spring_tasks.tool", return_value="")
    @patch("spring_tasks.layout")
    def test_harvest_and_irrigate_in_batches(self, layout, tool):
        g = at_farm()
        g.day = 22
        g.state.update(t=360, crops="可收获 200 株", stamina=270, mail=False)
        dry = ready = 200
        layout.side_effect = lambda: {"dry": range(dry)}

        def act(name, **kw):
            nonlocal dry, ready
            if name == "harvest_crops":
                ready -= kw["max"]
                g.state["crops"] = f"可收获 {ready} 株"
                g.state["bag"]["1"] = ("草莓", 200 - ready, 38)
            if name == "water_crops":
                dry -= kw["max"]
                g.state["stamina"] -= kw["max"] * 2
                self.assertGreaterEqual(g.state["stamina"], 10)
            if name == "eat":
                self.assertEqual(kw["item"], "13")
                g.state["stamina"] += 113
            return "成功"

        g.step = act
        with patch("spring_tasks.smelt"), patch("spring_tasks.pickup"), patch("spring_tasks.smith"):
            tend(g)
        self.assertEqual((dry, ready), (0, 0))
        g.ship.assert_called_once()

    @patch("spring.tool", side_effect=["成功", "第1年夏1日 06:00 无（可以自由行动）"])
    @patch("spring.read")
    def test_only_summer_first_counts_as_rollover(self, read, tool):
        g = at_farm()
        g.state.update(day=28, t=1320)
        g.day = 28
        g.guard = Mock()
        g.verify = Mock()
        g.steps = 0
        read.side_effect = [g.state, {**g.state, "day": 1, "season": "summer", "t": 360}]
        g.step("sleep", force=False)
        g.verify.assert_called_once()
        self.assertEqual(g.state["season"], "summer")
