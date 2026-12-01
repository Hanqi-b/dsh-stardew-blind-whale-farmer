using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Characters;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Monsters;
using StardewValley.Objects;
using StardewValley.SpecialOrders;
using StardewValley.TerrainFeatures;
using SObject = StardewValley.Object;

namespace BlindWhaleFarmer
{
    /// <summary>把游戏画面“翻译”成纯文本，供不带视觉能力的大模型理解。</summary>
    internal sealed class Observer
    {
        private readonly ModConfig config;
        private readonly IReflectionHelper reflection;
        private readonly MainThread main;

        public Observer(ModConfig config, IReflectionHelper reflection, MainThread main)
        {
            this.config = config;
            this.reflection = reflection;
            this.main = main;
        }

        public const string Legend =
            "@你 .可走 #不可走 ~水 D出口/门 N村民 a动物 p宠物/马 M怪物 B建筑 $出货箱 " +
            "o石头/矿 w杂草 /树枝 *可捡的采集品 ?远古斑点(用锄头挖) X物品/机器/箱子 &机器有产物可收取 R大型障碍(大树桩/大石头) " +
            "T树 t小树苗 S树桩 F果树 b灌木 \"草 _地板/小路 =空耕地(干) :空耕地(已浇水) v作物(需浇水) c作物(已浇水/不需浇水) !作物可收获 d枯死作物 f家具 L矿洞下楼梯 H矿洞竖井";

        /// <summary>
        /// 每轮都一样的大段内容（箱子、穿戴、田地规划、图例、出口）上次给过、没变、而且没隔太久就只写一句“没变”，省 token。
        /// full=true（或 MCP 重新连接）时全部重给。
        /// </summary>
        private readonly Dictionary<string, (int hash, DateTime at)> lastShown = new();
        private static readonly TimeSpan RepeatAfter = TimeSpan.FromMinutes(10);
        private bool showAll;

        public void ResetSeen()
        {
            lock (lastShown)
                lastShown.Clear();
        }

        /// <summary>text 和上次一样就返回一句省略说明，否则原样返回并记下。</summary>
        private string Once(string key, string text)
        {
            if (text == null)
                return null;
            int h = text.GetHashCode();
            lock (lastShown)
            {
                if (!showAll && lastShown.TryGetValue(key, out var prev) && prev.hash == h && DateTime.UtcNow - prev.at < RepeatAfter)
                    return "（和上次 get_state 一样，没变化，省略；要看就 get_state full=true）";
                lastShown[key] = (h, DateTime.UtcNow);
            }
            return text;
        }

        private readonly ScreenHistory screenHistory = new();
        private readonly Dictionary<HUDMessage, (string text, int number)> hudSeen = new(ReferenceEqualityComparer.Instance);
        private DialogueBox lastBox;
        private string lastPage;
        private Event lastDialogueEvent;
        private int lastDialogueCommand;

        internal void ResetScreenHistory()
        {
            screenHistory.Clear();
            hudSeen.Clear();
            lastBox = null;
            lastPage = null;
            lastDialogueEvent = null;
        }

        internal void SampleScreen()
        {
            string stamp = null;
            // 原版合并或刷新 HUD 时会留着同一个对象，叠加物品只更新数量。
            if (hudSeen.Count > 0)
                foreach (var expired in hudSeen.Keys.Where(m => !Game1.hudMessages.Contains(m)).ToArray())
                    hudSeen.Remove(expired);
            foreach (var message in Game1.hudMessages)
            {
                string text = message.message;
                int count = message.number;
                bool known = hudSeen.TryGetValue(message, out var previous);
                if (!string.IsNullOrWhiteSpace(text) && ScreenHistory.HudChanged(known, previous, (text, count)))
                {
                    string quantity = count > 1 || (known && count >= 0 && count != previous.number) ? $" ×{count}" : "";
                    screenHistory.Add(stamp ??= Util.Stamp(), "提示", ScreenHistory.Clip(text, 160 - quantity.Length) + quantity, message);
                }
                hudSeen[message] = (text, count);
            }

            if (Game1.activeClickableMenu is not DialogueBox box)
            {
                lastBox = null;
                lastPage = null;
                return;
            }
            // 只收当前页，等对话框展开且已经开始显示文字。
            if (box.transitioning || box.characterIndexInDialogue <= 0)
                return;
            string page = box.getCurrentString();
            if (string.IsNullOrWhiteSpace(page) || (ReferenceEquals(lastBox, box) && lastPage == page))
                return;
            lastBox = box;
            lastPage = page;
            var ev = Game1.CurrentEvent;
            lastDialogueEvent = ev;
            lastDialogueCommand = ev?.CurrentCommand ?? -1;
            string speaker = box.characterDialogue?.speaker?.displayName;
            screenHistory.Add(stamp ?? Util.Stamp(), "台词", speaker != null && Game1.options.showPortraits ? $"{speaker}：{page}" : page);
        }

        internal bool SawCurrentEventDialogue(Event ev) =>
            ReferenceEquals(lastDialogueEvent, ev) && lastDialogueCommand == ev.CurrentCommand;

        internal Func<string> FieldSummary;

