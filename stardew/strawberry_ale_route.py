"""First-year strawberry → pale-ale strategy and a model-free daily plan.

Only the strategy lives here; callers still validate plans and execute actions.
Cash in a morning snapshot is a spending ceiling, not proof of today's income.
"""

import os

from daily_journal import parse_day


MODE = "strawberry-ale"
START = "第1年春1日"
END = "第1年秋1日"
DAYS = 56
SPRING_FESTIVAL = "第1年春13日"
SPRING_REVIEW = "第1年春14日"
STRAWBERRY_TARGET = 200
STRAWBERRY_PRICE = 100
SPRING_ROD_BUDGET = 2000
SUMMER_HOPS_TARGET = int(os.environ.get("STARDEW_SUMMER_HOPS_TARGET", "400"))
if SUMMER_HOPS_TARGET < 1:
    raise ValueError("STARDEW_SUMMER_HOPS_TARGET 须为正整数。")
HOPS_STARTER_PRICE = 60

SUMMER_OPENING = (
    f"夏1日冲刺{SUMMER_HOPS_TARGET}株啤酒花。已有种子与新买的合计补到{SUMMER_HOPS_TARGET}颗，"
    f"每颗{HOPS_STARTER_PRICE}g；记成交数，按真实余额和现货决定能补多少。"
    "06:00查箱取食物、锄头、水壶、镰刀，立刻在旧田用 work_hops_batch(phase=prepare,count=还要新增的株数) 清枯苗和翻地。"
    "保留待办 plan_id，有空再备一小块，约08:10出门买种。买后按 plan_id 逐块收尾，然后继续 work_hops_batch(count=还要新增的株数)。"
    "工具会调用实时布局脚本，每块最多24株，自动先翻、播种再浇水。看实际待浇数，缺体力先吃再续。"
    "临近收工先浇透已种地块，把余种、待浇格与缺口写入交接，夏2日优先补播。"
)
SUMMER_CATCH_UP = (
    f"夏2日把剩余啤酒花种子当天全部补种并浇透，目标实种{SUMMER_HOPS_TARGET}株。"
    "起床先保住旧株的浇水，再用 work_hops_batch 补种。先复用清过的旧田，按实际时间缩小最后一批。"
    "体力不够先吃补给继续。只在已种数加背包及箱中种子不足目标时补买差额。"
    "补种、当天浇水和必要的铁匠铺窗口优先于钓鱼、下矿和其他闲务，临睡核对已种、干格和余种。"
)
SUMMER_FOOD = (
    "每日查蘑菇洞，有成熟蘑菇就收。先吃箱里的鱼和可食用蘑菇，缺补给时到酒馆批买220g沙拉，"
    "每份补113点。首收后优先吃金星啤酒花（81点），普通品质优先进桶。"
)
SUMMER_EQUIPMENT = (
    "每天先按箱中存货、在炉矿锭和手头树脂核算工具升级和本批小桶的铜锭、铁锭缺口。"
    "预留下一次工具升级所需矿锭，桶料另算。缺料就优先向克林特补买铜铁矿，按普通熔炉每锭5矿1煤采购并马上分炉熔炼；"
    "锁定营业和加工时间，别等下矿才开工。现金够时也向罗宾补买本批缺的木材。"
    "优先升级水壶，每天查明日天气、当前待升级工具和铁匠营业。若明日下雨，今天所有需浇的作物先浇透，"
    "闭店前用 upgrade_tool(tool=watering_can) 交壶。明天确认降雨已覆盖后跳过手浇；后天开门先用 upgrade_tool 领取，回农场补当天干格。"
    "没有雨也可在洒水器已覆盖全田时送修。否则先备好矿锭，等安全的窗口。升级后用 water_crops 自动蓄力。"
    "安排锄头、镐、斧头升级时保留次日的必需工具，并给合适的水壶升级窗口留空。"
    "继续给成熟橡树挂采集器，收就绪树脂，有料就造桶并摆放；按实际材料投入、升级送取日和实造桶数交接。"
)

