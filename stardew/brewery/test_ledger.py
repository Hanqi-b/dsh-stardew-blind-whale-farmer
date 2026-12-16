import unittest
from pathlib import Path
from tempfile import TemporaryDirectory

if __package__:
    from .ledger import Ledger, read_save
else:
    from ledger import Ledger, read_save


def state(*bag, cash=100, ready=0, day="第1年夏28日"):
    return {"bag": bag, "cash": cash, "ready": ready, "day": day}


class LedgerTests(unittest.TestCase):
    def test_partial_harvest_eating_and_brewing(self):
        start = state(ready=4)
        plain = ("8", "啤酒花", "", 1)
        silver = ("3", "啤酒花", "银星", 1)
        picked = state(plain, silver, ready=2)
        fed = state(plain, ready=2)
        filled = state(ready=2)
        collected = state(("4", "淡啤酒", "", 1), ready=2)
        book = Ledger(start)
        book.apply("harvest_crops", {"max": 4}, start, picked, "失败：收获了：作物 2 株；无法继续")
        book.apply("eat", {"item": "3"}, picked, fed, "成功：吃了 啤酒花，体力 5 → 30")
        book.apply("interact", {"item": "8"}, fed, fed, "失败：走不到")
        book.apply("interact", {"item": "8"}, fed, filled, "成功：把 啤酒花 放进了小桶，正在做淡啤酒")
        book.apply(
            "collect_machines", {"item": "淡啤酒"}, filled, collected, "成功：收了 1 台机器：淡啤酒x1"
        )
        stats = book.summary()
        self.assertEqual(
            [stats[k] for k in ("picked", "eaten_hops", "filled", "collected")], [2, 1, 1, 1]
        )

    def test_wrong_quality_and_unconfirmed_shipments_do_not_post(self):
        gold = ("2", "啤酒花", "金星", 1)
        plain = ("3", "啤酒花", "", 1)
        start = state(gold, plain)
        book = Ledger(start)
        with self.assertRaises(RuntimeError):
            book.apply("interact", {"item": "2"}, start, state(plain), "成功：正在做淡啤酒")
        receipt = "成功：已把 1 个 啤酒花 放进出货箱（预计今晚结算约 40g）"
        for after, message in [
            (state(gold), receipt),
            (state(plain), "失败：超时"),
            (start, "结果未知"),
            (state(plain), receipt.replace("1 个", "2 个")),
            (start, receipt),
        ]:
            with self.subTest(message=message), self.assertRaises(RuntimeError):
                book.apply("ship_items", {"item": "2", "count": 1}, start, after, message)
        self.assertEqual(book.summary()["expected"], 0)

    def test_partial_shipment_reconciles_both_saves_and_game(self):
        start = state(("2", "淡啤酒", "", 2))
        after = state(("2", "淡啤酒", "", 1))
        morning = dict(after, day="第1年秋1日", cash=520)
        book = Ledger(start)
        book.apply(
            "ship_items",
            {"item": "2", "count": 2},
            start,
            after,
            "成功：已把 1 个 淡啤酒 放进出货箱（预计今晚结算约 420g）",
        )
        book.apply("sleep", {}, after, morning, "成功：睡醒了")
        with TemporaryDirectory() as tmp:
            path = Path(tmp) / "save"
            path.write_text(
                "<SaveGame><player><money>100</money><basicShipped><item><key><string>304</string>"
                "</key><value><int>12</int></value></item></basicShipped></player></SaveGame>"
            )
            opening = read_save(path)
        closing = {"cash": 520, "shipped_hops": 12, "shipped_ale": 1}
        book.verify(opening, closing)
        self.assertEqual(book.summary()["received"], 420)
        for key, value in closing.items():
            with self.subTest(key=key), self.assertRaises(RuntimeError):
                book.verify(opening, dict(closing, **{key: value + 1}))

    def test_unexplained_overnight_income_even_if_save_agrees(self):
        book = Ledger(state())
        book.apply("sleep", {}, state(), state(cash=110, day="第1年秋1日"), "成功：睡醒了")
        opening = {"cash": 100, "shipped_ale": 0, "shipped_hops": 0}
        with self.assertRaisesRegex(RuntimeError, "回款"):
            book.verify(opening, dict(opening, cash=110))


if __name__ == "__main__":
    unittest.main()
