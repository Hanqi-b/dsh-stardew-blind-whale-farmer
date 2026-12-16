using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;

namespace BlindWhaleFarmer
{
    internal sealed partial class GameActions
    {
        /// <summary>只读取农场和背包；室内也能查，不调用会关菜单的 Blocked。</summary>
        public IEnumerable<object> FarmLayoutSnapshot()
        {
            if (!Context.IsWorldReady || Player == null || Game1.getFarm() is not Farm farm
                || farm.Map?.Layers == null || farm.Map.Layers.Count == 0)
            {
                yield return ActionResult.Fail("农场还未载入");
                yield break;
            }

            int width = Pathfinder.MapWidth(farm), height = Pathfinder.MapHeight(farm);
            var warps = farm.warps.Select(w => new Point(w.X, w.Y)).ToHashSet();
            var walk = new HashSet<Point>();
            var walkable = new string[height];
            var soil = new string[height];
            for (int y = 0; y < height; y++)
            {
                var walkRow = new char[width];
                var soilRow = new char[width];
                for (int x = 0; x < width; x++)
                {
                    var p = new Point(x, y);
                    bool passable = !warps.Contains(p) && !Pathfinder.IsTouchWarp(farm, x, y)
                        && Pathfinder.IsPassable(farm, x, y);
                    walkRow[x] = passable ? '1' : '0';
                    if (passable)
                        walk.Add(p);

                    farm.terrainFeatures.TryGetValue(p.ToVector2(), out var feature);
                    // 所有橡树都留住，包括尚未登记、没挂采集器的幼苗和树桩。
                    bool oak = feature is Tree t && t.treeType.Value is "1" or "4";
                    soilRow[x] = oak || !farm.CanPlantSeedsHere("302", x, y, false, out _)
                        ? '.' : FieldSurface(farm, p) switch
                        {
                            "soil" => 's',
                            "bare" => 'b',
                            "dead" => 'd',
                            _ => '.'
                        };
                }
                walkable[y] = new string(walkRow);
                soil[y] = new string(soilRow);
            }

            var reserved = FieldWalkways(farm).ToHashSet();
            var plannedBlocked = new HashSet<Point>();
            if (FieldTodos != null)
                foreach (var plan in FieldTodos.Plans.Where(p => p.Location == farm.NameOrUniqueName))
                {
                    reserved.UnionWith(plan.Plants.Concat(plan.Paths).Concat(plan.Sprinklers).Concat(plan.Crows));
                    plannedBlocked.UnionWith(plan.Plants.Concat(plan.Sprinklers).Concat(plan.Crows));
                }

            static int[][] Coordinates(IEnumerable<Point> tiles) => tiles.Distinct()
                .OrderBy(p => p.Y).ThenBy(p => p.X).Select(p => new[] { p.X, p.Y }).ToArray();

            var crops = farm.terrainFeatures.Pairs.Where(p => p.Value is HoeDirt).ToList();
            var can = Player.Items.OfType<WateringCan>().OrderByDescending(t => t.UpgradeLevel)
                .ThenByDescending(t => t.WaterLeft).FirstOrDefault();
            int? Upgrade<T>() where T : Tool => Player.Items.OfType<T>()
                .Select(t => (int?)t.UpgradeLevel).Max();
            var entry = farm.GetMainFarmHouseEntry();
            if (!walk.Contains(entry))
            {
                if (walk.Count == 0)
                {
                    yield return ActionResult.Fail("农舍外没有可站立的农场格子");
                    yield break;
                }
                entry = walk.OrderBy(p => Distance2(p, entry)).ThenBy(p => p.Y).ThenBy(p => p.X).First();
            }
            var snapshot = new
            {
                location = "Farm",
                entry = new[] { entry.X, entry.Y },
                player = Loc == farm ? new[] { Player.TilePoint.X, Player.TilePoint.Y } : null,
                walkable,
                soil,
                reserved = Coordinates(reserved),
                planned_blocked = Coordinates(plannedBlocked),
                hops = Coordinates(crops.Where(p => MatchingCrop(((HoeDirt)p.Value).crop, "302"))
                    .Select(p => p.Key.ToPoint())),
                dry = Coordinates(crops.Where(p => Observer.NeedsWater((HoeDirt)p.Value))
                    .Select(p => p.Key.ToPoint())),
                wet = Coordinates(crops.Where(p => ((HoeDirt)p.Value).state.Value == 1)
                    .Select(p => p.Key.ToPoint())),
                water_access = Coordinates(walk.Where(p => Neighbors(p).Any(n => farm.isTileOnMap(n.X, n.Y)
                    && farm.CanRefillWateringCanOnTile(n.X, n.Y)))),
                irrigated = Coordinates(SprinklerCovered(farm).Select(p => p.ToPoint())),
                oak = farm.terrainFeatures.Pairs.Where(p => p.Value is Tree t && t.treeType.Value is "1" or "4")
                    .OrderBy(p => p.Key.Y).ThenBy(p => p.Key.X).Select(p =>
                    {
                        var tree = (Tree)p.Value;
                        bool tapped = tree.tapped.Value || farm.objects.TryGetValue(p.Key, out var obj) && obj.IsTapper();
                        return new
                        {
                            x = (int)p.Key.X,
                            y = (int)p.Key.Y,
                            stage = tree.growthStage.Value,
                            tapped,
                            stump = tree.stump.Value,
                            @protected = tapped || RegisteredProtectionReason(farm, p.Key.ToPoint()) != null
                        };
                    }).ToArray(),
                equipment = new
                {
                    hoe = Upgrade<Hoe>(),
                    watering_can = can == null ? (int?)null : can.UpgradeLevel,
                    axe = Upgrade<Axe>(),
                    pickaxe = Upgrade<Pickaxe>(),
                    water_left = can?.WaterLeft,
                    water_capacity = can == null ? (int?)null : can.waterCanMax,
                    water_bottomless = can?.IsBottomless ?? false,
                    scythe = Player.Items.OfType<MeleeWeapon>().Any(w => w.isScythe()),
                    farming_level = Player.FarmingLevel,
                    stamina = Player.Stamina,
                    max_stamina = Player.MaxStamina,
                    seeds = Player.Items.Where(i => i?.QualifiedItemId == "(O)302").Sum(i => i.Stack),
                    raining = farm.IsRainingHere()
                }
            };
            yield return ActionResult.Success(JsonSerializer.Serialize(snapshot));
        }
    }
}
