"""Design protected strawberry beds and hop trellises from the live farm."""

import argparse
import json
import re
from collections import deque
from pathlib import Path
from urllib.request import ProxyHandler, Request, build_opener

SNAPSHOT_TOOL = "farm_layout_snapshot"
PLAN_TOOL = "plan_hops_layout"
BATCH_TOOL = "work_hops_batch"
BATCH_SIZE = 24
PLAN_SCHEMA = {
    "name": PLAN_TOOL,
    "description": (
        "只读：根据当前农场地形、工具、水源、橡树和现有啤酒花计算新增棚架格。"
        "将 prepare_field 对象原样传给 prepare_field 预览，先把设计图 C 位的稻草人放好，实地预览确认后原参数改 mode=execute。"
    ),
    "inputSchema": {
        "type": "object",
        "properties": {
            "count": {"type": "integer", "minimum": 1, "description": "本次新增株位数，默认 80"},
        },
        "additionalProperties": False,
    },
}
BATCH_SCHEMA = {
    "name": BATCH_TOOL,
    "description": (
        "在农场按实时布局施工一小块啤酒花，每块最多24株。"
        "未买种时用 phase=prepare 清枯苗和翻地，保留回执中的 plan_id。"
        "买种后传该 plan_id 完成播种并浇水。随后按还要增加的株数传 count，逐块翻、种、浇。"
        "结果含实地累计已种和待浇；体力不足先吃东西，再续做。"
    ),
    "inputSchema": {
        "type": "object",
        "properties": {
            "count": {
                "type": "integer",
                "minimum": 1,
                "description": "还要新增的总株数。单次最多施工24株",
            },
            "phase": {"type": "string", "enum": ["prepare", "plant"], "description": "默认 plant"},
            "plan_id": {"type": "integer", "minimum": 1, "description": "买种后续做之前准备的小块"},
        },
        "additionalProperties": False,
    },
}


def neighbors(tile):
    x, y = tile
    return ((x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1))


def routes(walkable, start):
    parents = {start: start} if start in walkable else {}
    distance = {start: 0} if parents else {}
    queue = deque(parents)
    while queue:
        current = queue.popleft()
        for tile in neighbors(current):
            if tile in walkable and tile not in parents:
                parents[tile] = current
                distance[tile] = distance[current] + 1
                queue.append(tile)
    return parents, distance


def pin_route(paths, parents, tile):
    while tile not in paths:
        paths.add(tile)
        tile = parents[tile]


def nearest_stand(tile, distance):
    return min(
        (p for p in neighbors(tile) if p in distance), key=lambda p: (distance[p], p), default=None
    )


def position_set(snapshot, name):
    return {tuple(p) for p in snapshot.get(name, ())}


def distance2(a, b):
    return (a[0] - b[0]) ** 2 + (a[1] - b[1]) ** 2


def uncovered(tiles, crows):
    # The ordinary scarecrow covers the 248 neighbors strictly inside radius 9.
    return {p for p in tiles if not any(distance2(p, c) < 81 for c in crows)}


def guard_sites(tiles, sites, existing=()):
    missing = uncovered(tiles, existing)
    candidates = {
        c: {p for p in missing if distance2(p, c) < 81}
        for c in sorted(set(sites) - set(tiles) - set(existing))
    }
    chosen = []
    while missing:
        if not candidates:
            raise ValueError("没有足够的稻草人位置，禁止播种")
        c = min(candidates, key=lambda q: (-len(candidates[q] & missing), q))
        covered = candidates.pop(c) & missing
        if not covered:
            raise ValueError("仍有地块不在稻草人保护内，禁止播种")
        missing -= covered
        chosen.append(c)
    for c in chosen.copy():
        if not uncovered(tiles, (set(chosen) - {c}) | set(existing)):
            chosen.remove(c)
    return chosen


def plan_hops(snapshot, count=80, *, batch=False):
    return plan_crop(snapshot, "啤酒花种子", count, batch=batch)


def protected_hops(snapshot, count=400):
    """Plan an exact, fully covered block using only installed scarecrows."""
    return _plan_crop(snapshot, "啤酒花种子", count, batch=False, installed_only=True)


