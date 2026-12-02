using System;
using System.Collections.Generic;
using System.Linq;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using SObject = StardewValley.Object;

namespace BlindWhaleFarmer
{
    internal sealed partial class GameActions
    {
        // 只记录本趟单人行程的返程时刻和近期掉血。失败结果由当前动作报告。
        internal sealed class MineTripSafety
        {
            internal ulong SaveId;
            internal uint Day;
            internal int? ReturnBy;
            private int lastHealth = -1;
            private int recentHit;
            private int lastHitTick;

            internal void RegisterReturnBy(int? returnBy)
            {
                if (returnBy.HasValue && (!ReturnBy.HasValue || returnBy.Value < ReturnBy.Value))
                    ReturnBy = returnBy;
            }

            internal string Check(int health, int time, bool inMine, bool bombInProgress) =>
                inMine && health <= 0 ? "当前生命耗尽，无法行动"
                    : MineDeadlineStop(time, ReturnBy, bombInProgress);

            internal int ObserveDamage(int health, int tick)
            {
                if (tick - lastHitTick > 180)
                    recentHit = 0;
                if (lastHealth >= 0 && health < lastHealth)
                {
                    recentHit = Math.Max(recentHit, lastHealth - health);
                    lastHitTick = tick;
                }
                lastHealth = health;
                return recentHit;
            }

            internal bool MustReset(ulong saveId, uint day, bool safelyHome) =>
                SaveId != saveId || Day != day || safelyHome;
        }

        private MineTripSafety mineTrip;

        // ModEntry 每帧调用；即使离矿/回家由手动操作完成，也能清除上一行程的状态。
        internal void UpdateMineTripGuard(bool worldReady)
        {
            if (!worldReady || Context.IsMultiplayer)
            {
                mineTrip = null;
                return;
            }
            bool safelyHome = Loc is Farm or FarmHouse;
            if (mineTrip?.MustReset(Game1.uniqueIDForThisGame, Game1.stats.DaysPlayed, safelyHome) == true)
                mineTrip = null;
            if (mineTrip == null && Loc is MineShaft)
                mineTrip = new MineTripSafety { SaveId = Game1.uniqueIDForThisGame, Day = Game1.stats.DaysPlayed };
            mineTrip?.ObserveDamage(Player.health, Game1.ticks);
        }

        private string MineActivityStop(int? returnBy = null, bool exploring = false)
        {
            UpdateMineTripGuard(true);
            if (Context.IsMultiplayer || (!exploring && Loc is not MineShaft))
                return null;
            mineTrip?.RegisterReturnBy(returnBy);
            return mineTrip?.Check(Player.health, Game1.timeOfDay, Loc is MineShaft, mineBombInProgress)
                ?? (exploring ? MineDeadlineStop(Game1.timeOfDay, returnBy, mineBombInProgress) : null);
        }

        private static string MineDeadlineStop(int time, int? returnBy, bool bombInProgress = false) =>
            !bombInProgress && returnBy is int deadline && time >= deadline
                ? MineRetreatMessage($"已到返程截止时间 {Util.TimeString(deadline)}") : null;

        private static string MineRetreatMessage(string reason) => reason
            + "。请调用 retreat_mine 沿出口梯回农场";

        private static string MinePausedMessage(string reason) => reason.TrimStart('!')
            + "。已暂停当前动作。补给、换位或换装备后按现场情况重试，无法安全继续就撤离";

        /// <summary>保留足以应付附近威胁的生命值。撤退时只保留过危险区所需的余量。</summary>
        internal static int MineHealthReserve(int maxHealth, int threats, int expectedHit, int recentHit,
            bool retreating, int cautionPercent = 60)
        {
            if (retreating ? threats == 0 : threats == 0 && recentHit == 0)
                return 0;
            int hit = Math.Max(1, Math.Max(expectedHit, recentHit));
            int hits = threats > 1 || !retreating ? 2 : 1;
            int margin = retreating ? Math.Max(3, maxHealth / 25)
                : Math.Max(4, maxHealth * Math.Clamp(cautionPercent, 10, 90) / 500);
            return Math.Min(maxHealth, hit * hits + margin + 1);
        }

