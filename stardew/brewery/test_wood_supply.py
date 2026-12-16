import unittest
from unittest.mock import Mock

from test_spring_tasks import at_farm
from wood_supply import buy_wood, wood_needed


def summer_shop(*, price=10, stock="", arrived=720):
    g = at_farm()
    g.day = 1
    g.state.update(day=1, season="summer", t=640, cash=56452, slots=3, bag={})
    g.travel = Mock(side_effect=lambda loc: g.state.update(loc=loc, t=arrived))
    purchases = []

    def act(name, **kw):
        if name == "open_shop":
            return f"成功：已打开商店：\n  0: 木材 {price}g{stock}\n  1: 石头 20g\n"
        if name == "buy":
            qty = kw["count"]
            purchases.append(qty)
            g.state["cash"] -= qty * price
            carried = g.count("木材") + qty
            slots = g.state["slots"] + len(g.state["bag"])
            g.state["bag"] = {
                str(i): ("木材", min(carried - offset, 999), 0)
                for i, offset in enumerate(range(0, carried, 999))
            }
            g.state["slots"] = slots - len(g.state["bag"])
        return "成功"

    g.step = Mock(side_effect=act)
    return g, purchases


class WoodTest(unittest.TestCase):
    def test_opening_stock_and_second_visit(self):
        stock = {"小桶": 1, "木材": 44}
        need = wood_needed(stock, tapped=9, new_crows=1)
        self.assertEqual(need, 1296)
        g, orders = summer_shop()
        self.assertEqual(buy_wood(g, need, keep_slots=1), need)
        self.assertEqual(orders, [999, 297])
        self.assertEqual(g.state["cash"], 43492)
        stock["木材"] += g.count("木材")
        self.assertEqual(wood_needed(stock, tapped=9, new_crows=1), 0)
        self.assertEqual(wood_needed({"稻草人": 1, "树液采集器": 3}, installed_kegs=23,
                                     tapped=21, new_crows=1), 30)

    def test_partial_stack_and_spending_limit(self):
        g, orders = summer_shop()
        g.state.update(slots=1, bag={"1": ("木材", 987, 0)})
        self.assertEqual(buy_wood(g, 500, keep_slots=1), 12)
        self.assertEqual(orders, [12])
        g.state["cash"] = 28039
        self.assertEqual(buy_wood(g, 500, reserve=28000), 3)
        self.assertEqual(g.state["cash"], 28009)
        g, _ = summer_shop(stock=" 库存42")
        self.assertEqual(buy_wood(g, 900), 42)

    def test_reject_price_change_tuesday_and_late_arrival(self):
        g, orders = summer_shop(price=50)
        self.assertEqual(buy_wood(g, 500), 0)
        self.assertFalse(orders)
        g.step.assert_called_with("close_menu")
        g, _ = summer_shop(arrived=1020)
        self.assertEqual(buy_wood(g, 500), 0)
        g.step.assert_not_called()
        g, _ = summer_shop()
        g.state["day"] = 2
        self.assertEqual(buy_wood(g, 500), 0)
        g.travel.assert_not_called()
