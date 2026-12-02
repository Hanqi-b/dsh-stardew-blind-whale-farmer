using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Monsters;

namespace BlindWhaleFarmer
{
    internal sealed partial class GameActions
    {
        internal enum MineMode { Harvest, Push, Claim, Hunt }

        internal static MineMode? ParseMineMode(string mode) => mode?.Trim().ToLowerInvariant() switch
        {
            null or "" or "harvest" => MineMode.Harvest,
            "push" => MineMode.Push,
            "claim" => MineMode.Claim,
            "hunt" => MineMode.Hunt,
            _ => null
        };

        private static string MineTargetKey(string target) => (target ?? "").Trim().ToLowerInvariant()
            .Replace(" ", "").Replace("_", "").Replace("-", "").Replace("(o)", "");

        // 目标按实际掉落物命名；节点编号只在这里对应，不能把金矿偏好当成缺铁时的替代品。
        internal static string MineMaterialTarget(string target) => MineTargetKey(target) switch
        {
            "" => "",
            "ore" or "矿石" => "ore",
            "378" or "copper" or "copperore" or "铜" or "铜矿" or "铜矿石" => "copper",
            "380" or "iron" or "ironore" or "铁" or "铁矿" or "铁矿石" => "iron",
            "384" or "gold" or "goldore" or "金" or "金矿" or "金矿石" => "gold",
            "386" or "iridium" or "iridiumore" or "铱" or "铱矿" or "铱矿石" => "iridium",
            "382" or "coal" or "煤" or "煤炭" => "coal",
            "gem" or "gems" or "宝石" => "gems",
            "60" or "emerald" or "绿宝石" => "emerald",
            "62" or "aquamarine" or "海蓝宝石" => "aquamarine",
            "64" or "ruby" or "红宝石" => "ruby",
            "66" or "amethyst" or "紫水晶" => "amethyst",
            "68" or "topaz" or "黄水晶" => "topaz",
            "70" or "jade" or "翡翠" => "jade",
            "72" or "diamond" or "钻石" => "diamond",
            "535" or "geode" or "晶球" => "geode",
            "536" or "frozengeode" or "冰封晶球" => "frozengeode",
            "537" or "magmageode" or "岩浆晶球" => "magmageode",
            "749" or "omnigeode" or "万象晶球" => "omnigeode",
            _ => null
        };

        internal static string MineMaterialItemId(string material) => material switch
        {
            "copper" => "(O)378", "iron" => "(O)380", "gold" => "(O)384", "iridium" => "(O)386", "coal" => "(O)382",
            "emerald" => "(O)60", "aquamarine" => "(O)62", "ruby" => "(O)64", "amethyst" => "(O)66",
            "topaz" => "(O)68", "jade" => "(O)70", "diamond" => "(O)72", "geode" => "(O)535",
            "frozengeode" => "(O)536", "magmageode" => "(O)537", "omnigeode" => "(O)749",
            _ => null
        };

        private static int MineMaterialCount(string itemId) => Player.Items.Where(i => i?.QualifiedItemId == itemId).Sum(i => i.Stack);

        private static int MineFoodCount() => Player.Items.OfType<StardewValley.Object>().Where(i => i.Edibility > 0).Sum(i => i.Stack);

        internal static bool MineStoneMatchesTarget(string id, MineNodeTier tier, string target) => target switch
        {
            "ore" => tier is MineNodeTier.Copper or MineNodeTier.Iron or MineNodeTier.Gold or MineNodeTier.Iridium or MineNodeTier.Mystic,
            "copper" => tier == MineNodeTier.Copper,
            "iron" => tier == MineNodeTier.Iron,
            "gold" => tier == MineNodeTier.Gold,
            "iridium" => tier is MineNodeTier.Iridium or MineNodeTier.Mystic,
            "coal" => tier == MineNodeTier.Coal,
            "gems" => tier is MineNodeTier.Gem or MineNodeTier.Mystic or MineNodeTier.Geode or MineNodeTier.FrozenGeode or MineNodeTier.MagmaGeode or MineNodeTier.OmniGeode,
            "emerald" => id == "12", "aquamarine" => id == "14", "ruby" => id == "4",
            "amethyst" => id == "8", "topaz" => id == "10", "jade" => id == "6", "diamond" => id == "2",
            "geode" => tier == MineNodeTier.Geode, "frozengeode" => tier == MineNodeTier.FrozenGeode,
            "magmageode" => tier == MineNodeTier.MagmaGeode, "omnigeode" => tier == MineNodeTier.OmniGeode,
            _ => false
        };

