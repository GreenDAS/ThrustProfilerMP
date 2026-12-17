# Thrust Profiler MP (playtest copy)

Space Engineers 2 prototype plugin. Select a grid in the terminal Control Panel to see its max thrust in each of the six directions and its empty mass (shown under Mass / PCU / Owner on the right), and name thrusters by direction with one key.

## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space
Engineers 2 with the same access to your PC as any program you start, and it is not signed or
checked by anyone. Only run it if you trust where you got it from, and back up any
save you care about first.

**Playtests:** plugins should ideally not be used in Keen's playtests, because they can interfere
with the data Keen collects there. If you use them in a playtest anyway, that is at your own discretion.

## Download and install (no building needed)

**Needs greensutil:** this plugin requires `GreensUtil.dll` (greensutil, GreenDAS's shared helper plugin). GreensUtil is a **separate plugin and is not in this zip**: download it from **[GreensUtil releases](https://github.com/GreenDAS/GreensUtil/releases/latest)** and put `GreensUtil.dll` **first** in `-plugins:`, ahead of this plugin.

**This build is untested in game.**

This copy is for the Space Engineers 2 **multiplayer playtest**, which is its own app in your
Steam library.

You only need the plugin zip below. The source code is separate: get it from the green **Code**
button if you want it (see [Build it yourself](#build-it-yourself)).

1. Download **[ThrustProfilerMP.zip](https://github.com/GreenDAS/ThrustProfilerMP/releases/latest/download/ThrustProfilerMP.zip)**. It holds only the plugin, no source code.
   (It's also on this repo's [Releases](https://github.com/GreenDAS/ThrustProfilerMP/releases) page, on the right.)
2. Unzip it anywhere. Keep `ThrustProfilerMP.dll` and `0Harmony.dll` together in the same folder;
   the plugin needs Harmony next to it. `GreensUtil.dll` (greensutil, the shared helper plugin all
   GreenDAS plugins use) is not in this zip: download it separately from
   [GreensUtil releases](https://github.com/GreenDAS/GreensUtil/releases/latest) (once, for all GreenDAS plugins).
3. In your Steam library, right-click the Space Engineers 2 playtest, choose **Properties**, and in
   **Launch Options** add the full paths to both DLLs, **GreensUtil.dll first**:
   `-plugins:"C:\full\path\to\GreensUtil.dll;C:\full\path\to\ThrustProfilerMP.dll"`
   To run several plugins at once, list every DLL inside one `-plugins:"..."`, separated by
   semicolons, with `GreensUtil.dll` once, at the front. Without it Thrust Profiler stays off and
   its log says "put GreensUtil.dll first in the -plugins: line".
4. Start the playtest from Steam.
5. Load a world, sit in a cockpit, open the terminal (Control Panel) and select the grid row at the top of the block list.

## What it does

- Grid row selected: max thrust Forward, Backward, Up, Down, Left and Right, relative to the seat you sit in.
  Nobody seated: the first cockpit on the grid. No cockpit: the grid's own axes. A direction shows
  "(now ...)" when thrusters are off, unpowered, out of fuel or weak in this atmosphere.
- Empty mass: the grid's mass without cargo and crew (the game's own Mass figure includes them).
  It is the sum of the blocks' own masses; "plus ... cargo and crew" is the rest of the grid's mass.
- Name thrusters: press the key while seated and every thruster on that grid gets the direction it pushes
  added to its current name, e.g. "Atmospheric Thruster 1m Up". Nothing is renamed until you press it;
  pressing again replaces the direction word instead of adding another.

## Multiplayer: who needs it

Only the players who want the panel. Each player reads the grid from **their own game**, so the
host does **not** need the plugin for anything, and the plugin sends nothing over the network.
How it finds the grid you selected, in order:

1. The grid of the block you opened the terminal on (the first row).
2. The grid of the seat you sit in (host and single player confirm this by the game's id).
3. Host and single player: the game's own id for the row.
4. Last resort: the only loaded grid with the same name, PCU and mass (the log says when this was used).

If none of these finds it (it tries 5 times, once a second, and logs each try), the grid isn't loaded in your game,
normally because it's too far away, and the panel shows **Grid not loaded**. It looks again every
10 seconds while the row stays selected, so it fills in once you get close.

**Thrust override:** a thruster with an override set is left out of "(now ...)" on the playtest,
but partly counted on the regular game (max thrust times the override level). That is how each
game build reports available thrust, so the two can show different numbers for the same ship.

## Keys

- NumpadMultiply - name every thruster on your grid by direction (while seated) - `nameThrusters`

To rebind, create `keys.json` next to `ThrustProfilerMP.dll`, e.g. `{"nameThrusters": "Keyboard::F6"}`.

## Known limits

- Grids that are not loaded in your game (far away) show "Grid not loaded"; nobody else is asked.
- Naming thrusters by key needs single player or the host (a guest can't rename this way yet).
- Main grid only: thrusters on rotor/piston subgrids are not counted or renamed.
- Direction words are English.
- Built against Space Engineers 2 4.1.1.97 (Steam). A game update can break it.

## Logs

- Plugin: `%APPDATA%\SpaceEngineers2\ThrustProfilerMP\ThrustProfilerMP.log`, one file, started fresh each
  time the game starts (older timestamped logs in that folder are deleted).
- greensutil: `%APPDATA%\SpaceEngineers2\GreensUtil\GreensUtil.log`
- Game: `%APPDATA%\SpaceEngineers2\Temp\Logs\` (search for "Plugin NOT loaded" if nothing happens)

## Third-party

Uses [Harmony](https://github.com/pardeike/Harmony) (`0Harmony.dll`), MIT licence - see
`0Harmony-LICENSE.txt`. Needs greensutil (`GreensUtil.dll`), GreenDAS's shared helper plugin, MIT licence,
installed separately from its [releases](https://github.com/GreenDAS/GreensUtil/releases/latest).

## Build it yourself

You only need this if you want to change the code: the plugin zip above already has a built copy.

1. Install the Space Engineers 2 multiplayer playtest from Steam. The build uses the game's DLLs
   from your own install; none are included in this repo.
2. Install the [.NET SDK](https://dotnet.microsoft.com/download), version 9 or newer
   (the game runs on .NET 9).
3. Get `GreensUtil.dll` (from [GreensUtil releases](https://github.com/GreenDAS/GreensUtil/releases/latest), or build
   [greensutil](https://github.com/GreenDAS/GreensUtil) yourself). The build looks for it in `..\GreensUtil\bin\Deploy\`; to use another copy, add
   `-p:GreensUtilDll="C:\path\to\GreensUtil.dll"` to the command below.
4. Download this repo (green **Code** button, then **Download ZIP**, or `git clone`), open
   PowerShell in its folder and run this, with your own Steam library path:

   ```powershell
   dotnet build -c Release -p:Game2Dir="C:\Program Files (x86)\Steam\steamapps\common\SpaceEngineers2Playtest\Game2"
   ```

   Give the playtest's path: without it, the build finds the regular game instead, and a DLL
   built against the regular game may not load in the playtest. `ThrustProfilerMP.dll` and
   `0Harmony.dll` appear in `bin\Release\`. Use them like the files in the plugin zip, with
   `GreensUtil.dll` first in the launch line.

Handy scripts in the repo:

- `run-game.ps1` builds, deploys a copy to `bin\Deploy` and launches the game with greensutil first.
- `publish-release.ps1 -Version <x.y.z>` builds the plugin zip and publishes it as a GitHub release.
- `package.ps1` makes a shareable zip in `dist\`.

## Unofficial plugin and credits

This is an unofficial, fan-made plugin for Space Engineers 2. It is not made, endorsed or
supported by Keen Software House. Space Engineers 2 and its game code, assets and trademarks
belong to [Keen Software House](https://www.keenswh.com/).

The project was started from Keen's SE2 prototype plugin scaffold (the PrototypeEngineers
skill in [Se2PrototypeHubandSkill](https://github.com/KeenSoftwareHouse/Se2PrototypeHubandSkill)),
including the vendored `SE2Core\` folder (MIT licence, (c) Keen Software House s.r.o.; see
THIRD-PARTY-NOTICES.txt), and has been modified. This repository contains no
game files, game assets or decompiled game code: the game's DLLs are referenced from your own
Steam install at build time.

## Licence

The plugin's own code is MIT-licensed: see `LICENSE`. Keen's `SE2Core\` and template scripts keep their own MIT licence (`THIRD-PARTY-NOTICES.txt`).
