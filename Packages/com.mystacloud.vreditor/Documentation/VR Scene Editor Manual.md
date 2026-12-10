# VR Scene Editor: Manual

Edit your Unity scenes in VR with SteamVR, in Edit Mode. Fly around your scene at real scale, select, grab, move,
rotate and scale objects with your hands (with surface, grid and rotation snapping), browse the project, add and
edit components and materials, place and paint prefabs, sculpt and paint terrain, read the Console, look at your
desktop on screens in VR, and press Play to test your game in the headset. Every change goes
through Unity's Undo, so Ctrl+Z (or the controller's undo button) works.

1. [Requirements](#requirements)
2. [Installing](#installing)
3. [Starting and stopping](#starting-and-stopping)
4. [Controls](#controls)
5. [Panels: Project, Hierarchy, Inspector](#panels-project-hierarchy-inspector)
6. [Tools: snapping, prefab brush, terrain](#tools-snapping-prefab-brush-terrain)
7. [Console and Undo History](#console-and-undo-history)
8. [Desktop screens](#desktop-screens)
9. [Passthrough portals](#passthrough-portals)
10. [Play](#play)
11. [Where things are saved](#where-things-are-saved)
12. [Updating and removing](#updating-and-removing)
13. [Troubleshooting](#troubleshooting)
14. [Known limits](#known-limits)

## Requirements

- **Editor:** Unity 2021.3, 2022.3 or Unity 6 (6.0 to 6.6), on **Windows** or **Linux** (64-bit).
  macOS isn't supported (SteamVR doesn't run there).
- **SteamVR** and a SteamVR headset (Steam Frame, Valve Index, Meta Quest through Steam Link or other streaming,
  HTC Vive, ...).
- **Render pipeline:** Built-in or URP.
- **Graphics API:** whatever your project already uses; you never need to change it.
  Windows: Direct3D 11, Direct3D 12, Vulkan or OpenGL. Linux: Vulkan or OpenGL.
- Nothing else: no XR Plug-in Management, no SteamVR Unity plugin. The VR Editor talks to SteamVR directly
  (OpenVR) and doesn't touch your project's XR settings.

## Installing

1. Import the package (Asset Store: **Window > Package Manager > My Assets > VR Scene Editor > Import**). It goes
   to `Assets/MystaCloud/VR Scene Editor/`. You can move that folder anywhere under Assets.
2. **Vulkan projects only:** restart Unity once after the first import. The VR Editor's native plugin has to load
   when Unity starts to prepare Vulkan for SteamVR. Other graphics APIs need no restart.

## Starting and stopping

1. Start SteamVR and put the headset on (or have it connected).
2. In Unity's menu bar: **VR Editor > Start**. You appear where the Scene View camera is, facing the same way.
3. **VR Editor > Stop** ends it (so does quitting SteamVR).

The VR Editor works on whatever scene is open, in Edit Mode. Unity keeps running on the desktop as normal.

## Controls

The radial menu, panels and tools work the same on every controller; the buttons for the map, save points and
undo/redo depend on the controller (see the table after this one).

| Input | Action |
|---|---|
| Left stick | Fly where the left controller points (hold the left trigger for 4x speed) |
| Right stick left/right | Turn 45 degrees |
| Right stick forward, then release | Teleport |
| Trigger | Select the object you point at (the outline shows it: a prefab, LOD group, or a group of parts). Again: its parent, and on up; past the top, the exact part |
| Hold grip | Grab what you point at, move and rotate it (if it's inside the selection, the selection moves). The left grip only grabs as the second hand; on its own it opens the radial menu |
| Hold grip + that hand's trigger | Object stays put; that hand's stick turns it in 15° steps from where it started (hold to repeat). Click and hold the stick in to turn smoothly |
| Hold both grips | Scale and rotate with both hands |
| Hold right trigger (on an object, or on nothing to use the selection) | Fine move: right stick forward/back/left/right (snapped to the world axis you face), left stick up/down; click a stick for 5x. One undo step per hold. A tap without moving still selects |
| Undo / redo buttons | Undo / redo (Unity's own undo history) |
| Map button, or a quick left stick click | Open/close the map (a miniature of the scene) above your left hand |
| Right trigger on the map | Teleport there, or to a saved point (yellow flag) |
| Right stick up/down on the map | Zoom |
| Right grip on the map, drag | Move the map around |
| Recenter (under the map), right trigger | Center the map on where you stand |
| Save point button | Save where you stand and face (per scene). On a flag on the map: delete it |
| Hold left grip (not on a panel) | **Radial menu** on the left controller: Project, Hierarchy, Inspector, Tools, Console, Undo History, Desktop Screen, Passthrough Portal, Save Scenes, Play, Settings (with the full list of controls). Tilt the left stick towards one and let the stick go to choose it; let go of the grip to cancel |
| Brush on (Tools panel): right trigger | Paint prefabs, or sculpt / paint terrain, where you point. Right grip turns the brush off |
| Point at a panel + trigger | Click |
| Point at a panel + that hand's stick | Scroll (up/down), step a number (left/right) |
| Grip on a panel or screen | Move it |

| Controller | Map | Save point | Undo / redo |
|---|---|---|---|
| Steam Frame | D-pad up | D-pad down | Right A / B |
| Meta Touch | Left Y | Left X | Right A / B |
| Valve Index | Left B | Left A | Right A / B |
| Vive wand (touchpads act as sticks) | Left menu | none | Right menu / none |

You can change any of these in SteamVR's controller bindings for the Unity editor.

**Save Scenes** in the radial menu saves every open scene. A scene that has never been saved has no file yet:
save it once on the desktop (File > Save As) first.

## Panels: Project, Hierarchy, Inspector

Open them from the radial menu. They stay where you put them (grip moves them) and reopen there next time.

**Project**
- Browse folders, open scenes.
- **Search**: type on the VR keyboard (or your real one); results from all of Assets update as you type, prefabs
  and models first. Unity's search syntax works, e.g. `t:Prefab crate`.
- Trigger on a prefab or model to **place** one: it rests where that hand points, facing you; that hand's stick
  turns it 15°. Trigger puts it down (one undo step), grip cancels.

**Hierarchy**
- The open scenes' objects; trigger selects, arrows expand.

**Inspector**
- The selected object: name, active toggle, Duplicate and Delete, then each component and each material.
- **Numbers**: tap to type a value (simple maths works, e.g. `1.5*2`), hold the trigger and move the ray to drag,
  or point and push the stick left/right to step.
- **Checkboxes, dropdowns, colours**: toggle, pick from a list, colour picker.
- **Object fields** (material, mesh, target, ...): a list of everything that fits, with search. **Point in scene**
  lets you pull the trigger on the object itself.
- **Text** (names, strings): the VR keyboard. Shift once for one capital, twice for caps lock; Done applies,
  Cancel leaves it unchanged. While it's open your real keyboard types into it too (Enter = Done, Esc = Cancel).
- **Materials**: each material on the object's renderers with its shader's settings (colours, numbers, toggles,
  textures, tiling). Changes apply everywhere the material is used. Built-in materials and materials inside models
  can't be changed: **Make editable copy** puts a copy in `Assets/Materials` and assigns it.
- Duplicate works like Ctrl+D. Parts of a prefab instance can't be deleted in the scene: turn them off instead,
  or edit the prefab.
- **Add Component** (under the name): every component Unity's own Add Component offers, with the same names and
  groups, plus your scripts. Search filters as you type. **Paste** adds a copy of the last copied component.
- **⋯** on a component's title bar: Copy Component, Paste Values (onto the same kind of component), Paste As New,
  Move Up / Move Down, Remove Component. A component another one needs (e.g. a Rigidbody under a joint) can't be
  removed until that one is gone. Copies go to Unity's own clipboard, so you can copy in VR and paste on the
  desktop, and the other way round.

Every change is one undo step.

## Tools: snapping, prefab brush, terrain

**Tools** in the radial menu. Settings are kept for next time.

**Snapping** (while you hold something with one hand; two-hand scaling and stick turning work as usual)
- **Surface snap**: the object rests on whatever that hand points at (its lowest point on the surface, centred
  where you point). A ring shows the spot. **Align to surface** also stands it upright on slopes and walls.
- **Grid snap**: positions in steps of the grid size (on a surface: along it).
- **Rotation snap**: turning your hand turns the object in steps (15° by default).

**Prefab brush**
- Choose the prefab: **Prefab** in the panel, or, while the brush is on, pull the trigger on a prefab in the
  Project panel.
- **Start painting**, then hold the **right trigger** and sweep where you point: it scatters instances on the
  surface (how many per dab, the brush radius, spacing between dabs, random turn and size, optionally aligned
  to the surface). Painted objects go into "<Prefab> (Painted)" at the top of the Hierarchy.
- **Erase** removes instances of that prefab inside the brush.
- The **right grip** (or Stop painting) turns the brush off. Each stroke is one undo step.

**Terrain** (Unity terrains)
- **Raise**, **Lower**, **Smooth**, **Flatten** (to the height where the stroke started) and **Paint** (one of
  the terrain's layers; add Terrain Layers on the desktop first). Radius and strength in the panel.
- **Start sculpting**, then hold the **right trigger** where you point. Right grip stops. Each stroke is one
  undo step.

## Console and Undo History

- **Console** (radial menu): Unity's Console messages, compile errors included, newest at the bottom. The
  Errors / Warnings / Messages buttons show or hide each kind (your desktop Console's own filters don't matter).
  Trigger on a message shows all of it, with its stack trace. Clear clears the Console.
- **Undo History** (radial menu): every undo step, oldest at the top. The current one is marked; steps you can
  redo are dimmed below it. Trigger on any step to undo or redo everything up to it. Undo / Redo buttons too.

## Desktop screens

**Desktop Screen** in the radial menu shows a monitor or an app window on a screen in VR. Add as many as you like.
−/+ resize, grip moves, × closes.

- **Windows:** pick a monitor or window from the list in VR.
- **Linux:** your desktop asks which monitor or window to share (lift the headset or look through a passthrough
  portal to answer). Tick "Allow … without asking next time" and it reopens from **Recent**, and at the next
  start, without asking.

## Passthrough portals

**Passthrough Portal** in the radial menu: hold the trigger and drag to draw a rectangle in the air that shows your
real room (desk, keyboard). Grip moves it, the × at its corner removes it.

- **Steam Frame:** works directly. Set the headset's Room View Style to Video Opaque. While a portal exists, the
  Unity editor's SteamVR app is set to "Key Content" with a magenta key; that's put back when the last portal goes.
- **Other headsets** (e.g. Quest) through a streaming app with its own colour-key passthrough, such as ALVR or
  Virtual Desktop: set that app to key **magenta (255, 0, 255)**. Not tested yet.
- Without colour-key passthrough a portal is just a magenta rectangle.

## Play

**Play** in the radial menu enters Play Mode and shows it in VR. Afterwards the VR Editor comes back where you were.

**Flat (2D or desktop) games** play on a big screen in a dark room. The controllers act as an Xbox 360 controller
for the game:
- **Linux:** a virtual controller through `/dev/uinput`, which works with any input system (Steam's udev rules,
  usually installed with Steam, allow it).
- **Windows:** an Input System gamepad, so the project needs Unity's **Input System** package.
- Otherwise use mouse and keyboard or a real controller.
- Stop: **press and hold both sticks** for a second, or **Stop** under the screen.

**VR games** (XR Plug-in Management with an XR plug-in enabled for Standalone) get the headset with their own VR
controls. If "Initialize XR on Startup" is off, Play starts XR for the game.
- Unity's OpenXR plug-in has no Linux editor version, so **on Linux** the VR Editor runs an OpenXR game in VR
  itself: it renders the game's XR camera and gives the game the headset and controllers as Input System XR
  devices (XR HMD, XR Controller LeftHand/RightHand), which XR Interaction Toolkit and Tracked Pose Drivers use
  as usual. Controls: stick, trigger, grip, right A/B = primary/secondary, left d-pad down/up = primary/secondary,
  View/Menu = menu. Needs the Input System package.
- Stop: press and hold both sticks for a second (Linux), or Ctrl+P on the desktop.

## Where things are saved

- **Teleport points:** per user, in `UserSettings/VREditor/` in your project (not in your scenes).
- **Panel and screen layout, Tools settings, preferences:** Unity's EditorPrefs on your computer.
- Nothing is added to your scenes. The VR Editor's own objects are hidden and never saved.

## Updating and removing

- **Updating:** import the new version over the old one, then **restart Unity**. Unity loads the native plugin only
  at startup, so until you restart it keeps the old one; VR Editor > Start tells you if that's the case.
- **Removing:** VR Editor > Stop, close Unity, delete the `VR Scene Editor` folder. Nothing else in your project
  refers to it.

## Troubleshooting

The VR Editor logs what it does in the Console with a `[VREditor]` prefix.

| Message or symptom | What to do |
|---|---|
| "OpenVR runtime (SteamVR) is not installed" | Install SteamVR from Steam and run it once. |
| "Waiting for the headset to connect to SteamVR" / "No headset connected" | Turn the headset on and connect it in SteamVR, then VR Editor > Start. |
| "The VR Editor was updated, but Unity still has the previous version's native plugin loaded" | Save and restart Unity. |
| "native plugin (vreditor) is missing or couldn't load" | Reimport the package, then restart Unity. |
| Headset stays black on a Vulkan project | Restart Unity once after the first import (the plugin must load at startup). |
| The view stutters when the Unity window isn't focused | Expected: Unity updates an unfocused editor only ~10 times a second. Click the Unity window (on Windows, keeping it in front helps). |
| "VR Editor only runs in Edit Mode" | Leave Play Mode, or use Play from the radial menu instead. |
| Two plugins named `openvr_api` / `libopenvr_api` | The project already has another copy of OpenVR (e.g. the SteamVR Unity plugin). Remove one copy. |
| No sound in Play on Linux | Check the Unity editor isn't muted in your desktop's volume settings (it's listed as "FMOD Ex App"). |
| The controllers don't drive a flat game | Linux: the message in VR says why (usually no permission for `/dev/uinput`: install Steam's udev rules, `steam-devices`). Windows: add the Input System package. |

## Known limits

- Custom inspectors and property drawers (IMGUI) aren't shown in the VR Inspector; their fields are, from the
  serialized data.
- Snapping works while holding with one hand; two-hand scaling isn't snapped.
- The terrain brush works on one terrain at a time (a stroke over a terrain's edge stops at the edge).
- Component fields only list prefabs once you search (checking every prefab would be slow in big projects).
- macOS isn't supported (no SteamVR).

## Third-party software

OpenVR (Valve Corporation), BSD 3-Clause. See `Third-Party Notices.txt` and `Editor/ThirdParty/OpenVR-LICENSE.txt`.
