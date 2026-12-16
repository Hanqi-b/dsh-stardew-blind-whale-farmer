import unittest
from unittest.mock import patch

from spring_industry import HOPS_FUND, PRICES, install, machine_sites, metal_order, select_upgrade, shop
from test_spring_tasks import at_farm


class SmithTest(unittest.TestCase):
    def test_hops_and_committed_fee_are_never_spent(self):
        for cash in [20433, 24000, 25999, 26000, 26074, 26075, 30000, 50000, 190000]:
            order = metal_order(cash, {}, 3, 0, 0, 1, 2000)
            self.assertLessEqual(
                sum(n * PRICES[k] for k, n in order.items()), max(0, cash - HOPS_FUND - 2000)
            )
            if cash < 26075:
                self.assertFalse(order)
        self.assertEqual(metal_order(30000, {}, 3, 0, 0, 1, 2000), {"铜矿石": 53})

    def test_bulk_buy_respects_existing_bars_and_equipment(self):
        order = metal_order(
            100000, {"铜锭": 5, "铜矿石": 4, "铁锭": 4, "铁矿石": 6, "煤炭": 140}, 2, 20, 2, 3
        )
        self.assertEqual(order, {"铜矿石": 131, "铁矿石": 24})
        self.assertFalse(metal_order(120000, {}, 0, 24, 12, 4))

    def test_forecast_and_collection_window(self):
        levels = {"watering_can": 0, "pickaxe": 1, "axe": 1}

        def choose(day=20, forecast="下雨", dry=0, pending=False):
            return select_upgrade(day, forecast, dry, levels, 26000, 5, 0, pending)

        self.assertEqual(choose(), "watering_can")
        self.assertIsNone(choose(forecast="晴"))
        self.assertIsNone(choose(dry=1))
        self.assertIsNone(choose(pending=True))
        self.assertIsNone(choose(22))
        self.assertIsNone(choose(24))
        self.assertIsNone(choose(day=26, forecast="晴"))
        self.assertEqual(choose(day=26, forecast="雷雨"), "watering_can")
        self.assertEqual(choose(day=27, forecast="晴"), "watering_can")
        self.assertIsNone(choose(day=27, dry=1))
        self.assertIsNone(choose(day=28))
        levels.update(axe=0, pickaxe=0)
        self.assertIsNone(select_upgrade(26, "晴", 0, levels, 60000, 10, 10, False))
        self.assertEqual(select_upgrade(27, "晴", 0, levels, 60000, 10, 10, False), "watering_can")
        levels.update(watering_can=1)
        self.assertEqual(select_upgrade(27, "晴", 0, levels, 29000, 10, 5, False), "watering_can")
        self.assertIsNone(select_upgrade(27, "晴", 0, levels, 28999, 10, 5, False))

    def test_handoff_after_193_watered_with_another_tool_ready(self):
        self.check_handoff(23, "雷雨")
        self.check_handoff(27, "晴")

    def check_handoff(self, day, weather):
        from spring_tasks import harvest_and_water

        g = at_farm()
        g.day = day
        g.state.update(day=day, t=360, cash=32000, stamina=270, crops="生长中：草莓 x193")
        g.state["bag"].update({"2": ("喷壶", 1, 0), "4": ("铜锭", 5, 0)})
        farm = {
            "dry": list(range(193)),
            "oak": [],
            "equipment": {"watering_can": 0, "pickaxe": 1, "axe": None},
        }
        handoffs = []

        def observe(name, **kw):
            if name == "list_chests":
                return "成功：Farm (68,17) 普通箱子 已用 0/36 格：空"
            if name == "get_state":
                pending = "铜斧头 已经升级好了" if not handoffs else "铜喷壶 正在铁匠铺升级"
                return f"明天天气：{weather}\n{pending}"
            return ""

        def act(name, **kw):
            if name == "water_crops":
                del farm["dry"][: kw["max"]]
                g.state["stamina"] -= kw["max"] * 2
                g.state["t"] += 50
            if name == "eat":
                g.state["stamina"] += 113
            if name == "upgrade_tool":
                self.assertFalse(farm["dry"])
                self.assertEqual(g.state["loc"], "Blacksmith")
                handoffs.append(kw.get("tool"))
                if not kw:
                    return "成功：已取回 铜斧头"
                g.state["cash"] -= 2000
            return "成功"

        g.step = act
        with (
            patch("spring_tasks.layout", return_value=farm),
            patch("spring_industry.layout", return_value=farm),
            patch("spring_tasks.tool", side_effect=observe),
            patch("spring_industry.tool", side_effect=observe),
            patch("spring_tasks.smelt"),
            patch("spring_industry.shop"),
        ):
            harvest_and_water(g)
        self.assertEqual(handoffs, [None, "watering_can"])
        self.assertEqual(g.state["cash"], 30000)

    def test_last_day_harvest_without_can(self):
        from spring_tasks import harvest_and_water

        g = at_farm()
        g.day = 28
        g.state["crops"] = "可收获 4 株"
        actions = []

        def act(name, **kw):
            actions.append(name)
            g.state["crops"] = "需要浇水 193 株"
            g.state["bag"]["8"] = ("草莓", 4, 50)
            return "成功"

        g.step = act
        with patch("spring_tasks.smith"), patch("spring_tasks.smelt"):
            harvest_and_water(g)
        self.assertEqual(actions, ["harvest_crops"])
        g.ship.assert_called_once()

    def test_summer_pickup_only_at_boundary(self):
        g = at_farm()
        g.day = 1
        g.state.update(season="summer", day=1, t=360, loc="FarmHouse")
        with (
            patch("spring.tool", return_value="铜喷壶 已经升级好了"),
            patch("spring.pickup") as pickup,
            patch("spring.layout", return_value={"equipment": {"watering_can": 1}}),
        ):
            g.summer_pickup()
            pickup.assert_called_once_with(g)
            self.assertFalse(g.collecting_can)
            g.state["t"] = 700
            with self.assertRaises(RuntimeError):
                g.summer_pickup()

    def test_price_change_cannot_touch_seeds(self):
        game = at_farm()
        game.state["cash"] = 26075
        calls = []

        def act(name, **args):
            if name == "open_shop":
                return "成功：\n0: 铜矿石 75g\n1: 铁矿石 250g"
            if name == "buy":
                calls.append(args)
                game.state["cash"] -= 75
                game.state["bag"]["9"] = ("铜矿石", 1, 0)
                return "成功"

        game.step = act
        shop(game, {"铜矿石": 10, "铁矿石": 5}, 26000)
        self.assertEqual(calls, [{"item": "铜矿石", "count": 1}])

    @patch(
        "spring_industry.tool",
        return_value="喷壶 已经升级好了，去铁匠铺（Blacksmith）用 upgrade_tool 领取",
    )
    def test_collect_before_watering(self, tool):
        from spring_industry import pickup

        g = at_farm()
        g.state["t"] = 360
        actions = []

        def act(name, **args):
            actions.append((name, g.state["loc"]))
            if name == "wait":
                g.state["t"] = 540
            return "成功：已取回 铜喷壶"

        g.step = act
        pickup(g)
        self.assertEqual(actions, [("wait", "Farm"), ("upgrade_tool", "Blacksmith")])
        self.assertEqual(g.state["loc"], "Farm")


