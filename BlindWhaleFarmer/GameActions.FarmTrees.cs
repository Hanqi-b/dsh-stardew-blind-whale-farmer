using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.TerrainFeatures;
using StardewValley.Locations;
using StardewValley.Objects;
using StardewValley.Tools;

namespace BlindWhaleFarmer
{
    internal sealed partial class GameActions
    {
        private const string ProtectedTreePrefix = "BlindWhaleFarmer/ProtectedTree/";
        private const string ProtectedAssetPrefix = "BlindWhaleFarmer/ProtectedAsset/";
        private const float ClearingStaminaReserve = 10f;

        private static string ProtectedTreeKey(Point tile) => ProtectedTreePrefix + tile.X + "," + tile.Y;
        private static string ProtectedAssetKey(Point tile) => ProtectedAssetPrefix + tile.X + "," + tile.Y;

        private static string RegisteredProtectionReason(GameLocation loc, Point tile)
        {
            if (loc.modData.TryGetValue(ProtectedAssetKey(tile), out string reason)
                || loc.modData.TryGetValue(ProtectedTreeKey(tile), out reason))
                return string.IsNullOrWhiteSpace(reason) ? "指定保留" : reason;
            return null;
        }

        // 指定随地点存档保存；资产消失后仍保留该格，直到明确取消。旧 protect_tree 指定继续生效。
        internal static string AssetProtectionReason(GameLocation loc, Point tile)
        {
            if (RegisteredProtectionReason(loc, tile) is string registered)
                return registered;
            var v = tile.ToVector2();
            if (loc.terrainFeatures.TryGetValue(v, out var feature))
            {
                if (feature is FruitTree) return "果树";
                if (feature is Tree tree && tree.tapped.Value) return "已挂树液采集器";
                if (feature is HoeDirt soil && soil.crop != null && !soil.crop.dead.Value) return "活作物";
                if (feature is Flooring) return "铺地/道路";
                if (feature is not (Tree or Grass or HoeDirt)) return "保留地形资产";
            }
            if (loc.objects.TryGetValue(v, out var obj))
            {
                if (obj.IsTapper()) return "树液采集器";
                if (!obj.IsWeeds() && !obj.IsBreakableStone() && !obj.IsTwig() && !IsGrabbable(obj)
                    && obj is not BreakableContainer && obj.QualifiedItemId is not ("(O)590" or "(O)SeedSpot"))
                    return "已放置物品/设备";
            }
            if (loc.buildings.Any(b => b.occupiesTile(v))) return "建筑";
            if (loc.resourceClumps.Any(c => c is GiantCrop && c.occupiesTile(tile.X, tile.Y))) return "巨型作物";
            return null;
        }

        internal static string TreeProtectionReason(GameLocation loc, Point tile) => AssetProtectionReason(loc, tile);

        private static bool HasProtectedTreeNear(GameLocation loc, Point tile)
        {
            for (int x = tile.X - 2; x <= tile.X + 2; x++)
                for (int y = tile.Y - 2; y <= tile.Y + 2; y++)
                    if (AssetProtectionReason(loc, new Point(x, y)) != null)
                        return true;
            return false;
        }

        private static string ProtectedToolTarget(GameLocation loc, Point tile, Tool tool)
        {
            if (tool is WateringCan)
                return null;
            string reason = AssetProtectionReason(loc, tile);
            // 收获成熟作物仍走原版镰刀动作；注册保留的地块则始终保留。
            if (reason == "活作物" && RegisteredProtectionReason(loc, tile) == null && tool is MeleeWeapon scythe
                && scythe.isScythe() && loc.terrainFeatures.TryGetValue(tile.ToVector2(), out var tf)
                && tf is HoeDirt soil && soil.readyForHarvest())
                return null;
            return reason == null ? null
                : $"({tile.X},{tile.Y}) 已保护：{reason}；指定保护用 protect_asset action=remove 取消，果树、活作物和设备等始终自动保留";
        }