SPRING_FISHING = (
    "把白天主要时间留给钓鱼，钓点按当天安排；通常晴天去山湖找深水，雨天去河里钓鲶鱼。"
    "尽量在同一个好钓点连续下竿，满包先用箱子或售鱼，留合适的鱼和采集食物；"
    "体力触及10点、扣掉返程仍够钓一批时先吃再钓。回农场前留足返程时间，睡前出货，次晨核对实际到账。"
)
SPRING_FIELD = (
    "围绕农舍和水源分批清障、备耕，用 map_info 与 prepare_field 预览实际可种格。"
    "保护登记资产，预留通道和优质洒水器中间格；核对离水源的路径、稻草人覆盖和实际能浇的格数。"
    "只算可达、未占用的种植格，节前复核 200 格；早清障，近节日再分批锄地并补查退耕。"
    "买种前若开垦被种子数限制，对已核实的农田小块用 till_area(force=true) 分批锄地。"
)
SPRING_OPENING = {
    1: "开礼物，开约15格小田种免费防风草并浇水；清通农场主要出口，登记附近成熟橡树。先留木材做农场箱和钓点箱，争取共100木材。下午走一条顺路采集线，留能吃的采集物，出货其余；春2日读威利来信领竿。",
    2: "浇水后读威利来信，去海滩领免费竹竿。带箱且清包，在可达河岸钓到晚；目标钓鱼2级、次晨2,000–2,300g。留便宜鱼当补给，售鱼或出货，为明早买竿备现款。",
    3: "首个雨天。查箱子、钓鱼等级、现金和空位，09:00到威利店；达到钓鱼2级且未有可装饵竿，优先花1,800g买玻璃纤维竿。竿和少量鱼饵合计预算2,000g，先用箱中鱼饵，缺饵才补。用 prepare_fishing(buy_rod=true) 配装，确认竿上有饵后去河里钓鲶鱼。",
    4: "浇完水去山湖连续钓鱼，利用深水和冒泡点。选择渔夫职业的菜单出现就选售鱼加25%的渔夫。优先用钓点箱处理满包，只有确实挡住收益且春13种款进度有余量才扩包。",
    5: "收首批防风草，留几份作食物及必要浇水；晨间现金参考约5,600g。够进度时可在矿洞开门后安排一段铜矿作业，限在白天短窗口，按真实铜矿和铜锭进展决定是否继续，下午转回钓鱼。",
    6: "先核对熔炉和库存，铜水壶需要5根铜锭。种款进度允许且铜有实际缺口才短时采铜、熔炼；空转就转钓鱼，留下晚间出货时间。",
    7: "查好现金、天气预报和铜锭；圈定靠水的草莓田，预留200个种植位、通路和灌溉布局，先清关键障碍。把春8日能否交水壶核对清楚，余下时间钓鱼并出货。",
    8: "钓鱼优先，晨间现金参考约14,000g。已有5铜锭、付2,000g后仍能按进度留种款且交壶期间能保住现有作物时，才顺路升级铜水壶；其余时间按天气钓鱼，晚上清一批草莓田。",
    9: "按今天实际天气钓鱼，用晚间短窗口推进草莓地清障和稻草人覆盖。水壶在升级就确认浇水如何接续，避免为等水壶空耗白天。",
    10: "晨间现金参考约17,000g。钓鱼优先，水壶到期顺路取回；清理预定田尚未打通的部分，核对200格的通路和补水点。暂缓钢水壶、采矿推层和额外采购。",
    11: "保留连续钓鱼窗口。按种款缺口安排出货，收工后分批锄已清地块，核对实种位和稻草人覆盖。水壶仍是初级时备好可食用补给，并检查回水路径。",
    12: "晨间现金参考约20,000g。现金仍有缺口就先钓鱼、售鱼；预留傍晚验完200格、稻草人、通路、浇水工具和食物。睡前给春13种款出清可售渔获，用次晨实际到账余额购种。",
    13: "上午复核并补足田格，14:00前进复活节。先买草莓再开始找彩蛋；按实时现金尽量买满，200颗是目标，有多少能买多少，每颗100g，不留300g。22:00回农场优先把种子种下；来不及浇的次晨补，剩余种子优先春14日补播。",
}


