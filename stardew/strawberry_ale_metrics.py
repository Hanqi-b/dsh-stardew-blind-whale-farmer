"""Read-only final accounting for the first-year strawberry / Pale Ale run.

Saved money is authoritative. Receipts prove collections and sales, never an
exact production total: older effects omit collection text, and interact can
collect a machine without identifying it. No game connection or writes occur.
"""

from datetime import datetime, timezone
import os
from pathlib import Path
import re
from xml.etree import ElementTree as ET

from daily_journal import parse_day, read_receipts, shift
import saved_inventory
from strawberry_ale_route import SPRING_FESTIVAL, SPRING_REVIEW, STRAWBERRY_TARGET


CUTOFF_DAY = "第1年秋1日"
HOPS, PALE_ALE, KEG = "(O)304", "(O)303", "(BC)12"
HOPS_STARTER = "(O)302"
STRAWBERRY_SEEDS, STRAWBERRY = "(O)745", "(O)400"
INVENTORIES = {"items", "Items", "globalInventories", "separateWalletItems",
               "shippingBin", "returnedDonations", "lostAndFoundItems"}
HISTORY = {"lastInputItem", "lastOutputItem", "lastItemShipped"}
TRACKED_TOOLS = {"collect_machines", "interact", "sell", "ship_items"}
ALE_NAME = r"(?:淡啤酒|Pale Ale)"
ALE_GAINS = re.compile(rf"(?:^|、)\s*{ALE_NAME}(?:（(?:银星|金星|铱星)）)?[x×](\d+)(?=[、\s（]|$)")


def _read_save(path):
    with Path(path).open("rb") as stream:
        before = os.fstat(stream.fileno())
        data = stream.read()
        after = os.fstat(stream.fileno())
    if (before.st_size, before.st_mtime_ns, before.st_ctime_ns) != (
            after.st_size, after.st_mtime_ns, after.st_ctime_ns):
        raise ValueError("统计期间存档发生变化，请重试。")
    try:
        root = ET.fromstring(data)
    except ET.ParseError as error:
        raise ValueError("统计存档 XML 无法解析。") from error
    if root.tag != "SaveGame":
        raise ValueError("统计存档根节点须为 SaveGame。")
    return root, datetime.fromtimestamp(after.st_mtime, timezone.utc).isoformat()


def _stock(root, item_ids=(HOPS, PALE_ALE, KEG)):
    """Visit actual inventory item instances, including nested/shared inventories.

    Unlike the paginated inventory tool this also visits other players and
    serialized global/separate-wallet pools. Last-input records are recipes or
    history, not additional stock. Machine heldObject is accounted separately.
    """
    result = {item_id: [] for item_id in item_ids}
    unknown_quantities = []

    def visit(node, path, inventory=False):
        if node.tag in HISTORY or node.tag == "heldObject":
            return
        inventory = inventory or node.tag in INVENTORIES
        item = saved_inventory._item(node) if inventory else None
        if item and item["qualified_item_id"] in result:
            entry = {"path": path, "quantity": item["quantity"]}
            if item["quantity"] is None:
                unknown_quantities.append(entry)
            else:
                result[item["qualified_item_id"]].append(entry)
        for index, child in enumerate(node):
            visit(child, f"{path}/{child.tag}[{index}]", inventory)

    visit(root, "SaveGame")
    return result, unknown_quantities


def _machines(root):
    machines = []
    for location, key in saved_inventory._locations(root):
        for entry in location.findall("objects/item"):
            node = entry.find("value/Object")
            if node is None:
                continue
            item = saved_inventory._item(node)
            if not item or item["qualified_item_id"] != KEG:
                continue
            held = node.find("heldObject")
            if held is not None and held.find("Object") is not None:
                held = held.find("Object")
            product = saved_inventory._item(held) if held is not None else None
            minutes = saved_inventory._integer(node.findtext("minutesUntilReady"))
            # NetRef<Object> can serialize its fields directly in heldObject,
            # without the xsi:type that the generic inventory reader needs.
            ale = product is not None and (product["qualified_item_id"] == PALE_ALE
                                          or product["item_id"] in ("303", PALE_ALE))
            machines.append({"location": key,
                             "coordinates": saved_inventory._coordinates(entry, "key/Vector2"),
                             "pale_ale_in_progress": ale and minutes is not None and minutes > 0,
                             "pale_ale_ready": ale and (node.findtext("readyForHarvest") == "true"
                                                       or minutes == 0),
                             "minutes_until_ready": minutes})
    return machines


