"""Bounded single-player pilot against the local, already loaded SMAPI game."""

import json
import os
import re
from time import monotonic
from urllib.request import ProxyHandler, Request, build_opener

HTTP = build_opener(ProxyHandler({}))
BASE = "http://127.0.0.1:18080"


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


def request(path, **body):
    req = Request(
        BASE + path,
        data=json.dumps(body).encode() if body else None,
        headers={"Content-Type": "application/json", "Accept": "application/json, text/event-stream"},
    )
    # SMAPI sends periodic SSE keepalives even if the game thread has stalled.
    deadline = monotonic() + 480
    with HTTP.open(req, timeout=40) as response:
        if response.headers.get_content_type() != "text/event-stream":
            return json.load(response)
        for line in response:
            require(monotonic() < deadline, "动作超过总时限，暂停核对现场")
            if line.startswith(b"data:"):
                event = json.loads(line[5:])
                if "result" in event or "error" in event:
                    return event
    raise RuntimeError("动作结果未知，先核对现场")


def check_owner(instance):
    s = request("/settings")
    require(
        s["instance"] == instance
        and not s["agentRunning"]
        and not s["playerInControl"]
        and s["settings"]["freezeTime"]
        and s["settings"]["sessionDays"] == 1
        and not s["sessionEnded"],
        "实例或控制权变化，暂停",
    )


def tool(name, **kwargs):
    r = request(
        "/mcp", jsonrpc="2.0", id=1, method="tools/call", params={"name": name, "arguments": kwargs}
    )["result"]
    text = r["content"][0]["text"]
    require("还在游戏里执行" not in text and "【正在执行】" not in text, "等待上个动作结束")
    return text


def observe():
    text = tool("get_state", full=True, section="基本状态,当前界面,位置,背包,作物")

    def field(pattern):
        m = re.search(pattern, text, re.MULTILINE)
        require(m, "状态缺少 " + pattern)
        return m[1]

    require(not re.search(r"^联机中[，：]", text, re.MULTILINE), "不支持联机存档")
    bag = []
    for slot, name, count, quality in re.findall(
        r"^(\d+): (啤酒花|淡啤酒)(?: x(\d+))?(?: (银星|金星|铱星))?(?=[ （【]|$)", text, re.MULTILINE
    ):
        bag.append((slot, name, quality, int(count or 1)))
    crops = text.split("## 作物（本地点全部）\n", 1)[1].split("\n## ")[0]
    require(crops.strip() and "这一部分读取失败" not in text, "状态读取不完整")
    if field(r"^地点：(\w+)") == "Farm":
        mature = re.search(r"^可收获 (\d+) 株", crops, re.MULTILINE)
        require(
            mature or re.match(r"(无|生长中：|需要浇水 |枯死作物 |空耕地 |果树可收获 )", crops),
            "缺少作物读数",
        )
    else:
        mature = re.search(r"农场概况：共 \d+ 株作物，需浇水 \d+，可收获 (\d+)）", crops)
        require(mature, "缺少农场概况")
    return {
        "day": field(r"^时间：(\S+) "),
        "time": field(r"^时间：\S+ (\d\d:\d\d(?:\(次日\))?)"),
        "cash": int(field(r"^金钱：(\d+)g")),
        "stamina": int(field(r"体力：(\d+)")),
        "location": field(r"^地点：(\w+)"),
        "position": list(map(int, field(r"^你站在 \(([\d,]+)\)").split(","))),
        "slots": int(field(r"^背包空位：(\d+)")),
        "bag": bag,
        "ready": int(mature[1]) if mature else 0,
        "free": "无（可以自由行动）" in text,
    }


def total(s, name):
    return sum(n for _, item, _, n in s["bag"] if item == name)


