import json
import os
from pathlib import Path
import re
from tempfile import NamedTemporaryFile


JOURNAL = Path(os.environ.get("STARDEW_JOURNAL_DIR", Path(__file__).resolve().with_name("日记")))
SKILL = Path(__file__).resolve().parents[1] / ".claude/skills/stardew-daily"
SEASONS = "春夏秋冬"
DATE = r"第([1-9]\d*)年([春夏秋冬])([1-9]\d*)日"
TITLES = {"goals": "今日目标", "regrets": "昨日遗憾"}
MISSING_REVIEW = "这一天没有可核实的 agent 回顾。"
NONSPENDING_TOOLS = {"get_state", "get_guide", "craft_plan", "gift_info", "bundle_info", "list_chests",
                     "list_machines", "map_info", "museum_info", "storage_info", "toggle_ai", "load_save",
                     "cancel_action", "play_for", "update_notes", "reserve_items"}


def parse_day(day):
    match = re.fullmatch(DATE, day)
    if not match or int(match[3]) > 28:
        raise ValueError(f"游戏日期格式异常（{day}）")
    return int(match[1]), SEASONS.index(match[2]), int(match[3])


def shift(day, delta):
    year, season, number = parse_day(day)
    index = ((year - 1) * 4 + season) * 28 + number - 1 + delta
    if index < 0:
        return None
    year, rest = divmod(index, 112)
    season, number = divmod(rest, 28)
    return f"第{year + 1}年{SEASONS[season]}{number + 1}日"


def route_for(day, *, completed_goals=None, include_rules=True):
    year, season, number = parse_day(day)
    if year != 1:
        return "", ""
    guide = (SKILL / "references/前30日与第一年路线.md").read_text(encoding="utf-8")
    rules = guide.split("## 执行顺序\n", 1)[1].split("\n## ", 1)[0]
    rules = re.sub(r"\s*\[[^]\n]+\]\(https?://[^)]+\)(?:\s*·)?", "", rules)
    season_name = SEASONS[season]
    season_section = guide.split(f"### {season_name}\n", 1)[1].split("\n### ", 1)[0]
    targets = []
    for line in season_section.splitlines():
        if not line.startswith("- "):
            continue
        goal = re.search(r"\s*<!-- goal:([a-z0-9_]+) -->$", line)
        if goal:
            if completed_goals is not None and goal[1] in completed_goals:
                continue
            line = line[:goal.start()]
        targets.append(line)
    tasks = next((line.split("** ", 1)[1] for line in guide.splitlines()
                  if line.startswith(f"- **{season_name}{number}日** ")), "")
    label = "目标" if completed_goals is None else "未完成或待核目标"
    headings = f"## {season_name}季{label}\n\n"
    body = "\n".join(targets) or "已确认本季列出的目标全部完成。"
    return tasks, (f"{rules.strip()}\n\n" if include_rules else "") + headings + body


def write_note(section, day, items, *, results=None, accounting=None, overwrite=True, root=JOURNAL):
    title = TITLES[section]
    if day is not None:
        parse_day(day)
    header = f"# {title} · {day or '开档前'}"
    note = root / f"{title}.md"
    root.mkdir(parents=True, exist_ok=True)
    if note.exists():
        previous = note.read_text(encoding="utf-8")
        prefix = f"# {title} · "
        past_header = previous.split("\n", 1)[0]
        if not past_header.startswith(prefix):
            raise ValueError(f"{note.name} 缺少可归档的日期标题")
        past_day = past_header.removeprefix(prefix)
        if past_header == header:
            if not overwrite:
                return
        elif past_day != "开档前":
            parse_day(past_day)
            archive = root / "归档" / past_day
            archive.mkdir(parents=True, exist_ok=True)
            version = 0
            while True:
                destination = archive / (note.name if version == 0 else f"{title}.{version}.md")
                try:
                    # Keep the prior file intact before swapping in the current note.
                    os.link(note, destination)
                    break
                except FileExistsError:
                    if destination.read_text(encoding="utf-8") == previous:
                        break
                    version += 1

    body = header + "\n\n"
    if results is not None:
        body += "## 实际结果\n\n" + "".join(f"- {item}\n" for item in results) + "\n## 遗憾与补救\n\n"
    body += "".join(f"- {item}\n" for item in items)
    if accounting is not None:
        body += "\n" + accounting
    with NamedTemporaryFile(mode="w", encoding="utf-8", dir=root, delete=False) as file:
        temp = Path(file.name)
        try:
            file.write(body)
            file.close()
            temp.replace(note)
        finally:
            temp.unlink(missing_ok=True)


