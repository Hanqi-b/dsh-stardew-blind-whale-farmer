"""Read-only inventory views of one saved Stardew XML snapshot.

No game connection, localization database, or writes are used here. Slot and
attachment indexes are zero based; quantities describe the last saved file.
"""

from datetime import datetime, timezone
import os
from pathlib import Path
import re
from xml.etree import ElementTree as ET


XSI = "{http://www.w3.org/2001/XMLSchema-instance}"
MAX_LIMIT = 50
PAGINATION = {
    "offset": {"type": "integer", "minimum": 0, "default": 0},
    "limit": {"type": "integer", "minimum": 1, "maximum": MAX_LIMIT, "default": 20},
}
INVENTORY_TOOLS = [
    {
        "name": "find_items",
        "description": "只读最近落盘存档中的主玩家背包（含鱼竿附件）和玩家储物箱/可用非空冰箱。"
                       "item 匹配存档英文名（忽略大小写）、精确itemId、限定ID，或少量中文别名：鱼饵、竹鱼竿、玻璃纤维棒、木材、石头、煤炭、晶球。"
                       "不代表白天实时状态，不含特殊共享库存。slot/attachment_slot 均从0开始。",
        "inputSchema": {
            "type": "object", "properties": {
                "item": {"type": "string", "minLength": 1, "maxLength": 200},
                "scope": {"type": "string", "enum": ["all", "backpack", "storage"], "default": "all"},
                **PAGINATION,
            }, "required": ["item"], "additionalProperties": False,
        },
    },
    {
        "name": "list_storage",
        "description": "只读最近落盘存档中的放置玩家箱子和可用非空冰箱，含建筑实例室内。"
                       "省略 container 分页列容器摘要；container=backpack 列背包；传入返回的完整 container 键分页列该容器物品。"
                       "location 精确匹配返回的地点路径或存档地点名。特殊共享箱不计入数量，空影子冰箱不列出。",
        "inputSchema": {
            "type": "object", "properties": {
                "location": {"type": ["string", "null"], "minLength": 1, "maxLength": 500},
                "container": {"type": ["string", "null"], "minLength": 1, "maxLength": 1000},
                **PAGINATION,
            }, "additionalProperties": False,
        },
    },
]
INVENTORY_TOOL_NAMES = frozenset(tool["name"] for tool in INVENTORY_TOOLS)

# Deliberately small aliases for common requests; saved names remain authoritative.
ALIASES = {
    "鱼饵": "(O)685", "竹鱼竿": "(T)BambooPole", "玻璃纤维棒": "(T)FiberglassRod",
    "玻璃纤维鱼竿": "(T)FiberglassRod", "木材": "(O)388", "石头": "(O)390",
    "煤炭": "(O)382", "煤": "(O)382", "晶球": "(O)535",
}
TOOL_TYPES = {"Tool", "Axe", "Pickaxe", "Hoe", "WateringCan", "FishingRod", "MilkPail", "Shears", "Pan", "GenericTool"}
TYPE_PREFIXES = {"MeleeWeapon": "W", "Slingshot": "W", "Boots": "B", "Hat": "H",
                 "Ring": "O", "Clothing": None, "Furniture": "F", "Wallpaper": "WP"}


def _integer(text):
    try:
        return int(text) if text is not None else None
    except (TypeError, ValueError):
        return None


def _text(node, path):
    value = node.findtext(path)
    return value.strip() if value and value.strip() else None


def _type(node):
    # Object children of rod attachments have no xsi:type in real saves.
    return node.get(XSI + "type") or (node.tag if node.tag != "Item" else None)


def _item(node):
    if node.get(XSI + "nil", "false").lower() == "true" or not len(node):
        return None
    quantity = _integer(_text(node, "stack"))
    if quantity is not None and quantity <= 0:
        return None
    kind = _type(node)
    item_id = _text(node, "itemId")
    if item_id is None and kind in {"Object", "Chest", "Ring", "Furniture", "MeleeWeapon", "Slingshot", "Boots", "Hat"}:
        item_id = _text(node, "parentSheetIndex")
    qualified = _text(node, "qualifiedItemId")
    if qualified is None and item_id:
        if re.match(r"^\([A-Za-z]+\).+", item_id):
            qualified = item_id
        else:
            prefix = "T" if kind in TOOL_TYPES else TYPE_PREFIXES.get(kind)
            if kind in {"Object", "Chest"}:
                prefix = "BC" if _text(node, "bigCraftable") == "true" else "O"
            if prefix:
                qualified = f"({prefix}){item_id}"
    return {"name": _text(node, "name"), "item_id": item_id,
            "qualified_item_id": qualified, "type": kind,
            "quality": _integer(_text(node, "quality")), "quantity": quantity}


def _coordinates(node, path):
    return {"x": _integer(_text(node, path + "/X")), "y": _integer(_text(node, path + "/Y"))}


