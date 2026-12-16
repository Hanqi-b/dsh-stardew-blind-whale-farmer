"""Read the Shanghai spring runner's journal without competing for game actions."""

import base64
import json
import os
import re
import subprocess
import sys
import time
from datetime import datetime
from pathlib import Path
from zoneinfo import ZoneInfo


def inspect_run(path, active, now):
    last = state = completion = None
    with path.open() as stream:
        for line in stream:
            if not line.endswith("\n"):
                break
            last = json.loads(line)
            for key in ("after", "before", "morning", "handoff", "resuming", "summer_can", "hops_done"):
                if key in last:
                    state = last[key]
            if last.get("summer_design") == 1 or "summer_can" in last or "hops_done" in last:
                completion = last
    if not state or not last:
        raise ValueError("没有可核对的运行记录")
    age = int(now - last["ts"])
    status = "running"
    if "paused" in last:
        status = "paused"
    elif not active:
        finished = state["season"] == "summer" and completion is last and (
            state["day"] == 1 or "hops_done" in last
        )
        status = "finished" if finished else "stopped"
    elif age > 600:
        # A normal action can take up to 480 seconds. Do not interrupt a slow batch.
        status = "stalled"
    return {
        "status": status,
        "time": last["ts"],
        "age_seconds": age,
        "game": [state[k] for k in ("season", "day", "clock", "cash")],
        "event": last.get("paused", last.get("command", next(k for k in last if k != "ts"))),
    }


def server(run, slot):
    folder = Path.home() / ".local/state/stardew-live" / run
    if json.loads((folder / "new.json").read_text())["slot"] != slot:
        raise ValueError("存档不符")
    os.environ["XDG_RUNTIME_DIR"] = f"/run/user/{os.getuid()}"
    runners = ["summer-brew", "summer-brew-high"] if (folder / "summer-run").is_file() else ["spring-brew"]
    units = subprocess.run(
        ["systemctl", "--user", "is-active", *(r + ".service" for r in runners)],
        capture_output=True, text=True, timeout=6,
    ).stdout.splitlines()
    if len(units) != len(runners) or set(units) - {"active", "activating", "inactive", "failed", "deactivating"}:
        raise RuntimeError("无法读取执行器状态")
    return inspect_run(folder / "trace.jsonl", any(u not in ("inactive", "failed") for u in units), time.time())


def query(action, *args):
    cli = os.environ.get("STARDEW_TCCLI", "tccli")
    return json.loads(subprocess.check_output(
        [str(cli), "tat", action, *args, "--profile", os.environ["STARDEW_TC_PROFILE"], "--region", "ap-shanghai"],
        timeout=20, stderr=subprocess.PIPE,
    ))


def check(run, slot):
    if not all(re.fullmatch(r"[A-Za-z0-9_-]+", v) for v in (run, slot)):
        raise ValueError("无效的运行目录或存档名")
    source = Path(__file__).read_text().split("\ndef query(")[0]
    cmd = (
        "#!/bin/bash\n"
        "sudo -n -Hu stardew-live python3 -B - <<'PY'\n"
        f"{source}\nprint(json.dumps(server({run!r}, {slot!r})))\nPY\n"
    )
    invocation = query(
        "RunCommand", "--Content", base64.b64encode(cmd.encode()).decode(),
        "--CommandType", "SHELL", "--InstanceIds", json.dumps([os.environ["STARDEW_TC_INSTANCE"]]),
        "--Timeout", "20", "--CommandName", "StardewReadStatus", "--SaveCommand", "false",
    )["InvocationId"]
    for _ in range(8):
        time.sleep(2)
        filters = [{"Name": "invocation-id", "Values": [invocation]}]
        tasks = query("DescribeInvocationTasks", "--Filters", json.dumps(filters), "--HideOutput", "false")
        for task in tasks["InvocationTaskSet"]:
            if task["TaskStatus"] in ("RUNNING", "PENDING", "DELIVERING"):
                continue
            result = task["TaskResult"]
            if task["TaskStatus"] != "SUCCESS" or result["ExitCode"] != 0:
                raise RuntimeError("远端状态读取失败")
            data = json.loads(base64.b64decode(result["Output"]))
            data["time"] = datetime.fromtimestamp(data["time"], ZoneInfo("Europe/Paris")).isoformat()
            return data
    raise TimeoutError("上海服状态查询超时")


if __name__ == "__main__":
    try:
        report = check(*sys.argv[1:])
    except Exception as error:
        report = {"status": "unknown", "error": type(error).__name__}
    print(json.dumps(report, ensure_ascii=False))
    sys.exit(0 if report["status"] in ("running", "finished") else 1)
