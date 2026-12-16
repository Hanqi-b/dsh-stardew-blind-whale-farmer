"""Build the instructions sent to the two Stardew agents."""

import json

from daily_journal import JOURNAL, SKILL, prompt_for, route_for
from strawberry_ale_route import MODE as STRAWBERRY_ALE, route_prompt


EXECUTOR_TASK = """请用游戏 MCP 工具自主玩完当前这个游戏日，按 skill 完成开局检查并用 play_for 设置 days=1、minutes=0。
重要决策前按实时状态和工具回执判断。两次相同操作无进展就换办法或目标。工具提示仍在执行时，先确认动作结束。
动作成功、失败或异常后有明确的一步时，用 act_with_follow_up 一并提交。only_after 检查游戏时刻，wait_until=true 才会推进游戏时钟等待。
向观众解释决策时，用一句短中文说接下来做什么和原因。上床后只处理夜间结算和职业选择等界面，确认次日 06:00 后写交接并结束会话。"""


def skill_section(skill, heading):
    return skill.split(f"## {heading}\n", 1)[1].split("\n## ", 1)[0].strip()


def planning_goals(date, current, *, skill=None, mode=None):
    if mode == STRAWBERRY_ALE:
        return route_prompt(date)
    if skill is None:
        skill = (SKILL / "SKILL.md").read_text(encoding="utf-8")
    tasks, season = route_for(date, completed_goals=current.get("completed_season_goals", ()), include_rules=False)
    lines = [f"## {date}路线", tasks or "今天没有单独的逐日路线，根据实时状态和本季目标安排。"]
    if season:
        lines.extend(("", season, "用日记和实时状态判断待核项目，已有证据证实完成的项目直接略过。"))
    lines.extend(("", "## 当日优先级", skill_section(skill, "当日优先级")))
    return "\n".join(lines)


def plan_prompt(date, current, milestone, *, draft=False, mode=None):
    skill = (SKILL / "SKILL.md").read_text(encoding="utf-8")
    inventory = "、".join(entry.split(" [", 1)[0] for entry in current["inventory"])[:85]
    slots = (f"背包空位 {current['free_slots']} 格（总容量 {current['capacity']} 格）"
             if current["free_slots"] is not None else "背包空位未知，须由执行 agent 实查")
    lines = [
        skill_section(skill, "编排硬约束"),
        f"星露谷{current['day']} {current['hour']}，现金{current['cash']}g，{slots}。背包12→24格2000g，24→36格10000g，皮埃尔通常09:00–17:00。",
        "状态 " + json.dumps({key: current.get(key) for key in ("weather", "forecast", "dry_crops", "gift_pending", "rod", "farm_chests")}, ensure_ascii=False)
        + "。weather=当前天气，forecast=明天预报，dry_crops=农场待浇作物，gift_pending=还有未开的礼物，rod=背包有鱼竿，farm_chests=农场储物箱坐标，null 表示未知。",
        ("你是指挥 agent，只准备次日草案。所列状态和已确认的季度进度来自今天早晨。给可能变化的事项写可执行备选。"
         if draft else "你是指挥 agent，只提议当前游戏日的 1–3 项任务给执行 agent。"),
        f"date 照抄 {date}。",
        planning_goals(date, current, skill=skill, mode=mode),
    ]
    if milestone:
        lines.append(f"里程碑「{milestone}」。可达时排在今日优先事项。")
        if not draft:
            lines.append("若已用证据确认达成，可返回 milestone_met: true 和简明 review，仍附当天提案。")
    if inventory:
        lines.append(f"背包 {inventory}")
    if date == "第1年春1日":
        lines.append(skill_section(skill, "春 1 日开局"))
    lines += [
        "只输出 JSON，objectives 数组必须恰好含 1 至 3 项。根据天气和需浇株数安排，礼物已开就跳过。",
        f'{{"days":[{{"date":"{date}","objectives":[{{"goal":"具体目标","by":"16:30","budget":0,"fallback":"可执行的备选","required":true}}]}}],"reply":""}}',
    ]
    return "\n".join(lines)


def execution_prompt(day, *, journal=JOURNAL, assignment=None, peer_note="", run_request="", resume=False, mode=None):
    route_override = route_prompt(day) if mode == STRAWBERRY_ALE else None
    parts = [EXECUTOR_TASK, prompt_for(day, root=journal, route_override=route_override)]
    if resume:
        parts.insert(0, "上次提前结束了。先读取当前状态，继续同一个游戏日，到次日存档才结束。")
    if run_request:
        parts.append("玩家本次提出的重点：" + run_request)
    if assignment:
        parts.append("## 指挥 agent 发来的当日提案\n"
                     "你是执行 agent，与指挥 agent 平级。用 peer_message 确认或修订提案。"
                     "按实时状态选择行动，参考提案的优先级、截止时间和预算。"
                     "修订会在成功存档后进入下一轮协商。\n"
                     + json.dumps(assignment, ensure_ascii=False, indent=2))
        if peer_note:
            parts.append("指挥 agent 的回复：" + peer_note)
    return "\n\n".join(parts)