        public string Build(bool full = false, bool includeRecentScreen = false)
        {
            showAll = full;
            var sb = new StringBuilder();
            var player = Game1.player;
            var loc = Game1.currentLocation;
            var pt = player.TilePoint;

            sb.AppendLine("## 基本状态");
            if (FieldSummary?.Invoke() is string fields)
                sb.AppendLine(fields);
            if (main.TakeOutsideInventoryNote() is string outsideInventory)
                sb.AppendLine(outsideInventory);
            string weather = Game1.isRaining ? (Game1.isLightning ? "雷雨" : "下雨") : Game1.isSnowing ? "下雪" : "晴";
            sb.AppendLine($"时间：{Util.Stamp()}（{Game1.shortDayNameFromDayOfSeason(Game1.dayOfMonth)}），天气：{weather}，明天天气：{WeatherName(Game1.weatherForTomorrow)}");
            sb.AppendLine($"金钱：{player.Money}g  体力：{(int)player.Stamina}/{player.MaxStamina}{(player.exhausted.Value ? "（筋疲力尽：体力≤0 时跑不动，明早只有一半体力）" : "")}  生命：{player.health}/{player.maxHealth}  今日运气：{player.DailyLuck:+0.00;-0.00}");
            sb.AppendLine($"技能等级：耕种{player.FarmingLevel} 采矿{player.MiningLevel} 采集{player.ForagingLevel} 钓鱼{player.FishingLevel} 战斗{player.CombatLevel}");
            Safe(sb, () =>
            {
                // 今天谁过生日：用游戏自己的村民数据（不依赖 UI Info Suite），生日送最爱的礼物好感 8 倍
                var birthdays = new List<string>();
                Utility.ForEachVillager(n =>
                {
                    if (n.isBirthday() && n.CanSocialize)
                        birthdays.Add(n.displayName);
                    return true;
                });
                var fest = Knowledge.TodaysFestival();
                sb.AppendLine(TodayLine(birthdays, fest?.ToString()));
            });
            Safe(sb, () => AppendCrabPotSummary(sb));
            Safe(sb, () =>
            {
                if (GameActions.ToolUpgradeStatus() is string tool)
                    sb.AppendLine("工具升级：" + tool);
                if (player.daysUntilHouseUpgrade.Value > 0)
                    sb.AppendLine($"农舍正在升级，还要 {player.daysUntilHouseUpgrade.Value} 天");
                var building = Game1.getFarm().buildings.FirstOrDefault(b => b.isUnderConstruction());
                if (building != null)
                    sb.AppendLine($"Robin 正在农场施工：{building.buildingType.Value}（还要 {Math.Max(building.daysOfConstructionLeft.Value, building.daysUntilUpgrade.Value)} 天）");
                if (GameActions.DailyQuestHint() is string quest)
                    sb.AppendLine(quest);
                if (GameActions.SpecialOrderHint() is string order)
                    sb.AppendLine(order);
                if (GameActions.MasteryHint() is string mastery)
                    sb.AppendLine(mastery);
                if (GameActions.NightMarketHint() is string market)
                    sb.AppendLine(market);
                if (GameActions.SlayerRewardHint() is string slayer)
                    sb.AppendLine(slayer);
                if (GameActions.FarmCaveHint() is string cave)
                    sb.AppendLine(cave);
                if (GameActions.PanHint() is string panHint)
                    sb.AppendLine(panHint);
                if (GameActions.BooksellerHint() is string books)
                    sb.AppendLine(books);
                if (loc is not Forest && Game1.getLocationFromName("Forest") is Forest cartForest)
                {
                    bool cartDay = cartForest.travelingMerchantDay || cartForest.ShouldTravelingMerchantVisitToday();
                    var cartTile = cartForest.GetTravelingMerchantCartTile();
                    if (FormatTravelingCartHint(cartDay, Game1.timeOfDay, inForest: false, new Point(cartTile.X + 4, cartTile.Y + 1)) is string cartHint)
                        sb.AppendLine(cartHint);
                }
                if (HomeGiftboxHint(player, loc) is string giftHint)
                    sb.AppendLine(giftHint);
                if (GameActions.UnreadItemsHint() is string unread)
                    sb.AppendLine(unread);
                if (WitchStatueHint(player) is string witchStatue)
                    sb.AppendLine(witchStatue);
                if (GameActions.IslandHint() is string island)
                    sb.AppendLine(island);
                if (GameActions.AffordableParrotsHint() is string parrots)
                    sb.AppendLine(parrots);
                if (Once("farmtype", $"农场类型：{FarmTypeName()}（get_guide 专题“农场类型”有这种地图的要点）") is string ft && !ft.StartsWith("（"))
                    sb.AppendLine(ft);
                if (ModSupport.InstalledModsNote() is string modNote && Once("mods", modNote) is string mn && !mn.StartsWith("（"))
                    sb.AppendLine(mn);
                if (GameActions.SpendingAdvice() is string spend)
                    sb.AppendLine(Once("spend", spend) is string sp && sp.StartsWith("（") ? "【花钱建议】和上次一样，省略" : spend);
            });
            Safe(sb, () =>
            {
                var fest = Knowledge.TodaysFestival();
                if (fest != null && Game1.timeOfDay <= fest.End && !Game1.isFestival())
                {
                    string festShop = GameActions.FestivalShopHintForDay(Game1.currentSeason, Game1.dayOfMonth);
                    string shopHint = festShop != null ? $"；场内商店：{festShop}（入场后用 open_shop 逛摊）" : "";
                    sb.AppendLine($"今天是{fest}：建议参加（节日上打招呼加好感，主活动有奖励{shopHint}）。先 get_guide topic=节日 看这个节日做什么，"
                        + $"{Util.TimeString(fest.Start)}-{Util.TimeString(fest.End)} 之间用 festival enter 入场 → greet → open_shop → start。"
                        + $"节日当天镇上商店都关门；不参加的话这段时间别走 {fest.Location}（travel_to 会拦下）");
                }
                if (Game1.CurrentEvent is { isFestival: true } festEv)
                {
                    if (GameActions.FestivalMainRunning(festEv))
                        sb.AppendLine("【节日主活动已经开始了】马上用 festival start 加入（会自动过对白、捡彩蛋或钓鱼），大家要一起看完，别 festival leave");
                    else
                    {
                        var shops = GameActions.ShopsHere(Game1.currentLocation);
                        string shopHint = shops.Count > 0
                            ? $"；场内商店：{string.Join("、", shops.Select(s => s.Describe()))}（open_shop 或 festival shop 打开，buy 购买）"
                            : "";
                        string tokenHint = festEv.isSpecificFestival("fall16") ? $"（当前星星币：{Game1.player.festivalScore}）" : "";
                        sb.AppendLine(Game1.IsMasterGame
                            ? $"你正在节日里{tokenHint}：时间不走，普通工具不能用。用 festival greet 打招呼、open_shop 逛摊位、festival start 开始主活动、festival leave 离开{shopHint}"
                            : $"你正在节日里{tokenHint}：时间不走，普通工具不能用。用 festival greet 打招呼、open_shop 逛摊位；主活动只有主机能开始，用 festival start 做好准备并等主机开始；festival leave 离开{shopHint}");
                    }
                }
                if (GameActions.ThreatWarning() is string threat)
                    sb.AppendLine(threat);
                if (GameActions.BedtimeWarning() is string bed)
                    sb.AppendLine(bed);
                if (GameActions.ShippingBedtimeReminder() is string shipping)
                    sb.AppendLine(shipping);
            });
            if (player.mailbox.Count > 0)
                sb.AppendLine($"邮箱里有 {player.mailbox.Count} 封未读信件：邮箱在 Farm 的 ({player.getMailboxPosition().X},{player.getMailboxPosition().Y})，用 read_mail 一次读完（会自己走过去）。信里常有任务、物品，有的剧情要先读信才会触发（比如威利送鱼竿）");

            Safe(sb, () =>
            {
                if (GameActions.RomanceLine() is string romance)
                    sb.AppendLine(romance);
                if (GameActions.OtherPlayersLine() is string others)
                    sb.AppendLine(others);
                if (GameActions.ProactiveGiftHint() is string giftPrompt)
                    sb.AppendLine(giftPrompt);
                if (GameActions.TakeChat() is string chat)
                    sb.AppendLine(chat);
            });

            sb.AppendLine();
            sb.AppendLine("## 当前界面");
            Safe(sb, () => sb.AppendLine(DescribeMenu()));

            if (includeRecentScreen)
            {
                SampleScreen();
                var recent = screenHistory.TakeRecent();
                if (recent.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("## 最近的提示/台词");
                    foreach (var line in recent)
                        sb.AppendLine(line);
                }
            }

            sb.AppendLine();
            sb.AppendLine("## 位置");
            sb.AppendLine(LocationLine(loc.NameOrUniqueName, Safe(() => loc.DisplayName, null), loc.IsOutdoors, Pathfinder.MapWidth(loc), Pathfinder.MapHeight(loc)));
            sb.AppendLine($"你站在 ({pt.X},{pt.Y})，面朝{Util.DirName(player.FacingDirection)}");
            Safe(sb, () =>
            {
                // 联机时的农场工人：自己的小屋在哪、自己的田算门口多少格内（till_area / plant_seeds 不给坐标就在这一片）
                if (GameActions.MyCabinDoor() is Point door && Utility.getHomeOfFarmer(player)?.ParentBuilding is StardewValley.Buildings.Building cabin)
                    sb.AppendLine(CabinLine(cabin.tileX.Value, cabin.tileY.Value, door, GameActions.OwnFieldRadius));
            });
            Safe(sb, () =>
            {
                // 鸡舍、畜棚、小屋这些建筑里面：地点名是一串编号，说清楚这是哪栋建筑、门在农场哪儿
                if (loc.ParentBuilding is StardewValley.Buildings.Building b && b.GetParentLocation() is GameLocation parent)
                {
                    string kind = StardewValley.TokenizableStrings.TokenParser.ParseText(b.GetData()?.Name) ?? b.buildingType.Value;
                    string animals = loc is AnimalHouse ah ? $"，里面住着 {ah.animalsThatLiveHere.Count} 只动物（现在在屋里的 {loc.animals.Length} 只）" : "";
                    sb.AppendLine($"这里是{parent.DisplayName}上 ({b.tileX.Value},{b.tileY.Value}) 那栋{kind}（{b.buildingType.Value}）的里面{animals}。出门回到{parent.NameOrUniqueName}");
                }
            });
            // 有的剧情开头把主角藏在地图外面（马龙送剑是 -100,-100），坐标是负的、四周全空，AI 看了会以为出错了
            bool offMap = !loc.isTileOnMap(pt.X, pt.Y);
            if (offMap)
                sb.AppendLine(Game1.eventUp
                    ? "⚠ 你现在在地图外面：这是剧情把你暂时藏起来了，坐标和空地图都是正常的，不要 move_to/travel_to。用 dialogue 推进对话（或 skip_event 跳过），剧情会把你送回地图里"
                    : "⚠ 你现在在地图外面（剧情结束后没被送回来）。模组会在几秒内把你送回地图里：wait 1 分钟后再 get_state，不用做别的");
            Safe(sb, () =>
            {
                if (loc.canFishHere() && Util.FindTool<StardewValley.Tools.FishingRod>() >= 0 && HasWaterNearby(loc, pt, 30))
                    sb.AppendLine("附近有水，可以用 fish 工具钓鱼（会自动找岸边）");
            });
            Safe(sb, () => AppendMine(sb, loc, pt));
            if (loc is Forest curForest)
            {
                bool cartDay = curForest.travelingMerchantDay || curForest.ShouldTravelingMerchantVisitToday();
                var cartTile = curForest.GetTravelingMerchantCartTile();
                if (FormatTravelingCartHint(cartDay, Game1.timeOfDay, inForest: true, new Point(cartTile.X + 4, cartTile.Y + 1)) is string forestCart)
                    sb.AppendLine(forestCart);
            }
            if (loc is MermaidHouse)
                sb.AppendLine("美人鱼表演：进来几秒后自动开演，整场一分多钟（现实时间）。用 mermaid_show 等它演完并按顺序敲贝壳拿珍珠，别进来转一圈就出去（出去再进来要重新看）");
            if (loc is StardewValley.Locations.IslandWestCave1 cave)
            {
                if (cave.completed.Value)
                    sb.AppendLine("晶石洞谜题：已经解完（3 颗金核桃奖励已解锁）");
                else if (cave.netPhase.Value == StardewValley.Locations.IslandWestCave1.PHASE_WAIT_FOR_PLAYER_INPUT)
                    sb.AppendLine($"晶石洞谜题：第 {Math.Max(1, cave.currentDifficulty.Value - 2)} 轮等待点击，顺序 {GameActions.FormatCrystalSequence(cave.currentCrystalSequence.ToList(), cave.currentCrystalSequenceIndex.Value)}（也可直接用 crystal_cave 解完）");
                else
                    sb.AppendLine("晶石洞谜题：未完成（可用 crystal_cave 一键完成全部 5 轮，或 interact (6,2) 启动后按提示顺序点击晶石）");
            }
            Safe(sb, () =>
            {
                if (loc is StardewValley.Locations.IslandLocation il && il.locationGemBird.Value is { } bird && !bird.flying.Value)
                {
                    int bx = (int)(bird.position.X / 64f), by = (int)(bird.position.Y / 64f);
                    string gemName = GameActions.GemBirdDisplayName(bird.itemIndex.Value);
                    sb.AppendLine($"宝石鸟：今天姜岛下雨，({bx},{by}) 有一只掉【{gemName}】的宝石鸟（走过去会让它飞走并掉落{gemName}，对应 IslandShrine 的 {GameActions.GemBirdNameByLocation(loc.Name)} 基座）");
                }
                if (loc is StardewValley.Locations.IslandShrine shrine)
                {
                    var slots = GameActions.GemShrineSlots.Select(s =>
                    {
                        var ped = shrine.getObjectAtTile(s.tile.X, s.tile.Y) as StardewValley.Objects.ItemPedestal;
                        return (s.label, s.islandLoc, s.tile, ped?.heldObject.Value?.ItemId);
                    }).ToList();
                    sb.AppendLine(GameActions.FormatGemShrineStatus(shrine.puzzleFinished.Value, slots));
                }
                if (loc is StardewValley.Locations.IslandSouthEast se)
                {
                    var flutes = se.Objects.Pairs
                        .Where(p => p.Value.QualifiedItemId == "(O)464")
                        .OrderBy(p => (int)p.Key.Y).ThenBy(p => (int)p.Key.X)
                        .Select(p => (new Point((int)p.Key.X, (int)p.Key.Y), GameActions.ParseFlutePitch(p.Value)))
                        .ToList();
                    sb.AppendLine(GameActions.FormatMermaidPuzzleStatus(se.mermaidPuzzleFinished.Value, se.MermaidIsHere(), flutes));
                }
                if (loc is StardewValley.Locations.IslandSouthEastCave cave)
                {
                    int won = Game1.player.team.GetDroppedLimitedNutCount("Darts");
                    sb.AppendLine(GameActions.FormatPirateDartsStatus(
                        StardewValley.Locations.IslandSouthEastCave.isPirateNight(),
                        won, Game1.dayOfMonth, Game1.timeOfDay, Game1.IsRainingHere(cave)));
                }
            });

            sb.AppendLine();
            sb.AppendLine("## 背包（序号: 物品）");
            Safe(sb, () => AppendInventory(sb));
            Safe(sb, () => AppendDonationHints(sb));

            // 身上穿戴了什么：鞋子、戒指、帽子不在背包里，不写出来 AI 不知道戒指位还空着
            Safe(sb, () =>
            {
                sb.AppendLine();
                sb.AppendLine("## 穿戴（背包里有更好的鞋子、戒指会自动换上）");
                sb.AppendLine(Once("gear", GameActions.GearOverview()));
            });

            // 箱子里有什么每次都给出来，不用靠记忆（东西多时只列每个箱子里最多的几样，全部用 list_chests）
            Safe(sb, () =>
            {
                if (GameActions.ChestOverview() is string chests)
                {
                    sb.AppendLine();
                    sb.AppendLine("## 箱子（所有地点，按数量列主要物品；找某样东西用 list_chests item=名字）");
                    string shown = Once("chests", chests);
                    // 折叠时也留一行摘要，不用重新查就知道箱子里大概有什么
                    sb.AppendLine(shown.StartsWith("（") ? $"（和上次一样，没变化，省略。摘要：{GameActions.ChestSummary()}；要看每个箱子就 get_state full=true，找某样东西用 list_chests）" : shown);
                }
            });

            Safe(sb, () =>
            {
                if (GameActions.StorageSpreadHint() is string storage)
                    sb.AppendLine(storage);
                if (GameActions.BigChestUpgradeHint() is string upgrade)
                    sb.AppendLine(upgrade);
            });

            Safe(sb, () =>
            {
                sb.AppendLine();
                sb.AppendLine("## 农场机器（含室内，完整位置用 list_machines）");
                sb.AppendLine(Once("farm_machines", GameActions.FarmMachineOverview()));
            });

            sb.AppendLine();
            sb.AppendLine("## 本地出口（travel_to 可以自动走多段路，下面只是本地点的直接出口）");
            Safe(sb, () =>
            {
                var exits = Exits.Get(loc);
                var lines = new StringBuilder();
                if (exits.Count == 0)
                    lines.AppendLine("无");
                foreach (var e in exits.OrderBy(e => e.Target))
                    lines.AppendLine("- " + e.Describe());
                sb.AppendLine(Once("exits:" + loc.NameOrUniqueName, lines.ToString().TrimEnd()));
            });

            sb.AppendLine();
            sb.AppendLine("## 人物");
            Safe(sb, () => AppendCharacters(sb, loc, pt));
            Safe(sb, () => AppendVillagerWhereabouts(sb, loc));
            Safe(sb, () => AppendAnimals(sb, loc, pt));

            sb.AppendLine();
            sb.AppendLine("## 作物（本地点全部）");
            Safe(sb, () =>
            {
                AppendCrops(sb, loc, pt);
                if (loc is Farm && GameActions.FieldOverview(loc) is string fields)
                    sb.AppendLine(Once("fields", fields));
                if (loc is Farm && FarmClutterHint(loc) is string clutter)
                    sb.AppendLine(clutter);
                if (GameActions.SprinklerClutterHint(loc) is string sprClutter)
                    sb.AppendLine(sprClutter);
                if (GameActions.UncoveredBySprinklerHint(loc) is string uncoveredSpr)
                    sb.AppendLine(uncoveredSpr);
                if (loc is not Farm)
                {
                    CountCrops(Game1.getFarm(), out int needWater, out int ready, out int total);
                    sb.AppendLine($"（农场概况：共 {total} 株作物，需浇水 {needWater}，可收获 {ready}）");
                }
            });

            sb.AppendLine();
            sb.AppendLine($"## 附近物体（半径 {config.ScanRadius} 格内；建筑与大树桩/大原木/大石头等大型障碍物全图列出，按距离排序）");
            Safe(sb, () => AppendNearby(sb, loc, pt));

            sb.AppendLine();
            if (offMap)
            {
                sb.AppendLine("## 文字地图");
                sb.AppendLine("（你在地图外面，四周什么都没有，地图省略；见上面“位置”里的说明）");
            }
            else
            {
                sb.AppendLine($"## 文字地图（以你为中心，左上角坐标=({pt.X - config.MapRadiusX},{pt.Y - config.MapRadiusY})，每个字符一格，向右 x+1，向下 y+1）");
                sb.AppendLine(Once("legend", "图例：" + Legend));
                Safe(sb, () => AppendMap(sb, loc, pt));
            }

            Safe(sb, () => AppendQuests(sb));
            return sb.ToString();
        }

