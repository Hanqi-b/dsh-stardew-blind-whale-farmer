"""Use the protected field designer for spring sowing and check saved crops each morning."""

import json
import re
import sys
from pathlib import Path
from xml.etree import ElementTree as ET

from live import require, tool
from shift import layout
from spring_grove import reserve_grove

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
from hops_layout import plan_crop, protected_hops, uncovered


def farm_assets(path):
    farm = next(
        loc for loc in ET.parse(path).getroot().find("locations") if loc.findtext("name") == "Farm"
    )

    def tile(entry):
        return tuple(int(float(entry.findtext("key/Vector2/" + axis))) for axis in "XY")

    crows = {
        tile(p)
        for p in farm.findall("objects/item")
        if p.find("value")[0].findtext("name") == "Scarecrow"
    }
    crops = {
        tile(p)
        for p in farm.findall("terrainFeatures/item")
        if p.find("value")[0].findtext("crop/seedIndex") in ("745", "302")
        and p.find("value")[0].findtext("crop/dead") != "true"
    }
    machines = {
        tile(p)
        for p in farm.findall("objects/item")
        if p.find("value")[0].findtext("bigCraftable") == "true"
    }
    return crops, crows, machines


def saved_field(path):
    return farm_assets(path)[:2]


def audit_field(g):
    crops, crows = saved_field(g.save)
    missing = uncovered(crops, crows)
    g.record(
        coverage_day=g.day,
        protected=len(crops) - len(missing),
        crows=sorted(crows),
        unprotected=sorted(missing),
    )
    require(not missing, "晨档存在未保护作物，先补稻草人")
    return crows


def design(g, seed, count):
    f = layout()
    reserve_grove(f)
    f["scarecrows"] = sorted(saved_field(g.save)[1])
    # Design for the tools we will take from storage, not only those currently equipped.
    f["equipment"].update(hoe=0, scythe=True)
    return plan_crop(f, seed, count)


