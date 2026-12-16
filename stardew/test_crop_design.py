import unittest

from hops_layout import (
    neighbors,
    plan_crop,
    plan_hops,
    routes,
    uncovered,
    work_hops_batch,
)


class CropTest(unittest.TestCase):
    def farm(self):
        return {
            "location": "Farm",
            "entry": [0, 0],
            "player": [0, 0],
            "walkable": ["1" * 38] * 24,
            "soil": ["s" * 38] * 24,
            "water_access": [[37, 23]],
            "oak": [],
            "equipment": {"hoe": 0, "farming_level": 3, "stamina": 270, "seeds": 24},
        }

    def test_real_range_and_corners(self):
        points = {(x, y) for x in range(-9, 10) for y in range(-9, 10)}
        missed = uncovered(points, [(0, 0)])
        self.assertEqual(len(points - missed), 249)
        self.assertTrue({(9, 0), (7, 6)} <= missed)
        self.assertTrue({(8, 4), (6, 6)}.isdisjoint(missed))

    def test_protected_and_accessible(self):
        for seed, n in (("草莓种子", 200), ("啤酒花种子", 400)):
            f = self.farm()
            f["scarecrows"] = [[5, 5]]
            p = plan_crop(f, seed, n)
            plants = set(p["protected_tiles"])
            devices = set(p["scarecrows_to_place"]) | {(5, 5)}
            paths = set(p["aisles"])
            self.assertEqual(len(plants), n)
            self.assertFalse(uncovered(plants, devices))
            self.assertFalse(plants & devices or paths & (plants | devices))
            reached, _ = routes(paths, (0, 0))
            self.assertIn((37, 23), reached)
            self.assertTrue(all(any(q in reached for q in neighbors(b)) for b in plants))
            self.assertTrue(p["prepare_field"]["scarecrow"])
            self.assertNotIn("C", p["prepare_field"]["layout"])
            self.assertEqual(len(devices) - 1, p["design"].count("C"))

    def test_no_seed_execution_on_missing_scarecrow(self):
        calls = []

        def act(call):
            calls.append(call)
            return {"text": "失败：现场稻草人已移动，有种植格失去保护", "outcome": "false"}

        with self.assertRaisesRegex(ValueError, "未放齐"):
            work_hops_batch({"count": 24}, self.farm, plan_hops, act)
        self.assertFalse(any(c["arguments"].get("mode") == "execute" for c in calls))
