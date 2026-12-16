import unittest

from hops_layout import neighbors, protected_hops, routes, uncovered


class ProtectedHopsTest(unittest.TestCase):
    def farm(self):
        return {
            "location": "Farm",
            "entry": [0, 0],
            "player": [37, 0],
            "walkable": ["1" * 38] * 24,
            "soil": ["s" * 38] * 24,
            "water_access": [[37, 23]],
            "scarecrows": [[x, y] for x in (6, 19, 31) for y in (6, 18)],
            "machines": [[2, 2], [2, 3]],
            "reserved": [[x, 9] for x in range(12)],
            "oak": [{"x": 24, "y": 6, "tapped": True}],
            "equipment": {"hoe": 0, "farming_level": 8, "stamina": 270},
        }

    def test_full_field_preserves_connected_component_and_operating_stands(self):
        farm = self.farm()
        plan = protected_hops(farm)
        plants = set(plan["protected_tiles"])
        aisles = set(plan["aisles"])
        crows = set(map(tuple, farm["scarecrows"]))
        assets = crows | set(map(tuple, farm["machines"])) | {(24, 6)}
        self.assertEqual(len(plants), 400)
        self.assertFalse(uncovered(plants, crows))
        self.assertFalse(plan["scarecrows_to_place"])
        self.assertTrue(plants.isdisjoint(map(tuple, farm["reserved"])))
        field = plan["prepare_field"]
        self.assertEqual(field["layout"].count("+"), 400)
        self.assertTrue(field["scarecrow"])
        self.assertFalse((plants | aisles) & assets)
        self.assertFalse(plants & aisles)
        self.assertEqual(set(routes(aisles, (0, 0))[0]), aisles)
        self.assertTrue({(37, 0), (37, 23)} <= aisles)
        self.assertTrue(all(aisles.intersection(neighbors(t)) for t in plants | assets))
        walk = {(x, y) for x in range(38) for y in range(24)} - assets - plants
        self.assertEqual(set(routes(walk, (0, 0))[0]), walk)

    def test_no_patch_with_proposed_scarecrows_or_subtarget_result(self):
        farm = self.farm()
        farm["scarecrows"] = [[6, 6]]
        with self.assertRaisesRegex(ValueError, "禁止播种"):
            protected_hops(farm)

    def test_only_candidate_would_sever_path_despite_adjacent_stand(self):
        farm = self.farm()
        farm.update(
            soil=["...s...", "......."],
            walkable=["1111111", "0000000"],
            player=None,
            water_access=[[1, 0]],
            oak=[],
            machines=[],
            scarecrows=[[3, 1]],
        )
        with self.assertRaisesRegex(ValueError, "禁止播种"):
            protected_hops(farm, 1)