def prepare_berries(g):
    # Lock the map once placement starts. Retrying may not silently move a device.
    path = g.folder / "strawberry-field.json"
    prior = json.loads(path.read_text()) if path.exists() else None
    if prior and prior.get("locked"):
        plan = prior
    else:
        plan = design(g, "草莓种子", 200)
        plan["locked"] = g.day >= 11 and plan["new_tiles"] >= 200
        path.write_text(json.dumps(plan, ensure_ascii=False))
    g.record(
        field_design=g.day,
        capacity=plan["new_tiles"],
        crows=plan["scarecrows_to_place"],
        materials=plan["scarecrow_materials"],
    )
    if g.day < 9 or g.state["t"] > 1260:
        return
    placed = saved_field(g.save)[1]
    sites = [tuple(x) for x in plan["scarecrows_to_place"] if tuple(x) not in placed]
    if not sites:
        return
    n = len(sites) - g.count("稻草人")
    if n > 0:
        g.take(["镰刀"])
        for x, y in ((45, 8), (37, 11), (70, 18), (58, 40), (50, 40), (35, 40)):
            if g.state["t"] >= 1190 or not g.count("镰刀"):
                break
            recipe = tool("craft_plan", recipe="Scarecrow", count=n)
            if "纤维" not in recipe or any("纤维" in l and "合计缺 0" in l for l in recipe.splitlines()):
                break
            g.step("clear_area", x1=x, y1=y, x2=x + 9, y2=y + 8, include_trees=False)
    if not plan["locked"] and g.day < 12:
        return
    if not plan["locked"]:
        plan["locked"] = True
        path.write_text(json.dumps(plan, ensure_ascii=False))
    if n > 0:
        for name, qty in (("木材", 50 * n), ("煤炭", n), ("纤维", 20 * n)):
            if g.count(name) < qty:
                g.step("take_items", items=name, count=qty - g.count(name))
        n = min(n, g.count("木材") // 50, g.count("煤炭"), g.count("纤维") // 20)
        if n:
            g.step("craft", recipe="Scarecrow", count=n)
    for x, y in sites:
        if not g.count("稻草人") or g.state["t"] >= 1330:
            break
        g.step("place_item", item="稻草人", x=x, y=y)


def finish_berries(g, result):
    for _ in range(2):
        if result.startswith("成功"):
            return
        pending = re.search(r"prepare_field mode=resume plan_id=(\d+)", result)
        if not pending or "体力" not in result.splitlines()[0] or not g.eat():
            break
        result = g.step("prepare_field", mode="resume", plan_id=int(pending[1]))
    require(result.startswith("成功"), "草莓开田未完成 " + result[:200])


def sow_berries(g, limit):
    path = g.folder / "strawberry-field.json"
    plan = json.loads(path.read_text())
    require(plan["locked"], "草莓地未完成规划")
    f = layout()
    actual = saved_field(g.save)[1]
    remaining = [(x, y) for x, y in plan["protected_tiles"] if f["soil"][y][x] in "sb"]
    seeds = g.count("草莓种子")
    missing = uncovered(remaining, actual)
    if seeds and (missing or len(remaining) < seeds):
        # A locked plan can include a scarecrow we couldn't afford to craft.
        # Reuse installed devices only. The mod still previews every batch.
        candidate = design(g, "草莓种子", seeds)
        tiles = [tuple(p) for p in candidate["protected_tiles"]]
        if len(tiles) == seeds and not candidate["scarecrows_to_place"] and not uncovered(tiles, actual):
            plan = candidate
            plan["locked"] = True
            remaining = tiles
            tmp = path.with_suffix(".tmp")
            tmp.write_text(json.dumps(plan, ensure_ascii=False))
            tmp.replace(path)
            g.record(berry_replan=g.day, protected=len(tiles), crows=sorted(actual), avoided=len(missing))
    require(not uncovered(remaining, actual), "草莓种植格缺少稻草人保护")
    budget = max(0, (g.state["stamina"] - 10) // 2)
    chosen = set()
    for x, y in remaining:
        if len(chosen) >= min(limit, seeds):
            break
        if f["soil"][y][x] == "b":
            if not budget:
                continue
            budget -= 1
        chosen.add((x, y))
    if not chosen:
        return
    args = plan["prepare_field"].copy()
    args["layout"] = "\n".join(
        "".join(
            "." if char == "+" and (args["x1"] + x, args["y1"] + y) not in chosen else char
            for x, char in enumerate(row)
        )
        for y, row in enumerate(args["layout"].splitlines())
    )
    result = g.step("prepare_field", **args)
    require(result.startswith("成功"), "草莓地实地预览未通过 " + result[:120])
    finish_berries(g, g.step("prepare_field", **{**args, "mode": "execute"}))


def plan_summer(g):
    """Project only today's live strawberry tiles as removable dead crops at rollover."""
    f = layout()
    berries, crows, machines = farm_assets(g.save)
    reserve_grove(f)
    f["scarecrows"] = sorted(crows)
    f["machines"] = sorted(machines)
    f["equipment"].update(hoe=0, scythe=True)
    f["player"] = None
    for x, y in berries:
        row = f["soil"][y]
        f["soil"][y] = row[:x] + "d" + row[x + 1 :]
    # Try the existing protection before reserving more materials. The fallback
    # is a spring construction proposal, never the summer planting permission.
    try:
        plan = protected_hops(f, 400)
    except ValueError:
        plan = plan_crop(f, "啤酒花种子", 400)
    (g.folder / "summer-design.json").write_text(json.dumps(plan, ensure_ascii=False))
    g.record(
        summer_design=g.day,
        capacity=plan["new_tiles"],
        protected_now=plan["new_tiles"] - len(uncovered(plan["protected_tiles"], crows)),
        new_crows=plan["scarecrows_to_place"],
    )
    return plan


def prepare_summer(g):
    if g.state["t"] > 1230 or g.day < 20:
        return
    plan = plan_summer(g)
    sites = plan["scarecrows_to_place"]
    if not sites:
        return
    # Work outward from the old plot. Harvested materials are shared with the workshop.
    i = (g.day - 20) % 8
    x, y = [(62, 35), (54, 35), (45, 32), (37, 17), (58, 46), (64, 46), (45, 45), (35, 33)][i]
    g.step("tidy_backpack", purpose="fish", keep="沙拉,镰刀,普通蘑菇,稻草人")
    g.take(["镰刀"])
    if g.count("镰刀"):
        g.step("clear_area", x1=x, y1=y, x2=x + 9, y2=y + 9, include_trees=False)
    if g.state["t"] >= 1260:
        return
    if not g.count("稻草人"):
        plan_text = tool("craft_plan", recipe="Scarecrow")
        if plan_text.count("合计缺 0") != 3:
            return
        for item, qty in (("木材", 50), ("煤炭", 1), ("纤维", 20)):
            if g.count(item) < qty:
                g.step("take_items", items=item, count=qty - g.count(item))
        g.step("craft", recipe="Scarecrow")
    if g.count("稻草人"):
        for x, y in sites[:3]:
            if g.state["t"] >= 1290:
                break
            if g.step("place_item", item="稻草人", x=x, y=y).startswith("成功"):
                break