def plan_crop(snapshot, seed, count=80, *, batch=False):
    return _plan_crop(snapshot, seed, count, batch=batch, installed_only=False)


def _safe_trellises(reachable, choices, assets, soil, entry, count):
    # Every accepted tile must preserve the whole connected component, not just
    # an aisle at each crop. The game also checks access to nearby machines.
    reach = set(reachable)
    permanent = reach - choices
    beds = set()
    keep = set(assets)

    def rank(tile):
        return (
            soil[tile] == "b",
            tile[0] % 3 == entry[0] % 3,
            permanent.isdisjoint(neighbors(tile)),
            distance2(tile, entry),
            tile,
        )

    for tile in sorted(choices, key=rank):
        adjacent = reach.intersection(neighbors(tile))
        if not adjacent or any(
            len(reach.intersection(neighbors(asset))) == 1
            for asset in keep.intersection(neighbors(tile))
        ):
            continue
        # Removing a tile is safe iff its remaining neighbors can still
        # reach each other. Usually this search terminates within a few steps.
        stack = [adjacent.pop()]
        seen = {tile, *stack}
        while stack and adjacent:
            for pt in neighbors(stack.pop()):
                if pt in reach and pt not in seen:
                    stack.append(pt)
                    seen.add(pt)
                    adjacent.discard(pt)
        if adjacent:
            continue
        reach.remove(tile)
        beds.add(tile)
        keep.add(tile)
        if len(beds) == count:
            return sorted(beds)
    raise ValueError(f"已有稻草人保护且不堵路的棚架仅规划出 {len(beds)}/{count} 格，禁止播种")