        /// <summary>所有地点的蟹笼：哪里有收获、哪里没鱼饵。</summary>
        private static void AppendCrabPotSummary(StringBuilder sb)
        {
            var parts = new List<string>();
            foreach (var l in Game1.locations)
            {
                int total = 0, ready = 0, noBait = 0;
                foreach (var obj in l.objects.Values)
                {
                    if (obj is not CrabPot pot)
                        continue;
                    total++;
                    if (pot.readyForHarvest.Value && pot.heldObject.Value != null)
                        ready++;
                    else if (pot.NeedsBait(Game1.player) && pot.bait.Value == null)
                        noBait++;
                }
                if (total > 0)
                    parts.Add($"{l.NameOrUniqueName} {total}个（可收 {ready}，没饵 {noBait}）");
            }
            if (parts.Count > 0)
                sb.AppendLine("蟹笼：" + string.Join("；", parts) + "（check_crab_pots location=地点）");
        }

        /// <summary>背包里能捐给博物馆、能交给社区中心收集包的东西。</summary>
        private static void AppendDonationHints(StringBuilder sb)
        {
            if (Knowledge.MuseumCollection() is { } collection)
                sb.AppendLine($"博物馆已捐 {collection.Count(p => p.Donated)}/{collection.Count} 件（用 museum_info 看缺哪些）");
            var museum = Knowledge.MuseumDonatable();
            if (museum.Count > 0)
                sb.AppendLine($"可以捐给博物馆：{string.Join("、", museum.Select(i => i.DisplayName))}（用 donate_museum）");

            if (Knowledge.CommunityCenterUnavailable() != null)
                return;
            var hints = new List<string>();
            var vaultHints = new List<string>();
            foreach (var b in Knowledge.Bundles().Where(b => !b.Complete && Knowledge.IsBundleAvailable(b)))
            {
                int cost = Knowledge.VaultCost(b);
                if (cost > 0)
                {
                    if (Game1.player.Money >= cost)
                        vaultHints.Add($"{b.DisplayName}({cost}g)");
                    continue;
                }
                var have = Knowledge.InventoryMatches(b);
                if (have.Count > 0)
                    hints.Add($"{string.Join("、", have)}→{b.DisplayName}");
            }
            if (hints.Count > 0)
                sb.AppendLine($"可以交给社区中心收集包：{string.Join("；", hints.Take(8))}（用 donate_bundles；bundle_info 看还缺什么）");
            if (vaultHints.Count > 0)
                sb.AppendLine($"金库收集包钱够交：{string.Join("、", vaultHints)}（用 donate_bundles pay_vault=true 交钱并领奖励）");
        }

        /// <summary>动物：总体待办（任何地点都显示）+ 当前地点里每只动物的状态。</summary>
        private static void AppendAnimals(StringBuilder sb, GameLocation loc, Point pt)
        {
            if (Game1.getFarm().IsWinterHere() && GameActions.WinterHeaterHint() is { } heaters)
                sb.AppendLine(heaters);
            var houses = GameActions.AnimalBuildings();
            var all = houses.SelectMany(h => h.house.animals.Values).Concat(Game1.getFarm().animals.Values).ToList();
            if (all.Count == 0)
                return;
            int unpet = all.Count(a => !a.wasPet.Value);
            int toolReady = all.Count(a => a.isAdult() && a.currentProduce.Value != null
                && a.GetHarvestType() == StardewValley.GameData.FarmAnimals.FarmAnimalHarvestType.HarvestWithTool);
            int floor = houses.Sum(h => h.house.objects.Values.Count(o => o.IsSpawnedObject));
            int hayMissing = houses.Sum(h => Math.Max(0, h.house.animalsThatLiveHere.Count
                - h.house.objects.Values.Count(o => o.QualifiedItemId == "(O)178")));
            sb.AppendLine($"（动物共 {all.Count} 只：今天没摸 {unpet}，可挤奶/剪毛 {toolReady}，屋里地上待捡产物 {floor} 个，食槽缺干草 {hayMissing} 份，" +
                $"筒仓干草 {Game1.getFarm().piecesOfHay.Value}。有待办就用 care_animals）");

            foreach (var a in loc.animals.Values.OrderBy(a => Util.Manhattan(a.TilePoint, pt)).Take(12))
            {
                var t = a.TilePoint;
                string state = a.isAdult() ? (a.currentProduce.Value != null ? "有产物" : "") : "幼崽";
                sb.AppendLine($"动物 {a.displayName}（{a.type.Value}）({t.X},{t.Y}) 好感{a.friendshipTowardFarmer.Value}/1000" +
                    $"{(a.wasPet.Value ? " 今天已摸" : " 今天没摸")}{(state.Length > 0 ? " " + state : "")}");
            }
        }

        private static string WeatherName(string code) => code switch
        {
            "Sun" => "晴",
            "Rain" => "下雨（不用浇水）",
            "Storm" => "雷雨（不用浇水）",
            "Snow" => "下雪",
            "Wind" => "刮风",
            "Festival" => "节日",
            "GreenRain" => "绿雨",
            _ => code
        };

        private static bool HasWaterNearby(GameLocation loc, Point pt, int r)
        {
            for (int x = pt.X - r; x <= pt.X + r; x += 2)
                for (int y = pt.Y - r; y <= pt.Y + r; y += 2)
                    if (loc.isTileOnMap(x, y) && loc.isTileFishable(x, y))
                        return true;
            return false;
        }

