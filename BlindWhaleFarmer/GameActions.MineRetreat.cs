using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;
using StardewValley.Objects;
using xLocation = xTile.Dimensions.Location;

namespace BlindWhaleFarmer
{
    internal sealed partial class GameActions
    {
        private sealed class MineRetreatState
        {
            internal int LastHealth;
            internal int DamageReplans;
            internal bool Defended;
            internal string FoodWarning;
        }

        private MineRetreatState mineRetreat;

        /// <summary>只撤出当前矿层并回农场；不恢复采矿目标，也不顺路收集或清路。</summary>
        public IEnumerable<object> RetreatMine()
        {
            UpdateMineTripGuard(true);
            if (Loc is VolcanoDungeon)
            {
                yield return ActionResult.Fail($"当前位置 {RetreatPosition()}；retreat_mine 当前支持普通矿井和骷髅洞穴。火山需要浇岩浆或处理机关，未自动尝试；可使用回程传送图腾等已有安全出口");
                yield break;
            }
            if (Loc is not MineShaft && mineTrip == null)
            {
                yield return ActionResult.Fail($"当前位置 {RetreatPosition()}；没有可继续撤退的矿洞行程");
                yield break;
            }
            string origin = RetreatPosition();
            int beforeTime = ToMinutes(Game1.timeOfDay);
            int lowestHealth = Player.health;
            int beforeFood = MineFoodCount();
            StopMineTrip("已主动撤退");
            HaltMineActivity();
            mineRetreat = new MineRetreatState { LastHealth = Player.health };
            var result = new Outcome();
            try
            {
                foreach (var tick in TravelInner("Farm", result, exactName: true, retreating: true))
                {
                    lowestHealth = Math.Min(lowestHealth, Player.health);
                    yield return tick;
                }
                lowestHealth = Math.Min(lowestHealth, Player.health);
                string receipt = $"；用时 {Math.Max(0, ToMinutes(Game1.timeOfDay) - beforeTime)} 游戏分钟"
                    + $"，采样最低生命 {lowestHealth}/{Player.maxHealth}，食物净减少 {Math.Max(0, beforeFood - MineFoodCount())} 件"
                    + (mineRetreat.FoodWarning == null ? "" : "；补给提示：" + mineRetreat.FoodWarning);
                if (result.Ok && Loc is Farm && !Game1.isWarping && !Game1.fadeToBlack
                    && Game1.locationRequest == null && !Game1.globalFade && !Game1.eventUp)
                {
                    UpdateMineTripGuard(true);
                    yield return ActionResult.Success($"已从 {origin} 撤退回农场，生命 {Player.health}/{Player.maxHealth}，当前位置 {RetreatPosition()}" + receipt);
                }
                else
                    yield return ActionResult.Fail($"撤退未完成（出发位置 {origin}），当前位置 {RetreatPosition()}；{(result.Ok ? "尚未稳定到达农场" : result.Message)}" + receipt);
            }
            finally
            {
                mineRetreat = null;
                HaltMineActivity();
                Player.FarmerSprite.StopAnimation();
            }
        }

        private static string RetreatPosition() => $"{Loc.NameOrUniqueName}"
            + (Loc is MineShaft mine ? $"（第 {mine.mineLevel} 层）" : "")
            + $" ({Player.TilePoint.X},{Player.TilePoint.Y})";

        // 连打不动的怪也避让，防御时才判断武器能否伤到它。
        private static List<Monster> RetreatThreats(GameLocation loc) => loc.characters.OfType<Monster>()
            .Where(m => m.Health > 0 && !m.IsInvisible && !IsDownedMummy(m) && m.DamageToFarmer > 0).ToList();

        private static Monster RetreatBlocker(IEnumerable<Monster> monsters, Point tile) => monsters
            .FirstOrDefault(m => m.GetBoundingBox().Intersects(Pathfinder.FarmerTileBox(tile.X, tile.Y)));

