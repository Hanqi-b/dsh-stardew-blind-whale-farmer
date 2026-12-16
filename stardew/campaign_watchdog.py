"""Supervise one server-side campaign and recover it if the game loop stops."""

from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import sys
from tempfile import TemporaryDirectory
from urllib.request import ProxyHandler, Request, build_opener

from campaign import write_progress
from daily_journal import shift
from saved_inventory import _read_snapshot


HTTP = build_opener(ProxyHandler({}))
BASE = "http://127.0.0.1:18080"
POLL_SECONDS = 10
STALE_MS = 60_000
CONFIRMATIONS = 3
MAX_RECOVERIES_PER_DAY = 2
WORKER_LOCK = "STARDEW_WATCHDOG_LOCK_FD"
WORKER_SLOT = "STARDEW_WATCHDOG_SLOT_FILE"
RESTORE_SLOT = "stardew-live-restore-slot"
GAME_SERVICE = "stardew-game.service"


def request(path, payload=None):
    body = None if payload is None else json.dumps(payload).encode()
    req = Request(BASE + path, data=body, headers={"Content-Type": "application/json", "Accept": "application/json"})
    with HTTP.open(req, timeout=5) as response:
        return json.load(response)


def stale_for_slot(health, slot):
    age = health.get("mainThreadAgeMs")
    return (health.get("saveSlot") == slot and health.get("playerInControl") is False
            and type(age) is int and age >= STALE_MS)


def checkpoint(journal, slot):
    root = journal / "存档" / slot
    progress = json.loads((root / "行程.json").read_text(encoding="utf-8"))
    if progress["status"] != "running" or progress["remaining"] < 1:
        raise ValueError("行程已经结束，无需恢复")
    if not re.fullmatch(r"[0-9a-f]{32}", progress["id"]):
        raise ValueError("行程回执标识无效")
    _, saved = _read_snapshot(slot)
    season = {"spring": "春", "summer": "夏", "fall": "秋", "winter": "冬"}[saved["season"]]
    day = f"第{saved['year']}年{season}{saved['day']}日"
    if day != progress["day"] and not (progress["pending"] and day == shift(progress["day"], 1)):
        raise ValueError(f"已落盘的 {day} 与当前行程 {progress['day']} 不匹配")
    return root, progress, day


def archive_unsaved_day(root, progress, day, backup):
    if not progress["pending"] or day != progress["day"]:
        return
    receipts = root / "行程回执" / progress["id"]
    actions = receipts / f"{day}.jsonl"
    messages = receipts / "通信.jsonl"
    if messages.exists():
        shutil.copy2(messages, backup / messages.name)
        kept = []
        for line in messages.read_text(encoding="utf-8").splitlines(keepends=True):
            try:
                msg = json.loads(line)
            except json.JSONDecodeError:
                if not line.endswith("\n"):
                    continue
                raise
            if msg.get("day") != day or msg.get("from") != "执行 agent":
                kept.append(line.rstrip("\n") + "\n")
        temp = messages.with_suffix(".recovery")
        temp.write_text("".join(kept), encoding="utf-8")
        temp.replace(messages)
    if actions.exists():
        actions.replace(backup / actions.name)
    progress["pending"] = False
    progress.pop("review_pending", None)
    write_progress(root / "行程.json", progress)


def stop_worker(worker):
    if worker.poll() is not None:
        return
    try:
        os.killpg(worker.pid, signal.SIGTERM)
    except ProcessLookupError:
        pass
    try:
        worker.wait(timeout=10)
    except subprocess.TimeoutExpired:
        pass
    try:
        os.killpg(worker.pid, signal.SIGKILL)
    except ProcessLookupError:
        pass
    worker.wait()


def recover(journal, slot, runtime):
    root, progress, day = checkpoint(journal, slot)
    archive = root / "归档" / "故障恢复"
    backup = archive / datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%S%fZ")
    backup.mkdir(parents=True)
    save = Path.home() / ".config/StardewValley/Saves" / slot
    shutil.copytree(save, backup / slot)
    shutil.copy2(root / "行程.json", backup / "行程.json")
    restore_slot = runtime / RESTORE_SLOT
    with restore_slot.open("x", encoding="utf-8") as hint:
        hint.write(slot + "\n")
    try:
        subprocess.run(["systemctl", "--user", "restart", GAME_SERVICE], check=True, timeout=125)
    finally:
        restore_slot.unlink(missing_ok=True)
    health = request("/health")
    if health.get("saveSlot") != slot or health.get("playerInControl") is not False:
        raise RuntimeError(f"游戏重启后未确认载入 {slot}")
    state = request("/mcp", {"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                             "params": {"name": "get_state", "arguments": {"section": "basic", "full": True}}})
    content = state["result"]["content"][0]["text"]
    root, progress, day = checkpoint(journal, slot)
    if not re.search(rf"^时间：{re.escape(day)} 06:00\b", content, re.M):
        raise RuntimeError(f"游戏重启后未确认 {day} 06:00")
    archive_unsaved_day(root, progress, day, backup)
    print(f"WATCHDOG_RESUME {slot} {day} 06:00 backup={backup}", flush=True)


def supervise(command, journal, lock_fd):
    runtime = Path(os.environ["XDG_RUNTIME_DIR"])
    attempts = {}
    with TemporaryDirectory(prefix="stardew-watchdog-", dir=runtime) as temporary:
        marker = Path(temporary) / "slot"
        env = {**os.environ, WORKER_LOCK: str(lock_fd), WORKER_SLOT: str(marker)}
        while True:
            worker = subprocess.Popen(command, env=env, pass_fds=(lock_fd,), start_new_session=True)
            slot = None
            consecutive = 0
            try:
                while True:
                    try:
                        return worker.wait(timeout=POLL_SECONDS)
                    except subprocess.TimeoutExpired:
                        pass
                    try:
                        active = marker.read_text(encoding="utf-8").strip()
                        if not re.fullmatch(r"[A-Za-z0-9_]+", active):
                            raise ValueError("无效存档槽")
                        health = request("/health")
                    except (OSError, ValueError):
                        consecutive = 0
                        continue
                    if active != slot:
                        slot = active
                        consecutive = 0
                    consecutive = consecutive + 1 if stale_for_slot(health, slot) else 0
                    if consecutive < CONFIRMATIONS:
                        continue
                    try:
                        _, _, day = checkpoint(journal, slot)
                    except (OSError, ValueError, KeyError) as error:
                        print(f"WATCHDOG_CHECKPOINT_UNAVAILABLE {error}", flush=True)
                        consecutive = 0
                        continue
                    break
            finally:
                stop_worker(worker)
            key = (slot, day)
            attempts[key] = attempts.get(key, 0) + 1
            if attempts[key] > MAX_RECOVERIES_PER_DAY:
                raise RuntimeError(f"{slot} 在 {day} 恢复两次后仍卡住，保留存档和回执")
            print(f"WATCHDOG_MAIN_THREAD_STALLED {slot} {day} age_ms={health['mainThreadAgeMs']}", flush=True)
            marker.unlink(missing_ok=True)
            recover(journal, slot, runtime)
            command = [*command[:2], "--save-slot", slot, "--resume"]
