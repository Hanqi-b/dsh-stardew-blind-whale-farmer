using System;
using System.Collections.Generic;
using System.Linq;
using StardewValley;

namespace BlindWhaleFarmer
{
    internal sealed partial class GameActions
    {
        public IEnumerable<object> CraftPlan(string recipeSpec, int count)
        {
            var known = Player.craftingRecipes.Keys.Select(key => (key, recipe: new CraftingRecipe(key))).ToList();
            if (string.IsNullOrWhiteSpace(recipeSpec))
            {
                var important = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    { "Chest", "Scarecrow", "Furnace", "Tapper", "Basic Fertilizer" };
                var useful = known.OrderByDescending(candidate => important.Contains(candidate.key))
                    .ThenBy(candidate => candidate.recipe.DisplayName).Take(30)
                    .Select(candidate => $"{candidate.recipe.DisplayName}({candidate.key})" +
                        (candidate.recipe.doesFarmerHaveIngredientsInInventory() ? "【包内材料够】" : ""));
                yield return ActionResult.Success($"已解锁配方 {known.Count} 项：" + string.Join("、", useful)
                    + "。传 recipe 可按计划数量核对背包、箱子和保留材料。");
                yield break;
            }
            recipeSpec = recipeSpec.Trim();
            var entry = known.FirstOrDefault(found => found.key.Equals(recipeSpec, StringComparison.OrdinalIgnoreCase)
                      || found.recipe.DisplayName.Equals(recipeSpec, StringComparison.OrdinalIgnoreCase));
            if (entry.recipe == null)
            {
                yield return ActionResult.Fail($"没有已解锁的精确配方“{recipeSpec}”。先用 craft_plan 查询配方原名。");
                yield break;
            }
            count = Math.Clamp(count, 1, 50);
            var reserved = ReservedChecker();
            var chests = AllChests();
            var lines = new List<string>();
            foreach (var (ingredient, perCraft) in entry.recipe.recipeList)
            {
                bool Match(Item item) => item != null && CraftingRecipe.ItemMatchesForCrafting(item, ingredient);
                var bag = Player.Items.Where(Match).ToList();
                var locations = chests.Select(chest => (chest, items: chest.chest.GetItemsForPlayer().Where(Match).ToList()))
                    .Where(found => found.items.Count > 0).ToList();
                int need = perCraft * count;
                int carried = bag.Sum(item => item.Stack);
                int stored = locations.Sum(found => found.items.Sum(item => item.Stack));
                string boxes = string.Join("、", locations.Take(6).Select(found =>
                    $"{found.chest.loc.NameOrUniqueName}({found.chest.tile.X},{found.chest.tile.Y})×{found.items.Sum(item => item.Stack)}"));
                string limits = string.Join("、", bag.Concat(locations.SelectMany(found => found.items)).Select(reserved)
                    .Where(reason => reason != null).Distinct());
                lines.Add($"{IngredientLabel(ingredient, need)}：背包 {carried}，箱内 {stored}，合计缺 {Math.Max(0, need - carried - stored)}"
                    + (boxes.Length > 0 ? $"（{boxes}）" : "") + (limits.Length > 0 ? $"；留用提醒 {limits}" : ""));
            }
            yield return ActionResult.Success($"制作 {entry.recipe.DisplayName} {count} 次可得 {count * entry.recipe.numberProducedPerCraft} 个。\n"
                + string.Join("\n", lines) + "\n需要时用 take_items 取材料，再调用 craft。");
        }
    }
}
