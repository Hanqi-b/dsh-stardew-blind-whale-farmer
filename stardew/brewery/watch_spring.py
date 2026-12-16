"""One check per user timer activation. No game commands or model calls."""

import fcntl
import hashlib
import json
import os
import sys
import time
import urllib.request
from datetime import datetime
from pathlib import Path
from zoneinfo import ZoneInfo

from check_spring import server

RECIPIENT = os.environ.get("STARDEW_ALERT_TO", "")
CONFIG = Path.home() / ".config/stardew-live/oakbrew-email59.json"


def api(config, endpoint, payload=None):
    if endpoint == "send" and not RECIPIENT:
        raise ValueError("Set STARDEW_ALERT_TO before sending alerts")
    request = urllib.request.Request(
        "https://email59.com/v1/" + endpoint,
        data=json.dumps(payload).encode() if payload else None,
        headers={
            "Content-Type": "application/json",
            "Authorization": "Bearer " + config["api_key"],
            "User-Agent": "OakBrew/1.0",
        },
    )
    with urllib.request.urlopen(request, timeout=20) as response:
        return json.load(response)


def message(event, recovered):
    season, day, clock, cash = event["game"]
    season = {"spring": "春", "summer": "夏"}.get(season, season)
    status = {"paused": "已暂停", "finished": "已完成", "stopped": "执行器已停止"}[event["status"]]
    subject = f"星露谷 {status} · {season} {day} 日 {clock} [{event['id'][:10]}]"
    when = datetime.fromtimestamp(event["time"], ZoneInfo("Europe/Paris"))
    body = (
        f'上海服 {event["slot"]} {status}\n最后记录于巴黎时间 {when:%Y-%m-%d %H:%M:%S}\n'
        f'游戏进度 {season} {day} 日 {clock}，资金 {cash}g\n{event["reason"]}'
    )
    if recovered:
        body += "\n\n这封邮件是补发的。发信时，OakBrew 已从原档继续运行。"
    return {"from": "oakbrew-alerts", "to": RECIPIENT, "subject": subject, "text": body}


def save(path, state):
    tmp = path.with_suffix(".tmp")
    with tmp.open("w") as stream:
        json.dump(state, stream, ensure_ascii=False)
        stream.flush()
        os.fsync(stream.fileno())
    tmp.replace(path)


def check(folder, slot, config=CONFIG):
    path = folder / "stop-mail.json"
    state = json.loads(path.read_text()) if path.exists() else {"pending": []}
    info = server(folder.name, slot)
    # Routine overnight work and a verified summer handoff need no email.
    expected = info["status"] == "finished" and info.get("event") == "hops_done"
    if not expected and info["status"] in ("paused", "stopped", "finished"):
        key = hashlib.sha256(f'{folder.name}/{slot}/{info["time"]}'.encode()).hexdigest()
        if state.get("last") != key:
            reason = "已到达夏 1 日目标。" if info["status"] == "finished" else "执行器已退出。"
            if info["status"] == "paused":
                reason = str(info["event"]).partition("\n")[0][:160]
            state["pending"].append(dict(id=key, slot=slot, reason=reason,
                                         game=info["game"], time=info["time"], status=info["status"]))
            state["last"] = key
            save(path, state)
            print("stop recorded", key[:12])
    if not state["pending"] or not config.exists():
        return
    meta = config.stat()
    if meta.st_uid != os.getuid() or meta.st_mode & 0o077:
        raise PermissionError("Mail configuration must be private")
    settings = json.loads(config.read_text())
    while state["pending"]:
        event = state["pending"][0]
        now = int(time.time())
        if now < event.get("next_attempt", 0):
            break
        # This account is exclusive to this locked, serial queue. On a lost
        # response, a higher send count in the same UTC day means it went out.
        account = api(settings, "account")
        previous = event.get("before")
        current = [account["resets_at"], account["sent_today"]]
        if previous and previous[0] == current[0] and current[1] > previous[1]:
            receipt = "account-counter"
        else:
            event["next_attempt"] = now + (600 if previous else 120)
            event["before"] = current
            save(path, state)
            result = api(settings, "send", message(event, info["status"] == "running"))
            if result.get("status") != "sent" or not result.get("id"):
                raise RuntimeError("mail not acknowledged")
            receipt = result["id"]
        state["receipt"] = receipt
        state["sent"] = state["pending"].pop(0)["id"]
        save(path, state)
        print("mail accepted", event["id"][:12])


if __name__ == "__main__":
    os.umask(0o077)
    run, slot = sys.argv[1:]
    folder = Path.home() / ".local/state/stardew-live" / run
    try:
        with (folder / "stop-mail.lock").open("a") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            check(folder, slot)
    except Exception as error:
        sys.exit("watch failed: " + type(error).__name__)
