# VR Scene Editor (preview)

Edit your scenes in VR with SteamVR, in Edit Mode: no Play Mode, and every change is undoable.

Linux and Windows. Early preview: please report problems (Windows is still being tested).

## Requirements
- Linux or Windows editor (64-bit), SteamVR, a SteamVR headset
- Unity 2021.3, 2022.3 (VRChat's 2022.3.22 included) or Unity 6.0 to 6.6
- Graphics API: whatever your project already uses, no need to change it.
  Linux: **OpenGL** or **Vulkan**. Windows: **Direct3D 11**, **Direct3D 12**, **Vulkan** or **OpenGL**.

## Setup
1. Import the package.
2. **Vulkan only:** restart Unity once after the first import. The native plugin has to load
   at startup to set up Vulkan for SteamVR. On OpenGL there's nothing to do.
3. Start SteamVR, then use **VR Editor > Start** in Unity's menu bar.

Saved teleport points are kept per user in `UserSettings/VREditor/` (not in your scenes).

## Updating
Import the new version over the old one, then **restart Unity**. Unity loads the VR Editor's
native plugin only when it starts, so until you restart it keeps running the old one; VR Editor >
Start tells you if that's the case.

## Controls
| Input | Action |
|---|---|
| Left stick | Fly where the left controller points (click and hold for 4x speed) |
| Right stick left/right | Turn 45 degrees |
| Right stick forward, then release | Teleport |
| Trigger | Select the object you point at (the outline shows it: a prefab, LOD group, or a group of parts). Again: its parent, and on up; past the top, the exact part |
| Hold grip | Grab what you point at, move and rotate it (if it's inside the selection, the selection moves). The left grip only grabs as the second hand (both grips); on its own it opens the menu |
| Hold grip + that hand's trigger | Object stays put; that hand's stick turns it in 15° steps from where it started (hold to repeat). Click and hold the stick in to turn smoothly; the next plain push snaps back onto the 15° steps |
| Hold both grips | Scale and rotate with both hands |
| Hold right trigger (on an object, or on nothing to use the selection) | Fine move: right stick forward/back/left/right (snapped to the world axis you face), left stick up/down; click a stick for 5x. One undo step per hold. A tap without moving still selects / climbs / deselects |
| Right A / right B | Undo / redo |
| Map button | Open/close the map above your left hand |
| Right trigger on the map | Teleport there, or to a saved point (yellow flag) |
| Right stick up/down on the map | Zoom |
| Right grip on the map, drag | Move the map around |
| Save point button | Save where you stand and face (per scene). On a flag on the map: delete it |
| Hold left grip (not on a panel) | Radial menu on the left controller: Project, Hierarchy, Inspector, Desktop Screen, Passthrough Portal, Save Scenes, Play. Tilt the left stick towards one and let the stick go to choose it; let go of the grip to cancel (even with one highlighted) |
| Point at a panel + trigger | Click (open folders and scenes, select objects, expand the tree) |
| Project: trigger on Search | Type on the VR (or real) keyboard; results from all of Assets update as you type, prefabs and models first. Unity's search syntax works too, e.g. `t:Prefab crate`. Clear goes back to browsing |
| Project: trigger on a prefab or model | Place a new one: it rests where that hand points, facing you; that hand's stick left/right turns it 15°. Trigger puts it down (one undo step, then it's selected), grip cancels |
| Point at a panel + that hand's stick | Scroll |
| Grip on a panel | Move it |
| Inspector: tap a number (trigger down and up) | Type a value on the keyboard; simple maths works too, e.g. `1.5*2` |
| Inspector: hold the trigger on a number and move the ray left/right | Drag it (one undo step per drag) |
| Inspector: point at a number + stick left/right | Step it up/down |
| Inspector: trigger on a checkbox, dropdown or colour | Toggle, pick from a list, or open the colour picker |
| Inspector: material sections (under the components) | Each material on the object's renderers, with its shader's settings: colours, numbers and ranges, toggles and choices, textures (picked like object fields) with tiling and offset. The shader's own editor runs after each change, so keywords follow (e.g. a normal map turns normal mapping on). One undo step per change; changes apply everywhere the material is used. Built-in materials (Default-Material) and materials inside models or packages can't be changed: **Make editable copy** puts a copy in Assets/Materials and gives it to this object |
| Inspector: trigger on an object field (material, mesh, target, ...) | Opens a list of everything that fits: None, scene objects, assets (meshes inside models and sprites included), built-ins. Search filters it as you type. For objects and components, **Point in scene** lets you pull the trigger on the object itself (green ray: it fits, red: it doesn't; grip cancels). One undo step per change |
| Inspector: Duplicate / Delete (under the name) | Duplicate works like Ctrl+D (copies keep prefab links, are named like "Crate (1)" and get selected; grab one to move it). Delete removes the selected objects. One undo step each. Parts of a prefab can't be deleted in the scene: turn them off instead, or edit the prefab |
| Inspector: trigger on the object's name or a text field | Opens the VR keyboard under the panel. Type with either or both hands (trigger on a key); Shift once for one capital, twice for caps lock; hold Back or ◀ ▶ to repeat; that hand's stick left/right moves the cursor. Done applies it (one undo step), Cancel leaves it unchanged. Grip moves the keyboard |
| Typing on your real keyboard while the VR keyboard is open | Goes into the field (Unity's shortcuts are held back meanwhile); the VR keyboard shrinks to its text line, tap the line to get the keys back. Enter = Done, Esc = Cancel, Ctrl+V pastes. A small "VR typing" window takes Unity's keyboard focus meanwhile and hands it back when the keyboard closes; Unity itself must be the focused app on your desktop |

Button names per controller:

| Controller | Map | Save point | Undo / redo |
|---|---|---|---|
| Steam Frame | D-pad up | D-pad down | Right A / B |
| Meta Touch | Left Y | Left X | Right A / B |
| Valve Index | Left B | Left A | Right A / B |
| Vive wand (untested; touchpads act as sticks) | Left menu | none | Right menu / none |

## Screens, passthrough portals and Play
- **Desktop Screen** (radial menu): shows a monitor or an app window on a screen in VR; add as many as you like. −/+ resize,
  grip moves, × closes. On Linux your desktop asks which monitor or window to share (lift the headset or look
  through a portal to answer); tick "Allow … without asking next time" and it reopens from Recent, and at the
  next start, without asking. On Windows you pick from a list in VR.
- **Passthrough Portal** (radial menu): then hold the trigger and drag to draw a rectangle that shows your real room (desk,
  keyboard). Grip moves it, the × at its corner removes it. Needs a headset with chroma-key Room View through
  Steam Link (Steam Frame), with the headset's Room View Style set to Video Opaque. While a portal exists, the
  Unity editor's SteamVR app is set to "Key Content" with a magenta key; that's undone when the last portal goes.
  Other headsets (e.g. Quest) streamed by an app with its own colour-key passthrough, such as ALVR or Virtual
  Desktop: set that app to key magenta (255, 0, 255). Untested. Without colour-key passthrough a portal is just a
  magenta rectangle.
- **Save Scenes** (radial menu): saves the open scenes (a scene that was never saved needs File > Save As on the desktop first).
- **▶ Play** (radial menu): a flat game plays on a big screen in a dark room; the controllers are an Xbox 360
  controller for the game (Linux: a virtual pad through /dev/uinput, for any input system; Windows: an Input
  System gamepad, so the project needs the Input System package). Hold View + Menu, or use Stop under the
  screen, to stop. A VR game (XR Plug-in Management with an XR plug-in enabled for Standalone) gets the
  headset directly, with its own VR controls; if its "Initialize XR on Startup" is off, Play starts XR for it.
  Unity's OpenXR plug-in has no Linux editor version, so on Linux the VR Editor runs an OpenXR game in VR
  itself through SteamVR: it renders the game's XR camera and gives the game the headset and controllers as
  Input System XR devices (XR HMD, XR Controller LeftHand/RightHand), which XR Interaction Toolkit and
  Tracked Pose Drivers use as usual. Controls: stick, trigger, grip, right A/B = primary/secondary,
  left d-pad down/up = primary/secondary, View/Menu = menu. Hold View + Menu for a second to stop.
  Afterwards the VR Editor comes back where you were.

## Known limits
- Component fields only list prefabs once you search (checking every prefab would be slow in big projects).
- If your project already contains another copy of `libopenvr_api.so` (e.g. the SteamVR Unity
  plugin), Unity may complain about two plugins with the same name.
- When the editor window isn't focused, Unity updates only ~10 times a second.

Third-party: OpenVR (Valve), BSD-3-Clause, see `Editor/ThirdParty/OpenVR-LICENSE.txt`.
