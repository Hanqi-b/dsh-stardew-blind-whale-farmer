#!/usr/bin/env python3
import json
import os
from pathlib import Path
import re
import sys
from urllib.request import ProxyHandler, Request, build_opener
from uuid import uuid4

from campaign import append_record
from daily_journal import DATE, JOURNAL, read_receipts, update_journal
from saved_inventory import INVENTORY_TOOLS, INVENTORY_TOOL_NAMES, query_inventory
from game_evidence import DEPENDENCIES, snapshot
from hops_layout import PLAN_SCHEMA as HOPS_LAYOUT_SCHEMA, PLAN_TOOL as HOPS_LAYOUT_TOOL, SNAPSHOT_TOOL, decode_snapshot, plan_hops
from hops_layout import BATCH_SCHEMA, BATCH_TOOL, work_hops_batch


URL = "http://127.0.0.1:18080/mcp"
HTTP = build_opener(ProxyHandler({}))
PLAN = "act_with_follow_up"
JOURNAL_TOOL = "write_daily_journal"
PEER_TOOL = "peer_message"
BRANCHES = ("on_true", "on_false", "on_exception")
EXCLUDED = {"load_save", "toggle_ai", "cancel_action", "play_for", "wait", PLAN}
READ_ONLY = {"get_state", "get_guide", "craft_plan", "map_info", "list_chests", "storage_info", SNAPSHOT_TOOL, HOPS_LAYOUT_TOOL}
NIGHT_TOOLS = READ_ONLY | {"choose_profession", "dialogue", "menu_click", "close_menu", "skip_event",
                           "list_machines", "gift_info", "bundle_info"}
TIME = r"(?:[01]\d|2[0-5]):[0-5]\d"
ACTION = {
    "type": "object",
    "properties": {"tool": {"type": "string"}, "arguments": {"type": "object"}},
    "required": ["tool"],
    "additionalProperties": False,
}
SCHEMA = {
    "name": PLAN,
    "description": "先声明一个游戏动作及结果分支，工具等待实际结果后最多执行一条后续。"
                   "true=明确成功，false=游戏明确拒绝或未完成，exception=异常或结果未知。"
                   "异常分支只能读状态。长动作通过流式响应等待，不用额外 wait。"
                   "only_after 指定本游戏日最早执行时间，默认只检查；明确传 wait_until=true 才调用 wait 推进游戏钟。"
                   "午夜后的一点写 25:00。",
    "inputSchema": {
        "type": "object",
        "properties": {"action": ACTION, **{name: ACTION for name in BRANCHES},
                       "only_after": {"type": "string", "pattern": f"^{TIME}$"},
                       "wait_until": {"type": "boolean"}},
        "required": ["action"],
        "additionalProperties": False,
    },
}
JOURNAL_SCHEMA = {
    "name": JOURNAL_TOOL,
    "description": "goals 在开局用 items 写目标；regrets 在确认次日 06:00 后用 results 逐项写实际结果，用 items 写遗憾和补救。日期由游戏确认。",
    "inputSchema": {
        "type": "object",
        "properties": {
            "section": {"type": "string", "enum": ["goals", "regrets"]},
            "items": {"type": "array", "items": {"type": "string", "minLength": 1, "maxLength": 220},
                      "minItems": 1, "maxItems": 3},
            "results": {"type": "array", "items": {"type": "string", "minLength": 1, "maxLength": 220},
                        "minItems": 1, "maxItems": 6, "description": "regrets 必填。记录完成或未完成的事项及时间、数量、位置或其他依据。"},
        },
        "required": ["section", "items"],
        "additionalProperties": False,
    },
}
PEER_SCHEMA = {
    "name": PEER_TOOL,
    "description": "给指挥 agent 发消息。confirm 表示认可建议，result 汇报发现，revise 提出修订并在存档后重新协商。",
    "inputSchema": {
        "type": "object",
        "properties": {"kind": {"type": "string", "enum": ["confirm", "result", "revise"]},
                       "text": {"type": "string", "minLength": 1, "maxLength": 220},
                       "affects": {"type": "array", "items": {"type": "string", "enum": list(DEPENDENCIES)},
                                   "description": "revise 影响的状态字段；省略表示无法限定范围"}},
        "required": ["kind", "text"],
        "additionalProperties": False,
    },
}


