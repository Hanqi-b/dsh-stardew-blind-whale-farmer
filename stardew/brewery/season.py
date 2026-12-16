"""Conditional cash-flow forecast. One row per morning, no game writes.

A delivery is a batch of finished, accessible kegs, including the cost of
the inputs bought for it. Materials from gathering are paid in time, not gold.
"""

from dataclasses import dataclass, replace


@dataclass(frozen=True)
class Plan:
    # Opening assets after tool upgrades, tappers, spring kegs and irrigation.
    cash: int = 55000
    farming_xp: int = 7320
    opening_kegs: int = 12
    # Actual day of attaching each cohort of tappers, in spring.
    taps: tuple = ((18, 10), (21, 10), (26, 4))
    planting: tuple = ((1, 144), (2, 96))
    # Summer morning, cumulative target for commissioned kegs.
    builds: tuple = ((4, 24), (8, 32), (12, 48), (15, 60), (17, 72), (19, 80), (21, 88), (24, 96))
    # Effective purchases per additional keg. Full shop cost is 1725g.
    cost: int = 1200
    reserve: int = 5000
    sundries: int = 8000
    keep_hops: int = 1000
    unserviceable: int = 0
    missed: tuple = ()
    # One inspection each morning. Take the conservative two-day cycle.
    cycle: int = 2
    build_limit: int = 6


def forecast(p):
    if (
        min(p.cash, p.opening_kegs, p.reserve, p.keep_hops, p.unserviceable, p.farming_xp, p.sundries)
        < 0
        or p.cost <= 0
        or p.build_limit <= 0
        or p.cycle < 2
        or any(n < 0 or not 1 <= d <= 28 for d, n in p.taps + p.planting + p.builds)
    ):
        raise ValueError("日期或预算无效")
    cash = p.cash - p.sundries - 60 * sum(n for _, n in p.planting)
    if cash < p.reserve:
        raise ValueError("种款与周转金不足，先缩地")
    xp, built = p.farming_xp, p.opening_kegs
    pending, raw, bottles = 0, 0, 0
    due = {}
    resin = sum(n * ((28 - day) // 7) for day, n in p.taps)
    if resin < built or (built and xp < 6900):
        raise ValueError("期初桶数缺少树脂或配方支持")
    resin_due = [(day + 7 * ((28 - day) // 7 + 1) - 28, n) for day, n in p.taps]
    for d in range(1, 29):
        cash += pending
        artisan = xp >= 15000
        if d not in p.missed:
            for i, (day, n) in enumerate(resin_due):
                if day <= d:
                    resin += n
                    resin_due[i] = (d + 7, n)
        target = max([built] + [n for day, n in p.builds if day <= d])
        add = (
            min(p.build_limit, resin - built, target - built, (cash - p.reserve) // p.cost)
            if xp >= 6900 and d not in p.missed
            else 0
        )
        # Material and smelting capacity are prerequisites, not imaginary cash income.
        built += add
        cash -= add * p.cost
        picked = sum(n for day, n in p.planting if day + 11 <= d) if d not in p.missed else 0
        xp += picked * 6
        raw += picked
        collected = loaded = 0
        capacity = max(0, built - p.unserviceable)
        if d not in p.missed:
            for day in list(due):
                if day <= d:
                    collected += due.pop(day)
            bottles += collected
            if capacity:
                loaded = min(raw, capacity - sum(due.values()))
                due[d + p.cycle] = loaded
                raw -= loaded
        # Finance the first barrels before building up the autumn reserve.
        buffer = max(capacity, p.keep_hops if d >= 21 else 0)
        shipped = max(0, raw - buffer) if d not in p.missed else 0
        raw -= shipped
        # Defer the sale for Artisan only if tomorrow's necessary expenses are covered.
        sell_now = artisan or d == 28 or cash + shipped * 25 < p.reserve + p.build_limit * p.cost
        sold = bottles if sell_now and d not in p.missed else 0
        bottles -= sold
        pending = shipped * 25 + sold * (420 if artisan else 300)
        yield {
            "day": d,
            "available": cash,
            "kegs": built,
            "resin": resin - built,
            "picked": picked,
            "loaded": loaded,
            "collected": collected,
            "raw": raw,
            "shipped": shipped,
            "sold": sold,
            "next_cash": cash + pending,
            "artisan": artisan,
            "xp": xp,
        }


def summary(p):
    rows = list(forecast(p))
    return {
        **{f: sum(r[f] for r in rows) for f in ("picked", "loaded", "sold", "shipped")},
        "kegs12": rows[11]["kegs"],
        "kegs28": rows[-1]["kegs"],
        "in_kegs": sum(r["loaded"] - r["collected"] for r in rows),
        "held": rows[-1]["raw"],
        "lowest": min(r["available"] for r in rows),
        "autumn_cash": rows[-1]["next_cash"],
    }


if __name__ == "__main__":
    plan = Plan()
    for name, scenario in [
        ("基准", plan),
        ("缺料全买", replace(plan, cost=1725)),
        ("失收两天且有16个死角", replace(plan, unserviceable=16, missed=(15, 21))),
        ("每三天周转", replace(plan, cycle=3)),
    ]:
        print(name, summary(scenario))