CORE = """## 草莓→淡啤酒路线
范围为第1年春1日至夏28日，秋1日只结算；当天任务只围绕现金、草莓、啤酒花与酿酒设施。
本模式的路线与预算优先于默认前30日/第一年路线和普通季度目标，不额外插入收集包、社交、建筑等支线。
先 get_state(full=true) 核对日期、天气、现金、体力、作物、等级与库存，查箱子和 craft_plan 的真实配方。
根据实时面积、通路、体力、背包和材料安排各批农务。早晨快照只是估计，未知不算已完成。
早期以免费种子和钓鱼滚动现金。免费竹鱼竿从春2日起读威利的信、去海滩触发剧情领取；春1日先种地、采集和备箱。
春13日前保护草莓款。春3日的玻璃纤维竿和少量鱼饵是优先投入，计划从春2日开始留款；其它采购按草莓款和实际回报判断。次日草案用条件预算，春2日的余额不能替代春3日开门时的可用款。
春5–7日只有现金进度允许才限时下矿补铜；第一次采矿窗口无产出就回到钓鱼。春8–12日以连续钓鱼为主，橡树保护随备田做，采集升级、推矿和挂采集器让位于种款、备田和浇水。余额参考只用来纠偏，落后就缩减杂务，照常参加复活节。
春13日09:00–14:00复活节先 festival(action="enter")，open_shop(shop_id="Festival_EggFestival_Pierre")，
buy(item="草莓种子",count=实时现金整除100)，100g/颗。执行时按到账现金更新草案预算，能买多少买多少，不留300g。核对扣款和入袋后 close_menu，再 festival(action="start") 找彩蛋或 leave 离场。
必须先买后开始找彩蛋。春7日先划定200格，春8日起分批准备田、稻草人、工具、空位与浇水能力；春12日复核，春13日优先种，缺口优先春14日补。
普通草莓春13日播种浇水可春21/25收，春16日播种浇水仍能春24/28收两轮；漏水会推迟，按实际成熟判定。
可选：春13日已有或能及时取得的20份 Speed-Gro（生长激素）先施在专用田再种草莓，可争取春20/24/28三收。
不要为这20份肥料耽误买种和大田播种；其他肥料不能叠在同一格。
耕种8级累计6900经验解锁酿酒小桶；草莓收成推动升级，但只按实际等级/配方确认，不能用日期假定解锁。
春季提前造桶：开局先读地图辨认成熟橡树，清障前用 protect_asset(action="add",x=实际坐标,y=实际坐标,reason="橡树留作树脂") 逐棵登记；用 protect_asset(action="list") 复核，再批量清理其他树木和杂物。优先保留可达的成熟橡树；可以主动用 place_item(item="橡子",x=…,y=…) 在合适、可达的空地种橡树。已有的橡树幼苗与新种下的橡子都按资产逐格登记保护，清障保留，成熟后再挂采集器；新苗不计入已挂数。
春13日购种之后主推采集4级（累计1300经验）、下矿备铜铁与煤。每台树液采集器要40木材、2铜锭。升级次晨用 craft_plan 核对配方，材料齐就分批 craft 和 place_item。春21日前尽可能多挂到成熟橡树上，每做出一批就挂一批，越多越好，不设固定上限；用 list_machines 和安放回执核对实挂数。
普通采集器约7天出一轮树脂；按实际就绪时间用 collect_machines 收树脂，收完才开始下一轮。春21日后有成熟橡树和材料就继续扩，记录采集等级、可用橡树、木材或铜锭的实际缺口。
小桶每台需要30木材、1铜锭、1铁锭、1橡树树脂。按准备挂的采集器和准备造的桶分别累计材料需求，木材、铜铁锭和煤提前攒。矿洞尽早开40层电梯，分批采铜和41层起的铁矿，备煤并熔炼。优先留足春13日买草莓的款，草莓回款后按缺口补料。春末确认耕种8级配方后尽早造桶，夏12日啤酒花首收前尽量多摆，并留出投料通路。
耕种6级解锁优质洒水器，每个铁锭、金锭、精炼石英各1，覆盖周围8格。先布局预留设备和道路再播种，首日仍核查需浇格。
prepare_field 先 mode="preview" 再同参数 execute；一次1–80格分批做。啤酒花是棚架，必须留可达采收路，不能把人或设备封死。
夏1日按今日路线集中购种、备田、播种和浇水。夏2日把已购余种补播并浇透，结合已种加库存核对开局目标。正常夏1种夏12首收，夏2种夏13首收，以后每日收，按实际生长核对。
夏季每天照料并 harvest_crops 收成熟作物；list_machines 查状态，collect_machines 收好酒与树脂，再 interact(item="啤酒花") 给空闲小桶补料。
collect_machines 不自动补料，interact 也不表示所有桶都已装满，之后再查 list_machines 核实。分批造桶、收酒补料，错峰运行而不等待全体同步。
耕种5级选农耕人（Tiller），10级能选时选工匠（Artisan）后卖淡啤酒；尚未取得工匠且现金紧时可先卖部分，不能为等待职业断现金流。
日记写实际播种日/株数、收获数量、树脂与桶数、装料/成品/库存/已售数量、实收现金及缺口；未收出的在制酒不算销售收入。
晴天先保住现有作物；雨天也查实际干燥格。动作失败或体力不足就缩减扩张、保农务和回家，零现金时用现有种子材料并钓鱼/采集恢复收入。
"""


