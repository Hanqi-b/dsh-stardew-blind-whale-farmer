using System.Collections.Generic;

namespace BlindWhaleFarmer
{
    internal static class DayWorkPolicy
    {
        private static readonly HashSet<string> FarmWork = new()
        {
            "clear_area", "fell_trees", "prepare_field", "till_area", "water_crops", "plant_seeds",
            "harvest_crops", "use_tool", "use_bomb", "forage", "place_item", "collect_machines",
            "pet_animals", "feed_animals", "craft", "cook",
        };
        // Mixed batches and manual tool swings check the cost of the next tile themselves.
        private static readonly HashSet<string> ReserveWork = new()
        {
            "prepare_field", "till_area", "water_crops",
        };

        internal static string StopReason(string tool, int time, bool onFarm, float stamina)
        {
            if (onFarm && time >= 2400 && FarmWork.Contains(tool))
                return "农场已到 24:00，停止农活，请回屋睡觉";
            if (stamina <= 10 && ReserveWork.Contains(tool))
                return $"当前剩余体力 {(int)stamina}，已接近 10 点余量。暂停耗体力的动作，先看是否还有必须完成的工作";
            return null;
        }
    }
}
