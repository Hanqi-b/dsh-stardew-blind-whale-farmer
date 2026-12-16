import json
import os
from pathlib import Path
import re
import shlex
import subprocess
import sys
from tempfile import TemporaryDirectory
from uuid import uuid4


SSH = ["ssh", "-F", str(Path.home() / ".config/stardew-live/admin-ssh-config"), "-o", "BatchMode=yes",
       "-o", "ConnectTimeout=8", "stardew-shanghai"]
REMOTE = """
from hashlib import sha256
import json
from pathlib import Path
import sys
from time import monotonic, sleep
from urllib.request import ProxyHandler, Request, build_opener
from xml.etree import ElementTree as ET

home = Path.home()
saves = home / '.config/StardewValley/Saves'
mod = home / 'game/Mods/StardewSaveCreator'
http = build_opener(ProxyHandler({}))

def call(path, body=None):
    req = Request('http://127.0.0.1:18080' + path, data=None if body is None else json.dumps(body).encode(),
                  headers={'Content-Type': 'application/json'})
    with http.open(req, timeout=4) as response:
        return json.load(response)

def get_state():
    call('/mcp', {'jsonrpc':'2.0','id':1,'method':'tools/call',
                  'params':{'name':'get_state','arguments':{'section':'basic'}}})

def hashes():
    return {entry.name: sha256((entry / entry.name).read_bytes()).hexdigest()
            for entry in saves.iterdir() if (entry / entry.name).is_file()}

data = json.load(sys.stdin)
if data.get('Verify'):
    current = hashes()
    assert all(current.get(slot) == digest for slot, digest in data['OldSaves'].items()), 'An older save changed.'
    target = saves / data['Slot']
    root = ET.parse(target / target.name).getroot()
    print(json.dumps({'year':root.findtext('year'), 'season':root.findtext('currentSeason'),
                      'day':root.findtext('dayOfMonth'), 'farm':root.findtext('player/farmName'),
                      'money':root.findtext('player/money'), 'old_saves_match':True}))
    sys.exit(0)

status = call('/settings')
if status['agentRunning'] or status['playerInControl'] or status['settings']['freezeTime'] is not True:
    sys.exit('The solo game must be idle with the thinking clock freeze enabled.')
before = hashes()
if any((ET.parse(saves / slot / slot).findtext('player/farmName') or '').casefold() == data['Farm'].casefold()
       for slot in before):
    sys.exit('A save with this farm name already exists.')
ticket = mod / 'request.json'
if ticket.exists():
    sys.exit('A save creation request is pending.')
temporary = mod / ('.request-' + data['Id'])
temporary.write_text(json.dumps(data), encoding='utf-8')
temporary.replace(ticket)
deadline = monotonic() + 55
answer = mod / 'result.json'
while monotonic() < deadline:
    if answer.exists():
        payload = json.loads(answer.read_text(encoding='utf-8'))
        if payload['id'] == data['Id']:
            result = payload['result']
            if not result['ok']:
                sys.exit(result['error'])
            after = hashes()
            if result['slot'] in before or result['slot'] not in after or any(after.get(k) != v for k, v in before.items()):
                sys.exit('Could not verify a separate new save and preserved older saves.')
            result['old_saves'] = before
            print(json.dumps(result))
            sys.exit(0)
    try:
        get_state()
    except OSError:
        pass
    sleep(1)
sys.exit('No new save was confirmed. Check the current game before another creation request.')
"""
FIELDS = {"farmer": "玩家名称", "farm": "新农场名称", "favorite": "最喜欢的事物"}
SCHEMA = {"name": "create_new_save", "description": "在上海服创建并载入一个独立的标准单人农场，验证春 1 日存档。",
          "inputSchema": {"type": "object", "properties": {
              key: {"type": "string", "description": label, "pattern": "^[A-Za-z][A-Za-z0-9 ]{1,15}$"}
              for key, label in FIELDS.items()}, "required": list(FIELDS), "additionalProperties": False}}


