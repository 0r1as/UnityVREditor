# VR Scene Editor for Unity

Edit Unity scenes in VR with SteamVR, without entering Play Mode.

**Linux only for now.** Windows isn't supported yet. This is an early work in
progress: you can move around the scene and select, move, rotate and scale objects.

## Requirements
- Linux, SteamVR and a SteamVR headset
- Unity 6.6, running on Vulkan

## Try it
1. Open `VREditorTest` in Unity, then restart Unity once so the native plugin
   loads at startup.
2. Start SteamVR.
3. In Unity's menu bar, choose **VR Editor > Start**.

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
