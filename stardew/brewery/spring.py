"""Single-farmer opening, with a read-only daily planner and verified morning saves."""

import argparse
import fcntl
import json
import os
import re
import time
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from pathlib import Path
from xml.etree import ElementTree as ET

from live import request, require, tool
from shift import layout
from spring_field import (
    audit_field,
    finish_berries,
    plan_summer,
    prepare_berries,
    prepare_summer,
    sow_berries,
)
from spring_grove import opening_grove
from spring_industry import brew_supplies, pickup, smelt
from spring_memory import NO_BANK, History, coords
from spring_plan import propose
from spring_tasks import RouteBlocked, fill_time, harvest_and_water, orchard_job, tend
from spring_work import SNACKS, daytime, finish, first_day


def read():
    text = tool("get_state", full=True, section="基本状态,当前界面,位置,背包,作物")

    def grab(pattern):
        m = re.search(pattern, text, re.MULTILINE)
        require(m, "缺少现场读数" + pattern + " " + text[:160])
        return m[1]

    require("联机中，" not in text and "这一部分读取失败" not in text, "异常现场")
    season = {"春": "spring", "夏": "summer"}[grab(r"^时间：第1年([春夏])")]
    day = int(grab(r"^时间：第1年[春夏](\d+)日"))
    stamp = grab(r"^时间：\S+ (\d+:\d+(?:\(次日\))?)")
    hour, minute = map(int, stamp.split("(")[0].split(":"))
    bag = {}
    for i, line in re.findall(
        r"^(\d+): (.+)$", text.split("## 背包（序号: 物品）")[1].split("背包空位")[0], re.MULTILINE
    ):
        name = re.split(r"[ （【]", line)[0]
        stack = re.search(r" x(\d+)", line)
        energy = re.search(r"可食用 \+(\d+)体力", line)
        bag[i] = (name, int(stack[1]) if stack else 1, int(energy[1]) if energy else 0)
    return {
        "day": day,
        "season": season,
        "health": int(grab(r"生命：(\d+)")),
        "cave_ready": "个蘑菇箱长好了" in text,
        "clock": stamp,
        "t": hour * 60 + minute + 1440 * ("次日" in stamp),
        "cash": int(grab(r"^金钱：(\d+)g")),
        "stamina": int(grab(r"体力：(-?\d+)")),
        "weather": grab(r"，天气：([^，\n]+)"),
        "skills": grab(r"^技能等级：(.+)"),
        "loc": grab(r"^地点：(\w+)"),
        "position": coords(text, r"你站在 \((\d+),(\d+)\)"),
        "slots": int(grab(r"^背包空位：(\d+)")),
        "size": int(grab(r"^背包空位：.*共 (\d+) 格")),
        "bag": bag,
        "menu": grab(r"## 当前界面\n([\s\S]+?)(?=\n## |\Z)").strip(),
        "crops": text.split("## 作物（本地点全部）")[-1][:180],
        "mail": "封未读信件" in text,
    }


def settled_harvest(state):
    # Bonus berries can reach the backpack after the harvest receipt.
    for _ in range(5):
        time.sleep(0.6)
        fresh = read()
        if fresh == state:
            return fresh
        old, new = state["bag"], fresh["bag"]
        require(
            fresh == dict(state, bag=new, slots=state["slots"] + len(old) - len(new))
            and old.keys() <= new.keys(),
            "收获结算时现场变化",
        )
        for i, (name, count, energy) in new.items():
            if new[i] == old.get(i):
                continue
            previous, n, quality = old.get(i, (name, 0, energy))
            require(
                previous == name == "草莓" and quality == energy and count > n,
                "收获结算时背包异常",
            )
        state = fresh
    raise RuntimeError("收获后背包持续变化")


