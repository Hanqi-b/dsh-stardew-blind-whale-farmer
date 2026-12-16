using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.TerrainFeatures;
using SObject = StardewValley.Object;

namespace BlindWhaleFarmer
{
    internal sealed partial class GameActions
    {
        private IEnumerable<Point> FieldWalkways(GameLocation loc) =>
            FieldTodos?.PermanentWalkways.GetValueOrDefault(loc.NameOrUniqueName) ?? Enumerable.Empty<Point>();

        internal static FieldPlan ParseExplicitField(Point origin, string layout, int mapWidth, int mapHeight, out string error)
        {
            var rows = layout.Split('\n');
            int width = rows[0].Length;
            error = "layout 必须是地图内的等宽网格，使用 E 入口、= 走道、+ 种植、S 喷头、C 稻草人、. 保持原状。";
            if (width == 0 || origin.X < 0 || origin.Y < 0 || width > mapWidth - origin.X
                || rows.Length > mapHeight - origin.Y || rows.Any(row => row.Length != width))
                return null;

            var plan = new FieldPlan { ExplicitLayout = true, Area = new Rectangle(origin.X, origin.Y, width, rows.Length) };
            int entries = 0;
            for (int y = 0; y < rows.Length; y++)
                for (int x = 0; x < width; x++)
                {
                    var tile = new Point(origin.X + x, origin.Y + y);
                    switch (rows[y][x])
                    {
                        case 'E':
                            plan.Entry = tile;
                            plan.Paths.Add(tile);
                            entries++;
                            break;
                        case '=': plan.Paths.Add(tile); break;
                        case '+': plan.Plants.Add(tile); break;
                        case 'S': plan.Sprinklers.Add(tile); break;
                        case 'C': plan.Crows.Add(tile); break;
                        case '.': break;
                        default: return null;
                    }
                }
            if (entries != 1 || plan.Plants.Count == 0)
            {
                error = "layout 需要恰好一个入口 E 和至少一个种植格 +。";
                return null;
            }
            plan.Target = plan.Plants.Count;
            var connected = FieldRoutes(plan.Entry, plan.Paths.ToHashSet(), new HashSet<Point>());
            if (connected.Count != plan.Paths.Count)
            {
                var tile = plan.Paths.First(p => !connected.ContainsKey(p));
                error = $"走道 ({tile.X},{tile.Y}) 没有连到入口。";
                return null;
            }
            foreach (var tile in plan.Plants.Concat(plan.Sprinklers).Concat(plan.Crows))
                if (!Neighbors(tile).Any(connected.ContainsKey))
                {
                    error = $"({tile.X},{tile.Y}) 没有与入口连通的相邻操作格。";
                    return null;
                }
            error = null;
            return plan;
        }

        private string ExplicitFieldConflict(GameLocation loc, FieldPlan plan)
        {
            var beds = plan.Plants.Concat(plan.Sprinklers).Concat(plan.Crows).ToHashSet();
            var paths = plan.Paths.ToHashSet();
            if (beds.Overlaps(FieldWalkways(loc)))
                return "种植格或设备格占用了已登记的永久走道";
            foreach (var other in FieldTodos.Plans.Where(f => f.Id != plan.Id && f.Location == plan.Location))
            {
                var occupied = other.Plants.Concat(other.Sprinklers).Concat(other.Crows);
                if (beds.Overlaps(occupied) || paths.Overlaps(occupied) || beds.Overlaps(other.Paths))
                    return $"与未完成的开田 plan {other.Id} 重叠";
            }
            foreach (var tile in paths)
                if (!Pathfinder.IsPassable(loc, tile.X, tile.Y) || Pathfinder.IsTouchWarp(loc, tile.X, tile.Y)
                    || loc.warps.Any(w => w.X == tile.X && w.Y == tile.Y))
                    return $"永久走道 ({tile.X},{tile.Y}) 当前不可步行";
            return null;
        }

