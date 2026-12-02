using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;

partial class Program
{
    static void TestMineNodeScoring(Type actions, JsonArray schema)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var parse = actions.GetMethod("ParseMineGoal", flags);
        var classify = actions.GetMethod("ClassifyMineStone", flags);
        var score = actions.GetMethod("ScoreMineNodeTier", flags);
        object Goal(string text) => parse.Invoke(null, new object[] { text });
        object Tier(string id, bool generatedMine = true) => classify.Invoke(null, new object[] { id, generatedMine });
        int Score(string id, string goal) => (int)score.Invoke(null, new[] { Tier(id), Goal(goal) });

        var parameters = schema.Single(t => t["function"]["name"].GetValue<string>() == "explore_mine")["function"]["parameters"];
        Check(parameters["properties"]["goal"]["type"].GetValue<string>() == "string"
            && !((JsonArray)parameters["required"]).Any(x => x.GetValue<string>() == "goal"),
            "explore_mine 的 goal 是可选字符串");
        Check(Goal(null)?.ToString() == "Balanced" && Goal(" ")?.ToString() == "Balanced"
            && Goal("balanced")?.ToString() == "Balanced" && Goal(" DESCENT ")?.ToString() == "Descent"
            && Goal("ore")?.ToString() == "Ore" && Goal("CoAl")?.ToString() == "Coal"
            && Goal("gems")?.ToString() == "Gems" && Goal("unknown") == null,
            "采矿目标：默认均衡，忽略大小写和首尾空格，拒绝未知目标");

        foreach (var (expected, ids) in new[]
        {
            ("Copper", "751 849"), ("Iron", "290 850"), ("Gold", "764 VolcanoGoldNode"), ("Iridium", "765"),
            ("Coal", "BasicCoalNode0 BasicCoalNode1 VolcanoCoalNode0 VolcanoCoalNode1"),
            ("CoalStone", "668 670 845 846 847"), ("LowCoalStone", "40 42"), ("Gem", "2 4 6 8 10 12 14 44"),
            ("Geode", "75"), ("FrozenGeode", "76"), ("MagmaGeode", "77"), ("OmniGeode", "819"),
            ("Mystic", "46"), ("Radioactive", "95"), ("CalicoEgg", "CalicoEggStone_0 CalicoEggStone_1 CalicoEggStone_2"),
            ("CinderShard", "843 844"), ("Mussel", "25"), ("Bone", "816 817"), ("Clay", "818")
        })
            Check(ids.Split(' ').All(id => Tier(id).ToString() == expected), $"石头编号 {ids} 的档位是 {expected}");

        Check(new[] { "40", "42" }.All(id => Tier(id, false).ToString() == "Stone")
            && new[] { "343", "450" }.All(id => Tier(id).ToString() == "Stone" && Tier(id, false).ToString() == "CoalStone"),
            "概率掉煤石按地点走对应的掉落分支");
        Check(new[] { "balanced", "descent", "ore", "coal", "gems" }.All(goal => Score("unknown", goal) == 0),
            "没有专属高价值掉落的石头按 0 分算");
        Check(Score("765", "ore") > Score("764", "ore") && Score("764", "ore") > Score("290", "ore")
            && Score("290", "ore") > Score("751", "ore"), "金属目标：铱 > 金 > 铁 > 铜");
        Check(Score("BasicCoalNode0", "coal") > Score("670", "coal") && Score("670", "coal") > Score("765", "coal")
            && Score("670", "coal") > Score("40", "coal") && Score("40", "coal") > Score("unknown", "coal"),
            "找煤目标：煤矿和概率掉煤石优先；小幅提高煤率的石头少加分");
        Check(Score("44", "gems") > Score("765", "gems") && Score("819", "gems") > Score("77", "gems")
            && Score("77", "gems") > Score("76", "gems") && Score("76", "gems") > Score("75", "gems"),
            "宝石目标：优先宝石，晶球按种类分档");
        Check(Score("46", "descent") > 0 && Score("765", "descent") > 0
            && Score("751", "descent") == 0 && Score("BasicCoalNode0", "descent") == 0,
            "下楼目标：只有少数高价值节点得分");

        var isGrabbable = actions.GetMethod("IsGrabbable", flags);
        var dragonTooth = new StardewValley.Object { ItemId = "852", Name = "Dragon Tooth", IsSpawnedObject = true };
        var notSpawnedTooth = new StardewValley.Object { ItemId = "852", Name = "Dragon Tooth", IsSpawnedObject = false };
        Check((bool)isGrabbable.Invoke(null, new object[] { dragonTooth })
            && !(bool)isGrabbable.Invoke(null, new object[] { notSpawnedTooth }),
            "火山地上刷出的龙牙 (O)852 算可徒手捡起，非刷出物不算");

        var volcanoStep = actions.GetMethod("VolcanoStepWaypoint", flags);
        var longPath = Enumerable.Range(0, 20).Select(x => new Point(x, 0)).ToList();
        var shortPath = Enumerable.Range(0, 6).Select(x => new Point(x, 0)).ToList();
        Check((Point?)volcanoStep.Invoke(null, new object[] { longPath, Goal("ore"), 8 }) == new Point(8, 0)
            && (Point?)volcanoStep.Invoke(null, new object[] { longPath, Goal("descent"), 8 }) == null
            && (Point?)volcanoStep.Invoke(null, new object[] { shortPath, Goal("ore"), 8 }) == null,
            "火山非赶楼层目标去出口按段推进，赶楼层或近出口直接走到底");