        /// <summary>硬避开怪物身体，靠近怪物的格子增加代价；找不到路才另查是否被贴身怪物封住。</summary>
        private static List<Point> FindRetreatPath(GameLocation loc, Point start, ICollection<Point> goals,
            List<Monster> monsters, bool avoidBodies = true)
        {
            var bodies = monsters.Select(m => m.GetBoundingBox()).ToList();
            var positions = monsters.Select(m => m.TilePoint).ToList();
            return Pathfinder.FindPath(loc, start, goals, extraCost: tile =>
            {
                Rectangle box = Pathfinder.FarmerTileBox(tile.X, tile.Y);
                if (avoidBodies && bodies.Any(body => body.Intersects(box)))
                    return null;
                return positions.Count(p => Util.Manhattan(p, tile) <= 2) * 12;
            });
        }

        /// <summary>逐格校验撤退路线，受伤或新障碍出现时重算。没有安全路线时只允许一次贴身防御。</summary>
        private IEnumerable<object> RetreatGoToAny(ICollection<Point> destinations, Outcome result, string what)
        {
            var loc = Loc;
            var goals = new HashSet<Point>(destinations);
            var gates = new List<Fence>();
            float walkMs = 0;
            int elapsed = 0;
            int replansWithoutProgress = 0;
            List<Point> path = null;
            int pathIndex = 1;
            Dictionary<Monster, Point> plannedThreats = null;
            try
            {
                if (Game1.isWarping || Game1.fadeToBlack || Game1.locationRequest != null)
                    foreach (var tick in WaitSceneSettled(30 * 60))
                        yield return tick;
                foreach (var tick in WaitPlayerFree())
                    yield return tick;
                while (elapsed < 18000)
                {
                    Player.Halt();
                    if (Loc != loc)
                    {
                        result.Fail("移动途中地点发生了变化");
                        yield break;
                    }
                    if (Blocked(out string why))
                    {
                        result.Fail("撤退被打断：" + why);
                        yield break;
                    }
                    if (Player.health <= 0)
                    {
                        result.Fail("生命已耗尽，无法继续撤退");
                        yield break;
                    }
                    var me = Player.TilePoint;
                    if (goals.Contains(me))
                    {
                        SnapToTile(me);
                        result.Succeed();
                        yield break;
                    }
                    var threats = RetreatThreats(loc);
                    bool hurt = mineRetreat != null && Player.health < mineRetreat.LastHealth;
                    if (hurt && ++mineRetreat.DamageReplans > 8)
                    {
                        result.Fail("撤退途中反复受伤，无法安全通过当前路线");
                        yield break;
                    }
                    if (mineRetreat is { FoodWarning: null } && (hurt || threats.Any(m => Util.Manhattan(m.TilePoint, me) <= 2
                        && !ShellClosed(m) && !HiddenNow(m) && HasDamageLineOfSight(m))))
                    {
                        var healed = new Outcome();
                        foreach (var tick in MineRecoverHealth(retreating: true, healed))
                            yield return tick;
                        if (!healed.Ok)
                            mineRetreat.FoodWarning = healed.Message;
                        if (Loc != loc || Blocked(out _))
                            continue;
                        threats = RetreatThreats(loc);
                    }
                    if (mineRetreat != null)
                        mineRetreat.LastHealth = Player.health;
                    // 安全路段复用当前路径；只在受伤、新障碍或怪物靠近前几步时重算。
                    bool changedThreat = path != null && threats.Any(m =>
                        (!plannedThreats.TryGetValue(m, out Point old) || old != m.TilePoint)
                        && path.Skip(pathIndex).Take(3).Any(p => Util.Manhattan(p, m.TilePoint) <= 2));
                    if (hurt || path == null || pathIndex >= path.Count || path[pathIndex - 1] != me
                        || !Pathfinder.StepPassable(loc, path[pathIndex], goals)
                        || RetreatBlocker(threats, path[pathIndex]) != null || changedThreat)
                    {
                        path = FindRetreatPath(loc, me, goals, threats);
                        pathIndex = 1;
                        plannedThreats = threats.ToDictionary(m => m, m => m.TilePoint);
                    }
                    if (path == null)
                    {
                        // 只有静态通路确实存在、第一处身体障碍紧贴玩家，且避让已失败时才挥一次。
                        var blockedPath = FindRetreatPath(loc, me, goals, threats, avoidBodies: false);
                        var blocker = blockedPath?.Skip(1).Select(p => RetreatBlocker(threats, p)).FirstOrDefault(m => m != null);
                        int weapon = BestWeapon();
                        if (mineRetreat != null && !mineRetreat.Defended && blocker != null
                            && Util.Manhattan(blocker.TilePoint, me) <= 1 && weapon >= 0
                            && !NeverHurtable(blocker) && !CannotHurt(blocker) && !ShellClosed(blocker) && !HiddenNow(blocker))
                        {
                            mineRetreat.Defended = true;
                            foreach (var tick in SwingAt(weapon, blocker, DirToward(Player.StandingPixel, blocker.GetBoundingBox().Center)))
                            {
                                elapsed++;
                                yield return tick;
                            }
                            foreach (var tick in WaitTicks(6))
                            {
                                elapsed++;
                                yield return tick;
                            }
                            continue;
                        }
                        result.Fail($"找不到通往{what}的撤退路线（{(blockedPath == null ? "道路被障碍封住，不自动开采或清路" : "怪物封住通路，无法绕开")}）");
                        yield break;
                    }
                    var next = path[pathIndex];
                    if (Pathfinder.GateAt(loc, next) is { } gate)
                    {
                        if (gate.gatePosition.Value < 88)
                        {
                            gate.checkForAction(Player);
                            foreach (var tick in WaitTicks(10))
                            {
                                elapsed++;
                                yield return tick;
                            }
                        }
                        if (!gates.Contains(gate))
                            gates.Add(gate);
                    }
                    if (Pathfinder.ClosedDoor(loc, next) != null)
                    {
                        loc.checkAction(new xLocation(next.X, next.Y), Game1.viewport, Player);
                        foreach (var tick in WaitTicks(20))
                        {
                            elapsed++;
                            yield return tick;
                        }
                        if (Pathfinder.ClosedDoor(loc, next) != null)
                        {
                            result.Fail($"撤退路线上的门 ({next.X},{next.Y}) 打不开");
                            yield break;
                        }
                    }
                    SnapToTile(me);
                    int health = Player.health;
                    var target = new Vector2(next.X * 64, next.Y * 64);
                    int facing = Pathfinder.DirectionTo(me, next);
                    Player.faceDirection(facing);
                    bool reached = false;
                    while (elapsed < 18000 && Loc == loc && !Blocked(out _)
                        && Player.health >= health && Pathfinder.StepPassable(loc, next, goals)
                        && RetreatBlocker(RetreatThreats(loc), next) == null)
                    {
                        var delta = target - Player.Position;
                        float length = delta.Length();
                        float speed = Math.Clamp(Player.getMovementSpeed(), 2f, 10f);
                        if (length <= speed)
                        {
                            Player.Position = target;
                            reached = true;
                            break;
                        }
                        Player.Position += delta / length * speed;
                        AnimateWalk(facing, ref walkMs);
                        elapsed++;
                        yield return null;
                    }
                    CloseGatesBehind(loc, gates, Player.TilePoint, Player.TilePoint);
                    if (reached)
                    {
                        pathIndex++;
                        replansWithoutProgress = 0;
                    }
                    else if (++replansWithoutProgress > 8)
                    {
                        result.Fail("撤退路线被移动中的怪物或新障碍持续挡住");
                        yield break;
                    }
                    else
                    {
                        // 至少让游戏推进一帧，避免障碍变化时在同一帧内空转。
                        elapsed++;
                        yield return null;
                    }
                }
                result.Fail("撤退移动超时，已停止当前路线");
            }
            finally
            {
                Player.Halt();
                Player.FarmerSprite.StopAnimation();
                CloseGatesBehind(loc, gates, Player.TilePoint, Player.TilePoint);
            }
        }
    }
}