        private FieldPlan SurveyExplicitField(GameLocation loc, Point origin, string layout, string seed, string sprinkler,
            bool scarecrow, bool raised, out string error)
        {
            var plan = ParseExplicitField(origin, layout, Pathfinder.MapWidth(loc), Pathfinder.MapHeight(loc), out error);
            if (plan == null)
                return null;

            plan.Id = FieldTodos.NextId;
            plan.Location = loc.NameOrUniqueName;
            plan.Seed = seed;
            plan.Sprinkler = sprinkler;
            plan.Raised = raised;
            if (plan.Sprinklers.Count > 0 && sprinkler == "none" || plan.Crows.Count > 0 && !scarecrow)
            {
                error = "S 格需要指定洒水器等级，C 格需要 scarecrow=true。";
                return null;
            }
            var reserved = FieldReserved();
            if (FieldSprinklerIds[sprinkler] is string sprinklerId)
            {
                plan.Template = FieldTemplate(ItemRegistry.Create<SObject>(sprinklerId));
                var boosted = Player.Items.OfType<SObject>().Where(i => i.QualifiedItemId == sprinklerId && !reserved(i)
                    && i.heldObject.Value?.QualifiedItemId == "(O)915").ToList();
                if (boosted.Count > 0)
                {
                    plan.BoostedTemplate = FieldTemplate(boosted[0]);
                    plan.BoostedSites = plan.Sprinklers.Take(boosted.Sum(i => i.Stack)).ToList();
                }
            }
            if (scarecrow)
            {
                var crow = Player.Items.OfType<SObject>().Where(i => i.IsScarecrow() && !reserved(i))
                    .OrderBy(i => i.GetRadiusForScarecrow()).FirstOrDefault() ?? ItemRegistry.Create<SObject>("(BC)8");
                plan.CrowRadius = crow.GetRadiusForScarecrow();
            }

            var beds = plan.Plants.Concat(plan.Sprinklers).Concat(plan.Crows).ToHashSet();
            if (Pathfinder.FindPath(loc, Player.TilePoint, new[] { plan.Entry }, extraCost: p => beds.Contains(p) ? null : 0) == null
                || loc is Farm farm && Pathfinder.FindPath(loc, farm.GetMainFarmHouseEntry(), new[] { plan.Entry },
                    extraCost: p => beds.Contains(p) ? null : 0) == null)
            {
                error = "布局种满后，入口必须仍能连到当前位置和农舍；请调整入口或保留外侧主路。";
                return null;
            }

            foreach (var p in plan.Plants)
            {
                if (FieldDone(loc, plan, new FieldJob(p, "seed")))
                    continue;
                if (!AddExplicitFieldJob(loc, plan, new FieldJob(p, "hoe"), out error)
                    || !loc.CanPlantSeedsHere(seed, p.X, p.Y, false, out _))
                {
                    error ??= $"({p.X},{p.Y}) 不能种这种作物。";
                    return null;
                }
                plan.Jobs.Add(new FieldJob(p, "seed"));
            }
            foreach (var job in plan.Sprinklers.Select(p => new FieldJob(p, "sprinkler"))
                .Concat(plan.Crows.Select(p => new FieldJob(p, "crow"))))
                if (!AddExplicitFieldJob(loc, plan, job, out error))
                    return null;

            error = FieldConflict(loc, plan);
            return error == null ? plan : null;
        }

        private static bool AddExplicitFieldJob(GameLocation loc, FieldPlan plan, FieldJob job, out string error)
        {
            error = null;
            var p = job.Tile;
            if (FieldDone(loc, plan, job))
                return true;
            string surface = FieldSurface(loc, p);
            if (surface is "crop" or "blocked" || job.Task != "hoe" && !loc.isTilePlaceable(p.ToVector2()))
            {
                error = $"({p.X},{p.Y}) 有活作物、保护资产或不可施工。";
                return false;
            }
            if (NeedsClear(surface))
                plan.Jobs.Add(new FieldJob(p, "clear", surface));
            plan.Jobs.Add(job);
            return true;
        }

        private static string FieldCropProgress(GameLocation loc, FieldPlan plan)
        {
            if (plan.Seed == null)
                return "";
            var crops = plan.Plants.Select(p => loc.terrainFeatures.TryGetValue(p.ToVector2(), out var feature) ? feature as HoeDirt : null)
                .Where(soil => MatchingCrop(soil?.crop, plan.Seed)).ToList();
            return $"实际种下 {crops.Count}/{plan.Target} 格（其中待浇 {crops.Count(Observer.NeedsWater)} 格）。";
        }
    }
}
