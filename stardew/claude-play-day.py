#!/usr/bin/env python3
import argparse
from fcntl import LOCK_EX, LOCK_NB, flock
from functools import partial
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from tempfile import NamedTemporaryFile
from time import sleep
from urllib.request import ProxyHandler, Request, build_opener
from uuid import uuid4

from agent_prompts import execution_prompt
from campaign import PlanningTimeout, run_campaign, write_progress
from campaign_watchdog import WORKER_LOCK, WORKER_SLOT, supervise
from daily_journal import DATE, JOURNAL, parse_day, prepare_journal, shift
from game_evidence import snapshot
from new_save import command_agent_create, verify as verify_new_save
from strawberry_ale_route import DAYS as STRAWBERRY_DAYS, END as STRAWBERRY_END, MODE as STRAWBERRY_ALE, START as STRAWBERRY_START


BASE = "http://127.0.0.1:18080"
SERVER = {"mcpServers": {"stardew": {"type": "stdio", "command": "/usr/bin/python3",
                                    "args": [str(Path(__file__).resolve().with_name("claude-stardew-mcp.py"))]}}}
HTTP = build_opener(ProxyHandler({}))
CLAUDE = [str(Path.home() / ".local/bin/claude-ds"), "-p", "--bare", "--no-session-persistence",
          "--no-chrome", "--disable-slash-commands", "--strict-mcp-config", "--tools", "",
          "--permission-mode", "dontAsk"]
ENV = dict(os.environ, ENABLE_TOOL_SEARCH="false", CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC="1")
RUN_REQUEST = os.environ.get("STARDEW_RUN_REQUEST", "").strip()


def request(path, payload=None):
    body = None if payload is None else json.dumps(payload).encode()
    req = Request(BASE + path, data=body, headers={"Content-Type": "application/json", "Accept": "application/json"})
    with HTTP.open(req, timeout=7) as result:
        return json.load(result)


