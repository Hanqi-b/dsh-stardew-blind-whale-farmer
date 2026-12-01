import json
from pathlib import Path
import re
import sys
from xml.etree import ElementTree as ET

from daily_journal import parse_day
from saved_inventory import INVENTORY_TOOLS, INVENTORY_TOOL_NAMES, query_inventory


MINING_TOOLS = {"explore_mine", "enter_mine", "mine", "leave_mine", "explore_skull_cavern", "explore_volcano", "retreat_mine"}
MINE_LOCATION = re.compile(r"(?:Mine|SkullCave|UndergroundMine\d+|VolcanoDungeon\d*|Caldera)")
MINE_ARRIVAL = re.compile(rf"^成功：已到达 {MINE_LOCATION.pattern}(?=[，。\s]|$)")
MINE_STOP = re.compile(rf"；停在 (?:{MINE_LOCATION.pattern}|(?:骷髅洞穴|火山)?第 \d+ 层)(?=[；。\s]|$)")

REVIEW_TOPICS = (
    ("agriculture", "农场与体力", {"water_crops", "plant_seeds", "harvest_crops", "clear_area", "fell_trees", "use_tool", "eat", "prepare_field", "sleep", "care_animals", "cut_hay"},
     r"浇|种子|播种|耕|作物|收获|收割|清障|砍树|体力|进食|吃掉|食物|农田"),
    ("economy", "经营与支出", {"buy", "sell", "upgrade_tool", "upgrade_backpack", "build", "craft", "eat", "buy_animal", "prepare_fishing"},
     r"购买|买了|买入|卖出|出售|支出|花费|扣减|消耗|余额|现金|金币|背包升级|制作耗材"),
    ("mining", "下矿与撤退", MINING_TOOLS,
     r"矿洞|下矿|采矿|矿层|电梯|撤退|撤离|回城|骷髅洞|火山"),
)


def receipt_topics(row):
    """Route evidence, without deciding whether an objective succeeded."""
    tool = row.get("tool", "")
    effects = row.get("action_effects", [])
    if isinstance(effects, dict):
        effects = [effects]
    effects = [effect for effect in effects if isinstance(effect, dict)] if isinstance(effects, list) else []
    tools = {tool, *(effect.get("tool", "") for effect in effects)}
    text = str(row.get("text", ""))
    topics = {key for key, _, names, pattern in REVIEW_TOPICS
              if key != "mining" and (tools & names or re.search(pattern, text))}
    state = row.get("state")
    locations = [effect.get("location") for effect in effects]
    if isinstance(state, dict):
        locations.append(state.get("location"))
    if (any(MINE_LOCATION.fullmatch(location) for location in locations if isinstance(location, str))
            or (tool == "travel_to" and MINE_ARRIVAL.match(text))
            or (tool in MINING_TOOLS
                and (row.get("outcome") == "true" or (not row.get("outcome") and text.startswith("成功："))
                     or MINE_STOP.search(text)))):
        topics.add("mining")
    if any(effect.get("gold_debits") or effect.get("consumed") for effect in effects):
        topics.add("economy")
    if any(type(effect.get("stamina_before")) in (int, float) and type(effect.get("stamina_after")) in (int, float)
           and effect["stamina_before"] != effect["stamina_after"] for effect in effects):
        topics.add("agriculture")
    if isinstance(state, dict) and any(state.get(key) is not None for key in ("stamina", "energy", "dry_crops")):
        topics.add("agriculture")
    return topics


def compact_receipt(row):
    result = {key: row[key] for key in ("tool", "event", "outcome", "day", "action_id") if key in row}
    if "text" in row:
        result["text"] = str(row["text"])[:900]
        if len(str(row["text"])) > 900:
            result["text_truncated"] = True
    if isinstance(row.get("state"), dict):
        result["state"] = {key: value for key, value in row["state"].items()
                           if key not in ("text", "inventory") and isinstance(value, (str, int, float, bool, type(None)))}
    effects = row.get("action_effects", [])
    if isinstance(effects, dict):
        effects = [effects]
    if isinstance(effects, list) and effects:
        # The full receipt remains available with compact=false and a specific tool.
        encoded = json.dumps(effects, ensure_ascii=False)
        result["action_effects_excerpt"] = encoded[:1400]
        result["effects_truncated"] = len(encoded) > 1400
        resources = [{key: effect[key] for key in ("tool", "time", "location", "stamina_before", "stamina_after", "health_before", "health_after")
                      if key in effect} for effect in effects if isinstance(effect, dict)]
        result["resources"] = resources[:4]
    return result


OFFSET = {"type": "integer", "minimum": 0}
TOOLS = [
    {
        "name": "read_saved_state",
        "description": "只读当前农场最近一次落盘的全局游戏存档。省略 path 看日期、现金、背包容量、矿洞及可查字段。"
                       "path 是相对 SaveGame 根节点的 XML 路径，例如 player/items/*、player/questLog/*、"
                       "locations/GameLocation[name='Farm']/terrainFeatures/item/value/TerrainFeature[crop]、"
                       ".//Object[items]/items 或 locations/GameLocation[name='CommunityCenter']/bundles/item。"
                       "用 offset 翻页；truncated_offsets 标出的节点请用更具体的子路径读取。"
                       "白天未落盘的动作请查回执。",
        "inputSchema": {"type": "object", "properties": {"path": {"type": "string"}, "offset": OFFSET},
                        "additionalProperties": False},
    },
    {
        "name": "read_day_receipts",
        "description": "按游戏日和 tool 定点读取真实操作回执，例如 explore_mine、buy、water_crops。默认给压缩证据；只在缺关键事实时翻页。完整单工具证据用 compact=false、limit=1。",
        "inputSchema": {"type": "object", "properties": {"day": {"type": "string"}, "tool": {"type": "string"},
                                                        "offset": OFFSET, "compact": {"type": "boolean"},
                                                        "limit": {"type": "integer", "minimum": 1, "maximum": 8}},
                        "required": ["day"], "additionalProperties": False},
    },
]