def _date(day):
    year, season, number = parse_day(day)
    if year != 1 or season > 2 or (season == 2 and number != 1):
        raise ValueError("草莓→淡啤酒路线仅覆盖第1年春1日至秋1日结算")
    return season, number


def _phase(season, number):
    if season == 2:
        return "秋1日只核对夏季最终存档、现金、啤酒花/淡啤酒库存和在制品，写结算与未完成原因；不再扩田、购买或启动秋季生产。"
    if season == 1:
        if number == 1:
            focus = SUMMER_OPENING + "优先保开店采购和当天播种浇水，备料和升级按余量做。"
        elif number == 2:
            focus = SUMMER_CATCH_UP
        elif number <= 11:
            focus = "首收前先保浇水；推进耕种8级、橡树树脂、造桶和优质洒水器。"
        elif number < 28:
            focus = "每天浇水和采收，收酒与树脂、给空桶投料并复查。按可用现金和原料继续扩产。"
        else:
            focus = "收夏28日最后一轮啤酒花，收酒补料并核对实收现金、库存、在制品和实际产能。"
        return "\n".join((focus, SUMMER_FOOD, SUMMER_EQUIPMENT))
    if number <= 13:
        lines = [SPRING_OPENING[number]]
        if 2 <= number <= 12:
            lines.append(SPRING_FISHING)
        if 7 <= number <= 13:
            lines.append(SPRING_FIELD)
        return "\n".join(lines)
    if number <= 16:
        return "优先补播草莓并浇水；春16日是普通草莓两收的最后正常播种日。农务完成后，核对采集经验、采集器已挂数及木材/铜锭缺口，配方已解锁就分批挂。未买到草莓就恢复现金并推进夏季设施。"
    if number <= 20:
        return "先保浇水，再主攻采集器：春21日前尽可能多挂到成熟橡树，今天材料齐几台就先挂几台。逐项核对已挂数、采集等级、橡树坐标、木材铜锭和就绪日期，同时分批熔铁、储备小桶材料。"
    if number <= 27:
        return "按实际收获日查收草莓并留夏季种款。核对春21日前实挂了几台采集器，缺的继续挂，按就绪日期收树脂；核对耕种8级，按已到树脂、铜铁锭和木材分批造桶并摆好。春24普通商店关闭。"
    return "春28日最后收成熟草莓并备夏季种款，收已就绪的树脂并用合格材料造桶。交接已挂采集器和已摆桶数、下一批树脂预计日、实际木材铜铁库存及缺口，核对夏1种款、洒水器和棚架通路。"


def route_prompt(day):
    """Return the bounded strategy with the requested day's immediate focus."""
    season, number = _date(day)
    if season == 2:
        return f"## 草莓→淡啤酒路线 · {day} 最终结算\n" + _phase(season, number)
    return CORE + f"\n## {day} 的路线重点\n" + _phase(season, number)