class MachineSiteTest(unittest.TestCase):
    def test_field_box_and_future_trellis_dead_end_are_excluded(self):
        farm = {
            "player": [0, 1], "entry": [1, 1], "oak": [], "reserved": [[1, 2]],
            "walkable": ["111110111", "111111111", "111110111", "111111111", "111110111"],
            "soil": [".........", "..s.s....", ".........", "..d.s....", "........."],
        }
        # Two passages connect the halves now. Trellising one leaves the other
        # as the only access to the right-hand plot.
        plan = {"protected_tiles": [[5, 1]], "aisles": [[4, 0]], "scarecrows_to_place": [[3, 0]]}
        sites = dict(machine_sites(farm, plan))
        self.assertIn((7, 2), sites)
        self.assertFalse({(3, 2), (1, 2), (5, 1), (5, 3), (4, 0), (3, 0)} & sites.keys())
        self.assertTrue(all(stand != (5, 1) for stand in sites.values()))

    @patch("spring_industry.tool")
    @patch("spring_industry.layout")
    def test_reuse_carried_keg_only_on_mod_confirmed_site(self, layout, tool):
        g = at_farm()
        g.state["bag"]["4"] = ("小桶", 1, 0)
        farm = {
            "player": [0, 2], "entry": [1, 2], "oak": [], "reserved": [],
            "walkable": ["11111"] * 5, "soil": ["....."] * 5,
        }
        layout.return_value = farm
        # A coordinate in a storage group header is not a permitted position.
        tool.return_value = "成功：Farm (0,1)-(1,1)，空 5/36 格。可扩 上 0 格；下 0 格；左 0 格；右 1 格（(2,2)）"
        actions = []

        def place(name, **args):
            actions.append((name, args))
            del g.state["bag"]["4"]
            farm["walkable"][2] = "11011"
            return "成功：已在 (2,2) 放置/种下 小桶"

        g.step = place
        self.assertTrue(install(g, "小桶", {}))
        self.assertEqual(actions, [("place_item", {"item": "小桶", "x": 2, "y": 2})])
        self.assertFalse(install(g, "小桶", {}))