class Spring:
    season = "spring"

    def __init__(self, folder):
        self.folder = folder
        self.slot = json.loads((folder / "new.json").read_text())["slot"]
        self.save = Path.home() / ".config/StardewValley/Saves" / self.slot / self.slot
        self.log = (folder / "trace.jsonl").open("a")
        self.instance = request("/settings")["instance"]
        self.guard()
        self.state = read()
        self.day = self.state["day"]
        self.history = History.load(folder / "trace.jsonl", self.day)
        self.unproductive = set()
        self.steps = 0
        self.pending = None
        self.collecting_can = False

    def record(self, **kw):
        row = dict(ts=round(time.time(), 3), **kw)
        print(json.dumps(row, ensure_ascii=False), file=self.log, flush=True)
        os.fsync(self.log.fileno())

    def guard(self):
        s = request("/settings")
        require(
            s["instance"] == self.instance
            and request("/health")["saveSlot"] == self.slot
            and not s["playerInControl"]
            and not s["agentRunning"]
            and s["settings"]["freezeTime"],
            "存档、控制权或实例变化",
        )

    def verify(self):
        root = ET.parse(self.save)
        require(
            root.findtext("currentSeason") == self.state["season"]
            and root.findtext("year") == "1"
            and int(root.findtext("dayOfMonth")) == self.state["day"]
            and int(root.findtext("player/money")) == self.state["cash"]
            and self.state["t"] == 360,
            "晨档不符",
        )
        snapshot = self.folder / f"{self.state['season']}{self.state['day']:02}.xml"
        if not snapshot.exists():
            snapshot.write_bytes(self.save.read_bytes())
        self.record(morning=self.state)
        print("MORNING", self.state["day"], self.state["cash"], self.state["skills"], flush=True)

    def count(self, name):
        return sum(n for k, n, _ in self.state["bag"].values() if k == name)

    def step(self, name, **kw):
        if name == "sleep":
            require(self.state["t"] >= 1080 and not kw.get("force"), "拒绝提前睡觉")
        self.guard()
        summer_pickup = (
            getattr(self, "collecting_can", False)
            and self.state["season"] == "summer"
            and self.day == 1
            and name in ("wait", "travel_to", "upgrade_tool", "close_menu", "skip_event", "dialogue")
            and not (name in ("upgrade_tool", "dialogue") and kw)
        )
        self.steps += 1
        require(
            self.steps <= 190
            and self.state["day"] == self.day <= 28
            and (self.state["season"] == self.season or summer_pickup),
            "到达执行边界",
        )
        before = read()
        require(
            before["day"] == self.day
            and before["season"] == self.state["season"]
            and before["cash"] == self.state["cash"]
            and before["bag"] == self.state["bag"]
            and ("choice" not in kw or before["menu"] == self.state["menu"]),
            "现场变化",
        )
        self.record(command=name, args=kw, before=before)
        r = tool(name, **kw)
        require(r, "空回执")
        print(self.day, before["clock"], name, r.splitlines()[0][:135], flush=True)
        if name == "sleep":
            tomorrow = ("夏1" if self.day == 28 else
                        ("春" if self.season == "spring" else "夏") + str(self.day + 1))
            for _ in range(120):
                text = tool("get_state", full=True, section="基本状态,当前界面")
                if "choose_profession" in text or "选择职业" in text:
                    self.guard()
                    side = (
                        "right"
                        if re.search(r"right: [^\n]*(农耕人|农作物|作物价值|作物售价|Tiller)", text)
                        else "left"
                    )
                    choice = tool("choose_profession", side=side)
                    self.record(profession=choice)
                    print(choice[:65])
                    time.sleep(2)
                elif (
                    f"{tomorrow}日 06:00" in text
                    and "无（可以自由行动）" in text
                    or "失败：" in r[:5]
                ):
                    break
                else:
                    time.sleep(1)
        self.state = read()
        if name == "harvest_crops" and self.day >= 15:
            self.state = settled_harvest(self.state)
        self.record(result=r.split("⏱ 玩家的")[0][:1200], after=self.state)
        expected = (
            ("summer", 1)
            if summer_pickup or (self.day == 28 and name == "sleep")
            else (self.season, self.day + int(name == "sleep"))
        )
        require((self.state["season"], self.state["day"]) == expected, "跨日未确认")
        self.history.update(name, kw, before, self.state, r)
        if name == "ship_items":
            require(r.startswith("成功：已把") and kw["item"] not in self.state["bag"], "出货未确认")
        if name == "sleep":
            self.verify()
        return r

    def resolve(self):
        chosen = False
        for _ in range(24):
            m = self.state["menu"]
            if "无（可以自由行动）" in m:
                return
            if "choice" in m and "选项" in m:
                mushroom = re.search(r"(?m)^\s*(\d+): 蘑菇\s*$", m)
                require(
                    not chosen and mushroom and "蝙蝠" in m and self.state["loc"] == "Farm",
                    "待确认的剧情选项",
                )
                chosen = True
                require(
                    self.step("dialogue", choice=int(mushroom[1])).startswith("成功"), "蘑菇洞选择未确认"
                )
            elif "skip_event" in m:
                self.step("skip_event")
            elif "对话框" in m:
                self.step("dialogue")
            elif "剧情" in m or "事件" in m:
                time.sleep(1)
                self.state = read()
            else:
                raise RuntimeError("界面待处理 " + m)
        raise RuntimeError("剧情未结束")

    def travel(self, loc):
        self.resolve()
        for _ in range(3):
            if self.state["loc"] == loc:
                return
            r = self.step("travel_to", location=loc, detour=True)
            self.resolve()
            if self.state["loc"] == loc:
                return
            if "失败" in r and not any(k in r for k in ("打断", "剧情", "事件", "对话")):
                break
        raise RouteBlocked("未抵达 " + loc)

    def start(self, pool):
        self.verify()
        self.order = {
            "destination": "Forest"
            if self.day == 1
            else "Town"
            if "雨" in self.state["weather"]
            else "Mountain",
            "casts": 4,
            "field": 48,
        }
        facts = {k: self.state[k] for k in ("day", "cash", "skills", "weather", "size")}
        facts["crops"] = self.state["crops"].split("（只给了")[0].strip()
        facts["history"] = self.history.facts(self.day)
        self.pending = pool.submit(propose, facts)
        self.record(request_plan=facts)

    def check_after_plan(self):
        self.guard()
        fresh = read()
        require(
            all(
                fresh[k] == self.state[k]
                for k in (
                    "season",
                    "day",
                    "t",
                    "cash",
                    "loc",
                    "position",
                    "bag",
                    "stamina",
                    "health",
                    "menu",
                )
            ),
            "等待决策期间现场变化",
        )

    def adopt(self):
        if self.pending:
            start = time.monotonic()
            decision = self.pending.result()
            self.pending = None
            self.check_after_plan()
            apply = self.day == self.state["day"] and "order" in decision
            if apply:
                self.order = decision["order"]
            self.record(
                decision=decision,
                applied=apply,
                at=self.state["clock"],
                wait_s=round(time.monotonic() - start, 3),
            )
            print("PLAN", self.day, decision, apply, flush=True)
        return self.order

    def eat(self, *, cheap_only=False):
        food = [
            (name not in ("绿藻", "海草", "大葱", "鲤鱼", "白藻", "防风草", "沙拉"), -energy, i)
            for i, (name, n, energy) in self.state["bag"].items()
            if energy > 0
            and name != "草莓"
            and not (name == "沙拉" and 14 <= self.day < 26 and n <= 2 and self.rod())
            and name not in ("鲶鱼", "大嘴鲈鱼", "大海参", "钻石")
            and (not cheap_only or name in SNACKS or self.day >= 13 and name == "沙拉")
        ]
        if not food:
            return False
        old = self.state["stamina"]
        self.step("eat", item=min(food)[2])
        return self.state["stamina"] > old

    def ship(self):
        for i, (name, n, energy) in list(self.state["bag"].items()):
            if name in ("大葱", "普通蘑菇", "草莓种子") or (
                name in ("绿藻", "海草", "白藻") and self.state["t"] < 1350
            ):
                continue
            if (
                (
                    energy
                    or name
                    in [
                        "草莓",
                        "黄水仙",
                        "牡蛎",
                        "珊瑚",
                        "海胆",
                        "水仙花",
                        "彩虹贝壳",
                        "蚌",
                        "蛤",
                        "贻贝",
                        "比目鱼",
                        "大比目鱼",
                        "鲱鱼",
                        "鲥鱼",
                        "龙虾",
                        "海参",
                    ]
                    or name.endswith("鱼")
                )
                and "竿" not in name
                and name not in ("沙拉", "树液")
            ):
                self.step("ship_items", item=i, count=n, force=True)

    def wait(self, stamp):
        target = int(stamp[:2]) * 60 + int(stamp[-2:])
        for _ in range(3):
            if self.state["t"] >= target:
                return
            self.step("wait", until=stamp)

    def farm(self):
        self.travel("Farm")
        if self.state["mail"]:
            self.step("read_mail")
        self.resolve()
        if self.day == 5 or "可收获 " in self.state["crops"]:
            self.step("harvest_crops", max=30)
        if layout()["dry"]:
            self.take(["喷壶"])
            self.step("water_crops", max=32)
            require(not layout()["dry"], "未浇透")

    def take(self, names):
        missing = [n for n in names if not self.count(n)]
        if missing:
            self.step("take_items", items=",".join(missing))

    def rod(self):
        rods = [
            n for n, _, _ in self.state["bag"].values() if "竿" in n or "钓杆" in n or "玻璃纤维" in n
        ]
        return min(rods, key=lambda n: "竹" in n, default="")

    def tackle(self):
        if "竹" not in self.rod() and self.state["loc"] == "Farm" and "鱼饵" in tool("list_chests"):
            self.take(["鱼饵"])
        skill = int(re.search(r"钓鱼(\d+)", self.state["skills"])[1])
        upgrade = "竹" in self.rod() and skill >= 2 and self.state["cash"] >= 1850
        if upgrade or ("竹" not in self.rod() and self.day in (6, 9, 11)):
            self.travel("Beach")
            if self.state["t"] < 490:
                self.step("fish", casts=2)
            self.wait("09:00")
            if self.state["t"] < 980:
                self.step(
                    "prepare_fishing",
                    budget=min(2250 if upgrade else 380, self.state["cash"]),
                    buy_rod=upgrade,
                    bait_count=80,
                )
                self.resolve()
        if "竹" not in self.rod():
            self.step("prepare_fishing")

    def fish(self, until):
        self.resolve()
        require(self.rod(), "缺少鱼竿")
        stalls = 0
        tried = self.unproductive | {self.state["loc"]}
        moved = set()
        for _ in range(24):
            if self.state["t"] >= until:
                break
            if self.state["slots"] == 0 or self.state["stamina"] < 22:
                if self.day >= 14 and self.state["slots"] == 0:
                    break
                if self.state["stamina"] < 190 and self.eat(
                    cheap_only=self.day >= 14 or self.state["stamina"] >= 22
                ):
                    continue
                break
            loc = self.state["loc"]
            pos = self.state.get("position")
            if pos and (loc, *pos) in self.history.bad:
                target = self.history.banks.get(loc)
                if target and (loc, *target) not in self.history.bad and loc not in moved:
                    moved.add(loc)
                    r = self.step("move_to", x=target[0], y=target[1])
                    self.resolve()
                    if r.startswith("成功") and self.state.get("position") == target:
                        continue
                self.unproductive.add(loc)
                alternate = next((p for p in ("Mountain", "Beach") if p not in tried), None)
                if not alternate or self.state["t"] + 90 >= until:
                    break
                tried.add(alternate)
                self.travel(alternate)
                stalls = 0
                continue
            count = self.adopt()["casts"]
            outcome = self.step("fish", casts=min(count, max(1, (until - self.state["t"]) // 22)))
            self.resolve()
            if "钓到 0 次" in outcome or outcome.startswith("失败"):
                stalls += 1
                if NO_BANK in outcome and pos and self.history.banks.get(loc) and loc not in moved:
                    continue
                if stalls >= 2 or NO_BANK in outcome:
                    self.unproductive.add(loc)
                    alternate = next((p for p in ("Mountain", "Beach") if p not in tried), None)
                    if not alternate or self.state["t"] + 90 >= until:
                        break
                    tried.add(alternate)
                    self.travel(alternate)
                    stalls = 0
            else:
                stalls = 0

    def fishing_day(self):
        self.farm()
        if self.day == 5:
            self.ship()
        opening_grove(self)
        self.step("tidy_backpack", purpose="fish")
        if self.day == 2:
            self.travel("Beach")
        self.resolve()
        if not self.rod() and self.day > 2 and self.state["loc"] == "Farm":
            chest = tool("list_chests")
            for rod in ("玻璃纤维棒", "竹鱼竿", "训练用鱼竿"):
                if rod in chest:
                    self.take([rod])
                    break
        require(self.rod(), "未领到竹竿")
        self.adopt()
        self.tackle()
        if (
            self.state["size"] == 12
            and self.day not in (3, 10)
            and self.state["cash"] >= 2600
            and "竹" not in self.rod()
            and self.state["t"] < 900
        ):
            self.travel("Town")
            self.wait("09:00")
            self.travel("SeedShop")
            prompt = self.step("interact", x=7, y=18)
            require("背包升级：24格" in prompt and "2000" in prompt, "背包购买条件不符")
            cash = self.state["cash"]
            self.step("dialogue", choice=0)
            self.resolve()
            require(self.state["size"] == 24 and cash - self.state["cash"] == 2000, "背包升级未确认")
        dest = self.adopt()["destination"]
        if self.day == 2:
            dest = "Beach"
        if dest == "Mountain" and self.state["loc"] == "Farm":
            self.travel("Town")
        self.travel(dest)
        early_prep = self.day >= 10 and self.state["cash"] >= 20880
        self.fish(840 if early_prep else 1260 if self.day < 9 else 1090)
        if self.state["loc"] == "Beach" and 540 <= self.state["t"] < 940 and self.state["slots"] <= 2:
            self.travel("FishShop")
            if self.step("open_shop").startswith("成功"):
                for i, (name, n, energy) in list(self.state["bag"].items()):
                    if energy and name not in ("沙拉", "海草", "绿藻"):
                        self.step("sell", item=i, count=n, force=True)
                self.step("close_menu")
            self.travel("Beach")
            if not early_prep:
                self.fish(1270)
        if self.state["loc"] == "Mountain":
            self.travel("Town")
        if self.day == 12 and self.state["cash"] >= 20880 and self.state["t"] < 1200:
            self.travel("Saloon")
            if self.step("open_shop").startswith("成功"):
                self.step("buy", item="沙拉", count=min(8, (self.state["cash"] - 20000) // 220))
                self.step("close_menu")
        self.travel("Farm")
        self.ship()
        if self.day >= 6 and self.state["t"] < 1300:
            target = max(self.adopt()["field"], 48 if self.day >= 10 else 0)
            if target and self.state["stamina"] < 55 and self.day in (10, 11):
                self.take(["大葱"])
                while self.state["stamina"] < 120 and self.eat():
                    pass
            if self.state["stamina"] > 42:
                self.prepare(max(target, 72) if early_prep else target)

    def prepare(self, target):
        if target <= 0:
            return
        self.step("tidy_backpack", purpose="farm,fish", keep=self.rod())
        self.take(["锄头", "斧头", "十字镐", "镰刀"])
        count = min(target, (self.state["stamina"] - 20) // 3, max(0, (1360 - self.state["t"]) // 3))
        if count > 0:
            self.step("till_area", count=count, force=True)

    def festival_day(self):
        self.travel("Farm")
        if self.state["mail"]:
            self.step("read_mail")
            self.resolve()
        self.step("tidy_backpack", purpose="farm")
        self.take(["锄头", "斧头", "十字镐", "镰刀", "喷壶"])
        self.adopt()
        if self.day == 13:
            for _ in range(3):
                if self.state["t"] >= 625 or self.state["stamina"] < 125:
                    break
                if not self.step("till_area", count=20, force=True).startswith("成功"):
                    break
            self.step("tidy_backpack", purpose="farm")
            self.wait("09:00")
            require(self.state["slots"] > 0 and self.state["t"] < 795, "节日窗口或背包不足")
            require(self.step("festival", action="enter").startswith("成功"), "节日入场失败")
            require(
                self.step("open_shop", shop_id="Festival_EggFestival_Pierre").startswith("成功"),
                "摊位未开放",
            )
            cash = self.state["cash"]
            seeds = min(200, cash // 100)
            require(seeds > 0, "缺少种款")
            self.step("buy", item="草莓种子", count=seeds)
            require(
                cash - self.state["cash"] == 100 * seeds and self.count("草莓种子") == seeds,
                "草莓种款或数量不符",
            )
            self.step("close_menu")
            self.step("festival", action="leave")
            require(self.state["loc"] == "Farm", "节日未退出")
        else:
            self.take(["大葱"])
        self.plant_festival_seeds()

    def plant_festival_seeds(self):
        for _ in range(36):
            if self.state["t"] >= 1390:
                break
            dry = len(layout()["dry"])
            remaining = self.count("草莓种子")
            if not dry and not remaining:
                break
            limit = min(self.adopt()["field"] or 24, 32, max(1, (1450 - self.state["t"]) // 2))
            if dry and self.day == 14:
                if self.state["stamina"] < 36:
                    if self.eat():
                        continue
                    if self.state["cash"] >= 220 and 720 <= self.state["t"] < 1160:
                        self.travel("Saloon")
                        if self.step("open_shop").startswith("成功"):
                            self.step("buy", item="沙拉", count=min(6, self.state["cash"] // 220))
                            self.step("close_menu")
                        self.travel("Farm")
                        if self.count("沙拉"):
                            continue
                    break
                self.step("water_crops", max=min(limit, dry, (self.state["stamina"] - 8) // 2))
                if len(layout()["dry"]) >= dry:
                    break
            elif remaining:
                sow_berries(self, min(limit, remaining))
                if self.count("草莓种子") == remaining:
                    if self.day == 13:
                        break
                    if self.state["stamina"] < 40:
                        if self.eat():
                            continue
                        break
                    count = min(limit, remaining, (self.state["stamina"] - 10) // 4)
                    if not self.step("till_area", count=count, force=True).startswith("成功"):
                        break
            else:
                break

    def summer_pickup(self):
        require(
            self.day == 1 and self.state["season"] == "summer" and self.state["t"] == 360,
            "夏季交接日期异常",
        )
        if "喷壶 已经升级好了" not in tool("get_state", full=True, section="基本状态"):
            return
        self.collecting_can = True
        try:
            pickup(self)
            require((layout()["equipment"]["watering_can"] or 0) >= 1, "未取回升级喷壶")
            self.record(summer_can=self.state)
        finally:
            self.collecting_can = False

    def run(self, pool):
        resume_jobs = False
        if self.state["t"] != 360:
            events = (self.folder / "trace.jsonl").read_text().splitlines()
            event = json.loads(events[-1]) if events else {}
            crops = event.get("resume_crops") is True
            field = event.get("resume_field")
            if field is not None:
                require(
                    not crops and self.day == 14 and type(field) is int and field > 0
                    and self.count("草莓种子") > 0,
                    "草莓开田交接不符",
                )
            require(
                event.get("handoff") == json.loads(json.dumps(self.state))
                and self.state["loc"] == "Farm"
                and (360 < self.state["t"] < 720 and (crops and self.day >= 15 or field is not None)
                     or self.state["t"] >= 720 and not crops)
                and "无（可以自由行动）" in self.state["menu"],
                "没有匹配的农场交接记录",
            )
            self.record(resuming=self.state)
            resume_jobs = not crops and event.get("resume_jobs") is True
            self.order = {"destination": "Mountain", "casts": 4, "field": 48}
            if crops:
                audit_field(self)
                harvest_and_water(self)
            elif field is not None:
                finish_berries(self, self.step("prepare_field", mode="resume", plan_id=field))
                self.plant_festival_seeds()
            elif self.day == 13 and self.count("草莓种子"):
                self.plant_festival_seeds()
        elif self.day >= 15:
            self.verify()
            self.order = {"casts": 4}
            audit_field(self)
            tend(self)
        else:
            self.start(pool)
            if self.day == 1:
                first_day(self)
            elif self.day <= 12:
                self.fishing_day()
            else:
                self.festival_day()
        if 7 <= self.day <= 12 and self.state["loc"] == "Farm":
            prepare_berries(self)
        if self.day >= 14:
            if self.day >= 15:
                orchard_job(self)
            if self.day >= 15 and not resume_jobs:
                brew_supplies(self)
                if self.day >= 21:
                    prepare_summer(self)
            fill_time(self)
            if self.state["t"] < 1080:
                daytime(self)
            require(self.state["t"] >= 1080 and self.state["loc"] == "Farm", "收工现场异常")
            self.ship()
            if self.day >= 15:
                smelt(self)
            if self.state["t"] < 1390:
                self.step("tidy_backpack", purpose="farm", keep="沙拉,普通蘑菇")
        else:
            daytime(self)
            finish(self)
        if self.day >= 13:
            field = layout()
            self.record(
                field_day=self.day,
                dry=len(field["dry"]),
                wet=len(field["wet"]),
                seeds=self.count("草莓种子"),
            )
        self.step("sleep", force=False)


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("folder", type=Path)
    p.add_argument("--end", type=int, choices=range(1, 29), default=14)
    args = p.parse_args()
    with (
        ExitStack() as stack,
        (args.folder.parent / "brewery.lock").open("a") as lock,
        ThreadPoolExecutor(max_workers=1) as pool,
    ):
        journal = os.open(Path(__file__).resolve().parents[1] / "日记", os.O_RDONLY)
        stack.callback(os.close, journal)
        fcntl.flock(journal, fcntl.LOCK_EX | fcntl.LOCK_NB)
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        while True:
            game = Spring(args.folder)
            if game.state["season"] == "summer" or game.day > args.end:
                if game.state["season"] == "summer":
                    require(game.day == 1 and args.end == 28, "换季终点不符")
                if game.day == args.end + 1 or game.state["season"] == "summer":
                    game.verify()
                    game.guard()
                    request(
                        "/settings",
                        revision="spring-finished-" + os.urandom(6).hex(),
                        settings={"sessionDays": 1},
                    )
                    if game.state["season"] == "summer":
                        plan_summer(game)
                        game.summer_pickup()
                game.log.close()
                break
            try:
                game.run(pool)
            except Exception as e:
                game.record(paused=str(e)[:300])
                raise
            finally:
                game.log.close()
