using System;
using System.Text.Json.Nodes;
using HarmonyLib;
using StardewModdingAPI;
using StardewValley;
using InventoryEntry = System.ValueTuple<string, string, int, int>;

namespace BlindWhaleFarmer
{
    internal sealed class ActionAccounting
    {
        private static MainThread runner;
        private static bool moneyHookReady;
        private readonly string id = Guid.NewGuid().ToString("N");
        private readonly string tool;
        private readonly int cashBefore;
        private readonly int staminaBefore;
        private readonly int healthBefore;
        private readonly JsonObject start;
        private readonly JsonArray debits = new();
        private int debited;

        internal ActionAccounting(string tool)
        {
            this.tool = tool;
            cashBefore = Game1.player.Money;
            staminaBefore = (int)Game1.player.Stamina;
            healthBefore = Game1.player.health;
            start = AtCurrentLocation();
        }

        internal static void Install(MainThread main, IMonitor monitor)
        {
            runner = main;
            try
            {
                var setter = AccessTools.PropertySetter(typeof(Farmer), nameof(Farmer.Money));
                new Harmony("Darian.BlindWhaleFarmer.ActionAccounting").Patch(
                    setter, prefix: new HarmonyMethod(typeof(ActionAccounting), nameof(BeforeMoneyChange)),
                    postfix: new HarmonyMethod(typeof(ActionAccounting), nameof(AfterMoneyChange)));
                moneyHookReady = true;
            }
            catch (Exception ex)
            {
                monitor.Log("消费逐笔记录未加载，将只记录可确认的余额净减少：" + ex.Message, LogLevel.Warn);
            }
        }

        private static void BeforeMoneyChange(Farmer __instance, out int? __state)
        {
            __state = runner?.IsRecordingExpenses == true && Game1.player == __instance ? __instance.Money : null;
        }

        private static void AfterMoneyChange(Farmer __instance, int? __state)
        {
            if (__state is int before && __instance.Money < before)
                runner.RecordGoldDebit(before, __instance.Money);
        }

        private static JsonObject AtCurrentLocation() => new()
        {
            ["day"] = $"第{Game1.year}年{Util.Season}{Game1.dayOfMonth}日",
            ["time"] = $"{Game1.timeOfDay / 100:00}:{Game1.timeOfDay % 100:00}",
            ["location"] = Game1.currentLocation?.NameOrUniqueName,
        };

        internal void RecordDebit(int before, int after)
        {
            var entry = AtCurrentLocation();
            entry["amount"] = before - after;
            entry["before"] = before;
            entry["after"] = after;
            debits.Add(entry);
            debited += before - after;
        }

        internal bool TrackConsumption => tool is "buy" or "eat" or "craft" or "cook" or "explore_mine" or "fight" or "retreat_mine"
            or "use_bomb" or "upgrade_tool" or "upgrade_house" or "build" or "plant_seeds" or "give_gift";

        internal JsonObject Finish(InventoryEntry[] changes, string text)
        {
            int cashAfter = Game1.player.Money;
            int uncaptured = cashBefore - cashAfter - debited;
            if (uncaptured > 0)
            {
                var entry = AtCurrentLocation();
                entry["amount"] = uncaptured;
                entry["estimated_from_net_balance"] = true;
                debits.Add(entry);
            }
            var consumed = new JsonArray();
            foreach (var (item, name, quality, quantity) in changes ?? Array.Empty<InventoryEntry>())
            {
                if (quantity >= 0)
                    continue;
                consumed.Add(new JsonObject
                {
                    ["id"] = item, ["name"] = name, ["quality"] = quality, ["quantity"] = -quantity,
                });
            }
            start["action_id"] = id;
            start["tool"] = tool;
            start["cash_before"] = cashBefore;
            start["cash_after"] = cashAfter;
            start["stamina_before"] = staminaBefore;
            start["stamina_after"] = (int)Game1.player.Stamina;
            start["health_before"] = healthBefore;
            start["health_after"] = Game1.player.health;
            start["complete"] = moneyHookReady && uncaptured <= 0;
            start["gold_debits"] = debits;
            start["consumed"] = consumed;
            if (debits.Count != 0 || consumed.Count != 0)
                start["text"] = text;
            return start;
        }
    }
}
