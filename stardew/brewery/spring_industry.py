"""Keep the hop fund liquid. Turn spare gold into tools and keg materials."""

import json
import re

from live import neighbors, require, tool, walk_distances
from shift import layout, route
from spring_grove import PLOT, SITES, grove_trees
from wood_supply import buy_wood, wood_needed

HOPS_FUND = 400 * 60
KEGS = 12
TAPS = len(SITES)
FURNACES = 4
TOOLS = {"watering_can": "喷壶", "pickaxe": "十字镐", "axe": "斧头"}
PRICES = {"铜矿石": 75, "铁矿石": 150, "煤炭": 150}
INGREDIENTS = {
    "Furnace": {"铜矿石": 20, "石头": 25},
    "Tapper": {"木材": 40, "铜锭": 2},
    "Keg": {"木材": 30, "铜锭": 1, "铁锭": 1, "橡树树脂": 1},
}


def materials(g):
    chest = tool("list_chests").split("⏱")[0]
    require(chest.startswith("成功"), "无法确认箱内库存")
    names = (
        "铜矿石",
        "铁矿石",
        "煤炭",
        "木材",
        "石头",
        "铜锭",
        "铁锭",
        "橡树树脂",
        "熔炉",
        "小桶",
        "树液采集器",
        "稻草人",
        "啤酒花种子",
        "宝箱",
    )
    stock = {}
    for item in names:
        stock[item] = g.count(item) + sum(
            int(n or 1) for n in re.findall(r"(?:：|、)" + item + r"(?: x(\d+))?(?=、|\s|$)", chest)
        )
    return stock