def prepare_journal(day, *, root=JOURNAL):
    tasks, _ = route_for(day)
    goals = ["待读取游戏状态并由 agent 确认目标。"]
    if tasks:
        goals.append(f"当日路线参考：{tasks}")
    previous = shift(day, -1)
    write_note("goals", day, goals, overwrite=False, root=root)
    write_note("regrets", previous, [MISSING_REVIEW if previous else "这是开档第一天。"],
               overwrite=False, root=root)


def prompt_for(day, *, root=JOURNAL, route_override=None):
    rules = (SKILL / "SKILL.md").read_text(encoding="utf-8").split("---\n", 2)[2].strip()
    tasks, targets = route_for(day)
    goals = (root / f"{TITLES['goals']}.md").read_text(encoding="utf-8")
    regrets = (root / f"{TITLES['regrets']}.md").read_text(encoding="utf-8")
    if tasks and "\n- 待读取游戏状态并由 agent 确认目标。\n" in goals:
        goals = re.sub(r"(?m)^- 当日路线参考：[^\n]*\n?", "", goals)
    if route_override is not None:
        return f"{rules}\n\n{goals}\n{regrets}\n\n{route_override}".strip()
    today = f"\n\n## {day}攻略\n\n{tasks}" if tasks else ""
    return f"{rules}\n\n{goals}\n{regrets}{today}\n\n{targets}".strip()


def read_handoff(root, day):
    if day is None:
        return "这是开档第一天，没有上一日交接。"
    notes = []
    for title in TITLES.values():
        archive = root / "归档" / day
        versions = [path for path in archive.glob(f"{title}.*.md") if path.stem.rsplit(".", 1)[-1].isdigit()]
        versions.sort(key=lambda path: int(path.stem.rsplit(".", 1)[-1]), reverse=True)
        for path in (root / f"{title}.md", *versions, archive / f"{title}.md"):
            if path.is_file():
                text = path.read_text(encoding="utf-8")
                if text.split("\n", 1)[0] == f"# {title} · {day}":
                    notes.append(text.strip())
                    break
        else:
            notes.append(f"{day} 缺少《{title}》。")
    return "\n\n".join(notes)


def read_receipts(path):
    if path is None or not path.exists():
        return []
    rows = []
    for line in path.read_text(encoding="utf-8").splitlines():
        try:
            row = json.loads(line)
        except json.JSONDecodeError:
            continue  # A stopped writer can leave a partial final record.
        if isinstance(row, dict):
            rows.append(row)
    return rows