def forward(message):
    headers = {"Content-Type": "application/json", "Accept": "application/json, text/event-stream"}
    with HTTP.open(Request(URL, data=json.dumps(message).encode(), headers=headers), timeout=35) as response:
        if response.status == 202:
            return None
        if response.headers.get_content_type() != "text/event-stream":
            return json.load(response)
        for line in response:
            if line.startswith(b"data:"):
                return json.loads(line[5:])
    raise ValueError("MCP stream ended before the outcome arrived")


def rpc(method, params=None, *, send=None):
    response = (send or forward)({"jsonrpc": "2.0", "id": 1, "method": method, "params": params or {}})
    return response["result"]


def action_result(call, *, send=None):
    name = call["tool"]
    try:
        reply = rpc("tools/call", {"name": name, "arguments": call.get("arguments", {})}, send=send)
        text = reply["content"][0]["text"]
    except (OSError, ValueError, KeyError, IndexError, TypeError):
        return {"tool": name, "outcome": "exception", "text": "通信中断或响应异常，游戏可能已经执行了动作。先读状态。"}
    return result_from_reply(name, reply, text)


def day_action_guard(opening, send):
    closing = False

    def dispatch(message):
        nonlocal closing
        if not opening or message.get("method") != "tools/call":
            return send(message)
        name = message.get("params", {}).get("name")
        if closing and name not in NIGHT_TOOLS:
            return {"jsonrpc": "2.0", "id": message.get("id"), "result": {
                "content": [{"type": "text", "text": "失败：当天正在结算或已结束。只可处理夜间界面、查状态并写交接。"}],
                "isError": True,
            }}
        if name == "sleep":
            # A transport failure can arrive after the game has already started sleeping.
            closing = True
        response = send(message)
        content = (response or {}).get("result", {}).get("content", [])
        text = "\n".join(block.get("text", "") for block in content)
        if name == "sleep" and text.startswith("失败：") and not any(
            marker in text for marker in ("动作超时", "已中止", "上一个动作", "本次游玩已经结束")
        ):
            closing = False
        if name == "get_state":
            date = re.search(rf"^时间：({DATE}) ", text, re.MULTILINE)
            if date and date[1] != opening:
                closing = True
        return response

    return dispatch


def result_from_reply(name, reply, text):
    if "还在游戏里执行" in text or text.startswith(("出错", "错误")):
        outcome = "exception"
    elif text.startswith("失败") or "等待被打断" in text:
        outcome = "false"
    elif text.startswith("成功") or name in READ_ONLY and not reply.get("isError"):
        outcome = "true"
    else:
        outcome = "exception"
    result = {"tool": name, "outcome": outcome, "text": text, "action_id": uuid4().hex}
    structured = reply.get("structuredContent")
    effects = structured.get("action_effects") if isinstance(structured, dict) else None
    if isinstance(effects, dict):
        effects = [effects]
    if isinstance(effects, list):
        result["action_effects"] = [effect for effect in effects if isinstance(effect, dict)]
    return result


def clock():
    state = action_result({"tool": "get_state", "arguments": {"section": "basic"}})
    matched = re.search(r"时间：(第\d+年[春夏秋冬]\d+日) (" + TIME + r")(\(次日\))?", state["text"])
    if state["outcome"] != "true" or not matched or "【正在执行】" in state["text"]:
        raise ValueError("实时游戏时间不可确认，或者上一动作仍在执行")
    day, hour, after_midnight = matched.groups()
    if after_midnight:
        hour = f"{24 + int(hour[:2]):02d}{hour[2:]}"
    return day, hour