def remote(data):
    local_command = ["/usr/bin/python3", "-c", REMOTE]
    if os.environ.get("STARDEW_SERVER_LOCAL") == "1":
        command = local_command
    else:
        command = [*SSH, shlex.join(["sudo", "-n", "-u", "stardew-live", "-H", *local_command])]
    response = subprocess.run(command, input=json.dumps(data), capture_output=True, text=True, timeout=68)
    if response.returncode:
        raise RuntimeError(response.stderr.strip()[-500:] or "上海服未返回建档结果")
    return json.loads(response.stdout)


def create(args):
    if (not isinstance(args, dict) or set(args) != set(FIELDS) or any(
            not isinstance(value, str) or not re.fullmatch(r"[A-Za-z][A-Za-z0-9 ]{1,15}", value)
            for value in args.values())):
        raise ValueError("名称需要 2–16 个字符，以英文字母开头，可含数字和空格")
    return remote({"Id": uuid4().hex, **{key.title(): value.strip() for key, value in args.items()}})


def verify(info):
    return remote({"Verify": True, "Slot": info["slot"], "OldSaves": info["old_saves"]})


def serve(result_path):
    attempted = False
    for line in sys.stdin:
        event = json.loads(line)
        if "id" not in event:
            continue
        method = event["method"]
        args = event.get("params", {})
        if method == "initialize":
            result = {"protocolVersion": args["protocolVersion"], "capabilities": {"tools": {}},
                      "serverInfo": {"name": "stardew-save", "version": "1"}}
        elif method == "tools/list":
            result = {"tools": [SCHEMA]}
        elif method == "tools/call" and args.get("name") == SCHEMA["name"]:
            try:
                if attempted:
                    raise ValueError("这一轮已提交过建档请求，请先核对实际存档")
                attempted = True
                created = create(args.get("arguments"))
                result_path.write_text(json.dumps(created), encoding="utf-8")
                detail = {key: created[key] for key in ("slot", "farm", "farmer")}
                result = {"content": [{"type": "text", "text": "春1日 06:00 新档已创建并保存。" + json.dumps(detail)}]}
            except (OSError, ValueError, RuntimeError, subprocess.TimeoutExpired) as error:
                result = {"isError": True, "content": [{"type": "text", "text": str(error)}]}
        elif method == "ping":
            result = {}
        else:
            print(json.dumps({"jsonrpc": "2.0", "id": event["id"], "error": {"code": -32601, "message": "Unknown method"}}), flush=True)
            continue
        print(json.dumps({"jsonrpc": "2.0", "id": event["id"], "result": result}, ensure_ascii=False), flush=True)


def command_agent_create(command, env, *, purpose=None):
    with TemporaryDirectory(prefix="stardew-new-save-") as directory:
        result = Path(directory) / "created.json"
        server = {"mcpServers": {"stardew_save": {"type": "stdio", "command": "/usr/bin/python3",
                  "args": [str(Path(__file__).resolve()), str(result)]}}}
        purpose = purpose or "供两个 agent 连续游玩前三天。"
        prompt = ("你是指挥 agent。请现在用 create_new_save 工具创建一个全新的标准单人农场，" + purpose +
                  "你来定一个简短合法的英文玩家名、独立农场名和最喜欢的事物，各 2–16 字符，以字母开头。"
                  "确认工具返回的新存档后结束。你只需调用这一个工具。")
        args = [*command, "--mcp-config", json.dumps(server), "--allowed-tools", "mcp__stardew_save__create_new_save",
                "--output-format", "json"]
        try:
            outcome = subprocess.run(args, input=prompt, capture_output=True, text=True, env=env, timeout=135)
        except subprocess.TimeoutExpired:
            if not result.exists():
                raise
        if not result.exists():
            details = outcome.stdout[-650:] or outcome.stderr[-650:]
            raise RuntimeError(f"指挥 agent 没有确认新建存档（{outcome.returncode}）{details}")
        return json.loads(result.read_text(encoding="utf-8"))


if __name__ == "__main__":
    serve(Path(sys.argv[1]))
