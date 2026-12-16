"""Opening and end-of-day work, bounded by the walk home and observed resources."""

import re

from live import require, tool
from shift import layout
from spring_field import sow_berries
from spring_grove import cut_for_acorns, opening_grove
from spring_memory import area_key, clearing_tools

TOOLS = ["斧头", "十字镐", "镰刀", "锄头"]
SNACKS = ("大葱", "绿藻", "白藻", "海草", "鲤鱼", "防风草")
LAST_JOB = 1390  # 23:10. Allow time to get home from the farm and empty the bag.
RESERVE = 10


def work_order(day, minute, energy, food, dry, seeds, cleared, until=LAST_JOB):
    """Pick one small job. Re-evaluate after every receipt, including food."""
    left = until - minute
    if left <= 0:
        return "home", 0
    if seeds and not dry and "plant" not in cleared:
        return "plant", min(seeds, 24, max(1, left // 2))
    if energy < 42 and food and left >= 40 and (dry or "wood" not in cleared or "clear" not in cleared):
        return "eat", 1
    points = max(0, energy - RESERVE)
    if dry and points >= 2 and "water" not in cleared:
        return "water", min(dry, points // 2, 24, max(1, left // 2))
    if day >= 10 and day <= 14 and not dry and "till" not in cleared and points >= 4 and left >= 15:
        return "till", min(16, points // 3, max(1, left // 4))
    if points >= 32 and left >= 45 and "wood" not in cleared:
        return "wood", min(3, points // 32, left // 35)
    if points >= 2 and left >= 12 and "clear" not in cleared:
        return "clear", min(4, max(1, left // 20))
    return "home", 0


def first_day(g):
    require(g.state["cash"] == 500 and g.state["loc"] == "FarmHouse", "不是新档开局")
    gift = re.search(
        r"屋里 \((\d+),(\d+)\) 有一个未打开的礼物盒", tool("get_state", full=True, section="基本状态")
    )
    require(gift, "缺少防风草包裹")
    g.step("interact", x=int(gift[1]), y=int(gift[2]))
    g.resolve()
    require(g.count("防风草种子") == 15, "种子数量不符")
    g.travel("Farm")
    g.step("till_area", x1=58, y1=18, x2=62, y2=20, force=True)
    g.step("plant_seeds", seed="防风草种子")
    if g.count("防风草种子"):
        g.step("till_area", count=g.count("防风草种子"))
        g.step("plant_seeds", seed="防风草种子")
    g.step("water_crops")
    require(not g.count("防风草种子") and len(layout()["wet"]) == 15, "首批作物未浇透")
    cut_for_acorns(g, 3, 550, 65)
    for size in (5, 2, 2):
        if g.count("木材") >= 50:
            break
        g.step("fell_trees", x1=46, y1=12, x2=72, y2=30, max=size)
    require(g.count("木材") >= 50, "农场箱缺木材")
    g.step("craft", recipe="Chest")
    r = g.step("place_item", item="宝箱", x=68, y=17)
    require(r.startswith("成功") and not g.count("宝箱"), "农场箱未落地")
    opening_grove(g)
    g.step("tidy_backpack", purpose="fish")
    first = g.adopt()["destination"]
    route = ["Beach", "Forest"] if first == "Beach" else ["Forest", "Beach"]
    for loc in route:
        g.travel(loc)
        g.step("forage")
        if loc == "Forest" and "可收获 " in g.state["crops"]:
            g.step("harvest_crops", max=30)
    if g.state["t"] < 930 and g.state["slots"] >= 2:
        g.travel("Town")
        g.step("forage", max=5)
    if g.state["t"] < 1020 and g.state["slots"] >= 1:
        g.travel("BusStop")
        g.step("forage", max=4)
    g.travel("Farm")
    g.ship()


def try_area(g, command, **args):
    key = area_key(command, args)
    last = g.history.empty.get(key)
    if last is not None and g.day - last <= 2:
        g.record(skip=key, reason="近期已清空", last=last)
        return
    last = g.history.missing_tools.get((key, clearing_tools(g.state)))
    if last is not None and g.day - last <= 2:
        g.record(skip=key, reason="同样的工具无法清理", last=last)
        return
    g.step(command, **args)


def daytime(g):
    """Return to work after short or failed trips. Retire each unproductive option."""
    if g.state["t"] >= 1080:
        return
    require(g.state["loc"] == "Farm", "白天调度须从农场开始")
    g.record(daytime_review=g.state)
    starting_energy = g.state["stamina"]
    attempted = set()
    while g.state["t"] < 1080:
        s = g.state
        if 13 <= g.day < 28 and "crops" not in attempted and (g.count("草莓种子") or layout()["dry"]):
            attempted.add("crops")
            farm_jobs(g, until=1080)
            continue
        if g.day >= 2 and s["t"] < 870 and g.rod() and "fish" not in attempted:
            attempted.add("fish")
            dest = next((n for n in ("Beach", "Mountain") if n not in g.unproductive), None)
            if dest and s["stamina"] >= 22:
                g.record(reassign="fish", destination=dest)
                g.step("tidy_backpack", purpose="fish", keep="沙拉,草莓种子")
                if dest == "Mountain":
                    g.travel("Town")
                g.travel(dest)
                g.fish(1100)
                if g.state["loc"] == "Mountain":
                    g.travel("Town")
                g.travel("Farm")
                g.ship()
                continue
        if "farm" not in attempted and s["stamina"] >= 12:
            attempted.add("farm")
            farm_jobs(g, until=1140)
            continue
        if "scythe" not in attempted:
            attempted.add("scythe")
            light_work(g, until=1140)
            continue
        if "forage" not in attempted:
            attempted.add("forage")
            for loc in ("BusStop", "Town", "Beach", "Forest"):
                if g.state["t"] >= 1080:
                    break
                if loc in g.history.visited_today:
                    continue
                if g.state["slots"] < 2:
                    break
                g.travel(loc)
                g.step("forage", max=4)
            g.travel("Farm")
            g.ship()
            continue
        # Re-evaluate the chest and feasible alternatives before ending the day.
        if g.day < 14 or starting_energy < 22 <= g.state["stamina"]:
            from spring_tasks import fill_time

            fill_time(g, attempted)
        break
    require(g.state["t"] >= 1080, "所有可行工作已试完，仍未到收工时间")


def light_work(g, until=LAST_JOB):
    """A scythe needs no stamina. Sweep future strawberry rows in short strips."""
    if g.state["t"] >= until - 50:
        return
    g.step("tidy_backpack", purpose="fish", keep="镰刀,草莓种子,沙拉")
    g.take(["镰刀"])
    if not g.count("镰刀"):
        return
    strips = [(x, y) for y in range(18, 34, 4) for x in (62, 54, 46)]
    offset = ((g.day - 1) * 3) % len(strips)
    for x, y in strips[offset:] + strips[:offset]:
        if g.state["t"] >= until - 30 or g.state["slots"] == 0:
            break
        try_area(g, "clear_area", x1=x, y1=y, x2=x + 7, y2=y + 3, include_trees=False)


def farm_jobs(g, until):
    require(g.state["loc"] == "Farm", "须先回农场")
    blocked = set()
    tools = False
    checked = False
    food_failed = False
    jobs = 0
    while g.state["t"] < until and jobs < 55:
        jobs += 1
        s = g.state
        food = not food_failed and any(
            e > 0 and (n in SNACKS or (g.day >= 13 and n == "沙拉")) for n, _, e in s["bag"].values()
        )
        if not food and not checked and s["stamina"] < 42 and s["t"] < until - 40:
            checked = True
            contents = tool("list_chests")
            available = next((n for n in SNACKS if n in contents), None)
            if available and s["slots"]:
                g.take([available])
                continue
        dry = len(layout()["dry"]) if 13 <= g.day < 28 else 0
        seeds = g.count("草莓种子")
        job, n = work_order(g.day, s["t"], s["stamina"], food, dry, seeds, blocked, until)
        if job == "home":
            break
        if job == "eat":
            if not g.eat(cheap_only=True):
                food_failed = True
            continue
        if not tools or s["slots"] == 0:
            keep = [k for k in (*SNACKS, g.rod()) if k and g.count(k)]
            g.step("tidy_backpack", purpose="farm", keep=",".join(keep))
            needed = TOOLS + (["喷壶"] if 13 <= g.day < 28 else [])
            g.take(needed)
            tools = True
            if not g.state["slots"]:
                break
            continue
        if job == "water":
            g.step("water_crops", max=n)
            if len(layout()["dry"]) >= dry:
                blocked.add(job)
        elif job == "plant":
            sow_berries(g, n)
            if g.count("草莓种子") == seeds:
                blocked.add(job)
        elif job == "till":
            if g.day >= 13 and not seeds:
                blocked.add(job)
                continue
            r = g.step("till_area", count=min(n, seeds or n), force=True)
            if g.state["stamina"] >= s["stamina"] or "开垦了 0 格" in r:
                blocked.add(job)
            else:
                blocked.discard("plant")
        elif job == "wood":
            try_area(g, "fell_trees", x1=41, y1=12, x2=73, y2=36, max=n)
            if g.state["stamina"] >= s["stamina"]:
                blocked.add(job)
        elif job == "clear":
            # Small sections around the spring plot, avoiding future tree taps.
            x, y = ((63, 20), (58, 22), (65, 25), (55, 18), (51, 22), (60, 26))[
                min(len([k for k in blocked if k.startswith("patch")]), 5)
            ]
            try_area(g, "clear_area", x1=x, y1=y, x2=x + n, y2=y + 1, include_trees=False)
            blocked.add(f"patch{x}")
            if "patch60" in blocked:
                blocked.add(job)
    require(jobs < 55 or g.state["t"] >= until, "农务没有进展")
    return sorted(blocked), jobs


def finish(g):
    require(g.state["t"] >= 1080, "白天不能进入收工流程")
    g.record(evening_start=g.state)
    blocked, jobs = farm_jobs(g, until=LAST_JOB)
    light_work(g)
    if g.state["t"] < 1410 and g.day < 13:
        g.step("tidy_backpack", purpose="fish")
    require(g.state["t"] < 1500, "返家过晚")
    g.record(evening_end=g.state, unavailable=sorted(blocked), jobs=jobs)