        internal static bool IsTargetedMineHarvest(MineMode mode, string material) =>
            mode == MineMode.Harvest && !string.IsNullOrEmpty(material);

        internal static bool MineTargetHarvestSucceeded(int? targetCount, int materialGained, int matchingNodesMined) =>
            targetCount.HasValue ? materialGained >= targetCount.Value : matchingNodesMined > 0 || materialGained > 0;

        private static IEnumerable<(Point pt, int score)> MineModeStones(GameLocation mine, MineGoal goal, string material,
            bool harvest, int range = 10) => mine.objects.Pairs.Where(kv => kv.Value.IsBreakableStone())
                .Select(kv => (pt: new Point((int)kv.Key.X, (int)kv.Key.Y), node: kv.Value))
                .Where(t => !harvest || Util.Manhattan(t.pt, Player.TilePoint) <= range)
                .Where(t => !harvest || string.IsNullOrEmpty(material)
                    || MineStoneMatchesTarget(t.node.ItemId, GetMineNodeTier(t.node, mine), material))
                .Select(t => (t.pt, !string.IsNullOrEmpty(material) && MineStoneMatchesTarget(t.node.ItemId, GetMineNodeTier(t.node, mine), material)
                    ? 32 : ScoreMineNode(t.node, mine, goal)));

        // 定向采集只沿已有通路走；不调用会清障的 GoAdjacent，也不为够到矿脉敲其他石头。
        private IEnumerable<object> HarvestMineTarget(Point stone, List<Point> path, string material, int pick, Outcome outcome)
        {
            var mine = Loc;
            int health = Player.health;
            outcome.Succeed();
            for (int step = 1; step < path.Count; step++)
            {
                using var walk = WalkCombatStep(path.Skip(step - 1).Take(2).ToList(), outcome).GetEnumerator();
                while (true)
                {
                    if (Loc != mine || Player.health < health || MineWorkNeedsFood() || NearestThreat(3) != null)
                    {
                        Player.Halt();
                        outcome.Fail("靠近目标矿脉时出现威胁或补给不足，已停止采集");
                        yield break;
                    }
                    if (!walk.MoveNext())
                        break;
                    yield return walk.Current;
                }
                if (!outcome.Ok)
                    yield break;
            }
            if (Util.Manhattan(Player.TilePoint, stone) != 1)
            {
                outcome.Fail("未能沿现成通路到达目标矿脉旁边");
                yield break;
            }
            SnapToTile(Player.TilePoint);
            Face(stone);
            for (int hit = 0; hit < 8; hit++)
            {
                if (Loc != mine || Player.health < health || MineWorkNeedsFood() || NearestThreat(3) != null)
                {
                    outcome.Fail("采集目标矿脉时出现威胁或补给不足，已停手");
                    yield break;
                }
                if (!mine.objects.TryGetValue(new Vector2(stone.X, stone.Y), out var node) || !node.IsBreakableStone())
                    yield break;
                if (MineStaminaPause(Player.Stamina) is string pause)
                {
                    outcome.Fail(pause);
                    yield break;
                }
                if (!MineStoneMatchesTarget(node.ItemId, GetMineNodeTier(node, mine), material))
                {
                    outcome.Fail("目标位置已不再是匹配的矿脉，已停手");
                    yield break;
                }
                foreach (var tick in UseToolOnce(pick, stone, outcome))
                    yield return tick;
                if (!outcome.Ok)
                    yield break;
            }
        }

        private static string MineDropMonster(string target) => MineTargetKey(target) switch
        {
            "382" or "coal" or "煤" or "煤炭" or "dustsprite" or "灰尘精灵" => "dustspirit",
            "766" or "slime" or "史莱姆" or "史莱姆泥" => "greenslime|bigslime",
            "767" or "batwing" or "蝙蝠翅膀" => "bat|frostbat|lavabat|iridiumbat",
            "684" or "bugmeat" or "虫肉" => "bug|fly|grub",
            "768" or "solaressence" or "太阳精华" => "ghost|carbonghost|putridghost|squidkid|metalhead",
            "769" or "voidessence" or "虚空精华" => "shadowbrute|shadowshaman|shadowgirl|shadowguy",
            "428" or "cloth" or "布料" => "mummy",
            _ => null
        };

