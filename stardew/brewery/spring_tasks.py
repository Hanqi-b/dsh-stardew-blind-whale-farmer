"""Spring farm care and replanning from actual inventory between trips."""

import re
from xml.etree import ElementTree as ET

from live import require, tool
from shift import layout, route
from spring_grove import SITES, acorn_source, grove_trees, report, set_tree_policy, sow
from spring_industry import (
    HOPS_FUND,
    can_window,
    fetch,
    forecast_from,
    install,
    pickup,
    smelt,
    smith,
)
from spring_plan import replan
from spring_work import try_area

RODS = ("铱金鱼竿", "玻璃纤维棒", "竹鱼竿", "训练用鱼竿")
FOOD = ("普通蘑菇", "大葱", "绿藻", "海草", "白藻", "沙拉")
KEEP = ",".join((*FOOD, "草莓种子"))
FISH_END = 1290  # 21:30, including a margin for the last batch and shipping.
MINE_END = 1230  # 20:30


class RouteBlocked(RuntimeError):
    """A completed travel receipt reported that the destination is inaccessible."""


def available(g, chest, names):
    return next((name for name in names if g.count(name) or name in chest), None)


def replenish(g, minimum, *, salad=True):
    # A bundle reservation can forbid the last mushroom, but allow extras later.
    if not hasattr(g, "rejected_food"):
        g.rejected_food = set()
    while g.state["stamina"] < minimum:
        slot = next(
            (
                i
                for name in FOOD
                if salad or name != "沙拉"
                for i, (item, _, energy) in g.state["bag"].items()
                if item == name and energy > 0 and (item, g.count(item)) not in g.rejected_food
            ),
            None,
        )
        if slot is None:
            return
        before = g.state["stamina"]
        name = g.state["bag"][slot][0]
        count = g.count(name)
        result = g.step("eat", item=slot)
        if g.state["stamina"] <= before:
            if not result.startswith("失败") or count != g.count(name):
                return
            g.rejected_food.add((name, count))
            g.record(skipped_food=name, count=count, reason=result.splitlines()[0][:90])


def options(g, chest, excluded, cave):
    s = g.state
    energy = s["stamina"]
    meal = available(g, chest, FOOD)
    choices = []
    if cave and (energy < 60 and not meal or s["t"] >= 1170):
        choices.append("cave")
    if energy >= 22 or meal:
        if (
            g.day >= 5
            and s["t"] <= 930
            and s["health"] >= 70
            and meal
            and (available(g, chest, ("十字镐",)) or any("十字镐" in n for n, _, _ in s["bag"].values()))
        ):
            choices.append("mine")
        if (
            g.day >= 2
            and s["t"] <= 1180
            and (g.rod() or available(g, chest, RODS))
            and {"Beach", "Mountain", "Town"} - g.unproductive
        ):
            choices.append("fish")
        if s["t"] <= 1280 and available(g, chest, ("斧头",)):
            choices.append("wood")
    if cave and "cave" not in choices:
        choices.append("cave")
    if s["t"] < 1120 and any(loc not in g.history.visited_today for loc in forage_route(g.day)):
        choices.append("forage")
    return [job for job in choices if job not in excluded]


def forage_route(day):
    return ("BusStop", "Town", "Beach", "Mountain") + (() if day == 24 else ("Forest",))


def has_tool(g, name):
    return any(n.endswith(name) for n, _, _ in g.state["bag"].values())


def take_tool(g, chest, name):
    if not has_tool(g, name):
        m = re.search(r"(?:^|：|、)([^、：\s（]*" + name + r")", chest)
        g.take([m[1] if m else name])


def get_food(g, chest):
    if not available(g, "", FOOD):
        name = available(g, chest, FOOD)
        if name:
            g.take([name])


def fish_trip(g, chest):
    rod = g.rod() or available(g, chest, RODS)
    g.step("tidy_backpack", purpose="fish", keep=KEEP)
    if not g.rod() and rod:
        g.take([rod])
    if not g.rod() or g.state["slots"] < 2:
        return
    get_food(g, chest)
    replenish(g, 30)
    if g.state["stamina"] < 22:
        return
    if "竹" not in g.rod():
        bait = available(g, chest, ("高级鱼饵", "鱼饵"))
        if bait:
            g.take([bait])
        g.step("prepare_fishing", budget=0, buy_rod=False)
    choices = (
        ("Town", "Mountain", "Beach") if "雨" in g.state["weather"] else ("Mountain", "Beach", "Town")
    )
    dest = next(loc for loc in choices if loc not in g.unproductive)
    if dest == "Mountain":
        g.travel("Town")
    g.travel(dest)
    g.fish(FISH_END)