def game_state(*, sections="basic", require_single_player=False):
    response = request("/mcp", {"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                               "params": {"name": "get_state", "arguments": {"section": sections, "full": True}}})
    content = response["result"]["content"][0]["text"]
    if require_single_player and re.search(r"^联机中[，：]", content, re.MULTILINE):
        raise SystemExit("检测到联机存档。思考时冻结只在单人模式生效，请用单人载入。")
    return content


def game_time(*, require_single_player=False):
    content = game_state(require_single_player=require_single_player)
    return next((line for line in content.splitlines() if line.startswith("时间：")), "")


def configure(options):
    return request("/settings", {"revision": "claude-code-" + uuid4().hex, "settings": options})


def verify_clock_freeze(settings):
    if settings["freezeTime"] is not True:
        raise SystemExit("游戏未确认启用思考时冻结，取消启动。")
    seconds = min(22, settings["idleSeconds"] - 1)
    before = game_time(require_single_player=True)
    sleep(seconds)
    if game_time(require_single_player=True) != before:
        raise SystemExit("空等时游戏时钟仍在走，取消启动。")
    print(f"Clock freeze verified for {seconds} seconds: {before}", flush=True)


def play(prompt, journal=JOURNAL, *, save_slot=""):
    command = [*CLAUDE, "--mcp-config", json.dumps(SERVER), "--allowed-tools", "mcp__stardew__*",
               "--output-format", "stream-json", "--verbose"]
    env = dict(ENV, STARDEW_JOURNAL_DIR=str(journal), STARDEW_SAVE_SLOT=save_slot)
    with subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, env=env) as cli:
        cli.stdin.write(prompt)
        cli.stdin.close()
        connected = False
        for line in cli.stdout:
            try:
                event = json.loads(line)
            except ValueError:
                continue
            kind = event.get("type")
            if kind == "system" and event.get("subtype") == "init":
                connected = any(server.get("name") == "stardew" and server.get("status") == "connected"
                                for server in event.get("mcp_servers", []))
                print(f"Claude Code model={event.get('model')} effort=max mcp_connected={connected}", flush=True)
            elif kind == "assistant":
                message = event["message"]
                blocks = message.get("content", [])
                tools = [block.get("name") for block in blocks if block.get("type") == "tool_use"]
                thinking = (message.get("usage", {}).get("output_tokens_details") or {}).get("thinking_tokens")
                status = " ".join(block.get("text", "") for block in blocks if block.get("type") == "text").strip()
                if status or tools:
                    try:
                        request("/thought", {"text": (status or "执行 " + "、".join(name.removeprefix("mcp__stardew__") for name in tools))[:160]})
                    except (OSError, ValueError):
                        print("Claude Code HUD update unavailable", flush=True)
                print(f"Claude step tools={tools} thinking_tokens={thinking} "
                      f"thinking_block={any(b.get('type') == 'thinking' for b in blocks)}", flush=True)
            elif kind == "result":
                print(f"Claude result {event.get('subtype')}: {str(event.get('result') or '')[:700]}", flush=True)
        if cli.wait() or not connected:
            raise RuntimeError("Claude Code did not complete with the Stardew MCP connected")


def plan_with_model(prompt, *, receipts_dir, save_slot="", short_plan=False, draft=False, review=False, timeout=None):
    if RUN_REQUEST:
        prompt += "\n\n玩家本次提出的重点：" + RUN_REQUEST
    observation_args = [str(Path(__file__).resolve().with_name("commander_observation.py")), save_slot, str(receipts_dir)]
    if review:
        observation_args.append("2")
    observation = {"mcpServers": {"stardew_observation": {
        "type": "stdio", "command": "/usr/bin/python3",
        "args": observation_args,
    }}}
    trace = ENV.get("STARDEW_TRACE_COMMANDER") == "1"
    phase = "review" if review else "draft" if draft else "plan"
    command = [*CLAUDE, "--mcp-config", json.dumps(observation), "--allowed-tools", "mcp__stardew_observation__*",
               "--output-format", "stream-json" if trace else "json"]
    if trace:
        command.append("--verbose")
        notes = re.findall(r"^# ((?:今日目标|昨日遗憾) · [^\n]+)$", prompt, re.MULTILINE)
        print(f"COMMANDER_HANDOFF phase={phase} notes_first={prompt.startswith('## 执行 agent 的日记（先读）')} "
              f"notes={notes} has_results={'## 实际结果' in prompt}", flush=True)
    if short_plan:
        command += ["--effort", "high"]
    seconds = timeout if timeout is not None else (90 if short_plan else 120)
    if not draft:
        try:
            request("/thought", {"text": "指挥 agent 正在读交接与验收" if review else "指挥 agent 正在准备当天提案"})
        except (OSError, ValueError):
            pass
    try:
        result = subprocess.run(command, input=prompt, capture_output=True, text=True, env=ENV, timeout=seconds)
    except subprocess.TimeoutExpired as error:
        if trace and error.stdout:
            trace_commander(error.stdout.decode("utf-8", errors="replace"), phase)
        raise PlanningTimeout(f"指挥 agent {seconds} 秒内未返回{'验收' if review else '提案'}") from error
    if result.returncode:
        raise RuntimeError(f"指挥 agent 调用失败（退出码 {result.returncode}）")
    response = trace_commander(result.stdout, phase) if trace else json.loads(result.stdout)
    if response.get("is_error") or not isinstance(response.get("result"), str):
        raise RuntimeError("指挥 agent 未返回正常结果")
    raw = response["result"].strip()
    fenced = re.fullmatch(r"```(?:json)?\s*(.*?)\s*```", raw, re.DOTALL)
    return json.loads(fenced[1] if fenced else raw)


def trace_commander(output, phase):
    calls = {}
    response = {}
    for line in output.splitlines():
        try:
            event = json.loads(line)
        except json.JSONDecodeError:
            continue  # A timed-out process can leave the final event incomplete.
        kind = event.get("type")
        if kind in ("assistant", "user"):
            blocks = event.get("message", {}).get("content", [])
            for block in blocks if isinstance(blocks, list) else []:
                if block.get("type") == "tool_use":
                    name = block.get("name", "").removeprefix("mcp__stardew_observation__")
                    calls[block["id"]] = name
                    args = json.dumps(block.get("input", {}), ensure_ascii=False)
                    print(f"COMMANDER_QUERY phase={phase} tool={name} args={args[:260]}", flush=True)
                elif block.get("type") == "tool_result" and block.get("tool_use_id") in calls:
                    name = calls[block["tool_use_id"]]
                    print(f"COMMANDER_QUERY_RESULT phase={phase} tool={name} error={bool(block.get('is_error'))}", flush=True)
        elif kind == "result":
            response = event
    return response


def saved_dawn(day, stamp):
    return bool(re.match(rf"时间：{day} 06:00\b", stamp) and request("/settings")["sessionEnded"])


def check_saved(day, journal=JOURNAL, save_info=None):
    stamp = game_time(require_single_player=True)
    # A restored save starts a new SMAPI session, so use the disk check for a named slot.
    dawn = re.match(rf"时间：{day} 06:00\b", stamp) if save_info else saved_dawn(day, stamp)
    if not dawn:
        raise RuntimeError(f"未确认 {day} 06:00 的单日存档")
    if save_info:
        state = verify_new_save(save_info)
        year, season, number = parse_day(day)
        if (state["year"], state["season"], state["day"], state["farm"]) != (
                str(year), ("spring", "summer", "fall", "winter")[season], str(number), save_info["farm"]):
            raise RuntimeError(f"新存档磁盘上的日期与 {day} 不符")
        print(f"DISK_SAVE {save_info['slot']} {day} old_saves_match={state['old_saves_match']}", flush=True)
    prepare_journal(day, root=journal)


def run_day(assignment=None, receipt_path=None, resume=False, *, messages_path=None, peer_note="", journal=JOURNAL,
            save_slot="", mode=None):
    initial = request("/settings")
    if initial["agentRunning"] or initial["playerInControl"]:
        raise SystemExit("Someone else already controls this game")
    stamp = game_time(require_single_player=True)
    opening = re.match(rf"时间：({DATE}) ", stamp)
    if not opening or (not resume and not re.match(rf"时间：{DATE} 06:00\b", stamp)):
        raise SystemExit("当天任务应从 06:00 开始，或续跑已登记的同一天。")
    day = opening[1]
    if assignment and assignment["date"] != day:
        raise SystemExit(f"任务单日期与存档不符（{day}）")
    next_day = shift(day, 1)
    if initial["sessionEnded"] and initial["settings"]["sessionMinutes"] == 0:
        configure({"sessionMinutes": 1})
    deployed = configure({"freezeTime": True, "sessionDays": 1, "sessionMinutes": 0})["settings"]
    if deployed["sessionDays"] != 1 or deployed["sessionMinutes"] != 0:
        raise SystemExit("无法确认单日会话限制，取消启动。")
    verify_clock_freeze(deployed)
    prepare_journal(day, root=journal)

    with NamedTemporaryFile(dir=os.environ.get("XDG_RUNTIME_DIR"), prefix="stardew-followups-",
                            suffix=".jsonl", delete=False) as trace:
        SERVER["mcpServers"]["stardew"]["args"][1:] = [trace.name, day]
        if receipt_path or messages_path:
            SERVER["mcpServers"]["stardew"]["args"].append(str(receipt_path) if receipt_path else "")
        if messages_path:
            SERVER["mcpServers"]["stardew"]["args"].append(str(messages_path))
        print(f"FOLLOW_UP_LOG {trace.name}", flush=True)

    for attempt in range(3):
        try:
            prompt = execution_prompt(day, journal=journal, assignment=assignment, peer_note=peer_note,
                                      run_request=RUN_REQUEST, resume=bool(attempt or resume), mode=mode)
            if mode:
                print(f"EXECUTOR_MODE {day} {mode}", flush=True)
            play(prompt, journal, save_slot=save_slot)
        except RuntimeError as error:
            print(f"CLAUDE_DAY_ATTEMPT_FAILED {error}", flush=True)
        after = game_time(require_single_player=True)
        if saved_dawn(next_day, after):
            prepare_journal(next_day, root=journal)
            print(f"CLAUDE_DAY_COMPLETE {after}", flush=True)
            return
        if not after.startswith(f"时间：{day} "):
            raise SystemExit(f"The game date changed before the expected dawn was confirmed: {after}")
    raise SystemExit("Claude Code stopped before the next game day was confirmed")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description="用 Claude Code 玩一个游戏日，或由指挥 agent 和执行 agent 连续协作")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--days", type=int, help="连续运行的游戏日上限")
    mode.add_argument("--resume", action="store_true", help="续跑上次登记的行程")
    parser.add_argument("--goal", help="可选里程碑，达到后提前结束，需同时指定 --days")
    parser.add_argument("--new-farm", action="store_true", help="由指挥 agent 建档后再开始行程，需指定 --days 或 --mode")
    parser.add_argument("--save-slot", help="选择由指挥 agent 创建并已载入的独立存档")
    parser.add_argument("--mode", choices=[STRAWBERRY_ALE], help="草莓→淡啤酒，春 1 日到秋 1 日 06:00，共 56 天")
    parser.add_argument("--pause-at", help="指定中途暂停日期，例如第1年夏1日。当天 06:00 存档后停，可以续跑")
    args = parser.parse_args()
    if args.mode == STRAWBERRY_ALE:
        if args.goal or not (args.new_farm or args.save_slot) or (args.days is not None and args.days != STRAWBERRY_DAYS):
            parser.error("草莓→淡啤酒模式需要独立存档，固定运行 56 天")
        if not args.resume:
            args.days = STRAWBERRY_DAYS
    if args.pause_at is not None:
        if args.days is None and not args.resume:
            parser.error("--pause-at 用于开始或续跑行程")
        try:
            pause_day = parse_day(args.pause_at)
        except ValueError as error:
            parser.error(str(error))
        if args.mode == STRAWBERRY_ALE and not parse_day(STRAWBERRY_START) < pause_day < parse_day(STRAWBERRY_END):
            parser.error("草莓→淡啤酒模式的暂停日期须在春 1 日与秋 1 日之间")
    if args.days is not None and args.days < 1:
        parser.error("--days 要求正整数")
    if args.goal is not None and (args.days is None or not args.goal.strip()):
        parser.error("--goal 需要非空目标并同时指定 --days")
    if args.new_farm and (args.resume or args.days is None):
        parser.error("--new-farm 需要同时指定 --days 或玩法模式，并从新行程开始")
    if args.save_slot and (args.new_farm or (args.days is None and not args.resume)
                           or not re.fullmatch(r"[A-Za-z0-9_]+", args.save_slot)):
        parser.error("--save-slot 用于开始或续跑已载入的独立存档")

    JOURNAL.mkdir(parents=True, exist_ok=True)
    inherited_lock = os.environ.get(WORKER_LOCK)
    journal_lock = int(inherited_lock) if inherited_lock else os.open(JOURNAL, os.O_RDONLY)
    try:
        try:
            flock(journal_lock, LOCK_EX | LOCK_NB)
        except BlockingIOError:
            raise SystemExit("Claude Code is already playing a game day")
        if os.environ.get("STARDEW_SERVER_LOCAL") == "1" and (args.new_farm or args.save_slot) and not inherited_lock:
            raise SystemExit(supervise([sys.executable, str(Path(__file__).resolve()), *sys.argv[1:]], JOURNAL, journal_lock))
        if args.days is not None or args.resume:
            def campaign_status():
                status = request("/settings")
                if status["agentRunning"] or status["playerInControl"]:
                    raise SystemExit("游戏由其他操作者接管，暂停行程。")
                return status

            def campaign_snapshot():
                campaign_status()
                if save_slot and request("/health")["saveSlot"] != save_slot:
                    raise RuntimeError(f"当前游戏未载入指定存档 {save_slot}")
                return snapshot(game_state(sections="inventory,location,crops,chests,quests", require_single_player=True))

            settings = campaign_status()["settings"]
            game_time(require_single_player=True)
            if settings["freezeTime"] is not True:
                settings = configure({"freezeTime": True})["settings"]
            journal = JOURNAL
            save_info = None
            if args.new_farm:
                purpose = (f"供两个 agent 从第一年春 1 日运行草莓→淡啤酒模式，先跑到{args.pause_at or STRAWBERRY_END}。"
                           if args.mode == STRAWBERRY_ALE else None)
                save_info = command_agent_create(CLAUDE, ENV, purpose=purpose)
                journal = JOURNAL / "存档" / save_info["slot"]
                journal.mkdir(parents=True, exist_ok=True)
                write_progress(journal / "存档.json", save_info)
                verified = verify_new_save(save_info)
                if (verified["year"], verified["season"], verified["day"]) != ("1", "spring", "1"):
                    raise SystemExit("指挥 agent 创建的存档没有停在春 1 日")
                print(f"NEW_FARM {save_info['slot']} {save_info['farm']} farmer={save_info['farmer']}", flush=True)
            elif args.save_slot:
                journal = JOURNAL / "存档" / args.save_slot
                save_info = json.loads((journal / "存档.json").read_text(encoding="utf-8"))
                verify_new_save(save_info)
            verify_clock_freeze(settings)
            save_slot = save_info["slot"] if save_info else ""
            if save_slot and WORKER_SLOT in os.environ:
                Path(os.environ[WORKER_SLOT]).write_text(save_slot, encoding="utf-8")
            command_agent = partial(plan_with_model, save_slot=save_slot)
            from strawberry_ale_metrics import keg_checkpoint, summarize

            save = Path.home() / ".config/StardewValley/Saves" / save_slot / save_slot
            progress = run_campaign(journal, campaign_snapshot, command_agent, partial(run_day, journal=journal, save_slot=save_slot),
                                    partial(check_saved, journal=journal, save_info=save_info),
                                    days=args.days, milestone=args.goal, save_slot=save_slot, mode=args.mode,
                                    keg_snapshot=partial(keg_checkpoint, save) if save_slot else None, pause_at=args.pause_at)
            if progress.get("mode") == STRAWBERRY_ALE and progress["status"] == "day_limit":
                if progress["day"] != STRAWBERRY_END:
                    raise RuntimeError("草莓→淡啤酒行程未停在秋 1 日。")
                receipts = journal / "行程回执" / progress["id"]
                report = summarize(save, receipts, progress)
                if not report["at_cutoff"]:
                    raise RuntimeError("未确认秋 1 日的磁盘存档，无法写出结算。")
                write_progress(receipts / "结算.json", report)
                print(f"STRAWBERRY_ALE_COMPLETE {save_slot} {STRAWBERRY_END} 06:00", flush=True)
                print(report["report_text"], flush=True)
        else:
            run_day()
    finally:
        os.close(journal_lock)
