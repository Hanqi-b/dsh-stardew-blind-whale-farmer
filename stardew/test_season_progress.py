from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from xml.etree import ElementTree as ET

from season_progress import completed_season_goals


NAMESPACE = 'xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"'


def save(player="", locations="", extra=""):
    return ET.fromstring(f'<SaveGame {NAMESPACE}><player>{player}</player>'
                         f'<locations>{locations}</locations>{extra}</SaveGame>')


def location(name, contents=""):
    return f'<GameLocation><name>{name}</name>{contents}</GameLocation>'


def dictionary_item(key, value, key_type="int", value_type="ArrayOfBoolean"):
    return f'<item><key><{key_type}>{key}</{key_type}></key><value><{value_type}>{value}</{value_type}></value></item>'


def flags(*values):
    return ''.join(f'<boolean>{value}</boolean>' for value in values)


def definition(index, name="Spring Crops", room="Pantry", ingredients="24 1 0 188 1 0 190 1 0 192 1 0", needed=""):
    return dictionary_item(f'{room}/{index}', f'{name}/O 465 20/{ingredients}/0/{needed}//本地化名称', "string", "string")


def placed(x, y, value):
    return f'<item><key><Vector2><X>{x}</X><Y>{y}</Y></Vector2></key><value>{value}</value></item>'


def sprinkler(x, y, extra="", item_id="621"):
    return placed(x, y, f'<Object><itemId>{item_id}</itemId><stack>1</stack><bigCraftable>false</bigCraftable>{extra}</Object>')


def chest(x=1, y=1, extra=""):
    return placed(x, y, f'<Object xsi:type="Chest"><playerChest>true</playerChest><items />{extra}</Object>')


def elevator(floor, value="1"):
    return dictionary_item(floor, f'<elevator>{value}</elevator>', value_type="MineInfo")