def mine_trip(g, chest):
    g.step("tidy_backpack", purpose="mine", keep=KEEP)
    take_tool(g, chest, "十字镐")
    get_food(g, chest)
    replenish(g, 65)
    if not has_tool(g, "十字镐") or not available(g, "", FOOD):
        return
    for _ in range(12):
        s = g.state
        if s["t"] >= MINE_END or s["health"] < 60 or s["slots"] < 3:
            break
        if s["stamina"] < 35:
            replenish(g, 45)
            if g.state["stamina"] < 35:
                break
        result = g.step(
            "explore_mine",
            where="mine",
            mode="push",
            target_floor=40,
            levels=2,
            segmented=True,
            return_by=2030,
            bombs=0,
        )
        interrupted = "剧情" in g.state["menu"] or "事件" in g.state["menu"]
        g.resolve()
        if interrupted:
            continue
        if (
            not result.startswith("成功")
            or "目标第 40 层（已到达）" in result
            or "撤退" in result
            or "撤离" in result
            or (s["loc"], s["position"], s["bag"])
            == (g.state["loc"], g.state["position"], g.state["bag"])
        ):
            break
    if g.state["loc"].startswith(("UndergroundMine", "Mine")):
        g.step("retreat_mine")
        g.resolve()


def timber_sites(save):
    farm = next(
        f for f in ET.parse(save).findall("locations/GameLocation") if f.findtext("name") == "Farm"
    )
    return {
        (int(t.findtext("key/Vector2/X")), int(t.findtext("key/Vector2/Y")))
        for t in farm.findall("terrainFeatures/item")
        if t.findtext("value/*/treeType") in ("1", "2", "3", "4")
        and int(t.findtext("value/*/growthStage")) >= 5
        and t.findtext("value/*/stump") == "false"
        and t.findtext("value/*/tapped") == "false"
    }


def train_for_tappers(g):
    if g.day < 15 or g.state["t"] >= 1260:
        return
    plan = tool("craft_plan", recipe="Tapper")
    if plan.startswith("成功"):
        return
    g.record(tapper_blocked=plan.splitlines()[0], skills=g.state["skills"])
    if "没有已解锁" not in plan or not re.search(r"采集[0-3]\b", g.state["skills"]):
        return
    chest = tool("list_chests")
    book = "樵夫周刊"
    if available(g, chest, (book,)) and fetch(g, book, 1):
        before = g.count(book)
        result = g.step("use_item", item=book)
        if result.startswith("成功"):
            require(g.count(book) == before - 1, "技能书消耗未确认")
    if not re.search(r"采集[0-3]\b", g.state["skills"]):
        return
    if g.state["cave_ready"] and g.state["t"] < 1140:
        work(g, "cave", chest)
    g.step("tidy_backpack", purpose="farm", keep=KEEP)
    chest = tool("list_chests")
    take_tool(g, chest, "斧头")
    if not has_tool(g, "斧头"):
        return
    get_food(g, chest)
    targets = timber_sites(g.save)
    for _ in range(20):
        if (
            g.state["t"] >= 1290
            or g.state["slots"] < 4
            or not re.search(r"采集[0-3]\b", g.state["skills"])
        ):
            break
        f = layout()
        targets.difference_update(SITES)
        site = route(f["walkable"], f["player"], targets)
        if site is None:
            break
        targets.remove(site)
        replenish(g, 42)
        if g.state["stamina"] < 42:
            break
        x, y = site
        g.step("fell_trees", x1=x, y1=y, x2=x, y2=y, max=1)
    g.record(tapper_training=g.state["skills"], clock=g.state["clock"])