def _saved_day(root):
    year = saved_inventory._integer(root.findtext("year"))
    season = root.findtext("currentSeason")
    number = saved_inventory._integer(root.findtext("dayOfMonth"))
    seasons = {"spring": "春", "summer": "夏", "fall": "秋", "winter": "冬"}
    if year is None or number is None or season not in seasons:
        raise ValueError("存档缺少可核实的游戏日期。")
    day = f"第{year}年{seasons[season]}{number}日"
    parse_day(day)
    return day


def keg_checkpoint(save_path, day):
    root, _ = _read_save(save_path)
    if _saved_day(root) != day:
        raise ValueError(f"未找到 {day} 的小桶存档快照。")
    machines = _machines(root)
    return {"placed": len(machines), "ready": sum(entry["pale_ale_ready"] for entry in machines)}


def _farm_crops(root, seed_id, harvest_id):
    farm = next((location for location in root.findall("locations/GameLocation") if location.findtext("name") == "Farm"), None)
    if farm is None:
        raise ValueError("存档缺少农场数据，无法验收播种。")
    crops = farm.findall("terrainFeatures/item/value/TerrainFeature/crop")
    seed_id = seed_id.removeprefix("(O)")
    harvest_id = harvest_id.removeprefix("(O)")
    return [crop for crop in crops if crop.findtext("dead") != "true"
            and (crop.findtext("netSeedIndex", "").removeprefix("(O)") == seed_id
                 or crop.findtext("indexOfHarvest", "").removeprefix("(O)") == harvest_id)]


def _farm_crop_count(root, seed_id, harvest_id):
    return len(_farm_crops(root, seed_id, harvest_id))


def summer_first_day_planting(save_path, receipt_path):
    root, _ = _read_save(save_path)
    if _saved_day(root) != "第1年夏2日":
        raise ValueError("首日播种验收需要夏 2 日晨的存档。")
    bought = 0
    seen = set()
    receipts = read_receipts(receipt_path)
    for row in receipts:
        if row.get("tool") != "buy" or row.get("outcome") != "true":
            continue
        match = re.match(r"^成功：买了 (\d+) 个 啤酒花种子(?:[，。]|$)", row.get("text") or "")
        identity = row.get("action_id")
        if match and (not identity or identity not in seen):
            bought += int(match[1])
            if identity:
                seen.add(identity)
    crops = _farm_crops(root, HOPS_STARTER, HOPS)
    planted = len(crops)
    # New hops start in phase zero on Summer 1 and advance only if watered.
    watered = sum(any((saved_inventory._integer(crop.findtext(tag)) or 0) > 0
                      for tag in ("currentPhase", "dayOfCurrentPhase")) for crop in crops)
    stock, unknown = _stock(root, (HOPS_STARTER,))
    unplanted = sum(row["quantity"] for row in stock[HOPS_STARTER])
    return {"bought": bought, "planted": planted, "unplanted": unplanted, "watered_first_day": watered,
            "layout_script_used": any(row.get("tool") == "plan_hops_layout" and row.get("outcome") == "true"
                                      for row in receipts),
            "passed": bought > 0 and planted >= bought and unplanted == 0 and not unknown}