def receipt_clearing(path, day):
    batches, seen = [], set()
    for row in read_receipts(path):
        if row.get("day", day) != day:
            continue
        effects = row.get("action_effects", [])
        if isinstance(effects, dict):
            effects = [effects]
        if not isinstance(effects, list):
            effects = []
        actions = [effect for effect in effects if isinstance(effect, dict) and effect.get("tool") == "clear_area"]
        if not actions and row.get("tool") == "clear_area":
            actions = [row]
        for action in actions:
            if action.get("day", row.get("day", day)) != day:
                continue
            text = action.get("text")
            if not isinstance(text, str) and row.get("tool") == "clear_area" and len(actions) == 1:
                text = row.get("text")
            if not isinstance(text, str):
                continue
            counts = re.match(r"^(?:成功|失败)：清理了 (\d+)/(\d+) 处(?=[，。；\s]|$)", text)
            if not counts:
                continue
            cleared, targets = map(int, counts.groups())
            if cleared > targets:
                continue
            identities = [action.get("action_id")]
            if row.get("tool") == "clear_area" and len(actions) == 1:
                identities.append(row.get("action_id"))
            identities = {identity for identity in identities if isinstance(identity, str) and identity}
            duplicate = bool(identities & seen)
            seen.update(identities)
            if duplicate:
                continue
            trees = re.search(r"普通树 (\d+) 棵已连树桩清完", text)
            tree_fact = f"普通树连树桩清完 {trees[1]} 棵" if trees else "普通树连树桩清完数量未记录"
            batches.append(f"- clear_area 清障批次 {len(batches) + 1}：实际清理 {cleared} 处；本批目标 {targets} 处；"
                           f"本批未清理 {targets - cleared} 处；{tree_fact}。")
    if not batches:
        return ""
    return ("## 清障数量（自动回执）\n\n" + "\n".join(batches)
            + "\n\n记录范围：目标数仅指各批次，不代表全区域障碍总数；批次可能重叠，不相加作为独立地块数。"
            "日记叙述与这些数字冲突时，以动作回执为准。\n")


def receipt_accounting(path, day):
    expenses, consumed, seen = [], [], set()
    total, net_decrease, incomplete = 0, 0, False
    rows = read_receipts(path)

    def plain(value):
        return " ".join(str(value or "").split()).replace("`", "\\`")

    def positive(value):
        return type(value) is int and value > 0

    for row in rows:
        if row.get("day", day) != day or "tool" not in row:
            continue
        if row["tool"] in NONSPENDING_TOOLS and not row.get("action_effects"):
            continue
        effects = row.get("action_effects", [])
        if isinstance(effects, dict):
            effects = [effects]
        if not isinstance(effects, list):
            effects = []
        if effects:
            for effect in effects:
                if not isinstance(effect, dict) or effect.get("day", day) != day:
                    continue
                identity = effect.get("action_id")
                if isinstance(identity, str):
                    if identity in seen:
                        continue
                    seen.add(identity)
                tool = plain(effect.get("tool", row["tool"]))
                text = plain(effect.get("text", row.get("text", "") if tool == row["tool"] else ""))
                detail = text.split("成功：", 1)[-1].split("。", 1)[0][:220]
                stamp = " · ".join(filter(None, (plain(effect.get("time")), plain(effect.get("location")))))
                prefix = f"{stamp} · {tool}" if stamp else tool
                debits = effect.get("gold_debits", [])
                if not isinstance(debits, list):
                    debits = []
                for debit in debits:
                    if not isinstance(debit, dict) or not positive(debit.get("amount")):
                        continue
                    amount = debit["amount"]
                    estimated = debit.get("estimated_from_net_balance") is True
                    if estimated:
                        net_decrease += amount
                        incomplete = True
                    else:
                        total += amount
                    when = " · ".join(filter(None, (plain(debit.get("day")) if debit.get("day") != day else "",
                                                     plain(debit.get("time")), plain(debit.get("location")))))
                    label = f"{when} · {tool}" if when else prefix
                    balance = f"，余额 {debit['after']}g" if type(debit.get("after")) is int else ""
                    cost = f"余额净减少 {amount}g（未分笔）" if estimated else f"支出 {amount}g"
                    expenses.append(f"{label}：{cost}{balance}" + (f"；{detail}" if detail else ""))
                materials = effect.get("consumed", [])
                if isinstance(materials, list):
                    for item in materials:
                        if not isinstance(item, dict) or not positive(item.get("quantity")):
                            continue
                        quality_number = item.get("quality")
                        quality = {1: "（银星）", 2: "（金星）", 3: "（金星）", 4: "（铱星）"}.get(
                            quality_number if type(quality_number) is int else 0, "")
                        name = plain(item.get("name") or item.get("id") or "未命名物品")
                        verb = {"eat": "吃掉", "craft": "制作耗材"}.get(tool, "物品减少")
                        consumed.append(f"{prefix}：{verb} {name}{quality} ×{item['quantity']}")
                incomplete |= effect.get("complete") is not True
            continue
        # Older mods only prove these two specific outcomes. Never derive spending from a balance.
        text = row.get("text", "")
        if not isinstance(text, str):
            continue
        if row.get("outcome", "true") == "true" and row["tool"] == "buy":
            bought = re.match(r"成功：买了 (\d+) 个 (.+?)，花费 (\d+)g，剩余 (\d+)g", text)
            if bought:
                count, name, amount, balance = bought.groups()
                total += int(amount)
                if int(amount):
                    expenses.append(f"buy：{plain(name)} ×{count}，支出 {amount}g，余额 {balance}g（旧版购买回执）")
        elif row.get("outcome", "true") == "true" and row["tool"] == "eat":
            eaten = re.match(r"成功：吃了 (.+?)，体力 ", text)
            if eaten:
                consumed.append(f"eat：吃掉 {plain(eaten[1])} ×1（旧版进食回执）")
        incomplete = True
    sections = ["## 金币支出（自动回执）", ""]
    sections += [f"- {line}" for line in expenses] or ["- 没有可核实的金币扣减记录。"]
    sections.append(f"- 已确认支出合计：{total}g。")
    if net_decrease:
        sections.append(f"- 另有未分笔余额净减少：{net_decrease}g（未计入上述合计）。")
    sections += ["", "## 食物与材料消耗（自动回执）", ""]
    sections += [f"- {line}" for line in consumed] or ["- 没有可核实的食物或制作材料消耗记录。"]
    if incomplete or not rows:
        sections += ["", "记录范围：部分动作缺少完整消耗数据；以上仅列已确认项目，不能据此认定没有其他支出或消耗。"]
    return "\n".join(sections) + "\n"