def _position_key(coords):
    return f"({coords['x']},{coords['y']})"


def _locations(root):
    """Visit saved locations and building interiors without a broad descendant scan."""
    def visit(node, key):
        yield node, key
        for index, building in enumerate(node.findall("buildings/Building")):
            indoors = building.find("indoors")
            if indoors is None or indoors.get(XSI + "nil") == "true":
                continue
            wrapped = indoors.find("GameLocation")
            if wrapped is not None:
                indoors = wrapped
            name = _text(indoors, "uniqueName") or _text(indoors, "name") or "unnamed"
            tile = {"x": _integer(_text(building, "tileX")), "y": _integer(_text(building, "tileY"))}
            yield from visit(indoors, f"{key}/building[{index}]@{_position_key(tile)}/{name}")

    seen = {}
    for index, node in enumerate(root.findall("locations/GameLocation")):
        name = _text(node, "uniqueName") or _text(node, "name") or f"unnamed[{index}]"
        occurrence = seen.get(name, 0)
        seen[name] = occurrence + 1
        yield from visit(node, name if not occurrence else f"{name}[{occurrence}]")


def _rows(items, context):
    if items is None:
        return []
    rows = []
    for slot, node in enumerate(items):
        item = _item(node)
        if item is None:
            continue
        row = {**item, **context, "slot": slot}
        rows.append(row)
        if item["type"] == "FishingRod":
            for attachment_slot, attachment in enumerate(node.findall("attachments/*")):
                value = _item(attachment)
                if value is not None:
                    rows.append({**value, **context, "source": context["source"] + "_attachment", "slot": slot,
                                 "attachment_slot": attachment_slot,
                                 "parent_item": {key: item[key] for key in ("name", "item_id", "qualified_item_id")}})
    return rows


def _totals(rows):
    return {"total_quantity": sum(row["quantity"] for row in rows if row["quantity"] is not None),
            "quantity_complete": all(row["quantity"] is not None for row in rows)}


def _read_snapshot(slot):
    if not isinstance(slot, str) or not re.fullmatch(r"[A-Za-z0-9_]+", slot):
        raise ValueError("当前行程未指定可核对的存档。")
    path = Path.home() / ".config/StardewValley/Saves" / slot / slot
    with path.open("rb") as stream:
        before = os.fstat(stream.fileno())
        data = stream.read()
        after = os.fstat(stream.fileno())
    if (before.st_size, before.st_mtime_ns, before.st_ctime_ns) != (after.st_size, after.st_mtime_ns, after.st_ctime_ns):
        raise ValueError("存档在读取期间发生变化，请重试。")
    try:
        root = ET.fromstring(data)
    except ET.ParseError as exc:
        raise ValueError("存档 XML 无法解析。") from exc
    if root.tag != "SaveGame":
        raise ValueError("存档根节点须为 SaveGame。")
    metadata = {"source": "saved_file", "slot": slot,
                "saved_at_utc": datetime.fromtimestamp(after.st_mtime, timezone.utc).isoformat(),
                "year": _integer(_text(root, "year")), "season": _text(root, "currentSeason"),
                "day": _integer(_text(root, "dayOfMonth"))}
    return root, metadata


def _inventory(root):
    backpack = _rows(root.find("player/items"), {"source": "backpack", "location": None,
                                               "container": "backpack", "coordinates": None})
    containers = []
    unsupported = 0
    for location, location_key in _locations(root):
        candidates = []
        for index, entry in enumerate(location.findall("objects/item")):
            node = entry.find("value/Object")
            if node is None or _type(node) != "Chest" or _text(node, "playerChest") != "true":
                continue
            coordinates = _coordinates(entry, "key/Vector2")
            if None in coordinates.values():
                coordinates = _coordinates(node, "tileLocation")
            suffix = _position_key(coordinates) if None not in coordinates.values() else f"unknown[{index}]"
            kind = "fridge" if _text(node, "fridge") == "true" else "chest"
            candidates.append((node, kind, coordinates, f"{location_key}/{kind}@{suffix}"))
        fridge = location.find("fridge")
        if fridge is not None and _rows(fridge.find("items"), {"source": "storage"}):
            coordinates = _coordinates(location, "fridgePosition")
            if (_text(fridge, "fridge") == "true"
                    or (None not in coordinates.values() and any(coordinates.values()))):
                candidates.append((fridge, "fridge", coordinates, f"{location_key}/fridge"))
        for node, kind, coordinates, key in candidates:
            special = _text(node, "specialChestType")
            global_id = _text(node, "globalInventoryId/string") or _text(node, "globalInventoryId")
            # Junimo and other special/global inventories may alias one shared pool.
            # Exclude them instead of reporting duplicate or incomplete quantities.
            if special not in (None, "None", "0", "BigChest") or global_id or any(len(child) for child in node.findall("separateWalletItems/*")):
                unsupported += 1
                continue
            context = {"source": "storage", "location": location_key, "container": key, "coordinates": coordinates}
            rows = _rows(node.find("items"), context)
            containers.append({"container": key, "kind": kind, "name": _text(node, "name"),
                               "location": location_key, "location_name": _text(location, "name"),
                               "coordinates": coordinates, "total": len(rows), **_totals(rows), "items": rows})
    return backpack, containers, unsupported