        var mine = (JsonObject)parameters["properties"];
        Check(mine["mode"]["type"].GetValue<string>() == "string"
            && mine["target"]["type"].GetValue<string>() == "string"
            && mine["target_floor"]["type"].GetValue<string>() == "integer"
            && mine["target_count"]["type"].GetValue<string>() == "integer"
            && mine["urgent"]["type"].GetValue<string>() == "boolean"
            && schema.Any(t => t["function"]["name"].GetValue<string>() == "retreat_mine"),
            "矿洞工具注册四种模式、目标和专用撤退入口");

        var mode = actions.GetMethod("ParseMineMode", flags);
        object Mode(string text) => mode.Invoke(null, new object[] { text });
        Check(Mode(null)?.ToString() == "Harvest" && Mode(" PUSH ")?.ToString() == "Push"
            && Mode("claim")?.ToString() == "Claim" && Mode("hunt")?.ToString() == "Hunt" && Mode("unknown") == null,
            "采矿模式缺省采集，可选推进、领奖和猎怪，拒绝未知模式");

        var targeted = actions.GetMethod("IsTargetedMineHarvest", flags);
        bool Targeted(string modeName, string material) => (bool)targeted.Invoke(null, new[] { Mode(modeName), material });
        var matches = actions.GetMethod("MineStoneMatchesTarget", flags);
        bool Matches(string id, string material) => (bool)matches.Invoke(null, new[] { id, Tier(id), material });
        Check(Targeted("harvest", "copper") && !Targeted("harvest", "") && !Targeted("push", "copper")
            && Matches("751", "copper") && !Matches("343", "copper") && !Matches("290", "copper")
            && Matches("BasicCoalNode0", "coal") && !Matches("668", "coal") && !Matches("40", "coal"),
            "定向采集只认目标矿脉，普通石头和概率掉煤石不充当目标矿");
        var succeeded = actions.GetMethod("MineTargetHarvestSucceeded", flags);
        bool Succeeded(int? count, int gained, int nodes) => (bool)succeeded.Invoke(null, new object[] { count, gained, nodes });
        Check(!Succeeded(15, 1, 3) && Succeeded(15, 15, 3) && !Succeeded(null, 0, 0) && Succeeded(null, 0, 1),
            "给出目标数量时以实际背包净增验收，只敲了矿脉不会虚报达标");

        var reserve = actions.GetMethod("MineHealthReserve", flags);
        int Reserve(int threats, int expected, int recent, bool retreat) =>
            (int)reserve.Invoke(null, new object[] { 100, threats, expected, recent, retreat, 60 });
        Check(Reserve(0, 0, 40, true) == 0, "撤退路上没有威胁，即使刚掉血也不用回满再走");
        Check(Reserve(1, 12, 0, true) < Reserve(1, 12, 0, false)
            && Reserve(2, 12, 20, true) > Reserve(1, 12, 0, true),
            "撤退只留通过危险路段的余量，多怪和实际重击会提高余量");

        var tripType = actions.GetNestedType("MineTripSafety", BindingFlags.NonPublic);
        var trip = Activator.CreateInstance(tripType, nonPublic: true);
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var check = tripType.GetMethod("Check", instance);
        tripType.GetMethod("RegisterReturnBy", instance).Invoke(trip, new object[] { 2200 });
        object Stop(int hp, int time, bool inMine = true, bool bombInProgress = false) =>
            check.Invoke(trip, new object[] { hp, time, inMine, bombInProgress });
        var staminaPause = actions.GetMethod("MineStaminaPause", flags);
        string Pause(float stamina) => (string)staminaPause.Invoke(null, new object[] { stamina });
        Check(Pause(14) is string low && low.Contains("补充体力") && Stop(110, 1220) == null
            && Pause(52) == null && Stop(110, 1220) == null,
            "体力14只暂停本段，补到52后同一趟可以继续");
        Check(Pause(14.9f) != null && Pause(15) == null && Pause(36) == null,
            "定向采矿沿用15点暂停线，36点仍可采集");
        Check(Stop(0, 1800) is string exhausted && exhausted.Contains("生命耗尽") && Stop(50, 1810) == null,
            "生命耗尽只阻止当下动作，恢复后不沿用历史失败");
        Check(Stop(59, 2100) == null && Stop(45, 2110) == null
            && Stop(45, 2200) is string deadline && Equals(deadline, Stop(100, 2210)),
            "血量低于六成不会锁死矿洞行程，到了截止时间才取消本趟");
        Check(Pause(119) == null && Stop(89, 2220, inMine: false) is string late && late.Contains("返程截止"),
            "补足体力也不能解除已触发的返程要求");
        Check(Stop(89, 2200, bombInProgress: true) == null && Stop(89, 2210) != null,
            "已放炸弹时先完成逃逸，再按返程时刻收工");
    }
}