        /// <summary>矿洞：层数、下楼梯/竖井/出口/电梯的位置。楼梯要先敲石头才会出现。</summary>
        private static void AppendMine(StringBuilder sb, GameLocation loc, Point pt)
        {
            if (loc is not MineShaft mine)
            {
                // 矿洞入口：AI 看得见电梯却不知道怎么坐。电梯就是 explore_mine 的 start_level，列出现在能按的层
                if (loc.Name == "Mine")
                {
                    int top = Math.Min(MineShaft.lowestLevelReached, 120) / 5 * 5;
                    sb.AppendLine(top < 5
                        ? "矿洞入口。电梯要下到第 5 层才解锁，现在用 explore_mine 从第 1 层往下走。"
                        : $"矿洞入口。坐电梯不用自己点电梯：explore_mine start_level=层数 直接到那一层再往下打（不耗体力）。现在能到：{string.Join("、", Enumerable.Range(1, top / 5).Select(i => i * 5))}。"
                          + (top >= 120 ? "120 层是最底层，下面没有了，别再选 120：铜矿 5~35、铁矿 45~75、金矿 85~115，铱矿去骷髅洞穴（explore_mine where=skull）。" : ""));
                }
                return;
            }
            var found = new List<(Point p, string what)>();
            int w = Pathfinder.MapWidth(loc), h = Pathfinder.MapHeight(loc);
            for (int x = 0; x < w; x++)
                for (int y = 0; y < h; y++)
                {
                    string what = MineTile(loc, x, y);
                    if (what != null)
                        found.Add((new Point(x, y), what));
                }
            int monsters = loc.characters.Count(c => c is Monster);
            sb.AppendLine($"矿洞第 {mine.mineLevel} 层，怪物 {monsters} 只。每5层可以坐电梯；敲碎石头有机会出现下楼梯。用 explore_mine 可以自动打怪、找楼梯、往下走；fight 只打附近的怪。");
            var rewards = GameActions.MineChests(mine).Select(c => $"({c.tile.X},{c.tile.Y})").ToArray();
            sb.AppendLine("本层未领取的奖励宝箱：" + (rewards.Length == 0 ? "无" : string.Join("、", rewards)));
            if (found.Count == 0)
                sb.AppendLine("这一层还没有出现下楼梯，继续用镐敲石头（clear_area 或 use_tool pickaxe）。");
            foreach (var (p, what) in found.OrderBy(f => Util.Manhattan(f.p, pt)))
                sb.AppendLine($"{what} ({p.X},{p.Y})，用 interact 使用");
        }

        // 夜市的摊位没有 Action 属性，游戏在 BeachNightMarket.checkAction 里按图块编号判断
        private static string NightMarketTile(GameLocation loc, int x, int y)
        {
            if (loc is Submarine)
                return loc.getTileIndexAt(x, y, "Buildings", "submarine tiles") == 217 ? "潜艇控制台（interact 后 dialogue choice=0 下潜/上浮，下潜后对着水 fish 钓深海鱼）" : null;
            if (loc is not BeachNightMarket)
                return null;
            return loc.getTileIndexAt(x, y, "Buildings", "night market") switch
            {
                595 => "装饰品船商店",
                69 or 877 => "免费礼物摊（17:00 后）",
                653 => "深海潜艇钓鱼",
                399 => "旅行商人",
                70 => "魔法船商店",
                68 => "画家（17:00 后卖画）",
                1285 => "传送人",
                _ => null
            };
        }

        private static string MineTile(GameLocation loc, int x, int y)
        {
            if (loc is not MineShaft)
                return null;
            return loc.getTileIndexAt(x, y, "Buildings", "mine") switch
            {
                173 => "下楼梯",
                174 => "竖井（跳下去会连降几层并掉血）",
                115 => "出口梯子（离开矿洞）",
                112 => "电梯",
                _ => null
            };
        }

        private static void Safe(StringBuilder sb, Action section)
        {
            try
            {
                section();
            }
            catch (Exception ex)
            {
                sb.AppendLine($"（这一部分读取失败：{ex.GetType().Name} {ex.Message}）");
            }
        }

        private static T Safe<T>(Func<T> read, T fallback)
        {
            try
            {
                return read();
            }
            catch
            {
                return fallback;
            }
        }

        /// <summary>“你的小屋：农场 (74,44)，门口 (76,47)；你的田算门口 10 格内……”。只给联机时的农场工人。</summary>
        internal static string CabinLine(int x, int y, Point door, int radius) =>
            $"你的小屋：农场 ({x},{y})（左上角），门口 ({door.X},{door.Y})。联机时你的田算门口 {radius} 格以内：till_area、plant_seeds 不给坐标就开在、种在这一片，不碰主机和别人的田（要用全农场的田传 shared=true）";

        /// <summary>有暗黑护身符且铁路女巫雕像还在时的提示。纯逻辑，便于单测。</summary>
        internal static string FormatWitchStatueHint(bool hasDarkTalisman, bool statueGone, Point? statueTile)
        {
            if (!hasDarkTalisman || statueGone || statueTile is not Point p)
                return null;
            return $"女巫雕像：带着暗黑护身符去 Railroad ({p.X},{p.Y}) 用 interact 解除封印";
        }

        private static Point? FindWitchStatueTile(Railroad railroad)
        {
            if (railroad?.Map == null)
                return null;
            int w = Pathfinder.MapWidth(railroad), h = Pathfinder.MapHeight(railroad);
            for (int x = 0; x < w; x++)
                for (int y = 0; y < h; y++)
                    if (railroad.getTileIndexAt(x, y, "Buildings", "untitled tile sheet") == 287)
                        return new Point(x, y);
            return null;
        }

        private static string WitchStatueHint(Farmer player)
        {
            if (player == null || !player.hasDarkTalisman)
                return null;
            if (Game1.MasterPlayer?.mailReceived.Contains("witchStatueGone") == true
                || player.mailReceived.Contains("witchStatueGone"))
                return null;
            if (Game1.getLocationFromName("Railroad") is not Railroad railroad || railroad.witchStatueGone.Value)
                return null;
            return FormatWitchStatueHint(hasDarkTalisman: true, statueGone: false, FindWitchStatueTile(railroad));
        }

        /// <summary>旅行货车（猪车）的可见提示：周五/周日在森林营业至 20:00。纯逻辑，便于单测。</summary>
        internal static string FormatTravelingCartHint(bool isCartDay, int timeOfDay, bool inForest, Point counterTile)
        {
            if (!isCartDay)
                return null;
            if (timeOfDay < 2000)
                return inForest
                    ? $"旅行货车（猪车）正在营业：柜台在 ({counterTile.X},{counterTile.Y})（20:00 收摊），用 open_shop 打开商店（或 interact x={counterTile.X} y={counterTile.Y}）"
                    : "旅行货车（猪车）今天在森林 Forest 营业（20:00 收摊），去 Forest 后用 open_shop 逛货车";
            return inForest ? "旅行货车（猪车）今天来过，20:00 已经收摊了" : null;
        }

        /// <summary>自己家（主机 FarmHouse、农场工人自己的 Cabin）里未拆开的礼物盒提示。纯逻辑，便于单测。</summary>
        internal static string FormatHomeGiftboxHint(bool isInHome, string homeName, Point tile, string itemsSummary)
        {
            string inside = string.IsNullOrEmpty(itemsSummary) ? "" : $"（里面有：{itemsSummary}）";
            return isInHome
                ? $"屋里 ({tile.X},{tile.Y}) 有一个未打开的礼物盒{inside}，用 interact x={tile.X} y={tile.Y} 打开"
                : $"你家里（{homeName}）的 ({tile.X},{tile.Y}) 还有一个未打开的礼物盒{inside}，先 travel_to 回家（{homeName}）再 interact x={tile.X} y={tile.Y} 打开";
        }

        /// <summary>地图/附近物体里礼物盒的显示文字与操作提示（区分自己家与别人的开局礼物盒）。纯逻辑，便于单测。</summary>
        internal static (string name, string hint) FormatGiftboxFeature(bool isStarterGift, bool canOpen, string ownerName, string myHomeName, string itemsSummary)
        {
            string inside = string.IsNullOrEmpty(itemsSummary) ? "" : $"（里面有：{itemsSummary}）";
            if (isStarterGift && !canOpen)
            {
                string who = string.IsNullOrEmpty(ownerName) ? "其他玩家" : ownerName;
                return ($"别人的开局礼物盒{inside}（{who} 的，你打不开；你自己的在 {myHomeName} 里）", "");
            }
            return ($"礼物盒{inside}", "interact 打开");
        }

        private static string HomeGiftboxHint(Farmer player, GameLocation currentLoc)
        {
            var home = Utility.getHomeOfFarmer(player);
            if (home == null)
                return null;
            foreach (var pair in home.Objects.Pairs)
            {
                if (pair.Value is not Chest { giftbox.Value: true } gift)
                    continue;
                string items = string.Join("、", gift.Items.Where(i => i != null).Select(i => $"{i.DisplayName}x{i.Stack}"));
                return FormatHomeGiftboxHint(
                    currentLoc == home || currentLoc?.NameOrUniqueName == home.NameOrUniqueName,
                    home.NameOrUniqueName,
                    new Point((int)pair.Key.X, (int)pair.Key.Y),
                    items);
            }
            return null;
        }

        /// <summary>“今日：生日 艾米丽（送最爱的礼物好感 8 倍）；节日 无”。天气和运气在上面一行已经写了，这里不重复。</summary>
        internal static string TodayLine(IReadOnlyCollection<string> birthdays, string festival)
        {
            string b = birthdays is { Count: > 0 } ? $"生日 {string.Join("、", birthdays)}（生日当天送最爱的礼物好感 8 倍，不受每周 2 次限制）" : "生日 无";
            return $"今日：{b}；节日 {(string.IsNullOrEmpty(festival) ? "无" : festival)}";
        }

        /// <summary>
        /// “位置”段第一行：地点名、室内还是室外、地图大小（M11 确认室内室外都有，并写明坐标范围）。
        /// 地图大小是格子数，坐标从 (0,0) 到 (宽-1,高-1)，和“你站在 (x,y)”同一套。
        /// </summary>
        internal static string LocationLine(string name, string displayName, bool outdoors, int width, int height)
        {
            string shown = string.IsNullOrEmpty(displayName) || displayName == name ? name : $"{name}（{displayName}）";
            return $"地点：{shown}，{(outdoors ? "室外" : "室内")}，地图大小 {width}x{height}（坐标 x 是 0~{width - 1}，y 是 0~{height - 1}）";
        }

        private void AppendInventory(StringBuilder sb)
        {
            var items = Game1.player.Items;
            int empty = 0;
            var parts = new List<string>();
            Func<Item, string> reserved;
            try
            {
                reserved = GameActions.ReservedChecker();
            }
            catch
            {
                reserved = _ => null;
            }
            for (int i = 0; i < Game1.player.MaxItems && i < items.Count; i++)
            {
                if (items[i] == null)
                {
                    empty++;
                    continue;
                }
                string mark = i == Game1.player.CurrentToolIndex ? "（手持）" : "";
                // 任务、特别订单、收集包要交的：别吃、别卖、别扔
                if (reserved(items[i]) is string why)
                    mark += $"【留着：{why}】";
                parts.Add($"{i}: {Util.ItemLabel(items[i])}{mark}");
            }
            foreach (var p in parts)
                sb.AppendLine(p);
            var here = Game1.currentLocation;
            bool onFarm = here is Farm || here is FarmHouse || here?.ParentBuilding?.GetParentLocation() is Farm;
            sb.AppendLine($"背包空位：{empty} 个（共 {Game1.player.MaxItems} 格）"
                + (onFarm && empty <= 4 ? "。快满了：出农场前先 tidy_backpack purpose=（mine/fish/town）把用不上的存进箱子" : ""));
        }

