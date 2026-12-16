from concurrent.futures import ThreadPoolExecutor
from functools import partial
import json
import os
from pathlib import Path
import re
import shutil
from tempfile import NamedTemporaryFile, TemporaryDirectory
from time import monotonic
from uuid import uuid4

from agent_prompts import plan_prompt, planning_goals
from commander_observation import REVIEW_TOPICS, compact_receipt, receipt_topics
from daily_journal import parse_day, read_handoff, read_receipts, receipt_accounting, receipt_clearing, shift
from season_progress import completed_harvest_goals, completed_season_goals
from strawberry_ale_route import (
    DAYS as STRAWBERRY_DAYS, MODE as STRAWBERRY_ALE, START as STRAWBERRY_START,
    SPRING_REVIEW, SUMMER_HOPS_TARGET, fallback_plan,
)


TIME = r"(?:0[6-9]|1\d|2[0-5]):[0-5]\d"
REVIEW_TIMEOUT_SECONDS = 60


class PlanningTimeout(RuntimeError):
    pass


def validate_plan(plan, date):
    if not isinstance(plan, dict) or "days" not in plan:
        raise ValueError("计划必须包含只列当天的 days 数组")
    reply = plan.get("reply", "")
    if not isinstance(reply, str) or len(reply) > 220:
        raise ValueError("reply 需要 220 字以内的简短回复")
    days = plan["days"]
    if not isinstance(days, list) or len(days) != 1:
        raise ValueError("计划天数与请求不符")
    card = days[0]
    if not isinstance(card, dict) or not {"date", "objectives"} <= card.keys():
        raise ValueError(f"当天任务卡需要 date 和 objectives，当前日期 {date}")
    raw = card["date"]
    year, season, number = parse_day(date)
    written = re.fullmatch(r"(?:第?(\d+)年)?([春夏秋冬])(?:季)?第?(\d+)[日天]", re.sub(r"\s+", "", str(raw)))
    if not written or (written[1] and int(written[1]) != year) or (written[2], int(written[3])) != (
            "春夏秋冬"[season], number):
        raise ValueError(f"任务日期 {str(raw)[:40]} 与当前预期 {date} 不符")
    card["date"] = date
    objectives = card["objectives"]
    if not isinstance(objectives, list) or not 1 <= len(objectives) <= 3:
        raise ValueError("每天需要 1–3 项按优先级排列的任务")
    for item in objectives:
        if not isinstance(item, dict) or not {"goal", "by", "budget", "fallback", "required"} <= item.keys():
            raise ValueError("任务字段不完整")
        if any(not isinstance(item[key], str) or not item[key].strip() for key in ("goal", "fallback", "by")):
            raise ValueError("目标、截止时间和备选不能为空")
        if (not re.fullmatch(TIME, item["by"]) or type(item["budget"]) is not int or item["budget"] < 0
                or type(item["required"]) is not bool):
            raise ValueError("需要有效的游戏时间、非负金币预算和真假标记")
        item.pop("check", None)  # Earlier runs can still contain machine-audit fields.
    return plan


def write_progress(path, progress):
    with NamedTemporaryFile(mode="w", encoding="utf-8", dir=path.parent, delete=False) as file:
        temp = Path(file.name)
        try:
            json.dump(progress, file, ensure_ascii=False, indent=2)
            file.close()
            temp.replace(path)
        finally:
            temp.unlink(missing_ok=True)


def append_record(path, record):
    with path.open("a", encoding="utf-8") as stream:
        stream.write(json.dumps(record, ensure_ascii=False) + "\n")


def read_records(path):
    if not path.exists():
        return []
    records = []
    for line in path.read_text(encoding="utf-8").splitlines():
        try:
            records.append(json.loads(line))
        except json.JSONDecodeError:
            continue  # A terminated process can leave a partial final record.
    return records


def handoff_prompt(root, day, objectives, messages):
    lines = ["## 执行 agent 的日记（先读）", read_handoff(root, day)]
    if objectives:
        lines += ["当天原目标 " + json.dumps([item["goal"] for item in objectives], ensure_ascii=False)]
    if messages:
        lines += ["执行 agent 的补充 " + "；".join(message["text"] for message in messages)]
    lines += [
        "先用日记逐项判断完成情况与后续影响。关键事实没写清就指出缺哪项，作为执行 agent 需补的交接。",
        "按需查 read_saved_state 核实全局存档，或用 read_day_receipts 核实游戏日内的动作与时间。"
        "只看次晨背包不能断定昨天没买过东西。列出实际证据和仍不确定的事项，不把未核实的目标当失败。",
    ]
    return "\n".join(lines)