def _actions(receipts_dir, start, end, *, tools=TRACKED_TOOLS):
    """Merge a transport receipt and repeated action_effects by both IDs.

    Merge before parsing so an indirect effect without text cannot hide a
    later direct receipt. Anonymous records cannot be deduplicated safely.
    """
    groups, aliases = [], {}
    anonymous = malformed = 0
    receipt_days = set()
    for path in sorted(Path(receipts_dir).glob("*.jsonl")):
        try:
            parse_day(path.stem)
        except ValueError:
            continue  # Communication logs are not game action receipts.
        if not start <= parse_day(path.stem) < end:
            continue
        receipt_days.add(path.stem)
        for row in read_receipts(path):
            effects = row.get("action_effects", [])
            if isinstance(effects, dict):
                effects = [effects]
            if not isinstance(effects, list):
                effects = []
            effects = [effect for effect in effects if isinstance(effect, dict)]
            matching = [effect for effect in effects if effect.get("tool") == row.get("tool")]
            candidates = [(effect, False) for effect in effects]
            if not matching:
                candidates.append((row, True))
            for action, direct in candidates:
                tool = action.get("tool")
                if tool not in tools:
                    continue
                day = action.get("day", row.get("day", path.stem))
                try:
                    stamp = parse_day(day)
                except (ValueError, TypeError):
                    malformed += 1
                    continue
                if not start <= stamp < end:
                    continue
                primary = direct or (tool == row.get("tool") and len(matching) == 1)
                identities = [action.get("action_id")]
                if primary:
                    identities.append(row.get("action_id"))
                identities = {identity for identity in identities if isinstance(identity, str) and identity}
                if not identities:
                    anonymous += 1
                    continue
                existing = {aliases[identity] for identity in identities if identity in aliases}
                index = min(existing) if existing else len(groups)
                if not existing:
                    groups.append({"ids": set(), "versions": []})
                group = groups[index]
                for other in existing - {index}:
                    group["ids"].update(groups[other]["ids"])
                    group["versions"].extend(groups[other]["versions"])
                    groups[other] = None
                group["ids"].update(identities)
                for identity in group["ids"]:
                    aliases[identity] = index
                text = action.get("text")
                if not isinstance(text, str) and primary:
                    text = row.get("text")
                if not text and row.get("tool") == "get_state" and isinstance(row.get("text"), str):
                    late = re.search(rf"^【上一个动作的结果】{re.escape(tool)}（\d\d:\d\d:\d\d 做完）：(.+)$",
                                     row["text"], re.MULTILINE)
                    if late:
                        text = late[1]
                group["versions"].append({**action, "tool": tool, "day": day,
                                          "text": text if isinstance(text, str) else ""})
    return [group for group in groups if group], receipt_days, anonymous, malformed


def strawberry_festival_planting(save_path, receipts_dir):
    root, _ = _read_save(save_path)
    if _saved_day(root) != SPRING_REVIEW:
        raise ValueError("草莓验收需要春 14 日晨的存档。")
    groups, receipt_days, _, _ = _actions(receipts_dir, parse_day(SPRING_FESTIVAL), parse_day(SPRING_REVIEW),
                                          tools={"buy"})
    pattern = re.compile(r"^成功：买了 (\d+) 个 (?:草莓种子|Strawberry Seeds)(?:[，。]|$)")
    bought = 0
    for group in groups:
        for action in group["versions"]:
            match = pattern.match(action["text"])
            if match:
                bought += int(match[1])
                break
    planted = _farm_crop_count(root, STRAWBERRY_SEEDS, STRAWBERRY)
    stock, unknown = _stock(root, (STRAWBERRY_SEEDS,))
    unplanted = sum(row["quantity"] for row in stock[STRAWBERRY_SEEDS])
    return {"day": SPRING_REVIEW, "hour": "06:00", "target": STRAWBERRY_TARGET,
            "bought": bought, "planted": planted, "unplanted": unplanted,
            "receipt_present": SPRING_FESTIVAL in receipt_days,
            "purchases_reconciled": bought > 0 and bought == planted + unplanted and not unknown}


