"""Compare completed runs from the same morning. Never connect to the game."""

import argparse
import json
from collections import Counter
from pathlib import Path

from ledger import Ledger, check, read_save


def replay(events, opening, closing):
    start = events[0]
    state = start["state"]
    ledger = Ledger(state)
    pending = None
    counts = Counter()
    times = Counter()
    first = None
    legacy = start.get("event") == "launch"
    check(legacy or start.get("event") == "opening", "缺少晨间记录")
    for row in events[1:]:
        if row.get("event") == "paused":
            raise RuntimeError(f"执行中断，需人工核对：{row['reason']}")
        if "command" in row:
            check(pending is None, "前一个动作缺少回执")
            check(row["before"] == state, "相邻记录的现场不连续")
            if first is None:
                first = row["t"]
            pending = row
        elif "after" in row:
            check(pending is not None, "缺少动作意图")
            command = pending["command"]
            ledger.apply(command, pending["args"], state, row["after"], row["result"])
            state = row["after"]
            counts[command] += 1
            times[command] += row["t"] - pending["t"]
            pending = None
    if pending:
        raise RuntimeError(f"{pending['command']} 缺少回执，需核对现场")
    ledger.verify(opening, closing)
    end = events[-1]
    stats = ledger.summary()
    report = {
        "confirmed": stats,
        "closing": closing,
        "actions": sum(counts.values()),
        "counts": dict(counts),
        "action_times_s": {k: round(v, 3) for k, v in times.items()},
        "first_command_s": round(first - start["t"] if legacy else first, 4),
    }
    if legacy:
        check(end.get("event") == "exit" and end["code"] == 0, "旧版未正常结束")
        result = next(r for r in events if r.get("event") == "result")
        check(not result["error"], "旧版模型报错")
        report.update(elapsed_s=round(result["t"] - start["t"], 3), models=result["models"])
    else:
        check(end.get("event") == "settled", "没有最终结算记录")
        check(
            end["actions"] == report["actions"] and all(end[k] == v for k, v in stats.items()),
            "汇总与回放不符",
        )
        for k in ("elapsed_s", "game_elapsed_s", "decisions", "idle", "ready_ale", "blocked", "issues"):
            if k in end:
                report[k] = end[k]
    return report


def compare(opening, runs):
    results = []
    reference = None
    for trace, closing in runs:
        events = [json.loads(line) for line in trace.read_text().splitlines()]
        check(events, "空的动作记录")
        # The older recorder did not emit stamina.
        state = events[0]["state"].copy()
        state.pop("stamina", None)
        if reference is None:
            reference = state
        check(reference == state, "起点不同，无法直接比较")
        r = replay(events, opening, read_save(closing))
        if results:
            baseline = results[0]
            r["seconds_saved"] = round(baseline["elapsed_s"] - r["elapsed_s"], 3)
            r["shortfall"] = {
                k: baseline["confirmed"][k] - r["confirmed"][k]
                for k in ("picked", "filled", "collected", "shipped_ale", "received")
                if r["confirmed"][k] < baseline["confirmed"][k]
            }
        results.append(r)
    return {"opening": opening, "runs": results}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description="用同一晨档对照实跑结果，首轮为基准")
    parser.add_argument("opening", type=Path)
    parser.add_argument(
        "--run", nargs=2, metavar=("TRACE", "CLOSING_SAVE"), action="append", type=Path, required=True
    )
    args = parser.parse_args()
    print(json.dumps(compare(read_save(args.opening), args.run), ensure_ascii=False, indent=2))