def metal_order(cash, stock, tools, taps, kegs, furnaces, fee=0):
    """Fund a useful first batch before stocking the rest of the copper demand."""
    budget = max(0, cash - HOPS_FUND - fee)
    barrels = max(0, KEGS - kegs - stock.get("小桶", 0))
    collectors = max(0, TAPS - taps - stock.get("树液采集器", 0))
    bars = max(0, 5 * tools + 2 * collectors + barrels - stock.get("铜锭", 0))
    iron = max(0, barrels - stock.get("铁锭", 0))
    ovens = max(0, FURNACES - furnaces - stock.get("熔炉", 0))
    copper = max(0, 20 * ovens + 5 * bars - stock.get("铜矿石", 0))
    ore = max(0, 5 * iron - stock.get("铁矿石", 0))
    coal = max(0, bars + iron - stock.get("煤炭", 0))
    order = {}
    # First secure tools and the first tappers, then balance inputs to avoid idle furnaces.
    for item, need in (
        ("铜矿石", min(copper, 120)),
        ("铁矿石", min(ore, 15)),
        ("煤炭", min(coal, 10)),
        ("铜矿石", copper),
        ("铁矿石", ore),
        ("煤炭", coal),
    ):
        n = min(need - order.get(item, 0), budget // PRICES[item])
        if n > 0:
            order[item] = order.get(item, 0) + n
            budget -= n * PRICES[item]
    return order


def can_window(day, forecast):
    # The farmer needs the can tomorrow unless it rains or spring crops are finished.
    return day == 27 or (day < 27 and day not in (22, 24) and "雨" in forecast)


def forecast_from(basic):
    m = re.search(r"明天天气：([^，\n]+)", basic)
    return m[1] if m else ""


def select_upgrade(day, forecast, dry, levels, cash, copper, iron, pending):
    if pending or day > 27 or day in (22, 24):
        return None
    spare = cash - HOPS_FUND
    if can_window(day, forecast):
        if dry:
            return None
        if levels["watering_can"] == 0 and copper >= 5 and spare >= 2000:
            return "watering_can"
        if levels["watering_can"] == 1 and iron >= 5 and spare >= 5000:
            return "watering_can"
    # Do not tie up Clint on the 27th or use the last upgrade fee for a different tool.
    if day >= 26:
        return None
    reserve = {0: 2000, 1: 5000}.get(levels["watering_can"], 0)
    if copper >= 5 and spare >= 2000 + reserve:
        for name in ("pickaxe", "axe"):
            if levels[name] == 0:
                return name
    return None


def fetch(g, item, n):
    if g.count(item) < n:
        g.step("take_items", items=item, count=n - g.count(item))
    return g.count(item) >= n


def recipe(g, name, stock):
    if not all(stock[k] >= v for k, v in INGREDIENTS[name].items()):
        return None
    plan = tool("craft_plan", recipe=name)
    match = re.match(r"成功：制作 (.+?) 1 次", plan)
    if not match or g.state["slots"] < 5:
        g.record(craft_blocked=name, reason=plan.splitlines()[0] if not match else "背包空间不足")
        return None
    for item, n in INGREDIENTS[name].items():
        if not fetch(g, item, n):
            return None
    product = match[1]
    before = g.count(product)
    g.step("craft", recipe=name)
    return product if g.count(product) > before else None


def machine_count(text):
    return sum(map(int, re.findall(r"）(\d+) 台", text)))


def field_boxes(farm, plan):
    # Mirror GameActions.Fields: dirt across a one-tile path belongs to the
    # same field, and even its unplanted interior is off limits to machines.
    dirt = {(x, y) for y, row in enumerate(farm["soil"]) for x, ch in enumerate(row) if ch in "sd"}
    for key in ("dry", "wet", "hops"):
        dirt.update(map(tuple, farm.get(key, ())))
    dirt.update(map(tuple, plan.get("protected_tiles", ())))
    while dirt:
        group = [dirt.pop()]
        for tile in group:
            for step in neighbors(tile):
                for q in (step, *neighbors(step)):
                    if q in dirt:
                        dirt.remove(q)
                        group.append(q)
        if len(group) >= 4:
            xs, ys = zip(*group)
            for x in range(min(xs), max(xs) + 1):
                for y in range(min(ys), max(ys) + 1):
                    yield x, y


def machine_sites(farm, plan):
    """Locate usable sites after the trellises and the entire oak grove grow in."""
    entry, player = tuple(farm["entry"]), tuple(farm["player"])
    blocked = SITES | {(t["x"], t["y"]) for t in farm["oak"]}
    for source, keys in (
        (farm, ("planned_blocked", "hops", "scarecrows")),
        (plan, ("protected_tiles", "scarecrows_to_place", "existing_scarecrows")),
    ):
        for key in keys:
            blocked |= set(map(tuple, source.get(key, ())))
    rows = [
        "".join("0" if (x, y) in blocked else ch for x, ch in enumerate(row))
        for y, row in enumerate(farm["walkable"])
    ]
    home = walk_distances(rows, entry)
    now = walk_distances(farm["walkable"], player)
    reserved = set(PLOT) | {entry, player} | set(field_boxes(farm, {}))
    reserved.update(map(tuple, farm["reserved"]))
    reserved.update(map(tuple, plan.get("aisles", ())))
    sites = (home.keys() & now.keys()) - reserved
    # A planned field box can encompass unused land. Prefer its perimeter for
    # later expansion if it costs at most a short detour.
    future = set(field_boxes(farm, plan))
    for x, y in sorted(sites, key=lambda p: (home[p] + now[p] + 18 * (p in future), home[p], p)):
        if farm["soil"][y][x] in "sd":
            continue
        stands = [q for q in neighbors((x, y)) if q in home and q in now]
        if not stands:
            continue
        # Keep routes and the last usable stand beside any other machine.
        if any(
            q not in home and not any(n != (x, y) and n in home for n in neighbors(q))
            for q in neighbors((x, y))
        ):
            continue
        after = rows.copy()
        after[y] = rows[y][:x] + "0" + rows[y][x + 1:]
        if len(walk_distances(after, entry)) == len(home) - 1:
            yield (x, y), min(stands, key=lambda q: now[q])


def install(g, item, plan=None):
    if g.state["loc"] != "Farm" or not g.count(item) or g.state["t"] > 1260:
        return False
    if plan is None:
        path = g.folder / "summer-design.json"
        plan = json.loads(path.read_text()) if path.exists() else {}
    probes = {}
    for (x, y), stand in machine_sites(layout(), plan):
        if stand not in probes:
            if len(probes) >= 20:
                break
            # The mod's storage probe checks real field bounding boxes, doors,
            # collision, reachable adjacencies and exits without moving the player.
            result = tool("storage_info", location="Farm", near=f"{stand[0]},{stand[1]}")
            require(result.startswith("成功"), "无法核对机器空位")
            probes[stand] = result.partition("。可扩 ")[2].split("\n")[0]
        if f"({x},{y})" not in probes[stand]:
            continue
        before = g.count(item)
        result = g.step("place_item", item=item, x=x, y=y)
        if result.startswith("成功"):
            require(g.count(item) == before - 1 and layout()["walkable"][y][x] == "0", "机器摆放未确认")
            g.record(installed=item, site=[x, y], stand=stand)
            return True
        require(g.count(item) == before, "放置失败后库存变化")
        if g.state["t"] > 1260 or g.state["loc"] != "Farm":
            break
    g.record(install_blocked=item, probes=len(probes))
    return False


def smelt(g, *, expand=False):
    if g.state["loc"] != "Farm" or g.state["t"] >= 1350 or g.state["slots"] < 3:
        return
    machines = tool("list_machines", item="熔炉")
    if "待收：" in machines:
        g.step("collect_machines", item="熔炉")
        machines = tool("list_machines", item="熔炉")
    if expand and machine_count(machines) < FURNACES:
        stock = materials(g)
        item = None
        if stock["熔炉"]:
            if fetch(g, "熔炉", 1):
                item = "熔炉"
        elif not machine_count(machines) or stock["铜矿石"] >= 45:
            item = recipe(g, "Furnace", stock)
        if item:
            install(g, item)
            machines = tool("list_machines", item="熔炉")
    idle = machines.count(" 空闲")
    if not idle:
        return
    stock = materials(g)
    for _ in range(min(idle, stock["煤炭"])):
        ore = (
            "铜矿石"
            if stock["铜矿石"] >= 5 and (stock["铜锭"] < 7 or stock["铁矿石"] < 5 or stock["铁锭"] >= 5)
            else "铁矿石"
        )
        if (
            stock[ore] < 5
            or not fetch(g, ore, min(stock[ore], 5 * idle))
            or not fetch(g, "煤炭", min(stock["煤炭"], idle))
        ):
            break
        before = g.count(ore)
        r = g.step("interact", item=ore)
        if not r.startswith("成功"):
            break
        require(before - g.count(ore) == 5, "熔炉投料数量变化异常")
        stock[ore] -= 5
        stock["煤炭"] -= 1


def shop(g, order, reserve):
    if not order:
        return
    r = g.step("open_shop")
    if not r.startswith("成功"):
        return
    for item, n in order.items():
        price = PRICES[item]
        if not re.search(re.escape(item) + rf"\s+{price}g\b", r):
            continue
        cash = g.state["cash"]
        n = min(n, (cash - reserve) // price)
        if n <= 0 or g.state["slots"] < 1:
            continue
        before = g.count(item)
        res = g.step("buy", item=item, count=n)
        if res.startswith("失败") and g.state["cash"] == cash and g.count(item) == before:
            continue
        require(
            g.count(item) == before + n
            and cash - g.state["cash"] == n * price
            and g.state["cash"] >= reserve,
            "铁匠铺账目不符",
        )
    g.step("close_menu")


def collect_tool(g):
    res = g.step("upgrade_tool")
    g.resolve()
    require(res.startswith("成功：已取回"), "铁匠未交回工具")


def pickup(g):
    if "已经升级好了" not in tool("get_state", full=True, section="基本状态"):
        return
    if g.state["t"] < 540:
        g.wait("09:00")
    g.travel("Blacksmith")
    collect_tool(g)
    g.travel("Farm")


def smith(g):
    if g.day == 24 or g.state["t"] >= 890:
        return
    basic = tool("get_state", full=True, section="基本状态")
    forecast = forecast_from(basic)
    ready = "已经升级好了" in basic
    pending = "正在铁匠铺升级" in basic
    if not ready and g.state["cash"] < HOPS_FUND + 75:
        return
    if not pending:
        chest = tool("list_chests")
        for key, name in TOOLS.items():
            if layout()["equipment"][key] is None:
                found = re.search(r"(?:：|、)([^、：\s（]*" + name + r")", chest)
                if found:
                    g.take([found[1]])
    f = layout()
    stock = materials(g)
    levels = f["equipment"]
    selected = select_upgrade(
        g.day,
        forecast,
        len(f["dry"]),
        levels,
        g.state["cash"],
        stock["铜锭"],
        stock["铁锭"],
        pending,
    )
    fee = 0 if not selected else 2000 if levels[selected] == 0 else 5000
    # Don't spend the next hand-in fee or food money on stockpiled ore.
    future_fee = 0
    if g.day < 27:
        if selected != "watering_can":
            future_fee = {0: 2000, 1: 5000}.get(levels["watering_can"], 0)
        if g.day < 25 and any(levels[k] == 0 and selected != k for k in ("pickaxe", "axe")):
            future_fee = max(future_fee, 2000)
    reserved = fee + future_fee + (1100 if g.day < 26 else 0)
    order = metal_order(
        g.state["cash"],
        stock,
        sum(levels[k] == 0 for k in TOOLS),
        sum(t["tapped"] for t in grove_trees(f).values()),
        machine_count(tool("list_machines", item="Keg")),
        machine_count(tool("list_machines", item="熔炉")),
        reserved,
    )
    g.record(metals=stock, upgrade=selected, order=order, reserve=HOPS_FUND + reserved)
    if not selected and not order and not ready:
        return
    if selected and not fetch(g, "铜锭" if fee == 2000 else "铁锭", 5):
        return
    if g.state["t"] < 510:
        g.wait("08:30")
    g.travel("Town")
    if g.state["t"] < 540:
        g.wait("09:00")
    if g.state["t"] < 960:
        g.travel("Blacksmith")
        if g.state["t"] < 960:
            if ready:
                collect_tool(g)
            if g.state["t"] < 900 or selected != "watering_can":
                shop(g, order, HOPS_FUND + reserved)
            if selected and g.state["t"] < 960:
                cash = g.state["cash"]
                res = g.step("upgrade_tool", tool=selected)
                g.resolve()
                require(
                    (
                        res.startswith("成功")
                        and cash - g.state["cash"] == fee
                        and g.state["cash"] >= HOPS_FUND
                    )
                    or (res.startswith("失败") and cash == g.state["cash"]),
                    "升级账目不符",
                )
    g.travel("Farm")
    if selected == "watering_can":
        require(
            re.search(r"喷壶\s*正在铁匠铺升级", tool("get_state", full=True, section="基本状态")),
            "喷壶送修未确认",
        )


def hang_tapper(g, stock):
    farm = layout()
    trees = grove_trees(farm).values()
    installed = sum(t["tapped"] for t in trees)
    if installed >= TAPS:
        return False
    targets = {(t["x"], t["y"]) for t in trees if t["stage"] >= 5 and not t["tapped"] and not t["stump"]}
    if not route(farm["walkable"], farm["player"], targets):
        g.record(tapper_blocked="没有可达的成熟橡树", day=g.day)
        return False
    item = "树液采集器"
    if stock[item]:
        if not fetch(g, item, 1):
            return False
    else:
        # Start the first resin cycle even if the next tool's five bars aren't ready.
        if installed and stock["铜锭"] < 7:
            return False
        item = recipe(g, "Tapper", stock)
        if not item:
            return False
    for _ in range(6):
        site = route(farm["walkable"], farm["player"], targets)
        if not site or g.state["t"] >= 1250:
            break
        targets.remove(site)
        x, y = site
        r = g.step("place_item", item=item, x=x, y=y, force=True)
        farm = layout()
        if r.startswith("成功"):
            require(
                any(o["x"] == x and o["y"] == y and o["tapped"] for o in farm["oak"]),
                "挂树未确认",
            )
            g.record(tapper_installed=site, day=g.day, total=installed + 1)
            return True
    g.record(tapper_blocked="没有成功挂上可达的成熟橡树", day=g.day)
    return False


def brew_supplies(g):
    if g.state["t"] >= 1240 or g.state["loc"] != "Farm":
        return
    # Robin is closed on summer 2. Stock up before the season changes,
    # after the watering can handoff and before the summer planting rush.
    if g.day == 28 and g.state["t"] < 920 and g.state["cash"] > HOPS_FUND + 6000:
        stock = materials(g)
        tapped = sum(t["tapped"] for t in grove_trees(layout()).values())
        need = wood_needed(stock, installed_kegs=machine_count(tool("list_machines", item="Keg")),
                           tapped=tapped)
        if need and g.state["slots"] and g.state["t"] >= 540:
            bought = buy_wood(g, need, reserve=HOPS_FUND + 6000)
            g.record(wood_order=need, purchased=bought)
            g.travel("Farm")
    smelt(g, expand=True)
    if "待收：橡树树脂" in tool("list_machines", item="Tapper"):
        g.step("collect_machines", item="Tapper")
    for _ in range(4):
        if g.state["t"] >= 1250:
            break
        stock = materials(g)
        if stock["小桶"]:
            keg = "小桶" if fetch(g, "小桶", 1) else None
        else:
            keg = recipe(g, "Keg", stock)
        if keg and install(g, keg):
            continue
        if not hang_tapper(g, stock):
            break
