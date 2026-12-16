"""Run a production shift. Only business choices cross the model boundary."""

import json
import re
import subprocess
from concurrent.futures import ThreadPoolExecutor
from dataclasses import asdict, dataclass
from time import monotonic

from ledger import Ledger
from live import (
    Pilot,
    check_owner,
    kegs,
    neighbors,
    observe,
    request,
    require,
    tool,
    total,
    walk_distances,
)


@dataclass(frozen=True)
class Order:
    first: str = "brew"
    batch: int = 48
    review_minutes: int = 180

    @classmethod
    def parse(cls, data):
        if (
            not isinstance(data, dict)
            or set(data) != {"first", "batch", "review_minutes"}
            or data["first"] not in ("brew", "harvest")
            or type(data["batch"]) is not int
            or data["batch"] not in (24, 48, 72)
            or type(data["review_minutes"]) is not int
            or data["review_minutes"] not in (120, 180, 240)
        ):
            raise ValueError("无效经营计划")
        return cls(**data)


def layout():
    text = tool("farm_layout_snapshot")
    require(text.startswith("成功："), "缺少农场快照")
    return json.JSONDecoder().raw_decode(text[3:])[0]


def minutes(state):
    stamp = state["time"]
    if "次日" in stamp:
        return 1440
    h, m = map(int, stamp.split(":"))
    return h * 60 + m


def route(rows, position, targets):
    distances = walk_distances(rows, tuple(position))
    options = [(distances[q], p) for p in targets for q in neighbors(p) if q in distances]
    return min(options)[1] if options else None