def update_journal(opening, clock, params, *, root=JOURNAL, receipt_path=None):
    if not isinstance(params, dict) or set(params) - {"section", "items", "results"}:
        raise ValueError("请提供 section 和 items，日终回顾还需 results")
    section, items = params.get("section"), params.get("items")
    if not isinstance(section, str) or section not in TITLES:
        raise ValueError("section 须为 goals 或 regrets")
    if (not isinstance(items, list) or not 1 <= len(items) <= 3
            or any(not isinstance(item, str) or not 1 <= len(item.strip()) <= 220
                   or len(item.splitlines()) != 1 for item in items)):
        raise ValueError("请提交 1–3 条非空单行记录，每条不超过 220 字")
    results = params.get("results")
    if section == "regrets" and (not isinstance(results, list) or not 1 <= len(results) <= 6
                                 or any(not isinstance(item, str) or not 1 <= len(item.strip()) <= 220
                                        or len(item.splitlines()) != 1 for item in results)):
        raise ValueError("日终回顾需要 results，逐项写明实际结果和游戏内的证据")
    current, hour = clock()
    if section == "goals" and current != opening:
        raise ValueError("当天已经结束，不能再改今日目标")
    if section == "regrets" and (current, hour) != (shift(opening, 1), "06:00"):
        raise ValueError("次日 06:00 存档后才能写这一天的回顾")
    write_note(section, opening, [item.strip() for item in items],
               results=[item.strip() for item in results] if section == "regrets" else None,
               accounting=(receipt_accounting(receipt_path, opening) + "\n" + receipt_clearing(receipt_path, opening))
               if section == "regrets" else None, root=root)
    return f"已更新 {opening} 的《{TITLES[section]}》"
