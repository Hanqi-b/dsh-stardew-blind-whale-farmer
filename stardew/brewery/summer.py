"""Open the summer hop field from the live farm, preserving the spring handoff."""

import argparse
import fcntl
import json
import os
import re
import subprocess
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from time import monotonic

from claude_day import COMPACT_WINDOW, EFFORT, ask
from live import kegs, neighbors, request, require, tool, walk_distances
from shift import layout
from spring import Spring
from spring_field import farm_assets, saved_field
from spring_grove import grove_trees, reserve_grove
from spring_industry import fetch, install, machine_count, materials
from wood_supply import buy_wood, wood_needed
from hops_layout import protected_hops, uncovered

TARGET = 400
SEED = "啤酒花种子"


def plan_shift(facts):
    prompt = """你负责星露谷夏初啤酒花开田决策，目标尽早完成400株且每日浇透。已有固定图纸和稻草人全覆盖。
根据实种、剩余、干地、时间、体力、补给和天气选择今天的参数。先浇水。每30格开田约需游戏内70至180分钟，
每30格浇水约需50至90分钟。午夜前留出回家时间。batch取16、24或30，water取24、36或48。
route选near优先就近开田减少走路，或reuse优先复用枯苗地省体力。只输出JSON对象，例如
{"batch":30,"water":48,"route":"near"}。现场：""" + json.dumps(facts, ensure_ascii=False)
    start = monotonic()
    result = {"effort": EFFORT, "compact_window": COMPACT_WINDOW}
    try:
        order, models = ask(prompt)
        if not (isinstance(order, dict) and set(order) == {"batch", "water", "route"}
                and type(order["batch"]) is int and order["batch"] in (16, 24, 30)
                and type(order["water"]) is int and order["water"] in (24, 36, 48)
                and order["route"] in ("near", "reuse")):
            raise ValueError("无效的开田参数")
        result.update(source="claude-ds", models=models, order=order)
    except (ValueError, TypeError, KeyError, OSError, subprocess.SubprocessError) as exc:
        result.update(source="local", error=type(exc).__name__)
    result["seconds"] = round(monotonic() - start, 2)
    return result


def select_batch(farm, todo, limit, route="reuse"):
    # Reuse tilled beds first. Within each patch, minimize walking between rows.
    start = tuple(farm["player"])

    def distance(a, b):
        return abs(a[0] - b[0]) + abs(a[1] - b[1])

    anchor = min(todo, key=lambda p: (route == "reuse" and farm["soil"][p[1]][p[0]] == "b", distance(start, p), p))
    return set(sorted(todo, key=lambda p: (distance(anchor, p), distance(start, p), p))[:limit])


def batch_args(plan, tiles):
    args = plan["prepare_field"].copy()
    args["layout"] = "\n".join(
        "".join(
            "." if c == "+" and (args["x1"] + x, args["y1"] + y) not in tiles else c
            for x, c in enumerate(row)
        )
        for y, row in enumerate(args["layout"].splitlines())
    )
    require(args["layout"].count("+") == len(tiles) > 0, "播种区域超出图纸")
    return args


class Nightfall(Exception):
    """The game has stopped farm actions. Leave the open field for morning."""


