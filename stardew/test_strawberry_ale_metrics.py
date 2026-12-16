import json
from pathlib import Path
import tempfile
import unittest

from strawberry_ale_metrics import strawberry_festival_planting, summarize, summer_first_day_planting
from strawberry_ale_route import SPRING_FESTIVAL, SPRING_REVIEW


DAY = "第1年夏28日"


def item(identifier, quantity, tag="Item", big=False, extra=""):
    return (f'<{tag} xsi:type="Object"><itemId>{identifier}</itemId>'
            f'<stack>{quantity}</stack><bigCraftable>{str(big).lower()}</bigCraftable>'
            f'{extra}</{tag}>')


def save_xml(extra="", player_items="", season="fall", time=""):
    return (f'<SaveGame xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">'
            f'<year>1</year><currentSeason>{season}</currentSeason><dayOfMonth>1</dayOfMonth>{time}'
            f'<player><money>321</money><totalMoneyEarned>9999</totalMoneyEarned>'
            f'<items>{player_items}</items></player>{extra}</SaveGame>')


def placed_object(value, x=1, y=2):
    return (f'<item><key><Vector2><X>{x}</X><Y>{y}</Y></Vector2></key>'
            f'<value>{value}</value></item>')


class StrawberryAleMetricsTests(unittest.TestCase):
    def test_strawberry_dawn_counts_unique_purchase_receipts_and_saved_plants(self):
        def crop(seed, dead=False):
            return (f"<item><value><TerrainFeature><crop><netSeedIndex>{seed}</netSeedIndex>"
                    f"<dead>{str(dead).lower()}</dead></crop></TerrainFeature></value></item>")

        farm = ("<locations><GameLocation><name>Farm</name><terrainFeatures>"
                + crop("745") + crop("(O)745") + crop("745", dead=True) + crop("472")
                + "</terrainFeatures></GameLocation></locations>")
        xml = save_xml(farm, item("745", 1), season="spring").replace("<dayOfMonth>1<", "<dayOfMonth>14<")
        effect = {"action_id": "native", "tool": "buy", "day": SPRING_FESTIVAL}
        buy = {"action_id": "transport", "tool": "buy", "outcome": "true",
               "text": "成功：买了 3 个 草莓种子，花费 300g", "action_effects": [effect]}
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            receipts = root / "receipts"
            receipts.mkdir()
            save = root / "save"
            save.write_text(xml, encoding="utf-8")
            missing = strawberry_festival_planting(save, receipts)
            self.assertEqual((missing["bought"], missing["planted"], missing["receipt_present"]), (0, 2, False))
            rows = [{"tool": "get_state", "action_effects": [effect]}, buy, {**buy, "action_id": "retry"}]
            (receipts / f"{SPRING_FESTIVAL}.jsonl").write_text(
                "\n".join(json.dumps(row, ensure_ascii=False) for row in rows), encoding="utf-8")
            report = strawberry_festival_planting(save, receipts)
            self.assertEqual((report["day"], report["bought"], report["planted"], report["unplanted"]),
                             (SPRING_REVIEW, 3, 2, 1))
            self.assertTrue(report["purchases_reconciled"])

    def test_summer_first_day_planting_reconciles_the_purchase_crops_and_leftover_seeds(self):
        crop = ("<item><value><TerrainFeature><crop><indexOfHarvest>304</indexOfHarvest>"
                "<currentPhase>{}</currentPhase><dayOfCurrentPhase>0</dayOfCurrentPhase>"
                "</crop></TerrainFeature></value></item>")
        with tempfile.TemporaryDirectory() as folder:
            save, receipt = Path(folder) / "save", Path(folder) / "day.jsonl"
            buy = {"action_id": "buy1", "tool": "buy", "outcome": "true", "text": "成功：买了 2 个 啤酒花种子，花费 120g"}
            plan = {"tool": "plan_hops_layout", "outcome": "true"}
            receipt.write_text("\n".join(json.dumps(row) for row in (buy, buy, plan)))
            for planted, remaining, watered, passed in ((1, 1, 1, False), (2, 0, 1, True), (2, 0, 2, True)):
                crops = crop.format(1) * watered + crop.format(0) * (planted - watered)
                farm = f"<locations><GameLocation><name>Farm</name><terrainFeatures>{crops}</terrainFeatures></GameLocation></locations>"
                xml = save_xml(farm, item("302", remaining) if remaining else "", season="summer")
                save.write_text(xml.replace("<dayOfMonth>1<", "<dayOfMonth>2<"))
                self.assertEqual(summer_first_day_planting(save, receipt),
                                 {"bought": 2, "planted": planted, "unplanted": remaining, "passed": passed,
                                  "watered_first_day": watered, "layout_script_used": True})

    def summarize(self, xml, rows=(), progress=None):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            path = root / "save"
            path.write_text(xml, encoding="utf-8")
            receipts = root / "receipts"
            receipts.mkdir()
            (receipts / f"{DAY}.jsonl").write_text(
                "\n".join(json.dumps(row, ensure_ascii=False) for row in rows), encoding="utf-8")
            before = path.read_bytes()
            result = summarize(path, receipts, {"start_day": DAY, "starting_cash": 500, **(progress or {})})
            self.assertEqual(path.read_bytes(), before)
            json.dumps(result, ensure_ascii=False)  # Public result must be serializable.
            return result

    def test_money_and_inventory_across_nested_global_and_other_player_pools(self):
        chest = item("130", 1, "Object", True,
                     "<items>" + item("304", 10) + "</items>"
                     "<separateWalletItems><item><value><ArrayOfItem>" + item("304", 4)
                     + "</ArrayOfItem></value></item></separateWalletItems>")
        building = ("<buildings><Building><indoors><GameLocation><name>Shed</name><objects>"
                    + placed_object(chest) + "</objects></GameLocation></indoors></Building></buildings>")
        extra = ("<locations><GameLocation><name>Farm</name>" + building
                 + "</GameLocation><GameLocation><name>FarmHouse</name><fridge><items>"
                 + item("304", 3) + "</items></fridge></GameLocation></locations>"
                 "<farmhands><Farmer><items>" + item("304", 5) + "</items></Farmer></farmhands>"
                 "<globalInventories><item><key><string>Junimo</string></key><value><Items>"
                 + item("304", 7) + "</Items></value></item></globalInventories>"
                 "<shippingBin>" + item("304", 2) + "</shippingBin>"
                 "<lastItemShipped>" + item("304", 90) + "</lastItemShipped>")
        result = self.summarize(save_xml(extra, item("304", 8) + item("303", 6)))
        self.assertEqual(result["cash"], 321)
        self.assertEqual(result["total_money_earned"], 9999)
        self.assertEqual(result["starting_cash"], 500)
        self.assertTrue(result["at_cutoff"])
        self.assertEqual(result["unprocessed_hops"], 39)
        self.assertEqual(result["pale_ale_in_inventory"], 6)
        self.assertEqual(len(result["unprocessed_hops_locations"]), 7)

    def test_placed_kegs_and_batches_exclude_stone_and_history_inputs(self):
        active = item("12", 1, "Object", True,
                      "<heldObject><itemId>303</itemId><stack>1</stack></heldObject>"
                      "<minutesUntilReady>100</minutesUntilReady><lastInputItem>"
                      "<itemId>304</itemId><stack>99</stack></lastInputItem>")
        ready = item("12", 1, "Object", True,
                     "<heldObject>" + item("303", 1, "Object") + "</heldObject>"
                     "<minutesUntilReady>0</minutesUntilReady><readyForHarvest>true</readyForHarvest>")
        extra = ("<locations><GameLocation><name>Farm</name><objects>"
                 + placed_object(active) + placed_object(ready, 2, 2)
                 + placed_object(item("12", 1, "Object"), 3, 2)
                 + "</objects></GameLocation></locations>")
        result = self.summarize(save_xml(extra, item("12", 2, big=True)))
        self.assertEqual(result["kegs"], {"placed": 2, "in_inventory": 2, "total_owned": 4,
                                          "hop_batches_in_progress": 1, "pale_ale_ready_machines": 1})
        self.assertEqual(result["unprocessed_hops"], 0)
        self.assertEqual(result["pale_ale_in_inventory"], 0)

    def test_production_deduplicates_effect_and_transport_ids_and_gain_appendix(self):
        effect = {"action_id": "game-1", "tool": "collect_machines", "day": DAY}
        text = "成功：收了 6 台机器：淡啤酒x3、淡啤酒（银星）x2、铜锭x1\n这次拿到了：淡啤酒x5"
        rows = [
            {"tool": "get_state", "action_effects": [effect]},
            {"action_id": "receipt-1", "tool": "collect_machines", "text": text, "action_effects": [effect]},
            {"action_id": "receipt-1", "tool": "collect_machines", "text": text},
            {"action_id": "receipt-copy", "tool": "collect_machines", "text": text, "action_effects": [effect]},
            {"action_id": "receipt-copy", "tool": "collect_machines", "text": text},
            {"action_id": "sell-1", "tool": "sell", "text": "成功：卖出 5 个 淡啤酒，得到 1500g，现在有 1500g"},
            {"action_id": "ship-1", "tool": "ship_items", "text": "成功：已把 8 个 淡啤酒 放进出货箱（预计今晚结算约 2400g）"},
            {"action_id": "interact-1", "tool": "interact", "text": "成功：与 (1,2) 交互成功\n这次拿到了：淡啤酒x1"},
            {"action_id": "load-1", "tool": "interact", "text": "成功：把 啤酒花 放进了 (1,2) 的小桶，正在做淡啤酒"},
            {"action_id": "future", "tool": "collect_machines", "day": "第1年秋1日", "text": text},
        ]
        result = self.summarize(save_xml(), rows)
        self.assertEqual(result["pale_ale_total"], 5)
        self.assertEqual(len(result["production_events"]), 1)
        self.assertEqual(result["pale_ale_daily"][0]["collected"], 5)
        self.assertEqual(result["pale_ale_totals"]["sold"], 5)
        self.assertEqual(result["pale_ale_totals"]["shipped"], 8)
        self.assertEqual(result["pale_ale_totals"]["direct_sales_credited_gold"], 0)
        self.assertEqual(result["coverage"]["ambiguous_interact_gains_omitted"], 1)
        self.assertFalse(result["coverage"]["production_complete"])

    def test_exact_sale_credit_requires_matching_cash_delta(self):
        rows = [
            {"action_id": "transport", "tool": "sell", "text": "成功：卖出 2 个 Pale Ale，得到 600g，现在有 700g",
             "action_effects": [{"action_id": "game", "tool": "sell", "cash_before": 100, "cash_after": 700}]},
            {"action_id": "transport2", "tool": "sell", "text": "成功：卖出 1 个 淡啤酒，得到 300g，现在有 1000g",
             "action_effects": [{"action_id": "game2", "tool": "sell", "cash_before": 100, "cash_after": 1000}]},
            {"action_id": "fail", "tool": "collect_machines", "text": "失败：没有做好的机器，淡啤酒x8"},
        ]
        result = self.summarize(save_xml(), rows)
        self.assertEqual(result["pale_ale_totals"]["direct_sales_gold"], 900)
        self.assertEqual(result["pale_ale_totals"]["direct_sales_credited_gold"], 600)
        self.assertEqual(result["pale_ale_total"], 0)

    def test_late_collection_uses_the_game_effect_identity(self):
        effect = {"action_id": "collection", "tool": "collect_machines"}
        records = [
            {"action_id": "status", "tool": "get_state", "action_effects": [effect],
             "text": "【上一个动作的结果】collect_machines（09:13:04 做完）：成功：收了 4 台机器：淡啤酒x4\n\n时间：第1年春1日 12:00"},
            {"action_id": "direct", "tool": "collect_machines", "action_effects": [effect],
             "text": "成功：收了 4 台机器：淡啤酒x4"},
        ]
        self.assertEqual(self.summarize(save_xml(), records[:1])["pale_ale_total"], 4)
        result = self.summarize(save_xml(), records)
        self.assertEqual(result["pale_ale_total"], 4)
        self.assertEqual(len(result["production_events"]), 1)

    def test_missing_evidence_and_non_cutoff_never_invent_totals(self):
        rows = [
            {"tool": "collect_machines", "text": "成功：收了 3 台机器：淡啤酒x3"},
            {"tool": "get_state", "action_effects": [{"action_id": "no-text", "tool": "collect_machines"}]},
        ]
        result = self.summarize(save_xml(season="winter"), rows,
                                {"start_day": "第1年夏27日"})
        self.assertFalse(result["at_cutoff"])
        self.assertEqual(result["pale_ale_total"], 0)
        self.assertEqual(result["coverage"]["anonymous_actions_omitted"], 1)
        self.assertEqual(result["coverage"]["collection_actions_without_text"], 1)
        self.assertEqual(result["coverage"]["missing_receipt_days"], ["第1年夏27日"])
        self.assertFalse(self.summarize(save_xml(time="<timeOfDay>610</timeOfDay>"))["at_cutoff"])


if __name__ == "__main__":
    unittest.main()