class Pilot:
    def __init__(self, log):
        self.instance = request("/settings")["instance"]
        check_owner(self.instance)
        self.log = log
        self.state = observe()
        self.opening_day = "第1年夏28日"

    def record(self, **fields):
        self.log.write(json.dumps(fields, ensure_ascii=False) + "\n")
        self.log.flush()
        os.fsync(self.log.fileno())

    def step(self, name, **args):
        before = self.state
        require(
            before["day"] == self.opening_day
            and before["free"]
            and before["location"] in ("Farm", "FarmHouse")
            and "次日" not in before["time"]
            and before["time"] < "23:30",
            "超出试跑范围",
        )
        check_owner(self.instance)
        self.record(command=name, args=args, before=before)
        result = tool(name, **args)
        self.state = observe()
        self.record(result=result.splitlines()[0], after=self.state)
        print(self.state["time"], name, result.splitlines()[0][:100], self.state["ready"], flush=True)
        return result

    def harvest(self):
        s = self.state
        require(s["slots"] >= 5, "预留收获和收酒空间")
        if s["location"] == "FarmHouse":
            self.step("travel_to", location="Farm")
        require(self.state["location"] == "Farm", "尚未到田里")
        while self.state["ready"]:
            prev = self.state
            require(prev["slots"] >= 2 and prev["time"] < "18:00", "收获窗口不足")
            self.step("harvest_crops", max=min(48, prev["ready"]))
            picked = prev["ready"] - self.state["ready"]
            require(
                picked > 0 and total(self.state, "啤酒花") - total(prev, "啤酒花") == picked,
                "成熟格与入袋增量不符，核对通路或库存",
            )

    def cellar(self):
        """Collect finished pale ale, then fill empty kegs using ordinary hops."""
        require(self.state["location"] == "Farm" and self.state["slots"] > 0, "需在农场并有空格")
        machines = kegs()
        if any(status == "待收：淡啤酒" for status in machines.values()):
            prev = total(self.state, "淡啤酒")
            self.step("collect_machines", item="淡啤酒", location="Farm")
            after = kegs()
            emptied = sum(
                status == "待收：淡啤酒" and after[p] == "空闲" for p, status in machines.items()
            )
            require(emptied == total(self.state, "淡啤酒") - prev, "收酒数与空桶变化不符")
            machines = after
        snapshot = tool("farm_layout_snapshot")
        require(snapshot.startswith("成功："), "读不到农场地图")
        layout, _ = json.JSONDecoder().raw_decode(snapshot[3:])
        rejected = set()
        filled = 0
        while self.state["time"] < "21:00":
            slot = next(
                (i for i, item, star, _ in self.state["bag"] if item == "啤酒花" and not star), None
            )
            candidates = {p for p, status in machines.items() if status == "空闲"} - rejected
            if slot is None or not candidates:
                break
            steps = walk_distances(layout["walkable"], tuple(self.state["position"]))
            order = [(steps[q], p) for p in candidates for q in neighbors(p) if q in steps]
            if not order:
                break
            _, p = min(order)
            prev = self.state
            result = self.step("interact", x=p[0], y=p[1], item=slot)
            machines = kegs()
            used = total(prev, "啤酒花") - total(self.state, "啤酒花")
            if used == 0 and machines[p] == "空闲":
                rejected.add(p)
                continue
            require(
                used == 1 and machines[p].startswith("加工中") and "淡啤酒" in result,
                "投料和机器状态不一致",
            )
            filled += 1
        self.record(
            filled=filled,
            idle=[p for p, v in machines.items() if v == "空闲"],
            rejected=sorted(rejected),
            ready=[p for p, v in machines.items() if v.startswith("待收")],
        )

    def settle(self):
        """Sell the ale and starred surplus. Retain regular hops as autumn feedstock."""
        require(self.state["location"] == "Farm" and self.state["ready"] == 0, "收获未完成")
        start = self.state["cash"]
        expected = 0
        for slot, item, quality, amount in list(self.state["bag"]):
            if item == "啤酒花" and not quality:
                continue
            prev = self.state
            require((slot, item, quality, amount) in prev["bag"], "出货前格位变化")
            text = self.step("ship_items", item=slot, count=amount)
            receipt = re.match(rf"成功：已把 {amount} 个 {item} 放进出货箱（预计今晚结算约 (\d+)g", text)
            require(receipt and total(prev, item) - total(self.state, item) == amount, "出货待核对")
            expected += int(receipt[1])
        require(expected > 0, "无新增出货，不能验证次晨回款")
        self.step("sleep", force=True)
        self.record(expected=expected, received=self.state["cash"] - start)
        require(
            self.state["day"] == "第1年秋1日"
            and self.state["time"] == "06:00"
            and self.state["cash"] == start + expected,
            "跨日或到账不符",
        )

    def close_summer(self):
        self.harvest()
        self.cellar()
        self.settle()


def kegs():
    text = tool("list_machines", item="Keg")
    n = re.search(r"小桶（\(BC\)12）(\d+) 台", text)
    states = {
        (int(x), int(y)): status
        for x, y, status in re.findall(
            r"^- Farm \((\d+),(\d+)\) (空闲|待收：[^\n]+|加工中[^\n]*)$", text, re.MULTILINE
        )
    }
    require(n and len(states) == int(n[1]), "试跑仅支持全部位于室外农场的小桶")
    return states


def neighbors(p):
    x, y = p
    return ((x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1))


def walk_distances(rows, start):
    from collections import deque

    queue = deque([start])
    distance = {start: 0}
    while queue:
        point = queue.popleft()
        for x, y in neighbors(point):
            if (
                (x, y) not in distance
                and 0 <= y < len(rows)
                and 0 <= x < len(rows[y])
                and rows[y][x] == "1"
            ):
                distance[x, y] = distance[point] + 1
                queue.append((x, y))
    return distance
