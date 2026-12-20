# SE2Joystick

Space Engineers 2 prototype plugin: fly ships and rovers with two joysticks, full six degrees of
freedom (left stick = thrust, right stick = pitch/yaw/roll), with toolbar, toolbar page and boost
buttons. Built for two Thrustmaster Sol-R flightsticks, but any DirectInput joysticks work: every
axis and button is configurable in a text file that is re-read while you play.

## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space
Engineers 2 with the same access to your PC as any program you start, and it is not signed or
checked by anyone. Only run it if you trust the person who gave you this zip, and back up any
save you care about first.

## Try it

1. Unzip anywhere.
2. Double-click `launch.cmd`. It finds Space Engineers 2 through Steam and starts it with the plugin.
   If it can't find Steam, run `.\find-game.ps1 -SteamDir "<folder containing steam.exe>"` once in PowerShell.
3. Load a world and sit in a cockpit or seat that controls a ship or rover. Fly with the sticks.
4. If a stick that should rest still makes the ship turn or drift, calibrate (below).

Prefer starting from Steam? Add this to the game's Launch Options instead:
`-plugins:"C:\full\path\to\SE2Joystick.dll"`

Running other plugins too? The game reads only the **first** `-plugins:` argument, so list every DLL in
that one argument, separated by semicolons (no spaces around them):
`"-plugins:C:\path\to\SE2Joystick.dll;C:\path\to\OtherPlugin.dll"`

## What it does

- **Only while seated in a cockpit**, unless you switch on `ActiveOutsideCockpit` (or `OutsideCockpit`
  on single bindings) to also fly/walk your character and use the buttons on foot.
- **Thrust is analog**: half deflection asks for half thrust. Rovers use the same controls (forward/back
  drives, strafe left/right steers).
- **Rotation is a rate**: stick deflection = turn rate, full deflection = the game's maximum turn rate.
  Keyboard and mouse still work and add to the sticks.
- **Toolbar**: buttons select slots of the current toolbar page, exactly like the number keys; two buttons
  page through the toolbars. The triggers are the left and right mouse buttons, so the right trigger uses or
  fires whatever is selected.
- **Boost**: hold (double-tap latches), like the keyboard key.
- **Any other game function**: bind a button to a keyboard key or mouse button (`Key:Keyboard::L`,
  `Key:Mouse::Left`).
- Nothing happens while another window has focus or a game screen (terminal, menu, chat) has the input.

## Default bindings (Sol-R pair)

| Stick | Control | Does |
|---|---|---|
| Right | stick forward/back (Y) | pitch (pull back = nose up) |
| Right | stick left/right (X) | roll |
| Right | twist (RZ) | yaw |
| Right | button 24 (trigger) | left mouse button: use / fire the selected slot |
| Right | buttons 26, 27, 35, 36, 39 | toolbar slots 1, 2, 3, 4, 5 |
| Right | buttons 31 / 33 | previous / next toolbar page |
| Right | button 28 | boost |
| Left | stick forward/back (Y) | thrust forward/back |
| Left | stick left/right (X) | strafe left/right (rover: steer) |
| Left | mini-stick up/down (RY) | thrust up/down |
| Left | button 24 (trigger) | right mouse button |
| Left | buttons 26, 27, 35, 36 | toolbar slots 6, 7, 8, 9 |
| Left | button 28 | boost |

Throttle levers (Z), the left twist and the thumbwheels (buttons 37/38) are free; the settings file
has ready-made examples.

## Settings: `%APPDATA%\SpaceEngineers2\Joystick\joystick.json`

Written with the defaults on first run and explained by its own comments. Save it while the game runs
and the change applies within a second. Every axis binding has `Device`, `Axis`, `Action` and optional
`Invert`, `Deadzone`, `Curve`, `Scale`, `Throttle`; every button binding has `Device`, `Button` (number as
Windows' Game Controllers panel shows it, or `POV1Up`...), `Action`. With `LogInput` on, the plugin log
prints every button press and axis movement with its number - the easy way to find a control's number.

## Keys

- **Numpad -** (minus) - calibrate (id `calibrate`). Press, move every stick/twist/lever/mini-stick to all its
  limits, let everything go back to rest, press again. A beep when it starts, two when it saved
  `joystick-calibration.json`. A centred axis that rests far off-centre and has no calibration is
  ignored (with a log line) instead of turning the ship on its own. A stick button can do the same
  (`"Action": "Calibrate"`).

To rebind, create `keys.json` next to `SE2Joystick.dll`, e.g. `{"calibrate": "Keyboard::F6"}`.

## Known limits

- Prototype: tested in single player. The plugin only feeds the local player's own cockpit inputs,
  the same way the keyboard does, so it should behave in multiplayer, but that is untested.
- The cockpit's "target-based gyro" mode gets the sticks through the look keys (aim the reticle);
  the default angular mode is the one tuned here.
- Twist axes on the Sol-R rest well off-centre and wander a little; the twist uses a wide deadzone.
- Built against Space Engineers 2 4.1.1.97 (Steam). A game update can break it.

## Logs

- Plugin: `%APPDATA%\SpaceEngineers2\Joystick\` (also lists the controllers it found and which role each got)
- Game: `%APPDATA%\SpaceEngineers2\Temp\Logs\` (search for "Plugin NOT loaded" if nothing happens)

## Third-party

Uses [Harmony](https://github.com/pardeike/Harmony) (`0Harmony.dll`), MIT licence - see
`0Harmony-LICENSE.txt`. Reads joysticks with SharpDX.DirectInput, which ships with the game.

## Build from source

`run-game.ps1` builds, deploys a copy to `bin\Deploy` and launches the game.
`package.ps1` makes the shareable zip in `dist\`.