        public IEnumerable<object> ProtectAsset(string action, int? x, int? y, string reason)
        {
            if (!Context.IsWorldReady || Loc == null)
            {
                yield return ActionResult.Fail("存档尚未载入");
                yield break;
            }
            var loc = Loc;
            action = action?.Trim().ToLowerInvariant() ?? "list";
            if (action == "list")
            {
                if (x.HasValue || y.HasValue)
                {
                    yield return ActionResult.Fail("protect_asset action=list 不需要坐标");
                    yield break;
                }
                var entries = loc.modData.Pairs.Where(p => p.Key.StartsWith(ProtectedAssetPrefix, StringComparison.Ordinal)
                    || p.Key.StartsWith(ProtectedTreePrefix, StringComparison.Ordinal))
                    .Select(p => $"({p.Key.Substring(p.Key.LastIndexOf('/') + 1)})：{p.Value}")
                    .OrderBy(p => p, StringComparer.Ordinal).ToList();
                yield return ActionResult.Success($"{loc.NameOrUniqueName} 的指定保护 {entries.Count} 项"
                    + (entries.Count > 0 ? "：" + string.Join("；", entries) : "")
                    + "。果树、活作物、采集器、设备、箱子、铺地与建筑自动保护；指定按地点保存");
                yield break;
            }
            if (action is not ("add" or "remove") || !x.HasValue || !y.HasValue)
            {
                yield return ActionResult.Fail("protect_asset 用 action=add/remove 并给出 x,y；action=list 查询当前地点");
                yield break;
            }
            var tile = new Point(x.Value, y.Value);
            if (!loc.isTileOnMap(tile.X, tile.Y))
            {
                yield return ActionResult.Fail("保护坐标在地图外");
                yield break;
            }
            if (action == "remove")
            {
                bool removed = loc.modData.Remove(ProtectedAssetKey(tile));
                removed |= loc.modData.Remove(ProtectedTreeKey(tile));
                yield return ActionResult.Success($"{loc.NameOrUniqueName} ({tile.X},{tile.Y}) "
                    + (removed ? "已取消指定保护" : "没有指定保护") + "；资产自动保护仍生效");
                yield break;
            }
            reason = string.IsNullOrWhiteSpace(reason) ? "指定保留资产/地块" : reason.Trim();
            loc.modData[ProtectedAssetKey(tile)] = reason;
            yield return ActionResult.Success($"已保护 {loc.NameOrUniqueName} ({tile.X},{tile.Y})：{reason}；随存档保存，需 action=remove 明确取消");
        }

        private static string ClearingStopReason(GameLocation loc)
        {
            if (Loc != loc) return "地点发生变化";
            if (loc is Farm && Game1.timeOfDay >= 2400) return "农场已到 24:00，收工回家睡觉";
            return Blocked(out string why) ? why : null;
        }

        private static float ClearingToolCost(Tool tool, int power = 0) => tool.isEfficient.Value || tool is MeleeWeapon ? 0f
            : Math.Max(0f, 2f * (tool is Hoe or WateringCan ? Math.Max(0, power) + 1 : 1)
                - (tool is Pickaxe ? Player.MiningLevel : tool is Hoe or WateringCan ? Player.FarmingLevel : Player.ForagingLevel) * 0.1f);

        internal static int RemainingTreeHits(int growthStage, bool stump, float health, int axeLevel)
        {
            if (growthStage < 3) return 1;
            float damage = growthStage >= 5
                ? axeLevel switch { 0 => 1f, 1 => 1.25f, 2 => 1.67f, 3 => 2.5f, 4 => 5f, _ => axeLevel + 1f }
                : axeLevel switch { 0 => 2f, 1 => 2.5f, 2 => 3.34f, 3 => 5f, 4 => 10f, _ => 10f + axeLevel - 4 };
            return Math.Max(0, (int)Math.Ceiling(health / damage))
                + (growthStage >= 5 && !stump ? (int)Math.Ceiling(5f / damage) : 0);
        }

        private static bool CanFinishTree(Tree tree, Axe axe) =>
            Player.Stamina - RemainingTreeHits(tree.growthStage.Value, tree.stump.Value, tree.health.Value,
                axe.UpgradeLevel + axe.additionalPower.Value) * ClearingToolCost(axe) >= ClearingStaminaReserve;