def _plan_crop(snapshot, seed, count, *, batch, installed_only):
    if seed not in ("草莓种子", "啤酒花种子"):
        raise ValueError("只支持草莓和啤酒花")
    guards = position_set(snapshot, "scarecrows")
    if type(count) is not int or count < 1:
        raise ValueError("count 要填正整数。")
    if snapshot.get("location") != "Farm":
        raise ValueError("这个布局脚本用于当前存档的室外农场。")
    soil = {
        (x, y): ch for y, row in enumerate(snapshot["soil"]) for x, ch in enumerate(row) if ch in "sbd"
    }
    walkable = {
        (x, y) for y, row in enumerate(snapshot["walkable"]) for x, ch in enumerate(row) if ch == "1"
    }
    entry = tuple(snapshot["entry"])
    oak = {(tree["x"], tree["y"]): tree for tree in snapshot["oak"]}
    existing = position_set(snapshot, "hops")
    dry = position_set(snapshot, "dry")
    irrigated = position_set(snapshot, "irrigated")
    reserved = position_set(snapshot, "reserved")
    planned_blocked = position_set(snapshot, "planned_blocked")
    machines = position_set(snapshot, "machines") if installed_only else set()
    equipment = snapshot["equipment"]
    # Even a walkable seedling can block this aisle later.
    walkable.difference_update(set(oak) | existing | planned_blocked | guards | machines)
    base, distance = routes(walkable, entry)
    if not base:
        raise ValueError("农舍外入口当前不可步行，先核对农场主路。")

    water_access = position_set(snapshot, "water_access") & base.keys()
    water = min(water_access, key=lambda p: (distance[p], p), default=None)
    player = snapshot.get("player")
    if player is not None and tuple(player) not in base:
        raise ValueError("角色与农舍入口不连通，先打通通路再规划。")
    fixed = {tuple(t) for t in (entry, water, player) if t is not None}
    assets = existing | dry | {p for p, tree in oak.items() if tree["tapped"]}
    pinned = {entry}
    unreachable = []
    if not installed_only:
        for tile in fixed:
            pin_route(pinned, base, tile)
        for tile in sorted(assets):
            stand = nearest_stand(tile, distance)
            if stand is not None:
                pin_route(pinned, base, stand)
            elif tile in existing:
                unreachable.append(tile)
    candidates = (
        {
            p
            for p, kind in soil.items()
            if (
                (kind != "b" or equipment.get("hoe") is not None)
                and (kind != "d" or equipment.get("scythe"))
                and nearest_stand(p, distance) is not None
            )
        }
        - (fixed if installed_only else pinned)
        - reserved
        - set(oak)
        - existing
        - planned_blocked
        - guards
    )
    if water is None and not equipment.get("water_bottomless"):
        candidates &= irrigated
    if installed_only:
        assets |= machines | guards
        choices = candidates.intersection(base) - uncovered(candidates, guards)
        beds = _safe_trellises(base, choices, assets, soil, entry, count)
        parents, reach = routes(walkable - set(beds), entry)
        paths = {entry}
        for tile in fixed:
            pin_route(paths, parents, tile)
        for tile in set(beds) | assets:
            stand = nearest_stand(tile, reach)
            if stand is None:
                raise ValueError(f"作物或设备 {tile} 没有相邻站位，禁止播种")
            pin_route(paths, parents, stand)
        return _describe(snapshot, seed, count, beds, paths, [], water, [], count)

    water_distance = routes(walkable, water)[1] if water is not None else {}

    def rank(tile):
        stand = nearest_stand(tile, distance)
        refill_distance = min((water_distance.get(p, len(walkable)) for p in neighbors(tile)), default=0)
        return (
            bool(uncovered([tile], guards)),
            soil[tile] == "b",
            tile not in irrigated,
            soil[tile] == "d",
            distance[stand] + refill_distance,
            tile[1],
            tile[0],
        )

    best = []
    best_score = (0, 0, 0, 0, 0, 0)
    # Try both row directions and aisle offsets. A lateral spine keeps both sides
    # of every pair of trellis rows reachable from the same farmhouse entrance.
    for axis in (0, 1):
        for offset in range(3):
            for spacing in (8, 12, 16):
                for spine in (entry[1 - axis] % spacing, (entry[1 - axis] + spacing // 2) % spacing):
                    beds = {
                        p for p in candidates if p[axis] % 3 != offset and p[1 - axis] % spacing != spine
                    }
                    _, stands = routes(walkable - beds, entry)
                    selected = sorted(
                        (p for p in beds if nearest_stand(p, stands) is not None), key=rank
                    )[:count]
                    score = (
                        len(selected),
                        len(selected) - len(uncovered(selected, guards)),
                        sum(soil[p] != "b" for p in selected),
                        sum(p in irrigated for p in selected),
                        sum(soil[p] == "s" for p in selected),
                        -sum(rank(p)[4] for p in selected),
                    )
                    if score > best_score:
                        best, best_score = selected, score

    # Reserve operating aisles before adding solid obstacles. Stay off refill and access routes.
    potential = set(best)
    new_guards = []
    paths = pinned.copy()
    if best:
        parents, reach = routes(walkable - potential, entry)
        for p in best:
            pin_route(paths, parents, nearest_stand(p, reach))
        sites = (
            {
                p
                for p, kind in soil.items()
                if kind in "bs" and p in reach and any(q in paths for q in neighbors(p))
            }
            - paths
            - reserved
            - set(oak)
            - guards
        )
        try:
            new_guards = guard_sites(best, sites, guards)
        except ValueError:
            # On a full field convert bed cells to device sites, never sacrifice an aisle.
            sites.update(p for p in best if soil[p] != "d")
            while uncovered(best, guards | set(new_guards)):
                missing = uncovered(best, guards | set(new_guards))
                if not sites:
                    raise ValueError("没有可用稻草人位置")
                c = min(
                    sites, key=lambda q: (-sum(distance2(p, q) < 81 for p in missing), q in potential, q)
                )
                if all(distance2(p, c) >= 81 for p in missing):
                    raise ValueError("稻草人无法覆盖新田")
                sites.remove(c)
                new_guards.append(c)
                if c in best:
                    best.remove(c)
        # Irregular borders often have more reachable, already protected spaces.
        if len(best) < count:
            extra = candidates - paths - set(best) - set(new_guards)
            covered = extra - uncovered(extra, guards | set(new_guards))
            best.extend(
                sorted((p for p in covered if paths.intersection(neighbors(p))), key=rank)[
                    : count - len(best)
                ]
            )
        if uncovered(best, guards | set(new_guards)):
            raise ValueError("禁止在无保护地块播种")
    total = len(best)
    if batch and best:
        # Work adjacent tiles together instead of crossing the farm for isolated spots.
        start = best[0]
        best = sorted(
            best,
            key=lambda tile: (
                soil[tile] == "b",
                abs(tile[0] - start[0]) + abs(tile[1] - start[1]),
                rank(tile),
            ),
        )[:BATCH_SIZE]
        new_guards = guard_sites(set(best), new_guards, guards)
    return _describe(snapshot, seed, count, best, paths, new_guards, water, unreachable, total)


def _describe(snapshot, seed, count, best, paths, new_guards, water, unreachable, total):
    guards = position_set(snapshot, "scarecrows")
    existing = position_set(snapshot, "hops")
    dry = position_set(snapshot, "dry")
    wet = position_set(snapshot, "wet")
    irrigated = position_set(snapshot, "irrigated")
    equipment = snapshot["equipment"]
    entry = tuple(snapshot["entry"])
    oak = {(tree["x"], tree["y"]): tree for tree in snapshot["oak"]}
    soil = {(x, y): snapshot["soil"][y][x] for x, y in best}
    planted = set(best)
    watering = 0 if equipment.get("raining") else len(planted - wet)
    till = sum(soil[p] == "b" for p in planted)
    cost_per_tile = max(0, 2 - equipment["farming_level"] / 10)
    energy = (till + watering + len(dry)) * cost_per_tile
    layout_args = None
    if planted:
        occupied = paths | planted | set(new_guards)
        left = min(p[0] for p in occupied)
        right = max(p[0] for p in occupied)
        top = min(p[1] for p in occupied)
        bottom = max(p[1] for p in occupied)
        grid = "\n".join(
            "".join(
                "E" if p == entry else "+" if p in planted else "=" if p in paths else "."
                for p in ((x, y) for x in range(left, right + 1))
            )
            for y in range(top, bottom + 1)
        )
        # Never send proposed C cells as if present. The mod validates real scarecrows
        # before execution, and revalidates them on every resumed batch.
        layout_args = {
            "mode": "preview",
            "x1": left,
            "y1": top,
            "seed": seed,
            "layout": grid,
            "scarecrow": True,
        }

    design = None
    if layout_args:
        drawing = [list(row) for row in grid.splitlines()]
        for x, y in new_guards:
            drawing[y - top][x - left] = "C"
        design = "\n".join("".join(row) for row in drawing)
    return {
        "design": design,
        "seed": seed,
        "scarecrows_to_place": new_guards,
        "existing_scarecrows": sorted(guards),
        "protected_tiles": sorted(planted),
        "aisles": sorted(paths) if planted else [],
        "scarecrow_materials": {
            "木材": 50 * len(new_guards),
            "煤炭": len(new_guards),
            "纤维": 20 * len(new_guards),
        },
        "requested": count,
        "new_tiles": total,
        "batch_tiles": len(best),
        "existing_hops": len(existing),
        "unreachable_existing_hops": unreachable,
        "tiles_to_till": till,
        "dead_crops_to_clear": sum(soil[p] == "d" for p in best),
        "existing_dry": len(dry),
        "new_watering_today_estimate": watering,
        "new_manual_daily_in_dry_weather": len(planted - irrigated),
        "refill_stand": water,
        "tool_energy_single_tile_estimate": round(energy, 1),
        "extra_energy_needed_estimate": round(max(0, energy - max(0, equipment["stamina"] - 10)), 1),
        "equipment": equipment,
        "oak_count": len(oak),
        "tapped_oaks": sum(t["tapped"] for t in oak.values()),
        "prepare_field": layout_args,
    }


def work_hops_batch(args, read_farm, make_plan, execute):
    phase = args.get("phase", "plant")
    count, plan_id = args.get("count", 80), args.get("plan_id")
    if phase not in ("prepare", "plant"):
        raise ValueError("phase 可用 prepare 或 plant。")
    if type(count) is not int or count < 1:
        raise ValueError("count 要填正整数。")
    if plan_id is not None and (type(plan_id) is not int or plan_id < 1 or phase != "plant"):
        raise ValueError("plan_id 只用于买种后续做。")
    before = read_farm()
    if before.get("player") is None:
        raise ValueError("请先到室外农场再施工。")
    seeds = before["equipment"]["seeds"]
    if phase == "prepare" and seeds:
        raise ValueError("已有啤酒花种子，可以直接施工并浇水。")
    dry_hops = position_set(before, "dry") & position_set(before, "hops")
    steps = []

    def act(tool, **arguments):
        result = execute({"tool": tool, "arguments": arguments})
        # The raw receipts still contain the map and any interruption details.
        lines = result["text"].splitlines()
        detail = [line for line in lines[1:] if line.startswith(("开田停在", "⏱ 用时"))]
        steps.append({"tool": tool, "outcome": result["outcome"], "text": "\n".join(lines[:1] + detail)})
        return result

    if phase == "plant" and dry_hops:
        act("water_crops", max=len(dry_hops))
    else:
        if not seeds and phase == "plant":
            raise ValueError("请先购买啤酒花种子。")
        if plan_id is not None:
            field = act("prepare_field", mode="resume", plan_id=plan_id)
            if field["outcome"] == "true":
                plan_id = None
        else:
            plan = make_plan(before, count if phase == "prepare" else min(count, seeds), batch=True)
            if plan["prepare_field"] is None:
                raise ValueError("当前地形没有可施工的新格，请查工具、走道或已登记的待办。")
            preview = act("prepare_field", **plan["prepare_field"])
            if preview["outcome"] != "true" and "稻草人" in preview["text"]:
                for x, y in plan["scarecrows_to_place"]:
                    placed = act("place_item", item="稻草人", x=x, y=y)
                    if placed["outcome"] != "true":
                        raise ValueError("稻草人未放齐，先补材料再播种")
                preview = act("prepare_field", **plan["prepare_field"])
            if preview["outcome"] == "true":
                field = act("prepare_field", **{**plan["prepare_field"], "mode": "execute"})
                pending = re.search(r"\bplan_id=(\d+)\b", field["text"])
                if pending:
                    plan_id = int(pending[1])
        after_field = read_farm()
        dry_hops = position_set(after_field, "dry") & position_set(after_field, "hops")
        if phase == "plant" and dry_hops:
            act("water_crops", max=len(dry_hops))

    after = read_farm()
    hops = position_set(after, "hops")
    dry = position_set(after, "dry") & hops
    return {
        "phase": phase,
        "plan_id": plan_id,
        "planted_this_batch": len(hops - position_set(before, "hops")),
        "total_planted": len(hops),
        "dry_hops": len(dry),
        "seeds_left": after["equipment"]["seeds"],
        "stamina": after["equipment"]["stamina"],
        "steps": steps,
    }


def decode_snapshot(result):
    text = result["content"][0]["text"]
    if result.get("isError") or not text.startswith("成功："):
        raise ValueError(text)
    data, _ = json.JSONDecoder().raw_decode(text.removeprefix("成功：").lstrip())
    return data


def fetch_snapshot():
    method = {
        "jsonrpc": "2.0",
        "id": 1,
        "method": "tools/call",
        "params": {"name": SNAPSHOT_TOOL, "arguments": {}},
    }
    req = Request(
        "http://127.0.0.1:18080/mcp",
        data=json.dumps(method).encode(),
        headers={"Content-Type": "application/json", "Accept": "application/json"},
    )
    with build_opener(ProxyHandler({})).open(req, timeout=15) as response:
        result = json.load(response)["result"]
    return decode_snapshot(result)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--seed", choices=("草莓种子", "啤酒花种子"), default="啤酒花种子")
    parser.add_argument("--count", type=int, default=80)
    parser.add_argument("--snapshot", type=Path, help="从已导出的农场 JSON 读取，默认查询本机游戏")
    args = parser.parse_args()
    try:
        farm = (
            json.loads(args.snapshot.read_text(encoding="utf-8")) if args.snapshot else fetch_snapshot()
        )
        print(json.dumps(plan_crop(farm, args.seed, args.count), ensure_ascii=False, indent=2))
    except (OSError, ValueError, KeyError) as error:
        parser.exit(1, f"{error}\n")