class Summer(Spring):
    season = "summer"
    planner = None

    def guard(self):
        super().guard()
        require(not request("/settings")["sessionEnded"], "本次游戏时段已结束")

    def supply(self):
        farm = layout()
        stock = materials(self)
        need = TARGET - len(farm["hops"]) - stock[SEED]
        require(self.day == 1 and need >= 0, "复核夏季初始库存")
        if stock[SEED] > farm["equipment"]["seeds"]:
            require(fetch(self, SEED, stock[SEED]), "箱内种子未取齐")
        if need:
            require(self.state["slots"] >= 1 and self.state["cash"] >= need * 60, "种子预算或空间不足")
            self.travel("SeedShop")
            require(self.step("open_shop").startswith("成功"), "种子店未开")
            try:
                cash = self.state["cash"]
                receipt = self.step("buy", item=SEED, count=need)
                require(receipt.startswith("成功") and cash - self.state["cash"] == need * 60
                        and layout()["equipment"]["seeds"] == TARGET - len(farm["hops"]), "种子数量或扣款不符")
            finally:
                self.step("close_menu")
        tapped = sum(t["tapped"] for t in grove_trees(farm).values())
        installed = machine_count(tool("list_machines", item="Keg"))
        shortage = wood_needed(stock, tapped=tapped, installed_kegs=installed)
        if not stock["宝箱"]:
            shortage += 50
        self.record(wood_order=shortage, stock=stock, tapped=tapped)
        purchased = buy_wood(self, shortage, reserve=6000)
        require(purchased == shortage, f"木材补货 {purchased}/{shortage}")
        self.travel("Farm")

    def preview(self, args, n):
        require(args["mode"] == "preview" and args["scarecrow"] and "C" not in args["layout"], "未保护的图纸")
        r = self.step("prepare_field", **args)
        require(r.startswith("成功") and f"种植 {n}/{n} 格" in r and "含已有稻草人预计全部受保护" in r,
                "开田预览失败 " + r[:140])
        self.record(verified_tiles=n, field_receipt=r.split("种植 ")[-1][:110])

    def setup(self):
        require(self.state["loc"] == "Farm" and self.day == 1, "仅夏一农场布置")
        f = layout()
        require(f["equipment"]["seeds"] == TARGET and not f["hops"], "检查种子")
        reserve_grove(f)
        _, crows, machines = farm_assets(self.save)
        f["scarecrows"] = sorted(crows)
        f["machines"] = sorted(machines)
        f["equipment"]["hoe"] = 0
        plan = protected_hops(f, TARGET)
        require(not uncovered(plan["protected_tiles"], crows), "稻草人未覆盖")
        self.preview(plan["prepare_field"], TARGET)
        (self.folder / "summer-design.json").write_text(json.dumps(plan, ensure_ascii=False))
        if not self.count("小桶") and materials(self)["小桶"]:
            require(fetch(self, "小桶", 1), "未取到库存小桶")
        if self.count("小桶"):
            require(install(self, "小桶", plan), "小桶安装失败")
        require(kegs(), "小桶未就位")
        if self.state["slots"] < 3:
            if not self.count("宝箱"):
                self.step("take_items", items="宝箱", count=1)
            if not self.count("宝箱"):
                self.step("craft", recipe="Chest")
            require(install(self, "宝箱", plan), "储物箱未就位")
        self.step("tidy_backpack", purpose="farm", keep="啤酒花种子,沙拉,普通蘑菇,镰刀,铜喷壶,锄头")
        if not self.count("锄头"):
            self.step("take_items", items="锄头", count=1)
        require(all(self.count(n) for n in ("锄头", "铜喷壶", "镰刀", SEED)), "开田物资不齐")
        self.preview(plan["prepare_field"], TARGET)

    def snack(self):
        food = next((n for n in ("沙拉", "普通蘑菇") if self.count(n)), None)
        require(food, "需要补充食物")
        old = self.state["stamina"]
        i = next(i for i, (name, _, _) in self.state["bag"].items() if name == food)
        self.step("eat", item=i)
        require(self.state["stamina"] > old, "补充体力失败")

    def sow(self, plan, tiles, *, detour=True):
        args = batch_args(plan, tiles)
        self.preview(args, len(tiles))
        self.record(batch=sorted(tiles))
        r = self.step("prepare_field", **{**args, "mode": "execute"})
        self.finish_batch(r, plan if detour else None)

    def work_around(self, plan):
        """Keep the blocked plan intact while working a disjoint part of the field."""
        f = layout()
        reserved = set(map(tuple, f["planned_blocked"]))
        hops = set(map(tuple, f["hops"]))
        target = set(map(tuple, plan["protected_tiles"]))
        require(reserved and reserved | hops <= target, "开田待办超出保护范围")
        if self.state["stamina"] < 50:
            self.snack()
        dry = hops.intersection(map(tuple, f["dry"]))
        if dry:
            self.step("water_crops", max=min(16, len(dry)))
            return
        todo = target - reserved - hops
        if todo and self.state["t"] < 1290:
            tiles = select_batch(f, todo, min(12, len(todo)))
            self.sow(plan, tiles, detour=False)
            require(tiles <= set(map(tuple, layout()["hops"])), "绕行批次未完成")
            return
        self.step("wait", minutes=10)

    def finish_batch(self, r, plan=None):
        for retry in range(7):
            if r.startswith("成功"):
                break
            if self.state["t"] >= 1440 and "停止农活" in r:
                raise Nightfall
            pending = re.search(r"prepare_field mode=resume plan_id=(\d+)", r)
            if not pending:
                break
            if "体力" in r.splitlines()[0]:
                self.snack()
            elif "站位有变化" in r and self.state["t"] < 1440:
                if plan is not None and retry < 2 and self.state["t"] < 1360:
                    self.work_around(plan)
                elif retry:
                    self.step("wait", minutes=10)
            else:
                break
            r = self.step("prepare_field", mode="resume", plan_id=int(pending[1]))
        require(r.startswith("成功"), "棚架施工中断 " + r[:200])

    def recover_batch(self, plan, target):
        outstanding = set(map(tuple, layout()["planned_blocked"]))
        if not outstanding:
            return
        rows = (self.folder / "trace.jsonl").read_text().splitlines()
        expected = dict(batch_args(plan, outstanding), mode="execute")
        # A detour can be the most recent execute even after that batch finished.
        matched = any(r.get("command") == "prepare_field" and r["args"] == expected
                      for r in map(json.loads, reversed(rows)))
        ids = re.findall(r"prepare_field mode=resume plan_id=(\d+)", tool("get_state", full=True, section="基本状态"))
        require(outstanding <= target and len(ids) == 1 and matched, "开田待办和原图不匹配")
        self.finish_batch(self.step("prepare_field", mode="resume", plan_id=int(ids[0])), plan)

    def restore_aisles(self, plan):
        f = layout()
        blocked = {(x, y) for x, y in plan["aisles"] if f["walkable"][y][x] != "1"}
        for x, y in sorted(blocked):
            # Overnight debris can invalidate every batch sharing this path.
            # Clear just that square. The game preserves crops and equipment.
            self.step("clear_area", x1=x, y1=y, x2=x, y2=y, include_trees=False)
            require(layout()["walkable"][y][x] == "1", f"走道 ({x},{y}) 无法安全清理")

    def plant(self):
        plan = json.loads((self.folder / "summer-design.json").read_text())
        target = set(map(tuple, plan["protected_tiles"]))
        require(len(target) == TARGET and not plan["scarecrows_to_place"], "夏季图纸未就绪")
        for _ in range(6):
            if self.state["t"] >= 1440:
                self.overnight()
            self.resolve()
            self.travel("Farm")
            crows = saved_field(self.save)[1]
            require(not uncovered(target, crows), "稻草人覆盖变化")
            self.restore_aisles(plan)
            self.recover_batch(plan, target)
            self.preview(plan["prepare_field"], TARGET)
            order = {"batch": 30, "water": 48, "route": "reuse"}
            decision = None
            if self.planner:
                f = layout()
                facts = {k: self.state[k] for k in ("day", "clock", "weather", "stamina", "cash")}
                facts.update(planted=len(f["hops"]), dry=len(f["dry"]), seeds=f["equipment"]["seeds"],
                             salad=self.count("沙拉"), mushrooms=self.count("普通蘑菇"))
                decision = self.planner.submit(plan_shift, facts)
                self.record(planning=facts)
            for _ in range(85):
                f = layout()
                hops = set(map(tuple, f["hops"]))
                dry = hops.intersection(map(tuple, f["dry"]))
                seeds = f["equipment"]["seeds"]
                require(hops <= target and len(hops) + seeds == TARGET, "实种与种子总数不符")
                self.record(planted=len(hops), dry=len(dry), seeds=seeds, day=self.day, at=self.state["clock"])
                if hops == target and not dry:
                    reach = walk_distances(f["walkable"], tuple(f["entry"]))
                    installed = kegs()
                    require(installed, "没有可用小桶")
                    for tile in hops | installed.keys():
                        require(any(n in reach for n in neighbors(tile)), f"操作格不可达 {tile}")
                    self.record(hops_done=self.state, protected=len(hops), dry=0, kegs=len(installed))
                    return
                remaining = 1440 - self.state["t"]
                if remaining <= 25 or (remaining < 55 and not dry):
                    break
                if decision and (decision.done() or not dry):
                    result = decision.result()
                    self.guard()
                    order = result.get("order", order)
                    self.record(decision=result, at=self.state["clock"], applied="order" in result)
                    decision = None
                if self.state["stamina"] < 60:
                    self.snack()
                    continue
                if dry:
                    amount = min(order["water"], len(dry), (self.state["stamina"] - 10) // 2, max(1, remaining // 3))
                    r = self.step("water_crops", max=amount)
                    require(len(dry.intersection(map(tuple, layout()["dry"]))) < len(dry), "浇水停滞 " + r[:125])
                    continue
                n = min(order["batch"], seeds, max(1, remaining // 6), (self.state["stamina"] - 10) // 2)
                tiles = select_batch(f, target - hops, n, order["route"])
                try:
                    self.sow(plan, tiles)
                except Nightfall:
                    break
                require(tiles <= set(map(tuple, layout()["hops"])), "实种坐标偏离图纸")
            self.overnight()
        raise RuntimeError("达到夏季施工天数上限")

    def overnight(self):
        require(self.state["t"] >= 1380 and self.day < 6, "核对剩余工作量")
        self.step("sleep", force=False)
        self.day = self.state["day"]
        self.steps = 0

    def opening(self):
        if self.day == 1 and not layout()["hops"]:
            self.supply()
            self.setup()
        self.plant()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("folder", type=Path)
    parser.add_argument("action", nargs="?", choices=["opening", "supply", "setup", "plant"], default="opening")
    args = parser.parse_args()
    with (args.folder.parent / "brewery.lock").open("a") as lock, ThreadPoolExecutor(max_workers=1) as pool:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        game = Summer(args.folder)
        game.planner = pool
        old_limit = request("/settings")["settings"]["sessionDays"]
        extend = args.action in ("plant", "opening") and 0 < old_limit < 6
        try:
            require(game.state["season"] == "summer" and 1 <= game.day <= 6, "夏季开田日期不符")
            (args.folder / "summer-run").touch()
            game.record(resuming=game.state)
            if extend:
                request("/settings", revision="summer-" + os.urandom(6).hex(), settings={"sessionDays": 6})
            getattr(game, args.action)()
        except Exception as exc:
            game.record(paused=str(exc)[:250])
            raise
        finally:
            game.log.close()
            if extend:
                s = request("/settings")
                if s["instance"] == game.instance and not s["playerInControl"] and s["settings"]["sessionDays"] == 6:
                    request("/settings", revision="summer-" + os.urandom(6).hex(), settings={"sessionDays": old_limit})


if __name__ == "__main__":
    main()