        // 清理和 fell_trees 共用：同一 Tree 从树干变成树桩，必须等整格消失才算完成。
        private IEnumerable<object> FellTreeAt(GameLocation loc, Point tile, int axeIndex, Outcome outcome)
        {
            var v = tile.ToVector2();
            if (!loc.terrainFeatures.TryGetValue(v, out var feature) || feature is not Tree tree
                || AssetProtectionReason(loc, tile) != null || Player.Items[axeIndex] is not Axe axe)
            {
                outcome.Fail($"({tile.X},{tile.Y}) 已不是可清理的普通树");
                yield break;
            }
            if (!CanFinishTree(tree, axe))
            {
                outcome.Fail($"({tile.X},{tile.Y}) 体力不足以连树桩清完并保留约 10 点，未开砍");
                yield break;
            }
            foreach (var tick in GoAdjacent(tile, outcome)) yield return tick;
            if (!outcome.Ok) yield break;
            if (!CanFinishTree(tree, axe))
            {
                outcome.Fail("清路后体力不足以连树桩清完并保留约 10 点，未开砍");
                yield break;
            }
            for (int hit = 0; hit < 40; hit++)
            {
                if (ClearingStopReason(loc) is string stop)
                {
                    outcome.Fail(stop);
                    yield break;
                }
                if (!loc.terrainFeatures.TryGetValue(v, out feature))
                {
                    outcome.Succeed();
                    yield break;
                }
                if (!ReferenceEquals(feature, tree) || AssetProtectionReason(loc, tile) != null || loc.objects.ContainsKey(v))
                {
                    outcome.Fail($"({tile.X},{tile.Y}) 的树或保护状态发生变化，已停手");
                    yield break;
                }
                if (Player.Stamina - ClearingToolCost(axe) < ClearingStaminaReserve)
                {
                    outcome.Fail("体力接近 10 点，停止挥斧");
                    yield break;
                }
                bool wasStump = tree.stump.Value;
                foreach (var tick in UseToolOnce(axeIndex, tile, outcome)) yield return tick;
                if (!outcome.Ok) yield break;
                if (!wasStump && tree.stump.Value)
                    foreach (var tick in WaitTicks(150)) yield return tick;
            }
            if (loc.terrainFeatures.ContainsKey(v)) outcome.Fail($"({tile.X},{tile.Y}) 挥斧达到上限，树或树桩仍在，未计作完成");
            else outcome.Succeed();
        }

        public IEnumerable<object> ProtectTree(string action, int? x, int? y, string reason)
        {
            if (!Context.IsWorldReady || Loc == null)
            {
                yield return ActionResult.Fail("存档尚未载入");
                yield break;
            }
            var loc = Loc;
            action = action?.Trim().ToLowerInvariant() ?? "list";
            if (action == "list")
            {
                if (x.HasValue || y.HasValue)
                {
                    yield return ActionResult.Fail("protect_tree action=list 不需要坐标；到目标地点可查该地点的保留树");
                    yield break;
                }
                var designated = loc.modData.Pairs.Where(p => p.Key.StartsWith(ProtectedTreePrefix, StringComparison.Ordinal))
                    .OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => $"({p.Key.Substring(ProtectedTreePrefix.Length)})：{p.Value}").ToList();
                var tapped = loc.terrainFeatures.Pairs.Where(p => p.Value is Tree tree
                    && (tree.tapped.Value || loc.objects.TryGetValue(p.Key, out var tapper) && tapper.IsTapper())
                    && RegisteredProtectionReason(loc, p.Key.ToPoint()) == null)
                    .Select(p => p.Key.ToPoint()).ToList();
                yield return ActionResult.Success($"{loc.NameOrUniqueName} 的指定保留树 {designated.Count} 棵"
                    + (designated.Count > 0 ? "：" + string.Join("；", designated) : "")
                    + (tapped.Count > 0 ? $"；另有已挂采集器的树 {tapped.Count} 棵自动保护：{Util.Coords(tapped, tapped.Count)}" : "")
                    + "。指定按存档和地点保存，取消需 action=remove x= y=");
                yield break;
            }
            if (action is not ("add" or "remove") || !x.HasValue || !y.HasValue)
            {
                yield return ActionResult.Fail("protect_tree 用 action=add/remove 并给出 x,y；action=list 查询当前地点");
                yield break;
            }
            var tile = new Point(x.Value, y.Value);
            if (tile.X < 0 || tile.Y < 0 || tile.X >= Pathfinder.MapWidth(loc) || tile.Y >= Pathfinder.MapHeight(loc))
            {
                yield return ActionResult.Fail("保护坐标在地图外");
                yield break;
            }
            string key = ProtectedTreeKey(tile);
            if (action == "remove")
            {
                bool removed = loc.modData.Remove(key);
                removed |= loc.modData.Remove(ProtectedAssetKey(tile));
                yield return ActionResult.Success(removed ? $"已取消 {loc.NameOrUniqueName} ({tile.X},{tile.Y}) 的指定保护；已挂采集器的树仍自动保护"
                    : $"{loc.NameOrUniqueName} ({tile.X},{tile.Y}) 没有指定保护；已挂采集器的树仍自动保护");
                yield break;
            }
            if (!loc.terrainFeatures.TryGetValue(tile.ToVector2(), out var tf) || tf is not (Tree or FruitTree))
            {
                yield return ActionResult.Fail($"({tile.X},{tile.Y}) 没有树；请指定树根所在格");
                yield break;
            }
            reason = string.IsNullOrWhiteSpace(reason) ? "指定保留（可预留挂采集器）" : reason.Trim();
            loc.modData[key] = reason;
            yield return ActionResult.Success($"已保护 {loc.NameOrUniqueName} ({tile.X},{tile.Y})：{reason}；随存档保存，需 action=remove 明确取消");
        }