def run_plan(params, allowed, execute=action_result):
    if not isinstance(params, dict) or set(params) - {"action", *BRANCHES, "only_after", "wait_until"} or "action" not in params:
        raise ValueError("需要 action，可选三个分支和时间条件")
    for key in ("action", *BRANCHES):
        if key not in params:
            continue
        call = params[key]
        if (not isinstance(call, dict) or set(call) - {"tool", "arguments"}
                or not isinstance(call.get("tool"), str) or call["tool"] not in allowed or call["tool"] in EXCLUDED
                or not isinstance(call.get("arguments", {}), dict)):
            raise ValueError(f"{key} 需要有效的游戏工具和对象参数")
        if key == "on_exception" and call["tool"] not in READ_ONLY:
            raise ValueError("结果未知时，后续只能读状态")
    earliest = params.get("only_after")
    wait = params.get("wait_until", False)
    if not isinstance(wait, bool) or (wait and earliest is None):
        raise ValueError("wait_until 要使用布尔值，启用时必须填写 only_after")
    if earliest is not None:
        if not isinstance(earliest, str) or not re.fullmatch(TIME, earliest):
            raise ValueError("only_after 要用 09:00 这种游戏时间")
        day, now = clock()
        if now < earliest:
            if not wait:
                return {"outcome": "not_due", "current_time": now, "only_after": earliest}
            waited = execute({"tool": "wait", "arguments": {"until": earliest}})
            if waited["outcome"] != "true":
                return {"outcome": "not_due", "wait": waited}
            current_day, now = clock()
            if current_day != day or now < earliest:
                return {"outcome": "not_due", "current_time": now, "wait": waited}
    result = execute(params["action"])
    plan = {"outcome": result["outcome"], "action": result}
    branch = params.get("on_" + result["outcome"])
    if branch is not None:
        plan["follow_up"] = execute(branch)
    return plan


def record_plan(trace, result):
    if not trace:
        return
    row = {"outcome": result["outcome"], "action": result.get("action", {}).get("tool"),
           "follow_up": result.get("follow_up", {}).get("tool"),
           "follow_up_outcome": result.get("follow_up", {}).get("outcome")}
    try:
        with trace.open("a", encoding="utf-8") as log:
            log.write(json.dumps(row) + "\n")
    except OSError:
        pass


def record_state(path, opening, event, text=None):
    if not path:
        return
    try:
        if text is None:
            sections = "basic,inventory" if event == "before_fish" else "basic,crops,location"
            state = action_result({"tool": "get_state", "arguments": {"section": sections, "full": True}})
            if state["outcome"] != "true":
                return
            text = state["text"]
        data = snapshot(text)
        if data["day"] == opening:
            data.pop("text")
            data.pop("inventory")
            append_record(path, {"event": event, "state": data})
    except (OSError, RuntimeError, ValueError):
        pass  # Missing checkpoints are reported as insufficient evidence.


def record_result(path, opening, result):
    if not path:
        return
    name, outcome, text = result["tool"], result["outcome"], result["text"]
    if name == "get_state" and outcome == "true":
        record_state(path, opening, name, text)
    effects = result.get("action_effects", [])
    if isinstance(effects, dict):
        effects = [effects]
    if not isinstance(effects, list):
        effects = []
    effects = [effect for effect in effects if isinstance(effect, dict)]
    if name in READ_ONLY and not effects:
        return
    try:
        previous = read_receipts(path)
        seen = set()
        for row in previous:
            prior = row.get("action_effects", [])
            if isinstance(prior, dict):
                prior = [prior]
            if isinstance(prior, list):
                seen.update(effect["action_id"] for effect in prior
                            if isinstance(effect, dict) and isinstance(effect.get("action_id"), str))
        fresh = []
        for effect in effects:
            identity = effect.get("action_id")
            if isinstance(identity, str):
                if identity in seen:
                    continue
                seen.add(identity)
            fresh.append(effect)
        if effects and not fresh:
            return
        effects = fresh
        action_id = result.get("action_id")
        if action_id and any(row.get("action_id") == action_id for row in previous):
            return
        if name in READ_ONLY and not effects:
            return
        row = {"tool": name, "outcome": outcome, "text": text[:4000], "day": opening}
        if action_id:
            row["action_id"] = action_id
        if effects:
            row["action_effects"] = effects
        append_record(path, row)
    except OSError:
        return
    if outcome == "true" and name in ("sell", "buy", "water_crops"):
        record_state(path, opening, "after_" + name)


