# Blind Whale Farmer

[简体中文](README.md) · [English](README.en.md)

## What this branch is designed for

This branch builds on upstream v1.1.33 and focuses on better strategy for autonomous single-player Stardew Valley. The AI uses text observations and action results to plan farm work, fishing, and mining. It weighs time, energy, inventory space, and gold, and can prepare resources for future days. The mod performs the actions in the game and reports what happened so the AI can decide what to do next.

| Area | Changes in this branch |
|---|---|
| Mining | `explore_mine` has four modes: `harvest`, `push`, `claim`, and `hunt`. In the regular Mines, each call covers up to two floors. With a material target, the tool only mines matching nodes that are safe to reach on the current floor and measures success by the net gain in the backpack. Combat and `retreat_mine` use nearby threats, damage taken, and the route out to decide when to use supplies. |
| Clearing and asset protection | `clear_area` handles rocks, weeds, branches, ordinary trees, and stumps in one batch. It skips live crops, fruit trees, and trees with tappers. Use `protect_asset` to mark tiles or trees intended for future use. These records persist with the save. |
| Time and energy | Farm work aims to leave about 10 energy. Away from the farm, return reminders account for travel time and start at 22:00 if the route is unknown. Farm work stops at midnight. |
| Fishing and crafting | `prepare_fishing` checks existing equipment and bait before buying supplies. `fish` casts up to four times per call, reports free inventory slots, and stops when the backpack is full. `craft_plan` checks unlocked recipes and materials in the backpack and chests, and flags reserved ingredients. |
| Festivals and spending | On Spring 13, `open_shop` opens Pierre's Egg Festival booth before the egg hunt, and `buy` can purchase Strawberry Seeds. Single-player MCP actions can return structured records with gold debits, tracked item consumption, and gold, energy, and health before and after the action. |