        /// <summary>
        /// 其他地点的村民现在在哪（按地点分组，一行一个地点），方便规划去认识人、找人送礼。
        /// 只列能社交、在可进入地图上的村民（跳过 SVE 的 *_WarpRoom 后台房间与地图外影子 NPC）；
        /// 用 Once 去重，避免 50+ 模组村民在没人移动时每次 get_state 都重复刷屏占 token。
        /// </summary>
        private void AppendVillagerWhereabouts(StringBuilder sb, GameLocation here)
        {
            var byLocation = new Dictionary<string, List<string>>();
            Utility.ForEachVillager(n =>
            {
                if (n.CanSocialize && n.currentLocation != null && n.currentLocation != here && !n.IsInvisible
                    && n.TilePoint.X >= 0 && n.TilePoint.Y >= 0
                    && !ModSupport.IsWarpRoom(n.currentLocation.NameOrUniqueName))
                {
                    string mark = "";
                    if (!Game1.player.friendshipData.TryGetValue(n.Name, out var f))
                        mark = "(未认识)";
                    else if (f.TalkedToToday)
                        mark = "✓";
                    if (n.isBirthday())
                        mark += "【生日】";
                    string key = n.currentLocation.NameOrUniqueName;
                    if (!byLocation.TryGetValue(key, out var names))
                        byLocation[key] = names = new List<string>();
                    names.Add(n.displayName + mark);
                }
                return true;
            });
            if (byLocation.Count == 0)
                return;
            var body = new StringBuilder();
            body.AppendLine("其他地点的村民（✓=今天聊过，未认识的标出来了；interact/give_gift 传名字会自动走过去）：");
            foreach (var (location, names) in byLocation.OrderByDescending(kv => kv.Value.Count).ThenBy(kv => kv.Key, StringComparer.Ordinal))
                body.AppendLine($"  {location}：{string.Join("、", names)}");
            string shown = Once("villagers", body.ToString().TrimEnd());
            sb.AppendLine(shown.StartsWith("（") ? "其他地点的村民：" + shown : shown);
        }

        private void AppendCharacters(StringBuilder sb, GameLocation loc, Point pt)
        {
            int count = 0;
            foreach (var npc in loc.characters.OrderBy(c => Util.Manhattan(c.TilePoint, pt)))
            {
                if (npc.IsInvisible)
                    continue;
                var t = npc.TilePoint;
                string extra = "";
                if (npc is Monster m)
                    extra = m is StardewValley.Monsters.Mummy { reviveTimer.Value: > 0 } downed
                        ? $" [倒在地上，{(downed.reviveTimer.Value + 999) / 1000} 秒后满血爬起来；武器砍不动，只有炸弹能炸死]"
                        : $" [怪物 HP {m.Health}]";
                else if (npc is Pet)
                    extra = " [宠物]";
                else if (npc is Horse)
                    extra = " [马]";
                else if (npc.IsVillager)
                {
                    if (Game1.player.friendshipData.TryGetValue(npc.Name, out var f))
                        extra = $" [好感 {f.Points / 250}心({f.Points}) 今天{(f.TalkedToToday ? "已" : "未")}聊天 本周送礼{f.GiftsThisWeek}/2{(f.GiftsToday > 0 ? " 今天已送礼" : "")}]";
                    else
                        extra = " [还没认识]";
                    if (npc.isBirthday())
                        extra += " 【今天生日！】";
                    // 背包里对他来说是最爱/喜欢/讨厌的东西，帮助送礼决策
                    if (Util.Manhattan(npc.TilePoint, pt) <= 20)
                    {
                        var tastes = Knowledge.InventoryTastes(npc);
                        var parts = new List<string>();
                        foreach (int taste in new[] { NPC.gift_taste_love, NPC.gift_taste_like, NPC.gift_taste_hate })
                            if (tastes.TryGetValue(taste, out var items))
                                parts.Add($"{Knowledge.TasteName(taste)}:{string.Join("、", items.Take(5))}");
                        if (parts.Count > 0)
                            extra += " 背包礼物[" + string.Join(" ", parts) + "]";
                    }
                }
                sb.AppendLine($"- {(npc is Monster mon ? GameActions.MonsterName(mon) : npc.displayName)}（{npc.Name}）在 ({t.X},{t.Y}){extra}");
                if (++count >= 20)
                    break;
            }
            // 动物由 AppendAnimals 单独列出（带好感和产物状态）
            if (count == 0 && loc.animals.Length == 0)
                sb.AppendLine("无");
        }

        public static void CountCrops(GameLocation loc, out int needWater, out int ready, out int total)
        {
            needWater = ready = total = 0;
            if (loc == null)
                return;
            foreach (var pair in loc.terrainFeatures.Pairs)
            {
                if (pair.Value is HoeDirt hd && hd.crop != null && !hd.crop.dead.Value)
                {
                    total++;
                    if (hd.readyForHarvest())
                        ready++;
                    else if (NeedsWater(hd))
                        needWater++;
                }
            }
        }

        public static bool NeedsWater(HoeDirt hd)
            => hd.crop != null && !hd.crop.dead.Value && !hd.crop.forageCrop.Value && !hd.isWatered() && hd.needsWatering() && !hd.readyForHarvest() && !DiesAtSeasonChange(hd);

        /// <summary>
        /// 季末最后一天、明天换季就会枯死的作物（和 Crop.newDay 一样：室外、不是四季都能种的地方、下个季节不在作物的季节里）。
        /// 浇了也白浇。温室、姜岛（SeedsIgnoreSeasonsHere）和跨季作物不算。
        /// </summary>
        public static bool DiesAtSeasonChange(HoeDirt hd)
        {
            var crop = hd?.crop;
            var loc = hd?.Location;
            if (crop == null || loc == null || Game1.dayOfMonth != 28 || !loc.IsOutdoors || loc.SeedsIgnoreSeasonsHere())
                return false;
            // 有自己季节的地方（比如沙漠以外的特殊地图）不按全局换季推
            if (loc.GetSeason() != Game1.season)
                return false;
            var next = (Season)(((int)Game1.season + 1) % 4);
            var seasons = crop.GetData()?.Seasons;
            return seasons != null && !seasons.Contains(next);
        }

        /// <summary>这块地图上明天换季会枯死、今天还没熟的作物数。</summary>
        public static int DoomedCrops(GameLocation loc)
            => loc == null ? 0 : loc.terrainFeatures.Pairs.Count(p => p.Value is HoeDirt hd && hd.crop != null && !hd.crop.dead.Value
                && !hd.readyForHarvest() && DiesAtSeasonChange(hd));

        public static int DaysLeft(Crop crop)
        {
            if (crop.fullyGrown.Value && crop.dayOfCurrentPhase.Value > 0)
                return crop.dayOfCurrentPhase.Value;
            int days = 0;
            var phases = crop.phaseDays;
            for (int i = crop.currentPhase.Value; i < phases.Count - 1; i++)
                days += phases[i];
            return Math.Max(0, days - crop.dayOfCurrentPhase.Value);
        }

        internal static string FormatFruitTreeLabel(string fruitName, int fruitCount)
        {
            string baseName = string.IsNullOrEmpty(fruitName) ? "果树" : fruitName + "树";
            return fruitCount > 0 ? $"{baseName}（{fruitCount} 个果子）" : baseName;
        }

        private void AppendCrops(StringBuilder sb, GameLocation loc, Point pt)
        {
            var needWater = new List<Point>();
            var ready = new List<Point>();
            var dead = new List<Point>();
            var emptyDirt = new List<Point>();
            var growing = new Dictionary<string, (int count, int minDays)>();
            var fruitTreesReady = new List<Point>();
            int readyFruits = 0;

            foreach (var pair in loc.terrainFeatures.Pairs)
            {
                if (pair.Value is FruitTree ft && !ft.stump.Value && ft.growthStage.Value >= FruitTree.treeStage && ft.fruit.Count > 0)
                {
                    fruitTreesReady.Add(new Point((int)pair.Key.X, (int)pair.Key.Y));
                    readyFruits += ft.fruit.Count;
                    continue;
                }
                if (pair.Value is not HoeDirt hd)
                    continue;
                var p = new Point((int)pair.Key.X, (int)pair.Key.Y);
                if (hd.crop == null)
                {
                    if (!loc.Objects.ContainsKey(pair.Key))
                        emptyDirt.Add(p);
                    continue;
                }
                if (hd.crop.dead.Value)
                {
                    dead.Add(p);
                    continue;
                }
                if (hd.readyForHarvest())
                {
                    ready.Add(p);
                    continue;
                }
                if (NeedsWater(hd))
                    needWater.Add(p);
                string name = Util.ObjectName(hd.crop.indexOfHarvest.Value);
                int left = DaysLeft(hd.crop);
                growing[name] = growing.TryGetValue(name, out var g) ? (g.count + 1, Math.Min(g.minDays, left)) : (1, left);
            }

            int total = ready.Count + growing.Values.Sum(g => g.count) + dead.Count;
            if (total == 0 && emptyDirt.Count == 0 && fruitTreesReady.Count == 0)
            {
                sb.AppendLine("无");
                return;
            }
            Func<List<Point>, string> near = l => Util.Coords(l.OrderBy(p => Util.Manhattan(p, pt)), 30);
            if (ready.Count > 0)
                sb.AppendLine($"可收获 {ready.Count} 株：{near(ready)}");
            if (fruitTreesReady.Count > 0)
                sb.AppendLine($"果树可收获 {fruitTreesReady.Count} 棵（共 {readyFruits} 个果子，harvest_crops 会一起收）：{near(fruitTreesReady)}");
            if (needWater.Count > 0)
                sb.AppendLine($"需要浇水 {needWater.Count} 株：{near(needWater)}");
            foreach (var g in growing)
                sb.AppendLine($"生长中：{g.Key} x{g.Value.count}（最快约 {g.Value.minDays} 天后成熟）");
            if (dead.Count > 0)
                sb.AppendLine($"枯死作物 {dead.Count} 株（可用镰刀清除）：{near(dead)}");
            if (emptyDirt.Count > 0)
                sb.AppendLine($"空耕地 {emptyDirt.Count} 格（可播种）：{near(emptyDirt)}");
        }