def _objective(goal, by, *, budget=0, fallback, required=True):
    return {"goal": goal, "by": by, "budget": budget, "fallback": fallback, "required": required}


def _spring_opening_objectives(number, cash, water):
    if number == 1:
        return [_objective(SPRING_OPENING[number], "22:00",
                           fallback="木材或体力不足先放农场箱并保主路；次晨按能带的资源领竿出钓。")]
    if number == 13:
        seed_budget = cash // STRAWBERRY_PRICE * STRAWBERRY_PRICE
        return [
            _objective(f"{water}；上午核对可种地、稻草人、水壶、食物和背包空位。{SPRING_FIELD}",
                       "12:30", fallback="田准备不完，保留返程和入场时间，晚间继续。"),
            _objective(f"09:00–14:00 festival(action=\"enter\")，"
                       f"open_shop(shop_id=\"Festival_EggFestival_Pierre\")；按实时现金把草莓种子买满，"
                       f"不留300g，当前预算可买{seed_budget // STRAWBERRY_PRICE}颗。"
                       "核对扣款和入袋，close_menu 后才 festival(action=\"start\") 或 leave。",
                       "13:30", budget=seed_budget,
                       fallback="店没开或购买失败先查状态；现金够但单次买不完就接着分批，先买完再离场。"),
            _objective("22:00回农场优先播种，晚上能种的尽量种下，体力低先吃。能浇多少浇多少，"
                       "记录购买、已种和剩余株数/种子；缺水次晨先补，剩余种子优先春14日补播。",
                       "24:00", fallback="轮流续做可达田块；余种和缺水地块记到次晨交接。"),
        ]

    fishing = _objective(f"{water}；{SPRING_OPENING[number]} {SPRING_FISHING}", "24:00",
                         fallback="先查已有鱼竿和箱中补给，钓点不通换相同天气适用的可达点；"
                                  "鱼店关门就回农场出货，春12日务必睡前出货。")
    if number == 3:
        rod = _objective(SPRING_OPENING[number], "10:00", budget=min(cash, SPRING_ROD_BUDGET),
                         fallback="9点后从海滩正门进 FishShop；不满足购买条件先用竹竿钓鲶鱼，"
                                  "已有能装饵竿就从箱取饵，账户或技能还不够继续钓，次日再核对。")
        fishing["goal"] = f"{water}；{SPRING_FISHING}"
        return [rod, fishing]
    if number == 8 and cash >= 14000:
        fishing["budget"] = 2000  # Upgrade only when the live conditions in this day's goal hold.
    if number < 7:
        return [fishing]
    field = _objective(SPRING_FIELD, "24:00",
                       fallback="分批核对已清和未清格，留夜间干短活；回执没有实际株位就写缺口。"
                                "缺铜水壶先按普通水壶和补给安排，春13日早晨补锄。")
    return [fishing, field]


