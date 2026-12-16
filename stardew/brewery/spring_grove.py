"""West orchard on the standard farm. Keep a one-tile aisle around each oak."""

import re

from live import require, tool
from shift import layout, route

SITES = frozenset((x, y) for y in range(16, 23, 2) for x in range(12, 23, 2))
PLOT = frozenset((x, y) for x in range(11, 24) for y in range(15, 24))


def reserve_grove(farm):
    for key, points in (("reserved", PLOT), ("planned_blocked", SITES)):
        farm[key] = [list(p) for p in sorted(set(map(tuple, farm.get(key, []))) | points)]


def grove_trees(farm):
    return {(t["x"], t["y"]): t for t in farm["oak"] if (t["x"], t["y"]) in SITES and not t["stump"]}


def protect(g, x, y):
    result = g.step("protect_tree", action="add", x=x, y=y, reason="西侧橡树林")
    require(result.startswith("成功"), "橡树林树位保护失败")


def set_tree_policy(g):
    # Retire only marks created by the previous brewery policy.
    old = tool("protect_tree", action="list")
    require(old.startswith("成功"), "未能核对保留树")
    for a, b in re.findall(r"\((\d+),(\d+)\)：酿酒留树脂(?=[；。\n]|$)", old):
        x, y = int(a), int(b)
        if (x, y) not in SITES:
            result = g.step("protect_tree", action="remove", x=x, y=y)
            require(result.startswith("成功"), "未能撤销散树标记")
    for (x, y), tree in grove_trees(layout()).items():
        if not tree["protected"]:
            protect(g, x, y)


def sow(g, until=1370):
    attempted = set()
    while g.count("橡子") and g.state["t"] < until and g.steps < 160:
        f = layout()
        choices = {p for p in SITES - grove_trees(f).keys() - attempted if f["soil"][p[1]][p[0]] == "b"}
        site = route(f["walkable"], f["player"], choices)
        if not site:
            break
        attempted.add(site)
        x, y = site
        before = g.count("橡子")
        result = g.step("place_item", item="橡子", x=x, y=y)
        if not result.startswith("成功"):
            require(g.count("橡子") == before, "橡子消耗未确认")
            if len(attempted) >= 4 and not (attempted & grove_trees(layout()).keys()):
                break
            continue
        require(g.count("橡子") == before - 1 and site in grove_trees(layout()), "橡子落地未确认")
        protect(g, x, y)


def report(g):
    trees = grove_trees(layout())
    g.record(
        grove=g.day,
        planted=len(trees),
        mature=sum(t["stage"] >= 5 for t in trees.values()),
        tapped=sum(t["tapped"] for t in trees.values()),
        missing=sorted(SITES - trees.keys()),
    )


def acorn_source(farm):
    sources = {
        (t["x"], t["y"])
        for t in farm["oak"]
        if not t["protected"] and not t["stump"] and t["stage"] >= 5
    } - SITES
    return route(farm["walkable"], farm["player"], sources)


def cut_for_acorns(g, limit, until, reserve):
    for _ in range(limit):
        if g.state["t"] >= until or g.state["stamina"] < reserve + 32 or g.state["slots"] < 3:
            break
        farm = layout()
        if g.count("橡子") >= len(SITES) - len(grove_trees(farm)):
            break
        site = acorn_source(farm)
        if not site:
            break
        x, y = site
        if "砍净普通树 1/1" not in g.step("fell_trees", x1=x, y1=y, x2=x, y2=y, max=1):
            break


def opening_grove(g):
    # Work from the first chest onward, before setting off to fish.
    set_tree_policy(g)
    if len(grove_trees(layout())) == len(SITES):
        return
    g.step("tidy_backpack", purpose="farm,fish", keep="橡子")
    chest = tool("list_chests")
    g.take([k for k in ("橡子", "斧头", "镰刀", "十字镐") if k in chest])
    first = g.day == 1
    stop = 900 if first else 490
    if g.count("斧头"):
        cut_for_acorns(g, 1 if first or g.day >= 9 else 2, stop - 50, 23 if first else 165)
    sow(g, until=stop)
    # Clear narrow strips so we don't spend the entire fishing day in the orchard.
    if (
        g.state["t"] < stop - 25
        and g.state["stamina"] >= (18 if first else 165)
        and g.state["slots"] >= 2
    ):
        row = (17, 19, 21, 15, 23)[(g.day - 1) % 5]
        g.step("clear_area", x1=11, y1=row, x2=23, y2=row, include_trees=False)
        sow(g, until=stop)
    report(g)
