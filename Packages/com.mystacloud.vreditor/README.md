# VR Scene Editor (preview)

Edit your scenes in VR with SteamVR, in Edit Mode: no Play Mode, and every change is undoable.

**Linux only for now** (Windows is planned). Early preview: please report problems.

## Requirements
- Linux editor, SteamVR, a SteamVR headset
- Unity 6 (built and tested on 6000.6)
- The editor must run on **Vulkan**

## Setup (once per project)
1. Import the package.
2. **Project Settings > Player > Linux (Other Settings) > Graphics APIs for Linux**: untick
   *Auto Graphics API*, make **Vulkan** the only entry, and let Unity restart.
3. Restart Unity **once more** after the first import: the native plugin only loads
   at startup (it's marked *Load on startup*).
4. Start SteamVR, then use **VR Editor > Start** in Unity's menu bar.

Saved teleport points are kept per user in `UserSettings/VREditor/` (not in your scenes).

## Controls
| Input | Action |
|---|---|
| Left stick | Fly where the left controller points (click and hold for 4x speed) |
| Right stick left/right | Turn 45 degrees |
| Right stick forward, then release | Teleport |
| Trigger | Select the object you point at (the outline shows it: a prefab, LOD group, or a group of parts). Again: its parent, and on up; past the top, the exact part |
| Hold grip | Grab what you point at, move and rotate it (if it's inside the selection, the selection moves) |
| Hold grip + that hand's trigger | Object stays put; that hand's stick turns it in 15° steps from where it started (hold to repeat). Click and hold the stick in to turn smoothly; the next plain push snaps back onto the 15° steps |
| Hold both grips | Scale and rotate with both hands |
| Hold right trigger (on an object, or on nothing to use the selection) | Fine move: right stick forward/back/left/right (snapped to the world axis you face), left stick up/down; click a stick for 5x. One undo step per hold. A tap without moving still selects / climbs / deselects |
| Right A / right B | Undo / redo |
| Map button | Open/close the map above your left hand |
| Right trigger on the map | Teleport there, or to a saved point (yellow flag) |
| Right stick up/down on the map | Zoom |
| Right grip on the map, drag | Move the map around |
| Save point button | Save where you stand and face (per scene). On a flag on the map: delete it |
| Right trigger on Project / Hierarchy / Inspector (under the map) | Open or close that panel |
| Point at a panel + trigger | Click (open folders and scenes, select objects, expand the tree) |
| Point at a panel + that hand's stick | Scroll |
| Grip on a panel | Move it |
| Inspector: trigger on a number and move the ray left/right | Change it (one undo step per drag) |
| Inspector: point at a number + stick left/right | Step it up/down |
| Inspector: trigger on a checkbox, dropdown or colour | Toggle, pick from a list, or open the colour picker |

Button names per controller:

| Controller | Map | Save point | Undo / redo |
|---|---|---|---|
| Steam Frame | D-pad up | D-pad down | Right A / B |
| Meta Touch | Left Y | Left X | Right A / B |
| Valve Index | Left B | Left A | Right A / B |
| Vive wand (untested; touchpads act as sticks) | Left menu | none | Right menu / none |

## Known limits
- Text fields and object references are read-only in the VR Inspector (no VR keyboard yet).
- If your project already contains another copy of `libopenvr_api.so` (e.g. the SteamVR Unity
  plugin), Unity may complain about two plugins with the same name.
- When the editor window isn't focused, Unity updates only ~10 times a second.

Third-party: OpenVR (Valve), BSD-3-Clause, see `Editor/ThirdParty/OpenVR-LICENSE.txt`.