class SeasonProgressTests(unittest.TestCase):
    def completed(self, root):
        with patch("saved_inventory._read_snapshot", return_value=(root, {})) as read:
            result = completed_season_goals("Willow_123")
        read.assert_called_once_with("Willow_123")
        return result

    def test_sorted_full_evidence_and_dynamic_bundle_ids(self):
        definitions, bundles = [], []
        names = (("Pantry", "Spring Crops", "spring_crops"),
                 ("Pantry", "Summer Crops", "summer_crops"),
                 ("Pantry", "Fall Crops", "fall_crops"),
                 ("Crafts Room", "Spring Foraging", "spring_foraging"),
                 ("Crafts Room", "Fall Foraging", "fall_foraging"),
                 ("Crafts Room", "Winter Foraging", "winter_foraging"))
        for index, (room, name, _) in enumerate(names, 90):
            definitions.append(definition(index, name, room))
            bundles.append(dictionary_item(index, flags(*(["true"] * 4 + ["false"] * 8))))
        farm = location("Farm", '<greenhouseUnlocked>true</greenhouseUnlocked><objects>'
                        + chest() + ''.join(sprinkler(x, 10) for x in range(8)) + '</objects>')
        center = location("CommunityCenter", '<bundles>' + ''.join(bundles) + '</bundles>')
        root = save('<maxItems>36</maxItems>', farm + center,
                    '<bundleData>' + ''.join(definitions) + '</bundleData><mine_permanentMineChanges>'
                    + ''.join(elevator(floor) for floor in (40, 80, 120)) + '</mine_permanentMineChanges>')
        expected = [row[2] for row in names] + ['farm_chest', 'backpack_24', 'greenhouse',
                    'quality_sprinklers_8', 'mine_40', 'mine_80', 'mine_120']
        self.assertEqual(self.completed(root), sorted(expected))

    def test_bundle_optional_count_uses_only_ingredient_flags(self):
        # Three donations satisfy a four-choice remixed bundle with three slots.
        for values, expected in ((["true"] * 3 + ["false"] * 9, ["spring_crops"]),
                                 (["false"] * 4 + ["true"] * 8, []),
                                 (["true"] * 2 + ["false"] * 10, [])):
            with self.subTest(values=values):
                center = location("CommunityCenter", '<bundles>' + dictionary_item(71, flags(*values)) + '</bundles>')
                self.assertEqual(self.completed(save(locations=center,
                    extra='<bundleData>' + definition(71, needed="3") + '</bundleData>')), expected)

    def test_unknown_or_malformed_bundle_evidence_is_omitted(self):
        for data, values in ((definition(0), ["true"] * 3),
                             (definition(0), ["true", "true", "true", "unknown"]),
                             (definition(0, needed="bad"), ["true"] * 12),
                             (definition(0, needed="0"), ["true"] * 12),
                             (definition(0, ingredients="24 1"), ["true"] * 12),
                             (definition(0, name="Modded Crops"), ["true"] * 12),
                             (definition(0, room="Crafts Room"), ["true"] * 12),
                             ("", ["true"] * 12)):
            with self.subTest(data=data, values=values):
                center = location("CommunityCenter", '<bundles>' + dictionary_item(0, flags(*values)) + '</bundles>')
                self.assertEqual(self.completed(save(locations=center, extra='<bundleData>' + data + '</bundleData>')), [])

    def test_duplicate_dictionary_evidence_is_omitted(self):
        entry = dictionary_item(0, flags(*(["true"] * 12)))
        for data, bundles in ((definition(0) * 2, entry), (definition(0), entry * 2),
                              (definition(0) + definition(1), entry),
                              (definition(0) + definition(0, name="Summer Crops"), entry)):
            with self.subTest(data=data, bundles=bundles):
                center = location("CommunityCenter", '<bundles>' + bundles + '</bundles>')
                self.assertEqual(self.completed(save(locations=center, extra='<bundleData>' + data + '</bundleData>')), [])
        self.assertEqual(self.completed(save(extra='<mine_permanentMineChanges>' + elevator(40) * 2 + '</mine_permanentMineChanges>')), [])

    def test_inventory_elsewhere_and_duplicate_tiles_do_not_prove_placement(self):
        stock = '<items><Item xsi:type="Object"><itemId>621</itemId><stack>8</stack></Item></items>'
        farm = location("Farm", '<objects>' + sprinkler(2, 2) * 8 + '</objects>')
        shed = location("Shed", '<objects>' + chest() + ''.join(sprinkler(x, 1) for x in range(8)) + '</objects>')
        self.assertEqual(self.completed(save(stock, farm + shed)), [])
        # Big craftable ID 621 is not the object ID of the quality sprinkler.
        objects = ''.join(sprinkler(x, 1).replace('<bigCraftable>false', '<bigCraftable>true') for x in range(8))
        self.assertEqual(self.completed(save(locations=location("Farm", '<objects>' + objects + '</objects>'))), [])

    def test_special_chest_and_false_flags_are_not_completed(self):
        farm = location("Farm", '<greenhouseUnlocked>false</greenhouseUnlocked><objects>'
                        + chest(extra='<specialChestType>JunimoChest</specialChestType>') + '</objects>')
        self.assertEqual(self.completed(save('<maxItems>12</maxItems>', farm)), [])
        self.assertEqual(self.completed(save('<maxItems>bad</maxItems>')), [])
        self.assertEqual(self.completed(save(locations=farm * 2)), [])

    def test_mine_flags_do_not_infer_from_skull_or_deepest_floor(self):
        for deepest in (40, 80, 120, 220, "bad"):
            with self.subTest(deepest=deepest):
                root = save(extra=f'<mine_lowestLevelReached>{deepest}</mine_lowestLevelReached>'
                    '<mine_permanentMineChanges>' + elevator(40, "0") + elevator(80, "bad")
                    + elevator(220) + '</mine_permanentMineChanges>')
                self.assertEqual(self.completed(root), [])
        self.assertEqual(self.completed(save(extra='<mine_permanentMineChanges>' + elevator(80) + '</mine_permanentMineChanges>')), ['mine_80'])

    def test_snapshot_is_read_once_without_writes_and_errors_propagate(self):
        with tempfile.TemporaryDirectory() as directory:
            home = Path(directory)
            path = home / '.config/StardewValley/Saves/Willow_123/Willow_123'
            path.parent.mkdir(parents=True)
            path.write_text(ET.tostring(save('<maxItems>24</maxItems>'), encoding='unicode'), encoding='utf-8')
            original_open, modes = Path.open, []

            def tracking_open(path, mode='r', *args, **kwargs):
                modes.append(mode)
                return original_open(path, mode, *args, **kwargs)

            before = path.read_bytes()
            with patch('saved_inventory.Path.home', return_value=home), patch('saved_inventory.Path.open', tracking_open):
                self.assertEqual(completed_season_goals('Willow_123'), ['backpack_24'])
                with self.assertRaises(ValueError):
                    completed_season_goals('../invalid')
                with self.assertRaises(OSError):
                    completed_season_goals('Missing_123')
            self.assertEqual(modes, ['rb', 'rb'])
            self.assertEqual(path.read_bytes(), before)
        with patch('saved_inventory._read_snapshot', side_effect=ValueError('broken XML')):
            with self.assertRaisesRegex(ValueError, 'broken XML'):
                completed_season_goals('Willow_123')


if __name__ == '__main__':
    unittest.main()