def orchard_job(g):
    if g.day < 15 or g.state["loc"] != "Farm":
        return
    set_tree_policy(g)
    if g.state["t"] >= 1330 or len(grove_trees(layout())) == len(SITES):
        report(g)
        return
    chest = tool("list_chests")
    if "橡子" in chest:
        g.take(["橡子"])
    # Reach the existing NW corner tree before the pickaxe goes to the smith.
    f = layout()
    if (
        (12, 16) in grove_trees(f)
        and not route(f["walkable"], f["player"], [(12, 16)])
        and g.state["t"] < 1260
    ):
        for name in ("镰刀", "十字镐"):
            if name in chest:
                take_tool(g, chest, name)
        if has_tool(g, "十字镐") and g.state["stamina"] >= 20:
            g.step("clear_area", x1=13, y1=16, x2=17, y2=17, include_trees=False)
    sow(g)
    if g.state["t"] < 1120 and len(grove_trees(layout())) < len(SITES):
        # Clear a strip at a time. Previously sown trees have game-side protection.
        for name in ("斧头", "镰刀", "十字镐"):
            if name in chest:
                take_tool(g, chest, name)
        replenish(g, 90)
        if has_tool(g, "斧头") and g.state["stamina"] >= 42 and g.state["slots"] >= 4:
            west = 11 + 4 * ((g.day - 15) % 3)
            g.step("clear_area", x1=west, y1=15, x2=min(west + 4, 23), y2=23, include_trees=True)
            sow(g)
    if not g.count("橡子") and has_tool(g, "斧头"):
        for _ in range(4):
            if g.state["t"] >= 1160 or g.state["slots"] < 4 or g.steps >= 150:
                break
            f = layout()
            if len(grove_trees(f)) == len(SITES):
                break
            site = acorn_source(f)
            if not site:
                break
            replenish(g, 42)
            if g.state["stamina"] < 42:
                break
            x, y = site
            if "砍净普通树 1/1" not in g.step("fell_trees", x1=x, y1=y, x2=x, y2=y, max=1):
                break
            if g.count("橡子") >= len(SITES) - len(grove_trees(f)):
                break
        sow(g)
    report(g)


