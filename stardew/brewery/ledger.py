"""Reconcile one brewery day from measured inventory, receipts and two morning saves."""

import re
import xml.etree.ElementTree as ET
from collections import Counter
from pathlib import Path

HOPS, ALE = "啤酒花", "淡啤酒"
SHIPPED = {HOPS: "shipped_hops", ALE: "shipped_ale"}
RECEIPT = re.compile(r"成功：已把 (\d+) 个 (啤酒花|淡啤酒) 放进出货箱（预计今晚结算约 (\d+)g）")


def check(condition, message):
    if not condition:
        raise RuntimeError(message)


def read_save(path: Path) -> dict:
    try:
        player = ET.parse(path).find("player")
        check(player is not None, "存档缺少玩家")
        shipped = player.find("basicShipped")
        check(shipped is not None, "存档缺少累计出货")
        counts = {}
        for entry in shipped.findall("item"):
            key = entry.findtext("key/string")
            if key in ("303", "304"):
                check(key not in counts, "累计出货条目重复")
                counts[key] = int(entry.findtext("value/int"))
        data = {
            "cash": int(player.findtext("money")),
            "shipped_hops": counts.get("304", 0),
            "shipped_ale": counts.get("303", 0),
        }
        check(min(data.values()) >= 0, "晨档金额或出货数异常")
        return data
    except (ET.ParseError, OSError, TypeError, ValueError) as exc:
        raise RuntimeError(f"晨档读取失败：{path}") from exc


def inventory(state):
    amounts = Counter()
    slots = set()
    for slot, name, star, count in state["bag"]:
        check(str(slot) not in slots and count > 0, "背包格重复或数量异常")
        slots.add(str(slot))
        amounts[name, star] += count
    return amounts


def record_gain(stats, command, args, before, after, changes, result):
    harvest = command == "harvest_crops"
    name = HOPS if harvest else ALE
    check(all(item == name and n > 0 for (item, _), n in changes.items()), "收获物品或增减方向异常")
    gained = sum(changes.values())
    if harvest:
        check(
            before["ready"] - after["ready"] == gained <= args.get("max", gained),
            "成熟格与啤酒花入袋数不符",
        )
        receipt = re.search(r"收获了(?:：作物)? (\d+) 株", result)
        stats["picked"] += gained
    else:
        check(args.get("item") == ALE, "只可收淡啤酒")
        receipt = re.search(r"收了 (\d+) 台机器", result)
        quantity = re.search(r"淡啤酒x(\d+)", result)
        check(not quantity or int(quantity[1]) == gained, "收酒数量不符")
        stats["collected"] += gained
    check(not receipt or int(receipt[1]) == gained, "收获回执与入袋不符")


def record_use(stats, command, args, before, after, changes, result):
    slot = str(args.get("item"))
    stack = next(((item, q, n) for i, item, q, n in before["bag"] if str(i) == slot), None)
    if command == "eat" and stack is None:
        # observe() omits food other than hops and pale ale.
        check(
            not changes and not result.startswith(("成功：吃了 啤酒花", "成功：吃了 淡啤酒")),
            "进食格不符",
        )
        return
    check(stack is not None and stack[0] in SHIPPED, "指定格缺少花或酒")
    item, q, count = stack
    remaining = sum(
        n for i, name, star, n in after["bag"] if str(i) == slot and (name, star) == (item, q)
    )
    used = count - remaining
    expected = {(item, q): -used} if used else {}
    check(used >= 0 and changes == expected, "指定格消耗与背包变化不符")

    if command == "ship_items":
        receipt = RECEIPT.match(result)
        if not receipt:
            check(used == 0 and result.startswith("失败："), "出货结果未知")
            return
        check(
            0 < used == int(receipt[1]) <= args.get("count", count)
            and receipt[2] == item
            and int(receipt[3]) > 0,
            "出货回执与实扣不符",
        )
        stats[SHIPPED[item]] += used
        stats["expected"] += int(receipt[3])
    elif command == "interact":
        check((item, q) == (HOPS, "") and used <= 1, "每桶只能投入一份普通啤酒花")
        if result.startswith("成功：把 "):
            check(used and "正在做淡啤酒" in result, "投桶回执与库存不符")
        stats["filled"] += used
    else:
        check(used <= 1, "进食数量异常")
        if result.startswith("成功：吃了"):
            check(used and result.startswith(f"成功：吃了 {item}"), "进食回执与库存不符")
        stats["eaten_hops" if item == HOPS else "eaten_ale"] += used


class Ledger:
    def __init__(self, opening: dict):
        self.start = self.cash = opening["cash"]
        self.day = opening["day"]
        self.bag = inventory(opening)
        self.closed = False
        self.stats = {
            "picked": 0,
            "filled": 0,
            "collected": 0,
            "shipped_hops": 0,
            "shipped_ale": 0,
            "eaten_hops": 0,
            "eaten_ale": 0,
            "expected": 0,
            "received": 0,
        }

    def apply(self, command: str, args: dict, before: dict, after: dict, result: str):
        check(not self.closed, "本日已结算")
        check(isinstance(result, str), "动作结果未知")
        check(
            before["cash"] == self.cash and before["day"] == self.day and inventory(before) == self.bag,
            "动作间现金、日期或库存变化",
        )
        closing = after["day"] != self.day
        check(command == "sleep" or not closing, "非睡觉动作跨日")
        check(closing or after["cash"] == self.cash, "结算前现金变化")
        bag = inventory(after)
        delta = bag.copy()
        delta.subtract(self.bag)
        changes = {k: n for k, n in delta.items() if n}
        # Publish a step only after every cross-check has passed.
        stats = self.stats.copy()
        if command in ("harvest_crops", "collect_machines"):
            record_gain(stats, command, args, before, after, changes, result)
        elif command in ("interact", "ship_items", "eat"):
            record_use(stats, command, args, before, after, changes, result)
        else:
            check(command in ("sleep", "water_crops", "travel_to"), f"未知操作：{command}")
            check(not changes, f"{command} 时花或酒数量变化")
            if closing:
                stats["received"] = after["cash"] - self.start

        self.stats, self.bag, self.cash, self.closed = stats, bag, after["cash"], closing

    def summary(self) -> dict:
        return self.stats.copy()

    def verify(self, opening_save: dict, closing_save: dict):
        check(self.closed, "缺少次晨观察")
        check(
            opening_save.get("cash") == self.start and closing_save.get("cash") == self.cash,
            "晨档金额与游戏现金不符",
        )
        for item, key in SHIPPED.items():
            check(
                key in opening_save
                and key in closing_save
                and closing_save[key] - opening_save[key] == self.stats[key],
                f"{item}累计出货增量不符",
            )
        check(self.stats["expected"] == self.stats["received"], "出货预计金额与次晨回款不符")