def saved_state(slot, path=None, offset=0):
    if not re.fullmatch(r"[A-Za-z0-9_]+", slot):
        raise ValueError("当前行程未指定可核对的存档。")
    save = Path.home() / ".config/StardewValley/Saves" / slot / slot
    root = ET.parse(save).getroot()
    if path is not None:
        if not isinstance(path, str) or not path.strip() or len(path) > 400 or path.startswith("/"):
            raise ValueError("请提供相对 SaveGame 根节点的 XML 路径。")
        matches = root.findall(path)
        values = [ET.tostring(element, encoding="unicode").strip() for element in matches[offset:offset + 8]]
        return {"path": path, "total": len(matches), "next_offset": offset + len(values)
                if offset + len(values) < len(matches) else None,
                "nodes": [value[:1800] for value in values],
                "truncated_offsets": [offset + index for index, value in enumerate(values) if len(value) > 1800]}
    deepest = root.findtext("mine_lowestLevelReached")
    return {"slot": slot, "year": root.findtext("year"), "season": root.findtext("currentSeason"),
            "day": root.findtext("dayOfMonth"), "cash": root.findtext("player/money"),
            "backpack_capacity": root.findtext("player/maxItems"),
            "deepest_mine_floor": int(deepest) if deepest is not None else None,
            "highest_mine_elevator": min(int(deepest), 120) // 5 * 5 if deepest is not None else None,
            "locations": [node.text for node in root.findall("locations/GameLocation/name")],
            "available_root_fields": list(dict.fromkeys(node.tag for node in root))}


def day_receipts(current_run, day, tool=None, offset=0, compact=True, limit=4):
    parse_day(day)
    if type(compact) is not bool or type(limit) is not int or not 1 <= limit <= 8:
        raise ValueError("compact 须为布尔值，limit 须为 1–8。")
    file = current_run / f"{day}.jsonl"
    if not file.is_file():
        files = current_run.parent.glob(f"*/{day}.jsonl")
        file = max(files, key=lambda entry: entry.stat().st_mtime, default=None)
    if file is None:
        return {"day": day, "records": [], "next_offset": None, "note": "没有这一天的回执。"}
    rows = []
    with file.open(encoding="utf-8") as stream:
        for line in stream:
            try:
                record = json.loads(line)
            except json.JSONDecodeError:
                continue  # 游戏执行期间，最后一条回执可能仍在写入。
            if not isinstance(record, dict):
                continue
            effects = record.get("action_effects", [])
            if isinstance(effects, dict):
                effects = [effects]
            effect_match = isinstance(effects, list) and any(isinstance(effect, dict) and effect.get("tool") == tool for effect in effects)
            if not tool or record.get("tool") == tool or record.get("event") == tool or effect_match:
                rows.append(record)
    page = rows[offset:offset + limit]
    return {"day": day, "tool": tool, "total": len(rows), "records": [compact_receipt(row) for row in page] if compact else page,
            "next_offset": offset + len(page) if offset + len(page) < len(rows) else None}


def serve(slot, current_run, max_queries=None):
    queries = 0
    for line in sys.stdin:
        try:
            message = json.loads(line)
        except json.JSONDecodeError:
            continue
        if not isinstance(message, dict) or "id" not in message:
            continue
        method = message.get("method")
        response = {"jsonrpc": "2.0", "id": message["id"]}
        if method == "initialize":
            response["result"] = {"protocolVersion": message.get("params", {}).get("protocolVersion", "2024-11-05"),
                                  "capabilities": {"tools": {}},
                                  "serverInfo": {"name": "stardew-observation", "version": "1.0"}}
        elif method == "tools/list":
            response["result"] = {"tools": TOOLS + INVENTORY_TOOLS if slot else TOOLS}
        elif method == "tools/call":
            try:
                params = message["params"]
                args = params.get("arguments", {})
                if max_queries is not None and queries >= max_queries:
                    raise ValueError("本段只读查询预算已用完；请根据日记和现有证据给出结论，缺失事实标为未知。")
                queries += 1
                offset = args.get("offset", 0)
                if type(offset) is not int or offset < 0:
                    raise ValueError("offset 须为非负整数。")
                if params["name"] == "read_saved_state":
                    data = saved_state(slot, **args)
                elif params["name"] == "read_day_receipts":
                    data = day_receipts(current_run, **args)
                elif params["name"] in INVENTORY_TOOL_NAMES:
                    data = query_inventory(slot, params["name"], args)
                else:
                    raise ValueError("指挥 agent 只能调用存档和回执的只读工具。")
                response["result"] = {"content": [{"type": "text", "text": json.dumps(data, ensure_ascii=False)}]}
            except (OSError, ValueError, SyntaxError, TypeError, KeyError, AttributeError) as exc:
                response["result"] = {"content": [{"type": "text", "text": str(exc)}], "isError": True}
        elif method == "ping":
            response["result"] = {}
        else:
            response["error"] = {"code": -32601, "message": "未知方法"}
        print(json.dumps(response, ensure_ascii=False), flush=True)


if __name__ == "__main__":
    serve(sys.argv[1], Path(sys.argv[2]), int(sys.argv[3]) if len(sys.argv) > 3 else None)
