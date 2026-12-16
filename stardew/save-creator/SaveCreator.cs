using System;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.Menus;

namespace StardewLive;

public sealed class SaveCreator : Mod
{
    private sealed record FarmRequest(string Id, string Farmer, string Farm, string Favorite);
    private FarmRequest pending;
    private bool returnedToTitle;
    private bool openedCustomization;
    private bool submitted;
    private DateTime deadline;
    private string RequestPath => Path.Combine(Helper.DirectoryPath, "request.json");

    public override void Entry(IModHelper helper)
    {
        helper.Events.GameLoop.UpdateTicked += CheckRequest;
    }

    private void CheckRequest(object sender, UpdateTickedEventArgs args)
    {
        if (!args.IsMultipleOf(10))
            return;
        try
        {
            if (pending == null)
            {
                if (!File.Exists(RequestPath))
                    return;
                pending = JsonSerializer.Deserialize<FarmRequest>(File.ReadAllText(RequestPath));
                deadline = DateTime.UtcNow.AddSeconds(45);
                if (pending == null || !Regex.IsMatch(pending.Id ?? "", "^[a-f0-9]{32}$") ||
                    !ValidName(pending.Farmer) || !ValidName(pending.Farm) || !ValidName(pending.Favorite))
                    throw new InvalidDataException("Invalid new save request.");
            }

            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Character creation did not reach a saved Spring 1.");
            if (submitted)
            {
                if (!Context.IsWorldReady || Context.IsMultiplayer || Game1.player.farmName.Value != pending.Farm ||
                    Game1.player.Name != pending.Farmer || Game1.dayOfMonth != 1 || Game1.year != 1 ||
                    Game1.currentSeason != "spring" || Game1.timeOfDay != 600)
                    return;
                string slot = Constants.SaveFolderName;
                if (slot != null && File.Exists(Path.Combine(Constants.SavesPath, slot, slot)))
                    Finish(new { ok = true, slot, farm = pending.Farm, farmer = pending.Farmer });
                return;
            }

            if (Context.IsWorldReady && !returnedToTitle)
            {
                if (Context.IsMultiplayer || Game1.timeOfDay != 600 || Game1.activeClickableMenu != null || Game1.eventUp)
                    throw new InvalidOperationException("New save requires an idle single-player dawn.");
                returnedToTitle = true;
                Game1.ExitToTitle();
                return;
            }
            if (Game1.activeClickableMenu is not TitleMenu title)
                return;
            if (!openedCustomization)
            {
                if (TitleMenu.subMenu != null || !Helper.Reflection.GetMethod(title, "ShouldAllowInteraction").Invoke<bool>())
                    return;
                title.performButtonAction("New");
                openedCustomization = true;
                return;
            }
            if (TitleMenu.subMenu is not CharacterCustomization creation)
                return;

            Helper.Reflection.GetField<TextBox>(creation, "nameBox").GetValue().Text = pending.Farmer;
            Helper.Reflection.GetField<TextBox>(creation, "farmnameBox").GetValue().Text = pending.Farm;
            Helper.Reflection.GetField<TextBox>(creation, "favThingBox").GetValue().Text = pending.Favorite;
            Helper.Reflection.GetField<bool>(creation, "skipIntro").SetValue(true);
            Game1.player.Name = pending.Farmer;
            Game1.player.farmName.Value = pending.Farm;
            Game1.player.favoriteThing.Value = pending.Favorite;
            Game1.whichFarm = 0;
            Game1.options.pauseWhenOutOfFocus = false;
            Helper.Reflection.GetMethod(creation, "optionButtonClick").Invoke("OK");
            submitted = true;
        }
        catch (Exception error)
        {
            Monitor.Log(error.Message, LogLevel.Warn);
            Finish(new { ok = false, error = error.Message });
        }
    }

    private static bool ValidName(string value) => value != null && Regex.IsMatch(value, "^[A-Za-z][A-Za-z0-9 ]{1,15}$");

    private void Finish(object result)
    {
        string reply = Path.Combine(Helper.DirectoryPath, "result.json");
        string temp = reply + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new { id = pending?.Id, result }));
        File.Move(temp, reply, true);
        File.Delete(RequestPath);
        pending = null;
        returnedToTitle = openedCustomization = submitted = false;
    }
}