        private int MineHealthTarget(bool retreating, int cautionPercent)
        {
            if (Loc is not MineShaft)
                return 0;
            var tile = Player.TilePoint;
            var threats = LiveMonsters(Loc).Where(m => m.DamageToFarmer > 0 && !HiddenNow(m) && !ShellClosed(m)
                && Math.Max(Math.Abs(m.TilePoint.X - tile.X), Math.Abs(m.TilePoint.Y - tile.Y)) <= 3
                && (!retreating || HasDamageLineOfSight(m))).ToList();
            int defense = Player.boots.Value?.defenseBonus.Value ?? 0;
            int expectedHit = threats.Select(m => Math.Max(1, m.DamageToFarmer - defense)).DefaultIfEmpty(0).Max();
            int recentHit = mineTrip?.ObserveDamage(Player.health, Game1.ticks) ?? 0;
            return MineHealthReserve(Player.maxHealth, threats.Count, expectedHit, recentHit, retreating, cautionPercent);
        }

        private bool MineWorkNeedsFood(int cautionPercent = 60) =>
            Player.health < MineHealthTarget(false, cautionPercent);

        private IEnumerable<object> MineRecoverHealth(bool retreating, Outcome outcome, int cautionPercent = 60)
        {
            int target = MineHealthTarget(retreating, cautionPercent);
            int before = Player.health;
            outcome.Succeed();
            if (before >= target)
                yield break;

            var reserved = ReservedChecker();
            var food = Player.Items.Select((item, slot) => (food: item as SObject, slot))
                .Where(entry => entry.food != null && entry.food.Edibility > 0 && reserved(entry.food) == null)
                .Select(entry => (entry.slot, entry.food.DisplayName, recovery: entry.food.healthRecoveredOnConsumption(),
                    price: entry.food.sellToStorePrice()))
                .Where(entry => entry.recovery > 0)
                .OrderBy(entry => entry.recovery >= target - before ? 0 : 1)
                .ThenBy(entry => entry.recovery >= target - before ? entry.price : -entry.recovery)
                .ThenBy(entry => entry.recovery)
                .FirstOrDefault();
            if (food.recovery == 0)
            {
                outcome.Fail($"生命 {before}/{Player.maxHealth}，按当前威胁需约 {target} 点；背包没有可用的回血食物");
                yield break;
            }

            ActionResult result = null;
            foreach (var step in Eat(food.slot.ToString()))
                if (step is ActionResult finished)
                    result = finished;
                else
                    yield return step;
            int after = Player.health;
            if (result?.Ok != true || after <= before)
                outcome.Fail($"{food.DisplayName} 未确认回血，当前生命 {after}/{Player.maxHealth}");
            else if (after < MineHealthTarget(retreating, cautionPercent))
                outcome.Fail($"吃了 {food.DisplayName}，生命 {before}→{after}，当前威胁仍超出安全余量");
            else
                outcome.Succeed($"吃了 {food.DisplayName}，生命 {before}→{after}");
        }

        private static void HaltMineActivity()
        {
            Player.Halt();
            if (Player.UsingTool || Player.FarmerSprite.isUsingWeapon())
            {
                Player.completelyStopAnimatingOrDoingAction();
                Player.FarmerSprite.StopAnimation();
                Player.UsingTool = false;
                Player.canReleaseTool = false;
                Player.toolPower.Value = 0;
                Player.toolHold.Value = 0;
                if (!Game1.eventUp && !Game1.isWarping && !Game1.fadeToBlack && !Game1.globalFade
                    && Game1.locationRequest == null && Game1.activeClickableMenu == null && !Player.isEating)
                    Player.CanMove = true;
            }
        }
    }
}
