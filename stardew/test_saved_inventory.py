import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from saved_inventory import INVENTORY_TOOLS, INVENTORY_TOOL_NAMES, query_inventory


NIL = '<Item xsi:nil="true" />'


def item(name, item_id, quantity=1, kind="Object", extra="", quality=0, tag="Item"):
    return (f'<{tag} xsi:type="{kind}"><name>{name}</name><itemId>{item_id}</itemId>'
            f'<stack>{quantity}</stack><quality>{quality}</quality>{extra}</{tag}>')


def chest(x, y, items="", extra="", player="true"):
    return (f'<item><key><Vector2><X>{x}</X><Y>{y}</Y></Vector2></key><value><Object xsi:type="Chest">'
            f'<name>Chest</name><playerChest>{player}</playerChest><items>{items}</items>'
            f'<specialChestType>None</specialChestType>{extra}</Object></value></item>')


def location(name, objects="", extra=""):
    return f'<GameLocation><name>{name}</name><objects>{objects}</objects>{extra}</GameLocation>'


def save(backpack="", locations="", extra=""):
    return ('<SaveGame xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">'
            '<year>1</year><currentSeason>spring</currentSeason><dayOfMonth>13</dayOfMonth>'
            f'<player><items>{backpack}</items></player><locations>{locations}</locations>{extra}</SaveGame>')


class SavedInventoryTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.home = Path(self.directory.name)
        self.slot = "Willow_123"
        self.path = self.home / ".config/StardewValley/Saves" / self.slot / self.slot
        self.path.parent.mkdir(parents=True)
        self.home_patch = patch("saved_inventory.Path.home", return_value=self.home)
        self.home_patch.start()
        self.addCleanup(self.home_patch.stop)
        self.addCleanup(self.directory.cleanup)

    def write_save(self, xml):
        self.path.write_text(xml, encoding="utf-8")
        os.utime(self.path, (1700000000, 1700000000))

    def query(self, name="find_items", **arguments):
        return query_inventory(self.slot, name, arguments)

    def test_real_save_shape_backpack_and_untyped_rod_attachments(self):
        bait = item("Bait", "685", 30)
        attachment = '<Object><name>Bait</name><itemId>685</itemId><stack>50</stack><quality>0</quality></Object>'
        rod = item("Fiberglass Rod", "FiberglassRod", kind="FishingRod",
                   extra=f'<attachments>{attachment}<Object xsi:nil="true" /></attachments>')
        self.write_save(save(NIL + bait + rod, location("Farm", chest(70, 14))))
        result = self.query(item="鱼饵")
        self.assertEqual((result["year"], result["season"], result["day"]), (1, "spring", 13))
        self.assertEqual(result["source"], "saved_file")
        self.assertEqual(result["saved_at_utc"], "2023-11-14T22:13:20+00:00")
        self.assertEqual((result["total"], result["total_quantity"]), (2, 80))
        self.assertEqual(result["items"][0]["slot"], 1)
        attached = result["items"][1]
        self.assertEqual((attached["slot"], attached["attachment_slot"]), (2, 0))
        self.assertEqual(attached["source"], "backpack_attachment")
        self.assertEqual(attached["qualified_item_id"], "(O)685")
        self.assertEqual(attached["parent_item"]["qualified_item_id"], "(T)FiberglassRod")
        self.assertEqual(self.query(item="玻璃纤维棒")["total"], 1)
        self.assertEqual(self.query(item="685", scope="backpack")["total_quantity"], 80)
        self.assertEqual(self.query(item="Bait", scope="storage")["total"], 0)
        json.dumps(result)

    def test_chests_fridges_and_nested_instanced_interiors(self):
        coal = item("Coal", "382", 27)
        wood = item("Wood", "388", 12)
        nested = (f'<buildings><Building><tileX>2</tileX><tileY>3</tileY><indoors><name>Shed</name>'
                  f'<objects>{chest(1, 2, wood)}</objects><buildings><Building><indoors><name>Cellar</name>'
                  f'<objects>{chest(3, 4, coal)}</objects></indoors></Building></buildings></indoors></Building>'
                  f'<Building><indoors><GameLocation><name>Shed</name><objects>{chest(1, 2, wood)}</objects>'
                  '</GameLocation></indoors></Building></buildings>')
        fridge = (f'<fridgePosition><X>24</X><Y>12</Y></fridgePosition><fridge><name>Chest</name>'
                  f'<items>{item("Egg", "176", 2)}</items><fridge>true</fridge></fridge>')
        shadow = '<fridge><name>Chest</name><playerChest>true</playerChest><fridge>false</fridge><items /></fridge>'
        self.write_save(save(locations=location("Farm", chest(70, 14, coal) + chest(70, 15), nested)
                             + location("FarmHouse", extra=shadow) + location("IslandFarmHouse", extra=shadow)
                             + location("Cabin", extra=fridge)))
        result = self.query("list_storage")
        self.assertEqual(result["total"], 6)
        self.assertEqual(result["total_quantity"], 80)
        keys = [row["container"] for row in result["containers"]]
        self.assertEqual(len(keys), len(set(keys)))
        self.assertIn("Farm/chest@(70,14)", keys)
        self.assertIn("Farm/building[0]@(2,3)/Shed/chest@(1,2)", keys)
        self.assertTrue(any("/Cellar/chest@(3,4)" in key for key in keys))
        self.assertFalse(any(row["location"] in ("FarmHouse", "IslandFarmHouse") for row in result["containers"]))
        self.assertEqual(self.query("list_storage", location="Shed")["total"], 2)
        selected = self.query("list_storage", container="Farm/chest@(70,14)")
        self.assertEqual(selected["items"][0]["quantity"], 27)
        self.assertEqual(selected["coordinates"], {"x": 70, "y": 14})
        self.assertEqual(self.query(item="煤炭", scope="storage")["total_quantity"], 54)
        with self.assertRaisesRegex(ValueError, "完整 container"):
            self.query("list_storage", container="Chest")
        with self.assertRaises(ValueError):
            self.query("list_storage", location="Cabin", container="Farm/chest@(70,14)")

    def test_shared_special_and_separate_wallet_chests_are_not_counted(self):
        coal = item("Coal", "382", 20)
        special = chest(1, 1, coal).replace("<specialChestType>None", "<specialChestType>JunimoChest")
        global_chest = chest(2, 2, coal, '<globalInventoryId><string>JunimoChests</string></globalInventoryId>')
        separate = chest(3, 3, coal, '<separateWalletItems><SerializableDictionaryOfInt64Inventory><item /></SerializableDictionaryOfInt64Inventory></separateWalletItems>')
        ordinary = chest(4, 4, coal, '<globalInventoryId><string xsi:nil="true" /></globalInventoryId>'
                         '<separateWalletItems><SerializableDictionaryOfInt64Inventory /></separateWalletItems>')
        self.write_save(save(locations=location("Farm", special + global_chest + separate + ordinary + chest(5, 5, coal, player="false"))))
        result = self.query(item="煤")
        self.assertEqual(result["total_quantity"], 20)
        self.assertEqual(result["coverage"]["unsupported_containers"], 3)
        self.assertEqual(self.query("list_storage")["total"], 1)

    def test_pagination_totals_do_not_change_with_page(self):
        coal = item("Coal", "382", 2)
        self.write_save(save(coal + NIL + coal + coal, location("Farm", chest(1, 1, coal + NIL + coal) + chest(2, 2, coal))))
        first = self.query(item="(O)382", limit=2)
        second = self.query(item="(O)382", offset=2, limit=2)
        last = self.query(item="(O)382", offset=4, limit=2)
        self.assertEqual([row["total"] for row in (first, second, last)], [6, 6, 6])
        self.assertEqual([row["total_quantity"] for row in (first, second, last)], [12, 12, 12])
        self.assertEqual((first["next_offset"], second["next_offset"], last["next_offset"]), (2, 4, None))
        self.assertEqual(self.query(item="Coal", offset=999)["items"], [])
        containers = self.query("list_storage", limit=1)
        self.assertEqual((containers["total"], containers["total_quantity"], containers["next_offset"]), (2, 6, 1))
        contents = self.query("list_storage", container="Farm/chest@(1,1)", offset=1, limit=1)
        self.assertEqual((contents["total"], contents["total_quantity"], contents["items"][0]["slot"]), (2, 4, 2))
        self.assertIsNone(contents["next_offset"])

    def test_exact_names_ids_quality_and_unknown_fields(self):
        mystery = '<Item xsi:type="ModdedItem"><name>Oddity</name><itemId>388</itemId><stack>bad</stack><quality>bad</quality></Item>'
        self.write_save(save(item("Wood", "388", 7, quality=2) + mystery + item("Wood", "388", 0)))
        wood = self.query(item="木材")
        self.assertEqual((wood["total"], wood["items"][0]["quality"]), (1, 2))
        self.assertEqual(self.query(item="  wood  ")["total"], 1)
        self.assertEqual(self.query(item="木头")["total"], 0)
        mystery_result = self.query(item="Oddity")
        self.assertIsNone(mystery_result["items"][0]["qualified_item_id"])
        self.assertIsNone(mystery_result["items"][0]["quality"])
        self.assertFalse(mystery_result["quantity_complete"])
        self.assertEqual(mystery_result["total_quantity"], 0)
        self.assertEqual(self.query(item="388")["total"], 2)

    def test_backpack_listing_and_normal_big_chest(self):
        attachment = item("Bait", "685", 50, tag="Object")
        rod = item("Fiberglass Rod", "FiberglassRod", kind="FishingRod", extra=f"<attachments>{attachment}</attachments>")
        large = chest(1, 1, item("Wood", "388", 100)).replace("<specialChestType>None", "<specialChestType>BigChest")
        self.write_save(save(NIL + rod, location("Farm", large)))
        result = self.query("list_storage", container=" backpack ", limit=1)
        self.assertEqual((result["total"], result["total_quantity"], result["next_offset"]), (2, 51, 1))
        self.assertEqual(result["source"], "saved_file")
        self.assertEqual(result["items"][0]["slot"], 1)
        last = self.query("list_storage", container="backpack", offset=1)
        self.assertEqual(last["items"][0]["attachment_slot"], 0)
        self.assertEqual(self.query("list_storage")["total"], 1)
        self.assertEqual(self.query(item="Wood")["total_quantity"], 100)
        self.assertEqual(self.query(item="  fiberglass rod  ")["total"], 1)
        with self.assertRaises(ValueError):
            self.query("list_storage", container="backpack", location="Farm")

    def test_validation_and_read_errors(self):
        self.write_save(save())
        for args in ({}, {"item": ""}, {"item": "Coal", "scope": "Farm"}, {"item": "Coal", "limit": True},
                     {"item": "Coal", "offset": -1}, {"item": "Coal", "limit": 51}, {"item": "Coal", "other": 1}):
            with self.subTest(args=args), self.assertRaises(ValueError):
                query_inventory(self.slot, "find_items", args)
        for slot in ("../bad", "", None, "Willow/123"):
            with self.subTest(slot=slot), self.assertRaises(ValueError):
                query_inventory(slot, "find_items", {"item": "Coal"})
        for name, args in (([], {}), ("bad_tool", {}), ("find_items", None), ("list_storage", {"container": 2}),
                           ("list_storage", {"location": " "}), ("list_storage", {"item": "Coal"})):
            with self.subTest(name=name, args=args), self.assertRaises(ValueError):
                query_inventory(self.slot, name, args)
        self.path.unlink()
        with self.assertRaises(OSError):
            self.query(item="Coal")
        for xml in ("<SaveGame>", "<Other />"):
            self.write_save(xml)
            with self.assertRaises(ValueError):
                self.query(item="Coal")

    def test_one_binary_read_no_writes_and_change_detection(self):
        self.write_save(save(item("Coal", "382", 4)))
        original = Path.open
        reads = []

        def tracking_open(path, mode="r", *args, **kwargs):
            reads.append(mode)
            return original(path, mode, *args, **kwargs)

        with patch("saved_inventory.Path.open", tracking_open):
            self.query(item="Coal")
        self.assertEqual(reads, ["rb"])
        stat = self.path.stat()
        changed = type("ChangedStat", (), {"st_size": stat.st_size + 1, "st_mtime_ns": stat.st_mtime_ns,
                                           "st_ctime_ns": stat.st_ctime_ns})()
        with patch("saved_inventory.os.fstat", side_effect=[stat, changed]):
            with self.assertRaisesRegex(ValueError, "读取期间发生变化"):
                self.query(item="Coal")

    def test_tool_schemas_are_strict(self):
        self.assertEqual(INVENTORY_TOOL_NAMES, {"find_items", "list_storage"})
        for tool in INVENTORY_TOOLS:
            schema = tool["inputSchema"]
            self.assertFalse(schema["additionalProperties"])
            self.assertEqual(schema["properties"]["limit"]["maximum"], 50)
        self.assertEqual(INVENTORY_TOOLS[0]["inputSchema"]["required"], ["item"])


if __name__ == "__main__":
    unittest.main()
