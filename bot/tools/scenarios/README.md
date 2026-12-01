# survival scenarios

`python bot/tools/scenarios/run.py [name-substring ...]` (`--list` shows them, `--keep` leaves the server running).

Starts its own vanilla server (superflat, ports 25590 / rcon 25597 (`fullrun.py` uses 25570 / 25577), folder `work/scenario`, fresh world every run, runs
on its own so it does not touch the real test server), builds a small arena over rcon, connects the release build
(`dotnet build -c Release` first), kits the bot out and gives it a console command. A scenario passes when the bot is
still alive after its time (30-75 s) and its extra check holds. About a minute each instead of a night.

Each scenario is a death from the overnight run of 2026-11-09 (see the docstrings in `scenarios.py`). Add a new one
whenever the bot dies in a new way: write the setup, run it, watch it fail, fix the bot, watch it pass.
`hard=True` marks a fight that is meant to be dangerous (shown, not counted).

Logs: `work/scenario/logs/<scenario>.log` (the bot's whole output), `work/scenario/server.out`.

What it cannot test: anything that needs real terrain (strongholds, fortresses, caves, villages) or hours of progress.
For those, give the bot the kit over rcon and teleport it to the stage (`!blaze n`, `!stronghold`, `!pearls n`).

## war scenarios (`wartests.py`)

`python -I tools/scenarios/wartests.py [name ...]` runs the fleet war against a second bot process standing in for a
player: raid (empty an offline enemy's base), assault (4 kitted vs 1), conquest (kill, then raid while they
respawn), fallback (stone bots do not charge an iron player), defend, outnumbered (no strike at bad odds), share
(spare armor handed over), stash, farm, feed (food brought to a starving teammate).

situations (four kitted bots on one player unless said): skybase (a platform 30 up, no way up), skyraid (their
chests on a sky platform, owner offline), bunker (walled in cobblestone), vault (sealed in obsidian: the bots must
see there is no way in and call it off), moat (an island in lava), hole (a 1x1 hole), cliff (12 high stone), blink
(teleported 90 blocks off mid fight), runaway (two players run 400 blocks off: six bots find them by the locator
bar), night (a strike at night among zombies and skeletons), reinforce (two players in diamond join mid strike:
call it off), flee (the target runs off nearly dead: chase and finish him).
