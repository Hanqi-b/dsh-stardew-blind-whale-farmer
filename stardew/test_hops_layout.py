import unittest

from hops_layout import BATCH_SIZE, neighbors, plan_hops, routes, work_hops_batch


class HopsLayoutTests(unittest.TestCase):
    def farm(self):
        walk = ["111111111111"] * 9
        soil = ["ssssssssssss"] * 9
        return {
            "location": "Farm", "entry": [0, 0], "player": None, "walkable": walk, "soil": soil,
            "reserved": [[1, 0], [2, 0], [3, 0]], "planned_blocked": [[2, 4]], "hops": [[3, 1]],
            "dry": [[3, 1]], "water_access": [[10, 8]],
            "oak": [{"x": 5, "y": 2, "stage": 5, "tapped": True},
                    {"x": 5, "y": 3, "stage": 1, "tapped": False}],
            "equipment": {"hoe": 0, "watering_can": 0, "farming_level": 8,
                          "scythe": True, "stamina": 20, "raining": False},
        }

    def test_output_reaches_every_trellis_and_refill_without_using_oaks(self):
        farm = self.farm()
        plan = plan_hops(farm, 32)
        self.assertEqual(plan["new_tiles"], 32)
        self.assertEqual(plan["existing_hops"], 1)
        self.assertEqual(plan["refill_stand"], (10, 8))
        self.assertEqual(plan["extra_energy_needed_estimate"], 29.6)
        self.assertEqual(plan, plan_hops(farm, 32))

        blueprint = plan["prepare_field"]
        positions = {(blueprint["x1"] + x, blueprint["y1"] + y): symbol
                     for y, row in enumerate(blueprint["layout"].splitlines())
                     for x, symbol in enumerate(row)}
        aisles = {tile for tile, char in positions.items() if char in "E="}
        reached, _ = routes(aisles, (0, 0))
        plants = {tile for tile, char in positions.items() if char == "+"}
        self.assertEqual(set(reached), aisles)
        self.assertEqual(len(plants), 32)
        self.assertTrue(all(any(p in reached for p in neighbors(tile)) for tile in plants))
        self.assertTrue({(5, 2), (5, 3), (2, 4), (3, 0)}.isdisjoint(plants | (aisles - {(3, 0)})))
        self.assertTrue(any(p in reached for p in neighbors((3, 1))))
        self.assertTrue(any(p in reached for p in neighbors((5, 2))))

    def test_no_hoe_or_refill_limits_sites_to_reusable_irrigated_soil(self):
        farm = self.farm()
        farm["soil"] = ["bsb....sssss"] * 9
        farm["water_access"] = []
        farm["irrigated"] = [[0, 2], [1, 2], [2, 2]]
        farm["equipment"]["hoe"] = None
        plan = plan_hops(farm, 40)
        self.assertEqual(plan["new_tiles"], 1)
        self.assertEqual(plan["tiles_to_till"], 0)
        self.assertEqual(plan["new_manual_daily_in_dry_weather"], 0)
        self.assertEqual(plan["new_watering_today_estimate"], 1)


    def test_batch_prefers_old_field_and_only_emits_one_block(self):
        farm = self.farm()
        farm["soil"] = ["bbbddddddbbb"] * 9
        plan = plan_hops(farm, 40, batch=True)
        self.assertEqual(plan["new_tiles"], 40)
        self.assertEqual(plan["prepare_field"]["layout"].count("+"), BATCH_SIZE)
        self.assertEqual(plan["tiles_to_till"], 0)
        self.assertEqual(plan["dead_crops_to_clear"], BATCH_SIZE)

    def test_prepared_block_resumes_then_waters_before_reporting(self):
        farm = self.farm()
        farm["player"] = [0, 0]
        farm["equipment"]["seeds"] = 0
        calls = []

        def execute(call):
            calls.append(call)
            if call["arguments"].get("mode") == "execute":
                return {"outcome": "false", "text": "背包缺少可用的播种（prepare_field mode=resume plan_id=7）"}
            if call["arguments"].get("mode") == "resume":
                farm["hops"] = [[3, 1], [1, 1]]
                farm["dry"] = [[1, 1]]
                farm["equipment"]["seeds"] = 0
            if call["tool"] == "water_crops":
                farm["dry"] = []
            return {"outcome": "true", "text": "成功"}

        def read_farm():
            return dict(farm)

        prepared = work_hops_batch({"phase": "prepare", "count": 1}, read_farm, plan_hops, execute)
        self.assertEqual(prepared["plan_id"], 7)
        self.assertEqual([c["arguments"]["mode"] for c in calls], ["preview", "execute"])
        farm["equipment"]["seeds"] = 1
        farm["dry"] = []
        result = work_hops_batch({"plan_id": 7}, read_farm, plan_hops, execute)
        self.assertEqual([c["tool"] for c in calls[2:]], ["prepare_field", "water_crops"])
        self.assertEqual((result["planted_this_batch"], result["dry_hops"]), (1, 0))


if __name__ == "__main__":
    unittest.main()
