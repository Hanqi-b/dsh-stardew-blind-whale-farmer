"""Run only the selected operation against a named test snapshot."""

import argparse
import fcntl
import re
from pathlib import Path
from xml.etree import ElementTree as ET

from live import Pilot, require, tool


def main():
    p = argparse.ArgumentParser()
    p.add_argument("operation", choices=["harvest", "cellar", "settle", "close_summer"])
    p.add_argument("--slot", required=True)
    p.add_argument("--log", required=True, type=Path)
    args = p.parse_args()
    require(Path(args.slot).name == args.slot and "_" in args.slot, "需指定存档名")
    path = Path.home() / ".config/StardewValley/Saves" / args.slot / args.slot
    smapi_log = path.parents[2] / "ErrorLogs/SMAPI-latest.txt"
    loaded = re.findall(
        r"Context: loaded save '([^']+)'.*?Single-player", smapi_log.read_text(errors="replace")
    )
    require(loaded and loaded[-1] == args.slot, "SMAPI 未确认单人存档")
    root = ET.parse(path)
    with (
        (Path.home() / ".local/state/stardew-live/brewery.lock").open("a") as lock,
        args.log.open("x") as log,
    ):
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        game = Pilot(log)
        require(
            [root.findtext(k) for k in ("year", "currentSeason", "dayOfMonth")] == ["1", "summer", "28"]
            and game.state["cash"] == int(root.findtext("player/money")),
            "晨间快照不符",
        )
        name = root.findtext("player/farmName")
        require(name + "农场" in tool("get_state", full=True, section="位置"), "未确认农场")
        getattr(game, args.operation)()
        if args.operation in ("close_summer", "settle"):
            saved = ET.parse(path)
            require(
                [saved.findtext(k) for k in ("year", "currentSeason", "dayOfMonth")]
                == ["1", "fall", "1"]
                and int(saved.findtext("player/money")) == game.state["cash"],
                "秋一存档未确认",
            )


if __name__ == "__main__":
    main()
