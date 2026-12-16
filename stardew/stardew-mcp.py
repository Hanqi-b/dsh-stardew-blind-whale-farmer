#!/usr/bin/python3
import json
import os
from pathlib import Path
import re
import sys
from time import monotonic, sleep
from urllib.error import URLError
from urllib.request import ProxyHandler, Request, build_opener


BASE_URL = "http://127.0.0.1:18080/mcp"
TITLE_STATE = "游戏还没有进入存档"
HTTP = build_opener(ProxyHandler({}))


def rpc(method, params=None):
    request = Request(
        BASE_URL,
        data=json.dumps({"jsonrpc": "2.0", "id": 1, "method": method, "params": params or {}}).encode(),
        headers={"Content-Type": "application/json", "Accept": "application/json"},
    )
    with HTTP.open(request, timeout=3) as response:
        payload = json.load(response)
    if "error" in payload:
        raise RuntimeError("Stardew MCP rejected the request")
    return payload["result"]


def tool(name, arguments=None):
    reply = rpc("tools/call", {"name": name, "arguments": arguments or {}})
    return reply["content"][0]["text"], reply.get("isError", False)


def restore():
    saves = Path.home() / ".config/StardewValley/Saves"
    slot = None
    if "XDG_RUNTIME_DIR" in os.environ:
        hint = Path(os.environ["XDG_RUNTIME_DIR"]) / "stardew-live-restore-slot"
        if hint.is_file():
            slot = hint.read_text(encoding="utf-8").strip()
            hint.unlink()
            if not re.fullmatch(r"[A-Za-z0-9_]+", slot) or not (saves / slot / slot).is_file():
                raise ValueError("Requested Stardew save slot is missing or invalid.")
    if not any(entry.is_dir() and (entry / entry.name).is_file() for entry in saves.glob("*")):
        print("Waiting for the first Stardew save.", flush=True)
        return 0

    deadline = monotonic() + 75
    requested = False
    while monotonic() < deadline:
        try:
            state, _ = tool("get_state")
            if TITLE_STATE not in state:
                print("Stardew save is loaded.", flush=True)
                return 0
            if not requested:
                _, error = tool("load_save", {"save": slot} if slot else None)
                requested = not error
        except (URLError, TimeoutError, RuntimeError):
            pass
        sleep(3)
    print("Stardew save did not load within the recovery window.", file=sys.stderr)
    return 1


if __name__ == "__main__":
    if sys.argv[1:] == ["restore"]:
        sys.exit(restore())
    tools = {entry["name"] for entry in rpc("tools/list")["tools"]}
    if not {"get_state", "load_save", "water_crops", "sleep"}.issubset(tools):
        sys.exit("Stardew MCP is missing required tools.")
    state, _ = tool("get_state")
    print(f"Stardew MCP has {len(tools)} tools; {'title screen' if TITLE_STATE in state else 'save loaded'}.")