[Build and install the mod from this branch](#build-from-source) to use these changes.

## How it works

Blind Whale Farmer is a SMAPI mod and a DeepSeek Harness (DSH) plugin. The mod turns the game state into text, including the player's status, inventory, tile map, objects, crops, exits, dialogue, and shop menus. An AI uses that information to call tools such as `travel_to`, `water_crops`, and `buy`. The mod handles pathfinding and runs the game actions on the main thread. Screenshots and a vision model are unnecessary.

## Installation

1. Install [SMAPI](https://smapi.io/) and follow its instructions for launching the game. This mod was developed with Stardew Valley 1.6.15 and SMAPI 4.5.2.
2. [Build this branch](#build-from-source) and install the resulting mod in the game's `Mods` folder. The upstream DSH marketplace package and GitHub release downloads are also installation options for the upstream version.
3. Start the game through SMAPI and load a single-player save. Use a new save or back up your existing one. Sleeping saves the game.

For the built-in AI, put your DeepSeek key in `Mods/BlindWhaleFarmer/config.json` after the first launch, or set `DEEPSEEK_API_KEY`. Press **F8** to start or stop the AI. The HUD shows its status and current action. To let the game run while its window is unfocused, disable the game's “Pause When Game Window Is Inactive” option.

| SMAPI console command | Purpose |
|---|---|
| `dsai_start` / `dsai_stop` | Start or stop the built-in AI. |
| `dsai_state` | Print the current text observations without calling the model. |
| `dsai_do <tool> <JSON>` | Call a tool directly, for example `dsai_do water_crops {}`. |
| `dsai_notes [text]` | Read or update the AI's long-term notes. |
| `dsai_tokens` | Show token use and the input cache hit rate for the current run. |

Action transcripts go to `Mods/BlindWhaleFarmer/logs/`, and notes are stored per save under `Mods/BlindWhaleFarmer/data/`.

## Play with an MCP client

With SMAPI and the mod running, set up a Streamable HTTP connection in your client. The default endpoint is bound to loopback. The client supplies the model and uses its own quota.

```json
{
  "mcpServers": {
    "stardew": {
      "url": "http://127.0.0.1:18080/mcp"
    }
  }
}
```

You can use WorkBuddy, Claude Code, Cursor, or another compatible MCP client. In WorkBuddy, open **Settings → Connectors → Custom Connectors → Configure MCP**, add the server, and enable it in the MCP list. Then ask the client to use `get_state` to inspect the save, water any dry crops, and plan the rest of the day.

- Use `get_guide` for the strategy guide. Use `load_save` at the title screen to open a save.
- In single-player, `McpFreezeTime` keeps the clock from advancing while the model is thinking. The idle timeout defaults to 120 seconds.
- The built-in AI and MCP clients take turns controlling the player. Stop the built-in AI with **F8** or `toggle_ai` before sending game actions through MCP.
- Press **F7** to take over and interrupt the current action. Press it again to return control.
- For slow actions, use shorter batches if the client has a strict tool timeout. The server can send SSE heartbeats while a long action is running.
- Set `McpPort` if 18080 is occupied, or set `EnableMcp` to `false` to disable the server.

The [DSH plugin guide](docs/dsh-plugin.md) covers the optional session preset, a small tool entry point for existing sessions, launching the game and loading a save, and passing play limits or instructions to the mod. Each DSH profile needs its own plugin setup. Restart DSH after changing the mod so it refreshes the tool definitions.

## Observations and tools

The AI can see the clock, weather, gold, energy, health, inventory, crops, villagers, and nearby objects. It receives a tile map with exits and coordinates, plus the active dialogue or shop menu. It can check which crops are dry or ready, where mine ladders and exits are, and which items can be donated. These tools are useful for a daily plan.

| Area | Examples |
|---|---|
| Movement | `move_to`, `travel_to`, `interact` |
| Farming | `till_area`, `plant_seeds`, `water_crops`, `harvest_crops`, `clear_area`, `fell_trees`, `protect_asset` |
| Fishing | `prepare_fishing`, `fish`, `check_crab_pots` |
| Mining | `explore_mine`, `fight`, `retreat_mine`, `use_bomb` |
| Inventory and money | `list_chests`, `store_items`, `take_items`, `tidy_backpack`, `open_shop`, `buy`, `sell`, `ship_items`, `craft_plan`, `craft` |
| Progress and routines | `care_animals`, `bundle_info`, `donate_bundles`, `donate_museum`, `festival`, `wait`, `sleep`, `update_notes` |

For targeted copper on the current mine floor, use `explore_mine` with `mode=harvest` and `target=copper`. Use `mode=push` with a `target_floor` when the goal is to unlock the next elevator stop. At the Egg Festival, enter, open Pierre's stall, and buy Strawberry Seeds before starting the egg hunt.

## Configuration and strategy guides

Edit `Mods/BlindWhaleFarmer/config.json` after the first launch. These are the settings most relevant to single-player runs.

| Setting | Default | Purpose |
|---|---|---|
| `ApiKey`, `BaseUrl`, `Model` | Empty, `https://api.deepseek.com`, `deepseek-v4-flash` | Credentials and endpoint for the built-in AI. The model must support tool calling. |
| `FreezeTimeWhileThinking` | `true` | Freeze the single-player clock while the built-in AI waits for a reply. |
| `McpFreezeTime` | `true` | Freeze the single-player clock while the MCP client is thinking. |
| `McpIdleSeconds` | `120` | Idle timeout in seconds for an MCP session. |
| `SessionDays`, `SessionMinutes` | `3`, `60` | Play limits in game days and real minutes. The first limit reached applies. Set a limit to `0` to disable it. |
| `ExtraInstructions` | Empty | Add goals such as saving for Strawberries or advancing the Mines after watering. |
| `ReservedItems` | Empty | Comma-separated items to keep for later. The AI can also set per-save reservations with `reserve_items`. |
| `GuideFile` | `guide/攻略.md` | Strategy guide sent to the AI. |
| `EnableMcp`, `McpPort` | `true`, `18080` | Enable the local MCP server and set its port. |

The [main strategy guide](BlindWhaleFarmer/guide/攻略.md) covers game mechanics and the first year. The AI can call `get_guide` for focused topics such as [mining](BlindWhaleFarmer/guide/采矿.md), [fishing](BlindWhaleFarmer/guide/钓鱼.md), and [festivals](BlindWhaleFarmer/guide/节日.md). For a custom strategy or a translated guide, copy the guide under a new filename and point `GuideFile` to it.

The built-in AI's token use varies with the model, game state, and prompt caching. Check it with `dsai_tokens`. MCP usage is managed by the connected client.

## Co-op and limitations

The strategy changes in this branch are designed for single-player. For the upstream co-op workflow, run `coop.ps1` to open a second instance with a separate mod folder and MCP port 18081. Host from your own window, then join on `127.0.0.1` from the AI window and select an unused farmhand cabin. Set the DSH plugin to port 18081 when playing co-op. The game clock continues while the AI thinks in co-op, and some remote locations may have stale data for a farmhand.

Fishing is automated frame by frame, and legendary fish remain difficult at low fishing levels. Combat primarily uses melee, and the lower Mines and Skull Cavern remain risky. Pathfinding can fail at special entrances or blocked routes. Festival rules and host-only restrictions still apply.

## Build from source

Use a .NET 6 or newer SDK and a Stardew Valley installation with SMAPI. From the branch checkout on Windows, run:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
powershell -ExecutionPolicy Bypass -File install.ps1
powershell -ExecutionPolicy Bypass -File test.ps1
```

The scripts look for Steam and GOG installations. For a custom path, copy [`local.ps1.example`](local.ps1.example) to `local.ps1` and edit it.

On Linux, use the directory containing `Stardew Valley.dll` and `StardewModdingAPI.dll`:

```sh
export STARDEW_PATH="/path/to/Stardew Valley"
dotnet build BlindWhaleFarmer/BlindWhaleFarmer.csproj -c Release
```

Copy `BlindWhaleFarmer.dll`, `manifest.json`, and `guide/` from `BlindWhaleFarmer/bin/Release/net6.0/` into `Mods/BlindWhaleFarmer/` with the game closed. If SMAPI is installed separately, set `SMAPI_PATH` to its directory.

## Repository layout

| Path | Contents |
|---|---|
| [`BlindWhaleFarmer/`](BlindWhaleFarmer/) | C# SMAPI mod, game actions, local MCP server, and strategy guides |
| [`lib/`](lib/) | DeepSeek Harness plugin |
| [`tests/HarnessTest/`](tests/HarnessTest/) | Offline tests for the mod |
| [`tests/DshPlugin/`](tests/DshPlugin/) | Tests for the DSH plugin |
| [`tools/MapDump/`](tools/MapDump/) | Map diagnostics and pathfinding tools |