def _validate(name, arguments):
    if not isinstance(name, str) or name not in INVENTORY_TOOL_NAMES:
        raise ValueError("未知库存查询工具。")
    if not isinstance(arguments, dict):
        raise ValueError("arguments 须为对象。")
    allowed = {"item", "scope", "offset", "limit"} if name == "find_items" else {"location", "container", "offset", "limit"}
    if set(arguments) - allowed:
        raise ValueError("库存查询包含未知参数。")
    args = {"offset": 0, "limit": 20, **arguments}
    if type(args["offset"]) is not int or args["offset"] < 0:
        raise ValueError("offset 须为非负整数。")
    if type(args["limit"]) is not int or not 1 <= args["limit"] <= MAX_LIMIT:
        raise ValueError(f"limit 须为 1–{MAX_LIMIT} 的整数。")
    if name == "find_items":
        item = args.get("item")
        if not isinstance(item, str) or not item.strip() or len(item) > 200:
            raise ValueError("item 须为非空名称或ID，最长200字符。")
        args["item"] = item.strip()
        args["scope"] = args.get("scope", "all")
        if args["scope"] not in ("all", "backpack", "storage"):
            raise ValueError("scope 须为 all、backpack 或 storage。")
    else:
        for key, maximum in (("location", 500), ("container", 1000)):
            value = args.get(key)
            if value is not None and (not isinstance(value, str) or not value.strip() or len(value) > maximum):
                raise ValueError(f"{key} 须为非空字符串或 null。")
            if value is not None:
                args[key] = value.strip()
    return args


def _page(rows, offset, limit):
    page = rows[offset:offset + limit]
    return page, offset + len(page) if offset + len(page) < len(rows) else None


def query_inventory(slot, name, arguments):
    """Validate a tool call, read exactly one file snapshot, return JSON data."""
    args = _validate(name, arguments)
    root, metadata = _read_snapshot(slot)
    backpack, containers, unsupported = _inventory(root)
    metadata["coverage"] = {
        "note": "仅最近落盘存档：主玩家背包及鱼竿附件、放置玩家箱子及可用非空冰箱（含建筑室内）；不含实时状态、其他玩家背包、机器产物、特殊共享库存。",
        "unsupported_containers": unsupported,
    }
    if name == "find_items":
        query = args["item"]
        target = ALIASES.get(query, query)
        rows = (backpack if args["scope"] in ("all", "backpack") else []) + (
            [row for container in containers for row in container["items"]] if args["scope"] in ("all", "storage") else [])
        matches = [row for row in rows if target in (row["item_id"], row["qualified_item_id"])
                   or (row["name"] is not None and target.casefold() == row["name"].casefold())]
        page, next_offset = _page(matches, args["offset"], args["limit"])
        return {**metadata, "item": query, "scope": args["scope"], "matched_by": "alias" if query in ALIASES else "normalized_name_or_exact_id",
                "resolved_item": target, "total": len(matches), **_totals(matches), "items": page, "next_offset": next_offset}
    if args.get("container") == "backpack":
        if args.get("location") is not None:
            raise ValueError("backpack 不属于储物地点，请省略 location。")
        page, next_offset = _page(backpack, args["offset"], args["limit"])
        return {**metadata, "container": "backpack", "kind": "backpack", "location": None,
                "total": len(backpack), **_totals(backpack), "items": page, "next_offset": next_offset}
    selected = [container for container in containers if args.get("location") is None
                or args["location"] in (container["location"], container["location_name"])]
    key = args.get("container")
    if key is not None:
        selected = [container for container in selected if container["container"] == key]
        if not selected:
            raise ValueError("未找到该容器；请使用 list_storage 返回的完整 container 键，并核对 location。")
        container = selected[0]
        rows = container["items"]
        page, next_offset = _page(rows, args["offset"], args["limit"])
        return {**metadata, **{key: value for key, value in container.items() if key != "items"},
                "items": page, "next_offset": next_offset}
    page, next_offset = _page(selected, args["offset"], args["limit"])
    all_rows = [row for container in selected for row in container["items"]]
    return {**metadata, "location": args.get("location"), "total": len(selected), **_totals(all_rows),
            "containers": [{key: value for key, value in container.items() if key != "items"} for container in page],
            "next_offset": next_offset}
