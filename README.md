# NOPlannerLink

A BepInEx 5 mod for **Nuclear Option** that streams the running game to the **NO Mission Planner**
(https://nuclear-planner.vercel.app), so the planner's map follows the real battle.

**Game version:** 1.9.0 and later are built for Nuclear Option **0.35** (Unity 6). Use 1.8.0 on game 0.34. The planner knows all three
maps (Heartland, Ignus Archipelago and the new **Inverno**), the C-75 Mercator, Q-4D Hammerhead and the other 0.35 units,
and shows the units an aircraft carries as cargo.


- your aircraft moves live on the planner map (cyan), with a trail and a "follow me" option;
- **players on your team are green**, friendly AI is blue, and enemies are red;
- tanks, IFVs, SAMs, ships and other units appear at their real positions;
- enemy radars that paint you are drawn as yellow lines to your plane, like on the in-game map, and **red when they lock on you**;
- missiles coming at you get a red line to your plane, and jamming is shown (JAM badges, purple lines);
- you can pick targets on the planner map and they are selected in your aircraft (enemies your side tracks only; in multiplayer they lock only when you accept them in game);
- on the planner's start screen you can load the mission straight from the running game (no .json needed);
- your planner routes, notes, lines, circles and ovals can be shown **on your in-game map** (Live tab → "Show on my in-game map"; only you see them);
- the targets you lock in your aircraft are marked with a yellow reticle (primary target pulses);
- when a target is **destroyed** it disappears from the planner map and from route exposure checks;
- it works in 2D and 3D;
- **drawing on the in-game map (1.7):** open the full map and press **H** (or click **TOOLS**, next to the map's own buttons) for a rail of tools in the game's button style (the **SHARED** tickbox decides whether new drawings are shared with your side or private):
  1 bearing/range (BRA, with the contact's altitude; press 1 twice to measure from your aircraft), 2 range circle
  (drag, or 5/10/20 presets), 3 note, 4 pen, 5 waypoint, 6 eraser, 7 recolour, 8 line/arrow; Z / Y undo / redo; your own
  colours. A note, circle or BRA end placed on a unit follows it, using only what your side knows ("lost" when the track
  is lost). Everything you draw in game shows up in the planner's Draw tab, and what you draw in the planner (or your
  co-pilot draws) shows in game — one shared set, kept per mission even across a restart;
- **navigation (1.7):** your planner flight (Routes tab → "Fly in game") is your in-game route: a line from your jet to
  the next waypoint, which ticks off as you reach it (2.5 km) or fly past it; Skip / Restart; waypoints you add with the
  Waypoint tool go into that flight in the planner;
- **3D view (1.7):** the next two waypoints (`WP2 4.2nm 045°`), BRA labels, notes on their contact, and range circles as rings;
- **sharing (1.7):** your drawings are shared with teammates on your side who run the mod (a drawing can be made private);
  theirs show fainter and read-only in game and in your planner. Needs the **host** to run NOPlannerLink;
- **logistics (1.6, off since 1.9):** game 0.35 replaced the cargo system (the munition pallets are gone, cargo is now
  vehicles carried inside aircraft) and the helicopter transport AI this feature steered, so logistics flights are turned
  off until they are rebuilt on the new system. The planner's Logistics tab says so;
- **airbase status (1.10):** your side's airbases show on the planner map (2D and 3D) whether they can launch
  planes and helicopters, helicopters only, planes only, or nothing, from the hangars that are still standing and the
  base being enabled; it updates as hangars are destroyed or bases are captured. Other sides' bases only show their owner,
  like the in-game map;
- **fair play (1.8):** the planner only ever gets what your side knows, the same picture as your in-game map (see below), and every new planner connection must be allowed in game;
- **co-pilot (1.5):** a friend on another PC or a tablet joins your planner with a code, sees your aircraft (speed, altitude,
  fuel, weapons, flares, damage) and your picture, and sends you targets (one, or a named basket of several), requests to drop a target, routes and calls that **pop up in your game** —
  accept with **Right Ctrl+Y**, decline with **Right Ctrl+N**.

The mod mostly reads the game. What it changes, you trigger yourself:
- selecting targets for your own aircraft from the planner (the same targets you could click on the in-game map; in multiplayer only after you accept them in game);
- drawing on your own in-game map, and your co-pilot's tasks on your screen (a target is only locked when you press the accept key);
- drawings you choose to share go to teammates on your side who run the mod, through a modded host.

It opens a WebSocket on `127.0.0.1:8787` (your own PC only), and the planner in your browser connects to it once you allow it in game.

## Install

**With NOMM (Nuclear Option Mod Manager):** search for *NOPlannerLink* and install it.

**By hand:** download `NOPlannerLink.dll` from the latest
[release](../../releases/latest) and put it in
`Nuclear Option/BepInEx/plugins/NOPlannerLink/`. BepInEx 5 must be installed.

Every player who wants the live map installs the mod on their own PC.

## Use

1. Start Nuclear Option. `BepInEx/LogOutput.log` should contain `NOPlannerLink listening on ws://localhost:8787`.
2. Open https://nuclear-planner.vercel.app in Chrome or Edge **on the same PC** (a second monitor works well), and load your mission.
3. Choose **Pilot**, then **Plan first** (load the mission file) or **Just fly** (the mission is taken from the game). The planner connects to the game by itself.
   **The first time each game run, your game asks "NO PLANNER · CONNECT — a planner wants to connect".** Press **Right Ctrl+Y** to allow it (Right Ctrl+N denies). Nothing is sent to the planner, and nothing it sends is used, until you allow it. The allowed planner gets a pass that works until you quit the game, so reloading the page doesn't ask again. Only allow it if you just opened the planner yourself.
4. Flying with a co-pilot: give them the code at the top of your planner. Keep the planner open (minimised is fine) — it links your game to them.
   Their tasks appear at the top of your game screen: **Right Ctrl+Y** accept / wilco, **Right Ctrl+N** decline. A target you accept is locked in your aircraft. In multiplayer, targets you pick in the planner yourself come up the same way and lock only when you accept them.

## What the planner gets: only what your side knows

The mod sends the planner the same picture as your **in-game map**, nothing more. This applies in single-player and multiplayer, as host or client, whatever the host runs.

- **Your side and neutral units**: live.
- **Enemies your side tracks** (the faction's tracking database): where the in-game map shows them (live while observed, else their last known position). Their heading only while observed, like the map icon, and never their speed.
- **Enemies your side doesn't track**: only what the in-game map flags. A radar painting you is a position at the end of the radar line. A missile coming at you is a missile-warning mark. Neither has a type, speed, altitude or real id.
- **Events**: a launch names the launcher and its target only if your side can see them. A unit is reported destroyed only if it was on your map.
- **Mission from the game** (Just fly): in multiplayer, the mission comes **without enemy units**, other sides' objectives or hidden objectives. Your side, neutral units, airbases and the map are kept. Single-player gets the whole file.
- **Targets from the planner**: in multiplayer the planner can't lock anything on its own. A target you pick there shows up on your game screen, and only **you** lock it with the accept key (Right Ctrl+Y). Removing targets works directly. In single-player, planner targets lock directly.

Up to 1.7 there was an "Everything" view that the host could allow. **1.8 removes it.** A 1.8 host tells older modded clients that it isn't allowed.

Only the same PC can connect (the mod listens on `127.0.0.1`), web pages other than the planner are refused, and from 1.8 every new connection must be allowed in game (see Use, step 3), so another program on your PC can't read the link or send it targets without you knowing.

## Config (`BepInEx/config/NOPlannerLink.cfg`)

| Key | Default | Meaning |
|---|---|---|
| General.Enabled | true | Run the link server |
| General.Port | 8787 | Local WebSocket port |
| General.UpdateRateHz | 4 | Position updates per second |
| Map.ShowPlannerDrawings | true | Show the routes / drawings you send from the planner on your in-game map |
| Tools.RailKey / UndoKey / RedoKey | H / Z / Y | Drawing tools on the full map (1.7) |
| Tools.NumberKeys | true | Keys 1–8 pick a tool while the full map is open |
| Tools.CustomColors | | Your own drawing colours (#rrggbb, up to 6) |
| Map.ShowOnMinimap | true | Show your drawings and route on the cockpit minimap too |
| Map.DistanceUnits | Game | Distances on drawings: Game / Nautical / Metric |
| HUD.ShowLabels / ShowRings | true | Waypoints, BRA and notes / range rings in the 3D view |
| Sharing.ShowTeam | true | Show teammates' shared drawings |
| Co-pilot.ShowTasksInGame | true | Show your co-pilot's targets / routes / calls on screen |
| Co-pilot.AcceptKey | RightControl + Y | Accept / wilco the task on screen (a joystick button works too, e.g. `JoystickButton5`) |
| Co-pilot.DeclineKey | RightControl + N | Decline / unable |
| Co-pilot.PromptSeconds | 60 | How long a task waits for an answer (0 = until answered); then it goes back to the planner tab |
| Co-pilot.PromptVolume | 0.6 | New-task tone volume (0 = silent) |
| Security.AllowedOrigins | planner + localhost | Web pages allowed to connect. Other websites can't read your game state. |

## Protocol

JSON over WebSocket. A new connection first gets `auth` (`required` / `waiting` / `ok` / `denied`) and answers with `auth` (the pass) or `pair` (ask the player); then `hello`, `snapshot`, `delta`, `event`, `mission`, `ownship`, `taskReply`, `logistics`, `drawings`, `drawingsPatch`, `teamDrawings`, `nav` and `routeEdit` messages; the planner sends `resync`, `target`, `getMission`, `overlay`, `task`, `taskCancel`, `logistics`, `drawingsPatch`, `getDrawings`, `drawingsShow` and `nav`.
The full spec is in the planner repository, `docs/live-protocol.md`.

## Build from source

You need the .NET SDK (8+) and a copy of the game's `NuclearOption_Data/Managed` plus `BepInEx/core`. The game DLLs are not in this repository.

```bash
GAME_DIR="/path/to/Nuclear Option" ./build.sh      # → dist/NOPlannerLink.dll (+ sha256), runs the tests
```

- `LinkCore/` holds the protocol, JSON writer, WebSocket server (with the in-game approval), mission filter, drawings, navigation and logistics logic. It has no Unity dependencies and is compiled into the plugin as source.
- `NOPlannerLink/` is the BepInEx plugin: `Plugin.cs` (config, update loop), `GameWorld.cs` (reads `UnitRegistry` and the faction tracking database, as the in-game map shows it), `MapOverlay.cs` (draws the plan on the in-game map), `MapTools.cs` / `MapToolsUi.cs` (drawing tools on the full map), `HudLabels.cs` (3D-view labels and rings), `DrawShare.cs` (drawings shared through the host), `HostGate.cs` (knows which players run the mod), `Ownship.cs` (your aircraft for the co-pilot), `TaskOverlay.cs` (the on-screen co-pilot task and "allow planner" prompts). `Logistics.cs` (the 0.34 host-side logistics flights) is left out of the build since 1.9 and kept for the rebuild on the 0.35 cargo system.
- `LinkCore.Tests/` contains unit tests and a real WebSocket end-to-end test (`dotnet test LinkCore.Tests`).
- `LinkHarness/` is a fake game for testing the planner without Nuclear Option:
  `dotnet run --project LinkHarness -- path/to/mission.json --faction Boscali [--single] [--answer accept|decline|none]`
  (multiplayer host rules by default, `--single` for single-player; the "allow planner" prompt and co-pilot tasks are answered automatically after 3 s, or type `y` / `n` + Enter).

## AI assistance

This mod was written with substantial AI assistance (Claude), as declared in the NOMNOM manifest
(`isAiAssisted: "True"`). All source is in this repository; the release DLL is built from it by `build.sh`.

## License

MIT, see [LICENSE](LICENSE). Nuclear Option is a game by Shockfront Studios; this project is not affiliated with them.