class ProductionDay(Pilot):
    def __init__(self, log, slot, planner):
        self.started = monotonic()
        super().__init__(log)
        self.slot = slot
        self.planner = planner
        self.opening_day = self.state["day"]
        day = re.fullmatch(r"第1年夏(1[2-9]|2[0-8])日", self.opening_day)
        require(
            day and self.state["free"] and self.state["time"] == "06:00", "需从夏12–28日单人晨档开始"
        )
        self.day = int(day[1])
        self.ledger = Ledger(self.state)
        self.opening_ready = self.state["ready"]
        self.decisions = []
        self.pending_plan = None
        self.order = Order(first="brew" if total(self.state, "啤酒花") else "harvest", batch=24)
        self.blocked = set()
        self.issues = []
        self.action_time = 0
        self.actions = 0
        self.next_visit = 0
        self.record(event="opening", state=self.state)

    def record(self, **fields):
        super().record(t=round(monotonic() - self.started, 4), **fields)

    def guard(self):
        h = request("/health")
        require(h["saveSlot"] == self.slot and not h["playerInControl"], "存档或控制权变化")
        check_owner(self.instance)

    def step(self, name, *, verify=None, **args):
        self.guard()
        before = self.state
        require(observe() == before, "写入前现场已变化，暂停")
        start = monotonic()
        # Preserve the write-ahead record. On transport errors no second write is issued.
        result = super().step(name, **args)
        self.action_time += monotonic() - start
        self.actions += 1
        if verify:
            verify(before, self.state, result)
        self.ledger.apply(name, args, before, self.state, result)
        return result

    def plan(self, reason):
        self.guard()
        machines = kegs()
        facts = {
            **self.state,
            "reason": reason,
            "mature": self.state["ready"],
            "kegs": len(machines),
            "idle": list(machines.values()).count("空闲"),
            "ale_ready": list(machines.values()).count("待收：淡啤酒"),
            "blocked": sorted(self.blocked),
            "last_day": self.day == 28,
            "confirmed": self.ledger.summary(),
        }
        self.record(event="request_plan", facts=facts, interim=asdict(self.order))
        self.pending_plan = self.pool.submit(self.propose, facts)

    def propose(self, facts):
        # This worker only sees a copy of the facts. The main thread owns the game.
        start = monotonic()
        try:
            order, models = self.planner(facts)
            decision = {"source": "claude-ds", "models": models}
        except (ValueError, TypeError, KeyError, OSError, subprocess.SubprocessError) as e:
            order = Order(first="harvest" if not total(facts, "啤酒花") else "brew", batch=24)
            decision = {"source": "local", "error": type(e).__name__}
        decision.update(
            seconds=round(monotonic() - start, 3), reason=facts["reason"], order=asdict(order)
        )
        return facts, order, decision

    def adopt(self, *, expired=False, wait=False):
        if self.pending_plan is None or not (wait or self.pending_plan.done()):
            return False
        facts, order, decision = self.pending_plan.result()
        self.pending_plan = None
        valid = (
            not expired
            and facts["day"] == self.state["day"]
            and 0 <= minutes(self.state) - minutes(facts) <= 240
            and facts["cash"] == self.state["cash"]
            and self.state["free"]
        )
        if valid:
            self.order = order
        decision.update(applied=valid, at=self.state["time"])
        self.decisions.append(decision)
        self.record(event="decision", **decision)
        return valid

    def issue(self, reason):
        self.issues.append(reason)
        self.record(event="shortfall", reason=reason)

    def ship(self):
        for slot, item, star, count in list(self.state["bag"]):
            if item == "啤酒花" and not star:
                continue
            require((slot, item, star, count) in self.state["bag"], "出货格位已变化")
            previous = total(self.state, item)
            self.step("ship_items", item=slot, count=count)
            require(previous - total(self.state, item) == count, "出货未完成，暂停核账")

    def brew(self):
        if minutes(self.state) >= 1260:
            return
        machines = kegs()
        ready = {p for p, v in machines.items() if v == "待收：淡啤酒"} - self.blocked
        if ready:
            if not self.state["slots"]:
                self.ship()
            require(self.state["slots"] > 0, "背包没有收酒空间")

            def verify_collect(before, after, result):
                current = kegs()
                emptied = {
                    p for p, v in machines.items() if v == "待收：淡啤酒" and current[p] == "空闲"
                }
                require(
                    len(emptied) == total(after, "淡啤酒") - total(before, "淡啤酒"),
                    "收酒数量与桶状态不符",
                )
                self.blocked.update(ready - emptied)
                machines.update(current)

            self.step("collect_machines", item="淡啤酒", location="Farm", verify=verify_collect)
        if self.adopt() and self.order.first == "harvest" and self.state["ready"]:
            self.next_visit = minutes(self.state) + self.order.review_minutes
            return
        idle = {p for p, v in machines.items() if v == "空闲"} - self.blocked
        if idle:
            rows = layout()["walkable"]
        while idle and minutes(self.state) < 1260:
            slot = next((i for i, item, q, _ in self.state["bag"] if item == "啤酒花" and not q), None)
            if slot is None:
                break
            p = route(rows, self.state["position"], idle)
            if p is None:
                self.blocked.update(idle)
                self.record(event="unreachable", positions=sorted(idle))
                break
            idle.remove(p)

            def verify_fill(before, after, result, point=p):
                status = kegs()[point]
                used = total(before, "啤酒花") - total(after, "啤酒花")
                if not used and status == "空闲":
                    self.blocked.add(point)
                    self.issue(f"投料无进展，跳过 {point}")
                    return
                require(
                    used == 1 and status.startswith("加工中") and "淡啤酒" in result, "目标桶投料未确认"
                )

            require(kegs()[p] == "空闲", "投料前桶状态已变化")
            self.step("interact", x=p[0], y=p[1], item=slot, verify=verify_fill)
            if self.adopt() and self.order.first == "harvest" and self.state["ready"]:
                break
        self.next_visit = minutes(self.state) + self.order.review_minutes

    def field(self):
        stalled = 0
        while self.state["ready"] and minutes(self.state) < 1200:
            if self.adopt() and self.order.first == "brew":
                self.brew()
                continue
            if self.state["slots"] < 3:
                self.ship()
                require(self.state["slots"] >= 3, "整理后仍无收获空间")
            prev = self.state
            count = min(self.order.batch if not stalled else 12, prev["ready"])
            self.step("harvest_crops", max=count)
            delta = prev["ready"] - self.state["ready"]
            if delta == 0:
                stalled += 1
                if stalled >= 2:
                    self.issue(f"两次无进展，剩余 {self.state['ready']} 株")
                    break
                if not self.pending_plan and len(self.decisions) < 2:
                    self.plan("收获没有进展，换任务或缩小批量")
                if self.order.first == "brew":
                    self.brew()
                continue
            stalled = 0
            if delta < count:
                self.record(
                    event="partial", requested=count, picked=delta, remaining=self.state["ready"]
                )
            if self.state["ready"] and minutes(self.state) >= self.next_visit:
                self.brew()
        if self.state["ready"]:
            self.issue(f"剩余未收 {self.state['ready']} 株")

    def irrigate(self):
        if self.day == 28:
            return
        dry = len(layout()["dry"])
        while dry and minutes(self.state) < 1260:
            if self.state["stamina"] <= 30:
                food = next((i for i, item, q, n in self.state["bag"] if item == "啤酒花" and q), None)
                if food is None:
                    self.issue("缺少补给")
                    break
                before = self.state["stamina"]
                self.step("eat", item=food)
                if self.state["stamina"] <= before:
                    self.issue("补给未恢复体力")
                    break
            self.step("water_crops", max=min(48, dry))
            remaining = len(layout()["dry"])
            if remaining >= dry:
                self.issue("浇水没有进展")
                break
            dry = remaining
        if dry:
            self.issue(f"还有 {dry} 格未浇")

    def work(self):
        with ThreadPoolExecutor(max_workers=1) as self.pool:
            self.production()
            self.game_elapsed = monotonic() - self.started
        self.adopt(expired=True)

    def production(self):
        self.plan("晨间生产安排")
        if self.state["location"] == "FarmHouse":
            self.step("travel_to", location="Farm")
        require(self.state["location"] == "Farm", "没有到达农场")
        self.adopt(wait=True)
        if self.order.first == "brew":
            self.brew()
        else:
            self.next_visit = minutes(self.state) + self.order.review_minutes
        self.field()
        self.adopt()
        self.irrigate()
        self.brew()
        self.ship()
        machines = kegs()
        self.idle = [p for p, status in machines.items() if status == "空闲"]
        self.pending = [p for p, status in machines.items() if status == "待收：淡啤酒"]
        if set(self.idle + self.pending) - self.blocked:
            self.issue("存在未处理的小桶")
        require(
            self.ledger.summary()["picked"] + self.state["ready"] == self.opening_ready,
            "采收数量无法核对",
        )
        require(
            not self.state["ready"] and (self.day == 28 or not layout()["dry"]), "农务未完成，保留现场"
        )
        self.step("sleep", force=True)
        expected = "第1年秋1日" if self.day == 28 else f"第1年夏{self.day + 1}日"
        require(self.state["day"] == expected and self.state["time"] == "06:00", "跨日结果不符")

    def report(self):
        return {
            **self.ledger.summary(),
            "cash": self.state["cash"],
            "date": self.state["day"],
            "idle": self.idle,
            "ready_ale": self.pending,
            "blocked": sorted(self.blocked),
            "issues": self.issues,
            "actions": self.actions,
            "decisions": self.decisions,
            "decision_s": round(sum(d["seconds"] for d in self.decisions), 3),
            "action_s": round(self.action_time, 3),
            "game_elapsed_s": round(self.game_elapsed, 3),
            "elapsed_s": round(monotonic() - self.started, 3),
        }
