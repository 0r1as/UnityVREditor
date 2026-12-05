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
| Trigger | Select what you point at (again: the exact part of a prefab) |
| Hold grip | Grab, move and rotate |
| Hold grip + that hand's trigger | Object stays put; that hand's stick turns it in 15° steps from where it started (hold to repeat). Click and hold the stick in to turn smoothly; the next plain push snaps back onto the 15° steps |
| Hold both grips | Scale and rotate with both hands |
| Right A / right B | Undo / redo |
