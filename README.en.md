# Blind Whale Farmer

[简体中文](README.md) · [English](README.en.md)

## What this branch is designed for

This fork combines upstream v1.1.36 with improvements for autonomous single-player Stardew Valley. The AI uses text observations and action results to plan farm work, fishing, and mining. It weighs time, energy, inventory space, and gold, and can prepare resources for future days. The mod performs the actions in the game and reports what happened so the AI can decide what to do next.

| Area | Changes in this branch |
|---|---|
| Mining | Sort the backpack before heading out. In the regular Mines, each call covers up to two floors. Game state lists unclaimed reward chests on the current floor so the AI can decide when to use `claim`. Targeted mining uses reachable nodes that match the requested material and measures the net gain in the backpack. Combat and `retreat_mine` use nearby threats, damage taken, and the route out to decide when to use supplies. See the [mining guide (Chinese)](BlindWhaleFarmer/guide/采矿.md). |
| Clearing and asset protection | `clear_area` handles rocks, weeds, branches, ordinary trees, and stumps in one batch. It skips live crops, fruit trees, and trees with tappers. Use `protect_asset` to mark tiles or trees intended for future use. These records persist with the save. |
| Time and energy | Farm work aims to leave about 10 energy. Away from the farm, return reminders account for travel time and start at 22:00 if the route is unknown. Farm work stops at midnight. Mining pauses below 15 energy. The AI can reassess after eating, with any active retreat requirement still in effect. |
| Fishing and crafting | `prepare_fishing` checks existing equipment and bait before buying supplies. `fish` casts up to four times per call, reports free inventory slots, and stops when the backpack is full. `craft_plan` checks unlocked recipes and materials in the backpack and chests, and flags reserved ingredients. |
| Festivals and spending | On Spring 13, `open_shop` opens Pierre's Egg Festival booth before the egg hunt, and `buy` can purchase Strawberry Seeds. Single-player MCP actions can return structured records with gold debits, tracked item consumption, and gold, energy, and health before and after the action. |
| Solo campaign | The planning agent receives the daily route and the season goals that are still open or need verification. After essential farm work, it prioritizes mining when there is a specific objective and the trip is viable, and otherwise fishes when time and energy allow. The [execution skill (Chinese)](.claude/skills/stardew-daily/SKILL.md) covers what to carry, how to clear inventory, and when to resume after eating. |

## How it works

Blind Whale Farmer is a SMAPI mod and a DeepSeek Harness (DSH) plugin. The mod turns the game state into text, including the player's status, inventory, tile map, objects, crops, exits, dialogue, and shop menus. An AI uses that information to call tools such as `travel_to`, `water_crops`, and `buy`. The mod handles pathfinding and runs the game actions on the main thread. Screenshots and a vision model are unnecessary.
