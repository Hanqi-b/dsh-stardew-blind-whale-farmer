import re

from daily_journal import DATE, parse_day


EVIDENCE_TYPES = ("cash", "capacity", "free_slots", "inventory", "purchase", "tool", "starter_seeds", "rod", "farm_chest", "water")
DEPENDENCIES = ("weather", "cash", "free_slots", "capacity", "rod", "dry_crops", "gift_pending", "farm_chests")
STATUS_LABELS = {"done": "已完成", "skip": "无需执行", "missed": "未完成", "unknown": "证据不足"}
ROD = re.compile(r"^(?:竹鱼竿|训练用鱼竿|训练鱼竿|玻璃纤维棒|玻璃纤维鱼竿|高级铱金鱼竿|铱金鱼竿|Bamboo Pole|Training Rod|Fiberglass Rod|(?:Advanced )?Iridium Rod)(?=$|[（( ])")


def snapshot(text):
    def match(pattern, source=text):
        result = re.search(pattern, source, re.MULTILINE)
        return result[1] if result else None

    stamp = re.search(rf"^时间：({DATE}) (\d{{2}}:\d{{2}})(\(次日\))?[^\n]*", text, re.MULTILINE)
    if not stamp:
        raise RuntimeError("无法从游戏状态确认当前日期")
    day, hour = stamp[1], stamp[5]
    parse_day(day)
    inventory_section = text.partition("## 背包")[2].split("\n## ", 1)[0]
    items = re.findall(r"^\d+: ([^\n]+)", inventory_section, re.MULTILINE)
    slots = re.search(r"^背包空位：\s*(\d+)\s*个.*?共\s*(\d+)\s*格", inventory_section, re.MULTILINE)
    location = match(r"^地点：([\w]+)")
    crops = text.partition("## 作物")[2].split("\n## ", 1)[0]
    dry = match(r"农场概况：共 \d+ 株作物，需浇水 (\d+)", crops)
    if dry is None and location == "Farm" and crops:
        dry = match(r"^需要浇水 (\d+) 株", crops) or "0"
    chests = text.partition("## 箱子")[2].split("\n## ", 1)[0]
    farm_chests = re.findall(r"^- Farm \((\d+,\d+)\)", chests, re.MULTILINE)
    cash = match(r"^金钱：(\d+)g")
    basic = text.partition("## 基本状态")[2].split("\n## ", 1)[0]
    return {"day": day, "hour": f"{24 + int(hour[:2])}{hour[2:]}" if stamp[6] else hour, "location": location,
            "cash": int(cash) if cash is not None else None,
            "free_slots": int(slots[1]) if slots else None, "capacity": int(slots[2]) if slots else None,
            "weather": match(r"，天气：([^，\n（]+)", stamp[0]),
            "forecast": match(r"，明天天气：([^，\n（]+)", stamp[0]),
            "dry_crops": int(dry) if dry is not None else None,
            "gift_pending": "未打开的礼物盒" in basic if basic else None,
            "rod": any(ROD.match(item) for item in items) if slots else None,
            "farm_chests": farm_chests if chests else None,
            "inventory": items, "text": text}