def collect_wood(g, chest):
    g.step("tidy_backpack", purpose="farm", keep=KEEP)
    take_tool(g, chest, "斧头")
    if not has_tool(g, "斧头"):
        return
    get_food(g, chest)
    replenish(g, 42, salad=False)
    for x, y in ((25, 15), (26, 37), (46, 40), (10, 20)):
        count = min(4, (g.state["stamina"] - 10) // 32, (1360 - g.state["t"]) // 45)
        if count <= 0 or g.state["slots"] < 3:
            return

        try_area(g, "fell_trees", x1=x, y1=y, x2=x + 15, y2=y + 15, max=count)


def collect_cave(g):
    g.travel("FarmCave")
    g.step("collect_machines")


def work(g, job, chest):
    try:
        if job == "fish":
            fish_trip(g, chest)
        elif job == "mine":
            mine_trip(g, chest)
        elif job == "wood":
            collect_wood(g, chest)
        elif job == "cave":
            collect_cave(g)
        elif job == "forage":
            for loc in forage_route(g.day):
                if g.state["t"] >= 1170 or g.state["slots"] < 3:
                    break
                if loc not in g.history.visited_today:
                    g.travel(loc)
                    g.step("forage", max=5)
    except RouteBlocked as exc:
        g.record(blocked_job=job, reason=str(exc))
    if g.state["loc"] == "Mountain":
        g.travel("Town")
    g.travel("Farm")
    g.ship()


def fill_time(g, attempted=()):
    require(g.state["loc"] == "Farm", "空档调度需要先回农场")
    train_for_tappers(g)
    excluded = set(attempted) - {"fish"}
    trips = 0
    outcomes = []
    while g.state["t"] < 1290:
        chest = tool("list_chests").split("⏱")[0]
        s = g.state
        jobs = options(g, chest, excluded, s["cave_ready"])
        if not jobs:
            g.record(no_more_day_jobs=sorted(excluded), clock=s["clock"])
            break
        facts = {
            k: s[k]
            for k in ("day", "clock", "stamina", "health", "cash", "skills", "weather", "bag", "crops")
        }
        facts.update(
            chests=chest[:1400],
            options=jobs,
            attempted=sorted(excluded),
            outcomes=outcomes,
            history=g.history.facts(g.day),
            minutes_until_return=1350 - s["t"],
        )
        g.record(request_replan=facts)
        decision = replan(facts)
        g.check_after_plan()
        job = decision["job"]
        g.record(replan=decision, at=s["clock"])
        excluded.add(job)
        catches = g.history.catches[g.day]
        work(g, job, chest)
        if job == "fish":
            trips += 1
            if g.history.catches[g.day] > catches and trips < 2 and g.state["t"] < 1050:
                excluded.remove(job)
        outcome = {
            "job": job,
            "minutes": g.state["t"] - s["t"],
            "energy": g.state["stamina"] - s["stamina"],
            "catches": g.history.catches[g.day] - catches,
        }
        outcomes.append(outcome)
        g.record(job_result=outcome)
        if g.state["t"] >= 1180 and g.state["stamina"] < 32:
            break


def buy_food(g):
    if g.count("沙拉") >= 4 or g.day >= 28 or g.day == 24 or g.state["cash"] < 6400:
        return
    if HOPS_FUND <= g.state["cash"] < HOPS_FUND + 220 or not 720 <= g.state["t"] < 1240:
        return
    try:
        g.travel("Saloon")
        if g.step("open_shop").startswith("成功"):
            before, cash = g.count("沙拉"), g.state["cash"]
            count = min(10 - before, (cash - (HOPS_FUND if cash >= HOPS_FUND else 5000)) // 220)
            result = g.step("buy", item="沙拉", count=count)
            require(
                (g.count("沙拉") - before == count and cash - g.state["cash"] == count * 220)
                or (result.startswith("失败") and g.count("沙拉") == before and cash == g.state["cash"]),
                "补给账目不符",
            )
            g.step("close_menu")
    except RouteBlocked as exc:
        g.record(blocked_job="salad", reason=str(exc))
    g.travel("Farm")


def expand_storage(g):
    chest = tool("list_chests")
    space = sum(int(b) - int(a) for a, b in re.findall(r"已用 (\d+)/(\d+) 格", chest))
    if not chest.startswith("成功") or space >= 6:
        return
    if not g.count("宝箱") and g.state["slots"]:
        if "宝箱" in chest:
            # A failed placement can leave last night's spare in storage.
            # Even if withdrawal fails, do not craft another duplicate.
            g.step("take_items", items="宝箱", count=1)
        elif g.state["slots"] >= 2 and fetch(g, "木材", 50):
            g.step("craft", recipe="Chest")
    if g.count("宝箱"):
        install(g, "宝箱")


def ready_count(state):
    m = re.search(r"可收获 (\d+) 株", state["crops"])
    return int(m[1]) if m else 0


def tend(g):
    g.travel("Farm")
    if g.state["mail"]:
        g.step("read_mail")
        g.resolve()
    expand_storage(g)
    g.step("tidy_backpack", purpose="farm", keep=KEEP)
    chest = tool("list_chests")
    if "沙拉" in chest:
        g.take(["沙拉"])
    if "普通蘑菇" in chest:
        g.take(["普通蘑菇"])
    basic = tool("get_state", full=True, section="基本状态")
    # When another tool is ready, collect it on the same trip as the can hand-in.
    if g.day >= 15 and (not can_window(g.day, forecast_from(basic)) or "喷壶 已经升级好了" in basic):
        pickup(g)
    if g.day != 28 and "喷壶 正在铁匠铺升级" not in basic:
        take_tool(g, chest, "喷壶")
    g.take(["镰刀"])
    if g.day >= 15:
        smelt(g, expand=True)
    harvest_and_water(g)


def harvest(g):
    for _ in range(14):
        ready = ready_count(g.state)
        if not ready or g.state["t"] >= 1300:
            break
        before = g.count("草莓")
        g.step("harvest_crops", max=min(ready, 32))
        if g.day >= 15:
            smelt(g)
        if g.count("草莓") <= before and ready_count(g.state) >= ready:
            break
        if g.state["slots"] < 4:
            g.ship()
    if g.count("草莓"):
        g.ship()


def harvest_and_water(g):
    if g.day == 28:
        harvest(g)
        g.record(final_harvest_review=ready_count(g.state))
        smith(g)
        return
    basic = tool("get_state", full=True, section="基本状态")
    priority = g.day >= 15 and can_window(g.day, forecast_from(basic))
    if not priority:
        harvest(g)
        if g.day >= 15:
            smith(g)
            smelt(g)
    supplied = False
    stalled = 0
    for _ in range(24):
        dry = len(layout()["dry"])
        if not dry or g.state["t"] >= 1340:
            break
        if g.state["stamina"] < 36:
            replenish(g, 40)
            if g.state["stamina"] < 36 and not supplied:
                supplied = True
                if g.state["cave_ready"]:
                    work(g, "cave", "")
                    replenish(g, 40)
                if g.state["stamina"] < 36:
                    if g.state["t"] < 720:
                        g.wait("12:00")
                    buy_food(g)
                    replenish(g, 40)
        count = min(28, dry, (g.state["stamina"] - 10) // 2)
        if count < 1:
            break
        g.step("water_crops", max=count)
        if g.day >= 15:
            smelt(g)
        if len(layout()["dry"]) >= dry:
            stalled += 1
            if stalled >= 2:
                break
            g.take(["喷壶"])
        else:
            stalled = 0
    if priority:
        # Recover the shop window before picking berries, selling or clearing land.
        smith(g)
        harvest(g)
    if not supplied:
        buy_food(g)
    dry = len(layout()["dry"])
    if dry:
        g.record(shortfall="草莓未浇透", dry=dry)