def review_text(response):
    value = response.get("review") if isinstance(response, dict) else None
    return value.strip()[:2500] if isinstance(value, str) else ""


def review_documents(handoff):
    """Extract execution notes and omit the original plan."""
    lines, in_goals = [], False
    for line in handoff.splitlines():
        if line.startswith("# 今日目标 ·"):
            in_goals = True
        elif line.startswith("# 昨日遗憾 ·"):
            in_goals = False
        elif line.startswith("当天原目标 "):
            in_goals = False
            continue
        if not in_goals and (line.startswith(("- ", "## 实际结果", "## 遗憾", "执行 agent 的补充"))):
            # Empty accounting headings and disclaimers never prove spending.
            if "没有可核实" not in line and "已确认支出合计：0g" not in line:
                lines.append(line)
    return lines


def review_day(model, handoff, day, tomorrow, current, draft, milestone, remaining, *,
               receipt_path=None, state=None, checkpoint=None, mode=None):
    state = state if state is not None else {}
    checkpoint = checkpoint or (lambda: None)
    if "sections" not in state:
        rows = [row for row in read_receipts(receipt_path) if row.get("day", day) == day]
        documents = review_documents(handoff)
        sections = {}
        for key, label, _, pattern in REVIEW_TOPICS:
            evidence = [row for row in rows if key in receipt_topics(row)]
            notes = [line for line in documents if re.search(pattern, line)] if key != "mining" or evidence else []
            tools = list(dict.fromkeys(row.get("tool") or row.get("event") for row in evidence))
            for row in evidence:
                effects = row.get("action_effects", [])
                if isinstance(effects, dict):
                    effects = [effects]
                for effect in effects if isinstance(effects, list) else []:
                    if isinstance(effect, dict) and effect.get("tool") and effect["tool"] not in tools:
                        tools.append(effect["tool"])
            # First and final samples retain chronology without replaying a whole day.
            sample = evidence if len(evidence) <= 4 else evidence[:2] + evidence[-2:]
            if key == "agriculture":
                sleepers = [row for row in evidence if row.get("tool") == "sleep" or any(
                    isinstance(effect, dict) and effect.get("tool") == "sleep"
                    for effect in (row.get("action_effects", []) if isinstance(row.get("action_effects", []), list)
                                   else [row.get("action_effects")]))]
                if sleepers and sleepers[-1] not in sample:
                    sample = sample[:3] + [sleepers[-1]]
            sections[key] = {"label": label, "status": "pending" if notes or evidence else "skipped",
                             "notes": "\n".join(notes)[:1800], "tools": tools,
                             "receipt_count": len(evidence), "evidence": [compact_receipt(row) for row in sample]}
        state.update({"date": day, "sections": sections, "draft": draft})
        checkpoint()
    elif state["sections"]["mining"]["status"] == "pending":
        rows = [row for row in read_receipts(receipt_path) if row.get("day", day) == day]
        if not any("mining" in receipt_topics(row) for row in rows):
            state["sections"]["mining"].update(status="skipped", notes="", tools=[], receipt_count=0, evidence=[])
            checkpoint()
    draft = state.get("draft")
    active = [key for key, section in state["sections"].items() if section["status"] != "skipped"]
    for key in active:
        section = state["sections"][key]
        if section["status"] != "pending":
            continue
        seconds = REVIEW_TIMEOUT_SECONDS
        clearing = receipt_clearing(receipt_path, day) if key == "agriculture" else ""
        prompt = ("## 执行 agent 的日记（先读）\n" + (section["notes"] or "本专题没有日记细节；不要据此判失败。")
                  + f"\n\n你是指挥 agent，仅验收 {day} 的【{section['label']}】。已存档到 {tomorrow} 06:00。"
                  "先读日记，日记叙述与动作回执冲突时以回执为准；下方是真实回执摘录，未出现的动作不等于没有做。不要审阅其他专题。"
                  "用 review 写 1–3 句中文，说明实际证据、完成/未完成或仍未知；不能把未知判成失败。"
                  + ("\n全量清障回执中的实际清理数、本批目标数和连桩清完树数分别如下。\n" + clearing if clearing else "")
                  + f"\n本专题回执 {section['receipt_count']} 条，工具：" + json.dumps(section["tools"], ensure_ascii=False)
                  + "\n定点证据 " + json.dumps(section["evidence"], ensure_ascii=False))
        if key == "economy" and receipt_path:
            accounting = receipt_accounting(receipt_path, day)
            totals = [line for line in accounting.splitlines() if "合计：" in line or "未分笔余额" in line or line.startswith("记录范围：")]
            prompt += "\n已有自动账目（明细截取，合计为已确认部分）：\n" + accounting[:1200] + "\n" + "\n".join(totals)
        if mode == STRAWBERRY_ALE and key in {"agriculture", "economy"}:
            prompt += "\n本轮是草莓→淡啤酒模式。按证据核对播种、收成、小桶投料与收酒、已到账金币，缺数据就注明。"
            if parse_day(day)[1] == 0:
                prompt += "农务或经营涉及树脂和造桶时，分别核对橡树及幼苗保护、当天实际挂设数、木材与铜铁库存或缺口。"
        prompt += (f"\n仅缺关键事实时，最多两次只读查询：read_day_receipts 必须 day={day} 并指定上述 tool、limit=2。"
                   "不遍历整天；只有全局事实才查 read_saved_state 的具体路径。证据仍不足就直说。")
        if key == "agriculture":
            prompt += "\n体力预算优先用 sleep 动作的 stamina_before 核实睡前剩余量；次晨满体力不能证明昨天体力用得合理。没有睡前读数就说明证据不足。"
        if key == active[-1]:
            summaries = {name: {field: value.get(field) for field in ("status", "review")}
                         for name, value in state["sections"].items() if name != key}
            prompt += "\n已完成专题结论（直接使用，不重新通读整天）：" + json.dumps(summaries, ensure_ascii=False)
            if milestone:
                prompt += f"\n里程碑「{milestone}」仅在这些结论和实际证据足以确认时返回 milestone_met:true；未知不算达成。"
            if remaining > 1:
                if draft:
                    prompt += ("\n顺带选择明日提案。按存档后确认的路线和季度目标核对草案。\n"
                               + planning_goals(tomorrow, current, mode=mode)
                               + "\n草案仍适用返回 use_draft:true；需要调整才返回完整 days。草案："
                               + json.dumps(draft["days"], ensure_ascii=False))
                else:
                    prompt += "\n如有余量可顺带提议明日任务；不必为规划重新查整天。\n" + plan_prompt(tomorrow, current, milestone, mode=mode)
                if draft:
                    prompt += f"\n新提案只含 {tomorrow} 的 1–3 项，字段 date,objectives(goal,by,budget,fallback,required)，可附 reply。"
        prompt += '\n只输出 JSON，例如 {"review":"实际结果、证据与不确定事项"}。'
        print(f"DAY_REVIEW_SECTION_REQUEST {day} {key} timeout={seconds}", flush=True)
        section_started = monotonic()
        try:
            result = model(prompt, short_plan=True, review=True, timeout=seconds)
            review = review_text(result)
            if not review:
                raise ValueError("缺少文字验收")
            section.update({"status": "done", "review": review[:1000]})
            if key == active[-1]:
                state["milestone_met"] = bool(milestone and result.get("milestone_met") is True
                                               and all(state["sections"][name]["status"] == "done" for name in active))
                if remaining > 1:
                    if draft and result.get("use_draft") is True:
                        state["next_plan"] = draft
                    elif result.get("days"):
                        try:
                            state["next_plan"] = validate_plan(result, tomorrow)
                        except ValueError as error:
                            print(f"PLAN_DRAFT_RETRY {tomorrow} {error}", flush=True)
        except (OSError, RuntimeError, ValueError) as error:
            section.update({"status": "unavailable", "error": str(error)[:240]})
            print(f"DAY_REVIEW_SECTION_UNAVAILABLE {day} {key} {error}", flush=True)
        section["elapsed_seconds"] = round(monotonic() - section_started, 2)
        print(f"DAY_REVIEW_SECTION_END {day} {key} status={section['status']} "
              f"seconds={section['elapsed_seconds']:.2f}", flush=True)
        checkpoint()
    parts = []
    for section in state["sections"].values():
        text = section.get("review") if section["status"] == "done" else (
            "本次未取得验收结论，结果未知。" if section["status"] == "unavailable" else "未发现本专题活动的交接或回执，跳过。")
        parts.append(f"{section['label']}：{text}")
    return "\n".join(parts), state.get("next_plan"), state.get("milestone_met", False)