def send_peer_message(path, day, args):
    if (not isinstance(args, dict) or not {"kind", "text"} <= args.keys() or set(args) - {"kind", "text", "affects"}
            or args["kind"] not in ("confirm", "result", "revise")
            or not isinstance(args["text"], str) or not 1 <= len(args["text"].strip()) <= 220
            or len(args["text"].splitlines()) != 1):
        raise ValueError("消息需要有效类型和 1–220 字的单行文字")
    affects = args.get("affects", [])
    if not isinstance(affects, list) or any(key not in DEPENDENCIES for key in affects):
        raise ValueError("affects 需填写已列出的状态字段")
    append_record(path, {"from": "执行 agent", "day": day, "kind": args["kind"], "text": args["text"].strip(), "affects": affects})
    return "已写入共享消息；指挥 agent 在下一次规划时可读取。"


def serve(trace=None, opening=None, receipt_path=None, messages_path=None, *, save_slot=""):
    if opening and receipt_path is None:
        # A bare run_day has no campaign; keep its receipts inside this save's journal root.
        receipt_path = JOURNAL / "行动回执" / f"{opening}.jsonl"
    if receipt_path:
        receipt_path.parent.mkdir(parents=True, exist_ok=True)
    allowed = set()
    main_guide_read = False
    craft_plan_available = None
    craft_plan_read = False
    dispatch = day_action_guard(opening, forward)

    def execute(call):
        if call["tool"] == "fish":
            record_state(receipt_path, opening, "before_fish")
        action = action_result(call, send=dispatch)
        record_result(receipt_path, opening, action)
        return action

    def read_farm():
        return decode_snapshot(rpc("tools/call", {"name": SNAPSHOT_TOOL, "arguments": {}}))

    def make_hops_plan(data, count, *, batch=False):
        plan = plan_hops(data, count, batch=batch)
        if receipt_path:
            detail = f"成功：规划了 {plan['new_tiles']}/{plan['requested']} 格新增啤酒花。"
            if batch:
                detail += f"本块 {plan['batch_tiles']} 格，待翻 {plan['tiles_to_till']} 格。"
            append_record(receipt_path, {"tool": HOPS_LAYOUT_TOOL, "outcome": "true", "day": opening, "text": detail})
        return plan

    for line in sys.stdin:
        try:
            message = json.loads(line)
        except ValueError:
            continue
        if not isinstance(message, dict):
            continue
        identifier = message.get("id")
        try:
            spec = message.get("params", {})
            method = message.get("method")
            name = spec.get("name")
            inventory_query = method == "tools/call" and name in INVENTORY_TOOL_NAMES
            needs_craft_plan = (method == "tools/call" and opening and not inventory_query and name not in READ_ONLY
                                and name != PEER_TOOL
                                and (name != JOURNAL_TOOL or (spec.get("arguments") or {}).get("section") == "goals"))
            if needs_craft_plan and main_guide_read and craft_plan_available is None:
                allowed = {item["name"] for item in rpc("tools/list")["tools"]}
                craft_plan_available = "craft_plan" in allowed
            if inventory_query:
                try:
                    data = query_inventory(save_slot, name, spec.get("arguments", {}))
                    reply = {"content": [{"type": "text", "text": json.dumps(data, ensure_ascii=False)}]}
                except (OSError, ValueError, SyntaxError, TypeError) as exc:
                    reply = {"content": [{"type": "text", "text": str(exc)}], "isError": True}
                response = {"jsonrpc": "2.0", "id": identifier, "result": reply}
            elif method == "tools/call" and name == HOPS_LAYOUT_TOOL:
                try:
                    args = spec.get("arguments") or {}
                    plan = make_hops_plan(read_farm(), args.get("count", 80))
                    reply = {"content": [{"type": "text", "text": json.dumps(plan, ensure_ascii=False)}]}
                except (OSError, ValueError, KeyError, TypeError) as exc:
                    reply = {"content": [{"type": "text", "text": str(exc)}], "isError": True}
                response = {"jsonrpc": "2.0", "id": identifier, "result": reply}
            elif method == "tools/call" and opening and not main_guide_read and name not in READ_ONLY:
                response = {"jsonrpc": "2.0", "id": identifier, "result": {
                    "content": [{"type": "text", "text": "开局请先调用 get_guide({}) 读主攻略，再写日记或执行动作。"}],
                    "isError": True,
                }}
            elif needs_craft_plan and craft_plan_available and not craft_plan_read:
                response = {"jsonrpc": "2.0", "id": identifier, "result": {
                    "content": [{"type": "text", "text": "开局请先调用 craft_plan({}) 读取制作计划，再写今日目标或执行动作。"}],
                    "isError": True,
                }}
            elif method == "tools/call" and (name in (PLAN, BATCH_TOOL) or name == JOURNAL_TOOL and opening
                                              or name == PEER_TOOL and messages_path):
                try:
                    if name == JOURNAL_TOOL:
                        value = update_journal(opening, clock, spec.get("arguments"), receipt_path=receipt_path)
                    elif name == PEER_TOOL:
                        value = send_peer_message(messages_path, opening, spec.get("arguments"))
                    elif name == BATCH_TOOL:
                        batch = work_hops_batch(spec.get("arguments") or {}, read_farm, make_hops_plan, execute)
                        value = json.dumps(batch, ensure_ascii=False)
                    else:
                        if not allowed:
                            allowed = {item["name"] for item in rpc("tools/list")["tools"]}
                        result = run_plan(spec.get("arguments"), allowed, execute)
                        record_plan(trace, result)
                        value = json.dumps(result, ensure_ascii=False)
                    reply = {"content": [{"type": "text", "text": value}], "isError": False}
                except ValueError as failure:
                    reply = {"content": [{"type": "text", "text": str(failure)}], "isError": True}
                response = {"jsonrpc": "2.0", "id": identifier, "result": reply}
            else:
                if method == "tools/call" and name == "fish":
                    record_state(receipt_path, opening, "before_fish")
                response = dispatch(message)
                if method == "tools/call" and opening:
                    result = (response or {}).get("result", {})
                    text = "\n".join(block.get("text", "") for block in result.get("content", []))
                    if not result.get("isError"):
                        if name == "get_guide" and not main_guide_read and not (spec.get("arguments") or {}).get("topic"):
                            main_guide_read = bool(re.search(r"^## 游戏常识\s*$", text, re.MULTILINE))
                        if (name == "craft_plan" and not (spec.get("arguments") or {})
                                and result_from_reply(name, result, text)["outcome"] == "true"):
                            craft_plan_read = True
                            craft_plan_available = True
                    record_result(receipt_path, opening, result_from_reply(name, result, text))
                if method == "tools/list" and "result" in response:
                    tools = response["result"]["tools"]
                    allowed = {item["name"] for item in tools}
                    craft_plan_available = "craft_plan" in allowed
                    tools.append(SCHEMA)
                    if opening:
                        tools.append(JOURNAL_SCHEMA)
                    if messages_path:
                        tools.append(PEER_SCHEMA)
                    if save_slot:
                        tools.extend(INVENTORY_TOOLS)
                    if SNAPSHOT_TOOL in allowed:
                        tools.extend((HOPS_LAYOUT_SCHEMA, BATCH_SCHEMA))
        except (OSError, ValueError, KeyError, TypeError):
            response = {"jsonrpc": "2.0", "id": identifier,
                        "error": {"code": -32000, "message": "当前游戏工具未返回可确认结果。先读游戏状态。"}}
        if identifier is not None and response is not None:
            print(json.dumps(response, ensure_ascii=False), flush=True)


if __name__ == "__main__":
    serve(Path(sys.argv[1]) if len(sys.argv) > 1 else None, sys.argv[2] if len(sys.argv) > 2 else None,
          Path(sys.argv[3]) if len(sys.argv) > 3 and sys.argv[3] else None,
          Path(sys.argv[4]) if len(sys.argv) > 4 else None, save_slot=os.environ.get("STARDEW_SAVE_SLOT", ""))