        public IEnumerable<object> FellTrees(int x1, int y1, int x2, int y2, int max)
        {
            if (!Context.IsWorldReady || Loc == null)
            {
                yield return ActionResult.Fail("存档尚未载入");
                yield break;
            }
            var loc = Loc;
            if (Blocked(out string why))
            {
                yield return ActionResult.Fail(why);
                yield break;
            }
            int axe = Util.FindTool<Axe>();
            if (axe < 0)
            {
                yield return ActionResult.Fail("背包里没有斧头");
                yield break;
            }
            max = Math.Clamp(max, 1, 60);
            var (ax, ay, bx, by) = ClipRect(x1, y1, x2, y2, Pathfinder.MapWidth(loc), Pathfinder.MapHeight(loc));
            var trees = loc.terrainFeatures.Pairs.Where(p => p.Value is Tree && p.Key.X >= ax && p.Key.X <= bx && p.Key.Y >= ay && p.Key.Y <= by)
                .Select(p => p.Key.ToPoint()).ToList();
            var protectedTrees = trees.Where(p => TreeProtectionReason(loc, p) != null).ToList();
            var targets = Util.NearestOrder(Player.TilePoint, trees.Except(protectedTrees)).Take(max).ToList();
            if (targets.Count == 0)
            {
                yield return ActionResult.Success($"指定矩形内没有可砍的普通树；保护树 {protectedTrees.Count} 棵，果树保留");
                yield break;
            }
            int done = 0, skipped = 0;
            string stop = null;
            var completed = new List<Point>();
            var outcome = new Outcome();
            foreach (var tick in Dismount())
                yield return tick;
            foreach (var tile in targets)
            {
                if (ClearingStopReason(loc) is string batchStop)
                {
                    stop = batchStop;
                    break;
                }
                var v = tile.ToVector2();
                if (TreeProtectionReason(loc, tile) != null || !loc.terrainFeatures.TryGetValue(v, out var feature) || feature is not Tree tree)
                {
                    skipped++;
                    continue;
                }
                if (Player.Items[axe] is not Axe axeTool || !CanFinishTree(tree, axeTool))
                {
                    skipped++;
                    stop = "部分树的体力预算不足以连树桩清完并保留约 10 点，已跳过";
                    continue;
                }
                foreach (var tick in FellTreeAt(loc, tile, axe, outcome))
                    yield return tick;
                if (!outcome.Ok)
                {
                    skipped++;
                    stop = outcome.Message;
                    if (ClearingStopReason(loc) != null) break;
                    continue;
                }
                if (Loc == loc && !loc.terrainFeatures.ContainsKey(v))
                {
                    done++;
                    completed.Add(tile);
                }
                else if (stop == null)
                    stop = $"({tile.X},{tile.Y}) 挥斧达到上限，树或树桩仍在，未计作完成";

            }
            var pickup = new List<string>();
            if (completed.Count > 0 && ClearingStopReason(loc) == null)
            {
                int left = completed.Min(p => p.X) - 9, top = completed.Min(p => p.Y) - 9;
                foreach (var tick in CollectDebris(new Rectangle(left, top, completed.Max(p => p.X) - left + 10, completed.Max(p => p.Y) - top + 10), pickup, 150))
                    yield return tick;
            }
            string message = $"砍净普通树 {done}/{targets.Count} 棵（含树桩），保护树 {protectedTrees.Count} 棵，跳过 {skipped} 棵，剩余体力 {(int)Player.Stamina}"
                + (trees.Count - protectedTrees.Count > max ? $"；本次上限 {max} 棵，可在同一矩形继续" : "")
                + (pickup.Count > 0 ? "；" + string.Join("；", pickup) : "")
                + (stop != null ? "；" + stop : "");
            yield return done > 0 ? ActionResult.Success(message) : ActionResult.Fail(message);
        }
    }
}