        private static bool MineHuntMatches(Monster monster, string target)
        {
            string name = MineTargetKey(monster.Name);
            string drops = MineDropMonster(target);
            if (drops != null)
                return drops.Split('|').Contains(name);
            return name == MineTargetKey(target) || MineTargetKey(MonsterName(monster)) == MineTargetKey(target);
        }

        private static bool ValidMineHuntTarget(string target)
        {
            if (string.IsNullOrWhiteSpace(target))
                return false;
            if (MineDropMonster(target) != null)
                return true;
            string key = MineTargetKey(target);
            return Game1.content.Load<Dictionary<string, string>>("Data\\Monsters").Keys
                .Any(name => MineTargetKey(name) == key || MineTargetKey(Monster.GetDisplayName(name)) == key);
        }

        private static bool MineMonsterOccupies(Point tile) => LiveMonsters(Loc)
            .Any(m => m.TilePoint == tile || m.GetBoundingBox().Intersects(Pathfinder.FarmerTileBox(tile.X, tile.Y)));

        // 战斗寻路每次最多一格，逐帧确认落点，避免旧路径把人送到移动中的怪物脚下。
        private IEnumerable<object> WalkCombatStep(List<Point> path, Outcome outcome)
        {
            if (path == null || path.Count < 2 || MineMonsterOccupies(path[1]))
            {
                outcome.Fail("战斗落点有怪物，已停步重新判断");
                yield break;
            }
            Point next = path[1];
            using var step = WalkPath(path.Take(2).ToList(), outcome).GetEnumerator();
            while (true)
            {
                if (MineMonsterOccupies(next))
                {
                    Player.Halt();
                    outcome.Fail("怪物进入落点，已停步重新判断");
                    yield break;
                }
                if (!step.MoveNext())
                    break;
                yield return step.Current;
            }
        }

        // 小范围拾取只尝试一次；每帧遇到危险就交还主循环，不追着够不到的掉落反复绕路。
        private IEnumerable<object> CollectSafeMineDebris(HashSet<Debris> attempted, List<string> notes)
        {
            if (NearestThreat(5) != null || MineWorkNeedsFood() || Game1.activeClickableMenu != null)
                yield break;
            var at = Player.TilePoint;
            var area = new Rectangle(at.X - 2, at.Y - 2, 5, 5);
            var pending = Loc.debris.Where(d => IsPickupDebris(d) && CanAccept(d) && !attempted.Contains(d) && area.Contains(DebrisTile(d)))
                .ToList();
            if (pending.Count == 0)
                yield break;
            int since = Game1.ticks;
            int health = Player.health;
            var location = Loc;
            foreach (var debris in pending.OrderBy(d => Util.Manhattan(DebrisTile(d), at)).Take(4))
            {
                attempted.Add(debris);
                var tile = DebrisTile(debris);
                var goals = Pathfinder.IsPassable(location, tile.X, tile.Y)
                    ? new List<Point> { tile } : Pathfinder.NearestStandTiles(location, tile, 2);
                var path = Pathfinder.FindPath(location, Player.TilePoint, goals, 1000);
                if (path == null || path.Count > 5 || path.Skip(1).Any(MineMonsterOccupies))
                    continue;
                using var collect = CollectDebris(new Rectangle(tile.X, tile.Y, 1, 1), notes, 12).GetEnumerator();
                while (Game1.ticks - since < 240 && Loc == location && Player.health >= health && !MineWorkNeedsFood() && NearestThreat(4) == null)
                {
                    if (!collect.MoveNext())
                        break;
                    yield return collect.Current;
                }
                if (Game1.ticks - since >= 240 || Loc != location || Player.health < health || MineWorkNeedsFood() || NearestThreat(4) != null)
                {
                    Player.Halt();
                    yield break;
                }
            }
        }
    }
}