def run_campaign(root, read_state, plan_with_model, play_day, check_saved, *, days=None, milestone=None, save_slot="",
                 mode=None, keg_snapshot=None, pause_at=None):
    path = root / "行程.json"
    current = read_state()
    if days is not None:
        if current["hour"] != "06:00":
            raise SystemExit("新行程必须从 06:00 开始；如果在续跑已有行程，使用 --resume。")
        if mode == STRAWBERRY_ALE and (current["day"] != STRAWBERRY_START or days != STRAWBERRY_DAYS or milestone):
            raise SystemExit("草莓→淡啤酒模式从第一年春 1 日开始，共 56 天，于秋 1 日 06:00 存档结束。")
        if path.exists():
            prior = json.loads(path.read_text(encoding="utf-8"))
            archive = root / "行程回执" / prior["id"]
            archive.mkdir(parents=True, exist_ok=True)
            write_progress(archive / path.name, prior)
        progress = {"id": uuid4().hex, "day": current["day"], "remaining": days, "pending": False,
                    "milestone": milestone, "days": [], "history": [], "status": "running"}
        if mode:
            progress.update(mode=mode, start_day=current["day"], starting_cash=current["cash"])
    else:
        if not path.exists():
            raise SystemExit("没有可续跑的行程。")
        progress = json.loads(path.read_text(encoding="utf-8"))
        if mode is not None and progress.get("mode") != mode:
            raise SystemExit("当前玩法模式与行程存档不一致。")
        mode = progress.get("mode")

    if mode == STRAWBERRY_ALE:
        elapsed = len(progress["history"])
        if (progress.get("start_day") != STRAWBERRY_START or elapsed + progress["remaining"] != STRAWBERRY_DAYS
                or progress["day"] != shift(STRAWBERRY_START, elapsed) or progress["milestone"]):
            raise SystemExit("草莓→淡啤酒行程的存档日期或剩余天数异常。")

    if pause_at is not None:
        last_day = shift(progress["day"], progress["remaining"])
        if not parse_day(progress["day"]) < parse_day(pause_at) < parse_day(last_day):
            raise SystemExit("暂停日期须在当前游戏日之后、行程终点之前。")
        progress["pause_at"] = pause_at
    was_paused = progress.pop("paused_at", None)
    if days is not None or pause_at is not None or was_paused:
        write_progress(path, progress)

    receipts_dir = root / "行程回执" / progress["id"]
    receipts_dir.mkdir(parents=True, exist_ok=True)
    messages_path = receipts_dir / "通信.jsonl"
    model = partial(plan_with_model, receipts_dir=receipts_dir)

    def record_keg_checkpoint(day):
        if mode != STRAWBERRY_ALE or keg_snapshot is None:
            return
        checkpoints = progress.setdefault("keg_checkpoints", {})
        if day not in checkpoints:
            try:
                checkpoints[day] = keg_snapshot(day)
                write_progress(path, progress)
            except (OSError, ValueError) as error:
                print(f"KEG_CHECKPOINT_UNAVAILABLE {day} {error}", flush=True)

    def with_season_progress(state):
        if mode == STRAWBERRY_ALE:
            return state
        completed = set(state.get("completed_season_goals", ()))
        try:
            completed.update(completed_harvest_goals(receipts_dir))
            if save_slot:
                completed.update(completed_season_goals(save_slot))
        except (OSError, ValueError) as error:
            print(f"SEASON_EVIDENCE_UNAVAILABLE {error}", flush=True)
        return {**state, "completed_season_goals": sorted(completed)}

    current = with_season_progress(current)
    if current["hour"] == "06:00":
        record_keg_checkpoint(current["day"])

    def messages_from(day):
        return [msg for msg in read_records(messages_path) if msg["from"] == "执行 agent" and msg["day"] == day]

    def register(plan):
        day = plan["days"][0]["date"]
        progress["days"] = plan["days"]
        progress["reply"] = plan.get("reply", "")
        append_record(messages_path, {"from": "指挥 agent", "kind": "proposal", "day": day,
                                      "proposal": plan["days"], "text": progress["reply"], "in_reply_to": messages_from(shift(day, -1))})

    while progress["status"] == "running":
        day = progress["day"]
        tomorrow = shift(day, 1)
        receipt_path = receipts_dir / f"{day}.jsonl"
        milestone = progress["milestone"]
        already_saved = progress["pending"] and current["day"] == tomorrow and current["hour"] == "06:00"
        if already_saved:
            check_saved(tomorrow)
        elif current["day"] != day or (not progress["pending"] and current["hour"] != "06:00"):
            raise SystemExit(f"行程预期 {day}，游戏实际为 {current['day']} {current['hour']}，暂停续跑。")
        if progress.get("pause_at") == day and not progress["pending"]:
            check_saved(day)
            if mode == STRAWBERRY_ALE and day == SPRING_REVIEW and save_slot:
                from strawberry_ale_metrics import strawberry_festival_planting

                save = Path.home() / ".config/StardewValley/Saves" / save_slot / save_slot
                try:
                    planting = strawberry_festival_planting(save, receipts_dir)
                except (OSError, ValueError) as error:
                    planting = {"day": day, "hour": "06:00", "error": str(error)}
                progress["spring13_planting"] = planting
                write_progress(receipts_dir / "草莓采购与播种.json", planting)
                print("SPRING13_PLANTING " + json.dumps(planting, ensure_ascii=False), flush=True)
            progress["paused_at"] = progress.pop("pause_at")
            write_progress(path, progress)
            print(f"CAMPAIGN_PAUSED {save_slot} {day} 06:00 remaining={progress['remaining']}", flush=True)
            return progress
        strict_summer_opening = mode == STRAWBERRY_ALE and progress.get("require_all_summer1_hops") and day == "第1年夏1日"
        if strict_summer_opening:
            if not save_slot:
                raise RuntimeError("首日播种验收缺少独立存档槽。")
            save_folder = Path.home() / ".config/StardewValley/Saves" / save_slot
            opening_backup = receipts_dir / "夏1日开工前"
            if not progress["pending"] and not opening_backup.exists():
                check_saved(day)
                with TemporaryDirectory(dir=receipts_dir) as staging:
                    stage = Path(staging) / "checkpoint"
                    stage.mkdir()
                    shutil.copytree(save_folder, stage / save_slot)
                    write_progress(stage / path.name, progress)
                    stage.rename(opening_backup)
        plan_tomorrow = progress["remaining"] > 1 and tomorrow != progress.get("pause_at")

        progress["days"] = progress["days"][:1]
        if not progress["pending"] and any("check" in task for card in progress["days"] for task in card["objectives"]):
            progress["days"] = []  # A legacy draft has not passed the commander handoff.
        previous_day = shift(day, -1)
        previous = next((entry for entry in reversed(progress["history"]) if entry["date"] == previous_day), {})
        if not progress["days"]:
            if previous.get("review_sections"):
                prompt = "## 执行 agent 的日记（先读）\n上一日已按专题验收，直接使用已保存结论，不重新通读整天。\n" + previous["review"]
            else:
                prompt = handoff_prompt(root, previous_day, previous.get("objectives", []), messages_from(previous_day))
            if previous.get("review") and not previous.get("review_sections"):
                prompt += "\n上一次验收 " + previous["review"]
            elif previous_day and not previous.get("review"):
                prompt += '\n可在当日提案旁用 review 写上一日的验收结论。'
            prompt += "\n\n" + plan_prompt(day, current, milestone, mode=mode)
            error = ""
            for _ in range(2):
                print(f"PLAN_REQUEST {day} effort=high", flush=True)
                try:
                    timing = {"timeout": 90} if mode == STRAWBERRY_ALE else {}
                    plan = validate_plan(model(prompt + error, short_plan=True, **timing), day)
                    break
                except (OSError, ValueError, RuntimeError) as exc:
                    if mode == STRAWBERRY_ALE:
                        print(f"PLAN_FALLBACK {day} mode={mode} reason={exc}", flush=True)
                        plan = validate_plan(fallback_plan(day, current), day)
                        break
                    if not isinstance(exc, (ValueError, PlanningTimeout)):
                        raise
                    error = f"\n上次未取得有效提案（{exc}）。请只返回当天的提案 JSON。"
                    print(f"PLAN_RETRY {exc}", flush=True)
            else:
                raise SystemExit(f"指挥 agent 没有生成有效提案，行程已保留。{error.strip()}")
            if previous and review_text(plan) and not previous.get("review"):
                previous["review"] = review_text(plan)
            if milestone and not progress["pending"] and plan.get("milestone_met") is True and review_text(plan):
                progress["status"] = "milestone_met"
                progress["milestone_review"] = review_text(plan)
                write_progress(path, progress)
                break
            register(plan)
            write_progress(path, progress)
            print(f"PLAN_READY {day}", flush=True)

        assignment = validate_plan({"days": progress["days"]}, day)["days"][0]
        preview = None
        pool = None
        if not already_saved:
            resume = progress["pending"]
            progress["pending"] = True
            write_progress(path, progress)
            if plan_tomorrow:
                draft_prompt = handoff_prompt(root, previous_day, previous.get("objectives", []), messages_from(previous_day))
                draft_prompt += "\n\n" + plan_prompt(tomorrow, current, milestone, draft=True, mode=mode)
                draft_prompt += "\n今天安排 " + "；".join(item["goal"] for item in assignment["objectives"])
                pool = ThreadPoolExecutor(max_workers=1)
                timing = {"timeout": 80} if mode == STRAWBERRY_ALE else {}
                preview = pool.submit(model, draft_prompt, short_plan=True, draft=True, **timing)
                print(f"PLAN_DRAFT_REQUEST {tomorrow}", flush=True)
            try:
                options = {"mode": mode} if mode else {}
                play_day(assignment, receipt_path, resume, messages_path=messages_path, peer_note=progress.get("reply", ""), **options)
            finally:
                if pool:
                    pool.shutdown(wait=False, cancel_futures=True)
            check_saved(tomorrow)
            current = with_season_progress(read_state())
        if (current["day"], current["hour"]) != (tomorrow, "06:00"):
            raise RuntimeError("验收时的游戏日期与已确认的存档不符")
        record_keg_checkpoint(tomorrow)
        if strict_summer_opening:
            from strawberry_ale_metrics import summer_first_day_planting

            planting = summer_first_day_planting(save_folder / save_slot, receipt_path)
            planting.update(target=SUMMER_HOPS_TARGET,
                            target_met=planting["watered_first_day"] >= SUMMER_HOPS_TARGET)
            progress["summer1_planting"] = planting
            print("SUMMER1_PLANTING " + json.dumps(planting, ensure_ascii=False), flush=True)
            if not planting["passed"]:
                progress["pause_at"] = tomorrow
                plan_tomorrow = False
            write_progress(path, progress)

        draft = None
        if preview and preview.done():
            try:
                draft = validate_plan(preview.result(), tomorrow)
            except (RuntimeError, ValueError, OSError) as error:
                print(f"PLAN_DRAFT_RETRY {tomorrow} {error}", flush=True)
        handoff = handoff_prompt(root, day, assignment["objectives"], messages_from(day))
        review_state = progress.setdefault("review_pending", {})
        if review_state and review_state.get("date") != day:
            raise RuntimeError("已保存的分段验收日期与行程不符，暂停续跑")
        review_remaining = progress["remaining"] if plan_tomorrow else 1
        review, next_plan, met = review_day(model, handoff, day, tomorrow, current, draft, milestone, review_remaining,
                                          receipt_path=receipt_path, state=review_state,
                                          checkpoint=lambda: write_progress(path, progress), mode=mode)
        if mode == STRAWBERRY_ALE and plan_tomorrow and next_plan is None and draft is None:
            print(f"PLAN_FALLBACK {tomorrow} mode={mode} reason=无可用草案或交接提案", flush=True)
            next_plan = validate_plan(fallback_plan(tomorrow, current), tomorrow)
        progress["history"].append({"date": day, "objectives": assignment["objectives"], "review": review,
                                    "review_sections": review_state["sections"]})
        progress["days"] = []
        progress["day"] = tomorrow
        progress["remaining"] -= 1
        progress["pending"] = False
        progress.pop("opening", None)
        progress.pop("draft_repair", None)
        progress.pop("review_pending", None)
        if met:
            progress["status"] = "milestone_met"
            progress["milestone_review"] = review
        elif progress["remaining"] == 0:
            progress["status"] = "day_limit"
        elif next_plan:
            register(next_plan)
        write_progress(path, progress)
        if review:
            append_record(messages_path, {"from": "指挥 agent", "kind": "review", "day": day, "text": review})
            print(f"DAY_REVIEW {day} {review[:300]}", flush=True)

    print(f"CAMPAIGN_STOP {progress['status']} {progress['day']}", flush=True)
    return progress
