import json
import subprocess
from time import monotonic

from claude_day import ask


def propose(facts):
    start = monotonic()
    example = (
        {"destination": "Forest", "casts": 0, "field": 24}
        if facts["day"] == 1
        else {"destination": "Mountain", "casts": 4, "field": 24}
    )
    prompt = (
        """你负责星露谷单人标准农场前14天的经营，只输出以下格式的JSON，不写解释或代码。
"""
        + json.dumps(example)
        + """
参考 history 中昨日收工时间、剩余体力、近期失败和已验证岸边。avoid 为找不到水的具体站位，同一地图有成功岸边仍可选。不要重复无效路线。上一日早退时优先保证有效钓鱼时长和补足田地。
春13日节日买200颗草莓，需20000g；春14尽量全部播种浇水，之后为酿酒准备。春1先种15防风草和做箱，再选采集地点 Forest 或 Beach。春2领竹竿。春2至12选择钓鱼点 Mountain（山湖）、Town（河）或 Beach（便于卖鱼）；晴天偏山湖，雨天河。春1没有鱼竿，casts填0。春2日起casts每批竿数选3或4；field 计划今日准备田格数选0、24、48、72，春13-14为播种单批上限，优先保证种款和作物，程序按现场时间现金体力及天气调整。实况为"""
        + json.dumps(facts, ensure_ascii=False)
    )
    try:
        order, models = ask(prompt)
        if not (
            isinstance(order, dict)
            and set(order) == {"destination", "casts", "field"}
            and order["destination"]
            in (("Forest", "Beach") if facts["day"] == 1 else ("Mountain", "Town", "Beach"))
        ):
            raise ValueError("destination")
        if type(order["casts"]) is not int or order["casts"] not in (
            (0, 3, 4) if facts["day"] == 1 else (3, 4)
        ):
            raise ValueError("casts")
        if not (type(order["field"]) is int and order["field"] in (0, 24, 48, 72)):
            raise ValueError("field")
        return {
            "source": "claude-ds",
            "models": models,
            "order": order,
            "seconds": round(monotonic() - start, 2),
        }
    except (ValueError, TypeError, KeyError, OSError, subprocess.SubprocessError) as e:
        return {"source": "local", "error": type(e).__name__, "seconds": round(monotonic() - start, 2)}


def replan(facts):
    """Ask for one of the currently executable tasks. Never execute model text."""
    prompt = """你负责星露谷酿酒农场。原计划已完成或受阻，依据当前时间、体力、背包、箱子、今日已试工作和物资缺口，从 options 选一项马上执行。只输出 JSON，形如 {"job":"fish"}。
优先保草莓收成和次日补给。春末为啤酒花、灌溉和酿酒攒钱与材料，资金目标55000g。fish=取竿钓鱼出货，mine=分段下普通矿井推进电梯收集铜铁，wood=收集木材，cave=取蘑菇补给，forage=外出采集。晴天浇透后体力少可用食物。采集未到4级时优先伐木解锁树液采集器。保留400株啤酒花种款24000g，超出种款的资金由执行器在铁匠铺批量买铜、补铁、升级工具。长时间空档可下矿，现金不足时优先钓鱼，缺补给可先取蘑菇。执行器会取装备并预留回程。禁止选列表以外或已经失败的工作。
现场：""" + json.dumps(facts, ensure_ascii=False)
    start = monotonic()
    try:
        result, models = ask(prompt)
        if (
            not isinstance(result, dict)
            or set(result) != {"job"}
            or result["job"] not in facts["options"]
        ):
            raise ValueError("job")
        decision = {"source": "claude-ds", "models": models, "job": result["job"]}
    except (ValueError, TypeError, KeyError, OSError, subprocess.SubprocessError) as exc:
        decision = {"source": "local", "error": type(exc).__name__, "job": facts["options"][0]}
    decision["seconds"] = round(monotonic() - start, 2)
    return decision