def audit_objective(item, opening, closing, receipts):
    spec = item["check"]
    kind, value = spec["kind"], spec.get("value")
    day = opening.get("day")
    actions = [row for row in receipts if "tool" in row]
    successes = [row for row in actions if row.get("outcome", "true") == "true"]
    checkpoints = [row for row in receipts if "state" in row and row["state"]["day"] == day]

    def result(status, detail):
        return {"goal": item["goal"], "required": item["required"], "check": spec,
                "status": status, "met": status in ("done", "skip"), "detail": detail}

    def action(tool, phrase):
        compact = re.sub(r"\s+", "", phrase)
        pattern = (r"(?<!\d)" if compact[:1].isdigit() else "") + re.escape(compact)
        if compact[-1:].isdigit():
            pattern += r"(?!\d)"
        match = re.compile(pattern)
        return next((row["text"].splitlines()[0][:150] for row in successes
                     if row["tool"] == tool and match.search(re.sub(r"\s+", "", row["text"]))), None)

    def threshold(actual, label):
        if actual is None:
            return result("unknown", f"没有{label}的确认读数")
        return result("done" if actual >= value else "missed", f"{label} {actual}，目标 {value}")

    if kind == "free_slots":
        reads = [row["state"]["free_slots"] for row in checkpoints if row.get("event") == "before_fish"]
        known = [count for count in reads if count is not None]
        if known and min(known) < value:
            return threshold(min(known), "开钓前最少空格")
        fish_calls = sum(row["tool"] == "fish" for row in actions)
        return threshold(min(known) if known and len(known) == len(reads) == fish_calls else None, "开钓前最少空格")
    if kind == "cash" and spec.get("at") == "by":
        readings = [opening, *(row["state"] for row in checkpoints)]
        observed = [s for s in readings if s.get("cash") is not None and s.get("hour", "99:99") <= item["by"]]
        hit = next((s for s in observed if s["cash"] >= value), None)
        if hit:
            return result("done", f"{hit['hour']} 现金 {hit['cash']}，目标 {value}")
        at_deadline = next((s["cash"] for s in reversed(observed) if s["hour"] == item["by"]), None)
        return threshold(at_deadline, f"截至 {item['by']} 现金")
    if kind in ("cash", "capacity"):
        return threshold(closing.get(kind), "存档现金" if kind == "cash" else "背包总格数")
    if kind == "inventory":
        present = any(value in entry for entry in closing.get("inventory", []))
        return result("done" if present else "missed" if closing.get("capacity") is not None else "unknown", f"次晨背包：{value}")
    if kind == "purchase":
        bought = {}
        uncertain = False
        for row in actions:
            if row["tool"] != "buy":
                continue
            outcome = row.get("outcome", "true")
            if outcome == "false":
                continue
            match = re.match(r"成功：买了 (\d+) 个 (.+?)，花费 ", row["text"])
            if outcome != "true" or match is None:
                uncertain = True
                continue
            count, name = match.groups()
            bought[name] = bought.get(name, 0) + int(count)
        detail = "购买回执 " + "、".join(f"{name} {bought.get(name, 0)}/{count}" for name, count in value.items())
        if all(bought.get(name, 0) >= count for name, count in value.items()):
            return result("done", detail)
        return result("unknown" if uncertain or not actions else "missed", detail)
    if kind == "tool":
        proof = action(spec["tool"], value)
        failed = (not any(row["tool"] == spec["tool"] for row in successes)
                  and any(row["tool"] == spec["tool"] and row.get("outcome") == "false" for row in actions))
        return result("done" if proof else "missed" if failed else "unknown", proof or f"缺少 {spec['tool']} 的匹配成功回执")
    if kind == "starter_seeds":
        proof = action("interact", "礼物盒，获得：防风草种子") or action("interact", "礼盒，获得：防风草种子")
        if proof:
            return result("done", proof)
        if opening.get("gift_pending") is False:
            return result("skip", "开局状态没有待开的礼物盒")
        return result("missed" if closing.get("gift_pending") else "unknown", "缺少开盒取种回执")
    if kind == "rod":
        if opening.get("rod"):
            return result("skip", "开局背包已有鱼竿")
        proof = action("fish", "鱼竿") or action("fish", "玻璃纤维棒")
        if closing.get("rod") or proof or any(row["state"].get("rod") for row in checkpoints):
            return result("done", proof or "背包确认有鱼竿")
        return result("unknown", "背包和作业回执未确认鱼竿")
    if kind == "farm_chest":
        target = value if value is not None else 1
        if opening.get("farm_chests") and len(opening["farm_chests"]) >= target:
            return result("skip", "开局农场已有足够的储物箱")
        if closing.get("farm_chests") and len(closing["farm_chests"]) >= target:
            return result("done", "存档农场有箱子：" + "、".join(closing["farm_chests"]))
        return result("unknown", "缺少箱子已放在农场的状态证据")
    if kind == "water":
        dry = opening.get("dry_crops")
        watering = None
        for row in receipts:
            state = row.get("state")
            if state and day == state["day"] and state.get("dry_crops") is not None:
                dry = state["dry_crops"]
            elif row.get("outcome", "true") == "true" and row.get("tool") == "plant_seeds":
                dry = None  # A reading taken before sowing cannot verify the new plants.
            elif row.get("outcome", "true") == "true" and row.get("tool") == "water_crops":
                remaining = re.search(r"还剩 (\d+) 株没浇", row["text"])
                if remaining:
                    dry = int(remaining[1])
                if re.search(r"浇了 [1-9]\d* 株", row["text"]):
                    watering = row["text"].splitlines()[0][:150]
        if dry == 0:
            return result("done", watering) if watering else result("skip", "当天状态显示需浇水 0 株")
        return result("missed", f"当天最后核对仍有 {dry} 株需浇水") if dry is not None else result("unknown", "缺少当日浇透或不用浇水的证据")
    raise ValueError(f"未知验收方式 {kind}")
