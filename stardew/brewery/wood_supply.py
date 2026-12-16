"""Buy only the timber missing from the next set of farm equipment."""

import re

from live import require


def wood_needed(stock, *, installed_kegs=0, tapped=0, new_crows=0, target_kegs=24, target_taps=24):
    """Stock includes loose machines and materials in the pack and farm chests."""
    kegs = max(0, target_kegs - installed_kegs - stock.get("小桶", 0))
    taps = max(0, target_taps - tapped - stock.get("树液采集器", 0))
    crows = max(0, new_crows - stock.get("稻草人", 0))
    return max(0, 30 * kegs + 40 * taps + 50 * crows - stock.get("木材", 0))


def buy_wood(g, deficit, *, reserve=24000, unit_price=10, keep_slots=0, deadline=1020):
    """Return wood actually bought, leaving the route after the shop to the caller."""
    require(unit_price > 0 and reserve >= 0 and keep_slots >= 0, "木材预算无效")
    deadline = min(deadline, 17 * 60)

    def capacity():
        partial = sum(999 - n for name, n, _ in g.state["bag"].values() if name == "木材")
        free = max(0, g.state["slots"] - keep_slots)
        return min(partial + 999 * free, (g.state["cash"] - reserve) // unit_price)

    if g.state["day"] % 7 == 2 or not 9 * 60 <= g.state["t"] < deadline or min(deficit, capacity()) <= 0:
        return 0
    g.travel("ScienceHouse")
    if g.state["t"] >= deadline or capacity() <= 0:
        return 0
    menu = g.step("open_shop", shop_id="Carpenter")
    if not menu.startswith("成功"):
        g.resolve()
        return 0
    bought = 0
    try:
        price = re.search(r"(?m)^\s*\d+: 木材 (\d+)g(?: 库存(\d+))?\s*$", menu)
        if not price or int(price[1]) != unit_price:
            g.record(wood_blocked="木材报价未确认", expected=unit_price)
            return 0
        target = min(deficit, int(price[2])) if price[2] else deficit
        while bought < target and g.state["t"] < deadline:
            # The mod clamps each request to 999 and drops overflows on the ground.
            n = min(999, target - bought, capacity())
            if n <= 0:
                break
            cash, carried = g.state["cash"], g.count("木材")
            result = g.step("buy", item="木材", count=n)
            delta = g.count("木材") - carried
            if result.startswith("失败") and not delta and cash == g.state["cash"]:
                break
            require(
                0 < delta <= n and cash - g.state["cash"] == delta * unit_price and g.state["cash"] >= reserve,
                "木材入包数量或扣款异常",
            )
            bought += delta
            if delta < n:
                break
    finally:
        g.step("close_menu")
    return bought