class TapperTest(unittest.TestCase):
    @patch("spring_tasks.timber_sites", return_value={(1, 0), (3, 0), (4, 0)})
    @patch(
        "spring_tasks.layout",
        return_value={
            "walkable": ["10100", "11111"],
            "player": [0, 0],
            "oak": [{"x": 1, "y": 0}],
        },
    )
    @patch("spring_tasks.tool")
    def test_book_then_scattered_oak_until_skill_level(self, tool, layout, sites):
        from spring_tasks import train_for_tappers

        tool.side_effect = lambda name, **kw: (
            "失败：没有已解锁的精确配方" if name == "craft_plan" else "箱：樵夫周刊"
        )
        g = at_farm()
        g.day = 22
        g.save = None
        g.state.update(skills="采集3 钓鱼10", cave_ready=False)
        g.state["bag"]["4"] = ("斧头", 1, 0)
        calls = []

        def act(name, **kw):
            calls.append(name)
            if name == "take_items":
                g.state["bag"]["7"] = (kw["items"], 1, 0)
            if name == "use_item":
                self.assertEqual(kw["item"], "樵夫周刊")
                del g.state["bag"]["7"]
            if name == "fell_trees":
                self.assertEqual(kw["x1"], 1)
                self.assertEqual(kw["x2"], 1)
                g.state.update(skills="采集4 钓鱼10")
            return "成功"

        g.step = act
        train_for_tappers(g)
        self.assertEqual(calls, ["take_items", "use_item", "tidy_backpack", "fell_trees"])

    @patch("spring_industry.layout")
    @patch("spring_industry.tool", return_value="成功：制作 树液采集器 1 次可得 1 个。")
    def test_first_tapper_with_two_bars_and_reuse_on_failure(self, tool, layout):
        from spring_industry import hang_tapper

        g = at_farm()
        tree = {"x": 12, "y": 16, "stage": 5, "tapped": False, "stump": False}
        layout.return_value = {
            "oak": [dict(tree, x=10), tree],
            "walkable": ["1" * 16] * 20,
            "player": [9, 16],
        }
        g.state["bag"].update({"5": ("铜锭", 2, 0), "6": ("木材", 40, 0)})
        attempts = []

        def act(name, **kw):
            attempts.append(name)
            if name == "craft":
                del g.state["bag"]["5"], g.state["bag"]["6"]
                g.state["bag"]["7"] = ("树液采集器", 1, 0)
            if name == "place_item":
                self.assertEqual((kw["x"], kw["y"]), (12, 16))
                if attempts.count(name) == 1:
                    return "失败"
                tree["tapped"] = True
                del g.state["bag"]["7"]
            return "成功"

        g.step = act
        self.assertFalse(hang_tapper(g, {"铜锭": 2, "木材": 40, "树液采集器": 0}))
        self.assertTrue(hang_tapper(g, {"铜锭": 0, "木材": 0, "树液采集器": 1}))
        self.assertEqual(attempts, ["craft", "place_item", "place_item"])


class GroveTest(unittest.TestCase):
    @patch("spring_grove.layout")
    @patch(
        "spring_grove.tool",
        return_value="成功：指定保留树 2 棵：(43,27)：酿酒留树脂；(42,26)：用户标记。",
    )
    def test_release_only_brewery_marks_and_fill_grid_without_duplicates(self, tool, layout):
        from spring_grove import set_tree_policy, sow

        g = at_farm()
        g.steps = 0
        g.state["bag"]["7"] = ("橡子", 3, 0)
        farm = {
            "oak": [{"x": 12, "y": 16, "stump": False, "protected": False}],
            "player": [13, 16],
            "soil": ["b" * 25] * 25,
            "walkable": ["1" * 25] * 25,
        }
        layout.return_value = farm
        removed = []
        marked = []

        def act(name, x, y, **kw):
            if name == "protect_tree":
                (removed if kw["action"] == "remove" else marked).append((x, y))
            elif name == "place_item":
                farm["oak"].append({"x": x, "y": y, "stump": False, "protected": False})
                g.state["bag"]["7"] = ("橡子", g.count("橡子") - 1, 0)
            return "成功"

        g.step = act
        set_tree_policy(g)
        sow(g)
        self.assertEqual(removed, [(43, 27)])
        self.assertEqual(len(set(marked)), 4)
        self.assertTrue(
            all(12 <= x <= 22 and 16 <= y <= 22 and x % 2 == 0 and y % 2 == 0 for x, y in marked)
        )