        /// <summary>农场地图类型（Farm.*_layout；7 是 1.6 的草原农场或模组自定义农场；标准农场槽位若被 SVE 农场替换则如实标注）。</summary>
        public static string FarmTypeName()
        {
            if (Game1.whichFarm == Farm.default_layout && ModSupport.SveStandardFarmOverrideName() is string sveFarm)
                return sveFarm;
            return Game1.whichFarm switch
            {
                Farm.default_layout => "标准农场",
                Farm.riverlands_layout => "河边农场（水多地少）",
                Farm.forest_layout => "森林农场（有大树桩和采集品）",
                Farm.mountains_layout => "山顶农场（有矿石）",
                Farm.combat_layout => "荒野农场（晚上有怪）",
                Farm.fourCorners_layout => "四角农场",
                Farm.beach_layout => "海滩农场（沙地上洒水器不起作用）",
                _ => FormatModFarmType(Game1.GetFarmTypeID()),
            };
        }

        internal static string FormatModFarmType(string farmTypeId)
        {
            if (string.IsNullOrWhiteSpace(farmTypeId))
                return "自定义农场";
            if (farmTypeId.Equals("MeadowlandsFarm", StringComparison.OrdinalIgnoreCase))
                return "草原农场（开局有鸡舍和两只鸡）";
            if (farmTypeId.Contains("FrontierFarm", StringComparison.OrdinalIgnoreCase))
                return $"边境农场（{farmTypeId}，SVE 农场）";
            if (farmTypeId.Contains("GrandpasFarm", StringComparison.OrdinalIgnoreCase))
                return $"爷爷的农场（{farmTypeId}，SVE 农场）";
            if (farmTypeId.Contains("ImmersiveFarm2", StringComparison.OrdinalIgnoreCase))
                return $"沉浸式农场2重制版（{farmTypeId}，SVE 超大农场）";
            return farmTypeId;
        }

        public static string ClumpName(ResourceClump rc) => rc.parentSheetIndex.Value switch
        {
            600 => "大树桩（需要铜斧）",
            602 => "大原木（需要钢斧）",
            622 => "陨石（需要金镐）",
            672 => "大石头（需要钢镐）",
            752 or 754 or 756 or 758 => "矿石巨石（需要镐子）",
            44 or 46 => "巨型作物（用斧头）",
            _ => "大型障碍物"
        };

        /// <summary>农场上还剩多少杂草、石头、树枝（游戏每天还会在农场上新长杂草和小石头）。少于 15 处不提。</summary>
        private static string FarmClutterHint(GameLocation farm)
        {
            int weeds = 0, stones = 0, twigs = 0;
            foreach (var key in farm.Objects.Keys)
            {
                switch (ClassifyFeature(farm, key).ch)
                {
                    case 'w': weeds++; break;
                    case 'o': stones++; break;
                    case '/': twigs++; break;
                }
            }
            if (weeds + stones + twigs < 15)
                return null;
            return $"农场杂物：杂草 {weeds}、小石头 {stones}、树枝 {twigs}（游戏每天还会新长杂草）。挡路也占地方；"
                + "有空闲体力就用 clear_area all=true 清（每次从离你最近的开始清 60 处，可以多调用几次），清出来的木头、石头、纤维都有用";
        }

        /// <summary>单个格子的分类：地图字符、名称、建议做法。</summary>
        public static (char ch, string name, string hint) ClassifyFeature(GameLocation loc, Vector2 v)
        {
            if (loc.Objects.TryGetValue(v, out SObject o))
            {
                if (o.IsBreakableStone())
                    return ('o', o.DisplayName, "镐子");
                if (o.IsWeeds())
                    return ('w', o.DisplayName, "镰刀");
                if (o.IsTwig())
                    return ('/', o.DisplayName, "斧头");
                if (o.QualifiedItemId == "(O)590" || o.QualifiedItemId == "(O)SeedSpot")
                    return ('?', o.DisplayName, "锄头");
                if (o.IsSpawnedObject || o.isForage())
                    return ('*', o.DisplayName, "forage 一次采完，或 interact 捡这一个");
                if (o is CrabPot pot)
                {
                    if (pot.readyForHarvest.Value && pot.heldObject.Value != null)
                        return ('&', $"蟹笼（有收获：{pot.heldObject.Value.DisplayName}）", "check_crab_pots");
                    if (pot.NeedsBait(Game1.player) && pot.bait.Value == null)
                        return ('X', "蟹笼（没放鱼饵）", "check_crab_pots");
                    return ('X', "蟹笼（等待中）", "");
                }
                if (o.readyForHarvest.Value && o.heldObject.Value != null)
                    return ('&', $"{o.DisplayName}（产物：{o.heldObject.Value.DisplayName}）", "collect_machines 批量收，或 interact 收这台");
                if (o is Chest { giftbox.Value: true } gift)
                {
                    string items = string.Join("、", gift.Items.Where(i => i != null).Select(i => $"{i.DisplayName}x{i.Stack}"));
                    bool starter = gift.giftboxIsStarterGift.Value;
                    bool isOtherStarter = starter && loc is FarmHouse fh && !fh.IsOwnedByCurrentPlayer;
                    string ownerName = loc is FarmHouse fh2 ? (fh2.owner?.Name ?? "其他玩家") : null;
                    string myHome = Utility.getHomeOfFarmer(Game1.player)?.NameOrUniqueName ?? "FarmHouse";
                    var (gName, gHint) = FormatGiftboxFeature(starter, !isOtherStarter, ownerName, myHome, items);
                    return ('*', gName, gHint);
                }
                if (o is Chest)
                    return ('X', o.DisplayName, "箱子");
                if (o is StardewValley.Objects.ItemPedestal ped)
                {
                    string held = ped.heldObject.Value != null ? ped.heldObject.Value.DisplayName : "空";
                    return ('X', $"{o.DisplayName}（放着：{held}）", ped.locked.Value ? "已锁定" : "interact 传 item 放宝石，或用 gem_shrine");
                }
                if (o.QualifiedItemId == "(O)464")
                {
                    int pitch = GameActions.ParseFlutePitch(o);
                    return ('X', $"{o.DisplayName}（音高 {pitch}，第 {pitch / 100} 档）", "interact 调音（可传 times=N 连调 N 下）");
                }
                if (o.QualifiedItemId == "(O)463")
                {
                    int sound = GameActions.ParseDrumSound(o);
                    return ('X', $"{o.DisplayName}（音色 {sound}）", "interact 调音（可传 times=N 连调 N 下）");
                }
                if (o.heldObject.Value != null && o.MinutesUntilReady > 0)
                    return ('X', $"{o.DisplayName}（加工中：{o.heldObject.Value.DisplayName}，还需 {o.MinutesUntilReady} 分钟）", "");
                if (o.heldObject.Value == null && o.bigCraftable.Value && o.GetMachineData() != null)
                    return ('X', $"{o.DisplayName}（空着，可以放料：interact 传 item=原料名把原料放进去，收成品直接 interact）", "机器/设备");
                return ('X', o.DisplayName, o.bigCraftable.Value ? "机器/设备" : "");
            }

            if (loc.terrainFeatures.TryGetValue(v, out var tf))
            {
                switch (tf)
                {
                    case HoeDirt hd:
                        if (hd.crop == null)
                            return hd.isWatered() ? (':', "空耕地(湿)", "") : ('=', "空耕地(干)", "");
                        string cropName = Util.ObjectName(hd.crop.indexOfHarvest.Value);
                        if (hd.crop.dead.Value)
                            return ('d', "枯死的" + cropName, "镰刀");
                        if (hd.readyForHarvest())
                            return ('!', cropName + "(可收获)", "interact 或 harvest_crops");
                        if (NeedsWater(hd))
                            return ('v', cropName + "(需浇水)", "水壶");
                        return ('c', cropName, "");
                    case Tree tree:
                        if (tree.stump.Value)
                            return ('S', "树桩", "斧头");
                        if (tree.growthStage.Value >= 5)
                        {
                            bool tapped = tree.tapped.Value;
                            return ('T', WildTreeName(tree) + (tapped ? "（已挂采集器）" : ""),
                                tapped ? "斧头（砍掉会把采集器弄掉；采集器上的树液用 interact 收）" : "斧头（大树要砍很多下）；橡树、枫树、松树等能挂树液采集器");
                        }
                        return ('t', WildTreeName(tree) + "小树苗", "斧头/镰刀");
                    case FruitTree ft:
                        string fruitName = "";
                        try
                        {
                            // GetDisplayName 取不到数据时返回错误物品名，DisplayName 本身也可能带“树”字：改取第一个产出的果实的显示名再拼“树”
                            string fruitId = ft.GetData()?.Fruit?.FirstOrDefault()?.ItemId;
                            if (!string.IsNullOrEmpty(fruitId) && ItemRegistry.GetData(fruitId) is { } fd)
                                fruitName = fd.DisplayName;
                        }
                        catch { }
                        int fruitCount = ft.stump.Value ? 0 : ft.fruit.Count;
                        return ('F', FormatFruitTreeLabel(fruitName, fruitCount), fruitCount > 0 ? "harvest_crops 可收获" : "");
                    case Grass:
                        return ('"', "草", "镰刀");
                    case Flooring:
                        return ('_', "地板", "");
                }
            }
            return ('\0', null, null);
        }

        /// <summary>野树品种名。游戏数据（Data/WildTrees）里没有显示名，按 Tree.cs 里的类型编号对：1 橡树 2 枫树 3 松树 6/9 棕榈 7 蘑菇树 8 桃花心木 10/11/12 绿雨树 13 神秘树；冬天的 4/5 游戏本身会当成 1/2。</summary>
        internal static string WildTreeName(Tree tree)
        {
            return tree.treeType.Value switch
            {
                "1" or "4" => "橡树",
                "2" or "5" => "枫树",
                "3" => "松树",
                "6" or "9" => "棕榈树",
                "7" => "蘑菇树",
                "8" => "桃花心木树",
                "10" or "11" or "12" => "绿雨树",
                "13" => "神秘树",
                _ => "树"
            };
        }