def _receipt_metrics(receipts_dir, start_day, end_day):
    start, end = parse_day(start_day), parse_day(end_day)
    groups, present, anonymous, malformed = _actions(receipts_dir, start, end)
    daily = {}
    day = start_day
    while parse_day(day) < end:
        daily[day] = {"day": day, "collected": 0, "sold": 0, "shipped": 0,
                      "direct_sales_gold": 0, "direct_sales_credited_gold": 0,
                      "shipping_estimated_gold": 0, "receipts_present": day in present}
        day = shift(day, 1)
    missing_text = ambiguous_interactions = 0
    events = []
    for group in groups:
        # One group is one action; parse only one version even when both the
        # result and its inventory-gain appendix repeat the same quantity.
        versions = sorted(group["versions"], key=lambda item: len(item["text"]), reverse=True)
        matched = False
        for action in versions:
            text, tool = action["text"], action["tool"]
            first = text.split("\n", 1)[0]
            target = daily[action["day"]]
            collected = re.match(r"^成功：收了 \d+ 台机器：(.+)$", first) if tool == "collect_machines" else None
            sale = re.match(rf"^成功：卖出 (\d+) 个 {ALE_NAME}(?:（[^）]*）)?，得到 (\d+)g", first) if tool == "sell" else None
            shipment = re.match(rf"^成功：已把 (\d+) 个 {ALE_NAME} 放进出货箱（预计今晚结算约 (\d+)g）", first) if tool == "ship_items" else None
            if collected:
                quantity = sum(int(value) for value in ALE_GAINS.findall(collected[1]))
                target["collected"] += quantity
                if quantity:
                    events.append({"day": action["day"], "tool": tool, "quantity": quantity,
                                   "action_ids": sorted(group["ids"])})
                matched = True
            elif sale:
                quantity, gold = map(int, sale.groups())
                target["sold"] += quantity
                target["direct_sales_gold"] += gold
                # A recorded cash delta confirms actual credit for this action.
                balances = {(version["cash_before"], version["cash_after"]) for version in versions
                            if type(version.get("cash_before")) is int and type(version.get("cash_after")) is int}
                if len(balances) == 1 and next(iter(balances))[1] - next(iter(balances))[0] == gold:
                    target["direct_sales_credited_gold"] += gold
                matched = True
            elif shipment:
                quantity, gold = map(int, shipment.groups())
                target["shipped"] += quantity
                target["shipping_estimated_gold"] += gold
                matched = True
            if matched:
                break
        if not matched and all(action["tool"] == "collect_machines" and not action["text"] for action in versions):
            missing_text += 1
        if any(action["tool"] == "interact" and re.search(rf"这次拿到了：[^\n]*{ALE_NAME}", action["text"])
               for action in versions):
            ambiguous_interactions += 1
    return list(daily.values()), events, {"anonymous_actions_omitted": anonymous,
                                         "malformed_action_dates": malformed,
                                         "collection_actions_without_text": missing_text,
                                         "ambiguous_interact_gains_omitted": ambiguous_interactions}


