using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.GameData.Crops;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using SObject = StardewValley.Object;
using xLocation = xTile.Dimensions.Location;

namespace BlindWhaleFarmer
{
    /// <summary>
    /// 所有游戏内动作的实现。每个动作都是一个协程：yield null 表示等一帧，yield ActionResult 表示结束。
    /// 动作尽量走游戏自己的逻辑（BeginUsingTool、checkAction、tryToPlaceItem 等），保证效果和手动操作一致。
    /// </summary>
    internal sealed partial class GameActions
    {
        private readonly IReflectionHelper reflection;
        private readonly Observer observer;

        public GameActions(IReflectionHelper reflection, Observer observer)
        {
            this.reflection = reflection;
            this.observer = observer;
            sharedObserver = observer;
        }

        /// <summary>给静态的 Blocked 用：界面挡住动作时，把界面内容直接写进报错。</summary>
        private static Observer sharedObserver;

        private static Farmer Player => Game1.player;
        private static GameLocation Loc => Game1.currentLocation;

        // ───────────────────────── 基础工具 ─────────────────────────

        private static bool Blocked(out string why)
        {
            // 暂停/背包菜单（E、Esc 打开的 GameMenu）对 AI 干活没用，被谁按出来的都直接关掉继续
            if (Game1.activeClickableMenu is GameMenu pause && pause.readyToClose())
                pause.exitThisMenu(playSound: false);
            if (Game1.activeClickableMenu is ReadyCheckDialog ready)
            {
                why = ReadyCheckHint(ready);
                return true;
            }
            if (Game1.activeClickableMenu != null)
            {
                // 报错里直接带上界面内容和该用哪个工具，不用再 get_state 一次
                string menu = null;
                try
                {
                    menu = sharedObserver?.DescribeMenu();
                }
                catch
                {
                    // 界面读不出来就只报类型
                }
                if (menu != null && menu.Length > 700)
                    menu = menu.Substring(0, 700) + "…（get_state 看完整内容）";
                why = "有界面打开了（" + Game1.activeClickableMenu.GetType().Name + "），请先处理界面"
                    + (string.IsNullOrEmpty(menu) ? "：对话用 dialogue，其他用 close_menu" : "。当前界面：\n" + menu);
                return true;
            }
            // festival 工具在节日里自由走动、找人说话时不算被剧情挡住
            if (festivalWalk && FestivalFreeRoam())
            {
                why = null;
                return false;
            }
            if (Game1.eventUp)
            {
                why = Game1.CurrentEvent is { isFestival: true } ? "正在参加节日（节日里用 festival 工具：greet 打招呼、shop/open_shop 逛摊位、start 开始主活动、leave 离开）"
                    : Game1.CurrentEvent == null ? StuckEventHint
                    : "正在播放剧情事件";
                return true;
            }
            if (Game1.currentMinigame != null)
            {
                if (Game1.currentMinigame is StardewValley.Minigames.Darts darts)
                    why = $"正在玩海盗湾投飞镖小游戏（剩余 {darts.points} 分、{darts.dartCount} 镖），请用 darts_game 自动投完，或 close_menu 退出";
                else
                    why = $"正在运行小游戏（{Game1.currentMinigame.minigameId() ?? Game1.currentMinigame.GetType().Name}），请先用 close_menu 退出";
                return true;
            }
            if (Game1.isWarping || Game1.fadeToBlack)
            {
                why = "正在切换场景";
                return true;
            }
            why = null;
            return false;
        }

        /// <summary>联机时游戏在等所有玩家（睡觉、进出节日、开始主活动）。</summary>
        internal static string ReadyCheckHint(ReadyCheckDialog ready)
        {
            string what = ready.checkName switch
            {
                "sleep" => "已经上床了，要所有玩家都上床才会到第二天。想接着等就再 sleep",
                "festivalStart" => "要所有玩家都走到节日才会开始。想接着等就再 festival enter",
                "festivalEnd" => "要所有玩家都同意才能离开节日。想接着等就再 festival leave",
                _ when ready.checkName.StartsWith("weddingEnd") => "婚礼放完了，要所有玩家都看完才结束，不用做别的，过一会儿再看状态",
                _ => "正在等其他玩家准备好",
            };
            return what + (ready.isCancelable() ? "；不等了就 close_menu 取消，然后可以继续干活" : "；现在不能取消");
        }

        /// <summary>联机时“等所有人”的对话框开着就等，最多 maxSeconds 秒。</summary>
        private static IEnumerable<object> WaitForPlayers(int maxSeconds)
        {
            for (int i = 0; i < maxSeconds * 60 && Game1.activeClickableMenu is ReadyCheckDialog; i++)
                yield return null;
        }

        private static IEnumerable<object> WaitTicks(int n)
        {
            for (int i = 0; i < n; i++)
                yield return null;
        }

        /// <summary>等待玩家可以行动（工具动画结束、没有在吃东西等）。</summary>
        /// <summary>等切换场景（传送、淡入淡出）真正结束，再多等几帧让新地图加载好。最多等 maxTicks 帧。</summary>
        private static IEnumerable<object> WaitSceneSettled(int maxTicks = 300)
        {
            for (int i = 0; i < maxTicks && (Game1.isWarping || Game1.fadeToBlack || Game1.globalFade || Game1.locationRequest != null); i++)
                yield return null;
            foreach (var s in WaitTicks(15))
                yield return s;
        }

        private static IEnumerable<object> WaitPlayerFree(int maxTicks = 180)
        {
            for (int i = 0; i < maxTicks; i++)
            {
                if (!Player.UsingTool && !Player.isEating && Player.CanMove && !Player.FarmerSprite.isUsingWeapon())
                    yield break;
                yield return null;
            }
        }

        private static void SnapToTile(Point p)
        {
            Player.Position = new Vector2(p.X * 64, p.Y * 64);
        }

        private static void Face(Point target)
        {
            var me = Player.TilePoint;
            if (me == target)
                return;
            Player.faceDirection(Pathfinder.DirectionTo(me, target));
        }

        private static int WalkAnimation(int dir) => dir switch
        {
            0 => FarmerSprite.walkUp,
            1 => FarmerSprite.walkRight,
            3 => FarmerSprite.walkLeft,
            _ => FarmerSprite.walkDown
        };

        /// <summary>
        /// 放走路动画。游戏每帧的 Farmer.updateMovementAnimation 看到没按方向键（movementDirections 为空），
        /// 会把姿势重置成站着（帧序号和计时都清零），只靠 FarmerSprite.animate 的话每帧都从第一帧重来，人看着一直是同一个姿势。
        /// 所以自己记走了多久，按它选帧。
        /// </summary>
        private static void AnimateWalk(int dir, ref float walkMs)
        {
            if (Player.isRidingHorse())
                return; // 骑马的姿势游戏自己摆（showRiding），套走路动画反而是在马背上迈腿
            var sprite = Player.FarmerSprite;
            sprite.animate(WalkAnimation(dir), Game1.currentGameTime);
            walkMs += (float)Game1.currentGameTime.ElapsedGameTime.TotalMilliseconds;
            var anim = sprite.CurrentAnimation;
            if (sprite.PauseForSingleAnimation || anim == null || anim.Count <= 1)
                return;
            int frameMs = Math.Max(1, anim[0].milliseconds);
            int idx = (int)(walkMs / frameMs) % anim.Count;
            sprite.currentAnimationIndex = idx;
            sprite.CurrentFrame = anim[idx].frame;
            sprite.UpdateSourceRect();
        }

        /// <summary>沿路径逐格移动（直接驱动坐标，配合走路动画）。</summary>
        private IEnumerable<object> WalkPath(List<Point> path, Outcome o, bool fieldWork = false)
        {
            var loc = Loc;
            // 鱼竿还在水里、或者停在蓄力抛竿（钓鱼被打断、鱼跑了没收竿）：先收好再走，
            // 不然 UsingTool 一直是真，游戏不放走路动画，一路都是抛竿的姿势
            if (Player.CurrentTool is FishingRod rod && Game1.activeClickableMenu == null
                && (Player.UsingTool || rod.isFishing || rod.isTimingCast || rod.isCasting))
            {
                Player.completelyStopAnimatingOrDoingAction();
                rod.resetState();
                Player.FarmerSprite.StopAnimation();
                yield return null;
            }
            // 先对齐到当前格，避免半格偏移导致碰撞
            SnapToTile(Player.TilePoint);
            float walkMs = 0;
            var passedGates = new List<Fence>();
            var walkTarget = path[^1];
            int replans = 0;
            for (int i = 1; i < path.Count; i++)
            {
                bool nextGate = Pathfinder.GateAt(loc, path[i]) != null;
                bool nextOpenableDoor = Pathfinder.ClosedDoor(loc, path[i]) is { } cd && Pathfinder.CanOpenDoor(loc, cd);
                bool nextPassable = Pathfinder.IsPassable(loc, path[i].X, path[i].Y) || nextGate || nextOpenableDoor;
                if (fieldWork && (WorkLimit(loc) != null || !nextPassable))
                {
                    Player.Halt();
                    Player.FarmerSprite.StopAnimation();
                    o.Fail(WorkLimit(loc) ?? "去田里的路被新障碍挡住了");
                    yield break;
                }
                if (!fieldWork && !nextPassable)
                {
                    // 非农活走路时也检查下一格碰撞：遇到新障碍先停下重算路径，绕不过去就报清楚被什么挡住
                    Player.Halt();
                    Player.FarmerSprite.StopAnimation();
                    var retry = replans < 4 ? Pathfinder.FindPath(loc, Player.TilePoint, new[] { walkTarget }) : null;
                    if (retry is { Count: > 1 })
                    {
                        replans++;
                        path = retry;
                        i = 0;
                        continue;
                    }
                    string what = WhatIsAt(path[i]) ?? "障碍物";
                    o.Fail($"路被 ({path[i].X},{path[i].Y}) 的 {what} 挡住了，绕不过去");
                    yield break;
                }
                var target = new Vector2(path[i].X * 64, path[i].Y * 64);
                int dir = Pathfinder.DirectionTo(path[i - 1], path[i]);
                Player.faceDirection(dir);
                CloseGatesBehind(loc, passedGates, path[i - 1], path[i]);
                if (Pathfinder.GateAt(loc, path[i]) is { } gate)
                {
                    // 栅栏门：和手动对着它按交互键一样打开，走过去以后再关上（不关的话牲口会跑出去）
                    if (gate.gatePosition.Value < 88)
                    {
                        Player.Halt();
                        gate.checkForAction(Player);
                        foreach (var w in WaitTicks(10))
                            yield return w;
                    }
                    if (!passedGates.Contains(gate))
                        passedGates.Add(gate);
                }
                if (Pathfinder.ClosedDoor(loc, path[i]) != null)
                {
                    // 和手动对着门按交互键一样，走 performAction 的 "Door"（会检查好感、播放开门声）
                    Player.Halt();
                    loc.checkAction(new xLocation(path[i].X, path[i].Y), Game1.viewport, Player);
                    foreach (var w in WaitTicks(20))
                        yield return w;
                    if (Pathfinder.ClosedDoor(loc, path[i]) != null)
                    {
                        o.Fail($"({path[i].X},{path[i].Y}) 的门打不开");
                        yield break;
                    }
                }
                while (true)
                {
                    // 换地图的淡入淡出还没结束（联机时农场工人进新地图要等主机发地图，可能很久）：等它结束，不算被打断。
                    // 真机：travel_to Custom_SophiaHouse、Forest 都因为这个报“移动被打断：正在切换场景”，其实只是还在传送
                    if ((Game1.isWarping || Game1.fadeToBlack || Game1.locationRequest != null) && Game1.currentLocation == loc)
                    {
                        foreach (var w in WaitSceneSettled(30 * 60))
                            yield return w;
                    }
                    if (Blocked(out string why))
                    {
                        Player.Halt();
                        Player.FarmerSprite.StopAnimation();
                        o.Fail("移动被打断：" + why);
                        yield break;
                    }
                    if (Game1.currentLocation != loc)
                    {
                        Player.Halt();
                        Player.FarmerSprite.StopAnimation();
                        o.Fail("移动途中地点发生了变化");
                        yield break;
                    }
                    var pos = Player.Position;
                    var delta = target - pos;
                    float len = delta.Length();
                    float speed = Math.Clamp(Player.getMovementSpeed(), 2f, 10f);
                    if (len <= speed)
                    {
                        Player.Position = target;
                        break;
                    }
                    Player.Position = pos + delta / len * speed;
                    AnimateWalk(dir, ref walkMs);
                    yield return null;
                }
                if (fieldWork)
                    continue;
                var rejoin = new[] { i };
                foreach (var w in PickUpForageNearby(loc, dir, path, rejoin))
                    yield return w;
                i = rejoin[0];
                foreach (var w in MaybeGreetNearbyPlayer(loc))
                    yield return w;
            }
            Player.Halt();
            Player.FarmerSprite.StopAnimation();
            CloseGatesBehind(loc, passedGates, Player.TilePoint, Player.TilePoint);
            o.Succeed();
        }

        /// <summary>走过的栅栏门，人已经不在门上、也不是下一步要踩的格子了就关上。</summary>
        private static void CloseGatesBehind(GameLocation loc, List<Fence> gates, Point standing, Point next)
        {
            for (int k = gates.Count - 1; k >= 0; k--)
            {
                var g = gates[k];
                var tile = new Point((int)g.TileLocation.X, (int)g.TileLocation.Y);
                if (tile == standing || tile == next)
                    continue;
                if (g.gatePosition.Value >= 88)
                    g.toggleGate(false);
                gates.RemoveAt(k);
            }
        }

        /// <summary>走到 goals 里任意一格。</summary>
        private IEnumerable<object> GoToAny(ICollection<Point> goals, Outcome o, string what, bool retreating = false)
        {
            if (retreating)
            {
                foreach (var s in RetreatGoToAny(goals, o, what))
                    yield return s;
                yield break;
            }
            // 上一段传送还没淡入完就先等它（最多 30 秒）：联机时农场工人进主机没加载过的地图（比如 SVE 的新地点），
            // 要等主机把地图发过来，比 TakeExit 等的 10 秒长。以前这里直接报“正在切换场景”，人其实已经到了
            if (Game1.isWarping || Game1.fadeToBlack || Game1.locationRequest != null)
                foreach (var s in WaitSceneSettled(30 * 60))
                    yield return s;
            if (Blocked(out string why))
            {
                o.Fail(why);
                yield break;
            }
            foreach (var _ in WaitPlayerFree())
                yield return null;
            var path = Pathfinder.FindPath(Loc, Player.TilePoint, goals);
            if (path == null)
            {
                // 如果自己站在不可走格、地图外或 (0,0)/孤立角落里（比如剧情结束后卡位）：先自救到最近可走入口再重算路径
                if (TryRescueIfTrapped(null, "寻路起点卡住", afterEvent: false))
                    path = Pathfinder.FindPath(Loc, Player.TilePoint, goals);
            }
            if (path == null)
            {
                // 镇上、山上的窄路会被新长出来的杂草、地上的野菜堵死：清掉就能过的话边走边清
                if (!InDungeon && Pathfinder.FindPath(Loc, Player.TilePoint, goals, Pathfinder.MapNodeBudget(Loc, 20000, 60000), clearable: ClearableObstacle) != null)
                {
                    foreach (var x in GoToAnyClearing(goals, o, what))
                        yield return x;
                    yield break;
                }
                o.Fail($"找不到通往{what}的路（{WhyUnreachable(goals)}）");
                yield break;
            }
            foreach (var x in WalkPath(path, o))
                yield return x;
        }

        /// <summary>这一格上有什么（报错时告诉 AI）：物件、家具、大石头树桩、树、建筑、村民、水；认不出返回 null。</summary>
        private static string WhatIsAt(Point p)
        {
            var v = new Vector2(p.X, p.Y);
            var rect = new Rectangle(p.X * 64, p.Y * 64, 64, 64);
            if (Loc.objects.TryGetValue(v, out var obj))
                return obj.DisplayName;
            // 地毯（furniture_type 12）踩得上去，不算东西
            if (Loc.furniture.FirstOrDefault(f => f.furniture_type.Value != 12 && f.GetBoundingBox().Intersects(rect)) is { } furniture)
                return furniture.DisplayName;
            if (Loc.resourceClumps.FirstOrDefault(c => c.getBoundingBox().Intersects(rect)) is { } clump)
                return Observer.ClumpName(clump);
            if (Loc.terrainFeatures.TryGetValue(v, out var tf) && !tf.isPassable(Player))
                return tf switch { FruitTree => "果树", Tree => "树", Bush => "灌木", _ => tf.GetType().Name };
            if (Loc.largeTerrainFeatures.Any(l => l.getBoundingBox().Intersects(rect)))
                return "灌木丛";
            if (Loc.getBuildingAt(v) is { } building)
                return building is ShippingBin ? "出货箱" : "建筑 " + building.buildingType.Value;
            if (Loc.characters.FirstOrDefault(c => c != null && c.TilePoint == p) is { } who)
                return who.displayName;
            return Loc.isWaterTile(p.X, p.Y) ? "水" : null;
        }

        /// <summary>center 周围 radius 格内走不了的格子上都是什么（水和认不出的墙不算），最多列 4 个。</summary>
        private static string BlockersNear(Point center, int radius)
        {
            // 大树桩、建筑占好几格：同名的只报第一格，后面写一共几格
            var found = new List<(string What, Point At)>();
            for (int dx = -radius; dx <= radius; dx++)
                for (int dy = -radius; dy <= radius; dy++)
                {
                    var p = new Point(center.X + dx, center.Y + dy);
                    if (Pathfinder.IsPassable(Loc, p.X, p.Y))
                        continue;
                    string what = WhatIsAt(p);
                    if (what != null && what != "水")
                        found.Add((what, p));
                }
            var groups = found.GroupBy(f => f.What).Select(g => $"{g.Key}({g.First().At.X},{g.First().At.Y}){(g.Count() > 1 ? $" 等 {g.Count()} 格" : "")}").ToList();
            return groups.Count == 0 ? null : string.Join("、", groups.Take(4)) + (groups.Count > 4 ? " 等" : "");
        }

        /// <summary>和村民说话能站的格子：游戏只要求在他周围一圈以内（Utility.withinRadiusOfPlayer 半径 1，斜角也算）。优先上下左右，没有再用斜角。</summary>
        private static List<Point> NpcStandTiles(Point npcTile)
        {
            var orth = Pathfinder.AdjacentStandTiles(Loc, npcTile);
            if (orth.Count > 0)
                return orth;
            var diag = new List<Point>();
            foreach (var (dx, dy) in new[] { (1, 1), (1, -1), (-1, 1), (-1, -1) })
                if (Pathfinder.IsPassable(Loc, npcTile.X + dx, npcTile.Y + dy))
                    diag.Add(new Point(npcTile.X + dx, npcTile.Y + dy));
            return diag;
        }

        /// <summary>玩家是否在这一格周围一圈以内（含斜角），也就是能和站在这里的村民说话。</summary>
        private static bool NextTo(Point p)
        {
            var me = Player.TilePoint;
            return me != p && Math.Abs(me.X - p.X) <= 1 && Math.Abs(me.Y - p.Y) <= 1;
        }

        /// <summary>npc 正前方隔一格的柜台：key 是站立格，value 是中间那格带 Action 的柜台。</summary>
        private Dictionary<Point, Point> CountersInFrontOf(Point npcTile)
        {
            var result = new Dictionary<Point, Point>();
            foreach (var d in Pathfinder.Dirs)
            {
                var counter = new Point(npcTile.X + d.X, npcTile.Y + d.Y);
                var stand = new Point(npcTile.X + 2 * d.X, npcTile.Y + 2 * d.Y);
                if (Loc.doesTileHaveProperty(counter.X, counter.Y, "Action", "Buildings") != null
                    && Pathfinder.IsPassable(Loc, stand.X, stand.Y))
                    result[stand] = counter;
            }
            return result;
        }

        /// <summary>按村民今天的日程说他接下来要去哪（找不到人时给 AI 一个等他的办法）。</summary>
        internal static string NpcScheduleHint(NPC n)
        {
            try
            {
                int now = Game1.timeOfDay;
                var sched = n.Schedule;
                if (sched == null || sched.Count == 0)
                    return $"{n.displayName} 今天没有日程表，一般待在 {n.DefaultMap}";
                var next = sched.Where(kv => kv.Key > now).OrderBy(kv => kv.Key).Take(4)
                    .Select(kv => $"{Util.TimeString(kv.Key)} 去 {kv.Value.targetLocationName}").ToList();
                return next.Count == 0
                    ? $"{n.displayName} 今天的日程已经走完，会留在 {n.currentLocation?.NameOrUniqueName ?? n.DefaultMap}（晚上通常回家睡觉）"
                    : $"按 {n.displayName} 今天的日程：{string.Join("，", next)}。可以先去那里等，或到时候再找";
            }
            catch
            {
                return "";
            }
        }

        /// <summary>被房门挡住时：房间主人按今天的日程什么时候出门（出了门就能在外面找到他）。</summary>
        private string OwnersOutNote(List<Point> path)
        {
            var notes = new List<string>();
            foreach (var name in path.Select(p => Pathfinder.InteriorDoor(Loc, p)).Where(d => d != null && !Pathfinder.CanOpenDoor(Loc, d)).SelectMany(d => d.Skip(1)).Distinct())
            {
                var npc = Game1.getCharacterFromName(name);
                var here = npc?.currentLocation;
                if (here == null || here != Loc || npc.Schedule == null)
                    continue;
                int now = Game1.timeOfDay;
                var next = npc.Schedule.Where(kv => kv.Key > now && !here.Name.Equals(kv.Value.targetLocationName, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(kv => kv.Key).Select(kv => (time: kv.Key, to: kv.Value.targetLocationName)).FirstOrDefault();
                if (next.to != null)
                {
                    string to = Game1.getLocationFromName(next.to)?.DisplayName ?? next.to;
                    notes.Add($"{npc.displayName}按今天的日程 {Util.TimeString(next.time)} 出门去{to}（{next.to}），到时候再找（wait 可以写 until={Util.TimeString(next.time)}）");
                }
                else
                    notes.Add($"{npc.displayName}按今天的日程不会再出门了，明天出门时再找");
            }
            return notes.Count == 0 ? "" : "。" + string.Join("；", notes);
        }

        /// <summary>走不到时，看看是不是被锁着的房门挡住了。</summary>
        private string WhyUnreachable(ICollection<Point> goals)
        {
            var viaLocked = Pathfinder.FindPath(Loc, Player.TilePoint, goals, throughLockedDoors: true);
            var owners = viaLocked?
                .Select(p => Pathfinder.InteriorDoor(Loc, p))
                .Where(d => d != null && !Pathfinder.CanOpenDoor(Loc, d))
                .SelectMany(d => d.Skip(1))
                .Distinct()
                .Select(n => Game1.getCharacterFromName(n)?.displayName ?? n)
                .ToList();
            if (owners is { Count: > 0 })
                return $"要穿过{string.Join("/", owners)}的房门，得先和{string.Join("或", owners)}有 2 心好感才能进" + OwnersOutNote(viaLocked);
            var me = Player.TilePoint;
            var (reachable, closest, dist) = Pathfinder.Explore(Loc, me, goals);
            if (reachable <= 1)
                return $"你站的 ({me.X},{me.Y}) 四周都走不了，被困住了";
            // 礼物箱（婚后的星之果实、新家的礼物）放在进门那格前面，会把门堵住，打开它就没了
            var gift = Loc.objects.Pairs.Where(p => p.Value is StardewValley.Objects.Chest { giftbox.Value: true })
                .Select(p => new Point((int)p.Key.X, (int)p.Key.Y))
                .Where(p => Util.Manhattan(p, closest) <= 1).Select(p => (Point?)p).FirstOrDefault();
            if (gift is Point g)
                return $"礼物箱 ({g.X},{g.Y}) 挡在路上：先 interact ({g.X},{g.Y}) 打开它（东西会进背包，星之果实会直接吃掉），箱子就没了，再走";
            // 村民不挡路（寻路直接穿过去），挡路的是地上的东西：说清楚是什么、在哪，AI 才知道该清掉还是绕开
            string blockers = BlockersNear(closest, 2);
            return $"被挡住了。从 ({me.X},{me.Y}) 能走到 {reachable} 格，其中离目标最近的是 ({closest.X},{closest.Y})，还差 {dist} 格"
                + (blockers != null ? $"；那附近挡着的有：{blockers}。能清的用 clear_area 或 use_tool 清掉，清不掉就换条路" : "；那附近是墙或水，换个方向或换条路");
        }

        /// <summary>
        /// move_to 走不到时的诊断（只读）：挡路的是哪一类（作物/树/石头/建筑/围栏/水/其它，认不出就说“说不清是什么挡着”），
        /// 再按能不能清掉给一套建议：
        /// 能清掉的（杂草、树枝、小石头、树……）说怎么清，也给绕行点；
        /// 清不掉的（建筑、墙、水、围栏，还有认不出的）只说绕：有绕行点给绕行点，没有就直说“绕不过去，先做别的”，不再提清掉。
        /// 只给一个能走到的绕行点，不再给“从某边以外的方向接近”这种没法照着做的方向。
        /// </summary>
        /// <param name="passable">哪些格子能走；不给就用游戏的碰撞检测（Pathfinder.IsPassable）。离线测试传自己构造的。</param>
        internal static string BlockDiagnosis(GameLocation loc, Point me, Point closest, Point goal, Func<Point, bool> passable = null)
        {
            passable ??= p => Pathfinder.IsPassable(loc, p.X, p.Y);
            var (summary, kind) = MapInfo.DescribeBlockers(loc, closest, 2, passable);
            bool clearable = kind != null && MapInfo.IsClearable(kind);
            string what = summary != null
                ? $"挡路的是：{summary}"
                : "说不清是什么挡着（附近没有认得出的东西，多半是地图边上的墙、悬崖或者看不见的碰撞）";
            // 绕行点要真能走到：从玩家出发能走到的格子里挑
            var reachable = ReachableFrom(me, Pathfinder.MapNodeBudget(loc, 4000, 40000), passable);
            Point? detour = MapInfo.DetourPoint(closest, goal, reachable.Contains);
            string go = detour is Point d
                ? $"往 ({d.X},{d.Y}) 绕一下（能走到），再试 move_to ({goal.X},{goal.Y})"
                : null;
            if (clearable)
                return $"{what}。{MapInfo.BlockerAdvice(kind)}" + (go != null ? $"；不想清的话，{go}" : "");
            // 清不掉：只说绕，绕不过去就直说
            string advice = kind != null ? MapInfo.BlockerAdvice(kind) : "清不掉，只能绕";
            return $"{what}。{advice}；" + (go ?? $"附近绕不过去，({goal.X},{goal.Y}) 现在走不到，先做别的（要去别的地点用 travel_to）");
        }

        /// <summary>
        /// 目标格和它周围 2 格都站不上去时的文案：这时绕到哪都没用，不给绕行点和方向。
        /// 能清掉的挡路东西说怎么清；清不掉的（建筑、墙、水、围栏……）直说走不到、先做别的。
        /// </summary>
        internal static string UnstandableTarget(GameLocation loc, Point target, Func<Point, bool> passable = null)
        {
            passable ??= p => Pathfinder.IsPassable(loc, p.X, p.Y);
            var (summary, kind) = MapInfo.DescribeBlockers(loc, target, 2, passable);
            string head = $"({target.X},{target.Y}) 和它周围 2 格都站不上去";
            if (kind != null && MapInfo.IsClearable(kind))
                return $"{head}，挡着的是：{summary}。{MapInfo.BlockerAdvice(kind)}，清出一格能站的再 move_to";
            // 这里不说“只能绕”：目标四周都站不上去，绕到哪都没用
            string what = summary != null ? $"，挡着的是：{summary}，清不掉" : "（说不清是什么挡着，多半是墙、悬崖或者地图边上）";
            return $"{head}{what}。这一格走不到，先做别的；要去别的地点用 travel_to，看出口用 map_info";
        }

        /// <summary>从 start 能走到的格子（最多 maxNodes 格）。只做碰撞检测，不动玩家。</summary>
        private static HashSet<Point> ReachableFrom(Point start, int maxNodes, Func<Point, bool> passable)
        {
            var seen = new HashSet<Point> { start };
            var queue = new Queue<Point>();
            queue.Enqueue(start);
            while (queue.Count > 0 && seen.Count < maxNodes)
            {
                var cur = queue.Dequeue();
                foreach (var d in Pathfinder.Dirs)
                {
                    var next = new Point(cur.X + d.X, cur.Y + d.Y);
                    if (!seen.Contains(next) && passable(next))
                    {
                        seen.Add(next);
                        queue.Enqueue(next);
                    }
                }
            }
            return seen;
        }

        /// <summary>手里拿着物品时换成一个工具或空格：避免进门、碰到村民时误送礼、误放置。</summary>
        private static void PutAwayHeldItem()
        {
            if (Player.ActiveObject == null)
                return;
            int safe = Util.FindTool<Tool>();
            if (safe < 0)
                safe = Player.Items.IndexOf(null);
            if (safe >= 0)
                Player.CurrentToolIndex = safe;
        }

        /// <summary>走到目标格旁边（上下左右之一）并面向目标。prefer 为优先站立的格子。</summary>
        private IEnumerable<object> GoAdjacent(Point target, Outcome o, Point? prefer = null, bool retreating = false)
        {
            if (retreating)
            {
                foreach (var s in RetreatGoToAny(Pathfinder.AdjacentStandTiles(Loc, target), o, $"({target.X},{target.Y}) 旁边"))
                    yield return s;
                if (o.Ok)
                    Face(target);
                yield break;
            }
            var me = Player.TilePoint;
            if (Util.Manhattan(me, target) == 1)
            {
                SnapToTile(me);
                Face(target);
                o.Succeed();
                yield break;
            }
            var stands = Pathfinder.AdjacentStandTiles(Loc, target);
            // 矿洞里被杂草、石头、木桶围住：边走边清
            if (NeedsClearing(target, stands))
            {
                foreach (var x in GoToAnyClearing(StandOrClearTiles(target), o, $"({target.X},{target.Y}) 旁边"))
                    yield return x;
                if (o.Ok)
                    Face(target);
                yield break;
            }
            if (prefer.HasValue && stands.Contains(prefer.Value))
            {
                var path = Pathfinder.FindPath(Loc, me, new[] { prefer.Value });
                if (path != null)
                {
                    foreach (var x in WalkPath(path, o))
                        yield return x;
                    if (o.Ok)
                        Face(target);
                    yield break;
                }
            }
            if (stands.Count == 0)
            {
                o.Fail($"({target.X},{target.Y}) 四周没有可以站的地方");
                yield break;
            }
            foreach (var x in GoToAny(stands, o, $"({target.X},{target.Y}) 旁边"))
                yield return x;
            if (o.Ok)
                Face(target);
        }

        /// <summary>选中背包某格并对 target 使用一次工具（会播放动画、消耗体力，和手动一样）。</summary>
        /// <param name="power">蓄力几档（0 = 不蓄力，只作用一格）。升级过的锄头、水壶蓄力后一次能作用一排或一片，最高档等于工具等级。</param>
        private IEnumerable<object> UseToolOnce(int toolIndex, Point target, Outcome o, int power = 0)
        {
            foreach (var _ in WaitPlayerFree())
                yield return null;
            if (Blocked(out string why))
            {
                o.Fail(why);
                yield break;
            }
            if (toolIndex < 0 || toolIndex >= Player.Items.Count || Player.Items[toolIndex] is not Tool tool)
            {
                o.Fail("背包里没有这个工具");
                yield break;
            }
            if (ProtectedToolTarget(Loc, target, tool) is string protectedTarget)
            {
                o.Fail(protectedTarget);
                yield break;
            }
            if (tool is Axe or Pickaxe or Hoe or WateringCan)
            {
                float cost = tool is WateringCan && Loc.CanRefillWateringCanOnTile(target.X, target.Y)
                    ? 0f : ClearingToolCost(tool, Math.Min(power, tool.UpgradeLevel));
                if (cost > 0f && Player.Stamina - cost < ClearingStaminaReserve)
                {
                    o.Fail("本次工具动作会让体力低于约 10 点，先吃东西或者收工睡觉");
                    yield break;
                }
            }

            Player.CurrentToolIndex = toolIndex;
            Face(target);
            Player.lastClick = new Vector2(target.X * 64 + 32, target.Y * 64 + 32);

            if (tool is MeleeWeapon safeScythe && safeScythe.isScythe() && HasProtectedTreeNear(Loc, target))
            {
                // 镰刀原版会扫到相邻资产；附近只分派目标格的原版命中回调。
                CutFieldTile(Loc, target, safeScythe);
                foreach (var tick in WaitTicks(6))
                    yield return tick;
                o.Succeed();
                yield break;
            }

            if (tool is MeleeWeapon weapon)
            {
                // 和游戏里左键挥武器的流程一致
                Player.completelyStopAnimatingOrDoingAction();
                Player.CanMove = false;
                Player.UsingTool = true;
                Player.canReleaseTool = true;
                weapon.setFarmerAnimating(Player);
            }
            else
            {
                Player.toolPower.Value = 0;
                Player.toolHold.Value = 0;
                Player.BeginUsingTool();
            }
            yield return null;
            yield return null;

            // 升级过的工具会进入“蓄力”状态，等待松开按键。玩家是按住不放一档一档蓄上去的，这里直接把档位设好再松开，
            // 效果一样：游戏松开时按 toolPower 算作用范围（Tool.tilesAffected）、扣对应的体力和水
            if (tool is not MeleeWeapon && Player.UsingTool && Player.canReleaseTool)
            {
                if (power > 0)
                    Player.toolPower.Value = Math.Min(power, tool.UpgradeLevel);
                Player.EndUsingTool();
            }

            for (int i = 0; i < 180 && (Player.UsingTool || Player.FarmerSprite.isUsingWeapon()); i++)
                yield return null;
            foreach (var _ in WaitTicks(4))
                yield return null;
            o.Succeed();
        }

        /// <summary>
        /// 站好、面朝 target 以后，升级过的锄头/水壶该蓄几档。游戏自己算每一档会作用到哪些格子（铜：前方一排 3 格，钢：5 格，
        /// 金：3x3，铱：6x3），这里挑“用得上的格子最多”的那一档；有一格是 harmful（比如会锄到不该开垦的地方）的档位不用。
        /// 只多照顾到一格以下就不蓄力（返回 0）。maxPower 用来限制水壶：蓄力浇水更费水。
        /// </summary>
        private int BestToolPower(Tool tool, Point target, Func<Point, bool> wanted, Func<Point, bool> harmful, int maxPower)
        {
            int best = 0, bestUseful = 1;
            for (int power = 1; power <= Math.Min(tool.UpgradeLevel, maxPower); power++)
            {
                List<Vector2> affected;
                try
                {
                    affected = reflection.GetMethod(tool, "tilesAffected").Invoke<List<Vector2>>(new Vector2(target.X, target.Y), power, Player);
                }
                catch
                {
                    break; // 游戏改了这个方法就老老实实一格一格来
                }
                var pts = affected.Select(v => new Point((int)v.X, (int)v.Y)).ToList();
                if (harmful != null && pts.Any(harmful))
                    continue;
                // 蓄 n 档费的体力（水壶还有水）是单下的 n+1 倍：有用的格子不到 n+1 个就比一格一格来更亏。
                // 按“每份体力浇/锄几格”挑，一样划算的挑档数高的（省时间）
                int useful = pts.Count(wanted);
                if (useful >= power + 1 && useful * (best + 1) >= bestUseful * (power + 1))
                {
                    best = power;
                    bestUseful = useful;
                }
            }
            return best;
        }

        internal static (int x1, int y1, int x2, int y2) ClipRect(int x1, int y1, int x2, int y2, int width, int height)
        {
            int ax = Math.Max(0, Math.Min(x1, x2)), bx = Math.Min(width - 1, Math.Max(x1, x2));
            int ay = Math.Max(0, Math.Min(y1, y2)), by = Math.Min(height - 1, Math.Max(y1, y2));
            return (ax, ay, bx, by);
        }

        internal static List<Point> OrderTillTargets(IEnumerable<Point> tillable, Point playerTile, HashSet<Point> sprinklerCovered, int cap)
            => SelectTillTargets(tillable, playerTile, sprinklerCovered, cap, restrictToSprinkler: false);

        internal static List<Point> SelectTillTargets(IEnumerable<Point> tillable, Point playerTile, HashSet<Point> sprinklerCovered, int cap, bool restrictToSprinkler)
        {
            var all = tillable.Distinct().ToList();
            if (sprinklerCovered == null || sprinklerCovered.Count == 0)
                return Util.NearestOrder(playerTile, all).Take(cap).ToList();
            var covered = all.Where(sprinklerCovered.Contains).ToList();
            if (restrictToSprinkler)
                return Util.NearestOrder(playerTile, covered).Take(cap).ToList();
            var rest = all.Where(p => !sprinklerCovered.Contains(p)).ToList();
            var result = Util.NearestOrder(playerTile, covered).Take(cap).ToList();
            if (result.Count < cap && rest.Count > 0)
            {
                var anchor = result.Count > 0 ? result[^1] : playerTile;
                result.AddRange(Util.NearestOrder(anchor, rest).Take(cap - result.Count));
            }
            return result;
        }

        /// <summary>按背包可种种子数与已有空耕地数限制开地格数：种子不够时不乱开一大片空地；背包没种子或 force=true 时不截断。</summary>
        internal static int CapTillCountBySeeds(int want, int inventorySeeds, int existingEmptyDirt, bool force)
        {
            if (force || inventorySeeds <= 0)
                return want;
            int need = Math.Max(0, inventorySeeds - Math.Max(0, existingEmptyDirt));
            return Math.Min(want, need);
        }

        /// <summary>有洒水器时播种优先只在洒水器覆盖范围内进行；不给矩形时绝不溢出到范围外，给了矩形但与洒水器重叠时也只种覆盖格。</summary>
        internal static (List<Point> tiles, int skippedOutsideSprinkler) FilterPlantTilesBySprinkler(
            IEnumerable<Point> plantable, HashSet<Point> sprinklerCovered, bool explicitRect)
        {
            var all = plantable.ToList();
            if (sprinklerCovered == null || sprinklerCovered.Count == 0)
                return (all, 0);
            var inside = all.Where(sprinklerCovered.Contains).ToList();
            int outsideCount = all.Count - inside.Count;
            if (inside.Count > 0)
                return (inside, outsideCount);
            return explicitRect ? (all, 0) : (new List<Point>(), outsideCount);
        }

        internal static string FormatTillFailure(int emptyDirt, int deadCrops, int growingCrops, int clutter, int obstacles, int notDiggable, int blocked)
        {
            var parts = new List<string>();
            if (emptyDirt > 0)
                parts.Add($"{emptyDirt} 格已经耕过且空着（不用再锄）");
            if (deadCrops > 0)
                parts.Add($"{deadCrops} 格有枯死作物");
            if (growingCrops > 0)
                parts.Add($"{growingCrops} 格已经种着作物");
            if (clutter > 0)
                parts.Add($"{clutter} 格有杂草、石头、树枝或长草");
            if (obstacles > 0)
                parts.Add($"{obstacles} 格是大树、大树桩或大石头");
            if (notDiggable > 0)
                parts.Add($"{notDiggable} 格是不能开垦的地面（路、水、建筑、地图外）");
            if (blocked > 0)
                parts.Add($"{blocked} 格被挡住走不过去");
            string next;
            if (emptyDirt > 0)
                next = "下一步：直接用 plant_seeds 播种" + (deadCrops > 0 ? "（枯死作物占的格先 clear_area 清掉再种）" : "");
            else if (deadCrops > 0)
                next = "下一步：先用 clear_area 清掉枯死作物，清完就是空耕地，可直接 plant_seeds";
            else if (clutter > 0)
                next = "下一步：先用 clear_area 清理杂物后再 till_area";
            else if (obstacles > 0)
                next = "下一步：砍普通树用 fell_trees 明确圈定矩形（会连树桩清完，保留保护树和果树；大树桩大石头需升级斧镐），或另挑空地 till_area";
            else
                next = "下一步：换一片可开垦的泥土地（或扩大 x1,y1,x2,y2 范围）再 till_area";
            return string.Join("，", parts) + "；" + next;
        }

        /// <summary>till_area 一格都开不了时，数一数区域里都是些什么格子，告诉 AI 下一步该干什么。</summary>
        private static string WhyNotTillable(GameLocation loc, IEnumerable<Point> scope, bool force)
        {
            int emptyDirt = 0, deadCrops = 0, growingCrops = 0, clutter = 0, obstacles = 0, notDiggable = 0, blocked = 0;
            foreach (var p in scope)
            {
                var v = new Vector2(p.X, p.Y);
                if (!loc.isTileOnMap(p.X, p.Y) || loc.doesTileHaveProperty(p.X, p.Y, "Diggable", "Back") == null)
                    notDiggable++;
                else if (loc.terrainFeatures.TryGetValue(v, out var tf) && tf is HoeDirt hd)
                {
                    if (hd.crop == null)
                        emptyDirt++;
                    else if (hd.crop.dead.Value)
                        deadCrops++;
                    else
                        growingCrops++;
                }
                else if (FieldClutter(loc, p, force))
                    clutter++;
                else if (loc.Objects.ContainsKey(v) || loc.terrainFeatures.ContainsKey(v)
                    || loc.resourceClumps.Any(c => c.occupiesTile(p.X, p.Y))
                    || (loc.largeTerrainFeatures?.Any(f => f.getBoundingBox().Intersects(new Rectangle(p.X * 64, p.Y * 64, 64, 64))) ?? false))
                    obstacles++;
                else
                    blocked++;
            }
            return FormatTillFailure(emptyDirt, deadCrops, growingCrops, clutter, obstacles, notDiggable, blocked);
        }

        private static List<Point> RectTiles(int x1, int y1, int x2, int y2, int cap)
        {
            var list = new List<Point>();
            for (int y = Math.Min(y1, y2); y <= Math.Max(y1, y2); y++)
                for (int x = Math.Min(x1, x2); x <= Math.Max(x1, x2); x++)
                {
                    list.Add(new Point(x, y));
                    if (list.Count >= cap)
                        return list;
                }
            return list;
        }

        private static string TileName(Point p)
        {
            // 矿洞里目标刚被打碎/地图刚换层时偶尔读到一半是空的：读不到就当没有，调用方会写成“空地”
            try
            {
                var (_, name, _) = Observer.ClassifyFeature(Loc, new Vector2(p.X, p.Y));
                // 大树桩、大石头、空心原木占 2x2，只记在左上角：点到它的其他格也要认出来，不然会当成空地
                if (name == null && Loc.resourceClumps.FirstOrDefault(c => c.getBoundingBox().Contains(p.X * 64 + 32, p.Y * 64 + 32)) is { } clump)
                    name = Observer.ClumpName(clump);
                return name;
            }
            catch (NullReferenceException)
            {
                return null;
            }
        }

        // ───────────────────────── 移动 ─────────────────────────

        public IEnumerable<object> MoveTo(int x, int y)
        {
            var o = new Outcome();
            var target = new Point(x, y);
            string locName = Loc.NameOrUniqueName;
            if (!Loc.isTileOnMap(x, y))
            {
                // 地图大小一起报，免得 AI 拿别的地图的坐标再试
                string msg = $"({x},{y}) 不在当前地图内（{locName} 的地图大小是 {Pathfinder.MapWidth(Loc)}x{Pathfinder.MapHeight(Loc)}，x 是 0~{Pathfinder.MapWidth(Loc) - 1}，y 是 0~{Pathfinder.MapHeight(Loc) - 1}）";
                yield return ActionResult.Fail(msg + RepeatedFailureNote(locName, target));
                yield break;
            }
            var goals = Pathfinder.IsPassable(Loc, x, y)
                ? new List<Point> { target }
                : Pathfinder.NearestStandTiles(Loc, target, 2);
            if (goals.Count == 0)
            {
                // 目标和它周围 2 格都站不了：绕到哪都站不上去，只说挡着的是什么；能清的说怎么清，清不掉的直说先做别的
                yield return ActionResult.Fail(UnstandableTarget(Loc, target) + RepeatedFailureNote(locName, target));
                yield break;
            }
            foreach (var s in GoToAny(goals, o, $"({x},{y})"))
                yield return s;
            if (!o.Ok)
            {
                string msg = o.Message;
                // 真是被挡住了（不是被剧情、界面、门打断）才诊断：挡的是什么、往哪绕
                if (msg.Contains("被挡住了") || msg.Contains("被困住了"))
                {
                    var me0 = Player.TilePoint;
                    var (_, closest, _) = Pathfinder.Explore(Loc, me0, goals);
                    var goal = goals.OrderBy(g => Util.Manhattan(g, closest)).First();
                    msg += "。" + BlockDiagnosis(Loc, me0, closest, goal);
                }
                yield return ActionResult.Fail(msg + RepeatedFailureNote(locName, target));
                yield break;
            }
            MapInfo.ResetMoveFailures();
            var me = Player.TilePoint;
            yield return ActionResult.Success(me == target ? $"已到达 ({x},{y})" : $"目标格不可站立，已走到最近的 ({me.X},{me.Y})");
        }

        /// <summary>
        /// move_to 失败时记一笔：同一地点同一格连续第 2 次失败起，附上这张地图的出口摘要（最多 5 条，离玩家近的先），
        /// 让 AI 想想是不是该换地图走。只读。
        /// </summary>
        private static string RepeatedFailureNote(string locName, Point target)
        {
            int times = MapInfo.RecordMoveFailure(locName, target);
            if (times < 2 || Game1.currentLocation == null)
                return "";
            string exits = MapInfo.ExitSummary(Game1.currentLocation, Player.TilePoint, 5);
            return $"\n⚠ 这已经是第 {times} 次走不到 ({target.X},{target.Y}) 了，别再原样重试。"
                + (exits != null ? $"这张地图的出口（离你近的 {MapInfo.MaxEntriesPerSection} 条以内）：{exits}。要去别的地点用 travel_to；看全部用 map_info" : "这张地图上没有出口，用 map_info 看看地图");
        }

        public static GameLocation ResolveLocation(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;
            name = name.Trim();
            if (IsAiHomeAlias(name))
                return name.Trim() == "回家" ? ResolveSleepHome().house : ResolveAiHome().house;
            // 秘密森林的内部名是 Woods，AI 常写 SecretWoods
            if (name.Replace(" ", "").Replace("_", "") is var compact
                && (compact.Equals("SecretWoods", StringComparison.OrdinalIgnoreCase) || compact.Equals("SecretForest", StringComparison.OrdinalIgnoreCase) || compact is "秘密森林" or "秘密树林"))
                name = "Woods";
            var loc = Game1.getLocationFromName(name);
            if (loc != null)
                return loc;
            foreach (var l in Game1.locations)
            {
                if (l.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || l.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase))
                    return l;
            }
            return null;
        }

        /// <summary>平常的沙滩，或者夜市那几天顶替它的地图。</summary>
        /// <summary>夜市（冬 15-17）里才有的地方：美人鱼表演船、深海潜水艇。</summary>
        private static bool IsNightMarketVenue(string name) =>
            name != null && (name.Equals("MermaidHouse", StringComparison.OrdinalIgnoreCase) || name.Equals("Submarine", StringComparison.OrdinalIgnoreCase));

        private static bool IsNightMarketDay() => Utility.IsPassiveFestivalDay("NightMarket");

        private static bool IsBeach(string name) =>
            name != null && (name.Equals("Beach", StringComparison.OrdinalIgnoreCase) || name.Equals("BeachNightMarket", StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// travel_to 带坐标：先 TravelTo 到地点，再用 MoveTo 走到 (x,y)（不另写寻路）。location 不给就是当前地点，只走 MoveTo。
        /// 坐标是到达地点的格子坐标，和 get_state 里“你站在 (x,y)”同一套。
        /// </summary>
        /// <summary>姜岛西农场（IslandWest）的默认落点：姜岛农舍（74..80, 33..41）正前方、紧邻农田。</summary>
        internal static readonly Point IslandWestDefaultSpot = new(77, 42);

        public IEnumerable<object> TravelTo(string name, int? x, int? y, bool detour = false)
        {
            bool hasPoint = x.HasValue && y.HasValue;
            bool here = string.IsNullOrWhiteSpace(name);
            if (!hasPoint)
            {
                foreach (var s in TravelTo(name, detour, walkToDefaultSpot: true))
                    yield return s;
                yield break;
            }
            string arrived = null;
            if (!here)
            {
                ActionResult travel = null;
                foreach (var s in TravelTo(name, detour, walkToDefaultSpot: false))
                {
                    if (s is ActionResult r)
                    {
                        travel = r;
                        break;
                    }
                    yield return s;
                }
                if (travel is not { Ok: true })
                {
                    // 没到地点就不往下走了，原因原样交回去
                    yield return travel ?? ActionResult.Fail($"没能走到 {name}");
                    yield break;
                }
                arrived = StripResultPrefix(travel.Message);
            }
            ActionResult move = null;
            foreach (var s in MoveTo(x.Value, y.Value))
            {
                if (s is ActionResult r)
                {
                    move = r;
                    break;
                }
                yield return s;
            }
            string where = $"{Loc.NameOrUniqueName} ({x},{y})";
            if (move is not { Ok: true })
            {
                string why = StripResultPrefix(move?.Message ?? "没走到");
                yield return ActionResult.Fail(arrived != null
                    ? $"到了 {Loc.NameOrUniqueName}（{arrived}），但走不到 ({x},{y})：{why}"
                    : $"走不到 {where}：{why}");
                yield break;
            }
            yield return ActionResult.Success(arrived != null ? $"{arrived}；再走到 ({x},{y})：{StripResultPrefix(move.Message)}" : $"在 {Loc.NameOrUniqueName} 里{StripResultPrefix(move.Message)}");
        }

        public IEnumerable<object> TravelTo(string name, bool detour = false) => TravelTo(name, detour, walkToDefaultSpot: true);

        private IEnumerable<object> TravelTo(string name, bool detour, bool walkToDefaultSpot)
        {
            string tidyNote = null;
            LongTravelBagPlan bagPlan = LongTravelBagPlan.None;
            if (!Blocked(out _))
            {
                var targetLoc = IsAiHomeAlias(name)
                    ? (name.Trim() == "回家" ? ResolveSleepHome().house : ResolveAiHome().house)
                    : ResolveLocation(name);
                if (targetLoc != null)
                {
                    bagPlan = ClassifyLongTravelBagCheck(
                        Loc?.NameOrUniqueName,
                        Loc is MineShaft,
                        Loc is VolcanoDungeon or Caldera,
                        Loc is Desert or DesertFestival,
                        Loc?.InIslandContext() == true,
                        targetLoc.NameOrUniqueName,
                        targetLoc.InIslandContext(),
                        targetLoc is VolcanoDungeon or Caldera);
                    if (bagPlan is LongTravelBagPlan.AutoTidyMine or LongTravelBagPlan.AutoTidySkull or LongTravelBagPlan.AutoTidyVolcano
                        && Loc != null && Exits.PlanRoute(Loc, targetLoc.NameOrUniqueName) != null)
                    {
                        foreach (var s in TryAutoTidyBeforeMine(
                            skull: bagPlan == LongTravelBagPlan.AutoTidySkull,
                            volcano: bagPlan == LongTravelBagPlan.AutoTidyVolcano,
                            msg => tidyNote = msg,
                            remindIfNoChestRoom: true))
                            yield return s;
                        if (Blocked(out string afterTidyWhy))
                        {
                            yield return ActionResult.Fail(afterTidyWhy);
                            yield break;
                        }
                    }
                }
            }
            var o = new Outcome();
            foreach (var s in TravelInner(name, o, askBeforeDetour: !detour))
                yield return s;
            // 从岛南进入姜岛农场（IslandWest）默认落在东边入口 (106,40)，离农舍和农田很远：自动走到姜岛农舍前/农田边 (77,42)
            if (o.Ok && walkToDefaultSpot && Loc is IslandWest && !Game1.eventUp && Util.Manhattan(Player.TilePoint, IslandWestDefaultSpot) > 10)
            {
                var tBefore = Player.TilePoint;
                var landingGoals = Pathfinder.IsPassable(Loc, IslandWestDefaultSpot.X, IslandWestDefaultSpot.Y)
                    ? new List<Point> { IslandWestDefaultSpot }
                    : Pathfinder.NearestStandTiles(Loc, IslandWestDefaultSpot, 4);
                if (landingGoals.Count > 0)
                {
                    var lo = new Outcome();
                    foreach (var s in GoToAny(landingGoals, lo, "姜岛农舍前"))
                        yield return s;
                    if (lo.Ok)
                        o.Succeed(o.Message.Replace($"位置 ({tBefore.X},{tBefore.Y})", $"位置 ({Player.TilePoint.X},{Player.TilePoint.Y})") + "（已走到姜岛农舍前/农田边）");
                }
            }
            // 回到农场：背包快满或者战利品攒多了，顺手收进箱子（收了什么由 Tools 接在结果后面）
            int storedBefore = storedLootNotes.Count;
            if (o.Ok)
                foreach (var s in StoreLootHere(storedLootNotes))
                    yield return s;
            if (bagPlan == LongTravelBagPlan.ReturnHomeRemind && tidyNote == null && storedLootNotes.Count == storedBefore)
            {
                int freeNow = Player.freeSpotsInInventory();
                if (freeNow <= 2)
                    tidyNote = $"⚠ 背包只剩 {freeNow} 个空位，记得先 tidy_backpack 或 store_items 腾出空间";
            }
            string msg = o.Message;
            if (tidyNote != null)
                msg = string.IsNullOrEmpty(msg) ? tidyNote : msg + "。" + tidyNote;
            yield return o.Ok ? ActionResult.Success(msg) : ActionResult.Fail(msg);
        }

        /// <param name="askBeforeDetour">近路被挡时停下来让 AI 选开路还是绕路（travel_to 用）。默认直接绕：回家睡觉、去节日这些顺路的走法没工夫停下来选。</param>
        private IEnumerable<object> TravelInner(string name, Outcome o, bool exactName = false, bool askBeforeDetour = false, bool retreating = false)
        {
            horseNote = null;
            string homeNote = null;
            if (!exactName && IsAiHomeAlias(name))
            {
                var destination = name.Trim() == "回家" ? ResolveSleepHome() : ResolveAiHome();
                homeNote = destination.note;
                foreach (var s in TravelCore(destination.house.NameOrUniqueName, o, exactName: true, askBeforeDetour, retreating))
                    yield return s;
                if (!o.Ok && destination.configured && Game1.activeClickableMenu == null && !Game1.eventUp)
                {
                    homeNote = $"走不到设置的家 {destination.house.NameOrUniqueName}（{o.Message}），改回游戏登记的家";
                    foreach (var s in TravelCore(Utility.getHomeOfFarmer(Player).NameOrUniqueName, o, exactName: true, askBeforeDetour, retreating))
                        yield return s;
                }
            }
            else
                foreach (var s in TravelCore(name, o, exactName, askBeforeDetour, retreating))
                    yield return s;
            // 骑着马到了（或者半路停下）：先下马，不然接下来用工具、开箱子、捡东西都不行
            if (Player.isRidingHorse())
            {
                var t0 = Player.TilePoint;
                foreach (var s in Dismount())
                    yield return s;
                if (o.Ok)
                    o.Succeed(o.Message.Replace($"位置 ({t0.X},{t0.Y})", $"位置 ({Player.TilePoint.X},{Player.TilePoint.Y})") + "（骑马来的，马留在旁边）");
            }
            if (o.Ok && horseNote != null)
                o.Succeed(o.Message + horseNote);
            if (homeNote != null)
            {
                if (o.Ok)
                    o.Succeed(o.Message + "。" + homeNote);
                else
                    o.Fail(o.Message + "。" + homeNote);
            }
        }

        private IEnumerable<object> TravelCore(string name, Outcome o, bool exactName, bool askBeforeDetour, bool retreating = false)
        {
            // exactName：name 已经是游戏里的地点名（比如跟着主机进他的 FarmHouse），不要再换成自己的小屋
            var target = exactName ? Game1.getLocationFromName(name) : ResolveLocation(name);
            if (target == null)
            {
                o.Fail($"不认识地点“{name}”，请使用英文内部名，例如 Farm、FarmHouse、Town、SeedShop、Beach、Mountain、Forest、BusStop");
                yield break;
            }
            string targetName = target.NameOrUniqueName;
            if (target is DesertFestival && !Utility.IsPassiveFestivalDay("DesertFestival"))
            {
                o.Fail("今天没有沙漠节。要去普通沙漠用 travel_to Desert");
                yield break;
            }
            if (target is Cellar && IsVanillaCellarName(targetName) && !IsVanillaCellarUnlocked(targetName))
            {
                o.Fail($"地窖（{targetName}）尚未开通，需要先在罗宾处把房子升到 3 级（第三次升级，100000g）后才能进入。");
                yield break;
            }
            doorWaitNote = null;
            string packNote = LeaveFarmPackNote(target);
            // 地图上被石头、树挡住的出口：这次不走了，换一条路线（比如农场南门堵了就经过小镇去森林）
            var blockedExits = new HashSet<string>();
            var triedVolcanoSwitches = new HashSet<string>();
            string blockedWhy = null;
            for (int hop = 0; hop < 32; hop++)
            {
                // 节日开始后地图换成了临时地图，名字是 Temp 而不是节日所在的 Town/Forest/Beach。这时不能再按名字找路：
                // 临时地图也有出口，走出去节日还留在 Temp 上，eventUp 一直是 true，人就看不见、动不了了
                if (Game1.CurrentEvent is { isFestival: true })
                {
                    if (Knowledge.TodaysFestival() is { } today && today.Location.Equals(targetName, StringComparison.OrdinalIgnoreCase))
                        o.Succeed($"已到达 {targetName}，节日开始了");
                    else
                        o.Fail("正在参加节日，走不了。用 festival leave 离开节日后再去");
                    yield break;
                }
                if (targetName == "Desert" && Loc is DesertFestival)
                {
                    var t = Player.TilePoint;
                    o.Succeed($"已到达沙漠节 {Loc.NameOrUniqueName}，位置 ({t.X},{t.Y})。用 get_guide topic=沙漠节 看玩法");
                    yield break;
                }
                if (Loc.NameOrUniqueName.Equals(targetName, StringComparison.OrdinalIgnoreCase))
                {
                    // 到达时触发了剧情（比如第一次进矿洞马龙来打招呼）：人被剧情藏到地图外，坐标是 (-99,-99) 之类，别让 AI 以为到了就接着干活
                    if (Game1.eventUp && Game1.CurrentEvent is { isFestival: false })
                    {
                        o.Succeed($"已到达 {targetName}，但一进来就触发了剧情：用 dialogue 推进对话，或者 skip_event 跳过；剧情放完之前别做别的事");
                        yield break;
                    }
                    var t = Player.TilePoint;
                    o.Succeed($"已到达 {targetName}，位置 ({t.X},{t.Y})" + (blockedWhy != null ? "（近路被挡住了，绕路来的）" : "") + doorWaitNote
                        + (WormNote(Loc) is { } worms ? "。" + worms : "") + packNote
                        + (Loc.Name == "FarmCave" && FarmCaveHint() == null ? "。注意：现在山洞里没东西可收（水果没掉、蘑菇还没长好），别在这儿耗时间，直接回去干别的；以后状态里出现山洞提示再来" : ""));
                    yield break;
                }
                // 夜市（冬 15-17）那几天，游戏把去沙滩的人送到 BeachNightMarket 这张地图，名字不是 Beach 但就是沙滩
                if (IsBeach(Loc.Name) && IsBeach(targetName))
                {
                    var t = Player.TilePoint;
                    o.Succeed($"已到达 {targetName}，位置 ({t.X},{t.Y})（夜市这几天沙滩换成了夜市地图 {Loc.Name}，就是同一个沙滩；商店 17:00 开）");
                    yield break;
                }
                // 矿洞每层都是临时地图，地图上没有出口，只能从入口梯子出去
                if (Loc is MineShaft mine)
                {
                    foreach (var s in LeaveMine(mine, o, retreating))
                        yield return s;
                    if (!o.Ok)
                        yield break;
                    continue;
                }
                // 别的地图上通往沙滩的出口写的都是 Beach，所以要去夜市地图时也按 Beach 找路，到了再认。
                // 美人鱼船、潜水艇的门只在夜市地图上：没到夜市地图之前先去沙滩
                bool viaNightMarket = IsNightMarketVenue(targetName) && Loc is not BeachNightMarket;
                if (IsNightMarketVenue(targetName) && !IsNightMarketDay())
                {
                    o.Fail($"{targetName} 在夜市里（冬季 15-17 日晚上 17:00 起），今天没有夜市");
                    yield break;
                }
                // 节日当天：开始前节日地图在布置（游戏不让进，走到边上会被弹回来），开始后走进去会直接开始节日。
                // 不是去节日的话绕开那张地图（比如镇上布置复活节时，从农场北边经过山林去山上）
                var fest = Knowledge.TodaysFestival();
                bool festSetup = fest != null && Game1.timeOfDay < fest.Start;
                string avoidFest = fest != null && (festSetup || (fest.EnteringStartsFestival && !travelIntoFestival)) ? fest.Location : null;
                string routeTarget = target is DesertFestival ? "Desert" : IsBeach(targetName) || viaNightMarket ? "Beach" : targetName;
                if (festSetup && routeTarget.Equals(fest.Location, StringComparison.OrdinalIgnoreCase))
                {
                    o.Fail($"今天是{fest}，{fest.Location} 正在布置节日，{Util.TimeString(fest.Start)} 以前进不去。先做别的，到点再去（参加节日用 festival enter）");
                    yield break;
                }
                var route = Exits.PlanRoute(Loc, routeTarget, blockedExits, avoidFest);
                if ((route == null || route.Count == 0) && avoidFest != null && Exits.PlanRoute(Loc, routeTarget, blockedExits) is { Count: > 0 })
                {
                    o.Fail(festSetup
                        ? $"今天是{fest}，{fest.Location} 正在布置节日，{Util.TimeString(fest.Start)} 以前进不去，去 {targetName} 又只能经过那里。先做不经过 {fest.Location} 的事，{Util.TimeString(fest.Start)} 以后再去"
                        : $"今天是{fest}，现在进 {fest.Location} 会直接进入节日，去 {targetName} 又只能经过那里。想参加就用 festival enter；不参加就等到 {Util.TimeString(fest.End)} 以后再去，或者先做不经过 {fest.Location} 的事");
                    yield break;
                }
                if (route == null || route.Count == 0)
                {
                    if (Exits.BugLandBlockedReason(targetName, Player.mailReceived.Contains("krobusUnseal"), Player.hasQuest("28"), Player.hasRustyKey) is string sealReason)
                        o.Fail(sealReason);
                    else
                        o.Fail(blockedWhy != null
                            ? $"{blockedWhy}；试过的其他路线也走不通，先用 clear_area 清障或 travel_to 传 detour=true 绕路"
                            : $"找不到从 {Loc.NameOrUniqueName} 到 {targetName} 的路线，先 get_state 看当前位置和出口，或确认目的地是否已解锁");
                    yield break;
                }
                // 如果规划的路线要从 Forest 进 Woods，且该出口附近有大原木（602）挡着：
                // 先看有没有绕开该出口的替代路线（例如 SVE 的魔法树林/西森林），没有再提前提示需要钢斧
                if (FindBlockedWoodsLog(Loc, route, blockedExits, avoidFest, routeTarget) is { } logInfo)
                {
                    if (logInfo.altRoute != null)
                    {
                        blockedExits.Add(logInfo.blockedKey);
                        route = logInfo.altRoute;
                    }
                    else
                    {
                        int ax = (int)logInfo.log.Tile.X, ay = (int)logInfo.log.Tile.Y;
                        var axe = Player.Items.OfType<Axe>().FirstOrDefault();
                        string axeNote = axe == null ? "你背包里没有斧头"
                            : axe.UpgradeLevel >= 2 ? $"你的{axe.DisplayName}砍得动：先 travel_to Forest，再 use_tool tool=axe x={ax} y={ay} times=15（会自动走到旁边，砍掉了自动停）"
                            : $"你的{axe.DisplayName}砍不动，要先到铁匠铺把斧头升级成钢斧（upgrade_tool）";
                        o.Fail($"秘密森林入口被大原木挡着（Forest 的 ({ax},{ay})，占 2x2 格），需要钢斧或更好的斧头砍掉才能进。{axeNote}");
                        yield break;
                    }
                }
                // 节日进行中走进节日地图会直接开始节日：时间停住、普通动作都用不了，所以这里先拦下（目的地就是节日地图时）
                if (fest != null && fest.EnteringStartsFestival && !travelIntoFestival
                    && route.Any(e => e.Target.Equals(fest.Location, StringComparison.OrdinalIgnoreCase)))
                {
                    o.Fail($"今天是{fest}，现在进 {fest.Location} 会直接进入节日。想参加就用 festival enter；"
                        + $"不参加的话这条路线要经过 {fest.Location}，请等到 {Util.TimeString(fest.End)} 以后再去，或者先做不经过 {fest.Location} 的事");
                    yield break;
                }
                // 路线上有营业时间的门（铁匠铺、杂货店……）现在进不去就先别走：到了门口才发现关着是白跑一趟。
                // 快开门（两小时内）的照样出发，路上要花时间，到门口还没开就等一会儿（见 TakeExit）
                if (RouteDoorClosed(route) is string closed)
                {
                    o.Fail(closed);
                    yield break;
                }
                string exitFrom = Loc.NameOrUniqueName;
                // 马在附近、路又远就骑上（骑到门口，进门、坐车之前在 TakeExit 里下马）
                if (!retreating)
                    foreach (var s in MaybeMountHorse(route))
                        yield return s;
                // 这个出口是唯一的路（比如森林去秘密森林）：被新长出来的石头、树枝、杂草挡住时没法绕，就边走边清
                bool onlyRoute = Exits.PlanRoute(Loc, routeTarget,
                    new HashSet<string>(blockedExits) { Exits.ExitKey(exitFrom, route[0]) }, avoidFest) is not { Count: > 0 };
                foreach (var s in TakeExit(route[0], o, onlyRoute && !retreating, retreating))
                    yield return s;
                // 火山里被矮人机关门挡住（比如从火山口的捷径下来，第 0 层的门要踩旁边的开关才开）：踩亮走得到的开关，再走一次
                if (!retreating && !o.Ok && o.Message.StartsWith("找不到通往") && Loc is StardewValley.Locations.VolcanoDungeon vdTravel && !triedVolcanoSwitches.Contains(exitFrom))
                {
                    triedVolcanoSwitches.Add(exitFrom);
                    int pressed = 0;
                    foreach (var sw in VolcanoSwitches(vdTravel).ToList())
                    {
                        var swPath = Pathfinder.FindPath(vdTravel, Player.TilePoint, new[] { sw });
                        if (swPath == null)
                            continue;
                        var so = new Outcome();
                        foreach (var s in WalkPath(swPath, so))
                            yield return s;
                        if (so.Ok)
                            pressed++;
                    }
                    if (pressed > 0)
                    {
                        for (int t = 0; t < 300 && vdTravel.dwarfGates.Any(g => !g.opened.Value && g.switches.Values.All(v => v)); t++)
                            yield return null;
                        foreach (var s in WaitTicks(30))
                            yield return s;
                        o.Succeed();
                        continue;
                    }
                }
                if (!o.Ok && o.Message.StartsWith("找不到通往") && Loc.NameOrUniqueName == exitFrom)
                {
                    blockedExits.Add(Exits.ExitKey(exitFrom, route[0]));
                    blockedWhy = o.Message;
                    if (askBeforeDetour)
                    {
                        var other = Exits.PlanRoute(Loc, routeTarget, blockedExits, avoidFest);
                        o.Fail(blockedWhy + "。你来选：① 开路：用 clear_area 清掉挡路的东西（砍树砸石要花体力和时间，但这条路以后都能走）"
                            + (other is { Count: > 0 }
                                ? $"；② 绕路：travel_to 加 detour=true，这次经过 {string.Join("→", other.Select(e => e.Target))}（不花体力但路远，下次还得绕）。看看今天的体力和时间，这条路常走就开路"
                                : "。这里没有别的路线可以绕"));
                        yield break;
                    }
                    o.Succeed();
                    continue;
                }
                if (!o.Ok)
                    yield break;
            }
            o.Fail("路线太长，没有走到。可以先 travel_to 到中间地点再继续，或用 get_state 看当前位置");
        }

        /// <summary>
        /// 检查规划出的路线是否要从 Forest 走一个被 2x2 大原木（602）堵住的 Woods 出口。
        /// 如果存在绕开该出口的替代路线（例如 SVE 的西森林/魔法树林），返回 altRoute；否则返回大原木以给出钢斧提示。
        /// </summary>
        private static (ResourceClump log, string blockedKey, List<Exit> altRoute)? FindBlockedWoodsLog(
            GameLocation startLoc, List<Exit> route, ISet<string> blockedExits, string avoidFest, string routeTarget)
        {
            if (route == null || route.Count == 0)
                return null;
            string cur = startLoc.NameOrUniqueName;
            foreach (var step in route)
            {
                if (cur.Equals("Forest", StringComparison.OrdinalIgnoreCase)
                    && step.Target.Equals("Woods", StringComparison.OrdinalIgnoreCase)
                    && Game1.getLocationFromName("Forest") is { } forest)
                {
                    var bigLog = forest.resourceClumps.FirstOrDefault(c =>
                        c.parentSheetIndex.Value == 602
                        && Math.Abs(c.Tile.X - step.Tile.X) <= 5
                        && Math.Abs(c.Tile.Y - step.Tile.Y) <= 5);
                    if (bigLog != null)
                    {
                        string key = Exits.ExitKey(cur, step);
                        var nextBlocked = new HashSet<string>(blockedExits) { key };
                        var alt = Exits.PlanRoute(startLoc, routeTarget, nextBlocked, avoidFest);
                        return (bigLog, key, alt is { Count: > 0 } ? alt : null);
                    }
                }
                cur = step.Target;
            }
            return null;
        }

        /// <summary>这次 travel 在门口等开门花的时间，接在“已到达”后面。</summary>
        private string doorWaitNote;

        /// <summary>到门口最多等多久开门（游戏分钟）：出发前算上路上的时间，到了还要干等更久就先不出发。</summary>
        private const int DoorWaitMinutes = 30;

        /// <summary>路线上哪扇门今天进不去、或者还要很久才开：返回说明；都能进（或快开了）返回 null。</summary>
        private string RouteDoorClosed(List<Exit> route)
        {
            var from = Loc;
            for (int i = 0; i < route.Count; i++)
            {
                var e = route[i];
                string why = Exits.DoorClosedReason(from, e, out int opensAt);
                if (why != null)
                {
                    if (opensAt < 0)
                        return why + "。没有出发";
                    int minutes = Utility.CalculateMinutesBetweenTimes(Game1.timeOfDay, opensAt);
                    int walk = RouteMinutes(route, i);
                    if (minutes - walk > DoorWaitMinutes)
                        return $"{why}，还要 {minutes} 分钟才开，走过去大约 {walk} 分钟，到了还得在门口干等 {minutes - walk} 分钟，没有出发。"
                            + $"先干别的，{Util.TimeString(Utility.ModifyTime(opensAt, -(walk + 10)))} 左右再出发";
                }
                from = Game1.getLocationFromName(e.Target);
                if (from == null)
                    break;
            }
            return null;
        }

        /// <summary>走到这一层的入口梯子，选“离开矿井”（回到矿洞入口或骷髅洞穴入口）。</summary>
        private IEnumerable<object> LeaveMine(MineShaft mine, Outcome o, bool retreating = false)
        {
            var below = mine.tileBeneathLadder;
            var ladder = new Point((int)below.X, (int)below.Y - 1);
            foreach (var s in GoAdjacent(ladder, o, retreating: retreating))
                yield return s;
            if (!o.Ok)
            {
                o.Fail($"走不到矿洞第 {mine.mineLevel} 层的出口梯子 ({ladder.X},{ladder.Y})：{o.Message}。先用 fight 清怪或 use_tool 敲开挡路石头，再 travel_to 出去");
                yield break;
            }
            mine.checkAction(new xLocation(ladder.X, ladder.Y), Game1.viewport, Player);
            foreach (var s in WaitTicks(10))
                yield return s;
            int leave = Game1.activeClickableMenu is DialogueBox { isQuestion: true } db
                ? Array.FindIndex(db.responses, r => r.responseKey == "Leave") : -1;
            if (leave < 0)
            {
                o.Fail($"矿洞第 {mine.mineLevel} 层的出口梯子 ({ladder.X},{ladder.Y}) 没有反应。当前界面：{observer.DescribeMenu()}");
                yield break;
            }
            foreach (var s in Dialogue(leave))
                if (s is not ActionResult)
                    yield return s;
            for (int t = 0; t < 600 && Loc is MineShaft; t++)
                yield return null;
            foreach (var s in WaitSceneSettled())
                yield return s;
            if (Loc is MineShaft)
                o.Fail("选了离开矿井，但是没有出去");
            else
                o.Succeed();
        }

        /// <param name="clearIfBlocked">没有别的路线时：普通寻路走不到出口，就清掉路上的石头、树枝、杂草再走（树、大石头不清）。</param>
        private IEnumerable<object> TakeExit(Exit e, Outcome o, bool clearIfBlocked = false, bool retreating = false)
        {
            var from = Loc;
            switch (e.Kind)
            {
                case ExitKind.Warp:
                {
                    var tile = e.Tile;
                    bool onMap = Loc.isTileOnMap(tile.X, tile.Y);
                    var clamped = new Point(
                        Math.Clamp(tile.X, 0, Math.Max(0, Pathfinder.MapWidth(Loc) - 1)),
                        Math.Clamp(tile.Y, 0, Math.Max(0, Pathfinder.MapHeight(Loc) - 1)));
                    // 出口本身被地图专有路障（乌龟、滑坡、洞口巨石、铁路路障等）封住：绝不用传送兜底穿过去
                    if (Pathfinder.IsBlockedByLocationSpecial(Loc, Pathfinder.FarmerTileBox(clamped.X, clamped.Y)))
                    {
                        o.Fail($"去 {e.Target} 的出口 ({tile.X},{tile.Y}) 被地图路障挡住了，尚未解锁");
                        yield break;
                    }
                    var goals = onMap && Pathfinder.IsPassable(Loc, tile.X, tile.Y)
                        ? new List<Point> { tile }
                        : Pathfinder.NearestStandTiles(Loc, clamped, onMap ? 1 : 2);
                    if (goals.Count == 0)
                    {
                        o.Fail($"找不到通往去 {e.Target} 的出口的路（出口 ({tile.X},{tile.Y}) 附近不可通行）。先用 clear_area 清开挡路障碍，或 travel_to 传 detour=true 绕路");
                        yield break;
                    }
                    foreach (var s in GoToAny(goals, o, $"去 {e.Target} 的出口", retreating))
                        yield return s;
                    if (!retreating && !o.Ok && (clearIfBlocked || from is VolcanoDungeon) && o.Message.StartsWith("找不到通往") && Loc == from)
                    {
                        string why = o.Message;
                        var cleared = new Outcome();
                        foreach (var s in GoToAnyClearing(goals, cleared, $"去 {e.Target} 的出口"))
                            yield return s;
                        if (cleared.Ok)
                            o.Succeed();
                        else
                            // 保留“找不到通往”开头，TravelCore 照旧按被挡处理（列出挡路的东西、让 AI 选）
                            o.Fail(from is VolcanoDungeon
                                ? $"{why}；试过清路也过不去（{cleared.Message}）"
                                : $"{why}；这是唯一的路，试过边走边清石头、树枝、杂草也过不去（{cleared.Message}），挡路的可能是树或大石头，要用斧头/镐子 clear_area 清掉");
                    }
                    if (!o.Ok && (Game1.currentLocation != from || Game1.isWarping || Game1.locationRequest != null))
                    {
                        // 踩到 TouchAction Warp / MagicWarp / LoadMap（如 SVE 城镇→蓝月葡萄园）时，最后一步踏上出口格就会立即传送，
                        // WalkPath 因此报“移动途中地点发生了变化”；只要确实正在切图或已经切到目标地图，就算成功触发出口
                        string nowLoc = Game1.currentLocation?.NameOrUniqueName;
                        bool arrivedOrWarping = Game1.isWarping || Game1.locationRequest != null
                            || (nowLoc != null && (nowLoc.Equals(e.Target, StringComparison.OrdinalIgnoreCase)
                                || (IsBeach(e.Target) && IsBeach(nowLoc))));
                        if (arrivedOrWarping)
                            o.Succeed();
                    }
                    if (!o.Ok)
                        yield break;
                    if (e.IsTouch)
                    {
                        // 踩上去游戏会自己传送，给它一点时间，避免重复传送
                        for (int i = 0; i < 40 && Game1.currentLocation == from && !Game1.isWarping && Game1.locationRequest == null; i++)
                            yield return null;
                    }
                    if (Game1.currentLocation == from && !Game1.isWarping && Game1.locationRequest == null && Game1.activeClickableMenu is not ReadyCheckDialog)
                    {
                        // 只有真的走到了出口格旁边、且出口未被地图专有路障封住时，才触发传送兜底，防止隔墙传送
                        var me = Player.TilePoint;
                        int cheb = Math.Max(Math.Abs(me.X - tile.X), Math.Abs(me.Y - tile.Y));
                        int maxDist = onMap ? 1 : 2;
                        if (cheb > maxDist || Pathfinder.IsBlockedByLocationSpecial(Loc, Pathfinder.FarmerTileBox(clamped.X, clamped.Y)))
                        {
                            o.Fail($"走到了 ({me.X},{me.Y})，仍够不到去 {e.Target} 的出口 ({tile.X},{tile.Y})，不能穿过去。先用 clear_area 清开挡路障碍再重试");
                            yield break;
                        }
                        Game1.warpFarmer(e.Target, e.TargetTile.X, e.TargetTile.Y, Player.FacingDirection);
                    }
                    break;
                }
                case ExitKind.Door:
                {
                    foreach (var s in GoAdjacent(e.Tile, o, new Point(e.Tile.X, e.Tile.Y + 1), retreating))
                        yield return s;
                    if (!o.Ok)
                        yield break;
                    // 到门口还没开门、但快开了：在门口等着，开门就进
                    if (Exits.DoorClosedReason(Loc, e, out int opensAt) is string closed)
                    {
                        int minutes = opensAt < 0 ? -1 : Utility.CalculateMinutesBetweenTimes(Game1.timeOfDay, opensAt);
                        if (minutes < 0 || minutes > DoorWaitMinutes)
                        {
                            o.Fail(closed);
                            yield break;
                        }
                        int startTime = Game1.timeOfDay;
                        int closedDialogues = 0;
                        for (int t = 0; t < 60 * 600 && Game1.timeOfDay < opensAt; t++)
                        {
                            // 路过的村民搭话这类普通对话框：关掉接着等（最多 3 次）；剧情、要选答案的问题才停下交给 AI
                            if (!Game1.eventUp && Game1.activeClickableMenu is DialogueBox { isQuestion: false } chat && closedDialogues < 3)
                            {
                                chat.exitThisMenu(false);
                                closedDialogues++;
                                continue;
                            }
                            if ((Game1.eventUp && Game1.CurrentEvent != null) || Game1.activeClickableMenu != null)
                            {
                                o.Fail($"在 {e.Target} 门口等开门时被打断了（现在 {Util.TimeString(Game1.timeOfDay)}，{Util.TimeString(opensAt)} 开门）：出现了剧情或界面，先处理它" + MenuNote());
                                yield break;
                            }
                            yield return null;
                        }
                        doorWaitNote = $"（到门口还没开门，等了 {Utility.CalculateMinutesBetweenTimes(startTime, Game1.timeOfDay)} 分钟）";
                    }
                    foreach (var s in Dismount())
                        yield return s;
                    Face(e.Tile);
                    bool hadOpenedSewer = Player.mailReceived.Contains("OpenedSewer");
                    TriggerDoorExit(Loc, e);
                    if (IsFirstTimeSewerUnlock(e.Kind, e.Target, hadOpenedSewer, Player.mailReceived.Contains("OpenedSewer")))
                    {
                        if (Game1.activeClickableMenu is DialogueBox sewerDb)
                            sewerDb.closeDialogue();
                        TriggerDoorExit(Loc, e);
                    }
                    break;
                }
                case ExitKind.BuildingDoor:
                {
                    foreach (var s in GoAdjacent(e.Tile, o, new Point(e.Tile.X, e.Tile.Y + 1), retreating))
                        yield return s;
                    if (!o.Ok)
                        yield break;
                    foreach (var s in Dismount())
                        yield return s;
                    Face(e.Tile);
                    if (!e.Building.doAction(new Vector2(e.Tile.X, e.Tile.Y), Player))
                        Loc.checkAction(new xLocation(e.Tile.X, e.Tile.Y), Game1.viewport, Player);
                    break;
                }
                case ExitKind.Bus:
                {
                    // 售票机 / 沙漠里的巴士：交互后问“要不要坐车”，选“是”以后人自己走上车，巴士开走再换地图
                    if (e.IsTouch)
                    {
                        foreach (var s in Dismount())
                            yield return s;
                        // 沙漠的巴士：踩到车门那格就弹出问题，走路会被这个界面打断，所以不看走路的结果，看问题出来没有
                        foreach (var s in GoToAny(new List<Point> { e.Tile }, o, $"去 {e.Target} 的{(Exits.IsBoat(e) ? "船" : "巴士")}", retreating))
                            yield return s;
                        if (!o.Ok && Game1.activeClickableMenu is not DialogueBox { isQuestion: true })
                            yield break;
                        o.Succeed();
                    }
                    else
                    {
                        foreach (var s in GoAdjacent(e.Tile, o, new Point(e.Tile.X, e.Tile.Y + 1), retreating))
                            yield return s;
                        if (!o.Ok)
                            yield break;
                        foreach (var s in Dismount())
                            yield return s;
                        Face(e.Tile);
                        Loc.checkAction(new xLocation(e.Tile.X, e.Tile.Y), Game1.viewport, Player);
                    }
                    foreach (var s in WaitTicks(10))
                        yield return s;
                    if (Game1.activeClickableMenu is DialogueBox { isQuestion: true } ask)
                    {
                        int yes = Array.FindIndex(ask.responses, r => r.responseKey == "Yes");
                        if (yes < 0)
                        {
                            o.Fail($"坐不了去 {e.Target} 的{(Exits.IsBoat(e) ? "船" : "巴士")}。当前界面：{observer.DescribeMenu()}");
                            yield break;
                        }
                        foreach (var s in Dialogue(yes))
                            if (s is not ActionResult)
                                yield return s;
                    }
                    break;
                }
                case ExitKind.Minecart:
                {
                    // 走到矿车旁边，直接按游戏选好目的地后的做法传送（跳过选站菜单；有票价就扣钱）
                    foreach (var s in GoAdjacent(e.Tile, o, new Point(e.Tile.X, e.Tile.Y + 1), retreating))
                        yield return s;
                    if (!o.Ok)
                        yield break;
                    foreach (var s in Dismount())
                        yield return s;
                    if (!Exits.MinecartUsable(Loc, e))
                    {
                        o.Fail($"坐不了去 {e.Target} 的矿车（没开通或钱不够）");
                        yield break;
                    }
                    Face(e.Tile);
                    if (e.Minecart.Price > 0)
                        Player.Money -= e.Minecart.Price;
                    Loc.MinecartWarp(e.Minecart);
                    break;
                }
            }
            // 巴士要等人走上车、开出画面才换地图，比走门慢得多
            int waitTicks = Exits.IsBoat(e) ? 4800 : e.Kind == ExitKind.Bus ? 2400 : 600;

            // 联机时走进节日地图不会马上传送：游戏先等所有玩家都到（确认后才传送）
            if (Game1.activeClickableMenu is ReadyCheckDialog ready)
            {
                foreach (var s in WaitForPlayers(300))
                    yield return s;
                if (Game1.activeClickableMenu == ready)
                {
                    o.Fail($"等了 5 分钟，其他玩家还没到，已经在 {from.NameOrUniqueName} 门口停下。{ReadyCheckHint(ready)}");
                    yield break;
                }
            }

            // 等待场景切换完成。联机时农场工人进新地图要等主机发地图过来，已经开始传送（isWarping / locationRequest）就多等，最多 30 秒
            if (Context.IsMultiplayer && !Game1.IsMasterGame)
                waitTicks = Math.Max(waitTicks, 30 * 60);
            for (int i = 0; i < waitTicks; i++)
            {
                yield return null;
                if (Game1.currentLocation != from && !Game1.isWarping && !Game1.fadeToBlack && Game1.locationRequest == null)
                {
                    foreach (var s in WaitTicks(10))
                        yield return s;
                    // 到站后巴士还要开进来、人下车，这段时间动不了
                    if (e.Kind == ExitKind.Bus)
                    {
                        for (int w = 0; w < 900 && (!Player.CanMove || Game1.freezeControls || Player.controller != null || Game1.globalFade || Game1.fadeToBlack); w++)
                            yield return null;
                        foreach (var s in WaitTicks(20))
                            yield return s;
                    }
                    o.Succeed();
                    yield break;
                }
                if (Game1.activeClickableMenu is DialogueBox db && Game1.currentLocation == from)
                {
                    string text = db.getCurrentString();
                    db.closeDialogue();
                    o.Fail(Exits.IsBoat(e)
                        ? $"坐不了去 {e.Target} 的船：{text}（去姜岛的船票 1000g；船要先用 repair_boat 修好）"
                        : e.Kind == ExitKind.Bus
                        ? $"坐不了去 {e.Target} 的巴士：{text}（去沙漠要 500g 车票，帕姆在巴士站台时才发车，大约 10:00-17:00）"
                        : $"进不去 {e.Target}：{text}");
                    yield break;
                }
                // 门上贴的告示（比如威利的“钓鱼去也。明日归”）是信件样式的界面，不是对话框
                if (Game1.activeClickableMenu != null && Game1.currentLocation == from && !Game1.isWarping && i > 10)
                {
                    string text = observer.DescribeMenu().Trim();
                    Game1.activeClickableMenu.exitThisMenu(playSound: false);
                    o.Fail($"进不去 {e.Target}，门口弹出了：{text}。按提示处理后再重试");
                    yield break;
                }
            }
            o.Fail($"没能进入 {e.Target}（门可能锁着或者还没开门）。用 get_state 看时间和门口情况，或 wait 等开门后再试");
        }

        /// <summary>
        /// 是否直接走 GameLocation.performAction 触发门类出口，绕开 GameLocation.checkAction 里对门正南格 (x, y+1)
        /// 上 NPC/马 的优先拦截（骑马到门口下马后马正好停在 (x, y+1)，checkAction 会触发 horse.checkAction 重新上马，
        /// 导致永远进不去铁匠铺/杂货店等门，且失败后再次下马留在门口形成死循环）。
        /// 法师塔未解锁（Forest.checkAction 拦截 901 号瓦片）与废墟 Joja 门（Town.checkAction 拦截 2000-2033）保留走 checkAction。
        /// </summary>
        internal static bool ShouldUsePerformActionForDoor(string action, bool isLockedWizardTower, bool isDestroyedJojaDoor)
            => !string.IsNullOrEmpty(action) && !isLockedWizardTower && !isDestroyedJojaDoor;

        /// <summary>
        /// 第一次用生锈的钥匙开下水道井盖时（GameLocation.performAction 的 EnterSewer），
        /// 原版只弹提示框并加上 OpenedSewer 邮件、不传送；第二次触发才进入下水道。
        /// </summary>
        internal static bool IsFirstTimeSewerUnlock(ExitKind kind, string target, bool hadOpenedSewerBefore, bool hasOpenedSewerAfter)
            => kind == ExitKind.Door
               && string.Equals(target, "Sewer", StringComparison.OrdinalIgnoreCase)
               && !hadOpenedSewerBefore
               && hasOpenedSewerAfter;

        private static void TriggerDoorExit(GameLocation loc, Exit e)
        {
            var tile = new xLocation(e.Tile.X, e.Tile.Y);
            string action = loc.doesTileHaveProperty(e.Tile.X, e.Tile.Y, "Action", "Buildings");
            bool isLockedWizardTower = loc is Forest forest
                && forest.getTileIndexAt(tile, "Buildings", "outdoors") == 901
                && !Forest.isWizardHouseUnlocked();
            bool isDestroyedJojaDoor = loc is Town town
                && town.getTileIndexAt(tile, "Buildings", "Town") is 2000 or 2001 or 2032 or 2033;
            if (ShouldUsePerformActionForDoor(action, isLockedWizardTower, isDestroyedJojaDoor))
                loc.performAction(action, Player, tile);
            else
                loc.checkAction(tile, Game1.viewport, Player);
        }

        // ───────────────────────── 工具和交互 ─────────────────────────

        private static List<Point> ClumpTiles(ResourceClump clump)
        {
            int x0 = (int)clump.Tile.X, y0 = (int)clump.Tile.Y;
            int w = Math.Max(1, clump.width.Value), h = Math.Max(1, clump.height.Value);
            var tiles = new List<Point>(w * h);
            for (int dx = 0; dx < w; dx++)
                for (int dy = 0; dy < h; dy++)
                    tiles.Add(new Point(x0 + dx, y0 + dy));
            return tiles;
        }

        /// <summary>这把工具对这一格的东西完全没用时返回原因（只管斧头/镐子，拿不准的不拦）。</summary>
        private static string WrongTool(Tool tool, Point p)
        {
            if (tool is not (Axe or Pickaxe))
                return null;
            var px = new Point(p.X * 64 + 32, p.Y * 64 + 32);
            if (Loc.resourceClumps.FirstOrDefault(c => c is not GiantCrop && c.getBoundingBox().Contains(px)) is { } clump)
            {
                var (needAxe, level) = clump.parentSheetIndex.Value switch
                {
                    600 => (true, 1),
                    602 => (true, 2),
                    672 => (false, 2),
                    622 => (false, 3),
                    752 or 754 or 756 or 758 => (false, 0),
                    _ => (tool is Axe, -1)
                };
                if (level < 0)
                    return null;
                string name = Observer.ClumpName(clump);
                if (needAxe != tool is Axe)
                    return $"({p.X},{p.Y}) 是{name}，要用{(needAxe ? "斧头" : "镐子")}，{tool.DisplayName}没用";
                if (tool.UpgradeLevel < level)
                    return $"({p.X},{p.Y}) 是{name}，你的{tool.DisplayName}等级不够砍不动，先到铁匠铺升级（upgrade_tool）";
                return null;
            }
            var v = new Vector2(p.X, p.Y);
            var tileRect = new Rectangle(p.X * 64, p.Y * 64, 64, 64);
            if (!Loc.objects.ContainsKey(v) && Loc.largeTerrainFeatures.OfType<Bush>().FirstOrDefault(b => b.getBoundingBox().Intersects(tileRect)) is { } bush
                && !bush.isDestroyable())
                return $"({p.X},{p.Y}) 是灌木丛，游戏里这种灌木（农场外的大多数）什么工具都砍不掉。要拿灌木后面的东西就换个方向绕过去，interact 站斜角也能够到";
            if (Loc.objects.TryGetValue(v, out var obj))
            {
                if (tool is Axe && obj.IsBreakableStone())
                    return $"({p.X},{p.Y}) 是{obj.DisplayName}，要用镐子敲，斧头没用";
                if (tool is Pickaxe && obj.IsTwig())
                    return $"({p.X},{p.Y}) 是{obj.DisplayName}，要用斧头砍，镐子没用";
                return null;
            }
            if (tool is Pickaxe && Loc.terrainFeatures.TryGetValue(v, out var tf) && tf is Tree or FruitTree)
                return $"({p.X},{p.Y}) 是树，要用斧头砍，镐子没用";
            return null;
        }

        public IEnumerable<object> UseTool(string toolSpec, int x, int y, int times)
        {
            int idx = Util.FindToolIndex(toolSpec);
            if (idx < 0)
            {
                yield return ActionResult.Fail($"背包里没有工具“{toolSpec}”");
                yield break;
            }
            var target = new Point(x, y);
            var o = new Outcome();
            // 对着池塘中间灌水：那格四周全是水站不了人，改成去最近的岸边灌
            if (Player.Items[idx] is WateringCan && Loc.CanRefillWateringCanOnTile(x, y)
                && Pathfinder.AdjacentStandTiles(Loc, target).Count == 0)
            {
                foreach (var s in RefillWateringCan(idx, o))
                    yield return s;
                yield return o.Ok
                    ? ActionResult.Success($"({x},{y}) 在水中间够不着，{o.Message}")
                    : ActionResult.Fail(o.Message);
                yield break;
            }
            // 工具不对路（斧头砍石头、镐子敲树、斧头等级砍不动大原木）：挥多少下都没用，看着像对空气挥，先说清楚
            if (WrongTool(Player.Items[idx] as Tool, target) is { } wrong)
            {
                yield return ActionResult.Fail(wrong);
                yield break;
            }
            // 大树桩、大原木、大石头等占多格（2x2）：走到任意一格旁边都能砍/敲，避免只认左上角导致绕远或贴墙够不着
            var targetClump = Loc.resourceClumps.FirstOrDefault(c => (c.width.Value > 1 || c.height.Value > 1)
                && c.getBoundingBox().Contains(target.X * 64 + 32, target.Y * 64 + 32));
            if (targetClump != null)
            {
                var clumpTiles = ClumpTiles(targetClump);
                foreach (var s in GoAdjacentToAny(clumpTiles, o, $"({x},{y}) 旁边"))
                    yield return s;
                if (o.Ok)
                {
                    target = clumpTiles.OrderBy(p => Util.Manhattan(p, Player.TilePoint)).First();
                    Face(target);
                }
            }
            else
            {
                foreach (var s in GoAdjacent(target, o))
                    yield return s;
            }
            if (!o.Ok)
            {
                yield return ActionResult.Fail(o.Message);
                yield break;
            }
            string before = TileName(target);
            times = Math.Clamp(times, 1, 30);
            int used = 0;
            for (int i = 0; i < times; i++)
            {
                foreach (var s in UseToolOnce(idx, target, o))
                    yield return s;
                if (!o.Ok)
                    break;
                used++;
                // 目标已经被清除就不用再敲了
                if (before != null && TileName(target) != before)
                    break;
                // 斧头、镐子对着空地挥：挥一下就停，别白白耗体力
                if (before == null && Player.Items[idx] is Axe or Pickaxe)
                    break;
            }
            string after = TileName(target) ?? "空地";
            string msg = $"对 ({x},{y}) 使用 {Player.Items[idx]?.DisplayName} {used} 次，目标从“{before ?? "空地"}”变为“{after}”，剩余体力 {(int)Player.Stamina}";
            if (before == null && after == "空地" && Player.Items[idx] is Axe or Pickaxe)
                msg += "。这格是空的，没东西可砍/敲：先 get_state 看树、树桩、石头的准确坐标（树桩砍完就没了，不用再砍）";
            // 砍倒树/敲碎石头后把掉落物捡起来（树要倒地后才掉木头，多等一会儿）
            if (before != null && after != before && o.Ok && !Blocked(out _))
            {
                var pickup = new List<string>();
                // 树倒下时木头落在离树根最远 6 格外的地方（往哪边倒随机），所以树要把范围放大
                int r = before.Contains("树") ? 9 : 4;
                foreach (var s in CollectDebris(new Rectangle(x - r, y - r, r * 2 + 1, r * 2 + 1), pickup, before.Contains("树") ? 150 : 45))
                    yield return s;
                if (pickup.Count > 0)
                    msg += "；" + string.Join("；", pickup);
            }
            if (Player.Items[idx] is WateringCan && !Loc.CanRefillWateringCanOnTile(x, y)
                && !(Loc.terrainFeatures.TryGetValue(new Vector2(x, y), out var tf) && tf is HoeDirt))
                msg += "（这格既不是水面也不是耕地，水壶没起作用；灌水要对着水面格，浇水用 water_crops）";
            yield return o.Ok ? ActionResult.Success(msg) : ActionResult.Fail(msg + "；" + o.Message);
        }

        public IEnumerable<object> Interact(int? x, int? y, string npcName, string itemSpec, int times = 1, bool all = false, string machineSpec = null)
        {
            if (all || machineSpec != null)
            {
                if (!all || x.HasValue || y.HasValue || !string.IsNullOrWhiteSpace(npcName) || string.IsNullOrWhiteSpace(itemSpec) || times != 1)
                {
                    yield return ActionResult.Fail("批量投料需要 all=true 和 item，可选 machine；不要同时传坐标、npc 或多次交互");
                    yield break;
                }
                foreach (var step in LoadIdleMachines(itemSpec, machineSpec))
                    yield return step;
                yield break;
            }

            // 冒险家公会的 Gil 不在人物列表里，要点他坐的那几格
            if (IsGilName(npcName) && string.IsNullOrWhiteSpace(itemSpec))
            {
                foreach (var s in TalkToGil())
                    yield return s;
                yield break;
            }
            // 找人说话、背包里正好有要交给他的任务物品：直接交（空手说话游戏不会交任务，AI 常以为说话就能交）
            if (string.IsNullOrWhiteSpace(itemSpec) && x == null && y == null && !string.IsNullOrWhiteSpace(npcName)
                && FindVillager(npcName) is { } questNpc && !HasQuestReadyToTurnIn(questNpc))
            {
                int qi = -1;
                for (int i = 0; i < Player.Items.Count && qi < 0; i++)
                    if (Player.Items[i] is { } it && IsQuestDelivery(questNpc, it))
                        qi = i;
                if (qi >= 0)
                {
                    foreach (var s in DeliverQuestItem(questNpc, qi))
                        yield return s;
                    yield break;
                }
            }
            var o = new Outcome();
            NPC npc = null;
            if (!string.IsNullOrWhiteSpace(npcName))
            {
                npc = PickBestNpcMatch(Loc.characters, npcName);
                if (npc == null)
                {
                    // 不在这张地图：和 give_gift 一样先找到他在哪，再走过去
                    var villager = FindVillager(npcName);
                    var where = villager?.currentLocation;
                    if (villager == null || where == null)
                    {
                        yield return ActionResult.Fail($"找不到叫“{npcName}”的人（名字可以用中文或英文）");
                        yield break;
                    }
                    if (ModSupport.IsWarpRoom(where.NameOrUniqueName))
                    {
                        yield return ActionResult.Fail($"{villager.displayName} 这会儿还没在镇上出场（在后台等待区 {where.NameOrUniqueName}，进不去）。{NpcScheduleHint(villager)}");
                        yield break;
                    }
                    // 村民会走动：到了发现他已经走了，就再查一次他在哪、再追（最多 3 趟）
                    for (int attempt = 0; attempt < 3 && npc == null; attempt++)
                    {
                        where = villager.currentLocation;
                        if (where == null)
                            break;
                        if (Loc != where)
                        {
                            var go = new Outcome();
                            foreach (var s in TravelInner(where.NameOrUniqueName, go))
                                yield return s;
                            if (!go.Ok)
                            {
                                yield return ActionResult.Fail($"{villager.displayName} 现在在 {where.NameOrUniqueName}，走过去失败：{go.Message}。{NpcScheduleHint(villager)}");
                                yield break;
                            }
                        }
                        // 刚进新地图时村民列表还没刷新（联机时尤其慢）：先等几秒再找，找不到才算他走了再去追。
                        // 同时按名字找，不只比对象：联机时农场工人手里的那个 NPC 对象和地图里的可能不是同一个
                        for (int wait = 0; wait < 5 * 60; wait++)
                        {
                            npc = Loc.characters.FirstOrDefault(c => c == villager || c.Name == villager.Name);
                            if (npc != null)
                                break;
                            yield return null;
                        }
                    }
                    if (npc == null)
                    {
                        yield return ActionResult.Fail($"追了几趟，到了 {Loc.NameOrUniqueName}，但 {villager.displayName} 又走到别处了（现在在 {villager.currentLocation?.NameOrUniqueName ?? "路上"}）。{NpcScheduleHint(villager)}");
                        yield break;
                    }
                }
            }
            else if (x.HasValue != y.HasValue || (!x.HasValue && string.IsNullOrWhiteSpace(itemSpec)))
            {
                yield return ActionResult.Fail("需要一起提供 x,y、提供 npc 名字，或只给 item 自动找机器");
                yield break;
            }

            int itemIdx = -1;
            if (!string.IsNullOrWhiteSpace(itemSpec))
            {
                itemIdx = Util.FindItemIndex(itemSpec);
                if (itemIdx < 0)
                {
                    yield return ActionResult.Fail($"背包里没有“{itemSpec}”" + Util.NotFoundHint(itemSpec));
                    yield break;
                }
            }

            FarmMachine autoMachine = null;
            Item machineInput = null;
            if (npc == null && !x.HasValue && !y.HasValue)
            {
                if (Blocked(out string why))
                {
                    yield return ActionResult.Fail(why);
                    yield break;
                }
                machineInput = Player.Items[itemIdx];
                autoMachine = FindNearestAcceptingMachine(machineInput, out string reason);
                if (autoMachine == null)
                {
                    yield return ActionResult.Fail($"{reason}。用 list_machines 查看农场机器的位置和状态。");
                    yield break;
                }
                if (autoMachine.Location != Loc)
                {
                    var go = new Outcome();
                    foreach (var s in TravelInner(autoMachine.Location.NameOrUniqueName, go, exactName: true))
                        yield return s;
                    if (!go.Ok)
                    {
                        yield return ActionResult.Fail($"走不到 {autoMachine.Position} 的{autoMachine.Object.DisplayName}：{go.Message}。用 list_machines 查看其他位置。");
                        yield break;
                    }
                }
                x = autoMachine.Tile.X;
                y = autoMachine.Tile.Y;
            }

            // 在铁匠铺有升级完成的工具待领取时，interact 克林特直接走柜台领工具（铁匠铺柜台右侧能绕进去，不能只靠 FindPath==null 判断）
            if (npc != null && npc.Name == "Clint" && itemIdx < 0
                && Loc.NameOrUniqueName.Equals("Blacksmith", StringComparison.OrdinalIgnoreCase)
                && Player.toolBeingUpgraded.Value != null && Player.daysLeftForToolUpgrade.Value <= 0)
            {
                foreach (var s in UpgradeTool(null))
                    yield return s;
                yield break;
            }

            // 站在柜台后面的人（皮埃尔、格斯、克林特、冈瑟…）旁边没有能站的格子，或者能站的格子在柜台里面走不进去：
            // 和手动一样隔着柜台点柜台
            var npcStands = npc != null ? NpcStandTiles(npc.TilePoint) : null;
            if (npc != null && (npcStands.Count == 0 || Pathfinder.FindPath(Loc, Player.TilePoint, npcStands) == null))
            {
                var counters = CountersInFrontOf(npc.TilePoint);
                if (counters.Count > 0 && itemIdx >= 0)
                {
                    yield return ActionResult.Fail($"{npc.displayName} 在柜台后面，隔着柜台没法递东西；等他从柜台后面出来再送");
                    yield break;
                }
                if (counters.Count > 0)
                {
                    foreach (var s in GoToAny(counters.Keys, o, $"{npc.displayName} 的柜台前"))
                        yield return s;
                    if (!o.Ok)
                    {
                        yield return ActionResult.Fail(o.Message);
                        yield break;
                    }
                    var counter = counters[Player.TilePoint];
                    Face(counter);
                    var menuBefore = Game1.activeClickableMenu;
                    var claiming = Loc.doesTileHaveProperty(counter.X, counter.Y, "Action", "Buildings")?.Trim() == "Blacksmith"
                        && Player.daysLeftForToolUpgrade.Value <= 0 ? Player.toolBeingUpgraded.Value : null;
                    bool used = Loc.checkAction(new xLocation(counter.X, counter.Y), Game1.viewport, Player);
                    if (claiming != null && Player.toolBeingUpgraded.Value == null)
                    {
                        foreach (var s in WaitBlacksmithPickup(claiming))
                            yield return s;
                        yield return ActionResult.Success($"已取回 {claiming.DisplayName}");
                        yield break;
                    }
                    foreach (var s in WaitTicks(25))
                        yield return s;
                    string note = $"{npc.displayName} 在柜台后面，隔着柜台只能用柜台的功能；想聊天或送礼要等他从柜台后面出来";
                    if (Game1.activeClickableMenu != null && Game1.activeClickableMenu != menuBefore)
                        yield return ActionResult.Success($"{note}。点了柜台，打开了界面：\n{observer.DescribeMenu()}");
                    else
                        yield return ActionResult.Fail(used ? $"{note}（点了柜台但没有打开界面）" : $"{note}（柜台现在没反应）");
                    yield break;
                }
            }

            // NPC 会走动，最多追 4 次
            Point target = npc?.TilePoint ?? new Point(x.Value, y.Value);
            // 家具常常占好几格（电视 2x2），传的那一格四周可能都是墙：换成家具上旁边能站人、离得最近的一格
            if (npc == null && autoMachine == null)
            {
                var piece = Loc.furniture.FirstOrDefault(f => f.furniture_type.Value != 12 && f.GetBoundingBox().Contains(target.X * 64, target.Y * 64));
                if (piece != null)
                {
                    var bb = piece.GetBoundingBox();
                    var me = Player.TilePoint;
                    var tiles = new List<Point>();
                    for (int tx = bb.Left / 64; tx <= (bb.Right - 1) / 64; tx++)
                        for (int ty = bb.Top / 64; ty <= (bb.Bottom - 1) / 64; ty++)
                            tiles.Add(new Point(tx, ty));
                    var reachable = tiles.Where(t => Pathfinder.AdjacentStandTiles(Loc, t).Count > 0).OrderBy(t => Util.Manhattan(t, me)).ToList();
                    if (reachable.Count > 0 && !reachable.Contains(target))
                        target = reachable[0];
                }
            }
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (npc != null)
                    target = npc.TilePoint;
                if (Player.TilePoint == target && npc == null && autoMachine == null)
                    break;
                if (npc != null)
                {
                    if (NextTo(npc.TilePoint))
                        break;
                    var stands = NpcStandTiles(target);
                    if (stands.Count == 0)
                    {
                        yield return ActionResult.Fail($"{npc.displayName} 在 ({target.X},{target.Y})，四周（包括斜角）都没有能站的地方，等他走开再试");
                        yield break;
                    }
                    foreach (var s in GoToAny(stands, o, $"{npc.displayName} 旁边"))
                        yield return s;
                }
                else if (Loc.doesTileHaveProperty(target.X, target.Y, "Action", "Buildings")?.Trim() == "Blacksmith")
                {
                    var stands = CounterStandTiles(target, southOnly: true);
                    if (!(NextTo(target) && Player.TilePoint.Y > target.Y))
                    {
                        foreach (var s in GoToAny(stands, o, $"铁匠柜台 ({target.X},{target.Y})"))
                            yield return s;
                    }
                }
                else
                {
                    foreach (var s in GoAdjacent(target, o))
                        yield return s;
                    // 上下左右被灌木、栅栏堵死（比如任务要找的失物塞在灌木丛里）：游戏里站斜角也能伸手够到，换斜角试
                    if (!o.Ok && !Blocked(out _) && !NextTo(target))
                    {
                        var diag = new List<Point>();
                        foreach (var (dx, dy) in new[] { (1, 1), (1, -1), (-1, 1), (-1, -1) })
                            if (Pathfinder.IsPassable(Loc, target.X + dx, target.Y + dy))
                                diag.Add(new Point(target.X + dx, target.Y + dy));
                        if (diag.Count > 0)
                        {
                            var o2 = new Outcome();
                            foreach (var s in GoToAny(diag, o2, $"({target.X},{target.Y}) 斜角"))
                                yield return s;
                            if (o2.Ok)
                                o = o2;
                        }
                    }
                }
                if (!o.Ok)
                {
                    yield return ActionResult.Fail(o.Message);
                    yield break;
                }
                if (npc == null || NextTo(npc.TilePoint))
                    break;
            }
            if (npc != null)
            {
                target = npc.TilePoint;
                Face(target);
            }

            var v = new Vector2(target.X, target.Y);
            if (autoMachine != null)
            {
                // 路上联机队友可能用了或拆了机器，也可能挪了背包里的原料。用当前地图重新核对。
                if (Blocked(out string why))
                {
                    yield return ActionResult.Fail(why);
                    yield break;
                }
                itemIdx = Player.Items.IndexOf(machineInput);
                if (itemIdx < 0 || machineInput.Stack <= 0)
                {
                    yield return ActionResult.Fail($"到场后背包里找不到原来的“{itemSpec}”了");
                    yield break;
                }
                if (Loc.NameOrUniqueName != autoMachine.Location.NameOrUniqueName || !Loc.objects.TryGetValue(v, out var currentMachine)
                    || currentMachine.QualifiedItemId != autoMachine.Object.QualifiedItemId || GetFarmMachineData(currentMachine) is not { } data)
                {
                    yield return ActionResult.Fail($"到场后 {autoMachine.Position} 的机器已经换了或被搬走。用 list_machines 查看最新位置。");
                    yield break;
                }
                var arrived = new FarmMachine(Loc, target, currentMachine, data);
                if (arrived.State != MachineState.Idle)
                {
                    yield return ActionResult.Fail($"到场后 {autoMachine.Position} 的{currentMachine.DisplayName}已在加工或待收。用 list_machines 查看空闲机器。");
                    yield break;
                }
                if (!TryProbeMachine(arrived, machineInput, out _))
                {
                    yield return ActionResult.Fail($"到场后 {currentMachine.DisplayName}无法接收“{itemSpec}”，检查原料和辅料是否够。用 list_machines 查看其他机器。");
                    yield break;
                }
            }

            if (itemIdx >= 0)
                Player.CurrentToolIndex = itemIdx;
            else
                PutAwayHeldItem();

            var before = Game1.activeClickableMenu;
            var fromLoc = Loc;
            // 拿着东西点机器（熔炉放矿石、小桶放水果……）：记下机器和手里东西的样子，事后看到底放没放进去。
            // 游戏缺煤炭之类时只在屏幕上弹一句红字，checkAction 照样返回 true，不核对就会误报“成功”
            SObject machine = npc == null && itemIdx >= 0 && Loc.objects.TryGetValue(v, out var mo) && mo.bigCraftable.Value && mo.GetMachineData() != null ? mo : null;
            var heldBefore = machine?.heldObject.Value;
            var handBefore = Player.ActiveObject;
            int handStackBefore = handBefore?.Stack ?? 0;
            var hudBefore = Game1.hudMessages.Select(m => (m, m.timeLeft)).ToList();
            var claimingTool = npc == null && Loc.doesTileHaveProperty(target.X, target.Y, "Action", "Buildings")?.Trim() == "Blacksmith"
                && Player.daysLeftForToolUpgrade.Value <= 0 ? Player.toolBeingUpgraded.Value : null;
            // 开局礼物盒（Chest { giftbox = true }）：别人的开局礼物盒原版不让开，提前说明原因；自己的记住里面内容，打开后报出来
            Chest giftboxTarget = npc == null && autoMachine == null && Loc.Objects.TryGetValue(v, out var gbObj)
                && gbObj is Chest { giftbox.Value: true } gb ? gb : null;
            if (giftboxTarget != null && giftboxTarget.giftboxIsStarterGift.Value && Loc is FarmHouse gbHouse && !gbHouse.IsOwnedByCurrentPlayer)
            {
                string ownerName = gbHouse.owner?.Name ?? "其他玩家";
                string myHome = Utility.getHomeOfFarmer(Player)?.NameOrUniqueName ?? "FarmHouse";
                yield return ActionResult.Fail($"这是 {ownerName} 的开局礼物盒，原版游戏不允许别人打开。你自己的礼物盒在自己家（{myHome}）里，先 travel_to 回家再打开");
                yield break;
            }
            string giftboxItems = giftboxTarget != null
                ? string.Join("、", giftboxTarget.Items.Where(i => i != null).Select(i => $"{i.DisplayName}x{i.Stack}"))
                : null;
            bool ok;
            if (npc != null)
                ok = npc.checkAction(Player, Loc);
            else
            {
                var who = autoMachine == null ? Loc.isCharacterAtTile(v) : null;
                ok = who != null && who.checkAction(Player, Loc);
                // 游戏里家具只有按右键才打开（电视选台、坐椅子），左键是把桌上的东西拿走；
                // checkAction 认不出这是右键，所以家具在这里直接按右键处理
                var furniture = ok || autoMachine != null ? null : Loc.furniture.FirstOrDefault(f => f.furniture_type.Value != 12 && f.GetBoundingBox().Contains(target.X * 64, target.Y * 64));
                if (furniture != null)
                    ok = (Player.ActiveObject != null && furniture.performObjectDropInAction(Player.ActiveObject, false, Player)) || furniture.checkForAction(Player);
                if (!ok && furniture == null)
                    ok = Loc.checkAction(new xLocation(target.X, target.Y), Game1.viewport, Player);
                if (!ok && autoMachine == null && Loc.terrainFeatures.TryGetValue(v, out var tf))
                    ok = tf.performUseAction(v);
            }

            if (giftboxTarget != null)
            {
                // 礼物盒打开时会给玩家 1000ms freezePause 动画，等它放完再返回
                for (int t = 0; t < 75 && (Player.freezePause > 0 || Loc.Objects.ContainsKey(v)); t++)
                    yield return null;
                if (!Loc.Objects.ContainsKey(v))
                {
                    string gotText = string.IsNullOrEmpty(giftboxItems) ? "已打开" : $"获得：{giftboxItems}";
                    string menuNote = Game1.activeClickableMenu != null ? $"\n{observer.DescribeMenu()}" : "";
                    yield return ActionResult.Success($"打开了 ({target.X},{target.Y}) 的礼物盒，{gotText}{menuNote}");
                    yield break;
                }
            }

            if (claimingTool != null && Player.toolBeingUpgraded.Value == null)
            {
                foreach (var s in WaitBlacksmithPickup(claimingTool))
                    yield return s;
                yield return ActionResult.Success($"已取回 {claimingTool.DisplayName}");
                yield break;
            }

            foreach (var s in WaitTicks(npc is StardewValley.Characters.Raccoon ? 35 : 25))
                yield return s;

            if (npc == null && Game1.currentLocation == fromLoc && fromLoc is StardewValley.Locations.IslandWestCave1 cave)
            {
                for (int t = 0; t < 900 && Game1.currentLocation == cave && !cave.completed.Value
                    && cave.netPhase.Value is StardewValley.Locations.IslandWestCave1.PHASE_INTRO
                        or StardewValley.Locations.IslandWestCave1.PHASE_PLAY_SEQUENCE
                        or StardewValley.Locations.IslandWestCave1.PHASE_SUCCESSFUL_SEQUENCE; t++)
                {
                    if (Blocked(out _))
                        break;
                    yield return null;
                }
                if (cave.completed.Value || cave.netPhase.Value == StardewValley.Locations.IslandWestCave1.PHASE_OUTRO)
                {
                    for (int t = 0; t < 120 && Game1.currentLocation == cave && !cave.completed.Value; t++)
                        yield return null;
                    yield return ActionResult.Success("晶石洞谜题全部解开了！雕像前面掉了 3 颗金核桃（用 collect_walnuts 或过去捡起来）");
                    yield break;
                }
                if (cave.netPhase.Value == StardewValley.Locations.IslandWestCave1.PHASE_WAIT_FOR_PLAYER_INPUT)
                {
                    int round = Math.Max(1, cave.currentDifficulty.Value - 2);
                    yield return ActionResult.Success($"晶石洞第 {round} 轮闪光完毕，按顺序点击晶石：{FormatCrystalSequence(cave.currentCrystalSequence.ToList(), cave.currentCrystalSequenceIndex.Value)}（也可直接用 crystal_cave 自动解完）");
                    yield break;
                }
            }

            if (npc == null && Game1.currentLocation == fromLoc && fromLoc.Objects.TryGetValue(v, out var pedObj)
                && pedObj is StardewValley.Objects.ItemPedestal ped)
            {
                if (fromLoc is StardewValley.Locations.IslandShrine shrine && shrine.puzzleFinished.Value)
                {
                    yield return ActionResult.Success("宝石鸟祭坛谜题解开了！神龛前掉了 5 颗金核桃（用 collect_walnuts 或过去捡起来）");
                    yield break;
                }
                string heldText = ped.heldObject.Value != null ? ped.heldObject.Value.DisplayName : "空的";
                yield return ActionResult.Success($"({target.X},{target.Y}) 基座目前放着：{heldText}" + (ped.locked.Value ? "（已锁定）" : "（换宝石先不带物品 interact 取下再放，或直接用 gem_shrine）"));
                yield break;
            }

            if (npc == null && ok && Game1.currentLocation == fromLoc && fromLoc.Objects.TryGetValue(v, out var noteObj)
                && noteObj.QualifiedItemId is "(O)464" or "(O)463")
            {
                bool isFlute = noteObj.QualifiedItemId == "(O)464";
                int wanted = Math.Clamp(times, 1, isFlute ? 25 : 7);
                int done = 1;
                for (int c = 1; c < wanted; c++)
                {
                    if (Blocked(out _))
                        break;
                    noteObj.checkForAction(Player);
                    done++;
                    foreach (var s in WaitTicks(2))
                        yield return s;
                }
                if (isFlute)
                {
                    int pitch = ParseFlutePitch(noteObj);
                    yield return ActionResult.Success($"已调节 ({target.X},{target.Y}) 的长笛块（调了 {done} 下）：当前音高 {pitch}（第 {pitch / 100} 档，范围 0~24 档 / 0~2400；可传 times=N 连调 N 下）");
                }
                else
                {
                    int sound = ParseDrumSound(noteObj);
                    yield return ActionResult.Success($"已调节 ({target.X},{target.Y}) 的鼓块（调了 {done} 下）：当前音色 {sound}（0~6；可传 times=N 连调 N 下）");
                }
                yield break;
            }

            if (machine != null && Game1.activeClickableMenu == before && machine.heldObject.Value == heldBefore
                && Player.ActiveObject == handBefore && (handBefore?.Stack ?? 0) == handStackBefore)
            {
                // 新弹出的（或者被重新弹出、计时刷新了的）提示就是游戏给的原因
                var said = Game1.hudMessages.Where(m => !hudBefore.Any(b => b.m == m && b.timeLeft >= m.timeLeft))
                    .Select(m => m.message).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
                string reason = said.Count > 0 ? "游戏提示：" + string.Join("；", said)
                    : machine.heldObject.Value != null ? $"{machine.DisplayName}里已经在做{machine.heldObject.Value.DisplayName}了"
                    : $"{handBefore?.DisplayName ?? "这样东西"}不能放进{machine.DisplayName}，或者数量不够";
                yield return ActionResult.Fail($"{handBefore?.DisplayName} 没有放进 ({target.X},{target.Y}) 的{machine.DisplayName}：{reason}"
                    + (machine.QualifiedItemId == "(BC)13" ? "。熔炉要 5 个矿石（石英 1 个）+ 背包里 1 个煤炭" : ""));
                yield break;
            }

            if (machine != null && machine.heldObject.Value != null && machine.heldObject.Value != heldBefore)
                yield return ActionResult.Success($"把 {handBefore?.DisplayName} 放进了 ({target.X},{target.Y}) 的{machine.DisplayName}，正在做{machine.heldObject.Value.DisplayName}"
                    + (machine.MinutesUntilReady > 0 ? $"，约 {machine.MinutesUntilReady} 分钟（游戏时间）后好" : ""));
            else if (Game1.activeClickableMenu != null && Game1.activeClickableMenu != before)
                yield return ActionResult.Success("交互后打开了界面：\n" + observer.DescribeMenu());
            else if (Game1.currentLocation != fromLoc)
                yield return ActionResult.Success($"进入了 {Game1.currentLocation.NameOrUniqueName}");
            else if (ok)
                yield return ActionResult.Success($"与 ({target.X},{target.Y}) 交互成功");
            else if (npc != null && Player.friendshipData.TryGetValue(npc.Name, out var friend) && friend.TalkedToToday)
                yield return ActionResult.Fail($"{npc.displayName} 今天已经聊过了，没有新的话（每人每天只能聊一次；买东西用 open_shop，送礼用 give_gift）");
            else if (npc != null)
                yield return ActionResult.Fail($"{npc.displayName} 现在没有反应（可能在忙或者不想说话）");
            else
                yield return ActionResult.Fail($"({target.X},{target.Y}) " + WhyNothingHappened(target));
        }

        /// <summary>交互没反应时说清楚为什么：机器还在加工、机器空着、手里拿着干草但点的不是食槽……</summary>
        private static string WhyNothingHappened(Point target)
        {
            // 玩家的箱子游戏只认真的右键点击（Chest.checkForAction），interact 打不开：说清楚该用哪个工具，别说成“机器是空的”
            if (Loc.objects.TryGetValue(new Vector2(target.X, target.Y), out var chestObj) && chestObj is StardewValley.Objects.Chest { playerChest.Value: true } chest)
            {
                var items = chest.GetItemsForPlayer().Where(i => i != null).ToList();
                return $"是{chest.DisplayName}（{(items.Count == 0 ? "空的" : "里面有 " + string.Join("、", items.Take(8).Select(i => $"{i.DisplayName}x{i.Stack}")) + (items.Count > 8 ? " 等" : ""))}）："
                    + $"箱子不用 interact，取东西用 take_items（可以传 x={target.X} y={target.Y} 指定这个箱子），放东西用 store_items";
            }
            if (Loc.objects.TryGetValue(new Vector2(target.X, target.Y), out var obj) && obj.bigCraftable.Value)
            {
                if (obj.heldObject.Value != null && obj.MinutesUntilReady > 0)
                    return $"的{obj.DisplayName}还在加工{obj.heldObject.Value.DisplayName}，还要约 {obj.MinutesUntilReady} 分钟（游戏时间）";
                if (obj.heldObject.Value == null)
                    return $"的{obj.DisplayName}是空的：要放材料就用 interact 带上 item（比如熔炉放 5 个矿石，背包里还要有煤炭）";
            }
            if (Player.ActiveObject?.QualifiedItemId == "(O)178" && Loc is AnimalHouse)
            {
                var troughs = TroughTiles(Loc).Where(p => !Loc.objects.ContainsKey(new Vector2(p.X, p.Y))).ToList();
                return troughs.Count == 0
                    ? "不是空食槽，这里的食槽都放满了干草"
                    : $"不是食槽。这里的空食槽在：{string.Join("、", troughs.Select(p => $"({p.X},{p.Y})"))}（care_animals 会自动用背包里的干草放满）";
            }
            string here = WhatIsAt(target);
            string nearby = NearbyInteractables(target, 3);
            return (here != null ? $"是{here}，交互没有反应" : "没有可以交互的东西")
                + (nearby != null ? $"。附近 3 格内能交互的：{nearby}" : "。附近 3 格内也没有能交互的东西，get_state 的“附近物体”里有坐标");
        }

        /// <summary>center 周围 radius 格内能 interact 的东西：村民、机器和箱子、家具、地图上带动作的格子（门、告示、柜台）。</summary>
        private static string NearbyInteractables(Point center, int radius)
        {
            var found = new List<(int Dist, string Text)>();
            void Add(Point p, string name)
            {
                if (p != center && Math.Abs(p.X - center.X) <= radius && Math.Abs(p.Y - center.Y) <= radius)
                    found.Add((Util.Manhattan(p, center), $"{name}({p.X},{p.Y})"));
            }
            foreach (var c in Loc.characters.Where(c => c != null && !c.IsMonster && !c.IsInvisible))
                Add(c.TilePoint, c.displayName);
            foreach (var pair in Loc.objects.Pairs.Where(p => p.Value.bigCraftable.Value || p.Value.IsSpawnedObject))
                Add(new Point((int)pair.Key.X, (int)pair.Key.Y), pair.Value.DisplayName);
            foreach (var f in Loc.furniture.Where(f => f.furniture_type.Value != 12))
                Add(new Point((int)f.TileLocation.X, (int)f.TileLocation.Y), f.DisplayName);
            for (int x = center.X - radius; x <= center.X + radius; x++)
                for (int y = center.Y - radius; y <= center.Y + radius; y++)
                    if (Loc.isTileOnMap(x, y) && Loc.doesTileHaveProperty(x, y, "Action", "Buildings") is { } action)
                        Add(new Point(x, y), "地图动作 " + action.Split(' ')[0]);
            return found.Count == 0 ? null : string.Join("、", found.OrderBy(f => f.Dist).Take(6).Select(f => f.Text));
        }

        /// <summary>place_item 不给坐标：在玩家身边 8 格（3x3 去掉脚下）里找一格放。</summary>
        public IEnumerable<object> PlaceItem(string itemSpec, int? x, int? y, bool force = false, string near = null, string building = null)
        {
            if (building != null || (Loc is AnimalHouse && (IsHeaterName(itemSpec)
                || Util.FindItemIndex(itemSpec, i => i.QualifiedItemId == HeaterId) >= 0)))
            {
                if (near != null || x.HasValue != y.HasValue)
                {
                    yield return ActionResult.Fail("放取暖器请同时提供 x,y 或都省略，不用 near");
                    yield break;
                }
                foreach (var step in PlaceAnimalHeater(itemSpec, building, x.HasValue ? new Point(x.Value, y.Value) : null))
                    yield return step;
                yield break;
            }
            if (IsHeaterName(itemSpec))
            {
                int heaterIndex = FindHeaterIndex();
                if (heaterIndex < 0)
                {
                    yield return ActionResult.Fail(HeaterPurchaseHint);
                    yield break;
                }
                itemSpec = heaterIndex.ToString();
            }

            if (near != null)
            {
                foreach (var s in PlaceChestNear(itemSpec, near, x.HasValue || y.HasValue))
                    yield return s;
                yield break;
            }
            if (x.HasValue && y.HasValue)
            {
                foreach (var s in PlaceItem(itemSpec, x.Value, y.Value, force))
                    yield return s;
                yield break;
            }
            int idx = Util.FindItemIndex(itemSpec, i => i is SObject);
            if (idx < 0)
            {
                yield return ActionResult.Fail($"背包里没有可放置的“{itemSpec}”" + Util.NotFoundHint(itemSpec, i => i is SObject));
                yield break;
            }
            var me = Player.TilePoint;
            var spot = AutoPlaceSpot(Loc, Player.Items[idx], me, force, out string why);
            if (spot is not Point p)
            {
                yield return ActionResult.Fail($"你站在 ({me.X},{me.Y})，身边 8 格里没有能放 {Player.Items[idx].DisplayName} 的空位（{why}）。"
                    + "换个空旷的地方再放，或者给 x,y 指定位置");
                yield break;
            }
            string auto = $"没给坐标，在你身边 ({me.X},{me.Y}) 自动挑了 ({p.X},{p.Y})（你的{DirLabel(me, p)}边）";
            foreach (var s in PlaceItem(itemSpec, p.X, p.Y, force))
                yield return s is ActionResult { Ok: true } r ? ActionResult.Success(auto + "。" + StripResultPrefix(r.Message))
                    : s is ActionResult { Ok: false } f ? ActionResult.Fail(auto + "，但没放成：" + StripResultPrefix(f.Message))
                    : s;
        }

        /// <summary>去掉结果开头的“成功：”“失败：”，好拼进别的句子里；不是这两个开头的原样返回，别把正文砍掉。</summary>
        internal static string StripResultPrefix(string msg) =>
            msg != null && (msg.StartsWith("成功：") || msg.StartsWith("失败：")) ? msg.Substring(3) : msg ?? "";

        /// <summary>
        /// 身边 8 格的候选顺序：默认先上下左右（走一步就到、放完不用绕），再四个斜角；
        /// 放箱子且周围 3 格内已有箱子时，优先挑离已有箱子更近的格子（同距离仍先上下左右）。
        /// </summary>
        internal static IEnumerable<Point> OrderAutoPlaceCandidates(Point me, IEnumerable<Point> existingChests = null)
        {
            var offsets = Pathfinder.Dirs.Concat(new[] { new Point(1, -1), new Point(1, 1), new Point(-1, 1), new Point(-1, -1) });
            var tiles = offsets.Select(d => new Point(me.X + d.X, me.Y + d.Y)).ToList();
            var chests = existingChests?.ToList();
            if (chests is not { Count: > 0 })
                return tiles;
            return tiles.Select((t, i) =>
            {
                int dist = chests.Min(c => Math.Max(Math.Abs(c.X - t.X), Math.Abs(c.Y - t.Y)));
                return (t, priority: dist <= 3 ? dist : int.MaxValue, i);
            }).OrderBy(x => x.priority).ThenBy(x => x.i).Select(x => x.t);
        }

        /// <summary>
        /// 身边 8 格里离玩家最近、能放、不违反摆放规矩（force 时不管规矩）的格子；没有就返回 null，why 说一句原因。
        /// 判断和给了坐标时一样：先 PlaceableProblem（放不放得下），再 PlacementRuleProblem（合不合规矩）。
        /// </summary>
        private static Point? AutoPlaceSpot(GameLocation loc, Item item, Point me, bool force, out string why)
        {
            int occupied = 0, rejected = 0;
            string firstOccupied = null, firstProblem = null;
            var candidates = OrderAutoPlaceCandidates(me, IsChestItem(item) ? PlayerChests(loc).Select(c => c.tile) : null);
            foreach (var t in candidates)
            {
                // 放不下的先跳过：规矩那一步要算可达范围，比较慢
                if (PlaceableProblem(loc, item, t) is string full)
                {
                    occupied++;
                    firstOccupied ??= full;
                    continue;
                }
                if (PlacementRuleProblem(loc, item, t, force, out _) is string problem)
                {
                    rejected++;
                    firstProblem ??= problem;
                    continue;
                }
                why = null;
                return t;
            }
            why = rejected > 0 ? $"{occupied} 格放不下，{rejected} 格不合摆放规矩，比如：{firstProblem}"
                : $"8 格都放不下，比如：{firstOccupied}";
            return null;
        }

        private static string CropPlantingLocationProblem(GameLocation loc, string seedId, Point tile, bool isGardenPot = false)
        {
            if (!loc.isTileOnMap(tile.X, tile.Y))
                return $"({tile.X},{tile.Y}) 不在地图内";
            if (isGardenPot)
            {
                // 混合种子由原版交互随机决定作物，并在那时检查地点。
                if (seedId is "770" or "MixedFlowerSeeds")
                    return null;
                // HoeDirt.plant 容许室内盆栽种植，但仍检查作物自己的地点规则。
                bool indoors = !loc.IsOutdoors;
                if (!loc.CheckItemPlantRules(seedId, isGardenPot: true,
                    defaultAllowed: indoors || (loc.GetData()?.CanPlantHere ?? loc.IsFarm), out string potDenied))
                    return string.IsNullOrWhiteSpace(potDenied) ? "这里的花盆不能种这种庄稼" : potDenied;
                if (indoors)
                    return null;
            }
            if (loc.CanPlantSeedsHere(seedId, tile.X, tile.Y, isGardenPot, out string denied))
                return null;
            if (!string.IsNullOrWhiteSpace(denied))
                return denied;
            return loc is IslandWest ? "这格地不能种庄稼（姜岛西侧的沙滩和丛林不属于农田）" : "这里的地不能种这种庄稼";
        }

        private static string SoilPlantingProblem(GameLocation loc, Point tile, HoeDirt soil, string itemId, bool fertilizing,
            bool isGardenPot = false)
        {
            if (fertilizing)
            {
                if (soil.HasFertilizer())
                    return isGardenPot ? "这个花盆已施过肥" : "这格耕地已施过肥";
                return soil.CanApplyFertilizer(itemId) ? null : "这格的作物已发芽或不适合施这种肥料";
            }
            if (soil.crop != null)
                return isGardenPot ? "这个花盆里已有作物" : "这格耕地已有作物";
            return CropPlantingLocationProblem(loc, itemId, tile, isGardenPot);
        }

        private static string SoilTargetProblem(GameLocation loc, Point tile, string itemId, bool fertilizing, bool allowGardenPot)
        {
            if (!loc.isTileOnMap(tile.X, tile.Y))
                return $"({tile.X},{tile.Y}) 不在地图内";
            var v = new Vector2(tile.X, tile.Y);
            if (loc.Objects.TryGetValue(v, out var obj))
            {
                if (allowGardenPot && obj is IndoorPot pot)
                {
                    if (pot.bush.Value != null)
                        return "这个花盆里已有灌木";
                    if (pot.hoeDirt.Value is not HoeDirt potSoil)
                        return "这个花盆没有可用的盆土";
                    return SoilPlantingProblem(loc, tile, potSoil, itemId, fertilizing, isGardenPot: true);
                }
                return $"这格已有{obj.DisplayName}";
            }
            if (!loc.terrainFeatures.TryGetValue(v, out var tf) || tf is not HoeDirt soil)
                return "这格不是耕地（先用锄头锄地）";
            return SoilPlantingProblem(loc, tile, soil, itemId, fertilizing);
        }

        /// <summary>原版放置返回 true 也可能没有落种或施肥。先确认旧状态，再回读实际结果。</summary>
        internal static string TryPlaceOnSoil(GameLocation loc, Point tile, string itemId, bool fertilizing, Func<bool> place,
            bool allowGardenPot = false)
        {
            if (SoilTargetProblem(loc, tile, itemId, fertilizing, allowGardenPot) is string problem)
                return problem;
            place();
            if (loc.GetHoeDirtAtTile(tile.ToVector2()) is HoeDirt soil
                && (fertilizing ? soil.HasFertilizer() : soil.crop != null))
                return null;
            return fertilizing ? "肥料没有施上" : "种子没有种下（请确认种子当季、格子可用）";
        }

        private static bool PlaceSoilItem(GameLocation loc, Point tile, SObject item)
        {
            if (loc.Objects.TryGetValue(tile.ToVector2(), out var obj) && obj is IndoorPot pot)
            {
                // 手动向花盆放入种子或肥料走物品交互，普通放置只会尝试地面耕地。
                if (!pot.IsPlantableItem(item) || !pot.performObjectDropInAction(item, probe: false, Player, returnFalseIfItemConsumed: true))
                    return false;
                if (!Player.ignoreItemConsumptionThisFrame)
                    Player.reduceActiveItemByOne();
                return true;
            }
            return Utility.tryToPlaceItem(loc, item, tile.X * 64 + 32, tile.Y * 64 + 32);
        }

        /// <summary>种子、肥料：要放在耕地上。</summary>
        private static bool IsSeedLike(Item item) => item is SObject { Category: SObject.SeedsCategory or SObject.fertilizerCategory };

        private static bool IsSoilPlantingItem(SObject item) => IsSeedLike(item) && !item.isSapling();

        private static string SoilPlacementId(SObject item) =>
            item.Category == SObject.fertilizerCategory ? item.QualifiedItemId : item.ItemId;

        /// <summary>
        /// 这一格物理上放不放得下（不管规矩）。种子、肥料要没种东西、也没放东西的耕地；其他东西用游戏自己的
        /// Object.canBePlacedHere 判断（Utility.tryToPlaceItem 真正放的时候也用它），所以洒水器、稻草人放在空耕地上是可以的，
        /// 蟹笼要水面、采脂器要树。路过的村民、玩家不算挡着（放的时候他们多半已经走开了）。放得下返回 null。
        /// </summary>
        internal static string PlaceableProblem(GameLocation loc, Item item, Point t)
        {
            var v = new Vector2(t.X, t.Y);
            string name = item.DisplayName;
            if (!loc.isTileOnMap(t.X, t.Y))
                return $"({t.X},{t.Y}) 不在地图内";
            if (loc.Objects.TryGetValue(v, out var there))
                return $"({t.X},{t.Y}) 上已经有{there.DisplayName}";
            if (IsSeedLike(item))
            {
                if (!loc.terrainFeatures.TryGetValue(v, out var tf) || tf is not HoeDirt dirt)
                    return $"{name}要放在耕地上，({t.X},{t.Y}) 不是耕地（先用锄头锄地）";
                if (dirt.crop != null)
                    return $"({t.X},{t.Y}) 的耕地上已经种着东西，{name}要放在没种东西的耕地上";
                var material = (SObject)item;
                return IsSoilPlantingItem(material)
                    ? SoilPlantingProblem(loc, t, dirt, SoilPlacementId(material), item.Category == SObject.fertilizerCategory)
                    : null;
            }
            if (!item.isPlaceable())
                return $"{name}不能放在地上";
            // 家具的摆放规则游戏另有一套（占好几格、能贴墙），交给游戏自己放的时候判断
            if (item is StardewValley.Objects.Furniture)
                return loc.CanItemBePlacedHere(v) ? null : $"({t.X},{t.Y}) 被挡着，放不了{name}";
            const CollisionMask notPeople = CollisionMask.All & ~CollisionMask.Characters & ~CollisionMask.Farmers;
            if (!item.canBePlacedHere(loc, v, notPeople))
                return $"({t.X},{t.Y}) 放不了{name}（{Observer.ClassifyFeature(loc, v).name ?? (loc.isWaterTile(t.X, t.Y) ? "是水面" : "被挡着或者不是能放东西的地面")}）";
            return null;
        }

        /// <summary>
        /// 摆放规矩：机器箱子别压田、别堵门、别把路堵死；洒水器放在浇得到耕地的好位置。force 时只算洒水器能浇几格、不拦。
        /// 不合规矩返回给 AI 看的完整原因（带 force 提示），合规矩返回 null。
        /// </summary>
        private static string PlacementRuleProblem(GameLocation loc, Item item, Point t, bool force, out int sprinklerGain)
        {
            // 洒水器 force 时也算一遍，成功消息里的“能浇到 N 格”要准
            string badSpot = SprinklerProblem(loc, item, t, out sprinklerGain);
            if (force)
                return null;
            // 机器、箱子随手一放就会压在田里、堵在门口；集中放在一片
            if (PlacementProblem(loc, item, t) is string problem)
                return $"{problem}。{MachineAreaHint(loc, item)}。{ForceHint}";
            // 洒水器放歪了等于白放：浇不到耕地，或者田里有明显更好的位置时先拦下来，告诉她放哪
            if (badSpot != null)
            {
                // 种着作物的格子 force 也放不上去，不提 force
                bool onCrop = loc.terrainFeatures.TryGetValue(new Vector2(t.X, t.Y), out var under) && under is HoeDirt { crop: not null };
                return onCrop ? badSpot : $"{badSpot}。{ForceHint}";
            }
            return null;
        }

        /// <summary>相邻格在哪个方向：上/下/左/右，斜角写成“右上”这样。</summary>
        private static string DirLabel(Point from, Point to) =>
            (to.X > from.X ? "右" : to.X < from.X ? "左" : "") + (to.Y > from.Y ? "下" : to.Y < from.Y ? "上" : "");

        public IEnumerable<object> PlaceItem(string itemSpec, int x, int y, bool force = false, bool nearStorage = false)
        {
            int idx = Util.FindItemIndex(itemSpec, i => i is SObject);
            if (idx < 0)
            {
                yield return ActionResult.Fail($"背包里没有可放置的“{itemSpec}”" + Util.NotFoundHint(itemSpec, i => i is SObject));
                yield break;
            }
            // 手拿大箱子/大石箱对着已有箱子（或冰箱、收纳家具）放：走原地升级逻辑
            if (!nearStorage && IsBigChestItem(Player.Items[idx]))
            {
                var targetTile = new Point(x, y);
                bool isChestOrSpecial = Loc.Objects.TryGetValue(new Vector2(x, y), out var existingObj) && existingObj is Chest
                    || (Loc.GetFridge() != null && Loc.GetFridgePosition() is Point fp && (fp == targetTile || (fp.X == x && fp.Y - 1 == y)))
                    || Loc.furniture.Any(f => f is StorageFurniture && f.GetBoundingBox().Contains(x * 64 + 32, y * 64 + 32));
                if (isChestOrSpecial)
                {
                    foreach (var s in UpgradeChestAt(idx, x, y))
                        yield return s;
                    yield break;
                }
            }
            var target = new Point(x, y);
            var loc = Loc;
            var selected = (SObject)Player.Items[idx];
            bool soilPlacement = IsSoilPlantingItem(selected);
            bool fertilizing = selected.Category == SObject.fertilizerCategory;
            // 显式指定施肥位置时允许已有作物，自动找位仍只挑空耕地。
            string physicalProblem = soilPlacement ? SoilTargetProblem(loc, target, SoilPlacementId(selected), fertilizing, allowGardenPot: true)
                : IsSeedLike(selected) ? null : PlaceableProblem(loc, selected, target);
            if (physicalProblem != null)
            {
                yield return ActionResult.Fail(soilPlacement ? $"不能在 ({x},{y}) 放置 {selected.DisplayName}：{physicalProblem}" : physicalProblem);
                yield break;
            }
            int sprinklerGain = 0;
            if (!nearStorage && PlacementRuleProblem(Loc, Player.Items[idx], new Point(x, y), force, out sprinklerGain) is string problem)
            {
                yield return ActionResult.Fail(problem);
                yield break;
            }
            var o = new Outcome();
            foreach (var s in GoAdjacent(target, o))
                yield return s;
            if (!o.Ok)
            {
                yield return ActionResult.Fail(o.Message);
                yield break;
            }
            if (soilPlacement)
            {
                idx = Player.Items.IndexOf(selected);
                if (Loc != loc || idx < 0 || selected.Stack <= 0)
                {
                    yield return ActionResult.Fail("到场后地图或背包发生变化，无法播种或施肥");
                    yield break;
                }
            }
            if (loc is AnimalHouse && selected.QualifiedItemId == HeaterId)
            {
                idx = Player.Items.IndexOf(selected);
                if (Loc != loc || idx < 0 || HasHeater(loc) || !HeaterPlacementCheck(loc, selected)(target))
                {
                    yield return ActionResult.Fail("到场后取暖器、建筑或空位有变化，无法安全摆放");
                    yield break;
                }
            }
            if (nearStorage)
            {
                idx = Player.Items.IndexOf(selected);
                if (Loc != loc || idx < 0 || !StoragePlacementCheck(loc, selected, Player.TilePoint)(target))
                {
                    yield return ActionResult.Fail("到场后箱子或空位有变化，用 storage_info 查看后再放");
                    yield break;
                }
            }
            Player.CurrentToolIndex = idx;
            var item = (SObject)Player.Items[idx];
            string name = item.DisplayName;
            bool isSprinkler = item.IsSprinkler();
            bool isChest = IsChestItem(item);
            string soilProblem = null;
            bool placed = soilPlacement
                ? (soilProblem = TryPlaceOnSoil(loc, target, SoilPlacementId(item), fertilizing,
                    () => PlaceSoilItem(loc, target, item), allowGardenPot: true)) == null
                : Utility.tryToPlaceItem(Loc, item, x * 64 + 32, y * 64 + 32);
            if (placed && nearStorage)
                placed = loc.objects.TryGetValue(new Vector2(x, y), out var chest) && IsStorageChest(chest);
            string chestHint = placed && loc is Farm farm && isChest ? ChestDistanceHint(target, PlayerChests(farm).Select(c => c.tile)) : null;
            foreach (var s in WaitTicks(10))
                yield return s;
            yield return placed
                ? ActionResult.Success($"已在 ({x},{y}) 放置/种下 {name}" + (isSprinkler ? $"，能浇到 {sprinklerGain} 格耕地" : "") + (chestHint ?? ""))
                : ActionResult.Fail(soilProblem != null ? $"不能在 ({x},{y}) 放置 {name}：{soilProblem}"
                    : $"不能在 ({x},{y}) 放置 {name}（种子需要空耕地且当季可种；物品需要空地）");
        }

        // ───────────────────────── 批量农活 ─────────────────────────

        /// <summary>
        /// till_area 入口：给了矩形就开矩形；只给 count（或什么都不给）就挨着最大的田往空地最多的一边扩 count 格。
        /// 农场、温室这些种得了庄稼的地方以外不开（锄了也种不了，force 才开）。
        /// </summary>
        /// <summary>农场工人“自己的田”：离自己小屋门口多少格以内（M9）。</summary>
        internal const int OwnFieldRadius = 10;

        /// <summary>联机时农场工人自己小屋的门口（在农场上的那一格）；主机、单机、没有小屋返回 null。</summary>
        internal static Point? MyCabinDoor()
        {
            if (!Context.IsMultiplayer || Game1.IsMasterGame)
                return null;
            var home = Utility.getHomeOfFarmer(Player);
            var b = home?.ParentBuilding;
            if (b == null)
                return null;
            var d = b.humanDoor.Value;
            return new Point(b.tileX.Value + d.X, b.tileY.Value + d.Y + 1);
        }

        /// <summary>田离某格多远（田的框和这一格的切比雪夫距离，在框里是 0）。</summary>
        internal static int FieldDistance(Field f, Point p)
        {
            var r = f.Box;
            int dx = Math.Max(0, Math.Max(r.Left - p.X, p.X - (r.Right - 1)));
            int dy = Math.Max(0, Math.Max(r.Top - p.Y, p.Y - (r.Bottom - 1)));
            return Math.Max(dx, dy);
        }

        /// <summary>第一块田至少要有几格才值得开：小于这个数宁可往更远的地方找（升级水壶一次浇一片，成块的田才浇得快）。</summary>
        internal const int MinGoodFirstField = 16;

        /// <summary>
        /// 门口附近开第一块田：一整块方正的大田比几小块好浇、好种、好收。
        /// 先按 want（要开的格数）找边长约 sqrt(want) 的方块，至少找 6x6；放不下就逐步缩小边长，
        /// 每个边长都在门口下方、左右两边、再远一点的位置试，挑能开格数最多、离门口近的。
        /// 门口正下方两格留给进出，不开。能开格数还不到 MinGoodFirstField 就接着缩小，缩到 2x2 才罢休。找不到返回 null。
        /// </summary>
        private static Rectangle? FirstFieldNearDoor(GameLocation loc, Point door, int want, bool force = false)
        {
            int biggest = Math.Clamp((int)Math.Ceiling(Math.Sqrt(want)), 6, 8);
            Rectangle? fallback = null;
            int fallbackN = 0;
            for (int side = biggest; side >= 2; side--)
            {
                var options = FieldCandidates(door, side);
                var scored = options
                    .Select(r => (r, n: RectTiles(r.Left, r.Top, r.Right - 1, r.Bottom - 1, 20000).Count(p => Tillable(loc, p, force) || FieldClutter(loc, p, force))))
                    .Where(t => t.n >= 4)
                    .OrderByDescending(t => t.n).ThenBy(t => Math.Abs(t.r.Center.X - door.X) + Math.Abs(t.r.Center.Y - door.Y))
                    .ToList();
                if (scored.Count == 0)
                    continue;
                var top = scored[0];
                // 这个边长下已经是一整块好田：直接用（空地占 7 成以上算整块）
                if (top.n >= MinGoodFirstField && top.n * 10 >= side * side * 7)
                    return top.r;
                if (top.n > fallbackN)
                {
                    fallback = top.r;
                    fallbackN = top.n;
                }
            }
            return fallback;
        }

        /// <summary>门口附近边长为 side 的候选方块：门口下方、右边、左边，各隔 2、4、6…格；整块都落在门口 OwnFieldRadius 格内。</summary>
        internal static List<Rectangle> FieldCandidates(Point door, int side)
        {
            var options = new List<Rectangle>();
            for (int off = 2; off <= OwnFieldRadius; off += 2)
            {
                options.Add(new Rectangle(door.X - side / 2, door.Y + off, side, side));            // 门口下方
                options.Add(new Rectangle(door.X + off, door.Y - side / 2, side, side));            // 右边
                options.Add(new Rectangle(door.X - off - side + 1, door.Y - side / 2, side, side)); // 左边
                options.Add(new Rectangle(door.X + off, door.Y + 2, side, side));                    // 右下
                options.Add(new Rectangle(door.X - off - side + 1, door.Y + 2, side, side));        // 左下
            }
            // 整块都要在“门口 OwnFieldRadius 格内”（和 FieldDistance 一样看框到门口的切比雪夫距离）
            return options.Where(r =>
            {
                int dx = Math.Max(0, Math.Max(r.Left - door.X, door.X - (r.Right - 1)));
                int dy = Math.Max(0, Math.Max(r.Top - door.Y, door.Y - (r.Bottom - 1)));
                return Math.Max(dx, dy) <= OwnFieldRadius;
            }).ToList();
        }

        private static int CountPlantableSeeds(GameLocation loc)
        {
            int total = 0;
            for (int i = 0; i < Player.Items.Count; i++)
            {
                if (Player.Items[i] is not SObject o || o.Category != SObject.SeedsCategory)
                    continue;
                if (ReservedChecker()(o) == PlayerReserved)
                    continue;
                if (SeedWontRipen(o, loc, out _, out _))
                    continue;
                if (!loc.SeedsIgnoreSeasonsHere() && !Crop.IsInSeason(loc, o.ItemId))
                    continue;
                total += o.Stack;
            }
            return total;
        }

        private static string NoSprinklerHint(GameLocation loc)
        {
            if (loc.objects.Values.Any(o => o.IsSprinkler()))
                return "";
            bool hasInBag = Player.Items.Any(i => i is SObject o && o.IsSprinkler());
            return hasInBag
                ? "（提示：背包里有洒水器，建议先 place_item 放好洒水器再围着开地播种）"
                : "（提示：这里还没有洒水器，有条件建议先放洒水器再围着开地播种）";
        }

        public IEnumerable<object> TillArea(int? x1, int? y1, int? x2, int? y2, int? count, bool force, bool shared = false)
        {
            var loc = Loc;
            bool canPlant = loc.IsFarm || loc.IsGreenhouse || loc is IslandWest || (loc.GetData()?.CanPlantHere ?? false);
            if (!canPlant && !force)
            {
                yield return ActionResult.Fail($"{loc.DisplayName} 种不了庄稼（只有农场、温室、姜岛农场这类地方能播种），在这里锄地没用。要开田先 travel_to Farm。{ForceHint}");
                yield break;
            }
            var coveredAll = SprinklerCovered(loc).Select(v => new Point((int)v.X, (int)v.Y)).ToHashSet();
            int invSeeds = CountPlantableSeeds(loc);
            int CountEmptyDirt(Func<Point, bool> pred) => loc.terrainFeatures.Pairs
                .Where(p => p.Value is HoeDirt { crop: null } && !loc.Objects.ContainsKey(p.Key))
                .Select(p => p.Key.ToPoint())
                .Count(p => loc.isTileOnMap(p.X, p.Y) && TillSiteAllowed(loc, p, force) && pred(p));

            if (x1.HasValue && y1.HasValue && x2.HasValue && y2.HasValue)
            {
                int mw = Pathfinder.MapWidth(loc), mh = Pathfinder.MapHeight(loc);
                var (cx1, cy1, cx2, cy2) = ClipRect(x1.Value, y1.Value, x2.Value, y2.Value, mw, mh);
                HashSet<Point> allowed = null;
                bool sprMode = false;
                string prefix = "";
                if (!force && coveredAll.Count > 0 && cx1 <= cx2 && cy1 <= cy2)
                {
                    var inRectSpr = RectTiles(cx1, cy1, cx2, cy2, 20000).Where(coveredAll.Contains).ToHashSet();
                    if (inRectSpr.Count > 0)
                    {
                        allowed = inRectSpr;
                        sprMode = true;
                        int needOpen = inRectSpr.Count(p => Tillable(loc, p) || SprinklerClutter(loc, p));
                        if (needOpen == 0)
                        {
                            yield return ActionResult.Fail(inRectSpr.All(p => !TillSiteAllowed(loc, p))
                                ? $"指定区域内洒水器覆盖的地不能种庄稼。{ForceHint}"
                                : "指定区域内洒水器覆盖的格子已全部开垦完，范围外不乱开地；要扩田请先放更多洒水器，或传 force=true 强制在范围外开垦");
                            yield break;
                        }
                        prefix = "区域内已有洒水器，只在洒水器覆盖范围内开垦。";
                    }
                }
                int batchCap = 80;
                if (!force && invSeeds > 0 && cx1 <= cx2 && cy1 <= cy2)
                {
                    int emptyHere = CountEmptyDirt(p => allowed != null ? allowed.Contains(p) : (p.X >= cx1 && p.X <= cx2 && p.Y >= cy1 && p.Y <= cy2));
                    int capped = CapTillCountBySeeds(batchCap, invSeeds, emptyHere, force: false);
                    if (capped <= 0)
                    {
                        yield return ActionResult.Fail($"已有 {emptyHere} 格空耕地，够种背包里的 {invSeeds} 颗当季种子了，先 plant_seeds 播种，不要多开空地（确实要多开传 force=true）");
                        yield break;
                    }
                    if (capped < batchCap)
                    {
                        batchCap = capped;
                        prefix += $"按背包 {invSeeds} 颗当季种子（已有 {emptyHere} 格空耕地），最多再开 {batchCap} 格。";
                    }
                }
                string noSprHint = NoSprinklerHint(loc);
                foreach (var s in TillAreaCore(x1.Value, y1.Value, x2.Value, y2.Value, allowed, batchCap, null, sprinklerMode: sprMode, force: force))
                    yield return s is ActionResult { Ok: true } r ? ActionResult.Success(prefix + StripResultPrefix(r.Message) + noSprHint)
                        : s is ActionResult { Ok: false } f ? ActionResult.Fail(prefix + StripResultPrefix(f.Message))
                        : s;
                yield break;
            }
            if (x1.HasValue || y1.HasValue || x2.HasValue || y2.HasValue)
            {
                yield return ActionResult.Fail("坐标要给全 x1,y1,x2,y2；或者都不给、只给 count，挨着现有的田自动扩");
                yield break;
            }
            int want = Math.Clamp(count ?? 20, 1, 80);
            // 联机时的农场工人：默认挨着自己小屋门口的田扩，别扩到主机的田里；shared=true 才用全农场最大的田
            var fields = Fields(loc).Where(f => f.Tiles.Count >= 4).ToList();
            Point? cabinDoor = !shared && loc is Farm ? MyCabinDoor() : null;
            Field main = cabinDoor is Point door0
                ? fields.Where(f => FieldDistance(f, door0) <= OwnFieldRadius).OrderBy(f => FieldDistance(f, door0)).FirstOrDefault()
                : fields.FirstOrDefault();
            string anchorName = cabinDoor is Point door1 ? $"你小屋门口 ({door1.X},{door1.Y}) {OwnFieldRadius} 格内的田" : "最大的田";

            // 场上已经放了洒水器：优先只在洒水器覆盖范围内开垦（按洒水器等级算范围，含压力喷嘴），范围外不乱开地
            var sprinklerScope = new HashSet<Point>();
            var sprinklerPool = new HashSet<Point>();
            int sprinklersInScope = 0;
            foreach (var kv in loc.objects.Pairs)
            {
                if (!kv.Value.IsSprinkler())
                    continue;
                var sp = new Point((int)kv.Key.X, (int)kv.Key.Y);
                if (cabinDoor is Point cd && Util.Manhattan(sp, cd) > OwnFieldRadius + 6
                    && (main == null || main.Tiles.Min(t => Util.Manhattan(sp, t)) > 6))
                    continue;
                sprinklersInScope++;
                foreach (var v in kv.Value.GetSprinklerTiles())
                {
                    var pt = new Point((int)v.X, (int)v.Y);
                    if (!loc.isTileOnMap(pt.X, pt.Y) || NoSprinklers(loc, v))
                        continue;
                    sprinklerScope.Add(pt);
                    if (Tillable(loc, pt, force) || SprinklerClutter(loc, pt, force))
                        sprinklerPool.Add(pt);
                }
            }
            if (sprinklersInScope > 0)
            {
                if (sprinklerPool.Count == 0 && !force)
                {
                    yield return ActionResult.Fail($"已有 {sprinklersInScope} 个洒水器覆盖范围内已全部开垦完，范围外不乱开地；要扩田请先放更多洒水器（place_item），或传 force=true 强制扩地");
                    yield break;
                }
                if (sprinklerPool.Count > 0)
                {
                    int emptyInSpr = CountEmptyDirt(sprinklerScope.Contains);
                    int cappedWant = CapTillCountBySeeds(want, invSeeds, emptyInSpr, force);
                    if (cappedWant <= 0)
                    {
                        yield return ActionResult.Fail($"洒水器覆盖范围内已有 {emptyInSpr} 格空耕地，够种背包里的 {invSeeds} 颗当季种子了，先 plant_seeds 播种，不要多开空地（确实要多开传 force=true）");
                        yield break;
                    }
                    string seedNote = cappedWant < want ? $"（按背包 {invSeeds} 颗种子、已有 {emptyInSpr} 格空耕地，只开 {cappedWant} 格）" : "";
                    var chosen = Util.NearestOrder(main?.Tiles.FirstOrDefault() ?? Player.TilePoint, sprinklerPool).Take(cappedWant).ToHashSet();
                    int sx1 = chosen.Min(p => p.X), sy1 = chosen.Min(p => p.Y);
                    int sx2 = chosen.Max(p => p.X), sy2 = chosen.Max(p => p.Y);
                    string sprNote = $"没给坐标，发现已有洒水器覆盖范围内还有 {sprinklerPool.Count} 格未开垦，只在洒水器范围内开垦{seedNote}";
                    foreach (var s in TillAreaCore(sx1, sy1, sx2, sy2, chosen, cappedWant, sprinklerPool.Count, sprinklerMode: true, force: force))
                        yield return s is ActionResult { Ok: true } r ? ActionResult.Success(sprNote + "。" + StripResultPrefix(r.Message))
                            : s is ActionResult { Ok: false } f ? ActionResult.Fail(sprNote + "。" + StripResultPrefix(f.Message))
                            : s;
                    yield break;
                }
            }

            // 没洒水器时按背包当季种子数控制开地格数，避免多开一大片空地
            int emptyScope = cabinDoor is Point cd2
                ? CountEmptyDirt(p => Util.Manhattan(p, cd2) <= OwnFieldRadius + 6)
                : CountEmptyDirt(_ => true);
            int seedCapped = CapTillCountBySeeds(want, invSeeds, emptyScope, force);
            if (seedCapped <= 0)
            {
                yield return ActionResult.Fail($"这里已有 {emptyScope} 格空耕地，够种背包里的 {invSeeds} 颗当季种子了，先 plant_seeds 播种，不要多开空地（确实要多开传 force=true）");
                yield break;
            }
            string seedCapNote = seedCapped < want ? $"（按背包 {invSeeds} 颗种子、已有 {emptyScope} 格空耕地，只开 {seedCapped} 格）" : "";
            want = seedCapped;
            string sprHint = NoSprinklerHint(loc);

            if (cabinDoor is Point door && main == null)
            {
                // 门口还没有田：在门口附近开第一块
                var first = FirstFieldNearDoor(loc, door, want, force);
                if (first is not Rectangle r)
                {
                    yield return ActionResult.Fail($"你小屋门口 ({door.X},{door.Y}) {OwnFieldRadius} 格内找不到能开的空地（都是树、石头、建筑或者路）：给坐标 x1,y1,x2,y2 另挑地方，或者先 clear_area 清一片。要扩全农场最大的那块田就传 shared=true");
                    yield break;
                }
                string plan0 = $"没给坐标，你是农场工人，门口 ({door.X},{door.Y}) 附近还没有田，在门口旁边开第一块整田（{r.Width}x{r.Height}）：({r.Left},{r.Top})-({r.Right - 1},{r.Bottom - 1}){seedCapNote}。门口 {OwnFieldRadius} 格只是判断哪块算你的田、不限制田有多大，田不够再 till_area 往外扩（要扩全农场最大的田传 shared=true）";
                foreach (var s in TillAreaCore(r.Left, r.Top, r.Right - 1, r.Bottom - 1, null, want, force: force))
                    yield return s is ActionResult { Ok: true } ok ? ActionResult.Success(plan0 + "。" + StripResultPrefix(ok.Message) + sprHint)
                        : s is ActionResult { Ok: false } bad ? ActionResult.Fail(plan0 + "。" + StripResultPrefix(bad.Message))
                        : s;
                yield break;
            }
            if (main == null && loc is IslandWest)
            {
                // 姜岛农场还没有成片的田：在农舍前农田自动挑第一块可开垦空地
                var firstIsland = FirstFieldNearDoor(loc, IslandWestDefaultSpot, want, force);
                if (firstIsland is Rectangle ir)
                {
                    string planIw = $"没给坐标，姜岛农舍前 ({IslandWestDefaultSpot.X},{IslandWestDefaultSpot.Y}) 附近还没有田，在农田里开第一块（{ir.Width}x{ir.Height}）：({ir.Left},{ir.Top})-({ir.Right - 1},{ir.Bottom - 1}){seedCapNote}";
                    foreach (var s in TillAreaCore(ir.Left, ir.Top, ir.Right - 1, ir.Bottom - 1, null, want, force: force))
                        yield return s is ActionResult { Ok: true } ok ? ActionResult.Success(planIw + "。" + StripResultPrefix(ok.Message) + sprHint)
                            : s is ActionResult { Ok: false } bad ? ActionResult.Fail(planIw + "。" + StripResultPrefix(bad.Message))
                            : s;
                    yield break;
                }
            }
            if (main == null)
            {
                yield return ActionResult.Fail("这里还没有成片的田，没法“挨着扩”：第一块田要给坐标 x1,y1,x2,y2（挑离家、出货箱近，方方正正的空地）" + sprHint);
                yield break;
            }
            var best = BestExpansion(loc, main, want, force);
            if (best.n == 0)
            {
                yield return ActionResult.Fail($"最大的田 {main.Describe()}，四周都是树、大树桩大石头或者不能开垦的地面，没法挨着扩：给坐标另挑地方开一块");
                yield break;
            }
            // 没给坐标：说清楚以哪块田为准、往哪边扩、扩的是哪一片，免得 AI 猜
            var mb = main.Box;
            string plan = $"没给坐标，以{anchorName} ({mb.Left},{mb.Top})-({mb.Right - 1},{mb.Bottom - 1})（{main.Tiles.Count} 格耕地）为锚点，"
                + $"往{best.side}扩 {(best.side is "上" or "下" ? best.r.Height + " 行" : best.r.Width + " 列")}，"
                + $"区域 ({best.r.Left},{best.r.Top})-({best.r.Right - 1},{best.r.Bottom - 1})，能开约 {best.n} 格（要的是 {want} 格）{seedCapNote}";
            foreach (var s in TillAreaCore(best.r.Left, best.r.Top, best.r.Right - 1, best.r.Bottom - 1, null, want, force: force))
                yield return s is ActionResult { Ok: true } r ? ActionResult.Success(plan + "。" + StripResultPrefix(r.Message) + sprHint)
                    : s is ActionResult { Ok: false } f ? ActionResult.Fail(plan + "。" + StripResultPrefix(f.Message))
                    : s;
        }

        public IEnumerable<object> TillArea(int x1, int y1, int x2, int y2) => TillAreaCore(x1, y1, x2, y2);

        private IEnumerable<object> TillAreaCore(int x1, int y1, int x2, int y2, HashSet<Point> allowed = null, int maxBatch = 80, int? totalOverride = null, bool sprinklerMode = false, bool force = false)
        {
            int hoe = Util.FindTool<Hoe>();
            if (hoe < 0)
            {
                yield return ActionResult.Fail("没有锄头");
                yield break;
            }
            var loc = Loc;
            int mw = Pathfinder.MapWidth(loc), mh = Pathfinder.MapHeight(loc);
            var (cx1, cy1, cx2, cy2) = ClipRect(x1, y1, x2, y2, mw, mh);
            if (cx1 > cx2 || cy1 > cy2)
            {
                yield return ActionResult.Fail($"区域 ({x1},{y1})-({x2},{y2}) 完全不在当前地图内（{loc.NameOrUniqueName} 地图大小 {mw}x{mh}，x 是 0~{mw - 1}，y 是 0~{mh - 1}）");
                yield break;
            }
            var rectAll = RectTiles(cx1, cy1, cx2, cy2, 20000);
            var requested = allowed == null ? rectAll : rectAll.Where(allowed.Contains).ToList();
            var scopeTiles = requested.Where(p => TillSiteAllowed(loc, p, force)).ToList();
            var scopeSet = scopeTiles.ToHashSet();
            int rejected = requested.Count(p => !scopeSet.Contains(p) && loc.doesTileHaveProperty(p.X, p.Y, "Diggable", "Back") != null);
            string skipNote = rejected > 0 ? $"跳过 {rejected} 格能锄但不能种庄稼的地（姜岛西侧的沙滩和丛林）。" : "";
            if (scopeTiles.Count == 0)
            {
                yield return ActionResult.Fail(rejected > 0 ? skipNote + ForceHint
                    : "区域内没有可以开垦的空地：" + WhyNotTillable(loc, requested, force));
                yield break;
            }
            var coveredPts = SprinklerCovered(loc).Select(v => new Point((int)v.X, (int)v.Y)).ToHashSet();
            bool HasClearableClutter(Point p) => (sprinklerMode || coveredPts.Contains(p))
                ? SprinklerClutter(loc, p, force) : FieldClutter(loc, p, force);

            // 先把区域里的杂草、长草、小石头、树枝清掉（洒水器覆盖范围内严格按杂草/草→镰刀、小石头→镐、树枝→斧，不动树桩/大石头/作物/果树/玩家物件）
            string clearNote = null;
            if (scopeTiles.Any(HasClearableClutter))
            {
                ActionResult cleared = null;
                foreach (var s in ClearArea(cx1, cy1, cx2, cy2, includeTrees: false, wholeMap: false, onlyTiles: scopeSet, sprinklerTiles: coveredPts, sprinklerOnly: sprinklerMode, strictSprinklerRules: true))
                {
                    if (s is ActionResult r)
                        cleared = r;
                    else
                        yield return s;
                }
                if (cleared != null)
                    clearNote = "先清理了区域里的杂物：" + StripResultPrefix(cleared.Message) + "。";
                if (Blocked(out _))
                {
                    yield return ActionResult.Fail(clearNote + "清理时被打断了");
                    yield break;
                }
            }
            // 新田不必挨着老田：不同作物可以分块种，每块挑方便的地方。只是另开一块时老田还空着不少，提醒一句（空耕地几天不种会消失）
            string emptyFieldNote = null;
            if (loc is Farm)
            {
                var wantBox = new Rectangle(cx1, cy1, cx2 - cx1 + 1, cy2 - cy1 + 1);
                var fields = Fields(loc).Where(f => f.Tiles.Count >= 4).ToList();
                int empty = fields.Where(f => RectGap(wantBox, f.Box) > 1).Sum(f => f.Empty); // 隔一格以内会并成同一块田（和 Fields 的分法一致）
                if (empty >= 6)
                    emptyFieldNote = $"（别的田里还有 {empty} 格空耕地没种，记得种上，空着几天会自己消失）";
            }
            bool IsTilled(Point t) => loc.terrainFeatures.TryGetValue(new Vector2(t.X, t.Y), out var f) && f is HoeDirt;
            var beforeTilled = scopeTiles.Where(IsTilled).ToHashSet();
            var allTillable = scopeTiles.Where(p => Tillable(loc, p, force)).ToList();
            if (allTillable.Count == 0)
            {
                yield return ActionResult.Fail(skipNote + clearNote + "区域内没有可以开垦的空地：" + WhyNotTillable(loc, scopeTiles, force));
                yield break;
            }
            int cap = Math.Clamp(maxBatch, 1, 80);
            var tiles = OrderTillTargets(allTillable, Player.TilePoint, coveredPts, cap);

            string err = null;
            var o = new Outcome();
            // 蓄力时会多锄到的格子：能开垦、却不在这次要开垦的范围里的空地，不能碰
            bool WouldTillOutside(Point t) => !scopeSet.Contains(t) && loc.isTileOnMap(t.X, t.Y) && !IsTilled(t)
                && loc.doesTileHaveProperty(t.X, t.Y, "Diggable", "Back") != null
                && (!TillSiteAllowed(loc, t, force)
                    || !loc.Objects.ContainsKey(new Vector2(t.X, t.Y)) && !loc.terrainFeatures.ContainsKey(new Vector2(t.X, t.Y)));
            int charged = 0;
            foreach (var p in tiles)
            {
                if (IsTilled(p))
                    continue; // 前面蓄力的一锄头已经顺带开了
                foreach (var s in GoAdjacent(p, o))
                    yield return s;
                if (!o.Ok)
                {
                    err = o.Message;
                    if (Blocked(out _))
                        break;
                    continue;
                }
                // 升级过的锄头蓄力，一次开一排或一片
                int power = Player.Items[hoe] is Hoe h && h.UpgradeLevel > 0
                    ? BestToolPower(h, p, t => scopeSet.Contains(t) && !IsTilled(t) && Tillable(loc, t, force), WouldTillOutside, 4) : 0;
                if (power > 0)
                    charged++;
                foreach (var s in UseToolOnce(hoe, p, o, power))
                    yield return s;
                if (!o.Ok)
                {
                    err = o.Message;
                    break;
                }
            }
            var tilledNow = scopeTiles.Where(p => IsTilled(p) && !beforeTilled.Contains(p)).ToList();
            int opened = tilledNow.Count;
            var remTillable = scopeTiles.Where(p => Tillable(loc, p, force)).ToList();
            int remClutter = scopeTiles.Count(HasClearableClutter);
            int remaining = remTillable.Count + remClutter;
            if (totalOverride is int extraTotal)
                remaining = Math.Max(remaining, Math.Max(0, extraTotal - tiles.Count) + remTillable.Count + remClutter);

            string range = tilledNow.Count > 0 ? $"，范围 ({tilledNow.Min(t => t.X)},{tilledNow.Min(t => t.Y)})-({tilledNow.Max(t => t.X)},{tilledNow.Max(t => t.Y)})" : "";
            string remNote = remaining > 0 && remTillable.Count > 0
                ? $"（剩余未开范围 ({remTillable.Min(t => t.X)},{remTillable.Min(t => t.Y)})-({remTillable.Max(t => t.X)},{remTillable.Max(t => t.Y)})）"
                : "";
            string msg = skipNote + clearNote + $"开垦了 {opened} 格，还差 {remaining} 格{remNote}{range}{(charged > 0 ? $"（蓄力 {charged} 次）" : "")}，剩余体力 {(int)Player.Stamina}";
            int deadInRect = scopeTiles.Count(p => loc.terrainFeatures.TryGetValue(new Vector2(p.X, p.Y), out var dtf) && dtf is HoeDirt dhd && dhd.crop != null && dhd.crop.dead.Value);
            if (deadInRect > 0)
                msg += $"；区域内另有 {deadInRect} 格枯死作物，先用 clear_area 清掉即可直接 plant_seeds";
            // 区域里还有永久挡住没法锄上的格子（树、大树桩、大石头、走不到的）：说清楚在哪、为什么，免得 AI 以为整块都开好了
            var holes = scopeTiles
                .Where(p => loc.doesTileHaveProperty(p.X, p.Y, "Diggable", "Back") != null && !IsTilled(p)
                    && !Tillable(loc, p, force) && !FieldClutter(loc, p, force)
                    // 洒水器、稻草人、箱子、小路、果树是故意放的，不算洞
                    && Observer.ClassifyFeature(loc, new Vector2(p.X, p.Y)).ch is not ('X' or '&' or '_' or 'F'))
                .Select(p => (p, what: HoleName(loc, p))).ToList();
            if (holes.Count > 0)
                msg += "；区域里有 " + holes.Count + " 格永久障碍没开出来：" + string.Join("、", holes.GroupBy(h => h.what).Select(g => $"{g.Key} {string.Join(" ", g.Take(4).Select(h => $"({h.p.X},{h.p.Y})"))}{(g.Count() > 4 ? "…" : "")}"))
                    + "（普通树要砍就 fell_trees 明确圈定矩形；大树桩、大石头要升级过的斧头镐子）";
            yield return opened > 0 ? ActionResult.Success(msg + (err != null ? "；部分失败：" + err : "") + emptyFieldNote) : ActionResult.Fail(msg + (err != null ? "；" + err : ""));
        }

        /// <summary>
        /// 这颗种子种在 loc 里，季末前长不熟、换季又不能留到下个季节：种下去也是白种。
        /// 温室、姜岛农场这类不看季节的地方不算。grow 是要长几天，daysLeft 是这个季节还剩几天。
        /// </summary>
        internal static bool SeedWontRipen(Item seed, GameLocation loc, out int grow, out int daysLeft)
        {
            grow = 0;
            daysLeft = 28 - Game1.dayOfMonth;
            if (seed is not SObject o || o.Category != SObject.SeedsCategory || loc == null || loc.SeedsIgnoreSeasonsHere())
                return false;
            if (!Crop.TryGetData(Crop.ResolveSeedId(seed.ItemId, loc), out var cropData) || cropData.DaysInPhase is not { Count: > 0 } phases)
                return false;
            grow = phases.Sum();
            var next = (Season)(((int)Game1.season + 1) % 4);
            bool nextOk = cropData.Seasons?.Contains(next) ?? false;
            return grow > daysLeft && !nextOk;
        }

        internal static (List<Point> order, int otherCropCount, int scatteredCount) PlanPlantOrder(
            IEnumerable<Field> fields, HashSet<Point> plantableSet, string seedId, Point playerTile)
        {
            var ranked = fields.Where(f => f.Tiles.Any(plantableSet.Contains))
                .OrderByDescending(f => f.Tiles.Count >= 4)
                .ThenByDescending(f => seedId != null && f.SeedIds.Contains(seedId))
                .ThenByDescending(f => f.Crops == 0)
                .ThenByDescending(f => f.Tiles.Count)
                .ThenBy(f => f.Tiles.Min(p => Util.Manhattan(p, playerTile)))
                .ToList();
            var order = new List<Point>();
            int otherCrop = 0, scattered = 0;
            foreach (var f in ranked)
            {
                var mine = f.Tiles.Where(plantableSet.Contains)
                    .OrderBy(p => p.Y).ThenBy(p => p.Y % 2 == 0 ? p.X : -p.X)
                    .ToList();
                if (mine.Count == 0)
                    continue;
                order.AddRange(mine);
                if (f.Tiles.Count < 4)
                    scattered += mine.Count;
                else if (f.Crops > 0 && (seedId == null || !f.SeedIds.Contains(seedId)))
                    otherCrop += mine.Count;
            }
            return (order, otherCrop, scattered);
        }

        internal static string FormatPlantSummary(int done, string seedName, int seedsLeft, IReadOnlyList<Point> emptyLeft,
            int plantedOtherCrop, int plantedScattered, int deadCount, bool fertilizing)
        {
            string msg = fertilizing ? $"施肥了 {done} 格（{seedName}），剩余肥料 {seedsLeft} 份，剩余可施肥空耕地 {emptyLeft.Count} 格"
                : $"种下了 {done} 格 {seedName}，剩余种子 {seedsLeft} 颗，剩余空耕地 {emptyLeft.Count} 格";
            if (emptyLeft.Count > 0)
            {
                int rx1 = emptyLeft.Min(p => p.X), ry1 = emptyLeft.Min(p => p.Y);
                int rx2 = emptyLeft.Max(p => p.X), ry2 = emptyLeft.Max(p => p.Y);
                msg += $"，下次可直接用范围 x1={rx1},y1={ry1},x2={rx2},y2={ry2}";
            }
            var notes = new List<string>();
            if (plantedOtherCrop > 0)
                notes.Add($"其中 {plantedOtherCrop} 格补进了种着其他作物的田空位");
            if (plantedScattered > 0)
                notes.Add($"其中 {plantedScattered} 格属于离主田较远的零散耕地");
            if (notes.Count > 0)
                msg += "（" + string.Join("，", notes) + "）";
            if (deadCount > 0)
                msg += $"；另有 {deadCount} 格被枯死作物占着，先用 clear_area 清掉后可继续种";
            return msg;
        }

        internal static bool CanPlantSeedCandidate(GameLocation loc, HoeDirt soil, string itemId)
        {
            if (soil.crop != null)
                return false;
            string resolved = Crop.ResolveSeedId(itemId, loc);
            if (!Crop.TryGetData(resolved, out var data) || data.Seasons is not { Count: > 0 })
                return false;
            if (!loc.IsOutdoors || loc.SeedsIgnoreSeasonsHere() || data.Seasons.Contains(loc.GetSeason()))
                return true;
            return resolved is "309" or "310" or "311";
        }

        internal static List<Point> FindPlantableTiles(GameLocation loc, string itemId, bool fertilizing,
            Func<Vector2, bool> inScope, out string rejection)
        {
            var tiles = new List<Point>();
            rejection = null;
            foreach (var (v, feature) in loc.terrainFeatures.Pairs)
            {
                if (feature is not HoeDirt { crop: null } soil || loc.Objects.ContainsKey(v) || !inScope(v))
                    continue;
                var tile = new Point((int)v.X, (int)v.Y);
                if (!loc.isTileOnMap(tile.X, tile.Y))
                    continue;
                string problem = SoilPlantingProblem(loc, tile, soil, itemId, fertilizing);
                if (problem != null)
                {
                    rejection = $"({tile.X},{tile.Y}) {problem}";
                    continue;
                }
                if (!fertilizing && !CanPlantSeedCandidate(loc, soil, itemId))
                {
                    rejection ??= $"({tile.X},{tile.Y}) 这格不能种这种种子（请确认是当季作物种子）";
                    continue;
                }
                tiles.Add(tile);
            }
            return tiles;
        }

        public IEnumerable<object> PlantSeeds(string seedSpec, int? x1, int? y1, int? x2, int? y2, int max, bool shared = false)
        {
            int idx = Util.FindItemIndex(seedSpec, IsSeedLike);
            if (idx < 0)
            {
                yield return ActionResult.Fail($"背包里没有种子或肥料“{seedSpec}”" + Util.NotFoundHint(seedSpec, IsSeedLike));
                yield break;
            }
            var seed = (SObject)Player.Items[idx];
            string seedName = seed.DisplayName;
            string seedId = seed.ItemId;
            string seedQid = seed.QualifiedItemId;
            bool isSeed = seed.Category == SObject.SeedsCategory;
            bool fertilizing = !isSeed;
            string placementId = SoilPlacementId(seed);
            var loc = Loc;
            int MaterialsLeft() => Player.Items.Where(it => it != null && it.QualifiedItemId == seedQid).Sum(it => it.Stack);
            bool InRect(Vector2 v) => !x1.HasValue || (v.X >= Math.Min(x1.Value, x2 ?? x1.Value) && v.X <= Math.Max(x1.Value, x2 ?? x1.Value)
                                                       && v.Y >= Math.Min(y1 ?? 0, y2 ?? y1 ?? 0) && v.Y <= Math.Max(y1 ?? 0, y2 ?? y1 ?? 0));
            var tiles = FindPlantableTiles(loc, placementId, fertilizing, InRect, out string rejection);
            int deadInScope = loc.terrainFeatures.Pairs.Count(p => InRect(p.Key) && p.Value is HoeDirt hd && hd.crop != null && hd.crop.dead.Value);
            if (tiles.Count == 0)
            {
                string summary = FormatPlantSummary(0, seedName, MaterialsLeft(), tiles, 0, 0, deadInScope, fertilizing);
                string reason = rejection ?? (deadInScope > 0 ? "可用空耕地为 0 格"
                    : "没有可用的空耕地（先用 till_area 开垦）");
                yield return ActionResult.Fail(summary + "；" + reason);
                yield break;
            }
            if (ReservedChecker()(seed) == PlayerReserved)
            {
                yield return ActionResult.Fail($"{seedName} 是玩家要求保留的，不能种，换别的种子");
                yield break;
            }
            // 季末前长不熟的种子种下去，换季那天就枯死了：先拦下来说清楚
            if (SeedWontRipen(seed, loc, out int grow, out int daysLeft))
            {
                yield return ActionResult.Fail($"{seedName} 要长 {grow} 天才熟，这个季节只剩 {daysLeft} 天，换季那天会枯死，种了白种。"
                    + "挑熟得快的种子，或者留到下次当季再种（温室、姜岛农场不受季节限制）");
                yield break;
            }

            // 有洒水器时优先只在洒水器覆盖范围内播种（按洒水器等级算范围，含压力喷嘴），不往范围外乱种
            var coveredPts = isSeed ? SprinklerCovered(loc).Select(v => new Point((int)v.X, (int)v.Y)).ToHashSet() : new HashSet<Point>();
            int skippedOutsideSprinkler = 0;
            if (isSeed && coveredPts.Count > 0)
            {
                (tiles, skippedOutsideSprinkler) = FilterPlantTilesBySprinkler(tiles, coveredPts, x1.HasValue);
                if (tiles.Count == 0 && skippedOutsideSprinkler > 0)
                {
                    yield return ActionResult.Fail($"洒水器覆盖范围内已没有空耕地（范围外还有 {skippedOutsideSprinkler} 格空耕地未种，不往范围外乱种；要扩大请先放更多洒水器，或传 x1,y1,x2,y2 指定范围）");
                    yield break;
                }
            }

            // 没给区域时按田优先排序：同作物主田 > 空主田 > 混种主田 > 零散耕地（只作排序与提示，不硬性截断）。
            List<Point> order;
            HashSet<Point> otherCropSet = null, scatteredSet = null;
            if (!x1.HasValue && isSeed)
            {
                var set = new HashSet<Point>(tiles);
                var fields = Fields(loc);
                // 联机时的农场工人：默认只种自己小屋门口附近的田，别种进主机的田；shared=true 才全农场挑
                if (!shared && loc is Farm && MyCabinDoor() is Point myDoor)
                {
                    var mine = fields.Where(f => FieldDistance(f, myDoor) <= OwnFieldRadius).ToList();
                    if (mine.Count == 0)
                    {
                        yield return ActionResult.Fail($"你小屋门口 ({myDoor.X},{myDoor.Y}) {OwnFieldRadius} 格内还没有田（别的田多半是主机或其他人的）。先 till_area 在门口开一块（不给坐标就会开在门口），或者给 x1,y1,x2,y2 指定区域；确实要种到全农场的田里就传 shared=true");
                        yield break;
                    }
                    fields = mine;
                }
                (order, _, _) = PlanPlantOrder(fields, set, seedId, Player.TilePoint);
                scatteredSet = fields.Where(f => f.Tiles.Count < 4).SelectMany(f => f.Tiles).ToHashSet();
                otherCropSet = fields.Where(f => f.Tiles.Count >= 4 && f.Crops > 0 && !f.SeedIds.Contains(seedId)).SelectMany(f => f.Tiles).ToHashSet();
            }
            else
                order = Util.NearestOrder(Player.TilePoint, tiles).ToList();

            int limit = Math.Clamp(max, 1, Math.Max(order.Count, 2000));
            int done = 0, plantedOtherCrop = 0, plantedScattered = 0;
            string err = null;
            var o = new Outcome();
            foreach (var p in order.Take(limit))
            {
                if (Player.Items[idx] == null || Player.Items[idx].QualifiedItemId != seedQid)
                {
                    int nextIdx = -1;
                    for (int i = 0; i < Player.Items.Count; i++)
                    {
                        if (Player.Items[i] is { } it && it.QualifiedItemId == seedQid && ReservedChecker()(it) != PlayerReserved)
                        {
                            nextIdx = i;
                            break;
                        }
                    }
                    if (nextIdx < 0)
                    {
                        err = fertilizing ? "肥料用完了" : "种子用完了";
                        break;
                    }
                    idx = nextIdx;
                }
                foreach (var s in GoAdjacent(p, o))
                    yield return s;
                if (!o.Ok)
                {
                    err = o.Message;
                    if (Blocked(out _))
                        break;
                    continue;
                }
                if (Loc != loc || Player.Items[idx] is not SObject item || item.QualifiedItemId != seedQid
                    || item.Stack <= 0 || ReservedChecker()(item) == PlayerReserved)
                {
                    err = "到场后地图或背包发生变化，无法继续播种或施肥";
                    break;
                }
                if (!fertilizing && loc.terrainFeatures.TryGetValue(p.ToVector2(), out var tf) && tf is HoeDirt soilNow
                    && !soilNow.canPlantThisSeedHere(placementId))
                {
                    err = $"({p.X},{p.Y}) 这格不能种这种种子（请确认是当季作物种子，棚架下没有站人）";
                    continue;
                }
                Player.CurrentToolIndex = idx;
                string problem = TryPlaceOnSoil(loc, p, placementId, fertilizing,
                    () => Utility.tryToPlaceItem(loc, item, p.X * 64 + 32, p.Y * 64 + 32));
                if (problem == null)
                {
                    done++;
                    if (otherCropSet != null && otherCropSet.Contains(p))
                        plantedOtherCrop++;
                    if (scatteredSet != null && scatteredSet.Contains(p))
                        plantedScattered++;
                }
                else
                    err = $"({p.X},{p.Y}) {problem}";
                foreach (var s in WaitTicks(4))
                    yield return s;
            }
            int seedsLeft = MaterialsLeft();
            var emptyLeft = FindPlantableTiles(loc, placementId, fertilizing, InRect, out _);
            if (!x1.HasValue && isSeed && !shared && loc is Farm && MyCabinDoor() is Point farmDoor)
            {
                var ownTiles = Fields(loc).Where(f => FieldDistance(f, farmDoor) <= OwnFieldRadius).SelectMany(f => f.Tiles).ToHashSet();
                emptyLeft = emptyLeft.Where(ownTiles.Contains).ToList();
            }
            int outsideEmptyLeft = 0;
            if (isSeed && coveredPts.Count > 0 && !x1.HasValue)
            {
                var inSprLeft = emptyLeft.Where(coveredPts.Contains).ToList();
                outsideEmptyLeft = emptyLeft.Count - inSprLeft.Count;
                emptyLeft = inSprLeft;
            }
            int deadNow = loc.terrainFeatures.Pairs.Count(p => InRect(p.Key) && p.Value is HoeDirt hd && hd.crop != null && hd.crop.dead.Value);
            string msg = FormatPlantSummary(done, seedName, seedsLeft, emptyLeft, plantedOtherCrop, plantedScattered, deadNow, fertilizing);
            if (outsideEmptyLeft > 0)
                msg += $"（另有 {outsideEmptyLeft} 格空耕地在洒水器范围外已忽略）";
            if (isSeed && coveredPts.Count == 0 && done > 0)
                msg += NoSprinklerHint(loc);
            // 新种下的当天也要浇水才算长了一天：AI 常常早上浇完一轮、下午买了种子种下就不管了
            int thirsty = loc.terrainFeatures.Pairs.Count(p => p.Value is HoeDirt hd && Observer.NeedsWater(hd));
            if (isSeed && done > 0 && thirsty > 0)
                msg += $"。这里有 {thirsty} 株没浇水（包括刚种的），今天浇了才算长一天：water_crops";
            if (done == 0 && err == null)
                err = "没有能种的耕地" + (loc is Farm && SuggestFieldExpansion(loc) is string ext ? "，" + ext : "");
            yield return done > 0 ? ActionResult.Success(msg + (err != null ? "；" + err : "")) : ActionResult.Fail(msg + (err != null ? "；" + err : ""));
        }

        private IEnumerable<object> RefillWateringCan(int canIdx, Outcome o)
        {
            var loc = Loc;
            var me = Player.TilePoint;
            // 搜整张地图，不再只看身边 50 格：SVE / IF2R 的农场有 163x156，水槽、水井可能离门口很远（真机：水槽在 (89,41)，门口在 (76,23)）
            var water = new List<Point>();
            int w = Pathfinder.MapWidth(loc), h = Pathfinder.MapHeight(loc);
            for (int x = 0; x < w; x++)
                for (int y = 0; y < h; y++)
                    if (loc.CanRefillWateringCanOnTile(x, y))
                        water.Add(new Point(x, y));
            if (water.Count == 0)
            {
                o.Fail("这张地图上没有能给水壶灌水的地方（水面、水槽、水井、厨房水槽）：去别的地图（比如 Forest 的河、海边）灌了水再回来浇");
                yield break;
            }
            var reasons = new List<string>();
            int tried = 0;
            foreach (var wt in water.OrderBy(p => Util.Manhattan(p, me)))
            {
                // 挨着水的格子都站不了（被水、石头、围起来）就跳过；最多试 12 处，别在大池塘边一格一格试
                if (Pathfinder.AdjacentStandTiles(loc, wt).Count == 0)
                    continue;
                if (++tried > 12)
                    break;
                var go = new Outcome();
                foreach (var s in GoAdjacent(wt, go))
                    yield return s;
                if (!go.Ok)
                {
                    if (reasons.Count < 3)
                        reasons.Add($"({wt.X},{wt.Y}) 走不过去：{go.Message}");
                    continue;
                }
                var use = new Outcome();
                foreach (var s in UseToolOnce(canIdx, wt, use))
                    yield return s;
                if (Player.Items[canIdx] is WateringCan can && can.WaterLeft > 0)
                {
                    o.Succeed($"在 ({wt.X},{wt.Y}) 灌满了水壶");
                    yield break;
                }
                if (reasons.Count < 3)
                    reasons.Add($"({wt.X},{wt.Y}) 站到了旁边、对着它用了水壶，水还是没进去{(use.Ok ? "" : "：" + use.Message)}");
            }
            // 说清楚是哪里卡住了，别只说“没能给水壶灌水”
            string nearest = water.OrderBy(p => Util.Manhattan(p, me)).First() is var n ? $"最近的水源在 ({n.X},{n.Y})" : "";
            o.Fail($"没能给水壶灌水：这张地图上有 {water.Count} 格能灌水的地方，{nearest}。"
                + (reasons.Count > 0 ? string.Join("；", reasons) : "每一处旁边都站不了人")
                + "。可以自己走到水边 use_tool watering_can 对着水面格灌，或者去别的地图灌了再回来");
        }

        /// <summary>种地的地方（农场、温室、岛上农场，以及 SVE 的爷爷小屋温室/大农场/葡萄园等可种植地图）里缺水 / 成熟的格数，不含当前地图。</summary>
        internal static List<(GameLocation loc, int thirsty, int ripe)> CropWorkElsewhere()
        {
            var list = new List<(GameLocation, int, int)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void CheckLocation(GameLocation l)
            {
                if (l == null || l == Loc || l.IsTemporary || ModSupport.IsWarpRoom(l.NameOrUniqueName))
                    return;
                if (!seen.Add(l.NameOrUniqueName))
                    return;
                if (l.Name.Equals("Greenhouse", StringComparison.OrdinalIgnoreCase) && !Game1.MasterPlayer.mailReceived.Contains("ccPantry"))
                    return;
                if (l.Name.Equals("IslandWest", StringComparison.OrdinalIgnoreCase)
                    && (!Exits.BoatRepaired || Game1.getLocationFromName("IslandSouth") is not IslandSouth south || !south.westernTurtleMoved.Value))
                    return;
                int thirsty = 0, ripe = 0;
                foreach (var tf in l.terrainFeatures.Values)
                {
                    if (tf is HoeDirt hd && hd.crop != null && !hd.crop.forageCrop.Value)
                    {
                        if (Observer.NeedsWater(hd) && !(l.IsOutdoors && l.IsRainingHere()))
                            thirsty++;
                        if (hd.readyForHarvest())
                            ripe++;
                    }
                    else if (tf is FruitTree ft && !ft.stump.Value && ft.growthStage.Value >= FruitTree.treeStage && ft.fruit.Count > 0)
                        ripe += ft.fruit.Count;
                }
                if (thirsty > 0 || ripe > 0)
                    list.Add((l, thirsty, ripe));
            }

            foreach (string name in new[] { "Farm", "Greenhouse", "IslandWest" })
                CheckLocation(Game1.getLocationFromName(name));

            // 兼容 SVE 等模组的额外种植区（爷爷小屋温室、Grampleton Fields、极光葡萄园、小镇社区菜园等）：
            // 扫描所有允许种植或已有玩家作物的非临时地图
            foreach (var l in Game1.locations)
            {
                if (l == null || seen.Contains(l.NameOrUniqueName))
                    continue;
                if (l.IsFarm || l.IsGreenhouse || l.GetData()?.CanPlantHere == true)
                    CheckLocation(l);
            }
            return list;
        }

        private static string FieldName(GameLocation l) => l.Name switch
        {
            "Farm" => "农场",
            "Greenhouse" => "温室",
            "IslandWest" => "姜岛农场",
            _ => l.DisplayName
        };

        /// <summary>当前地图没活，但别处的田有：说清楚田在哪，免得 AI 以为今天不用浇水/收菜。都没有返回 null。</summary>
        private static string CropsElsewhereNote(bool water)
        {
            var work = CropWorkElsewhere().Where(w => water ? w.thirsty > 0 : w.ripe > 0).ToList();
            if (work.Count == 0)
                return null;
            string what = water ? "要浇水" : "能收";
            string where = string.Join("、", work.Select(w => $"{FieldName(w.loc)}（{w.loc.NameOrUniqueName}）{(water ? w.thirsty : w.ripe)} 格"));
            var first = work[0].loc.NameOrUniqueName;
            return $"这里（{Loc.NameOrUniqueName}）没有{(water ? "需要浇水的作物" : "可以收获的作物")}，但别处的田{what}：{where}。先 travel_to {first} 再 {(water ? "water_crops" : "harvest_crops")}";
        }

        public IEnumerable<object> WaterCrops(int max)
        {
            int canIdx = Util.FindTool<WateringCan>();
            if (canIdx < 0)
            {
                yield return ActionResult.Fail("没有水壶");
                yield break;
            }
            var loc = Loc;
            var tiles = loc.terrainFeatures.Pairs
                .Where(p => p.Value is HoeDirt hd && Observer.NeedsWater(hd))
                .Select(p => new Point((int)p.Key.X, (int)p.Key.Y)).ToList();
            var bowl = DryPetBowl(loc);
            if (tiles.Count == 0 && bowl == null)
            {
                int doomed = Observer.DoomedCrops(loc);
                string why = doomed > 0 ? $"这里有 {doomed} 株今晚换季就会枯死（下个季节种不了），浇了也白浇，没浇" : "这里没有需要浇水的作物";
                yield return ActionResult.Success(CropsElsewhereNote(true) is { } other ? why + "。" + other : why);
                yield break;
            }
            string err = null;
            var o = new Outcome();
            bool Thirsty(Point t) => loc.terrainFeatures.TryGetValue(new Vector2(t.X, t.Y), out var f) && f is HoeDirt d && Observer.NeedsWater(d);
            int charged = 0;
            // 宠物水碗也顺便加满（每天早上会变空，宠物喝到水才加好感）
            string bowlMsg = "";
            if (bowl is Point bt)
            {
                if (Player.Items[canIdx] is WateringCan c0 && c0.WaterLeft <= 0)
                    foreach (var s in RefillWateringCan(canIdx, o))
                        yield return s;
                if (o.Ok)
                    foreach (var s in GoAdjacent(bt, o))
                        yield return s;
                if (o.Ok)
                    foreach (var s in UseToolOnce(canIdx, bt, o, 0))
                        yield return s;
                bowlMsg = DryPetBowl(loc) == null ? "宠物水碗加满了；" : $"宠物水碗没加上（{(o.Ok ? "水壶没浇到" : o.Message)}）；";
                o.Succeed();
            }
            if (tiles.Count == 0)
            {
                yield return ActionResult.Success(bowlMsg + "这里没有需要浇水的作物");
                yield break;
            }
            foreach (var p in Util.ShortRoute(Player.TilePoint, tiles).Take(Math.Clamp(max, 1, 300)))
            {
                if (!Thirsty(p))
                    continue; // 前面蓄力的一壶水已经顺带浇到了
                if (Player.Stamina < 4f)
                {
                    err = "体力快见底了（不到 4 点），先停手：吃东西或睡觉再浇";
                    break;
                }
                if (Player.Items[canIdx] is WateringCan can && can.WaterLeft <= 0)
                {
                    foreach (var s in RefillWateringCan(canIdx, o))
                        yield return s;
                    if (!o.Ok)
                    {
                        err = o.Message;
                        break;
                    }
                }
                foreach (var s in GoAdjacent(p, o))
                    yield return s;
                if (!o.Ok)
                {
                    err = o.Message;
                    if (Blocked(out _))
                        break;
                    continue;
                }
                // 升级过的水壶蓄力，一次浇一排或一片（多浇到的空地没坏处）。蓄几档就多费几格水，水不够就少蓄
                int power = Player.Items[canIdx] is WateringCan wc && wc.UpgradeLevel > 0
                    ? BestToolPower(wc, p, Thirsty, null, wc.WaterLeft - 1) : 0;
                if (power > 0)
                    charged++;
                foreach (var s in UseToolOnce(canIdx, p, o, power))
                    yield return s;
                if (!o.Ok)
                {
                    err = o.Message;
                    break;
                }
            }
            int left = loc.terrainFeatures.Pairs.Count(p => p.Value is HoeDirt hd && Observer.NeedsWater(hd));
            int done = tiles.Count - tiles.Count(Thirsty);
            string msg = bowlMsg + $"浇了 {done} 株{(charged > 0 ? $"（蓄力 {charged} 次）" : "")}，还剩 {left} 株没浇，剩余体力 {(int)Player.Stamina}";
            yield return done > 0 ? ActionResult.Success(msg + (err != null ? "；" + err : "")) : ActionResult.Fail(msg + (err != null ? "；" + err : ""));
        }

        /// <summary>
        /// 从农场（含农舍、农场上的建筑）出门去别处时，背包快满、又带着出门用不上的东西（种子、洒水器、肥料、木头石头）：
        /// 到了以后提醒一句，下次出门前先 tidy_backpack。只提醒，不拦。
        /// </summary>
        private static string LeaveFarmPackNote(GameLocation target)
        {
            static bool OnFarm(GameLocation l) => l is Farm || l is FarmHouse || l.ParentBuilding?.GetParentLocation() is Farm;
            if (!OnFarm(Loc) || OnFarm(target))
                return "";
            int free = Player.freeSpotsInInventory();
            if (free > 4)
                return "";
            var farmOnly = Player.Items.OfType<SObject>()
                .Where(o => o.Category is SObject.SeedsCategory or SObject.fertilizerCategory or SObject.buildingResources
                    || o.QualifiedItemId is "(O)599" or "(O)621" or "(O)645")
                .Select(o => o.DisplayName).Distinct().Take(5).ToList();
            return $"。⚠ 出农场时背包只剩 {free} 个空位"
                + (farmOnly.Count > 0 ? $"，还带着{string.Join("、", farmOnly)}这些在外面用不上的" : "")
                + "，路上捡的东西容易装不下。下次出门前先在农场 tidy_backpack purpose=（mine/fish/town）整理一下";
        }

        /// <summary>这张图上有宠物、今天还没水的水碗：返回水碗那一格（带 PetBowl 属性的格子），没有就 null。下雨天游戏自己会加满。</summary>
        internal static Point? DryPetBowl(GameLocation loc)
        {
            foreach (var b in loc.buildings)
            {
                if (b is not PetBowl bowl || bowl.watered.Value || !bowl.HasPet() || bowl.isUnderConstruction())
                    continue;
                for (int x = b.tileX.Value; x < b.tileX.Value + b.tilesWide.Value; x++)
                    for (int y = b.tileY.Value; y < b.tileY.Value + b.tilesHigh.Value; y++)
                    {
                        string prop = null;
                        if (b.doesTileHaveProperty(x, y, "PetBowl", "Buildings", ref prop))
                            return new Point(x, y);
                    }
            }
            return null;
        }

        /// <summary>
        /// 收完菜、清完地以后的下一步提示：背包里能卖的作物多少、空位多少。AI 常常收完就去干别的，东西一直堆在背包里。
        /// </summary>
        private static string AfterGatherNote()
        {
            var crops = Player.Items.OfType<SObject>().Where(i => i.Category is SObject.VegetableCategory or SObject.FruitsCategory
                or SObject.flowersCategory or SObject.GreensCategory).ToList();
            int free = Player.freeSpotsInInventory();
            var parts = new List<string> { $"背包空位 {free} 个" };
            if (crops.Count > 0)
                parts.Add($"身上有 {crops.Sum(c => c.Stack)} 个作物/野菜（{string.Join("、", crops.Select(c => c.DisplayName).Distinct().Take(6))}）：今天要卖的 ship_items 放出货箱，留着做菜送礼的 tidy_backpack 存箱子");
            else if (free <= 4)
                parts.Add("背包快满了，tidy_backpack 存一下");
            return string.Join("；", parts);
        }

        internal static string FormatHarvestSummary(int cropCount, int wildCount, int fruitTreeCount, IReadOnlyDictionary<string, int> fruitCounts)
        {
            var parts = new List<string>();
            if (cropCount > 0)
                parts.Add($"作物 {cropCount} 株");
            if (wildCount > 0)
                parts.Add($"季节种子野菜 {wildCount} 个");
            int fruitTotal = fruitCounts?.Values.Sum() ?? 0;
            if (fruitTreeCount > 0 || fruitTotal > 0)
            {
                string detail = fruitCounts != null && fruitCounts.Count > 0
                    ? string.Join("、", fruitCounts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Select(kv => $"{kv.Key} {kv.Value} 个"))
                    : "";
                parts.Add(detail.Length > 0 ? $"果树 {fruitTreeCount} 棵（{detail}）" : $"果树 {fruitTreeCount} 棵");
            }
            return parts.Count > 0 ? "收获了：" + string.Join("；", parts) : "收获了 0 株";
        }

        private static bool CanAcceptAnyFruit(FruitTree ft)
        {
            int quality = ft.GetQuality();
            if (ft.struckByLightningCountdown.Value > 0)
                return Player.couldInventoryAcceptThisItem("(O)382", 1, quality);
            for (int i = 0; i < ft.fruit.Count; i++)
                if (ft.fruit[i] != null && Player.couldInventoryAcceptThisItem(ft.fruit[i]))
                    return true;
            return false;
        }

        public IEnumerable<object> HarvestCrops(int max)
        {
            if (Blocked(out string blockedWhy))
            {
                yield return ActionResult.Fail(blockedWhy);
                yield break;
            }
            var loc = Loc;
            var tiles = loc.terrainFeatures.Pairs
                .Where(p => p.Value is HoeDirt hd && hd.crop != null && hd.readyForHarvest())
                .Select(p => new Point((int)p.Key.X, (int)p.Key.Y)).ToList();
            // 季节种子（野生种子）成熟时游戏把作物删掉，在耕地上换成一个采集物：按作物找不到，一起捡
            bool WildOnSoil(Point t) => loc.objects.TryGetValue(new Vector2(t.X, t.Y), out var w) && IsGrabbable(w)
                && loc.terrainFeatures.TryGetValue(new Vector2(t.X, t.Y), out var under) && under is HoeDirt;
            var wild = loc.objects.Keys.Select(k => new Point((int)k.X, (int)k.Y)).Where(WildOnSoil).ToList();
            tiles.AddRange(wild);
            var fruitTreeTiles = loc.terrainFeatures.Pairs
                .Where(p => p.Value is FruitTree ft && !ft.stump.Value && ft.growthStage.Value >= FruitTree.treeStage && ft.fruit.Count > 0)
                .Select(p => new Point((int)p.Key.X, (int)p.Key.Y)).ToList();
            if (tiles.Count == 0 && fruitTreeTiles.Count == 0)
            {
                yield return ActionResult.Success(CropsElsewhereNote(false) ?? "这里没有可以收获的作物或果树");
                yield break;
            }
            int limit = Math.Clamp(max, 1, 300);
            int wildPicked = 0;
            int scythe = Util.FindTool<MeleeWeapon>(w => w.isScythe());
            int cropsDone = 0;
            int fruitTreesDone = 0;
            var fruitCounts = new Dictionary<string, int>();
            var fruitPickupNotes = new List<string>();
            string err = null;
            var o = new Outcome();
            foreach (var p in Util.NearestOrder(Player.TilePoint, tiles).Take(limit))
            {
                if (Player.isInventoryFull())
                {
                    err = "背包满了";
                    break;
                }
                var v = new Vector2(p.X, p.Y);
                if (WildOnSoil(p))
                {
                    foreach (var s in GoAdjacent(p, o))
                        yield return s;
                    if (!o.Ok)
                    {
                        err = o.Message;
                        if (Blocked(out _))
                            break;
                        continue;
                    }
                    if (Player.isRidingHorse())
                        foreach (var s in Dismount())
                            yield return s;
                    Player.Halt();
                    Face(p);
                    loc.checkAction(new xLocation(p.X, p.Y), Game1.viewport, Player);
                    foreach (var s in WaitPlayerFree(60))
                        yield return s;
                    if (!loc.objects.ContainsKey(v))
                        wildPicked++;
                    continue;
                }
                if (!loc.terrainFeatures.TryGetValue(v, out var tf) || tf is not HoeDirt hd || hd.crop == null || !hd.readyForHarvest())
                    continue;
                foreach (var s in GoAdjacent(p, o))
                    yield return s;
                if (!o.Ok)
                {
                    err = o.Message;
                    if (Blocked(out _))
                        break;
                    continue;
                }
                if (hd.crop.GetHarvestMethod() == HarvestMethod.Scythe)
                {
                    if (scythe < 0)
                    {
                        err = "这种作物要用镰刀收割，但背包里没有镰刀";
                        continue;
                    }
                    foreach (var s in UseToolOnce(scythe, p, o))
                        yield return s;
                }
                else
                {
                    if (Player.isRidingHorse())
                        foreach (var s in Dismount())
                            yield return s;
                    // 收普通作物直接调 HoeDirt.performUseAction（与 GameLocation.checkAction 里收作物是同一条路径），
                    // 避免 loc.checkAction 优先触发 CheckPetAnimal / NPC.checkAction，把站在作物格上的动物摸了却没收到作物。
                    // 铱镰刀（ItemId == "66"）拿在手里会让 HoeDirt.performUseAction 转去挥镰刀，先切到其它工具或空位。
                    if (Player.ActiveObject != null || (Player.CurrentTool != null && Player.CurrentTool.isScythe() && Player.CurrentTool.ItemId == "66"))
                    {
                        int safe = Util.FindTool<Tool>(t => !(t.isScythe() && t.ItemId == "66"));
                        if (safe < 0)
                            safe = Player.Items.IndexOf(null);
                        if (safe >= 0)
                            Player.CurrentToolIndex = safe;
                    }
                    Player.Halt();
                    Face(p);
                    hd.performUseAction(v);
                    foreach (var s in WaitTicks(15))
                        yield return s;
                    foreach (var s in WaitPlayerFree())
                        yield return s;
                }
                if (!(loc.terrainFeatures.TryGetValue(v, out var after) && after is HoeDirt hd2 && hd2.crop != null && hd2.readyForHarvest()))
                    cropsDone++;
            }

            // 收获本地点所有挂果的果树（农场、温室、姜岛农场等都适用）：按原版 FruitTree.shake 摇落并捡进背包
            int treeBudget = Math.Max(0, limit - cropsDone - wildPicked);
            if (!Blocked(out _) && fruitTreeTiles.Count > 0 && treeBudget > 0)
            {
                foreach (var p in Util.NearestOrder(Player.TilePoint, fruitTreeTiles).Take(treeBudget))
                {
                    var v = new Vector2(p.X, p.Y);
                    if (!loc.terrainFeatures.TryGetValue(v, out var tf) || tf is not FruitTree ft
                        || ft.stump.Value || ft.growthStage.Value < FruitTree.treeStage || ft.fruit.Count <= 0)
                        continue;
                    if (!CanAcceptAnyFruit(ft))
                    {
                        err = "背包满了";
                        break;
                    }
                    foreach (var s in GoAdjacent(p, o))
                        yield return s;
                    if (!o.Ok)
                    {
                        err = o.Message;
                        if (Blocked(out _))
                            break;
                        continue;
                    }
                    if (Player.isRidingHorse())
                        foreach (var s in Dismount())
                            yield return s;
                    Player.Halt();
                    Face(p);
                    var beforeDebris = new HashSet<Debris>(loc.debris);
                    if (!ft.IsWinterTreeHere())
                        loc.playSound("leafrustle");
                    ft.shake(v, doEvenIfStillShaking: true);
                    var spawned = loc.debris.Where(d => !beforeDebris.Contains(d) && IsPickupDebris(d)).ToList();
                    var spawnedNames = spawned.ToDictionary(d => d, DebrisName);
                    if (spawned.Count > 0)
                    {
                        foreach (var s in CollectDebris(new Rectangle(p.X - 4, p.Y - 4, 9, 9), fruitPickupNotes, 45))
                            yield return s;
                    }
                    int pickedThisTree = 0;
                    foreach (var kv in spawnedNames)
                    {
                        if (!loc.debris.Contains(kv.Key))
                        {
                            fruitCounts[kv.Value] = fruitCounts.GetValueOrDefault(kv.Value) + 1;
                            pickedThisTree++;
                        }
                    }
                    if (pickedThisTree > 0)
                        fruitTreesDone++;
                    if (Blocked(out _))
                        break;
                    if (spawned.Any(d => loc.debris.Contains(d) && !CanAccept(d)))
                    {
                        err = "背包满了";
                        break;
                    }
                }
            }

            int totalDone = cropsDone + wildPicked + fruitTreesDone;
            string msg = FormatHarvestSummary(cropsDone, wildPicked, fruitTreesDone, fruitCounts);
            if (totalDone > 0)
                msg += "。" + AfterGatherNote();
            var extraNotes = fruitPickupNotes.Distinct().ToList();
            if (err != null && !extraNotes.Any(n => n.Contains(err)))
                extraNotes.Add(err);
            string tail = extraNotes.Count > 0 ? "；" + string.Join("；", extraNotes) : "";
            yield return totalDone > 0 ? ActionResult.Success(msg + tail) : ActionResult.Fail(msg + tail);
        }

        /// <summary>能捡进背包的掉落物（木头、石头、纤维、种子等；不含砍树时飞溅的碎屑特效）。</summary>
        private static bool IsPickupDebris(Debris d) =>
            d.Chunks.Count > 0 && (d.item != null || !string.IsNullOrEmpty(d.itemId.Value))
            && d.debrisType.Value is Debris.DebrisType.OBJECT or Debris.DebrisType.RESOURCE or Debris.DebrisType.ARCHAEOLOGY or Debris.DebrisType.CHUNKS;

        private static Point DebrisTile(Debris d)
        {
            var sum = Vector2.Zero;
            foreach (var c in d.Chunks)
                sum += c.position.Value;
            var avg = sum / d.Chunks.Count;
            return new Point((int)(avg.X + 32) / 64, (int)(avg.Y + 32) / 64);
        }

        internal static bool CanAccept(Debris d) =>
            d.item != null ? Player.couldInventoryAcceptThisItem(d.item) : Player.couldInventoryAcceptThisItem(d.itemId.Value, 1, d.itemQuality);

        internal static string DebrisName(Debris d) =>
            d.item?.DisplayName ?? ItemRegistry.GetDataOrErrorItem(d.itemId.Value).DisplayName;

        /// <summary>
        /// 把 area 里的掉落物捡起来：游戏只在掉落物落地停稳后、玩家在磁吸半径（默认 2 格）内时才吸过来，
        /// 所以走到每个掉落物旁边等它被吸走。背包放不下的不去追，记进 notes。
        /// </summary>
        private IEnumerable<object> CollectDebris(Rectangle area, List<string> notes, int settleTicks = 45)
        {
            // 先等最后一下敲出来的东西落地
            foreach (var s in WaitTicks(settleTicks))
                yield return s;
            var loc = Loc;
            var skip = new HashSet<Debris>();
            var o = new Outcome();
            for (int round = 0; round < 40; round++)
            {
                if (ClearingStopReason(loc) != null)
                    break;
                var pending = loc.debris.Where(d => IsPickupDebris(d) && !skip.Contains(d) && area.Contains(DebrisTile(d))).ToList();
                var full = pending.Where(d => !CanAccept(d)).ToList();
                if (full.Count > 0)
                {
                    notes.Add($"背包满了，{string.Join("、", full.Select(DebrisName).Distinct())} 留在地上（腾出背包后走过去就会自动捡起）");
                    foreach (var d in full)
                        skip.Add(d);
                    pending = pending.Except(full).ToList();
                }
                if (pending.Count == 0)
                    break;
                var me = Player.TilePoint;
                var target = pending.OrderBy(d => Util.Manhattan(DebrisTile(d), me)).First();
                var tile = DebrisTile(target);
                if (Util.Manhattan(tile, me) > 1)
                {
                    var goals = Pathfinder.IsPassable(loc, tile.X, tile.Y)
                        ? new List<Point> { tile }
                        // 落在墙根、石头上走不到：人身边 2 格（128 像素，Farmer.GetAppliedMagneticRadius 的最小值）内的东西会自己飞过来，站到 2 格内就行
                        : Pathfinder.NearestStandTiles(loc, tile, 2);
                    foreach (var tick in ClearWeedsForPickup(loc, goals, o))
                        yield return tick;
                    if (!o.Ok && ClearingStopReason(loc) == null)
                        foreach (var tick in GoToAny(goals, o, "掉落物"))
                            yield return tick;
                    if (!o.Ok)
                    {
                        skip.Add(target);
                        continue;
                    }
                }
                for (int i = 0; i < 90 && loc.debris.Contains(target); i++)
                    yield return null;
                if (loc.debris.Contains(target))
                    skip.Add(target);
            }
            var stranded = skip.Where(d => loc.debris.Contains(d) && CanAccept(d)).Select(DebrisName).Distinct().ToList();
            if (stranded.Count > 0)
                notes.Add($"{string.Join("、", stranded)} 走不过去，没捡到");
        }

        /// <summary>不给坐标时清自己周围（左右上下各 radius 格）；坐标只给了一半算参数错误。</summary>
        public IEnumerable<object> ClearArea(int? x1, int? y1, int? x2, int? y2, int? radius, bool includeTrees, bool all = false)
        {
            // 默认参数由工具入口统一包含普通树；显式 false 与内部开田仍保留窄范围清障。
            if (all)
            {
                // 整张地图：从离自己最近的开始清 60 处
                foreach (var s in ClearArea(0, 0, Pathfinder.MapWidth(Loc) - 1, Pathfinder.MapHeight(Loc) - 1, includeTrees, wholeMap: true))
                    yield return s;
                yield break;
            }
            int given = new[] { x1, y1, x2, y2 }.Count(v => v.HasValue);
            if (given != 0 && given != 4)
            {
                yield return ActionResult.Fail("clear_area 的 x1、y1、x2、y2 要么四个都给，要么都不给（不给就清你周围）");
                yield break;
            }
            if (given == 0)
            {
                int r = Math.Clamp(radius ?? 4, 1, 8);
                var me = Player.TilePoint;
                x1 = me.X - r; y1 = me.Y - r; x2 = me.X + r; y2 = me.Y + r;
            }
            foreach (var s in ClearArea(x1.Value, y1.Value, x2.Value, y2.Value, includeTrees))
                yield return s;
        }

        internal static bool ShouldUseTargetedScythe(char targetCh, bool hasLiveCropNearby) =>
            targetCh == 'd' || (targetCh is 'w' or '"' && hasLiveCropNearby);

        private static bool HasLiveCropNear(GameLocation loc, Point p, int radius = 2)
        {
            for (int dx = -radius; dx <= radius; dx++)
                for (int dy = -radius; dy <= radius; dy++)
                    if (loc.terrainFeatures.TryGetValue(new Vector2(p.X + dx, p.Y + dy), out var tf)
                        && tf is HoeDirt hd && hd.crop != null && !hd.crop.dead.Value)
                        return true;
            return false;
        }

        public IEnumerable<object> ClearArea(int x1, int y1, int x2, int y2, bool includeTrees, bool wholeMap = false, HashSet<Point> onlyTiles = null, HashSet<Point> sprinklerTiles = null, bool sprinklerOnly = false, bool strictSprinklerRules = false)
        {
            var loc = Loc;
            var (cx1, cy1, cx2, cy2) = ClipRect(x1, y1, x2, y2, Pathfinder.MapWidth(loc), Pathfinder.MapHeight(loc));
            if (cx1 > cx2 || cy1 > cy2)
            {
                yield return ActionResult.Success("区域内没有可以清理的东西");
                yield break;
            }
            int axe = Util.FindTool<Axe>(), pick = Util.FindTool<Pickaxe>(), hoe = Util.FindTool<Hoe>();
            int scythe = Util.FindTool<MeleeWeapon>(w => w.isScythe());
            if (wholeMap && sprinklerTiles == null)
                sprinklerTiles = SprinklerCovered(loc).Select(v => new Point((int)v.X, (int)v.Y)).ToHashSet();

            // 每格：用哪个工具、最多敲几下；背包缺工具的记进 missingByTool 跳过并在结果里说明
            var jobs = new List<(Point p, char ch, int tool, int maxHits)>();
            var missingByTool = new Dictionary<string, int>();
            void TryAddJob(Point pt, char tileCh, int toolIdx, int maxHits, string requiredToolKey)
            {
                if (toolIdx >= 0)
                    jobs.Add((pt, tileCh, toolIdx, maxHits));
                else if (requiredToolKey != null)
                    missingByTool[requiredToolKey] = missingByTool.GetValueOrDefault(requiredToolKey) + 1;
            }

            // 整个区域都要看（以前只看前 400 格，大区域下半片的杂物根本没算进来）
            foreach (var p in RectTiles(cx1, cy1, cx2, cy2, 20000))
            {
                if (onlyTiles != null && !onlyTiles.Contains(p))
                    continue;
                var v = new Vector2(p.X, p.Y);
                if (TreeProtectionReason(loc, p) != null)
                    continue;
                var (ch, _, _) = Observer.ClassifyFeature(loc, v);
                bool inSprinkler = sprinklerOnly || (sprinklerTiles != null && sprinklerTiles.Contains(p));
                if (sprinklerOnly || (strictSprinklerRules && inSprinkler))
                {
                    string req = SprinklerClutterTool(ch);
                    if (req == "scythe") TryAddJob(p, ch, scythe, 2, "scythe");
                    else if (req == "pickaxe") TryAddJob(p, ch, pick, 8, "pickaxe");
                    else if (req == "axe") TryAddJob(p, ch, axe, 2, "axe");
                    continue;
                }
                switch (ch)
                {
                    case 'o': TryAddJob(p, ch, pick, 8, "pickaxe"); break;
                    case 'w': TryAddJob(p, ch, scythe >= 0 ? scythe : axe, 2, "scythe"); break;
                    case '/': TryAddJob(p, ch, axe, 2, "axe"); break;
                    case '?': if (hoe >= 0) jobs.Add((p, ch, hoe, 2)); break;
                    case 'd': jobs.Add((p, ch, scythe >= 0 ? scythe : axe >= 0 ? axe : pick, 2)); break;
                    case '"': if (ShouldCutGrassInClearArea(wholeMap, inSprinkler)) TryAddJob(p, ch, scythe, 2, "scythe"); break; // 清整张图时不割范围外的草：草是牲口的干草来源；洒水器覆盖范围内可割
                    case 't':
                    case 'S': TryAddJob(p, ch, axe, 40, "axe"); break;
                    case 'T': if (includeTrees) TryAddJob(p, ch, axe, 40, "axe"); break;
                }
            }
            jobs.RemoveAll(j => j.tool < 0);
            string missingNote = FormatMissingClutterTools(missingByTool);
            if (jobs.Count == 0)
            {
                // 只说区域里真有的：大型障碍物（大树桩、大原木、大石头）存放在 resourceClumps 里，ClassifyFeature 不会返回 'R'
                var left = RectTiles(cx1, cy1, cx2, cy2, 20000).Where(p => onlyTiles == null || onlyTiles.Contains(p)).Select(p => Observer.ClassifyFeature(loc, new Vector2(p.X, p.Y)).Item1).ToList();
                var notes = new List<string>();
                if (missingNote != null)
                    notes.Add(missingNote);
                if (left.Contains('d'))
                    notes.Add("有枯死作物需要用镰刀（或斧头/镐子）清除");
                var clumps = loc.resourceClumps
                    .Where(c => c is not GiantCrop && ClumpTiles(c).Any(p => p.X >= cx1 && p.X <= cx2 && p.Y >= cy1 && p.Y <= cy2 && (onlyTiles == null || onlyTiles.Contains(p))))
                    .Select(c => new Point((int)c.Tile.X, (int)c.Tile.Y))
                    .OrderBy(p => Util.Manhattan(p, Player.TilePoint))
                    .ToList();
                if (clumps.Count > 0)
                    notes.Add($"有 {clumps.Count} 处大型障碍物 R（大树桩/大原木/大石头等，需升级斧头或镐子用 use_tool 逐个清理）：{Util.Coords(clumps, 8)}");
                if (left.Contains('T'))
                    notes.Add("有成熟树；砍普通树请用 fell_trees 明确圈定矩形，保护树和果树保留");
                yield return ActionResult.Success("区域内没有可以清理的东西" + (notes.Count > 0 ? "（" + string.Join("；", notes) + "）" : ""));
                yield break;
            }
            int totalJobs = jobs.Count;
            var me0 = Player.TilePoint;
            jobs = jobs.OrderBy(j => Util.Manhattan(j.p, me0)).Take(60).ToList();
            var order = Util.NearestOrder(Player.TilePoint, jobs.Select(j => j.p));
            int cleared = 0, deadCleared = 0, treesCleared = 0, unreachable = 0, budgetSkipped = 0;
            string err = null;
            var o = new Outcome();
            foreach (var p in order)
            {
                if (ClearingStopReason(loc) is string batchStop)
                {
                    err = batchStop;
                    break;
                }
                if (TreeProtectionReason(loc, p) != null)
                    continue;
                var job = jobs.First(j => j.p == p);
                var v = new Vector2(p.X, p.Y);
                var (curCh, _, _) = Observer.ClassifyFeature(loc, v);
                if (curCh != job.ch)
                {
                    if (curCh == '\0' || (job.ch == 'd' && curCh is '=' or ':'))
                    {
                        cleared++; // 前面挥镰刀/斧头时顺带清掉了
                        if (job.ch == 'd')
                            deadCleared++;
                    }
                    continue;
                }
                string before = TileName(p);
                if (job.ch is 'T' or 'S' or 't' && loc.terrainFeatures.TryGetValue(v, out var treeFeature) && treeFeature is Tree tree)
                {
                    if (Player.Items[job.tool] is not Axe treeAxe || !CanFinishTree(tree, treeAxe))
                    {
                        budgetSkipped++;
                        continue;
                    }
                    foreach (var tick in FellTreeAt(loc, p, job.tool, o)) yield return tick;
                    if (o.Ok && !loc.terrainFeatures.ContainsKey(v))
                    {
                        cleared++;
                        treesCleared++;
                    }
                    else
                    {
                        err = o.Message;
                        if (ClearingStopReason(loc) != null) break;
                        unreachable++;
                    }
                    continue;
                }
                if (Player.Items[job.tool] is Tool plannedTool && ClearingToolCost(plannedTool) > 0f
                    && Player.Stamina - ClearingToolCost(plannedTool) < ClearingStaminaReserve)
                {
                    budgetSkipped++;
                    continue;
                }
                foreach (var s in GoAdjacent(p, o))
                    yield return s;
                if (!o.Ok)
                {
                    err = o.Message;
                    if (Blocked(out _))
                        break;
                    unreachable++;
                    continue;
                }
                if (Loc != loc || TreeProtectionReason(loc, p) != null
                    || Observer.ClassifyFeature(loc, v).ch != job.ch)
                    continue;
                if (job.tool == scythe && scythe >= 0 && Player.Items[scythe] is MeleeWeapon mw && mw.isScythe()
                    && ShouldUseTargetedScythe(job.ch, HasLiveCropNear(loc, p) || HasProtectedTreeNear(loc, p)))
                {
                    // 枯死作物或靠近活作物的杂草/草只把命中分派给当前格，既确保清干净，又绝不伤隔壁活作物（含铱镰刀/小麦等）
                    for (int hit = 0; hit < job.maxHits; hit++)
                    {
                        if (ClearingStopReason(loc) is string strikeStop)
                        {
                            o.Fail(strikeStop);
                            break;
                        }
                        if (TreeProtectionReason(loc, p) != null)
                            break;
                        var (chkCh, _, _) = Observer.ClassifyFeature(loc, v);
                        if (chkCh != job.ch)
                            break;
                        if (job.ch == 'd' && !(loc.terrainFeatures.TryGetValue(v, out var dtf) && dtf is HoeDirt dhd && dhd.crop != null && dhd.crop.dead.Value))
                            break;
                        Player.CurrentToolIndex = scythe;
                        Face(p);
                        CutFieldTile(loc, p, mw);
                        foreach (var s in WaitTicks(6))
                            yield return s;
                    }
                }
                else
                {
                    for (int hit = 0; hit < job.maxHits; hit++)
                    {
                        if (ClearingStopReason(loc) is string strikeStop)
                        {
                            o.Fail(strikeStop);
                            break;
                        }
                        if (TreeProtectionReason(loc, p) != null || Observer.ClassifyFeature(loc, v).ch != job.ch)
                            break;
                        if (Player.Items[job.tool] is Tool strikeTool && ClearingToolCost(strikeTool) > 0f
                            && Player.Stamina - ClearingToolCost(strikeTool) < ClearingStaminaReserve)
                        {
                            budgetSkipped++;
                            break;
                        }
                        if (job.ch == 'd' && !(loc.terrainFeatures.TryGetValue(v, out var dtf) && dtf is HoeDirt dhd && dhd.crop != null && dhd.crop.dead.Value))
                            break;
                        foreach (var s in UseToolOnce(job.tool, p, o))
                            yield return s;
                        if (!o.Ok || Observer.ClassifyFeature(loc, v).ch != job.ch || TileName(p) != before)
                            break;
                    }
                }
                if (!o.Ok)
                {
                    err = o.Message;
                    break;
                }
                var (afterCh, _, _) = Observer.ClassifyFeature(loc, v);
                if (afterCh != job.ch || TileName(p) != before)
                {
                    cleared++;
                    if (job.ch == 'd')
                        deadCleared++;
                }
            }
            string msg = $"清理了 {cleared}/{order.Count} 处，实际清理 {cleared} 处，本批目标 {order.Count} 处，剩余体力 {(int)Player.Stamina}"
                + $"（普通树 {treesCleared} 棵已连树桩清完）";
            if (budgetSkipped > 0)
                msg += $"；{budgetSkipped} 处体力预算不足，保留约 10 点体力后跳过";
            if (deadCleared > 0)
                msg += $"（其中清理枯死作物 {deadCleared} 格，留下的空耕地可直接 plant_seeds）";
            if (totalJobs > 60)
                msg += $"（一次最多处理 60 处，这次先清了离你最近的，区域里还有约 {totalJobs - cleared} 处，体力够就再调用一次）";
            if (unreachable > 0)
                msg += $"；{unreachable} 处走不到旁边（被围住或在水边、悬崖上），跳过了";
            if (missingNote != null)
                msg += "；" + missingNote;
            // 敲完马上走开时掉落物还在弹，不会被吸过来：最后回头把这次清过的那一片的掉落物捡一遍（清整张图时不满地图跑）
            if (ClearingStopReason(loc) == null)
            {
                var pickup = new List<string>();
                int bx1 = order.Min(q => q.X), by1 = order.Min(q => q.Y), bx2 = order.Max(q => q.X), by2 = order.Max(q => q.Y);
                foreach (var s in CollectDebris(new Rectangle(bx1 - 8, by1 - 8, bx2 - bx1 + 17, by2 - by1 + 17), pickup, 120))
                    yield return s;
                if (pickup.Count > 0)
                    msg += "；" + string.Join("；", pickup);
            }
            // 清出来的木头、石头、纤维一直堆在背包里，下一件事就没地方装了
            if (cleared > 0 && Player.freeSpotsInInventory() <= 4)
                msg += $"；背包空位只剩 {Player.freeSpotsInInventory()} 个，用 tidy_backpack 把木头石头这些存进箱子";
            yield return cleared > 0 ? ActionResult.Success(msg + (err != null ? "；" + err : "")) : ActionResult.Fail(msg + (err != null ? "；" + err : ""));
        }

        // ───────────────────────── 物品 ─────────────────────────

        public IEnumerable<object> ShipItems(string itemSpec, int? count, bool force = false)
        {
            int idx = Util.FindItemIndex(itemSpec);
            if (idx < 0)
            {
                yield return ActionResult.Fail($"背包里没有“{itemSpec}”" + Util.NotFoundHint(itemSpec));
                yield break;
            }
            if (ReservedChecker()(Player.Items[idx]) is string reservedWhy && (!force || reservedWhy == PlayerReserved))
            {
                // 点名的那格标了【留着】，但同名的格里有没标的（比如铱星沙丁鱼留给收集包，金星沙丁鱼是多的）：改出没标的那格，和 sell 一样
                var spare = reservedWhy == PlayerReserved ? null
                    : Player.Items.FirstOrDefault(i => i != null && i.QualifiedItemId == Player.Items[idx].QualifiedItemId && ReservedChecker()(i) == null && i.canBeShipped());
                if (spare == null)
                {
                    yield return ActionResult.Fail($"{Player.Items[idx].DisplayName} 是{reservedWhy}的，{(reservedWhy == PlayerReserved ? "不能出货" : "卖了就交不了，先留着（交完再卖多的）。" + ForceHint)}");
                    yield break;
                }
                idx = Player.Items.IndexOf(spare);
            }
            if (!Player.Items[idx].canBeShipped())
            {
                yield return ActionResult.Fail($"{Player.Items[idx].DisplayName} 不能出货");
                yield break;
            }
            var o = new Outcome();
            if (Loc is not Farm)
            {
                foreach (var s in TravelInner("Farm", o))
                    yield return s;
                if (!o.Ok)
                {
                    yield return ActionResult.Fail(o.Message);
                    yield break;
                }
            }
            var farm = (Farm)Loc;
            var bin = farm.buildings.OfType<ShippingBin>().OrderBy(b => Util.Manhattan(new Point(b.tileX.Value, b.tileY.Value), Player.TilePoint)).FirstOrDefault();
            if (bin == null)
            {
                yield return ActionResult.Fail("农场上找不到出货箱");
                yield break;
            }
            var binTile = new Point(bin.tileX.Value, bin.tileY.Value);
            if (Vector2.Distance(Player.Tile, new Vector2(bin.tileX.Value + 0.5f, bin.tileY.Value)) > 2f)
            {
                var stands = new List<Point>();
                for (int dx = 0; dx < bin.tilesWide.Value; dx++)
                    stands.AddRange(Pathfinder.AdjacentStandTiles(farm, new Point(binTile.X + dx, binTile.Y)));
                foreach (var s in GoToAny(stands, o, "出货箱"))
                    yield return s;
                if (!o.Ok)
                {
                    yield return ActionResult.Fail(o.Message);
                    yield break;
                }
            }

            idx = Util.FindItemIndex(itemSpec);
            if (idx < 0)
            {
                yield return ActionResult.Fail($"背包里没有“{itemSpec}”了" + Util.NotFoundHint(itemSpec));
                yield break;
            }
            var item = Player.Items[idx];
            // 同名的东西常按品质分在几格：和 sell 一样一起算（写了品质或背包序号就只出那一档/那一格；标了【留着】的格子不跟着出）
            bool byIndex = int.TryParse(itemSpec.Trim(), out _);
            int wantQuality = Util.QualityFromSpec(itemSpec);
            var stacks = new List<(int slot, int quality, int stack)>();
            for (int i = 0; i < Player.Items.Count; i++)
            {
                var it = Player.Items[i];
                if (it == null || it.QualifiedItemId != item.QualifiedItemId || !it.canBeShipped())
                    continue;
                if ((byIndex && i != idx) || (wantQuality >= 0 && it.Quality != wantQuality))
                    continue;
                if (i != idx && ReservedChecker()(it) is string)
                    continue;
                stacks.Add((i, it.Quality, it.Stack));
            }
            string name = item.DisplayName;
            int shipped = 0, price = 0;
            foreach (var (slot, take) in PlanSell(stacks, count))
            {
                var it = Player.Items[slot];
                price += Utility.getSellToStorePriceOfItem(it, false) * take;
                shipped += take;
                if (take >= it.Stack)
                    farm.shipItem(it, Player);
                else
                {
                    var part = it.getOne();
                    part.Stack = take;
                    it.Stack -= take;
                    farm.getShippingBin(Player).Add(part);
                    farm.lastItemShipped = part;
                    bin.showShipment(part);
                }
            }
            foreach (var s in WaitTicks(10))
                yield return s;
            yield return ActionResult.Success($"已把 {shipped} 个 {name} 放进出货箱（预计今晚结算约 {price}g）");
        }

        /// <summary>扔进垃圾桶（和背包界面里拖到垃圾桶一样，升级过垃圾桶会退一点钱）：背包满了又不在箱子旁边时腾位置用。</summary>
        /// <summary>这样东西扔了可惜的原因；不值钱的（石头、泥土、纤维、垃圾……）返回 null。</summary>
        /// <summary>
        /// 背包里值得直接吃掉的东西：能吃、不是标了【留着】的、也不是值钱的料理（那个留着当救命的）。
        /// 体力快满的时候吃是浪费，只在体力低于 80% 时才算“值得吃”（lowStaminaOnly），否则返回空。
        /// 海草、藻类、野菜这种卖不了几个钱、却占一格的东西，吃了比扔掉、比卖掉更划算（真机：海草被 trash_item 扔了两次）。
        /// </summary>
        internal static List<(int slot, string name, int stamina)> WorthEating(bool lowStaminaOnly = true)
        {
            var result = new List<(int, string, int)>();
            if (lowStaminaOnly && !StaminaLowEnoughToEat(Player.Stamina, Player.MaxStamina))
                return result;
            var reserved = ReservedChecker();
            for (int i = 0; i < Player.Items.Count; i++)
            {
                if (Player.Items[i] is not SObject o)
                    continue;
                if (!IsWorthEating(o.Edibility, o.Category == SObject.CookingCategory, reserved(o) != null, o.sellToStorePrice()))
                    continue;
                result.Add((i, o.DisplayName, o.staminaRecoveredOnConsumption()));
            }
            return result;
        }

        /// <summary>体力低于 80% 才算“吃了不浪费”。</summary>
        internal static bool StaminaLowEnoughToEat(float stamina, float maxStamina) => stamina < maxStamina * 0.8f;

        /// <summary>
        /// 这样东西值得当零食吃掉：能吃（Edibility 大于 0）、不是料理（留着当救命的）、没标【留着】、
        /// 一个卖不到 50g（值钱的鱼不当零食吃，trash_item 本来就拦着）。
        /// </summary>
        internal static bool IsWorthEating(int edibility, bool isCooking, bool reserved, int sellPrice) =>
            edibility > 0 && !isCooking && !reserved && sellPrice < 50;

        /// <summary>“海草、红皮藻可以直接 eat（+13、+38 体力）”；没有值得吃的返回 null。</summary>
        internal static string EatInsteadHint()
        {
            var food = WorthEating();
            if (food.Count == 0)
                return null;
            return $"{string.Join("、", food.Take(4).Select(f => $"{f.name}（+{f.stamina} 体力）"))}可以直接 eat：回体力、又腾出格子，比扔掉、卖掉划算";
        }

        private static string TrashValueWhy(Item item)
        {
            if (item is StardewValley.Objects.Ring)
                return "是戒指";
            if (item is not SObject o)
                return "不是普通物品";
            string what = o.Category switch
            {
                SObject.GemCategory => "是宝石",
                SObject.mineralsCategory => "是矿物",
                SObject.metalResources => "是矿石/锭/煤炭（升级工具、做东西要用）",
                SObject.CookingCategory => "是料理（能回血回体力）",
                SObject.artisanGoodsCategory => "是工匠品",
                _ => o.Type == "Arch" ? "是古物（可以捐博物馆）" : null
            };
            if (what != null)
                return what;
            int price = o.sellToStorePrice();
            return price >= 50 ? $"一个能卖 {price}g" : null;
        }

        public IEnumerable<object> TrashItem(string itemSpec, int? count, bool force = false)
        {
            int idx = Util.FindItemIndex(itemSpec, i => i is not Tool && i.canBeTrashed());
            if (idx < 0)
            {
                yield return ActionResult.Fail($"背包里没有能扔的“{itemSpec}”（工具、武器、任务物品不能扔）" + Util.NotFoundHint(itemSpec, i => i is not Tool && i.canBeTrashed()));
                yield break;
            }
            if (ReservedChecker()(Player.Items[idx]) is string reservedWhy && (!force || reservedWhy == PlayerReserved))
            {
                yield return ActionResult.Fail($"{Player.Items[idx].DisplayName} 是{reservedWhy}的，别扔，扔别的（石头、泥土、杂物）。{(reservedWhy == PlayerReserved ? "" : ForceHint)}");
                yield break;
            }
            var item = Player.Items[idx];
            // 能吃、体力又不满：吃了比扔划算（海草被扔了两次）。体力满了才让扔；force 照旧能扔
            if (!force && WorthEating().FirstOrDefault(f => f.slot == idx) is { name: not null } eat)
            {
                yield return ActionResult.Fail($"{eat.name} 能吃（+{eat.stamina} 体力，你现在 {(int)Player.Stamina}/{Player.MaxStamina}）：用 eat 吃掉，既回体力又腾格子，比扔掉划算。"
                    + $"体力够满、就是想扔，再调用一次并传 force=true");
                yield break;
            }
            // 值钱的（宝石、矿石、锭、古物、料理、工匠品、戒指，或者一个就卖 50g 以上的）不扔：
            // 背包满了扔东西时很容易按旧的格号扔错，扔掉了就回不来了
            if (!force && TrashValueWhy(item) is string valuable)
            {
                var junk = Player.Items.Where(i => i != null && i is not Tool && i.canBeTrashed() && TrashValueWhy(i) == null && ReservedChecker()(i) == null)
                    .OrderBy(i => i is SObject o ? o.sellToStorePrice() * i.Stack : 0).Take(6)
                    .Select(i => $"{Player.Items.IndexOf(i)}:{i.DisplayName}x{i.Stack}").ToList();
                yield return ActionResult.Fail($"{idx}:{item.DisplayName}x{item.Stack} {valuable}，没有扔。"
                    + (junk.Count > 0 ? $"能扔的不值钱的东西：{string.Join("、", junk)}" : "背包里没有不值钱的东西可扔：回去把东西存进箱子（travel_to Farm 会自动收），或者先 eat 吃掉食物")
                    + $"。{ForceHint}");
                yield break;
            }
            int n = Math.Clamp(count ?? item.Stack, 1, item.Stack);
            string name = item.DisplayName;
            Item gone;
            if (n >= item.Stack)
            {
                gone = item;
                Player.Items[idx] = null;
            }
            else
            {
                gone = item.getOne();
                gone.Stack = n;
                item.Stack -= n;
            }
            int money = Player.Money;
            Utility.trashItem(gone);
            string refund = Player.Money > money ? $"，垃圾桶退了 {Player.Money - money}g" : "";
            int sameLeft = Player.Items.Where(i => i != null && i.QualifiedItemId == gone.QualifiedItemId).Sum(i => i.Stack);
            string more = sameLeft > 0 ? $"；背包里还有 {sameLeft} 个同名的（别的品质或别的格，trash_item 一次只扔一格，要扔就再调一次）" : "";
            string eatHint = EatInsteadHint() is string eh ? $"。下次可以先吃：{eh}" : "";
            yield return ActionResult.Success($"扔掉了 {name} x{n}{refund}。背包空位 {Player.Items.Count(i => i == null)} 个{more}{eatHint}");
        }

        /// <summary>校验并计算 drop_item 的丢弃数量。纯逻辑，便于单测。</summary>
        internal static (int count, string error) ResolveDropCount(int? requested, int stack)
        {
            if (stack <= 0)
                return (0, "这一格没有可丢的物品");
            if (requested.HasValue && requested.Value <= 0)
                return (0, "丢弃数量必须大于 0");
            return (Math.Clamp(requested ?? stack, 1, stack), null);
        }

        /// <summary>按名字查找在线的其他玩家（支持主机/房主/队友等泛指）。</summary>
        private static Farmer FindOnlineOtherPlayer(string spec, out string error)
        {
            error = null;
            if (!Context.IsMultiplayer)
            {
                error = "现在不是联机模式，没有其他玩家可给；想直接丢到地上请不要传 to";
                return null;
            }
            var onlineOthers = Game1.getOnlineFarmers().Where(f => f != null && !f.IsLocalPlayer).ToList();
            if (onlineOthers.Count == 0)
            {
                error = "现在没有其他玩家在线";
                return null;
            }
            string q = (spec ?? "").Trim();
            if (q.Length == 0 || q.Equals("any", StringComparison.OrdinalIgnoreCase) || q is "队友" or "最近" or "别人")
                return OtherPlayer() ?? onlineOthers[0];
            if (q.Equals("host", StringComparison.OrdinalIgnoreCase) || q is "主机" or "房主")
                return onlineOthers.FirstOrDefault(f => f.IsMainPlayer) ?? onlineOthers[0];
            var found = MatchFarmer(onlineOthers, q);
            if (found != null)
                return found;
            error = $"找不到在线玩家“{spec}”（当前在线的其他玩家：{string.Join("、", onlineOthers.Select(f => f.Name))}）";
            return null;
        }

        /// <summary>把背包里的物品丢到地上（原版与拖拽出背包一致，设置 DroppedByPlayerID 让联机队友能优先捡起）。传 to 时走到对方身边面向对方丢出，可附带 message 和 emote 一步完成送礼。</summary>
        public IEnumerable<object> DropItem(string itemSpec, int? count, string to = null, bool force = false, string message = null, string emote = null)
        {
            if (Blocked(out string blockedWhy))
            {
                yield return ActionResult.Fail(blockedWhy);
                yield break;
            }
            int idx = Util.FindItemIndex(itemSpec, i => i.canBeDropped());
            if (idx < 0)
            {
                int anyIdx = Util.FindItemIndex(itemSpec);
                if (anyIdx >= 0 && Player.Items[anyIdx] is Item nonDrop)
                    yield return ActionResult.Fail($"“{nonDrop.DisplayName}”不能丢到地上（工具、任务物品等原版游戏不允许丢弃）");
                else
                    yield return ActionResult.Fail($"背包里没有能丢到地上的“{itemSpec}”" + Util.NotFoundHint(itemSpec, i => i.canBeDropped()));
                yield break;
            }
            var itemRef = Player.Items[idx];
            var (wantCount, countErr) = ResolveDropCount(count, itemRef.Stack);
            if (countErr != null)
            {
                yield return ActionResult.Fail(countErr);
                yield break;
            }
            bool givingToPlayer = !string.IsNullOrWhiteSpace(to);
            if (!givingToPlayer && !force && ReservedChecker()(itemRef) is string reservedWhy)
            {
                yield return ActionResult.Fail($"{itemRef.DisplayName} 是{reservedWhy}的，没有丢到地上。{(reservedWhy == PlayerReserved ? "" : ForceHint)}");
                yield break;
            }

            string targetName = null;
            if (givingToPlayer)
            {
                var target = FindOnlineOtherPlayer(to, out string findErr);
                if (target == null)
                {
                    yield return ActionResult.Fail(findErr);
                    yield break;
                }
                long targetId = target.UniqueMultiplayerID;
                targetName = string.IsNullOrWhiteSpace(target.Name) ? "对方" : target.Name;
                var o = new Outcome();
                for (int attempt = 0; attempt < 15; attempt++)
                {
                    target = Game1.getOnlineFarmers().FirstOrDefault(f => f != null && f.UniqueMultiplayerID == targetId);
                    if (target == null)
                    {
                        yield return ActionResult.Fail($"{targetName} 下线了，没有丢出物品");
                        yield break;
                    }
                    var where = target.currentLocation;
                    if (where?.NameOrUniqueName != Loc.NameOrUniqueName)
                    {
                        if (where == null || Game1.isFestival() || where.IsTemporary)
                        {
                            yield return ActionResult.Fail($"{targetName} 现在在节日或者临时地点，等对方出来再给");
                            yield break;
                        }
                        foreach (var s in TravelInner(where.NameOrUniqueName, o, exactName: true))
                            yield return s;
                        if (!o.Ok)
                        {
                            yield return ActionResult.Fail($"{targetName} 在 {where.NameOrUniqueName}，走不过去：{o.Message}");
                            yield break;
                        }
                        yield return null;
                        continue;
                    }
                    if (Util.Manhattan(Player.TilePoint, target.TilePoint) <= 2)
                        break;
                    var goals = Pathfinder.AdjacentStandTiles(Loc, target.TilePoint);
                    var path = goals.Count > 0 ? Pathfinder.FindPath(Loc, Player.TilePoint, goals, 8000) : null;
                    if (path == null || path.Count < 2)
                    {
                        foreach (var s in WaitTicks(15))
                            yield return s;
                        continue;
                    }
                    foreach (var s in WalkPath(path.Take(8).ToList(), o))
                        yield return s;
                    o.Succeed();
                }
                if (Blocked(out blockedWhy))
                {
                    yield return ActionResult.Fail(blockedWhy);
                    yield break;
                }
                target = Game1.getOnlineFarmers().FirstOrDefault(f => f != null && f.UniqueMultiplayerID == targetId);
                if (target == null || target.currentLocation?.NameOrUniqueName != Loc.NameOrUniqueName)
                {
                    yield return ActionResult.Fail($"到了以后找不到 {targetName}，没有丢出物品");
                    yield break;
                }
                Face(target.TilePoint);
            }

            // 走路过程中背包格号可能变了，重新核对
            idx = Player.Items.IndexOf(itemRef);
            if (idx < 0 || itemRef.Stack <= 0)
                idx = Util.FindItemIndex(itemSpec, i => i.canBeDropped());
            if (idx < 0)
            {
                yield return ActionResult.Fail($"背包里找不到原来的“{itemSpec}”了");
                yield break;
            }
            var item = Player.Items[idx];
            int n = Math.Clamp(wantCount, 1, item.Stack);
            string name = item.DisplayName;
            Item dropped;
            if (n >= item.Stack)
            {
                dropped = item;
                Player.Items[idx] = null;
            }
            else
            {
                dropped = item.getOne();
                dropped.Stack = n;
                item.Stack -= n;
            }
            var debris = Game1.createItemDebris(dropped, Player.getStandingPosition(), Player.FacingDirection, Loc);
            if (debris != null)
                debris.DroppedByPlayerID.Value = Player.UniqueMultiplayerID;
            foreach (var s in WaitTicks(15))
                yield return s;
            if (givingToPlayer)
            {
                RecordProactiveGiftSent(Game1.Date.TotalDays);
                var extras = new List<string>();
                if (!string.IsNullOrWhiteSpace(emote) && TryPlayNamedEmote(emote, out string emoteCn))
                {
                    for (int t = 0; t < 45 && (Player.isEmoting || Player.isEmoteAnimating); t++)
                        yield return null;
                    extras.Add($"发了“{emoteCn}”表情");
                }
                if (!string.IsNullOrWhiteSpace(message) && AllowChat && Context.IsMultiplayer && Game1.chatBox != null)
                {
                    string clean = CleanChatText(message);
                    if (clean.Length > 300)
                        clean = clean.Substring(0, 300);
                    if (clean.Length > 0)
                    {
                        Game1.chatBox.textBoxEnter(clean);
                        chatAwaitingReply = false;
                        extras.Add($"说了“{clean}”");
                    }
                }
                string extraText = extras.Count > 0 ? "，" + string.Join("并", extras) : "";
                yield return ActionResult.Success($"已走到 {targetName} 旁边，把 {name} x{n} 丢在对方脚边（{Loc.NameOrUniqueName} ({Player.TilePoint.X},{Player.TilePoint.Y}) 附近），对方走近会自动捡起{extraText}");
            }
            else
                yield return ActionResult.Success($"已把 {name} x{n} 丢在地上（{Loc.NameOrUniqueName} ({Player.TilePoint.X},{Player.TilePoint.Y}) 附近）");
        }

        public IEnumerable<object> Eat(string itemSpec, bool force = false)
        {
            int idx = Util.FindItemIndex(itemSpec, i => i is SObject o && o.Edibility != -300);
            if (idx < 0)
            {
                // 列出能吃的（格号和回复多少体力），省得一格一格去试；要交的不列
                var reservedCheck = ReservedChecker();
                var edible = Player.Items
                    .Select((item, i) => (item, i))
                    .Where(x => x.item is SObject o && o.Edibility > 0 && reservedCheck(x.item) == null)
                    .OrderByDescending(x => ((SObject)x.item).staminaRecoveredOnConsumption())
                    .Take(8)
                    .Select(x => $"{x.i}:{x.item.DisplayName}（+{((SObject)x.item).staminaRecoveredOnConsumption()} 体力）")
                    .ToList();
                yield return ActionResult.Fail($"背包里没有可以吃的“{itemSpec}”。"
                    + (edible.Count > 0 ? "能吃的：" + string.Join("、", edible) : "背包里没有能吃的东西"));
                yield break;
            }
            if (Blocked(out string why))
            {
                yield return ActionResult.Fail(why);
                yield break;
            }
            if (ReservedChecker()(Player.Items[idx]) is string reservedWhy && (!force || reservedWhy == PlayerReserved))
            {
                yield return ActionResult.Fail($"{Player.Items[idx].DisplayName} 是{reservedWhy}的，{(reservedWhy == PlayerReserved ? "" : "吃了就交不了，")}换别的吃（get_state 背包里标了【留着】的都别吃）。{(reservedWhy == PlayerReserved ? "" : ForceHint)}");
                yield break;
            }
            foreach (var s in WaitPlayerFree())
                yield return s;
            string name = Player.Items[idx].DisplayName;
            float before = Player.Stamina;
            Player.CurrentToolIndex = idx;
            // eatHeldObject 会吃 mostRecentlyGrabbedItem，不一致时会把它换到手上，所以先对齐
            Player.mostRecentlyGrabbedItem = Player.Items[idx];
            Player.isEating = false;
            Player.eatHeldObject();
            for (int i = 0; i < 300 && (Player.isEating || Player.FarmerSprite.PauseForSingleAnimation); i++)
                yield return null;
            foreach (var s in WaitTicks(20))
                yield return s;
            yield return ActionResult.Success($"吃了 {name}，体力 {(int)before} → {(int)Player.Stamina}");
        }

        // ───────────────────────── 商店 / 制作 ─────────────────────────

        private static readonly Dictionary<string, string> ShopByLocation = new(StringComparer.OrdinalIgnoreCase)
        {
            ["SeedShop"] = "SeedShop",
            ["Blacksmith"] = "Blacksmith",
            ["ScienceHouse"] = "Carpenter",
            ["FishShop"] = "FishShop",
            ["Saloon"] = "Saloon",
            ["JojaMart"] = "Joja",
            ["AnimalShop"] = "AnimalShop",
            ["AdventureGuild"] = "AdventureShop",
            ["Hospital"] = "Hospital",
        };

        /// <summary>
        /// 不是站在店主面前开的店：游戏里是对着柜台、货车、书本按动作键开，这里在对应地点直接开（条件照游戏判断）。
        /// 返回 null = 这个地点没有这类店；返回 (null, 原因) = 有但现在开不了。
        /// </summary>
        /// <summary>旅行货车在森林里是否营业（兼容联机农场工人进图前 travelingMerchantDay 尚未同步的情况）。纯逻辑，便于单测。</summary>
        internal static (bool open, string why) TravelingMerchantOpenState(bool travelingMerchantDay, bool shouldVisitToday, int timeOfDay)
        {
            if (!travelingMerchantDay && !shouldVisitToday)
                return (false, "旅行货车只在周五、周日来森林（夜市期间在沙滩），今天没有");
            if (timeOfDay >= 2000)
                return (false, "旅行货车 20:00 就收摊了");
            return (true, null);
        }

        private (string shopId, string why)? SpecialShopHere()
        {
            if (Game1.isFestival())
                return null;
            switch (Loc)
            {
                case Forest forest:
                {
                    var (open, why) = TravelingMerchantOpenState(forest.travelingMerchantDay, forest.ShouldTravelingMerchantVisitToday(), Game1.timeOfDay);
                    return open ? ("Traveler", null) : (null, why);
                }
                case Sewer:
                    return ("ShadowShop", null);
                case Club:
                    return ("Casino", null);
                case IslandNorth north:
                    return north.traderActivated.Value ? ("IslandTrade", null) : (null, "岛上商人还没请来：先在姜岛北边给鹦鹉 10 颗金色核桃（feed_parrot which=Trader）");
                case VolcanoDungeon { level.Value: 5 }:
                    return Player.canUnderstandDwarves ? ("VolcanoShop", null) : (null, "火山里的矮人说矮人语，要先拿到矮人语翻译书（矿洞里的四张矮人卷轴捐给博物馆）");
                case Mine:
                    return Player.canUnderstandDwarves ? ("Dwarf", null) : (null, "矿洞口的矮人说矮人语，要先拿到矮人语翻译书（四张矮人卷轴捐给博物馆）");
                case Desert and not DesertFestival:
                    return ("DesertTrade", null);
            }
            return Loc.Name switch
            {
                "QiNutRoom" => ("QiGemShop", null),
                "SandyHouse" => ("Sandy", null),
                _ => null,
            };
        }

        /// <summary>
        /// 不在原版柜台表里的店：玩家实际按动作键的那一格。坐标来自游戏代码（各地点的 checkAction）：
        /// 货车是车头右下那格；姜岛商人 Buildings 层 2074 号图块；火山矮人看 VolcanoShop 那格；
        /// 沙漠商人在 (41~42,24)；矿洞矮人、科罗布斯是村民，按他站的格子；其余的按柜台 Action 找。
        /// </summary>
        private Point? SpecialShopCounter(string id)
        {
            switch (id)
            {
                case "Traveler" when Loc is Forest forest:
                {
                    var cart = forest.GetTravelingMerchantCartTile();
                    return new Point(cart.X + 4, cart.Y + 1);
                }
                case "Traveler":
                    return FindCounter(Loc, new[] { "TravelingMerchant", "Traveler" });
                case "DesertTrade":
                    return FindCounter(Loc, new[] { "OpenShop DesertTrade", "DesertTrade" }) ?? new Point(41, 24);
                case "IslandTrade":
                    return FindTileIndex(Loc, "Buildings", 2074);
                case "Dwarf":
                    return Loc.characters.FirstOrDefault(c => c.Name == "Dwarf")?.TilePoint;
                case "ShadowShop":
                    return Loc.characters.FirstOrDefault(c => c.Name == "Krobus")?.TilePoint;
                case "VolcanoShop":
                    return Loc.characters.FirstOrDefault(c => c.Name.Contains("Dwarf"))?.TilePoint ?? FindCounter(Loc, new[] { "VolcanoShop" });
            }
            return CounterActions.TryGetValue(id, out var acts) ? FindCounter(Loc, acts) : null;
        }

        /// <summary>某一层上图块号是 index 的第一格（找不到返回 null）。</summary>
        private static Point? FindTileIndex(GameLocation loc, string layer, int index)
        {
            int w = Pathfinder.MapWidth(loc), h = Pathfinder.MapHeight(loc);
            for (int x = 0; x < w; x++)
                for (int y = 0; y < h; y++)
                    if (loc.getTileIndexAt(x, y, layer) == index)
                        return new Point(x, y);
            return null;
        }

        /// <summary>这些店在哪开（不在那里时告诉 AI 先 travel_to 过去）。</summary>
        private static readonly Dictionary<string, string> SpecialShopWhere = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Traveler"] = "森林 Forest（周五、周日；夜市在沙滩，沙漠节在沙漠）",
            ["HatMouse"] = "煤矿森林 Forest 西南角废弃小屋（达成任意 1 个成就后全天营业，卖帽子）",
            ["ShadowShop"] = "下水道 Sewer（科罗布斯，要生锈钥匙）",
            ["Casino"] = "沙漠赌场 Club（要会员卡）",
            ["IslandTrade"] = "姜岛北边 IslandNorth",
            ["VolcanoShop"] = "火山第 5 层 VolcanoDungeon5",
            ["Dwarf"] = "矿洞口 Mine",
            ["DesertTrade"] = "沙漠 Desert",
            ["QiGemShop"] = "齐先生的核桃房 QiNutRoom",
            ["Sandy"] = "沙漠绿洲 SandyHouse",
        };
        private static readonly ICollection<string> SpecialShopIds = SpecialShopWhere.Keys;

        /// <summary>把常见中文/口语店名归一成标准 shop_id（目前用于帽子店）。纯逻辑，便于单测。</summary>
        internal static string NormalizeShopAlias(string shopId)
        {
            if (string.IsNullOrWhiteSpace(shopId))
                return shopId;
            string s = shopId.Trim();
            return s.ToLowerInvariant() switch
            {
                "帽子店" or "帽子鼠" or "帽子老鼠" or "hat mouse" or "hatshop" or "hat shop" => "HatMouse",
                _ => s
            };
        }

        /// <summary>
        /// 判定特殊商店（旅行货车/科罗布斯/沙漠商人等）与同地图上其他 OpenShop 柜台的优先级，
        /// 避免旅行货车未营业时抢先报错、挡住同一张图（如 Forest）里帽子店或其他模组摊位。纯逻辑，便于单测。
        /// </summary>
        internal static (string openSpecial, string failMsg, bool fallThrough) ResolveSpecialShopChoice(
            string requestedId, (string id, string why)? special, IReadOnlyList<string> otherShopIds)
        {
            string req = NormalizeShopAlias(requestedId)?.Trim() ?? "";
            bool hasReq = req.Length > 0;
            bool reqIsSpecial = hasReq && SpecialShopIds.Contains(req);
            bool hasOthers = otherShopIds != null && otherShopIds.Count > 0;
            bool reqMatchesOther = hasReq && hasOthers && otherShopIds.Any(id => id.Equals(req, StringComparison.OrdinalIgnoreCase));

            if (special is not var (specialId, specialWhy))
                return (null, null, true);

            if (specialId == null)
            {
                if (reqMatchesOther)
                    return (null, null, true);
                // 特殊商店今天未开：只有明确点名特殊店，或本地没有其他 OpenShop 时才报错；否则交给后面的 OpenShop 流程
                if (reqIsSpecial || (!hasReq && !hasOthers))
                    return (null, specialWhy, false);
                return (null, null, true);
            }

            if (hasReq)
            {
                if (req.Equals(specialId, StringComparison.OrdinalIgnoreCase))
                    return (specialId, null, false);
                if (reqMatchesOther)
                    return (null, null, true);
                if (reqIsSpecial)
                    return (null, $"{req} 不在这里，这里的店是 {specialId}", false);
                return (null, null, true);
            }

            if (!hasOthers)
                return (specialId, null, false);

            var allNames = new List<string> { specialId };
            allNames.AddRange(otherShopIds);
            return (null, $"这里有 {allNames.Count} 家店，用 shop_id 选一家：{string.Join("；", allNames)}", false);
        }

        public IEnumerable<object> OpenShop(string shopId)
        {
            if (Game1.CurrentEvent is { isFestival: true } festival && festival.isSpecificFestival("spring13")
                && (string.IsNullOrWhiteSpace(shopId) || string.Equals(shopId.Trim(), EggFestivalShopId, StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var step in OpenEggFestivalShop(festival, shopId))
                    yield return step;
                yield break;
            }
            bool prevFestWalk = festivalWalk;
            if (Game1.CurrentEvent is { isFestival: true } festEv)
            {
                if (FestivalMainRunning(festEv))
                {
                    yield return ActionResult.Fail("节日主活动正在进行，现在不能逛商店，先 festival start 参加主活动");
                    yield break;
                }
                if (FestivalFreeRoam())
                    festivalWalk = true;
            }
            try
            {
            if (Blocked(out string blockedWhy))
            {
                yield return ActionResult.Fail(blockedWhy);
                yield break;
            }
            shopId = NormalizeShopAlias(shopId);
            if (Loc is Forest && !string.IsNullOrWhiteSpace(shopId)
                && shopId.Equals("HatMouse", StringComparison.OrdinalIgnoreCase)
                && Player.achievements.Count == 0)
            {
                yield return ActionResult.Fail("帽子店（HatMouse）在煤矿森林西南角废弃小屋，达成任意 1 个成就后才会开门");
                yield break;
            }
            // 这张地图上的店：原版表里的 + 地图上 Action OpenShop 的柜台（SVE 这类模组的店都是这么挂的）
            var here = ShopsHere(Loc);
            var (openSpecial, specialFail, fallThrough) = ResolveSpecialShopChoice(shopId, SpecialShopHere(), here.Select(s => s.Id).ToList());
            if (specialFail != null)
            {
                yield return ActionResult.Fail(specialFail);
                yield break;
            }
            if (!fallThrough && openSpecial != null)
            {
                // 和玩家一样对着柜台、货车、店主按动作键开（以前直接调 Utility.TryOpenShopMenu，等于隔空用指令开店）
                Point? special = SpecialShopCounter(openSpecial);
                if (special is not Point sc)
                {
                    yield return ActionResult.Fail($"{openSpecial} 在这里找不到柜台或者店主，没法像玩家一样走过去开");
                    yield break;
                }
                var so = new Outcome();
                foreach (var s in OpenAtCounter(sc, openSpecial, so))
                    yield return s;
                yield return so.Ok ? ActionResult.Success("已打开商店：\n" + observer.DescribeMenu()) : ActionResult.Fail(so.Message);
                yield break;
            }
            if (Loc is not DesertFestival && !string.IsNullOrWhiteSpace(shopId)
                && !here.Any(s => s.Id.Equals(shopId.Trim(), StringComparison.OrdinalIgnoreCase))
                && SpecialShopWhere.TryGetValue(shopId.Trim(), out string shopWhere))
            {
                yield return ActionResult.Fail($"{shopId} 在{shopWhere}，先 travel_to 过去再 open_shop");
                yield break;
            }
            if (string.IsNullOrWhiteSpace(shopId))
            {
                if (here.Count == 0)
                {
                    if (Loc is DesertFestival)
                    {
                        yield return ActionResult.Fail("沙漠节地图上现在没有能开的店。到营业时间、村民到柜台后再用 open_shop 查看");
                        yield break;
                    }
                    yield return ActionResult.Fail("这里没有商店（皮埃尔的店在 SeedShop，铁匠在 Blacksmith，木匠在 ScienceHouse，威利在 FishShop）。"
                        + "装了模组的店也在各自的地点，先 travel_to 过去再 open_shop");
                    yield break;
                }
                if (here.Count > 1)
                {
                    yield return ActionResult.Fail($"这里有 {here.Count} 家店，用 shop_id 选一家：{string.Join("；", here.Select(s => s.Describe()))}");
                    yield break;
                }
                shopId = here[0].Id;
            }
            shopId = shopId.Trim();
            var spot = here.FirstOrDefault(s => s.Id.Equals(shopId, StringComparison.OrdinalIgnoreCase));
            if (spot == null)
            {
                // 不是这里的店：别隔空打开（Utility.TryOpenShopMenu 不管人在哪，店主是 AnyOrNone 的模组店在哪都能开）
                if (shopId.StartsWith("DesertFestival_", StringComparison.OrdinalIgnoreCase)
                    || (Loc is DesertFestival && shopId.Equals("Traveler", StringComparison.OrdinalIgnoreCase)))
                {
                    bool today = Utility.IsPassiveFestivalDay("DesertFestival");
                    var festivalShops = Loc is DesertFestival ? here : today ? ShopsHere(Game1.getLocationFromName("DesertFestival")) : new List<ShopSpot>();
                    string available = festivalShops.Count == 0 ? "目前没有能开的摊位" : string.Join("；", festivalShops.Select(s => s.Describe()));
                    yield return ActionResult.Fail(today
                        ? $"现在开不了 {shopId}。今天沙漠节当前可用的店：{available}。" + (Loc is DesertFestival ? "" : "先 travel_to Desert 到沙漠节")
                        : $"{shopId} 需要在沙漠节地图上开，今天没有沙漠节");
                    yield break;
                }
                var shops = DataLoader.Shops(Game1.content);
                string exact = shops.Keys.FirstOrDefault(k => k.Equals(shopId, StringComparison.OrdinalIgnoreCase));
                if (exact == null)
                {
                    var near = ShopCandidates(shopId, shops.Keys, here);
                    yield return ActionResult.Fail($"没有叫“{shopId}”的店。" + (near.Count > 0 ? $"名字相近的：{string.Join("、", near)}。" : "")
                        + (here.Count > 0 ? $"这里的店：{string.Join("；", here.Select(s => s.Describe()))}" : "这里没有店，先 travel_to 到店所在的地点"));
                    yield break;
                }
                yield return ActionResult.Fail($"{exact} 不在 {Loc.NameOrUniqueName}，要走到那家店的柜台前才能开。"
                    + (here.Count > 0 ? $"这里的店：{string.Join("；", here.Select(s => s.Describe()))}" : "这里没有店"));
                yield break;
            }
            shopId = spot.Id;
            // 柜台在哪：模组店记在 spot.Tile（地图上的 Action OpenShop），原版店按 CounterActions 找
            Point? counter = spot.Tile ?? (CounterActions.TryGetValue(shopId, out var acts) ? FindCounter(Loc, acts) : null);
            if (counter is not Point c)
            {
                yield return ActionResult.Fail($"{shopId} 在这张地图上找不到柜台，没法像玩家一样走过去开");
                yield break;
            }
            // 同一家店有好几处柜台时（SVE 的 JojaMart 左右各一处，只有一处有人看店）：离玩家近的先试，没开再试下一处
            var tries = new List<Point> { c };
            if (spot.Counters.Count > 1)
            {
                var me = Player.TilePoint;
                tries = GroupCounters(spot.Counters).OrderBy(g => Util.Manhattan(g, me)).ToList();
            }
            string lastWhy = null;
            foreach (var counterTry in tries)
            {
                var go = new Outcome();
                foreach (var s in OpenAtCounter(counterTry, shopId, go))
                    yield return s;
                if (go.Ok)
                {
                    string prefix = claimedUpgradeNote != null ? claimedUpgradeNote + "；" : "";
                    yield return ActionResult.Success(prefix + "已打开商店：\n" + observer.DescribeMenu());
                    yield break;
                }
                if (claimedUpgradeNote != null)
                {
                    yield return ActionResult.Success(claimedUpgradeNote);
                    yield break;
                }
                lastWhy = go.Message;
                foreach (var s in CloseDialogues())
                    yield return s;
            }
            yield return ActionResult.Fail(tries.Count > 1 ? $"{shopId} 的 {tries.Count} 处柜台都试了，没开：{lastWhy}" : lastWhy);
            }
            finally
            {
                festivalWalk = prevFestWalk;
            }
        }

        /// <summary>
        /// 把挨在一起的柜台格并成一处（SVE 的柜台是竖着的三格），每处留最中间那格做代表；隔得超过 2 格的算另一处。
        /// </summary>
        internal static List<Point> GroupCounters(IEnumerable<Point> tiles)
        {
            var groups = new List<List<Point>>();
            foreach (var t in tiles.OrderBy(t => t.X).ThenBy(t => t.Y))
            {
                var g = groups.FirstOrDefault(g => g.Any(o => Math.Max(Math.Abs(o.X - t.X), Math.Abs(o.Y - t.Y)) <= 2));
                if (g == null)
                    groups.Add(new List<Point> { t });
                else
                    g.Add(t);
            }
            return groups.Select(g => g.OrderBy(t => t.Y).ElementAt(g.Count / 2)).ToList();
        }

        /// <summary>
        /// 原版每家店柜台上的 Action（地图 Buildings 层）：和手动一样走到柜台前按动作键开店，不再直接调 Utility.TryOpenShopMenu。
        /// 直接调那个函数等于“隔空用指令开店”：在服务器上不是正常玩家能做的事，店主不在、不在营业时间、甚至人不在店里都能开。
        /// </summary>
        private static readonly Dictionary<string, string[]> CounterActions = new(StringComparer.OrdinalIgnoreCase)
        {
            ["SeedShop"] = new[] { "Buy General", "Buy" },
            ["Blacksmith"] = new[] { "Blacksmith" },
            ["Carpenter"] = new[] { "Carpenter" },
            ["FishShop"] = new[] { "Buy Fish", "Buy" },
            ["Saloon"] = new[] { "Saloon" },
            ["Joja"] = new[] { "JojaShop" },
            ["AnimalShop"] = new[] { "AnimalShop" },
            ["AdventureShop"] = new[] { "AdventureShop" },
            ["Hospital"] = new[] { "HospitalShop" },
            ["Sandy"] = new[] { "Buy Sandy", "Buy" },
            ["QiGemShop"] = new[] { "QiGemShop" },
            ["Casino"] = new[] { "ClubShop" },
        };

        /// <summary>柜台格子：Buildings 层的 Action 以这些开头（完整匹配“Buy Fish”，或者只看第一个词）。找不到返回 null。</summary>
        private static Point? FindCounter(GameLocation loc, string[] actions)
        {
            int w = Pathfinder.MapWidth(loc), h = Pathfinder.MapHeight(loc);
            foreach (string want in actions)
                for (int x = 0; x < w; x++)
                    for (int y = 0; y < h; y++)
                    {
                        string a = loc.doesTileHaveProperty(x, y, "Action", "Buildings");
                        if (a == null)
                            continue;
                        if (want.Contains(' ') ? a.StartsWith(want, StringComparison.OrdinalIgnoreCase)
                                               : a.Split(' ')[0].Equals(want, StringComparison.OrdinalIgnoreCase))
                            return new Point(x, y);
                    }
            return null;
        }

        /// <summary>
        /// 像玩家一样开店：走到柜台旁边、面朝柜台、按动作键（GameLocation.checkAction 走的就是游戏自己的开店逻辑，会看店主在不在、营业时间）。
        /// 弹出“买东西 / 升级 / 离开”这类选择时选买东西那项。开出来是商店就成功；弹的是普通对话（店主不在、关门）就把原话交回去。
        /// </summary>
        private string claimedUpgradeNote;

        private IEnumerable<object> OpenAtCounter(Point counter, string what, Outcome o, Event festival = null)
        {
            claimedUpgradeNote = null;
            bool needSouth = what == "Blacksmith";
            // 柜台多半是墙里的一格：上下左右常常没地方站（铁匠铺的柜台只能从斜下方或正南面点）。
            var stands = CounterStandTiles(counter, needSouth);
            if (stands.Count == 0)
            {
                o.Fail($"走不到{what}的柜台 ({counter.X},{counter.Y})：柜台四周（含斜角）都没有能站的格子");
                yield break;
            }
            if (!(NextTo(counter) && (!needSouth || Player.TilePoint.Y > counter.Y)))
            {
                foreach (var s in GoToAny(stands, o, $"{what}的柜台 ({counter.X},{counter.Y})"))
                    yield return s;
                if (!o.Ok)
                {
                    o.Fail($"走不到{what}的柜台 ({counter.X},{counter.Y})：{o.Message}");
                    yield break;
                }
            }
            Face(counter);
            if (festival != null && (Game1.CurrentEvent != festival || !FestivalFreeRoam() || FestivalMainRunning(festival)))
            {
                o.Fail("节日状态已变化，无法开摊位");
                yield break;
            }
            if (Blocked(out string why))
            {
                o.Fail(why);
                yield break;
            }
            var claiming = what == "Blacksmith" && Player.daysLeftForToolUpgrade.Value <= 0 ? Player.toolBeingUpgraded.Value : null;
            Loc.checkAction(new xLocation(counter.X, counter.Y), Game1.viewport, Player);
            if (claiming != null && Player.toolBeingUpgraded.Value == null)
            {
                foreach (var s in WaitBlacksmithPickup(claiming))
                    yield return s;
                claimedUpgradeNote = $"已取回 {claiming.DisplayName}";
                Loc.checkAction(new xLocation(counter.X, counter.Y), Game1.viewport, Player);
            }
            for (int t = 0; t < 60 && Game1.activeClickableMenu == null; t++)
                yield return null;
            // 罗宾、克林特、玛妮这类柜台会先问“买东西 / 升级 / 离开”：选买东西那一项；展览会星星币兑换摊位是“是 / 否”
            if (Game1.activeClickableMenu is DialogueBox { isQuestion: true } ask && ask.responses != null)
            {
                bool inFest = Game1.CurrentEvent is { isFestival: true };
                int shop = Array.FindIndex(ask.responses, r => r.responseKey is "Shop" or "Supplies" or "Buy" or "Purchase"
                    || (inFest && r.responseKey is "Yes" or "yes"));
                if (shop >= 0)
                {
                    for (int t = 0; t < 60 && (ask.transitioning || ask.safetyTimer > 0); t++)
                        yield return null;
                    ask.selectedResponse = shop;
                    ask.receiveLeftClick(0, 0);
                    for (int t = 0; t < 60 && Game1.activeClickableMenu is not ShopMenu; t++)
                        yield return null;
                }
            }
            foreach (var s in WaitTicks(10))
                yield return s;
            if (Game1.activeClickableMenu is ShopMenu openedShop)
            {
                if (Loc is DesertFestival && !string.Equals(openedShop.ShopId, what, StringComparison.OrdinalIgnoreCase))
                {
                    openedShop.exitThisMenu();
                    o.Fail($"{what} 没开，柜台现在开的是 {openedShop.ShopId}。再用 open_shop 查看现在能开的店");
                }
                else
                    o.Succeed();
            }
            else if (Game1.activeClickableMenu is DialogueBox db)
            {
                string text = db.getCurrentString();
                o.Fail($"{what}没开：{text}");
            }
            else if (what == "Festival_StardewValleyFair_StarTokens")
                o.Fail($"{what}没开：星星币兑换摊位的奖品可能已经全部换完");
            else
                o.Fail($"{what}没开：对着柜台 ({counter.X},{counter.Y}) 按了动作键，没弹出商店（店主不在柜台或者不在营业时间）");
        }

        /// <summary>这张地图上的一家店：Data/Shops 里的 id，柜台格子（原版按地点开的店没有柜台格子），显示名。</summary>
        internal sealed record ShopSpot(string Id, Point? Tile, string Name)
        {
            /// <summary>这家店在这张地图上所有的柜台格（可能是几处）；开店时离玩家近的先试。</summary>
            public List<Point> Counters { get; init; } = new();

            public string Describe() => (Name != null && Name != Id ? $"{Name}（{Id}）" : Id) + (Tile is Point t ? $" 柜台 ({t.X},{t.Y})" : "");
        }

        /// <summary>
        /// 当前地图上能开的店：原版按地点开的（ShopByLocation）+ 地图 Buildings 层上 Action OpenShop 的柜台（SVE 等模组都是这么挂店的）。
        /// 只认 Data/Shops 里真有的 id。缓存柜台格，沙漠节的营业时间和看摊村民每次重查。
        /// </summary>
        internal static List<ShopSpot> ShopsHere(GameLocation loc)
        {
            var list = new List<ShopSpot>();
            if (loc?.Map == null)
                return list;
            var shops = DataLoader.Shops(Game1.content);
            var festEv = Game1.CurrentEvent is { isFestival: true } ev && loc == Game1.currentLocation ? ev : null;
            // 地图上挂了 Action OpenShop 的柜台先算：模组改过的原版店（SVE 的 JojaMart 柜台是 “OpenShop Joja …”，没有原版的 JojaShop）也能找到柜台
            var tiles = ShopTiles(loc, festEv).AsEnumerable();
            if (loc is DesertFestival)
            {
                bool open = Utility.IsPassiveFestivalOpen("DesertFestival");
                tiles = tiles.Select(t => (id: t.id switch
                {
                    "DesertVendor" => open ? loc.characters.Where(n => n.TilePoint == new Point(t.tile.X, t.tile.Y - 1))
                        .Select(n => "DesertFestival_" + n.Name).FirstOrDefault(shops.ContainsKey) : null,
                    "DesertEggShop" => open ? "DesertFestival_EggShop" : null,
                    "Traveler" => shops.TryGetValue(t.id, out var shop) &&
                        StardewValley.Internal.ShopBuilder.GetCurrentOwners(shop).FirstOrDefault() is { ClosedMessage: null } ? t.id : null,
                    _ => t.id
                }, t.tile)).Where(t => t.id != null);
            }
            if (loc is BeachNightMarket bnm)
            {
                int day = bnm.getDayOfNightMarket();
                tiles = tiles.Select(t => (id: t.id == "NightMarket_MagicBoat" ? $"Festival_NightMarket_MagicBoat_Day{day}" : t.id, t.tile));
            }
            if (loc is Forest && festEv == null)
                tiles = tiles.Where(t => !t.id.Equals("HatMouse", StringComparison.OrdinalIgnoreCase) || Game1.player?.achievements.Count > 0);
            foreach (var grp in tiles.GroupBy(t => t.id, StringComparer.OrdinalIgnoreCase))
                if (shops.ContainsKey(grp.Key) || festEv != null)
                    list.Add(new ShopSpot(grp.Key, grp.First().tile, ShopDisplayName(grp.Key)) { Counters = grp.Select(g => g.tile).ToList() });
            if (festEv == null && ShopByLocation.TryGetValue(loc.Name, out string vanilla) && shops.ContainsKey(vanilla)
                && !list.Any(s => s.Id.Equals(vanilla, StringComparison.OrdinalIgnoreCase)))
                list.Add(new ShopSpot(vanilla, null, null));
            return list;
        }

        private static readonly Dictionary<string, List<(string id, Point tile)>> shopTileCache = new();

        public static void ClearShopTileCache() => shopTileCache.Clear();

        /// <summary>记录 Buildings 层的商店柜台格。节日地图、夜市商船与沙漠节摊位都在这里登记。</summary>
        private static List<(string id, Point tile)> ShopTiles(GameLocation loc, Event festEv = null)
        {
            string key = loc.NameOrUniqueName + "#" + Pathfinder.MapWidth(loc) + "x" + Pathfinder.MapHeight(loc)
                + (festEv != null ? "@" + festEv.id : "");
            if (shopTileCache.TryGetValue(key, out var cached))
                return cached;
            var found = new List<(string, Point)>();
            var layer = loc.Map.GetLayer("Buildings");
            if (layer != null)
                for (int x = 0; x < layer.LayerWidth; x++)
                    for (int y = 0; y < layer.LayerHeight; y++)
                    {
                        string action = loc.doesTileHaveProperty(x, y, "Action", "Buildings");
                        string id = null;
                        if (action != null)
                        {
                            string[] parts = action.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length >= 2 && parts[0].Equals("OpenShop", StringComparison.OrdinalIgnoreCase))
                                id = festEv != null ? ResolveFestivalShopId(festEv.id, parts[1]) : parts[1];
                            else if (festEv != null && parts.Length >= 2 && parts[0].Equals("Shop", StringComparison.OrdinalIgnoreCase))
                                id = ResolveFestivalShopId(festEv.id, parts[1]);
                        }
                        if (festEv != null && id == null && festEv.isSpecificFestival("fall16")
                            && loc.getTileIndexAt(new xLocation(x, y), "Buildings", "untitled tile sheet") is 510 or 511)
                            id = "Festival_StardewValleyFair_StarTokens";
                        if (festEv == null && loc is Forest && id == null && loc.getTileIndexAt(new xLocation(x, y), "Buildings", "outdoors") == 1972)
                            id = "HatMouse";
                        if (festEv == null && loc is BeachNightMarket && id == null)
                        {
                            int nmTile = loc.getTileIndexAt(new xLocation(x, y), "Buildings", "night market");
                            id = nmTile switch
                            {
                                595 => "Festival_NightMarket_DecorationBoat",
                                399 => "Traveler",
                                70 => "NightMarket_MagicBoat",
                                _ => null
                            };
                        }
                        if (festEv == null && loc is DesertFestival)
                        {
                            if (action is "DesertVendor" or "DesertEggShop")
                                id = action;
                            else if (loc.getTileIndexAt(new xLocation(x, y), "Buildings", "desert-festival") is 796 or 797)
                                id = "Traveler";
                            else if (y == 24 && x is 41 or 42 && layer.Tiles[x, y] == null)
                                id = "DesertTrade";
                        }
                        // 同一家店常有好几个柜台格（SVE 的 JojaMart 左右两处各三格，只有一处有人看店）：全记下来，开店时挨个试
                        if (id != null)
                            found.Add((id, new Point(x, y)));
                    }
            shopTileCache[key] = found;
            return found;
        }

        /// <summary>店主的名字（比如 SVE 的“HighlandsDwarf”换成村民显示名），拿不到就返回 null。</summary>
        private static string ShopDisplayName(string id)
        {
            if (id.Equals("HatMouse", StringComparison.OrdinalIgnoreCase))
                return "帽子店";
            if (id.Equals("Festival_StardewValleyFair_StarTokens", StringComparison.OrdinalIgnoreCase))
                return "星星币兑换摊位";
            if (id.Equals("Festival_FestivalOfIce_TravelingMerchant", StringComparison.OrdinalIgnoreCase))
                return "旅行货车摊位";
            if (id.Equals("Festival_NightMarket_DecorationBoat", StringComparison.OrdinalIgnoreCase))
                return "装饰船";
            if (id.StartsWith("Festival_NightMarket_MagicBoat", StringComparison.OrdinalIgnoreCase))
                return "魔法商船";
            if (id.StartsWith("Festival_", StringComparison.OrdinalIgnoreCase) && id.EndsWith("_Pierre", StringComparison.OrdinalIgnoreCase))
                return "皮埃尔节日摊位";
            try
            {
                var owner = DataLoader.Shops(Game1.content)[id].Owners?.FirstOrDefault(o => o.Name is not ("AnyOrNone" or "Any" or "None"));
                return owner == null ? null : Game1.getCharacterFromName(owner.Name)?.displayName ?? owner.Name;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>店 id 写错时的候选：这里的店优先，再从全部店里挑名字相近的，最多 5 个。</summary>
        internal static List<string> ShopCandidates(string want, IEnumerable<string> all, List<ShopSpot> here)
        {
            string w = want.Trim();
            var pool = here.Select(s => s.Id).Concat(all).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return pool
                .Select(id => (id, score: Util.NameScore(w, id)))
                .Where(t => t.score > 0)
                .OrderByDescending(t => t.score).ThenBy(t => t.id.Length)
                .Take(5).Select(t => t.id).ToList();
        }

        private static ISalable FindSalable(ShopMenu shop, string spec)
        {
            if (int.TryParse(spec, out int i))
            {
                var visible = shop.forSale.Where(s => shop.itemPriceAndStock.ContainsKey(s)).ToList();
                return i >= 0 && i < visible.Count ? visible[i] : null;
            }
            return shop.forSale.FirstOrDefault(s => s.DisplayName.Equals(spec, StringComparison.OrdinalIgnoreCase) || s.Name.Equals(spec, StringComparison.OrdinalIgnoreCase))
                ?? shop.forSale.FirstOrDefault(s => s.DisplayName.Contains(spec, StringComparison.OrdinalIgnoreCase) || s.Name.Contains(spec, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>已学会、做出来就是这件商品的制作配方（不含烹饪）；没有返回 null。</summary>
        private static CraftingRecipe KnownRecipeFor(ISalable salable)
        {
            if (salable is StardewValley.Object { IsRecipe: true })
                return null;
            foreach (string key in Player.craftingRecipes.Keys)
            {
                try
                {
                    var recipe = new CraftingRecipe(key);
                    if (recipe.createItem()?.QualifiedItemId == salable.QualifiedItemId)
                        return recipe;
                }
                catch { /* 坏配方（别的模组删了物品）跳过 */ }
            }
            return null;
        }

        public IEnumerable<object> Buy(string spec, int count, bool force = false, int? baitTarget = null)
        {
            if (Game1.activeClickableMenu is not ShopMenu shop)
            {
                yield return ActionResult.Fail("没有打开商店，先用 open_shop");
                yield break;
            }
            var salable = FindSalable(shop, spec);
            if (salable == null || !shop.itemPriceAndStock.TryGetValue(salable, out var info))
            {
                // 名字写错（真机：“防风种子”，店里是“防风草种子”）：给店里名字相近的几样
                var near = shop.forSale.Where(s => shop.itemPriceAndStock.ContainsKey(s))
                    .Select(s => (name: s.DisplayName, score: Math.Max(Util.NameScore(spec, s.DisplayName), Util.NameScore(spec, s.Name))))
                    .Where(t => t.score > 0).OrderByDescending(t => t.score)
                    .Select(t => t.name).Distinct().Take(3).ToList();
                yield return ActionResult.Fail($"商店里没有“{spec}”" + (near.Count > 0 ? $"。名字相近的：{string.Join("、", near)}（照着写全名，或者写商品序号）" : "。商品列表看 get_state 的当前界面"));
                yield break;
            }
            count = Math.Clamp(count, 1, 999);
            if (info.Stock != int.MaxValue)
                count = Math.Min(count, info.Stock);
            if (count <= 0)
            {
                yield return ActionResult.Fail("已经卖完了");
                yield break;
            }
            if (salable is SObject { Category: SObject.baitCategory, IsRecipe: false })
            {
                var rod = BestFishingRod();
                if (rod?.CanUseBait() != true)
                    rod = null;
                int carried = FishingBaitOwned(rod);
                int stored = FishingBaitStored(rod);
                int target = baitTarget ?? DefaultFishingBaitCount;
                count = Math.Min(count, BaitPurchaseShortfall(target, carried, stored));
                if (count == 0)
                {
                    yield return ActionResult.Fail($"鱼饵库存够用：鱼竿和背包 {carried} 个，箱子 {stored} 个，目标 {target} 个。需要时用 take_items 先取箱里的鱼饵");
                    yield break;
                }
            }
            // 已读过的能力书（或一次买多本能力书）先拦下，避免花大钱重买；买来送人或交易传 force=true
            if (salable is SObject bookItem
                && CheckBuyBookBlock(bookItem.Category, bookItem.ItemId, bookItem.DisplayName, count, Player.stats.Get(bookItem.ItemId) != 0, force) is string bookBlock)
            {
                yield return ActionResult.Fail(bookBlock);
                yield break;
            }
            // 种子：这个季节种不熟的先别买（真机春 19 日买了 36 个花椰菜种子，要长 12 天、只剩 9 天，2880g 白花）。
            // 买来留着下个季节、或者种温室的，传 force=true
            if (!force && salable is SObject seedItem && SeedWontRipen(seedItem, Game1.getFarm(), out int seedGrow, out int seedDaysLeft))
            {
                yield return ActionResult.Fail($"{salable.DisplayName} 要长 {seedGrow} 天才熟，这个季节只剩 {seedDaysLeft} 天，种在农场上换季那天会枯死，买了也白买。"
                    + "挑熟得快的种子（防风草 4 天、青豆 10 天、土豆 6 天、郁金香 6 天），或者等下个季节再买；买来种温室、姜岛农场，或者留着下个季节种，就再调用一次并传 force=true");
                yield break;
            }
            // 自动采集器每个鸡舍/畜棚放一台就够（玛妮那里 2.5 万一台）：先数一数哪些还没有，别重复买
            if (salable.QualifiedItemId == "(BC)165")
            {
                var houses = AnimalBuildings();
                var without = houses.Where(h => !h.house.objects.Values.Any(o => o.QualifiedItemId == "(BC)165")).ToList();
                int inBag = Player.Items.Where(i => i?.QualifiedItemId == "(BC)165").Sum(i => i.Stack);
                int need = without.Count - inBag;
                if (need <= 0)
                {
                    var with = houses.Except(without).Select(h => $"{h.building.GetIndoorsName()}({h.building.tileX.Value},{h.building.tileY.Value})");
                    yield return ActionResult.Fail(
                        $"不用买：有动物的鸡舍/畜棚{(with.Any() ? $"（{string.Join("、", with)}）" : "")}都已经放了自动采集器"
                        + (inBag > 0 ? $"，背包里还有 {inBag} 台没放（place_item 放进还缺的那间）" : "")
                        + "。自动采集器每间一台就够，多买没用");
                    yield break;
                }
                count = Math.Min(count, need);
            }
            // 会做而且背包里材料够：先自己做，别花钱买（箱子、稻草人、肥料之类常被白买）
            string craftNote = null;
            if (info.Price > 0 && KnownRecipeFor(salable) is { } recipe)
            {
                string need = string.Join("、", recipe.recipeList.Select(kv => $"{Util.ObjectName(kv.Key)} x{kv.Value}"));
                if (!force && recipe.doesFarmerHaveIngredientsInInventory())
                {
                    yield return ActionResult.Fail($"先别买：你会做 {recipe.DisplayName}，背包里的材料够做（每个要 {need}），"
                        + $"用 craft recipe={recipe.DisplayName} 自己做，能省 {info.Price}g 一个。材料要留着干别的、真要买就再调用一次并传 force=true");
                    yield break;
                }
                craftNote = $"（提示：你会做{recipe.DisplayName}，每个要 {need}，以后材料够就用 craft 自己做，比买省钱）";
            }
            string unit = ShopCurrencyUnit(shop.currency);
            string curName = ShopCurrencyName(shop.currency);
            int moneyBefore = ShopMenu.getPlayerCurrencyAmount(Player, shop.currency);
            if (info.Price * count > moneyBefore && info.Price > 0)
            {
                count = moneyBefore / info.Price;
                if (count <= 0)
                {
                    yield return ActionResult.Fail($"{curName}不够（单价 {info.Price}{unit}，你只有 {moneyBefore}{unit}）");
                    yield break;
                }
            }
            string name = salable.DisplayName;
            reflection.GetMethod(shop, "tryToPurchaseItem").Invoke<bool>(salable, null, count, 0, 0);
            if (shop.heldItem is Item held)
            {
                if (!Player.addItemToInventoryBool(held))
                {
                    Game1.createItemDebris(held, Player.getStandingPosition(), Player.FacingDirection);
                    shop.heldItem = null;
                    yield return ActionResult.Success($"买了 {name}，但背包满了，掉在了地上");
                    yield break;
                }
                shop.heldItem = null;
            }
            yield return null;
            int moneyAfter = ShopMenu.getPlayerCurrencyAmount(Player, shop.currency);
            int spent = moneyBefore - moneyAfter;
            yield return spent > 0 || info.Price == 0
                ? ActionResult.Success($"买了 {count} 个 {name}，花费 {spent}{unit}，剩余 {moneyAfter}{unit}{craftNote}")
                : ActionResult.Fail($"没买成 {name}（{curName}或交换物不够，或者不能购买）");
        }

        public IEnumerable<object> Sell(string itemSpec, int? count, bool force = false)
        {
            if (Game1.activeClickableMenu is not ShopMenu shop)
            {
                yield return ActionResult.Fail("没有打开商店，先用 open_shop");
                yield break;
            }
            int idx = Util.FindItemIndex(itemSpec);
            if (idx < 0)
            {
                yield return ActionResult.Fail($"背包里没有“{itemSpec}”" + Util.NotFoundHint(itemSpec));
                yield break;
            }
            var item = Player.Items[idx];
            if (ReservedChecker()(item) == PlayerReserved)
            {
                yield return ActionResult.Fail($"{item.DisplayName} 是玩家要求保留的，不能卖");
                yield break;
            }
            // 先看这家店收不收：JojaMart 不收鱼，以前先报“标了【留着】”，看上去像是留着的标记在拦，其实是店不收（真机）
            if (!shop.highlightItemToSell(item) || shop.currency != 0)
            {
                yield return ActionResult.Fail($"这家店不收 {item.DisplayName}（大部分作物可以放进农场出货箱）");
                yield break;
            }
            // 收集包、任务要交的东西（背包里标了【留着】）也不卖：真机 sell 海星把标着【留着：社区中心“海鱼”要交】的一格卖了。
            // 点名的那一格也一样拦；要卖就传 force=true。同名的格子里有没标的，会跳过标了的、卖没标的
            if (!force && ReservedChecker()(item) is string reservedWhy)
            {
                var free = Player.Items.Where(i => i != null && i.QualifiedItemId == item.QualifiedItemId && ReservedChecker()(i) == null && shop.highlightItemToSell(i)).ToList();
                if (free.Count == 0)
                {
                    yield return ActionResult.Fail($"{item.DisplayName} 是{reservedWhy}的，卖了就交不了，先留着（交完再卖多的）。{ForceHint}");
                    yield break;
                }
                // 点名的是标了的那格，但同名的格里有没标的：改卖没标的那格
                idx = Player.Items.IndexOf(free[0]);
                item = free[0];
            }
            if (!shop.highlightItemToSell(item))
            {
                yield return ActionResult.Fail($"这家店不收 {item.DisplayName}（大部分作物可以放进农场出货箱）");
                yield break;
            }
            // 同一种东西常常按品质分在好几格（比如 1 个普通沙丁鱼 + 1 个银星沙丁鱼），以前一次只卖第一格，
            // 所以写 count:99 也只卖掉 1 个（真机 WorkBuddy 的反馈）。现在把背包里所有同名的格子一起算：
            // 写了品质（“沙丁鱼 金星”）或者写的是背包序号，只卖那一档/那一格；其余按 count 卖（不写 count 就是全部），便宜的品质先卖
            bool byIndex = int.TryParse(itemSpec.Trim(), out _);
            int wantQuality = Util.QualityFromSpec(itemSpec);
            var stacks = new List<(int slot, int quality, int stack)>();
            int reservedLeft = 0;
            for (int i = 0; i < Player.Items.Count; i++)
            {
                var it = Player.Items[i];
                if (it == null || it.QualifiedItemId != item.QualifiedItemId || !shop.highlightItemToSell(it))
                    continue;
                if (byIndex && i != idx)
                    continue;
                if (wantQuality >= 0 && it.Quality != wantQuality)
                    continue;
                // 玩家要求保留的、社区中心和任务要交的不跟着一起卖掉（force 才卖）
                if (!force && ReservedChecker()(it) is string)
                {
                    reservedLeft += it.Stack;
                    continue;
                }
                stacks.Add((i, it.Quality, it.Stack));
            }
            var plan = PlanSell(stacks, count);
            string name = item.DisplayName;
            int total = 0, price = 0;
            var parts = new List<string>();
            foreach (var (slot, take) in plan)
            {
                var it = Player.Items[slot];
                price += Utility.getSellToStorePriceOfItem(it, false) * take;
                total += take;
                parts.Add($"{QualityName(it.Quality)} {take}");
                if (take >= it.Stack)
                    Player.removeItemFromInventory(it);
                else
                    it.Stack -= take;
            }
            Player.Money += price;
            Game1.playSound("sell");
            yield return null;
            string detail = parts.Count > 1 ? $"（{string.Join("、", parts)}）" : "";
            string left = reservedLeft > 0 ? $"；还有 {reservedLeft} 个标了【留着】的没卖" : "";
            yield return ActionResult.Success($"卖出 {total} 个 {name}{detail}，得到 {price}g，现在有 {Player.Money}g{left}");
        }

        /// <summary>
        /// 卖东西的方案：stacks 是同名东西的各格（格号、品质、数量），count 是要卖几个（null = 全部）。
        /// 便宜的品质先卖，同品质按格号；返回 (格号, 这格卖几个)。最多卖到 count，卖光所有格为止。
        /// </summary>
        internal static List<(int slot, int take)> PlanSell(IEnumerable<(int slot, int quality, int stack)> stacks, int? count)
        {
            int left = count.HasValue ? Math.Max(1, count.Value) : int.MaxValue;
            var plan = new List<(int, int)>();
            foreach (var (slot, _, stack) in stacks.OrderBy(t => t.quality).ThenBy(t => t.slot))
            {
                if (left <= 0)
                    break;
                int take = Math.Min(stack, left);
                plan.Add((slot, take));
                left -= take;
            }
            return plan;
        }

        private static string QualityName(int quality) => quality switch { 1 => "银星", 2 or 3 => "金星", 4 => "铱星", _ => "普通" };

        public IEnumerable<object> Craft(string recipeSpec, int count)
        {
            string key = Player.craftingRecipes.Keys.FirstOrDefault(k => k.Equals(recipeSpec, StringComparison.OrdinalIgnoreCase))
                ?? Player.craftingRecipes.Keys.FirstOrDefault(k => new CraftingRecipe(k).DisplayName.Equals(recipeSpec, StringComparison.OrdinalIgnoreCase))
                ?? Player.craftingRecipes.Keys.FirstOrDefault(k => k.Contains(recipeSpec, StringComparison.OrdinalIgnoreCase) || new CraftingRecipe(k).DisplayName.Contains(recipeSpec, StringComparison.OrdinalIgnoreCase));
            if (key == null)
            {
                string known = string.Join("、", Player.craftingRecipes.Keys.Select(k => $"{new CraftingRecipe(k).DisplayName}({k})"));
                yield return ActionResult.Fail($"不会制作“{recipeSpec}”。已学会的配方：{known}");
                yield break;
            }
            var recipe = new CraftingRecipe(key);
            Dictionary<string, (int Total, int Idle)> farmBefore = null;
            var craftedMachines = new Dictionary<string, string>();
            int made = 0;
            for (int i = 0; i < Math.Clamp(count, 1, 50); i++)
            {
                if (!recipe.doesFarmerHaveIngredientsInInventory())
                    break;
                var item = recipe.createItem();
                if (!Player.couldInventoryAcceptThisItem(item))
                    break;
                if (item is SObject machine && GetFarmMachineData(machine) != null && craftedMachines.TryAdd(item.QualifiedItemId, item.DisplayName))
                {
                    farmBefore ??= EnumerateFarmMachines().ToDictionary(g => g.Key,
                        g => (g.Count(), g.Count(m => m.State == MachineState.Idle)));
                }
                recipe.consumeIngredients(null);
                Player.addItemToInventoryBool(item);
                // 与制作界面一致：计数、任务进度、成就
                Player.craftingRecipes[key] += recipe.numberProducedPerCraft;
                var crafted = item;
                Player.NotifyQuests(q => q.OnRecipeCrafted(recipe, crafted));
                Game1.stats.checkForCraftingAchievements();
                made++;
            }
            yield return null;
            // 用掉的材料里有标了【留着】的（收集包、任务要交的）：做成了也提醒一句，交的时候要另外补
            var reservedCheck = ReservedChecker();
            var reservedUsed = recipe.recipeList.Keys
                .Select(id => Player.Items.FirstOrDefault(i => i != null && i.QualifiedItemId == ItemRegistry.QualifyItemId(id)))
                .Where(i => i != null && reservedCheck(i) is string)
                .Select(i => $"{i.DisplayName}（{reservedCheck(i)}）").Distinct().ToList();
            if (made > 0)
            {
                string note = reservedUsed.Count > 0 ? $"。注意用掉了标着【留着】的材料：{string.Join("、", reservedUsed)}，交的时候要另外补" : "";
                foreach (var (id, name) in craftedMachines)
                {
                    var (total, idle) = farmBefore.GetValueOrDefault(id);
                    int inBag = Player.Items.CountId(id);
                    note += $"。农场上已经有 {total} 台 {name}（空闲 {idle} 台），背包里还有 {inBag} 台没摆";
                    if (idle >= 3)
                        note += "。先用空闲的，不用再造";
                }
                yield return ActionResult.Success($"制作了 {made} 个 {recipe.DisplayName}{note}");
            }
            else
            {
                // 说清楚缺什么、缺多少（以前只说“材料不够或背包满了”，看着像是【留着】的标记在拦）
                var lacks = recipe.recipeList
                    .Select(kv => (name: Util.ObjectName(kv.Key), need: kv.Value, have: Player.Items.CountId(ItemRegistry.QualifyItemId(kv.Key)) ))
                    .Where(t => t.have < t.need)
                    .Select(t => $"{t.name} 还差 {t.need - t.have}（要 {t.need}，有 {t.have}）").ToList();
                string need = string.Join("、", recipe.recipeList.Select(kv => $"{Util.ObjectName(kv.Key)} x{kv.Value}"));
                yield return ActionResult.Fail(lacks.Count > 0
                    ? $"材料不够，{recipe.DisplayName} 需要：{need}；{string.Join("、", lacks)}。标了【留着】的材料制作时照样能用，不是它拦的"
                    : $"背包满了，{recipe.DisplayName} 做出来放不下（材料够）：先空出一格");
            }
        }

        // ───────────────────────── 界面 ─────────────────────────

        /// <summary>给孩子、刚出生的动物起名：和手动输入后按回车一样。</summary>
        public IEnumerable<object> SetName(string name)
        {
            if (Game1.activeClickableMenu is not NamingMenu naming)
            {
                yield return ActionResult.Fail("现在没有要起名的界面");
                yield break;
            }
            name = (name ?? "").Trim();
            if (name.Length == 0 || name.Length > 12)
            {
                yield return ActionResult.Fail("名字要 1~12 个字");
                yield break;
            }
            naming.textBox.Text = name;
            naming.textBoxEnter(naming.textBox);
            foreach (var s in WaitTicks(20))
                yield return s;
            yield return ActionResult.Success("起好名字了：" + name + "。当前界面：" + observer.DescribeMenu());
        }

        public IEnumerable<object> Dialogue(int? choice)
        {
            // 剧情放到一半常有几秒没有对话框（比如婚礼，又不能跳过），等一下下一句，别让 AI 空转
            for (int i = 0; i < 8 * 60 && Game1.activeClickableMenu == null && Game1.eventUp && Game1.CurrentEvent is { isFestival: false }; i++)
                yield return null;
            if (Game1.activeClickableMenu is ReadyCheckDialog ready)
            {
                yield return ActionResult.Fail(ReadyCheckHint(ready));
                yield break;
            }
            if (Game1.activeClickableMenu is not DialogueBox db)
            {
                yield return ActionResult.Fail(Game1.eventUp && Game1.CurrentEvent is { isFestival: false } ? "剧情还在放，现在没有对话框，过一会儿再推进" : "现在没有对话框");
                yield break;
            }
            if (choice.HasValue && (!db.isQuestion || choice.Value < 0 || choice.Value >= db.responses.Length))
            {
                yield return ActionResult.Fail("没有这个选项");
                yield break;
            }
            string text = db.getCurrentString();
            bool clicked = false;
            for (int i = 0; i < 600; i++)
            {
                if (Game1.activeClickableMenu != db)
                    break;
                string cur = db.getCurrentString();
                // 翻到了下一页，或者问题已经回答完：停下，让 AI 看新内容
                if (clicked && (cur != text || (choice.HasValue && !db.isQuestion)))
                    break;
                if (!db.transitioning && db.safetyTimer <= 0)
                {
                    if (db.isQuestion)
                    {
                        if (!choice.HasValue)
                        {
                            yield return ActionResult.Fail("这是个选择题，请用 choice 选择一个选项");
                            yield break;
                        }
                        db.selectedResponse = choice.Value;
                    }
                    db.receiveLeftClick(0, 0);
                    clicked = true;
                }
                yield return null;
            }
            foreach (var s in WaitTicks(20))
                yield return s;
            yield return ActionResult.Success("对话已推进。当前界面：" + observer.DescribeMenu());
        }

        public IEnumerable<object> MenuClick(int? index, string name = null)
        {
            var menu = Game1.activeClickableMenu;
            if (menu == null)
            {
                yield return ActionResult.Fail("没有打开的界面");
                yield break;
            }
            var comps = Observer.MenuComponents(menu);
            string elements = $"当前界面 {menu.GetType().Name} 可点击的元素：\n{Observer.ListComponents(menu)}";
            if (index == null && string.IsNullOrWhiteSpace(name))
            {
                yield return ActionResult.Fail("要传 index（元素序号）或 name（元素名字）。" + elements);
                yield break;
            }
            if (index == null)
            {
                // 按名字找：先找名字完全一样的，没有再找包含这个词的
                string want = name.Trim();
                var exact = Enumerable.Range(0, comps.Count)
                    .Where(i => Observer.ComponentLabel(comps[i]).Split(" / ").Any(p => p.Equals(want, StringComparison.OrdinalIgnoreCase))).ToList();
                var hits = exact.Count > 0 ? exact
                    : Enumerable.Range(0, comps.Count).Where(i => Observer.ComponentLabel(comps[i]).Contains(want, StringComparison.OrdinalIgnoreCase)).ToList();
                if (hits.Count == 0)
                {
                    yield return ActionResult.Fail($"界面里没有名字带“{want}”的元素。{elements}");
                    yield break;
                }
                if (hits.Count > 1)
                {
                    yield return ActionResult.Fail($"名字带“{want}”的元素有 {hits.Count} 个：{string.Join("；", hits.Take(10).Select(i => $"{i}: {Observer.ComponentLabel(comps[i])}"))}。用 index 传序号点其中一个");
                    yield break;
                }
                index = hits[0];
            }
            if (index < 0 || index >= comps.Count)
            {
                yield return ActionResult.Fail($"没有序号 {index} 的元素。{elements}");
                yield break;
            }
            var c = comps[index.Value];
            menu.receiveLeftClick(c.bounds.Center.X, c.bounds.Center.Y);
            foreach (var s in WaitTicks(20))
                yield return s;
            yield return ActionResult.Success($"点击了 {c.name}。当前界面：{observer.DescribeMenu()}");
        }

        public IEnumerable<object> CloseMenu()
        {
            var menu = Game1.activeClickableMenu;
            if (menu == null)
            {
                if (Game1.currentMinigame != null)
                {
                    string mgName = Game1.currentMinigame.minigameId() ?? Game1.currentMinigame.GetType().Name;
                    if (Game1.currentMinigame is StardewValley.Minigames.Darts darts)
                        darts.QuitGame();
                    else
                    {
                        Game1.currentMinigame.forceQuit();
                        Game1.currentMinigame = null;
                    }
                    foreach (var s in WaitTicks(10))
                        yield return s;
                    yield return ActionResult.Success($"已退出小游戏（{mgName}）。当前界面：" + observer.DescribeMenu());
                    yield break;
                }
                yield return ActionResult.Success("本来就没有界面");
                yield break;
            }
            switch (menu)
            {
                case DialogueBox:
                    foreach (var s in Dialogue(null))
                        if (s is not ActionResult)
                            yield return s;
                    break;
                case LevelUpMenu lvl when !lvl.isProfessionChooser:
                    lvl.okButtonClicked();
                    break;
                case LevelUpMenu:
                    yield return ActionResult.Fail("需要先用 choose_profession 选择职业");
                    yield break;
                case ShippingMenu:
                    reflection.GetMethod(menu, "okClicked").Invoke();
                    break;
                case ReadyCheckDialog ready when !ready.isCancelable():
                    yield return ActionResult.Fail(ReadyCheckHint(ready));
                    yield break;
                // 钓鱼宝箱、背包满时弹的“拿走物品”界面：直接关掉东西会掉在地上，先拿进背包
                case ItemGrabMenu grab when grab.source != ItemGrabMenu.source_chest && grab.context is not StardewValley.Objects.Chest
                                            && grab.ItemsToGrabMenu?.actualInventory.Any(i => i != null) == true:
                {
                    var taken = new List<string>();
                    var dropped = GrabAll(grab, taken);
                    yield return ActionResult.Success((taken.Count > 0 ? $"拿进背包：{string.Join("、", taken)}" : "一样都没拿进背包")
                        + (dropped.Count > 0 ? $"；背包满了，{string.Join("、", dropped)} 掉在脚边（空出位置走过去能捡回来）" : ""));
                    yield break;
                }
                default:
                    // 铁匠正在砸晶球：等砸完，否则开出来的东西就没了
                    for (int i = 0; i < 300 && menu is GeodeMenu { geodeAnimationTimer: > 0 }; i++)
                        yield return null;
                    if (menu.readyToClose())
                        menu.exitThisMenu();
                    else
                    {
                        // 关不了多半是手上还拿着东西：先放回背包，直接清掉界面东西就丢了
                        menu.emergencyShutDown();
                        Game1.exitActiveMenu();
                    }
                    break;
            }
            for (int i = 0; i < 120 && Game1.activeClickableMenu == menu; i++)
                yield return null;
            yield return ActionResult.Success("已关闭。当前界面：" + observer.DescribeMenu());
        }

        public IEnumerable<object> ChooseProfession(string side)
        {
            if (Game1.activeClickableMenu is not LevelUpMenu lvl || !lvl.isProfessionChooser)
            {
                yield return ActionResult.Fail("现在没有职业选择界面");
                yield break;
            }
            List<int> choices = null;
            for (int i = 0; i < 120; i++)
            {
                choices = reflection.GetField<List<int>>(lvl, "professionsToChoose").GetValue();
                if (choices.Count >= 2)
                    break;
                yield return null;
            }
            if (choices == null || choices.Count < 2)
            {
                yield return ActionResult.Fail("职业选项还没准备好，稍后再试");
                yield break;
            }
            int pick = side != null && side.Trim().ToLowerInvariant() is "right" or "右" or "1" ? choices[1] : choices[0];
            Player.professions.Add(pick);
            lvl.getImmediateProfessionPerk(pick);
            lvl.isActive = false;
            lvl.informationUp = false;
            lvl.isProfessionChooser = false;
            lvl.RemoveLevelFromLevelList();
            foreach (var s in WaitTicks(30))
                yield return s;
            yield return ActionResult.Success($"选择了职业：{LevelUpMenu.getProfessionTitleFromNumber(pick)}");
        }

        /// <summary>
        /// skip_event 时没有剧情：多半是普通的对话框、信件或者别的界面，告诉 AI 该用哪个工具，而不是只说“没有剧情”。
        /// </summary>
        internal static string NoEventHint(IClickableMenu menu) => menu switch
        {
            DialogueBox => "现在没有剧情事件，开着的是普通对话框（村民说话、提示），跳不了：用 dialogue 推进或关掉它（是选择题就传 choice）",
            LetterViewerMenu => "现在没有剧情事件，开着的是信件：用 close_menu 关掉",
            null => "现在没有剧情事件，也没有开着的界面，可以直接做别的",
            _ => $"现在没有剧情事件，开着的是界面（{menu.GetType().Name}）：用 close_menu 关掉，或者 menu_click 点里面的按钮"
        };

        public IEnumerable<object> SkipEvent()
        {
            var ev = Game1.CurrentEvent;
            if (Game1.eventUp && ev == null)
            {
                // 剧情挂在别的地图上（人被带离了放剧情的地图），这里找不到它，跳不了：剩下的对话说完，
                // 再等模组自己把剧情标记解开、把人送回地图里（每样 5 秒），不用 AI 自己 wait
                for (int i = 0; i < 20 && Game1.activeClickableMenu is DialogueBox; i++)
                    foreach (var s in Dialogue(null))
                        if (s is not ActionResult)
                            yield return s;
                for (int t = 0; t < 60 * 15; t++)
                {
                    var at = Player.TilePoint;
                    if (!Game1.eventUp && Loc.isTileOnMap(at.X, at.Y) && Game1.activeClickableMenu == null)
                        break;
                    yield return null;
                }
                var now = Player.TilePoint;
                yield return !Game1.eventUp && Loc.isTileOnMap(now.X, now.Y)
                    ? ActionResult.Success($"剧情没在这张地图上，跳不了；已经把剩下的对话说完、解开了剧情标记，人回到了 {Loc.NameOrUniqueName} ({now.X},{now.Y})")
                    : ActionResult.Fail(StuckEventHint);
                yield break;
            }
            if (!Game1.eventUp || ev == null)
            {
                // 剧情已经结束了，但人还被藏在地图外面（剧情没把她送回来）：等模组把她送回地图里
                var off = Player.TilePoint;
                if (!Loc.isTileOnMap(off.X, off.Y))
                {
                    for (int t = 0; t < 60 * 10 && !Loc.isTileOnMap(Player.TilePoint.X, Player.TilePoint.Y); t++)
                        yield return null;
                    var back = Player.TilePoint;
                    yield return Loc.isTileOnMap(back.X, back.Y)
                        ? ActionResult.Success($"剧情已经结束了，人被剧情留在了地图外面，已经送回 {Loc.NameOrUniqueName} ({back.X},{back.Y})")
                        : ActionResult.Fail("剧情已经结束了，但人还在地图外面，没能送回来：试试 travel_to Farm");
                    yield break;
                }
                yield return ActionResult.Fail(NoEventHint(Game1.activeClickableMenu));
                yield break;
            }
            if (!ev.skippable)
            {
                yield return ActionResult.Fail("这个事件不能跳过，请用 dialogue 推进对话，或者 wait");
                yield break;
            }
            observer.SampleScreen();
            int next = ev.CurrentCommand + (observer.SawCurrentEventDialogue(ev) ? 1 : 0);
            var skippedLines = ScreenHistory.ExtractEventLines(ev.eventCommands, next);
            ev.skipEvent();
            for (int i = 0; i < 300 && Game1.eventUp; i++)
                yield return null;
            // 跳过以后游戏还要淡出淡入、把人送回去：等画面稳定再返回，不然下一个动作会被“正在切换场景”挡掉
            foreach (var s in WaitSceneSettled())
                yield return s;
            bool rescued = TryRescueIfTrapped(null, "跳过剧情后位置异常", afterEvent: true);
            var p = Player.TilePoint;
            yield return ActionResult.Success($"已跳过事件，现在在 {Loc.NameOrUniqueName} ({p.X},{p.Y})"
                + (rescued ? "（剧情结束后落在不可走/异常角落，已自动挪到可走入口）" : "")
                + (skippedLines.Count == 0 ? "" : "\n跳过的剧情台词（脚本，可能有分支没走到）\n- " + string.Join("\n- ", skippedLines)));
        }

        /// <summary>离开节日：和手动走出节日地图边界一样，弹出“要离开节日吗”并确认（Event.forceEndFestival）。</summary>
        public IEnumerable<object> LeaveFestival()
        {
            var ev = Game1.CurrentEvent;
            if (!Game1.eventUp || ev == null || !ev.isFestival)
            {
                yield return ActionResult.Fail("现在不在节日里");
                yield break;
            }
            if (FestivalMainRunning(ev))
            {
                yield return ActionResult.Fail("主活动进行中，离不开节日：用 festival start 接着参加，结束后游戏会送你回去。大家要一起看完，别人也在等你");
                yield break;
            }
            // 正在进行节日主活动（比如找彩蛋、跳舞）时不能走，和手动一样要等它结束
            if (Game1.activeClickableMenu is DialogueBox)
            {
                yield return ActionResult.Fail("先用 dialogue 把对话说完再离开");
                yield break;
            }
            var festLoc = Loc;
            Game1.activeClickableMenu?.exitThisMenu(playSound: false);
            if (!ev.TryStartEndFestivalDialogue(Player))
            {
                yield return ActionResult.Fail("现在没法离开节日（可能正在进行节日活动）");
                yield break;
            }
            // 联机时是“等所有人同意”的对话框（也是 ConfirmationDialog，不能替大家确认）
            if (Game1.activeClickableMenu is ReadyCheckDialog ready)
            {
                foreach (var s in WaitForPlayers(300))
                    yield return s;
                if (Game1.activeClickableMenu == ready)
                {
                    yield return ActionResult.Fail("等了 5 分钟，其他玩家还不想离开节日。" + ReadyCheckHint(ready));
                    yield break;
                }
            }
            else if (Game1.activeClickableMenu is ConfirmationDialog confirm)
                confirm.confirm();
            for (int i = 0; i < 900 && (Game1.eventUp || Game1.isWarping || Game1.fadeToBlack || Loc == festLoc); i++)
                yield return null;
            foreach (var s in WaitTicks(20))
                yield return s;
            yield return Game1.eventUp
                ? ActionResult.Fail("离开节日没有完成，还在节日里")
                : ActionResult.Success($"离开了节日，现在在 {Loc.NameOrUniqueName}，时间 {Util.TimeString(Game1.timeOfDay)}");
        }

        // ───────────────────────── 时间 ─────────────────────────

        public IEnumerable<object> Sleep(bool force = false, string with = null, string location = null)
        {
            var o = new Outcome();
            if (!force && Game1.timeOfDay < 1800 && Game1.activeClickableMenu is not ReadyCheckDialog { checkName: "sleep" })
            {
                int tod = Game1.timeOfDay;
                yield return ActionResult.Fail($"现在才 {tod / 100}:{tod % 100:00}，一天还长，别浇完水就睡。先想想还有什么没做：矿洞/火山打怪挖矿（explore_mine）、钓鱼、采集野菜、给机器放料收货（果酱、奶酪、蛋黄酱、啤酒）、照顾动物、和村民聊天送礼、清理农场、存钱买东西。天黑（18:00 以后）再睡；确实今天没事可做，sleep force=true");
                yield break;
            }
            string homeNote = null;
            string WithHomeNote(string text) => homeNote == null ? text : homeNote + "。\n" + text;
            // 联机时已经躺下在等别人的话，接着等就行
            if (Game1.activeClickableMenu is not ReadyCheckDialog { checkName: "sleep" })
            {
                var home = ResolveSleepTarget(with, location);
                if (home.error != null)
                {
                    yield return ActionResult.Fail(home.error);
                    yield break;
                }
                // 睡前在农场（或农舍里）有箱子的话，把今天攒的战利品收进去
                foreach (var s in StoreLootHere(storedLootNotes))
                    yield return s;
                homeNote = home.note;
                foreach (var s in GetIntoBed(o, home.house, home.configured))
                    yield return s;
                if (home.configured)
                {
                    if (o.Ok)
                        homeNote = (homeNote != null ? homeNote + "；" : "") + $"已在 {home.house.NameOrUniqueName} 按原版流程上床，床还有效时明天会在这栋房子醒来";
                    else if (!home.explicitTarget && Game1.activeClickableMenu == null && !Game1.eventUp && !Game1.fadeToBlack && !Game1.isWarping)
                    {
                        homeNote = $"设置的家 {home.house.NameOrUniqueName} 没能上床（{o.Message}），改回游戏登记的家";
                        foreach (var s in GetIntoBed(o, Utility.getHomeOfFarmer(Player), configured: false))
                            yield return s;
                    }
                }
                if (!o.Ok)
                {
                    yield return ActionResult.Fail(WithHomeNote(o.Message));
                    yield break;
                }
            }

            // 等到第二天真正开始再返回：以前一睡下就返回，下一个动作常常撞上还没自动确认的出货结算界面
            // （AutoConfirmNightMenus 要 4 秒才点 OK），白白失败一次。最多等 3 分钟（存档慢的时候）；
            // 联机时还要等其他玩家上床，等到快到工具的时间上限为止。
            uint day = Game1.stats.DaysPlayed;
            int maxSeconds = Context.IsMultiplayer ? 400 : 180;
            for (int i = 0; i < maxSeconds * 60; i++)
            {
                if (Game1.activeClickableMenu is NamingMenu)
                {
                    yield return ActionResult.Success(WithHomeNote(FormatNamingMenuPrompt(IsChildBirthNaming()) + "，起完不用再 sleep"));
                    yield break;
                }
                // 选职业的界面是夜里结算时弹的，那时屏幕还是黑的（fadeToBlack），等不到“天亮”，要先认出来交给 AI。
                // 以前放在天亮之后才判断，结果白等 3 分钟、回一句“可以开始新的一天”，AI 不知道要选职业，界面就一直挂着
                if (Game1.activeClickableMenu is LevelUpMenu { isProfessionChooser: true })
                {
                    yield return ActionResult.Success(WithHomeNote("睡下了，夜里技能升级要选职业（选完游戏才会存档、进入新的一天，不用再 sleep）：\n" + observer.DescribeMenu()));
                    yield break;
                }
                if (Game1.farmEvent != null && Game1.activeClickableMenu is DialogueBox nightBox)
                {
                    if (nightBox.isQuestion)
                    {
                        yield return ActionResult.Success(WithHomeNote("夜里有问题要回答，回答完不用再 sleep：\n" + observer.DescribeMenu()));
                        yield break;
                    }
                    foreach (var s in ClickThroughDialogue(YesChoice, 120))
                        yield return s;
                }
                // 夜里的农场事件（修船、陨石、仙子、女巫、建筑完工……）在新的一天开始前播，那时 eventUp 也开着、时钟还停在 24:00，
                // 不能当成“早上的剧情”提前返回：以前会回“睡醒了，00:00”，状态还提示“必须马上 sleep”
                if (Game1.stats.DaysPlayed != day && !Game1.newDay && !Game1.fadeToBlack && Context.IsWorldReady && Game1.farmEvent == null)
                {
                    // 早上的剧情事件交给 AI 处理
                    if (Game1.eventUp || (Game1.activeClickableMenu == null && Player.CanMove))
                        break;
                }
                yield return null;
            }
            if (Game1.activeClickableMenu is ReadyCheckDialog waiting)
            {
                yield return ActionResult.Success(WithHomeNote("还在等：" + ReadyCheckHint(waiting)));
                yield break;
            }
            // 等到头还有界面挂着（不是会自动确认的结算/普通升级），别说“可以开始新的一天”，把界面交给 AI
            if (Game1.activeClickableMenu is { } left && left is not (ShippingMenu or SaveGameMenu) && left is not LevelUpMenu { isProfessionChooser: false })
            {
                yield return ActionResult.Success(WithHomeNote("睡下了，但还有界面要处理：\n" + observer.DescribeMenu()));
                yield break;
            }
            yield return ActionResult.Success(WithHomeNote(Game1.stats.DaysPlayed == day
                ? "上床睡觉了，正在进入新的一天（结算界面会自动确认）"
                : $"睡醒了，{Util.Stamp()}" + (Game1.eventUp ? "，有剧情事件在播放（用 skip_event 跳过，或者 wait 看完）" : "，可以开始新的一天")));
        }

        /// <summary>走回选好的房子上床，配置的房子和姜岛小屋用踩床触发的原版确认。</summary>
        private IEnumerable<object> GetIntoBed(Outcome o, GameLocation house, bool configured)
        {
            bool touchBed = configured || house is StardewValley.Locations.IslandFarmHouse;
            if (Loc != house)
            {
                foreach (var s in TravelInner(house.NameOrUniqueName, o, exactName: true))
                    yield return s;
                if (!o.Ok || Loc != house)
                {
                    o.Fail("回不了家：" + o.Message);
                    yield break;
                }
            }
            if (Game1.activeClickableMenu is not DialogueBox { isQuestion: true } || house.lastQuestionKey != "Sleep")
            {
                if (Blocked(out string blocked))
                {
                    o.Fail(blocked);
                    yield break;
                }
                var bed = (house as FarmHouse)?.GetPlayerBedSpot() ?? Player.TilePoint;
                var path = touchBed ? FindAiBedPath(house, Player.TilePoint) : Pathfinder.FindPath(house, Player.TilePoint, new[] { bed });
                if (path != null)
                    foreach (var s in WalkPath(path, o))
                        yield return s;
                bool sleepPromptOpen = (Game1.activeClickableMenu is DialogueBox { isQuestion: true } && house.lastQuestionKey == "Sleep")
                    || Game1.activeClickableMenu is ReadyCheckDialog { checkName: "sleep" };
                if (sleepPromptOpen)
                    o.Succeed();
                else if (path == null || !o.Ok)
                {
                    if (touchBed)
                    {
                        o.Fail(path == null ? "从屋里当前位置走不到床" : o.Message);
                        yield break;
                    }
                    SnapToTile(bed);
                }
                foreach (var s in WaitTicks(20))
                    yield return s;
            }

            if (touchBed && Game1.activeClickableMenu == null && !Game1.eventUp && Loc == house
                && BedFurniture.GetBedAtTile(house, Player.TilePoint.X, Player.TilePoint.Y) is { bedType: not BedFurniture.BedType.Child }
                && BedFurniture.IsBedHere(house, Player.TilePoint.X, Player.TilePoint.Y))
            {
                // WalkPath 直接移动坐标。人在床上时按原版踩床动作弹确认，仍由游戏判断能否睡。
                Player.hasMoved = true;
                house.performTouchAction("Sleep", Player.Tile);
            }
            if (Game1.activeClickableMenu is DialogueBox { isQuestion: true } db && house.lastQuestionKey == "Sleep")
            {
                int yes = Array.FindIndex(db.responses, r => r.responseKey == "Yes");
                if (yes < 0)
                    yes = 0;
                foreach (var s in Dialogue(yes))
                    if (s is not ActionResult)
                        yield return s;
            }
            else if (!touchBed && Game1.activeClickableMenu == null && house is FarmHouse fh)
            {
                fh.answerDialogueAction("Sleep_Yes", null);
            }
            else
            {
                o.Fail("没有弹出原版睡觉确认。当前界面：" + observer.DescribeMenu());
                yield break;
            }

            for (int i = 0; i < 300 && !Game1.newDay && !Game1.fadeToBlack && Game1.activeClickableMenu is not ReadyCheckDialog { checkName: "sleep" }; i++)
                yield return null;
            if (!Game1.newDay && !Game1.fadeToBlack && Game1.activeClickableMenu is not ReadyCheckDialog { checkName: "sleep" })
            {
                o.Fail("没能睡下");
                yield break;
            }
            o.Succeed();
        }

        private static int ToMinutes(int time) => time / 100 * 60 + time % 100;
        private static int FromMinutes(int minutes) => minutes / 60 * 100 + minutes % 60;

        /// <summary>
        /// 估算走回家上床要多少游戏分钟：沿 travel_to 的路线，把每张地图里入口到出口的曼哈顿距离加起来（×1.3 算绕路），
        /// 按 WalkPath 的速度换算（每帧 getMovementSpeed 像素，1 游戏分钟 = realMilliSecondsPerGameMinute 毫秒），每次切地图再加 2 分钟。
        /// 找不到路线（比如在矿洞深处）返回 null。
        /// </summary>
        public static int? EstimateMinutesToBed() => EstimateMinutesToBed(ResolveSleepHome());

        private static int? EstimateMinutesToBed((GameLocation house, Point bed, bool configured, string note) destination)
        {
            var (home, bed, _, _) = destination;
            if (home == null)
                return null;
            Point cur = Player.TilePoint;
            double tiles = 0;
            int hops = 0;
            var from = Loc;
            // 矿洞（含骷髅洞穴）每层都没有普通出口：先走到这层的出口梯子，爬上去到矿洞入口（GameLocation 里 ladder 的 warpFarmer），再从那里算
            if (from is MineShaft ms && ms.tileBeneathLadder is var below)
            {
                tiles += Util.Manhattan(cur, new Point((int)below.X, (int)below.Y));
                hops++;
                bool skull = ms.mineLevel > 120 && ms.mineLevel != 77377;
                from = Game1.getLocationFromName(skull ? "SkullCave" : "Mine");
                cur = skull ? new Point(3, 4) : new Point(23, 8);
                if (from == null)
                    return null;
            }
            if (from != home)
            {
                var route = Exits.PlanRoute(from, home.NameOrUniqueName);
                if (route == null)
                    return null;
                string curLocName = from.NameOrUniqueName;
                foreach (var e in route)
                {
                    tiles += Util.Manhattan(cur, e.Tile);
                    var dest = Game1.getLocationFromName(e.Target);
                    cur = Exits.RouteArrivalTile(curLocName, dest, e.TargetTile);
                    if (cur == Point.Zero && e.Target.Equals("BoatTunnel", StringComparison.OrdinalIgnoreCase))
                        cur = new Point(6, 12);
                    curLocName = e.Target;
                    hops++;
                }
            }
            tiles += Util.Manhattan(cur, bed);
            return WalkMinutes(tiles, hops);
        }

        private static bool HasFarmTotem() => Player.Items.Any(i => i?.QualifiedItemId == "(O)688");

        /// <summary>
        /// 农场干活到 24:00 收工；远行按回家路程预留 20 分钟，路线未知时 22:00 收工。
        /// 有农场图腾时仍在 22:00 起显示返程评估，最迟 24:00 使用图腾回家。
        /// </summary>
        internal static string TimeToHeadHome()
        {
            int now = Game1.timeOfDay;
            if (Loc is Farm or FarmHouse)
                return now >= 2400 ? $"已经 {Util.TimeString(now)} 了，农场收工，马上回家 sleep（凌晨 2:00 前必须上床）" : null;
            bool totem = HasFarmTotem();
            var home = ResolveSleepHome();
            int? walk = EstimateMinutesToBed(home);
            string note = home.note == null ? "" : "。" + home.note;
            if (totem)
                return now >= 2400 ? $"已经 {Util.TimeString(now)} 了，该回家睡觉：背包里有传送图腾：农场，马上 use_item 传送图腾：农场 回去（凌晨 2:00 前一定要 sleep）{note}" : null;
            if (walk == null)
                return now >= 2200 ? $"已经 {Util.TimeString(now)} 了，这里算不出走回家要多久，先收工：马上 travel_to 回家（凌晨 2:00 前一定要 sleep）{note}" : null;
            int arrive = FromMinutes(ToMinutes(now) + walk.Value + 20);
            return arrive >= 2400
                ? $"已经 {Util.TimeString(now)} 了，从这里回家上床大约要 {walk} 分钟，加上 20 分钟余量已到 24:00。马上 travel_to 回家（凌晨 2:00 还没睡会晕倒、被扣钱）{note}"
                : null;
        }

        /// <summary>
        /// 按常态跑步速度估算走 tiles 格、切 hops 次地图大约要多少游戏分钟（向上取整到 10 分钟）。
        /// 不用 Farmer.getMovementSpeed()：它会受挥工具(2f)、斜走(×0.707)、短时减速 debuff 与单帧 ElapsedGameTime 波动影响，
        /// 在火山等长距离估时会把正常 ~300 分钟放大到 700~1060 分钟。
        /// </summary>
        internal static int EstimateWalkMinutes(double tiles, int hops, float sustainedSpeed, int msPerGameMinute = 700)
        {
            float speed = Math.Clamp(sustainedSpeed, 2f, 10f);
            double tilesPerGameMinute = speed * 0.066 * Math.Max(100, msPerGameMinute) / 64.0;
            int minutes = (int)Math.Ceiling(Math.Max(0, tiles) * 1.3 / tilesPerGameMinute) + Math.Max(0, hops) * 2;
            return (minutes + 9) / 10 * 10;
        }

        /// <summary>走 tiles 格、切 hops 次地图大约要多少游戏分钟（向上取整到 10 分钟）。算法见 EstimateWalkMinutes。</summary>
        private static int WalkMinutes(double tiles, int hops)
        {
            float sustainedSpeed = Player.Stamina <= 0
                ? 2f
                : Math.Clamp(Math.Max(Player.speed, 5) + Math.Max(0f, Player.addedSpeed), 2f, 10f);
            return EstimateWalkMinutes(tiles, hops, sustainedSpeed, Game1.realMilliSecondsPerGameMinute);
        }

        /// <summary>沿路线从现在的位置走到第 upTo 个出口（含）门前大约要多少游戏分钟。</summary>
        private static int RouteMinutes(List<Exit> route, int upTo)
        {
            Point cur = Player.TilePoint;
            double tiles = 0;
            int hops = 0;
            for (int i = 0; i <= upTo && i < route.Count; i++)
            {
                tiles += Util.Manhattan(cur, route[i].Tile);
                if (i < upTo)
                {
                    cur = route[i].TargetTile;
                    hops++;
                }
            }
            return WalkMinutes(tiles, hops);
        }

        /// <summary>晚上的回家提醒和体力提醒；urgentOnly 时只在来不及（过了 24:00 才能躺下）或体力快见底时返回。</summary>
        public static string BedtimeWarning(bool urgentOnly = false)
        {
            if (!Context.IsWorldReady || Game1.eventUp)
                return null;
            var notes = new List<string>();
            if (Player.Stamina <= 0)
                notes.Add($"⚠ 筋疲力尽了（体力 {(int)Player.Stamina}）：跑不动，只能慢走（速度不到平时一半，回家要多花一倍多时间）；降到 -15 会直接晕倒、这一天结束。"
                          + "吃东西（eat）把体力吃回 0 以上就能跑了；但“筋疲力尽”状态会留到睡觉（诊所的“肌肉回复药”能解除），今晚睡下明早只有一半体力");
            else if (Player.Stamina <= 15)
                notes.Add($"⚠ 体力只剩 {(int)Player.Stamina}：干活以剩约 10 点为目标，先停下耗体力的动作；需要继续就 eat，收工就 sleep。降到 0 会筋疲力尽，降到 -15 会晕倒");
            else if (Player.exhausted.Value && !urgentOnly)
                notes.Add("今天筋疲力尽过：今晚睡下明早只有一半体力（诊所卖的“肌肉回复药”能解除）");
            int now = Game1.timeOfDay;
            if (now >= 1900)
            {
                var home = ResolveSleepHome();
                int? est = EstimateMinutesToBed(home);
                if (home.note != null && !urgentOnly)
                    notes.Add(home.note);
                string trip = est.HasValue ? $"回家上床大约要 {est} 分钟" : "这里算不出回家要多久（可能在矿洞里，先回到地面）";
                int arrive = est.HasValue ? FromMinutes(ToMinutes(now) + est.Value) : now;
                if (now >= 2500 || Loc is not (Farm or FarmHouse) && arrive >= 2550)
                    notes.Add($"⚠⚠ 必须马上 sleep：现在 {Util.TimeString(now)}，{trip}。凌晨 2:00 还没睡就会晕倒，被扣钱、第二天体力减半");
                else if (Loc is Farm or FarmHouse)
                {
                    if (now >= 2400)
                        notes.Add($"⚠ 农场已到 {Util.TimeString(now)}，收工回家 sleep；{trip}，凌晨 2:00 前必须上床");
                }
                else if (TimeToHeadHome() is string returnNow)
                    notes.Add("⚠ " + returnNow);
                else if (now >= 2200 || !urgentOnly)
                    notes.Add($"返程评估：现在 {Util.TimeString(now)}，{trip}"
                        + (est.HasValue ? $"，现在出发约 {Util.TimeString(arrive)} 到床上" : "")
                        + (HasFarmTotem() ? "；有农场图腾，最迟 24:00 传送回去睡觉" : "；继续做事时留出返程时间，最迟 24:00 收工"));
                // 来不及走回去时正是用图腾的时候
                if (arrive >= 2400 && HasFarmTotem() && Loc is not Farm && Loc != home.house)
                    notes.Add("背包里有传送图腾：农场：现在用 use_item 传送图腾：农场 直接回农场最快");
            }
            return notes.Count > 0 ? string.Join("\n", notes) : null;
        }

        /// <summary>只挑背包里可出货且没标【留着】的五样，保留格号以便点名出货。</summary>
        internal static List<(string name, int slot)> BedtimeShipmentCandidates(IEnumerable<(string name, bool reserved)> items)
            => items.Select((item, slot) => (item, slot))
                .Where(p => !string.IsNullOrWhiteSpace(p.item.name) && !p.item.reserved)
                .DistinctBy(p => p.item.name, StringComparer.OrdinalIgnoreCase).Take(5)
                .Select(p => (p.item.name, p.slot)).ToList();

        // 游戏从建筑门进屋时落在第一条出口传送格上面一格。
        private static Point? ExitArrivalTile(GameLocation loc, Exit exit)
            => exit.Kind != ExitKind.BuildingDoor ? exit.TargetTile
                : loc.warps.Count > 0 ? new Point(loc.warps[0].X, loc.warps[0].Y - 1) : null;

        private static List<Point> BedtimeExitPath(GameLocation map, Point start, Exit exit)
        {
            if (exit.Kind == ExitKind.Warp || exit.IsTouch)
                return Pathfinder.FindPath(map, start, new[] { exit.Tile });
            var stands = Pathfinder.AdjacentStandTiles(map, exit.Tile).Where(p => !Pathfinder.IsTouchWarp(map, p.X, p.Y)).ToList();
            var south = exit.Tile + new Point(0, 1);
            if (exit.Kind == ExitKind.BuildingDoor && stands.Contains(south)
                && Pathfinder.FindPath(map, start, new[] { south }) is { } preferred)
                return preferred;
            return Pathfinder.FindPath(map, start, stands);
        }

        private static (Point tile, int minutes)? BedtimeFarmArrival(Farm farm, int now)
        {
            var map = Loc;
            var tile = Player.TilePoint;
            int minutes = ToMinutes(now);
            if (map == farm)
                return (tile, minutes);
            if (Exits.PlanRoute(map, farm.NameOrUniqueName) is not { Count: > 0 } route)
                return null;

            foreach (var exit in route)
            {
                // 不把等车、船或矿车的时间算成步行。
                if (exit.Kind is ExitKind.Bus or ExitKind.Minecart || BedtimeExitPath(map, tile, exit) is not { } path)
                    return null;
                minutes += WalkMinutes(path.Count - 1, 1);
                int when = FromMinutes(minutes);
                if (minutes + 30 >= ToMinutes(2400) || (exit.OpenTime >= 0 && when < exit.OpenTime)
                    || (exit.CloseTime >= 0 && when >= exit.CloseTime))
                    return null;
                map = Game1.getLocationFromName(exit.Target);
                if (map == null || ExitArrivalTile(map, exit) is not Point entry || !map.isTileOnMap(entry.X, entry.Y))
                    return null;
                tile = entry;
            }
            return (tile, minutes);
        }

        internal static string ShippingBedtimeReminder()
        {
            int now = Game1.timeOfDay;
            if (now < 1900 || now >= 2330 || Player.Stamina <= 15 || Game1.eventUp || Game1.activeClickableMenu != null)
                return null;

            var reserved = ReservedChecker();
            var candidates = BedtimeShipmentCandidates(Player.Items.Select(i => i != null && i.Stack > 0 && i.canBeShipped()
                ? (i.DisplayName, reserved(i) != null) : (null, false)));
            if (candidates.Count == 0)
                return null;

            var farm = Game1.getFarm();
            if (BedtimeFarmArrival(farm, now) is not { } arrival)
                return null;
            var (from, minutes) = arrival;
            var bin = farm.buildings.OfType<ShippingBin>()
                .OrderBy(b => Util.Manhattan(new Point(b.tileX.Value, b.tileY.Value), from)).FirstOrDefault();
            var (home, bed, _, _) = ResolveAiHome();
            if (bin == null || home == null || Exits.PlanRoute(farm, home.NameOrUniqueName) is not { Count: 1 } route)
                return null;

            var position = Loc == farm ? Player.Tile : new Vector2(from.X, from.Y);
            if (Vector2.Distance(position, new Vector2(bin.tileX.Value + 0.5f, bin.tileY.Value)) > 2f)
            {
                var stands = Enumerable.Range(0, bin.tilesWide.Value)
                    .SelectMany(dx => Pathfinder.AdjacentStandTiles(farm, new Point(bin.tileX.Value + dx, bin.tileY.Value)))
                    .Where(p => !Pathfinder.IsTouchWarp(farm, p.X, p.Y)).ToList();
                var path = Pathfinder.FindPath(farm, from, stands);
                if (path == null)
                    return null;
                from = path[^1];
                minutes += WalkMinutes(path.Count - 1, 0);
            }

            var door = route[0];
            var toDoor = BedtimeExitPath(farm, from, door);
            if (toDoor == null)
                return null;
            var entry = ExitArrivalTile(home, door);
            if (entry is not Point start || !home.isTileOnMap(start.X, start.Y))
                return null;
            var toBed = Pathfinder.FindPath(home, start, new[] { bed });
            // 给几次出货、开门和意外绕路留三十分钟。
            if (toBed == null || minutes + WalkMinutes(toDoor.Count + toBed.Count - 2, 1) + 30 >= ToMinutes(2400))
                return null;

            string items = string.Join("、", candidates.Select(c => $"{Util.ItemLabel(Player.Items[c.slot])}（格 {c.slot}）"));
            return $"睡前如果要卖，背包里可出货的有：{items}。用 ship_items 的 item 填格号，出完就回家 sleep";
        }

        public IEnumerable<object> Wait(int? minutesArg, string until)
        {
            int start = Game1.timeOfDay;
            int startMin = start / 100 * 60 + start % 100;
            // AI 心里记的时间常常是旧的（以为 18:00 其实已经 21:00），按“等到几点”算就不会多等；
            // 目标时间已经过了就不等，直接报现在几点
            int minutes;
            if (!string.IsNullOrWhiteSpace(until))
            {
                if (!TryParseClock(until, out int untilMin))
                {
                    yield return ActionResult.Fail($"until 看不懂：{until}。写成 18:00 这样的时间。现在是 {Util.TimeString(start)}");
                    yield break;
                }
                if (untilMin <= startMin)
                {
                    yield return ActionResult.Success($"没有等：现在已经是 {Util.TimeString(start)}，过了 {Util.TimeString(untilMin / 60 * 100 + untilMin % 60)}。"
                        + FestivalWaitNote(start));
                    yield break;
                }
                minutes = untilMin - startMin;
            }
            else
                minutes = minutesArg ?? 60;
            // 一次最多等两小时：等太久中途发生什么都看不到，剩下的再 wait 一次
            int asked = minutes;
            minutes = Math.Clamp(minutes, 10, MaxWaitMinutes);
            string rest = asked > MaxWaitMinutes ? $"（一次最多等 {MaxWaitMinutes} 分钟；你要等 {asked} 分钟，还差 {asked - MaxWaitMinutes} 分钟，需要的话再 wait 一次）" : "";
            int targetMin = startMin + minutes;
            // 节日当天别把入场时间等过去：没开始就等到开始为止；已经开始了最多等到结束前半小时
            string festStop = "";
            var fest = Game1.isFestival() ? null : Knowledge.TodaysFestival();
            if (fest != null)
            {
                int fs = fest.Start / 100 * 60 + fest.Start % 100, fe = fest.End / 100 * 60 + fest.End % 100;
                if (startMin < fs && targetMin > fs)
                {
                    targetMin = fs;
                    rest = "";
                    festStop = $"。{fest.Name}{Util.TimeString(fest.Start)} 开始，等到开始就停了，现在去 {fest.Location} 能进场";
                }
                else if (startMin >= fs && startMin < fe && targetMin > fe - 30)
                {
                    targetMin = Math.Max(startMin + 10, fe - 30);
                    rest = "";
                    festStop = $"。{fest.Name}正在进行，{Util.TimeString(fest.End)} 结束，没有多等，要参加现在就去 {fest.Location}";
                }
            }
            int startDay = Game1.dayOfMonth;
            for (int i = 0; i < 60 * 600; i++)
            {
                int now = Game1.timeOfDay / 100 * 60 + Game1.timeOfDay % 100;
                if (now >= targetMin || Game1.dayOfMonth != startDay)
                    break;
                // 剧情/对话期间时间是停的，继续等只会卡死（而且等待占着动作通道，dialogue 也发不进来）：立刻停下交给 AI 处理
                // 剧情标记卡住（没有真的剧情）时不算被打断，接着等，模组几秒内会解开它
                if ((Game1.eventUp && Game1.CurrentEvent != null) || Game1.activeClickableMenu != null)
                {
                    yield return ActionResult.Success($"等待被打断（{Util.TimeString(Game1.timeOfDay)}）：出现了剧情或界面，先处理它。\n{observer.DescribeMenu()}");
                    yield break;
                }
                yield return null;
            }
            // 白天干等的时候田里还有活：提一句，下次可以先去干活再回来（不拦着，有时候等就是对的）
            string idle = "";
            if (Game1.timeOfDay < 1800 && minutes >= 30)
            {
                var work = CropWorkElsewhere();
                int thirsty = work.Sum(w => w.thirsty), ripe = work.Sum(w => w.ripe);
                if (thirsty > 0 || ripe > 0)
                    idle = $"。顺便说一句：{string.Join("、", work.Select(w => FieldName(w.loc)).Distinct())}还有"
                        + string.Join("、", new[] { thirsty > 0 ? $"{thirsty} 格要浇水" : null, ripe > 0 ? $"{ripe} 格能收" : null }.Where(x => x != null))
                        + "，等人/等开门的空档可以先去干活，算好时间再回来";
            }
            yield return ActionResult.Success($"等待结束：从 {Util.TimeString(start)} 等到 {Util.TimeString(Game1.timeOfDay)}{rest}{festStop}{idle}");
        }

        /// <summary>18:00、1800、18 这类写法转成当天的分钟数（凌晨 1、2 点写 25:00/26:00 也认）。</summary>
        private static bool TryParseClock(string s, out int minutes)
        {
            minutes = 0;
            s = s.Trim().Replace("：", ":");
            int h, m = 0;
            if (s.Contains(':'))
            {
                var parts = s.Split(':');
                if (parts.Length != 2 || !int.TryParse(parts[0], out h) || !int.TryParse(parts[1], out m))
                    return false;
            }
            else if (int.TryParse(s, out int n))
            {
                if (n >= 100) { h = n / 100; m = n % 100; }
                else h = n;
            }
            else
                return false;
            if (h < 6 && h >= 0) h += 24;
            if (h > 26 || m < 0 || m >= 60)
                return false;
            minutes = h * 60 + m;
            return true;
        }

        /// <summary>节日当天、还能进场时提醒一句，免得以为错过了或者忘了去。</summary>
        private static string FestivalWaitNote(int time)
        {
            var fest = Game1.isFestival() ? null : Knowledge.TodaysFestival();
            if (fest == null || time >= fest.End)
                return "";
            return time < fest.Start
                ? $"今天{fest.Name}{Util.TimeString(fest.Start)}~{Util.TimeString(fest.End)} 在 {fest.Location}"
                : $"{fest.Name}正在进行，{Util.TimeString(fest.End)} 结束，要参加现在就去 {fest.Location}";
        }

        private const int MaxWaitMinutes = 120;

        // ───────────────────────── 剧情标记卡住 ─────────────────────────

        private int stuckEventTicks;

        /// <summary>
        /// 正在播放的普通剧情（不算节日、夜里的农场事件）给 AI 看的说明：在哪、有谁、怎么推进。没有返回 null。
        /// 动作途中冒出剧情时用它停下动作（MainThread）。
        /// </summary>
        internal static string SceneStartedNote()
        {
            if (!Game1.eventUp || Game1.farmEvent != null)
                return null;
            var ev = Game1.CurrentEvent;
            if (ev is { isFestival: true })
                return null;
            // 坐威利的船去姜岛（-78765）、从姜岛回来（-157039427）的过场是坐船本身，不算半路冒出来的剧情
            if (ev?.id is "-78765" or "-157039427")
                return null;
            var who = ev?.actors.Where(a => a != null).Select(a => a.displayName).Distinct().Take(3).ToList() ?? new List<string>();
            return $"在 {Loc?.DisplayName ?? "这里"} 触发了剧情{(who.Count > 0 ? "（" + string.Join("、", who) + "）" : "")}，刚才的动作停下了，没做完。"
                + "用 dialogue 推进对话，或者 skip_event 跳过；剧情放完、人回到地图上以后再接着做" + MenuNote();
        }

        /// <summary>
        /// 动作被剧情/界面打断时，把当前界面（对话框的说话人和文字、选项）直接附在回复里，不用再 get_state 一次。没有界面返回空串。
        /// </summary>
        internal static string MenuNote()
        {
            try
            {
                if (Game1.activeClickableMenu == null)
                    return "";
                string menu = sharedObserver?.DescribeMenu();
                if (string.IsNullOrEmpty(menu))
                    return "";
                if (menu.Length > 700)
                    menu = menu.Substring(0, 700) + "…（get_state 看完整内容）";
                return "。当前界面：\n" + menu;
            }
            catch
            {
                return "";
            }
        }

        private const string StuckEventHint = "游戏的剧情标记卡住了（其实没有剧情在播），模组会在几秒内自动解开：用 skip_event（它会把剩下的对话说完、等标记解开），或者 wait 1 分钟再试，不用换别的动作";

        /// <summary>
        /// Game1.eventUp 开着，但当前地图没有剧情、没有界面、也不在切场景/淡入淡出：游戏自己不会再关掉它，
        /// 所有动作都会被“正在播放剧情事件”挡住，时间也停住（冬8日冰雪节路上在镇子里就卡成这样）。
        /// 持续 5 秒就记下现场（以便查原因），再用游戏自己结束剧情的 Game1.eventFinished() 收尾。每帧调用。
        /// </summary>
        /// <summary>
        /// 人被带离了放剧情的地图（比如马龙的剧情还在矿洞入口播，人已经进了第 1 层）：那段剧情留在原地图上，
        /// 下次回去会接着播一半。剧情卡住、人被困地图外时一起收拾：别的地图上的普通剧情直接丢掉（节日不动）。
        /// </summary>
        private static void DropOrphanEvents(StardewModdingAPI.IMonitor monitor)
        {
            foreach (var l in Game1.locations.Where(l => l != Loc && l.currentEvent is { isFestival: false }).ToList())
            {
                monitor.Log($"丢掉留在 {l.NameOrUniqueName} 上没播完的剧情 {l.currentEvent.id}（人已经不在那里）", StardewModdingAPI.LogLevel.Info);
                l.currentEvent = null;
            }
        }

        public void RecoverStuckEvent(StardewModdingAPI.IMonitor monitor)
        {
            bool stuck = Game1.eventUp && Game1.CurrentEvent == null && Game1.farmEvent == null
                && Game1.activeClickableMenu == null && Game1.currentMinigame == null
                && !Game1.isWarping && !Game1.fadeToBlack && !Game1.globalFade && !Game1.newDay
                && Game1.locationRequest == null;
            if (!stuck)
            {
                stuckEventTicks = 0;
                return;
            }
            if (++stuckEventTicks < 300)
                return;
            stuckEventTicks = 0;
            var withEvent = Game1.locations.Where(l => l.currentEvent != null)
                .Select(l => $"{l.NameOrUniqueName}:{l.currentEvent.id}{(l.currentEvent.isFestival ? "(节日)" : "")}").ToList();
            DropOrphanEvents(monitor);
            monitor.Log($"剧情标记卡住了：eventUp=true 但 {Loc?.NameOrUniqueName} 没有剧情；位置 {Player.TilePoint}，eventOver={Game1.eventOver}，"
                + $"有剧情的地图：{(withEvent.Count > 0 ? string.Join("、", withEvent) : "无")}，时间 {Util.Stamp()}。已用 eventFinished 解开。",
                StardewModdingAPI.LogLevel.Warn);
            try
            {
                Game1.eventFinished();
            }
            catch (Exception ex)
            {
                // eventFinished 依赖的状态不全时退回最小的解法
                monitor.Log("eventFinished 失败，直接清掉标记：" + ex.Message, StardewModdingAPI.LogLevel.Warn);
                Game1.eventUp = false;
                Player.CanMove = true;
                Game1.displayHUD = true;
            }
        }

        // ───────────────────────── 人在地图外面 / 剧情后卡在异常位置 ─────────────────────────

        private int offMapTicks;
        private bool wasInEvent;
        private bool postEventVerifyPending;
        private int postEventVerifyTicks;

        /// <summary>是否处于地图外、(0,0) 或极左上角（联机剧情结束位置恢复错误常见落点）。</summary>
        internal static bool IsSuspiciousCornerOrOrigin(Point tile, int mapWidth, int mapHeight) =>
            tile == Point.Zero
            || tile.X < 0 || tile.Y < 0 || tile.X >= mapWidth || tile.Y >= mapHeight
            || (tile.X <= 2 && tile.Y <= 4);

        /// <summary>是否处于正常占用状态（坐着、骑马、游泳、用工具/钓鱼/吃东西/播动画），避免把正常状态误判成卡死脱困。</summary>
        internal static bool ShouldSkipPositionRescue(
            bool afterEvent, bool isSitting, bool isRidingHorse, bool isSwimming,
            bool usingTool, bool isEating, bool isFishing, bool cannotMove, bool onMap)
        {
            if (!onMap)
                return false;
            if (isSitting || isRidingHorse || isSwimming)
                return true;
            if (!afterEvent && (usingTool || isEating || isFishing || cannotMove))
                return true;
            return false;
        }

        private static bool PlayerShouldSkipRescue(bool afterEvent, bool onMap)
        {
            bool isFishing = Player.CurrentTool is FishingRod rod
                && (rod.isFishing || rod.isCasting || rod.isTimingCast || rod.inUse());
            return ShouldSkipPositionRescue(
                afterEvent: afterEvent,
                isSitting: Player.IsSitting(),
                isRidingHorse: Player.mount != null || Player.isRidingHorse(),
                isSwimming: Player.swimming.Value || Player.bathingClothes.Value,
                usingTool: Player.UsingTool,
                isEating: Player.isEating,
                isFishing: isFishing,
                cannotMove: !Player.CanMove,
                onMap: onMap);
        }

        /// <summary>判断当前站位是否属于需要自动脱困的异常位置（地图外、不可走格、(0,0)、或剧情后/边角孤立死角）。</summary>
        internal static bool NeedsPositionRescue(
            Point tile, bool onMap, bool passable, bool afterEvent,
            bool canReachAnyExit, bool hasReachableExits, int mapWidth, int mapHeight)
        {
            if (!onMap || !passable || tile == Point.Zero)
                return true;
            if (hasReachableExits && !canReachAnyExit)
                return afterEvent || IsSuspiciousCornerOrOrigin(tile, mapWidth, mapHeight);
            return false;
        }

        /// <summary>从候选锚点里挑一个可站立且能连到地图出口的脱困格（排除 (0,0) 与当前卡死格）。</summary>
        internal static Point? PickRescueTile(
            Point current, Point? beforeEvent, IEnumerable<Point> exitAnchors, Point mapCenter,
            Func<Point, bool> isStandable, Func<Point, bool> canReachExit)
        {
            bool Good(Point p, bool checkExit) =>
                p != Point.Zero && isStandable(p) && (!checkExit || canReachExit == null || canReachExit(p));

            for (int pass = 0; pass < 2; pass++)
            {
                bool checkExit = pass == 0 && canReachExit != null;
                if (beforeEvent is Point b && b != current && Good(b, checkExit))
                    return b;
                // 先看当前位置附近小范围（如只偏进墙体 1~2 格）
                for (int r = 1; r <= 6; r++)
                    for (int dx = -r; dx <= r; dx++)
                        for (int dy = -r; dy <= r; dy++)
                            if (Math.Max(Math.Abs(dx), Math.Abs(dy)) == r)
                            {
                                var p = new Point(current.X + dx, current.Y + dy);
                                if (Good(p, checkExit))
                                    return p;
                            }
                var anchors = new List<Point>();
                if (exitAnchors != null)
                    anchors.AddRange(exitAnchors);
                anchors.Add(mapCenter);
                foreach (var anchor in anchors)
                {
                    for (int r = 0; r <= 12; r++)
                        for (int dx = -r; dx <= r; dx++)
                            for (int dy = -r; dy <= r; dy++)
                                if (Math.Max(Math.Abs(dx), Math.Abs(dy)) == r)
                                {
                                    var p = new Point(anchor.X + dx, anchor.Y + dy);
                                    if (Good(p, checkExit))
                                        return p;
                                }
                }
            }
            return null;
        }

        private static bool IsSafeStandTile(GameLocation loc, Point p) =>
            loc.isTileOnMap(p.X, p.Y) && Pathfinder.IsPassable(loc, p.X, p.Y) && !Pathfinder.IsTouchWarp(loc, p.X, p.Y);

        private static List<Point> GetExitAnchors(GameLocation loc)
        {
            var anchors = Exits.Get(loc).Select(e => e.Tile).ToList();
            if (loc is MineShaft mine)
                anchors.Insert(0, new Point((int)mine.tileBeneathLadder.X, (int)mine.tileBeneathLadder.Y));
            else if (loc is IslandWest)
                anchors.Insert(0, IslandWestDefaultSpot);
            return anchors;
        }

        private static List<Point> GetExitStandTiles(GameLocation loc, List<Point> anchors)
        {
            var goals = new HashSet<Point>();
            foreach (var a in anchors)
            {
                if (IsSafeStandTile(loc, a))
                {
                    goals.Add(a);
                    continue;
                }
                foreach (var p in Pathfinder.NearestStandTiles(loc, new Point(
                    Math.Clamp(a.X, 0, Math.Max(0, Pathfinder.MapWidth(loc) - 1)),
                    Math.Clamp(a.Y, 0, Math.Max(0, Pathfinder.MapHeight(loc) - 1))), 3))
                {
                    if (!Pathfinder.IsTouchWarp(loc, p.X, p.Y))
                        goals.Add(p);
                }
            }
            return goals.ToList();
        }

        /// <summary>检查当前位置是否困在地图外、不可走格、(0,0) 或孤立角落；若是则自动挪到最近可走入口，返回是否执行了脱困。</summary>
        private bool TryRescueIfTrapped(StardewModdingAPI.IMonitor monitor, string reason, bool afterEvent)
        {
            var loc = Loc;
            if (loc == null)
                return false;
            var at = Player.TilePoint;
            int mw = Pathfinder.MapWidth(loc), mh = Pathfinder.MapHeight(loc);
            bool onMap = loc.isTileOnMap(at.X, at.Y);
            if (PlayerShouldSkipRescue(afterEvent, onMap))
                return false;
            bool passable = onMap && Pathfinder.IsPassable(loc, at.X, at.Y);
            // 快速放行：不在剧情刚结束检查、且在地图内可走且不在可疑角落时，不做出口连通检查
            if (!afterEvent && onMap && passable && !IsSuspiciousCornerOrOrigin(at, mw, mh))
                return false;

            var anchors = GetExitAnchors(loc);
            var exitGoals = GetExitStandTiles(loc, anchors);
            bool hasExits = exitGoals.Count > 0;
            bool canReachExit = onMap && passable && hasExits && Pathfinder.FindPath(loc, at, exitGoals, maxNodes: 8000) != null;

            if (!NeedsPositionRescue(at, onMap, passable, afterEvent, canReachExit, hasExits, mw, mh))
                return false;

            var before = new Point((int)Player.positionBeforeEvent.X, (int)Player.positionBeforeEvent.Y);
            Point? to = PickRescueTile(
                at, before, anchors, new Point(mw / 2, mh / 2),
                p => IsSafeStandTile(loc, p),
                hasExits ? p => Pathfinder.FindPath(loc, p, exitGoals, maxNodes: 8000) != null : null);

            if (monitor != null)
            {
                DropOrphanEvents(monitor);
                monitor.Log($"{reason}：{loc.NameOrUniqueName} ({at.X},{at.Y})（onMap={onMap}, passable={passable}, canReachExit={canReachExit}）；剧情前位置 ({before.X},{before.Y})，时间 {Util.Stamp()}。"
                    + (to is Point t ? $"已自动挪到 ({t.X},{t.Y})。" : "找不到能站的格子，没有动她。"), StardewModdingAPI.LogLevel.Warn);
            }
            if (to is Point target)
            {
                Player.Halt();
                Player.setTileLocation(new Vector2(target.X, target.Y));
                Player.CanMove = true;
                Player.ignoreCollisions = false;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 没有剧情、界面、小游戏，也不在切场景，人却站在地图外面、不可走格、(0,0) 或剧情后落在孤立死角（如联机 farmhand 剧情后落到 Town (0,0)/(0,4)）：
        /// 剧情刚结束时等画面稳定后立即检查脱困；平时持续 5 秒也自动送回最近可走入口。每帧调用。
        /// </summary>
        public void RecoverOffMap(StardewModdingAPI.IMonitor monitor)
        {
            if (Game1.eventUp || Game1.CurrentEvent != null)
            {
                wasInEvent = true;
                postEventVerifyPending = false;
                postEventVerifyTicks = 0;
                offMapTicks = 0;
                return;
            }
            bool settled = Loc != null
                && !Game1.eventUp && Game1.CurrentEvent == null && Game1.farmEvent == null
                && Game1.activeClickableMenu == null && Game1.currentMinigame == null
                && !Game1.isWarping && !Game1.fadeToBlack && !Game1.globalFade && !Game1.newDay
                && Game1.locationRequest == null;
            if (!settled)
            {
                offMapTicks = 0;
                return;
            }
            if (wasInEvent)
            {
                wasInEvent = false;
                postEventVerifyPending = true;
                postEventVerifyTicks = 0;
            }
            if (postEventVerifyPending)
            {
                if (++postEventVerifyTicks >= 20)
                {
                    postEventVerifyPending = false;
                    postEventVerifyTicks = 0;
                    TryRescueIfTrapped(monitor, "剧情结束后位置异常", afterEvent: true);
                }
                return;
            }

            var at = Player.TilePoint;
            int mw = Pathfinder.MapWidth(Loc), mh = Pathfinder.MapHeight(Loc);
            bool onMap = Loc.isTileOnMap(at.X, at.Y);
            if (PlayerShouldSkipRescue(afterEvent: false, onMap: onMap))
            {
                offMapTicks = 0;
                return;
            }
            bool suspect = !onMap
                || !Pathfinder.IsPassable(Loc, at.X, at.Y)
                || IsSuspiciousCornerOrOrigin(at, mw, mh);
            if (!suspect)
            {
                offMapTicks = 0;
                return;
            }
            if (++offMapTicks < 300)
                return;
            offMapTicks = 0;
            TryRescueIfTrapped(monitor, "人卡在地图外或异常位置", afterEvent: false);
        }

        // ───────────────────────── 夜间自动确认 ─────────────────────────

        private IClickableMenu autoMenu;
        private int autoMenuTicks;

        /// <summary>自动确认结算界面和不需要选择的升级界面（每帧调用）。</summary>
        public void AutoConfirmNightMenus()
        {
            var menu = Game1.activeClickableMenu;
            if (menu != autoMenu)
            {
                autoMenu = menu;
                autoMenuTicks = 0;
                return;
            }
            autoMenuTicks++;
            try
            {
                if (menu is ShippingMenu && autoMenuTicks == 240)
                    reflection.GetMethod(menu, "okClicked").Invoke();
                else if (menu is LevelUpMenu lvl && !lvl.isProfessionChooser && autoMenuTicks == 180)
                    lvl.okButtonClicked();
            }
            catch
            {
                // 忽略，下一帧/AI 会处理
            }
        }
    }
}