        private void AppendNearby(StringBuilder sb, GameLocation loc, Point pt)
        {
            int r = config.ScanRadius;
            var groups = new Dictionary<string, List<Point>>();
            var hints = new Dictionary<string, string>();

            void Add(string name, string hint, Point p)
            {
                if (!groups.TryGetValue(name, out var l))
                    groups[name] = l = new List<Point>();
                l.Add(p);
                if (!string.IsNullOrEmpty(hint))
                    hints[name] = hint;
            }

            foreach (var pair in loc.Objects.Pairs)
            {
                var p = new Point((int)pair.Key.X, (int)pair.Key.Y);
                if (Util.Manhattan(p, pt) > r * 2 || Math.Abs(p.X - pt.X) > r || Math.Abs(p.Y - pt.Y) > r)
                    continue;
                var (_, name, hint) = ClassifyFeature(loc, pair.Key);
                if (name != null)
                    Add(name, hint, p);
            }
            foreach (var pair in loc.terrainFeatures.Pairs)
            {
                var p = new Point((int)pair.Key.X, (int)pair.Key.Y);
                if (Math.Abs(p.X - pt.X) > r || Math.Abs(p.Y - pt.Y) > r)
                    continue;
                if (pair.Value is HoeDirt || pair.Value is Flooring || pair.Value is Grass)
                    continue; // 作物单独列出；草和地板太多，只在地图上显示
                var (_, name, hint) = ClassifyFeature(loc, pair.Key);
                if (name != null)
                    Add(name, hint, p);
            }
            // 大型障碍物（大树桩、大原木、大石头、陨石等）整张图列出，不按 ScanRadius 截断：
            // 比如秘密森林 60x32，入口 (58,15) 半径 16 格内只有 (46,6) 一个大树桩，砍完站在旁边其余 5 个依然超出 16 格。
            foreach (var rc in loc.resourceClumps)
            {
                var p = new Point((int)rc.Tile.X, (int)rc.Tile.Y);
                Add(ClumpName(rc) + $"（{rc.width.Value}x{rc.height.Value}，坐标是左上角）", "", p);
            }
            if (loc is Forest nearForest && (nearForest.travelingMerchantDay || nearForest.ShouldTravelingMerchantVisitToday()) && Game1.timeOfDay < 2000)
            {
                var cart = nearForest.GetTravelingMerchantCartTile();
                Add("旅行货车（猪车）", "open_shop 打开商店，或 interact", new Point(cart.X + 4, cart.Y + 1));
            }
            foreach (var b in loc.buildings)
            {
                var p = new Point(b.tileX.Value, b.tileY.Value);
                string name = b is ShippingBin ? "出货箱（站在旁边用 ship_items 出货）"
                    : b is PetBowl bowl ? (bowl.watered.Value ? "宠物水碗（今天有水）" : "宠物水碗（没水：water_crops 会顺便加满，或 use_tool 水壶对着它）")
                    : $"建筑 {b.buildingType.Value}（{b.tilesWide.Value}x{b.tilesHigh.Value}，坐标是左上角）";
                Add(name, "", p);
            }
            foreach (var f in loc.furniture)
            {
                var p = new Point((int)f.TileLocation.X, (int)f.TileLocation.Y);
                if (Math.Abs(p.X - pt.X) > r || Math.Abs(p.Y - pt.Y) > r)
                    continue;
                Add("家具 " + f.DisplayName, f is TV ? "interact 看电视" : "", p);
            }
            int debris = loc.debris.Count(d => d.item != null || d.itemId.Value != null);
            if (debris > 0)
            {
                var stuck = loc.debris.Where(d => (d.item != null || d.itemId.Value != null) && !GameActions.CanAccept(d)).Select(GameActions.DebrisName).Distinct().ToList();
                sb.AppendLine($"地上有 {debris} 堆掉落物（走近会自动捡起）"
                    + (stuck.Count > 0 ? $"；背包满了，其中 {string.Join("、", stuck.Take(5))} 捡不起来，先腾位置" : ""));
            }

            // 可交互的地图格（商店柜台、告示板、邮箱等）
            for (int x = pt.X - r; x <= pt.X + r; x++)
            {
                for (int y = pt.Y - r; y <= pt.Y + r; y++)
                {
                    if (!loc.isTileOnMap(x, y))
                        continue;
                    if (NightMarketTile(loc, x, y) is { } stall)
                    {
                        Add($"夜市[{stall}]", "interact", new Point(x, y));
                        continue;
                    }
                    string action = loc.doesTileHaveProperty(x, y, "Action", "Buildings");
                    if (string.IsNullOrEmpty(action))
                        continue;
                    string kind = action.Split(' ')[0];
                    if (kind is "Warp" or "LockedDoorWarp" or "Door" or "WarpCommunityCenter")
                        continue;
                    Add($"可交互地图格[{kind}]", "interact", new Point(x, y));
                }
            }

            if (groups.Count == 0)
            {
                sb.AppendLine("无");
                return;
            }
            foreach (var g in groups.OrderBy(g => g.Value.Min(p => Util.Manhattan(p, pt))).Take(40))
            {
                string hint = hints.TryGetValue(g.Key, out var h) ? $" [{h}]" : "";
                sb.AppendLine($"- {g.Key}{hint}：{Util.Coords(g.Value.OrderBy(p => Util.Manhattan(p, pt)), 12)}");
            }
        }

        private void AppendMap(StringBuilder sb, GameLocation loc, Point pt)
        {
            int rx = config.MapRadiusX, ry = config.MapRadiusY;
            var overlay = new Dictionary<Point, char>();

            foreach (var b in loc.buildings)
            {
                char c = b is ShippingBin ? '$' : 'B';
                for (int x = 0; x < b.tilesWide.Value; x++)
                    for (int y = 0; y < b.tilesHigh.Value; y++)
                        overlay[new Point(b.tileX.Value + x, b.tileY.Value + y)] = c;
            }
            foreach (var rc in loc.resourceClumps)
                for (int x = 0; x < rc.width.Value; x++)
                    for (int y = 0; y < rc.height.Value; y++)
                        overlay[new Point((int)rc.Tile.X + x, (int)rc.Tile.Y + y)] = 'R';
            foreach (var ltf in loc.largeTerrainFeatures)
            {
                var bb = ltf.getBoundingBox();
                for (int x = bb.Left / 64; x <= (bb.Right - 1) / 64; x++)
                    for (int y = bb.Top / 64; y <= (bb.Bottom - 1) / 64; y++)
                        overlay[new Point(x, y)] = 'b';
            }
            foreach (var f in loc.furniture)
            {
                var bb = f.GetBoundingBox();
                if (f.isPassable())
                    continue;
                for (int x = bb.Left / 64; x <= (bb.Right - 1) / 64; x++)
                    for (int y = bb.Top / 64; y <= (bb.Bottom - 1) / 64; y++)
                        overlay[new Point(x, y)] = 'f';
            }
            foreach (var e in Exits.Get(loc))
                overlay[e.Tile] = 'D';
            foreach (var w in loc.warps)
                overlay[new Point(w.X, w.Y)] = 'D';
            foreach (var a in loc.animals.Values)
                overlay[a.TilePoint] = 'a';
            foreach (var npc in loc.characters)
            {
                if (npc.IsInvisible)
                    continue;
                overlay[npc.TilePoint] = npc is Monster ? 'M' : (npc is Pet || npc is Horse) ? 'p' : 'N';
            }
            if (loc is Forest mapForest && (mapForest.travelingMerchantDay || mapForest.ShouldTravelingMerchantVisitToday()) && Game1.timeOfDay < 2000)
            {
                var cart = mapForest.GetTravelingMerchantCartTile();
                for (int cx = cart.X; cx <= cart.X + 6; cx++)
                    for (int cy = cart.Y; cy <= cart.Y + 1; cy++)
                        overlay[new Point(cx, cy)] = 'B';
                overlay[new Point(cart.X + 4, cart.Y + 1)] = 'N';
            }
            overlay[pt] = '@';

            for (int y = pt.Y - ry; y <= pt.Y + ry; y++)
            {
                var line = new StringBuilder();
                line.Append($"{y,4} ");
                for (int x = pt.X - rx; x <= pt.X + rx; x++)
                    line.Append(TileChar(loc, x, y, overlay));
                sb.AppendLine(line.ToString().TrimEnd());
            }
        }

        private static char TileChar(GameLocation loc, int x, int y, Dictionary<Point, char> overlay)
        {
            var p = new Point(x, y);
            if (overlay.TryGetValue(p, out char oc))
            {
                if (oc == 'D' || oc == '@' || oc == 'N' || oc == 'M' || oc == 'a' || oc == 'p')
                    return oc;
            }
            if (!loc.isTileOnMap(x, y))
                return ' ';
            if (MineTile(loc, x, y) is string mt)
                return mt.StartsWith("下楼梯") ? 'L' : mt.StartsWith("竖井") ? 'H' : 'D';
            var (ch, _, _) = ClassifyFeature(loc, new Vector2(x, y));
            if (ch != '\0')
                return ch;
            if (overlay.TryGetValue(p, out oc))
                return oc;
            if (loc.isWaterTile(x, y))
                return '~';
            return Pathfinder.IsPassable(loc, x, y) ? '.' : '#';
        }

        private void AppendQuests(StringBuilder sb)
        {
            var quests = Game1.player.questLog;
            var orders = Game1.player.team.specialOrders.Where(order => !order.IsHidden()).ToList();
            if (quests.Count == 0 && orders.Count == 0)
                return;
            sb.AppendLine();
            sb.AppendLine("## 任务");
            var ranked = quests.Select(q => (q, reminder: GameActions.QuestReminder(q)))
                .OrderByDescending(e => e.reminder != null && e.q.IsTimedQuest() && e.q.GetDaysLeft() <= 1)
                .ThenByDescending(e => e.reminder != null);
            foreach (var (q, reminder) in ranked.Take(8))
            {
                string obj = "";
                try
                {
                    obj = q.GetObjectiveDescriptions()?.FirstOrDefault() ?? "";
                }
                catch
                {
                    // 有些任务没有目标描述
                }
                // 布告栏每天刷新，沙漠节钓鱼挑战每天可接；其余按 Data/Quests 识别剧情或信件任务。
                bool? repeatable = q.dailyQuest.Value || q.id.Value == "98765" ? true
                    : q.id.Value is string id && DataLoader.Quests(Game1.content).ContainsKey(id) ? false : null;
                string labels = GameActions.QuestLabels(!q.completed.Value && q.IsTimedQuest(), q.GetDaysLeft(), repeatable);
                string how = q.completed.Value ? null : GameActions.QuestHowTo(q);
                if (reminder != null)
                    sb.AppendLine($"- 【任务提醒：{reminder}】{q.GetName()}{labels}：{obj}。下一步：{how ?? "先处理任务目标中能完成的一步"}");
                else
                    sb.AppendLine($"- {q.GetName()}{labels}：{obj}{(q.completed.Value ? "（已完成）" : "")}{(how != null ? "。怎么做：" + how : "")}");
            }
            foreach (var order in orders)
            {
                string status = order.questState.Value switch
                {
                    SpecialOrderStatus.Complete => "（已完成）",
                    SpecialOrderStatus.Failed => "（已失败）",
                    _ => ""
                };
                bool urgent = order.questState.Value == SpecialOrderStatus.InProgress && order.IsTimedQuest() && order.GetDaysLeft() <= 1;
                string next = urgent ? "。快到期，先用 special_orders 查剩余目标和投递位置" : "";
                sb.AppendLine($"- 特别订单 {order.GetName()}{GameActions.SpecialOrderLabels(order)}{status}{next}");
            }
        }