def summarize(save_path, receipts_dir, progress):
    """Return JSON-serializable metrics and a short Chinese ``report_text``.

    The caller must invoke at the cutoff after saving. ``at_cutoff`` is false
    for another saved date; this module never substitutes an older balance.
    ``progress`` may contain start_day and starting_cash. Counts refer only to
    this campaign's receipts, while totalMoneyEarned is the farmer's lifetime
    game counter (equal to the run's total when the run began on a new save).
    """
    root, saved_at = _read_save(save_path)
    saved_day = _saved_day(root)
    start_day = progress.get("start_day", "第1年春1日")
    if parse_day(start_day) >= parse_day(CUTOFF_DAY):
        raise ValueError("草莓→淡啤酒行程开始日期须早于第1年秋1日。")
    stock, unknown = _stock(root)
    quantities = {key: sum(row["quantity"] for row in rows) for key, rows in stock.items()}
    machines = _machines(root)
    daily, events, coverage = _receipt_metrics(receipts_dir, start_day, CUTOFF_DAY)
    dawn = progress.get("keg_checkpoints", {})
    for row in daily:
        opening = dawn.get(row["day"])
        closing = dawn.get(shift(row["day"], 1))
        row["kegs_at_next_dawn"] = closing["placed"] if closing else None
        row["produced_at_least"] = (max(0, row["collected"] + closing["ready"] - opening["ready"])
                                    if opening is not None and closing is not None else None)
    totals = {key: sum(row[key] for row in daily) for key in (
        "collected", "sold", "shipped", "direct_sales_gold", "direct_sales_credited_gold", "shipping_estimated_gold")}
    cash = saved_inventory._integer(root.findtext("player/money"))
    earned = saved_inventory._integer(root.findtext("player/totalMoneyEarned"))
    saved_time = root.findtext("timeOfDay")
    if saved_time is None:
        saved_hour = "06:00"
    elif re.fullmatch(r"\d{3,4}", saved_time):
        saved_hour = f"{int(saved_time) // 100:02}:{int(saved_time) % 100:02}"
    else:
        saved_hour = saved_time
    coverage.update({"production_complete": False,
                     "production_basis": "仅去重后的 collect_machines 实际收取回执；零表示未确认，不证明当天没有产出。"
                                         "单次 interact、缺失/截断回执及未收取成品可能造成漏计。",
                     "missing_receipt_days": [row["day"] for row in daily if not row["receipts_present"]],
                     "inventory_unknown_quantities": unknown,
                     "inventory_basis": "全部已序列化 items/Items、共享/独立钱包库存、出货箱、失物与退捐库存；"
                                        "不计机器历史投料副本、机器产物、尚未保存的实时状态及未序列化库存。",
                     "income_basis": "主玩家存档 totalMoneyEarned（游戏累计收入）；并非净利润，未由物品售价估算。",
                     "shipping_credit": "投出货箱回执仅证明已投箱；预计结算价不计入已到账。累计到账以存档收入为准，无法按淡啤酒拆分。"})
    result = {"mode": "strawberry-ale", "cutoff_day": CUTOFF_DAY, "cutoff_hour": "06:00",
              "saved_day": saved_day, "saved_hour": saved_hour,
              "saved_hour_basis": "存档 timeOfDay；字段缺省时按游戏夜间存档的次晨 06:00 解释。",
              "saved_at_utc": saved_at, "at_cutoff": saved_day == CUTOFF_DAY and saved_hour == "06:00",
              "starting_cash": progress.get("starting_cash"), "cash": cash,
              "total_money_earned": earned, "unprocessed_hops": quantities[HOPS],
              "unprocessed_hops_locations": stock[HOPS], "pale_ale_in_inventory": quantities[PALE_ALE],
              "kegs": {"placed": len(machines), "in_inventory": quantities[KEG],
                       "total_owned": len(machines) + quantities[KEG],
                       "hop_batches_in_progress": sum(row["pale_ale_in_progress"] for row in machines),
                       "pale_ale_ready_machines": sum(row["pale_ale_ready"] for row in machines)},
              "pale_ale_daily": daily, "pale_ale_total": totals["collected"],
              "pale_ale_totals": totals, "production_events": events, "coverage": coverage}
    value = lambda amount: "未知" if amount is None else f"{amount:,}g"
    per_day = "、".join(f"{row['day']} {row['collected']}" for row in daily)
    summer_production = [row["produced_at_least"] for row in daily if parse_day(row["day"])[1] == 1
                         and row["produced_at_least"] is not None]
    result["report_text"] = (
        f"草莓→淡啤酒统计（存档：{saved_day} {saved_hour}；目标截止：{CUTOFF_DAY} 06:00）\n"
        f"游戏累计已入账收入：{value(earned)}；期末现金：{value(cash)}。\n"
        f"未加工啤酒花：{quantities[HOPS]} 个；已摆小桶：{len(machines)} 台，库存小桶：{quantities[KEG]} 台；"
        f"正在酿制：{result['kegs']['hop_batches_in_progress']} 批，待收成品：{result['kegs']['pale_ale_ready_machines']} 台。\n"
        f"淡啤酒已确认收取：{totals['collected']} 个（下界，可能漏计）；逐日确认收取：{per_day}。\n"
        f"夏季有 {len(summer_production)} 天具备两端小桶快照，按实际收取加待收变化计算，"
        f"这些天可核实的单日最高产量为 {max(summer_production) if summer_production else '未知'} 个。\n"
        f"回执确认商店卖出 {totals['sold']} 个，销售回执金额 {value(totals['direct_sales_gold'])}"
        f"（其中余额变动确认到账 {value(totals['direct_sales_credited_gold'])}）；"
        f"投出货箱 {totals['shipped']} 个（预计 {value(totals['shipping_estimated_gold'])}，不作为到账额）。\n"
        "逐日收取 0 表示未确认。小桶快照能补计隔夜待收成品，单次交互收取和缺失回执仍可能导致漏计。"
        "累计收入取自主玩家存档，含全部经营收入，不能拆成淡啤酒单项到账。")
    return result
