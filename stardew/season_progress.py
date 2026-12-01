"""Conservative season-goal evidence from one read-only saved XML snapshot.

Omitted IDs mean unknown or not proven complete, never a claim of failure.
"""

import re

from daily_journal import read_receipts
import saved_inventory


BUNDLE_GOALS = {
    ("Pantry", "Spring Crops"): "spring_crops",
    ("Pantry", "Summer Crops"): "summer_crops",
    ("Pantry", "Fall Crops"): "fall_crops",
    ("Crafts Room", "Spring Foraging"): "spring_foraging",
    ("Crafts Room", "Fall Foraging"): "fall_foraging",
    ("Crafts Room", "Winter Foraging"): "winter_foraging",
}


def _unique_entries(parent, key_path, value_path):
    """Do not select an arbitrary value when a saved dictionary repeats a key."""
    values, duplicates = {}, set()
    if parent is not None:
        for entry in parent.findall("item"):
            key = saved_inventory._text(entry, key_path)
            value = entry.find(value_path)
            if key is None or value is None:
                continue
            if key in values:
                duplicates.add(key)
            values[key] = value
    return {key: value for key, value in values.items() if key not in duplicates}


def _bundle_goals(root):
    centers = root.findall("locations/GameLocation[name='CommunityCenter']")
    if len(centers) != 1:
        return set()
    flags = _unique_entries(centers[0].find("bundles"), "key/int", "value/ArrayOfBoolean")
    definitions = _unique_entries(root.find("bundleData"), "key/string", "value/string")
    # Bundle numbers vary between normal, remixed, and modded saves. Identity is
    # the saved room plus stable English bundle name, not its number or locale.
    bundles = []
    for key, node in definitions.items():
        parts = key.split("/")
        fields = (node.text or "").split("/")
        if len(parts) != 2 or len(fields) < 3:
            continue
        index = saved_inventory._integer(parts[1])
        if index is not None and index >= 0:
            bundles.append((str(index), BUNDLE_GOALS.get((parts[0], fields[0])), fields))
    result = set()
    for index, goal, fields in bundles:
        if (goal is None or sum(row[0] == index for row in bundles) != 1
                or sum(row[1] == goal for row in bundles) != 1):
            continue
        ingredients = fields[2].split()
        if not ingredients or len(ingredients) % 3:
            continue
        count = len(ingredients) // 3
        quantities = [saved_inventory._integer(value) for value in ingredients[1::3]]
        qualities = [saved_inventory._integer(value) for value in ingredients[2::3]]
        if any(value is None or value <= 0 for value in quantities) or any(
                value is None or value < 0 for value in qualities):
            continue
        needed = saved_inventory._integer(fields[4]) if len(fields) > 4 and fields[4] else count
        if needed is None or not 1 <= needed <= count or index not in flags:
            continue
        values = [(node.text or "").strip() for node in flags[index]]
        # Real saves may reserve three flags per ingredient; only the first N
        # flags correspond to ingredients (the remaining flags stay false).
        if (len(values) not in (count, count * 3)
                or any(node.tag != "boolean" for node in flags[index])
                or any(value not in ("true", "false") for value in values)):
            continue
        if values[:count].count("true") >= needed:
            result.add(goal)
    return result


def completed_season_goals(save_slot: str) -> list[str]:
    """Return sorted goal IDs supported by the last saved file; propagate read errors.

    Evidence: player/maxItems, placed Farm objects, saved bundleData paired with
    CommunityCenter/bundles, explicit MineInfo/elevator flags, and the Farm's
    greenhouseUnlocked flag. Inventory stock and deepest/skull floors do not
    prove placed equipment or ordinary-mine elevator milestones.
    """
    root, _ = saved_inventory._read_snapshot(save_slot)
    completed = _bundle_goals(root)
    capacity = saved_inventory._integer(saved_inventory._text(root, "player/maxItems"))
    if capacity is not None and capacity >= 24:
        completed.add("backpack_24")

    farms = root.findall("locations/GameLocation[name='Farm']")
    if len(farms) == 1:
        farm = farms[0]
        if saved_inventory._text(farm, "greenhouseUnlocked") == "true":
            completed.add("greenhouse")
        # Reuse the inventory reader's exclusion of special/shared chests.
        _, containers, _ = saved_inventory._inventory(root)
        if any(container["kind"] == "chest" and container["location"] == "Farm" for container in containers):
            completed.add("farm_chest")
        sprinklers = set()
        for entry in farm.findall("objects/item"):
            node = entry.find("value/Object")
            if node is None:
                continue
            item = saved_inventory._item(node)
            coords = saved_inventory._coordinates(entry, "key/Vector2")
            if (item is not None and item["type"] == "Object" and item["qualified_item_id"] == "(O)621"
                    and None not in coords.values()):
                sprinklers.add((coords["x"], coords["y"]))
        if len(sprinklers) >= 8:
            completed.add("quality_sprinklers_8")

    elevators = _unique_entries(root.find("mine_permanentMineChanges"), "key/int", "value/MineInfo")
    for floor in (40, 80, 120):
        info = elevators.get(str(floor))
        if info is not None and saved_inventory._text(info, "elevator") == "1":
            completed.add(f"mine_{floor}")
    return sorted(completed)


def completed_harvest_goals(receipts_dir):
    """Only a harvest receipt's item gains prove the crop was harvested."""
    goals = (
        ("春", "spring_strawberries", r"草莓|Strawberr(?:y|ies)"),
        ("夏", "summer_blueberries", r"蓝莓|Blueberr(?:y|ies)"),
    )
    completed = []
    for season, goal, names in goals:
        gains_pattern = re.compile(rf"(?:^|[、,]\s*)(?:{names})(?=\s*(?:[（(x×、,]|$))", re.I)
        for path in receipts_dir.glob(f"第1年{season}*日.jsonl"):
            if any(
                row.get("tool") == "harvest_crops"
                and row.get("outcome") in (True, "true")
                and gains_pattern.search(str(row.get("text", "")).partition("这次拿到了：")[2].split("\n", 1)[0])
                for row in read_receipts(path)
            ):
                completed.append(goal)
                break
    return completed