def fallback_plan(day, current):
    """Build a deterministic valid daily card without assuming saved progress.

    Missing cash authorizes no purchases. Executors inspect live state, skip
    completed work, and size planting batches separately from the seed purchase.
    """
    season, number = _date(day)
    current = current if isinstance(current, dict) else {}
    raw_cash = current.get("cash")
    cash = max(0, raw_cash) if type(raw_cash) is int else 0
    rain = any(word in str(current.get("weather", "")).lower() for word in ("雨", "暴风", "rain", "storm"))
    water = "按实际干燥格补水，雨天已湿的田跳过" if rain else "先 water_crops 保住现有作物，实际已湿则跳过"
    if season == 0 and number <= 13:
        return {"days": [{"date": day, "objectives": _spring_opening_objectives(number, cash, water)}]}
    income = _objective(
        "农务后用已有鱼竿在近处钓鱼补现金；按营业时间售鱼，否则回农场出货，保留必需物并记录实际到账",
        "21:00", fallback="没有鱼竿先核对可领取条件；窗口或体力不足就近采集、整理入箱并安全返家，零现金不买装备",
        required=False)
    if season == 0:
        equipment = _objective(
            ("先用 protect_asset 登记成熟橡树及已有橡树幼苗再清其他树；有合适空地时用 place_item 播种橡子并登记保护。"
             "推进采集4级，矿洞开放后采铜铁、备煤。春21日前材料够几台就制挂几台采集器，越多越好，核对实挂数和缺口" if number <= 20 else
             "复核春21日前实挂树液采集器数，有材料和成熟橡树就接着挂，保护幼树并收就绪树脂；核对农耕8级、木材和铜铁锭，材料齐就做一批小桶并摆好"),
            "21:30", fallback="配方未解锁则先补采集经验或等次晨核对；缺料就采和熔真实缺口，现有材料够几台先挂几台，保持必要浇水与草莓/夏季种款。",
            required=True)
    production = _objective(
        "list_machines 查就绪小桶/采集器，collect_machines 收酒与树脂，再 interact(item=\"啤酒花\") 给空桶补料；复查各桶，记录收酒、装料、库存和实收款，分批错峰",
        "20:00", fallback="无桶/无原料就入箱保留啤酒花、核对制作缺口；未熟不反复等待。能选时走农耕人→工匠再卖酒，现金紧可先卖部分",
        required=True)
    if season == 2:
        objectives = [_objective(
            "只核对秋1日存档与日记，结算现金、已售淡啤酒、库存啤酒花/淡啤酒、在制品及设施数量，注明缺失证据与路线未完成项",
            "06:00", fallback="证据不全标记未知，只读核查现有存档与回执；不购买、不扩种、不启动秋季任务")]
    elif season == 1:
        food_budget = min(cash, 440)
        seed_budget = min(cash // HOPS_STARTER_PRICE, SUMMER_HOPS_TARGET) * HOPS_STARTER_PRICE
        care = _objective(f"{water}，harvest_crops 收成熟啤酒花和现金作物，记录实际株数和收量。{SUMMER_FOOD}",
                          "20:00", budget=food_budget,
                          fallback="未成熟先保浇水，体力低就吃，背包满先入箱。")
        equipment = _objective(SUMMER_EQUIPMENT, "22:00", budget=cash - food_budget,
                               fallback="铁匠今日关门就用箱里和炉里的材料，明确下次开店采购时刻；缺升级窗口先备足对应矿锭。")
        if number <= 2:
            sow = SUMMER_OPENING if number == 1 else SUMMER_CATCH_UP
            objectives = [
                _objective(sow, "24:00", budget=seed_budget,
                           fallback="现金不足先用已有种子；田格不够就把已种的浇透，入箱保留余种，记录缺口。"),
                _objective(SUMMER_FOOD + SUMMER_EQUIPMENT, "22:00", budget=cash - seed_budget,
                           fallback="保证当天播种与浇水，体力不够先吃；铁匠今日关门时用现有材料，并写清下次采购时刻。",
                           required=number == 2),
            ]
        elif number <= 11:
            objectives = [care, equipment, income]
        else:
            objectives = [care, production, equipment]
            if number == 28:
                objectives[2] = _objective(
                    "完成夏28最后户外采收与收酒补料，清点现金、原料/成品库存、在制酒、桶/树脂与实际销量，交接秋1结算",
                    "23:00", fallback="未完成事项写真实缺口；库存啤酒花/在制酒留存，停止扩种，不把明晨收入或未出酒当已到账")
    else:
        care_goal = f"{water}，harvest_crops 收成熟春作物，核对背包与田间实际状态"
        if number <= 16:
            care_goal += "；先补播现有草莓并浇透，记录日期/株数；普通草莓春16种仍可两收，此后不再以两收规划"
        elif number >= 21:
            care_goal += "；按实际播种/浇水核对草莓首收与再收，出售部分收成准备夏1尽量多买啤酒花种子"
        if number == 28:
            care_goal = "harvest_crops 查收最后成熟草莓并安排变现，核对夏1种款、洒水器覆盖、棚架通路与桶/树脂；不再浇明天枯死的春作物"
        care = _objective(care_goal, "14:00", fallback="没有草莓/尚未成熟就核实库存和真实成熟日，保护现有作物；体力不足缩田，留出返家时间")
        objectives = [care, equipment, income]
    return {"days": [{"date": day, "objectives": objectives}]}
