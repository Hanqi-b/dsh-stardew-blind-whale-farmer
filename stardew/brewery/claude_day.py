"""One bounded Claude-DS plan, locally executed and independently reconciled."""

import argparse
import fcntl
import json
import os
import re
import subprocess
from contextlib import ExitStack
from pathlib import Path
from xml.etree import ElementTree as ET

from ledger import read_save
from live import check_owner, request, require
from shift import Order, ProductionDay

DECISION_SECONDS = 180
EFFORT = "high"
COMPACT_WINDOW = 300_000


def planner_environment():
    env = os.environ.copy()
    for name in ("DISABLE_AUTO_COMPACT", "DISABLE_COMPACT", "CLAUDE_AUTOCOMPACT_PCT_OVERRIDE"):
        env.pop(name, None)
    env.update(
        CLAUDE_CODE_EFFORT_LEVEL=EFFORT,
        CLAUDE_CODE_SUBAGENT_EFFORT=EFFORT,
        CLAUDE_CODE_MAX_CONTEXT_TOKENS="1000000",
        CLAUDE_CODE_AUTO_COMPACT_WINDOW=str(COMPACT_WINDOW),
    )
    return env


def decide(facts, timeout=DECISION_SECONDS):
    """The CLI may choose priorities, never send game commands or attest to results."""
    prompt = """啤酒花农场目标是保收成和提高小桶周转。请快速选一次生产参数。
给出接下来这一段的优先顺序，程序负责执行、核对并可根据现场提前切换。first 可选 brew（先收酒补料）或 harvest（先收田）。batch 选每批收获上限 24、48 或 72。巡桶间隔 review_minutes 选游戏内 120、180 或 240 分钟。依据包括库存、成熟数量、工期和受阻项。只输出 JSON 对象，格式 {"first":"brew","batch":48,"review_minutes":180}。
实况：""" + json.dumps(facts, ensure_ascii=False)
    order, models = ask(prompt, timeout)
    return Order.parse(order), models


def ask(prompt, timeout=DECISION_SECONDS):
    timeout = min(timeout, DECISION_SECONDS)
    prompt = (
        f"必须在 {timeout} 秒内输出最终 JSON 答案。时间不足时直接选择可行的保守方案，省略解释。\n"
        + prompt
    )
    command = [
        os.environ.get("STARDEW_CLAUDE_DS", str(Path.home() / ".local/bin/claude-ds")),
        "--effort",
        EFFORT,
        "-p",
        "--no-session-persistence",
        "--bare",
        "--no-chrome",
        "--disable-slash-commands",
        "--strict-mcp-config",
        "--tools",
        "",
        "--permission-mode",
        "dontAsk",
        "--output-format",
        "json",
    ]
    result = subprocess.run(
        command, input=prompt, text=True, capture_output=True, timeout=timeout, check=True,
        env=planner_environment(),
    )
    data = json.loads(result.stdout)
    if (
        not isinstance(data, dict)
        or data.get("is_error")
        or not data.get("modelUsage")
        or not isinstance(data.get("result"), str)
    ):
        raise ValueError("未取得有效模型决策")
    raw = data["result"].strip()
    match = re.fullmatch(r"```(?:json)?\s*(.+?)\s*```", raw, re.DOTALL)
    return json.loads(match[1] if match else raw), list(data["modelUsage"])


def run(slot, trace, planner=decide):
    require(re.fullmatch(r"[a-zA-Z0-9_]+", slot), "无效存档名")
    home = Path.home()
    path = home / ".config/StardewValley/Saves" / slot / slot
    locks = home / ".local/state/stardew-live"
    locks.mkdir(exist_ok=True, parents=True)
    with ExitStack() as stack:
        journal = os.open(Path(__file__).resolve().parents[1] / "日记", os.O_RDONLY)
        stack.callback(os.close, journal)
        lock = stack.enter_context((locks / "brewery.lock").open("a"))
        for fd in (journal, lock):
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        check_owner(request("/settings")["instance"])
        require(request("/health")["saveSlot"] == slot, "当前存档不符")
        log = stack.enter_context(trace.open("x"))
        day = ProductionDay(log, slot, planner)
        opening = read_save(path)
        day_no = day.day
        require(
            opening["cash"] == day.state["cash"] and date_of(path) == ("1", "summer", str(day_no)),
            "晨档与现场不符",
        )
        try:
            day.work()
            closing = read_save(path)
            expected = ("1", "summer", str(day_no + 1)) if day_no < 28 else ("1", "fall", "1")
            require(date_of(path) == expected, "跨日存档未确认")
            day.ledger.verify(opening, closing)
            report = day.report()
            day.record(event="settled", **report)
            print(json.dumps(report, ensure_ascii=False))
        except Exception as exc:
            day.record(event="paused", reason=str(exc)[:180], confirmed=day.ledger.summary())
            raise


def date_of(path):
    root = ET.parse(path)
    return tuple(root.findtext(k) for k in ("year", "currentSeason", "dayOfMonth"))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--slot", required=True)
    parser.add_argument("--trace", type=Path, required=True)
    args = parser.parse_args()
    run(args.slot, args.trace)
