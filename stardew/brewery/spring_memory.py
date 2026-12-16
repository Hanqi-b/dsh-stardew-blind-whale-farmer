"""Reconstruct per-farm evidence from completed action pairs in the run journal."""

import json
import re
from collections import Counter
from dataclasses import dataclass, field

NO_BANK = "找不到能钓鱼的岸边"


def coords(text, pattern):
    m = re.search(pattern, text)
    return tuple(map(int, m.groups())) if m else None


def area_key(command, args):
    return (command, *(args[k] for k in ("x1", "y1", "x2", "y2")), args.get("include_trees", True))


def clearing_tools(state):
    return tuple(sorted(n for n, _, _ in state["bag"].values() if n.endswith(("斧头", "镐", "镰刀"))))


@dataclass
class History:
    # Water and banks are fixed on these maps. Farm debris may respawn.
    bad: set = field(default_factory=set)
    banks: dict = field(default_factory=dict)
    empty: dict = field(default_factory=dict)
    missing_tools: dict = field(default_factory=dict)
    failed: Counter = field(default_factory=Counter)
    catches: Counter = field(default_factory=Counter)
    last_sleep: dict = field(default_factory=dict)
    last_position: tuple | None = None
    visited_today: set = field(default_factory=set)

    def update(self, command, args, before, after, result):
        day, loc = before["day"], before["loc"]
        if command == "forage":
            self.visited_today.add(loc)
        position = before.get("position")
        point = (loc, *position) if position is not None else self.last_position
        self.last_position = None
        if command == "travel_to":
            # Older journals had no player position field.
            pos = coords(result, r"位置 \((\d+),(\d+)\)")
            if pos and "再走到" not in result and result.startswith("成功"):
                self.last_position = (after["loc"], *pos)
        if command == "fish":
            actual = coords(result, r"在 \w+ \((\d+),(\d+)\) 朝")
            caught = re.search(r"钓到 (\d+) 次", result)
            if NO_BANK in result:
                self.failed[day, "无岸边"] += 1
                if point and point[0] == loc:
                    self.bad.add(point)
            elif caught and int(caught[1]):
                self.catches[day] += int(caught[1])
                if actual:
                    self.banks[loc] = actual
                    self.bad.discard((loc, *actual))
            elif result.startswith("失败"):
                self.failed[day, "钓鱼失败"] += 1
        if command in ("clear_area", "fell_trees") and all(k in args for k in ("x1", "y1", "x2", "y2")):
            key = area_key(command, args)
            if "没有可以清理" in result and "缺少" in result:
                self.missing_tools[key, clearing_tools(before)] = day
                self.failed[day, "缺工具"] += 1
            elif "没有可砍的普通树" in result or "没有可以清理" in result:
                self.empty[key] = day
                self.failed[day, "空区域"] += 1
            elif re.search(r"(?:实际清理|砍净普通树) [1-9]", result):
                self.empty.pop(key, None)
        if command == "sleep" and after["day"] == day + 1:
            self.visited_today.clear()
            self.last_sleep = {"day": day, "clock": before["clock"], "stamina": before["stamina"]}

    @classmethod
    def load(cls, path, day):
        memory = cls()
        pending = None
        with path.open() as log:
            for line in log:
                row = json.loads(line)
                if "command" in row:
                    pending = row
                elif "result" in row and "after" in row and pending:
                    before = pending["before"]
                    if before["day"] <= day:
                        memory.update(
                            pending["command"], pending["args"], before, row["after"], row["result"]
                        )
                    pending = None
                elif "handoff" in row:
                    pending = None
        return memory

    def facts(self, day):
        return {
            "last_sleep": self.last_sleep,
            "yesterday_catches": self.catches[day - 1],
            "recent_failures": [[d, k, n] for (d, k), n in self.failed.items() if day - 3 <= d <= day],
            "avoid": sorted(self.bad),
            "successful_banks": self.banks.copy(),
        }