        public string DescribeMenu()
        {
            var sb = new StringBuilder();
            if (Game1.eventUp && GameActions.FestivalMainRunning(Game1.CurrentEvent))
                sb.AppendLine("节日主活动进行中：用 festival start 接着参加（会自动过对白、捡彩蛋或钓鱼）。");
            else if (Game1.eventUp && Game1.CurrentEvent is { isFestival: true })
                sb.AppendLine("你在节日里：时间停止，移动和干活的工具都不能用。用 leave_festival 离开节日回去继续干活（对话框打开时先用 dialogue 说完）。");
            else if (Game1.eventUp && Game1.CurrentEvent != null)
                sb.AppendLine($"正在播放剧情/节日事件{(Game1.CurrentEvent.skippable ? "（可以用 skip_event 跳过）" : "")}。剧情中出现对话时用 dialogue 推进。");

            if (Game1.currentMinigame is StardewValley.Minigames.Darts darts)
                sb.AppendLine($"正在玩海盗湾投飞镖小游戏（剩余 {darts.points} 分，剩余 {darts.dartCount} 支飞镖，状态 {darts.currentGameState}）：用 darts_game 自动投完，或 close_menu 退出。");
            else if (Game1.currentMinigame != null)
                sb.AppendLine($"正在运行小游戏（{Game1.currentMinigame.minigameId() ?? Game1.currentMinigame.GetType().Name}）：用 close_menu 退出。");

            var menu = Game1.activeClickableMenu;
            if (menu == null)
            {
                if (sb.Length == 0)
                    sb.Append("无（可以自由行动）");
                return sb.ToString().TrimEnd();
            }

            switch (menu)
            {
                case DialogueBox db:
                    string speaker = db.characterDialogue?.speaker?.displayName;
                    sb.AppendLine($"对话框{(speaker != null ? $"（{speaker}）" : "")}：{db.getCurrentString()}");
                    if (db.isQuestion && db.responses != null)
                    {
                        sb.AppendLine("选项（用 dialogue 并传 choice 序号回答）：");
                        for (int i = 0; i < db.responses.Length; i++)
                            sb.AppendLine($"  {i}: {db.responses[i].responseText}");
                    }
                    else
                        sb.AppendLine("（用 dialogue 不带参数继续/关闭对话）");
                    break;

                case ReadyCheckDialog ready:
                    sb.AppendLine(GameActions.ReadyCheckHint(ready));
                    break;

                case NamingMenu:
                    sb.AppendLine(GameActions.FormatNamingMenuPrompt(GameActions.IsChildBirthNaming()));
                    break;

                case GeodeMenu:
                    sb.AppendLine("铁匠砸晶球的界面。不用点这里，直接用 crack_geodes 砸，开出什么会告诉你；不砸就 close_menu。");
                    break;

                case ShopMenu shop:
                    string unit = GameActions.ShopCurrencyUnit(shop.currency);
                    string curName = GameActions.ShopCurrencyName(shop.currency);
                    int balance = ShopMenu.getPlayerCurrencyAmount(Game1.player, shop.currency);
                    sb.AppendLine($"商店界面（{shop.ShopId}）。你的{curName}：{balance}{unit}。用 buy 购买、sell 出售、close_menu 离开。商品：");
                    int i2 = 0;
                    foreach (var s in shop.forSale)
                    {
                        if (!shop.itemPriceAndStock.TryGetValue(s, out var info))
                            continue;
                        string stock = info.Stock == int.MaxValue ? "" : $" 库存{info.Stock}";
                        string trade = info.TradeItem != null ? $" +{info.TradeItemCount ?? 1}个{Util.ObjectName(info.TradeItem)}" : "";
                        string bookTag = s is SObject bookObj
                            ? GameActions.FormatShopBookTag(bookObj.Category, bookObj.ItemId, Game1.player.stats.Get(bookObj.ItemId) != 0)
                            : "";
                        sb.AppendLine($"  {i2}: {s.DisplayName} {info.Price}{unit}{trade}{stock}{bookTag}");
                        if (++i2 >= 60)
                            break;
                    }
                    break;

                case LevelUpMenu lvl:
                    if (lvl.isProfessionChooser)
                    {
                        var left = reflection.GetField<List<string>>(lvl, "leftProfessionDescription", false)?.GetValue();
                        var right = reflection.GetField<List<string>>(lvl, "rightProfessionDescription", false)?.GetValue();
                        sb.AppendLine("升级了，需要选择职业（用 choose_profession，left 或 right；按你的玩法或玩家的要求选，攻略“职业”一节有各职业的作用）：");
                        sb.AppendLine("  left: " + (left != null ? string.Join(" ", left) : "?"));
                        sb.AppendLine("  right: " + (right != null ? string.Join(" ", right) : "?"));
                    }
                    else
                        sb.AppendLine("升级提示界面（会自动确认，也可以 close_menu）");
                    break;

                case SpecialOrdersBoard board:
                    sb.AppendLine($"{(board.boardType == "Qi" ? "齐先生的订单板" : "特别订单板")}的界面。别在这里点，用 close_menu 关掉，再用 special_orders{(board.boardType == "Qi" ? " board=qi" : "")} 查看订单内容、accept=left/right 接受。");
                    break;

                case QuestContainerMenu:
                    sb.AppendLine("特别订单投递箱的界面。别在这里点，用 close_menu 关掉，再用 special_order_dropbox 自动把要交的东西放进去。");
                    break;

                case PrizeTicketMenu:
                    sb.AppendLine("奖券机的界面。用 close_menu 关掉，再用 prize_machine 换奖品。");
                    break;

                case JunimoNoteMenu jn when jn.whichArea == CommunityCenter.AREA_Vault:
                    sb.AppendLine("社区中心金库（Vault）收集包界面（交钱的）。用 close_menu 关掉，再用 donate_bundles pay_vault=true 交钱并领奖励（可用 budget 限制最多花多少）。");
                    break;

                case JunimoNoteMenu:
                    sb.AppendLine("收集包/浣熊需求界面。用 close_menu 关掉：社区中心用 bundle_info / donate_bundles（金库交钱传 pay_vault=true），森林浣熊大树桩用 raccoon。");
                    break;

                case ShippingMenu:
                    sb.AppendLine("每日出货结算界面（会自动确认；如果没有，用 menu_click 点 OK 按钮）");
                    break;

                case ItemGrabMenu grab when grab.source != ItemGrabMenu.source_chest && grab.context is not StardewValley.Objects.Chest
                                            && grab.ItemsToGrabMenu?.actualInventory.Any(i => i != null) == true:
                    string kind = grab.source == ItemGrabMenu.source_fishingChest ? "钓鱼宝箱" : "拿取物品的界面";
                    sb.AppendLine($"{kind}，里面有：{string.Join("、", grab.ItemsToGrabMenu.actualInventory.Where(i => i != null).Select(Util.ItemLabel))}。"
                        + $"用 close_menu 全部拿进背包（背包空位 {Game1.player.freeSpotsInInventory()} 个，放不下的会掉在脚边）");
                    break;

                case LetterViewerMenu letter:
                    var msg = reflection.GetField<List<string>>(letter, "mailMessage", false)?.GetValue();
                    sb.AppendLine("信件：" + (msg != null ? string.Join(" ", msg) : "(无法读取)"));
                    var attached = letter.itemsToGrab.Where(c => c.item != null).Select(c => Util.ItemLabel(c.item)).ToList();
                    if (attached.Count > 0)
                        sb.AppendLine("附带物品：" + string.Join("、", attached));
                    if (letter.moneyIncluded > 0)
                        sb.AppendLine($"附带 {letter.moneyIncluded}g");
                    if (!string.IsNullOrEmpty(letter.learnedRecipe))
                        sb.AppendLine("学会了配方：" + letter.learnedRecipe);
                    sb.AppendLine("（读完用 close_menu 关闭，附带物品和任务会自动收下）");
                    break;

                default:
                    sb.AppendLine($"菜单：{menu.GetType().Name}。如果不需要，用 close_menu 关闭。可点击的元素（menu_click 传序号 index，或者传名字 name）：");
                    sb.AppendLine(ListComponents(menu));
                    break;
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>一个可点击元素给 AI 看的名字：name / label / 悬停提示。</summary>
        public static string ComponentLabel(ClickableComponent c) =>
            string.Join(" / ", new[] { c.name, c.label, (c as ClickableTextureComponent)?.hoverText }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());

        /// <summary>界面里可点击的元素，一行一个“序号: 名字”（最多 40 个）。</summary>
        public static string ListComponents(IClickableMenu menu)
        {
            var comps = MenuComponents(menu);
            var lines = new List<string>();
            for (int i = 0; i < comps.Count && i < 40; i++)
                lines.Add($"  {i}: {ComponentLabel(comps[i])}");
            return lines.Count == 0 ? "  （没有可点击的元素）" : string.Join("\n", lines);
        }

        public static List<ClickableComponent> MenuComponents(IClickableMenu menu)
        {
            try
            {
                if (menu.allClickableComponents == null)
                    menu.populateClickableComponentList();
            }
            catch
            {
                // 某些菜单不支持
            }
            return menu.allClickableComponents?.Where(c => c != null && c.visible).ToList() ?? new List<ClickableComponent>();
        }
    }
}
