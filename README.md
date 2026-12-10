# VR Scene Editor for Unity

Edit your Unity scenes in VR with SteamVR, without entering Play Mode: fly around your scene at real scale,
select, grab, move, rotate and scale objects with your hands, browse the project, edit components and materials,
place and paint prefabs, sculpt terrain, put your desktop on screens in VR, and press Play to test your game in the
headset. Every change goes through Unity's Undo.

Early preview: please report problems.

## Requirements
- SteamVR and a SteamVR headset (Steam Frame, Valve Index, Meta Quest through Steam Link, HTC Vive, ...)
- Unity 2021.3, 2022.3 or Unity 6, Built-in render pipeline or URP. (Other unity versions may work, these are the ones that have been tested)
- Whatever graphics API your project already uses (Direct3D 11/12, Vulkan, OpenGL)
- No XR Plug-in Management or SteamVR Unity plugin needed

## Install
- **.unitypackage:** import it into your project (Assets > Import Package > Custom Package). It goes to
  `Assets/MystaCloud/VR Scene Editor/`.
- **Git URL:** Window > Package Manager > + > Add package from git URL:
  `https://github.com/0r1as/UnityVREditor.git?path=/Packages/com.mystacloud.vreditor`

Vulkan projects: restart Unity once after installing (the native plugin has to load at startup).

## Try it
1. Start SteamVR with your headset connected.
2. In Unity's menu bar, choose **VR Editor > Start**.
3. Hold the **left grip** for the radial menu: Project, Hierarchy, Inspector, Tools, Console, Undo History,
   Desktop Screen, Passthrough Portal, Save Scenes, Play, Settings.
4. **Settings > Controls** lists every control in VR.

The full manual, controls included, is in
[Packages/com.mystacloud.vreditor/Documentation](Packages/com.mystacloud.vreditor/Documentation/VR%20Scene%20Editor%20Manual.md).

## This repository
- `Packages/com.mystacloud.vreditor/`: the package (Editor-only C#, native plugin binaries, SteamVR input bindings)
- `Packages/com.mystacloud.vreditor/Native/`: the native plugin's source (C++, CMake)
- `Assets/`: a test project to try it in

Third-party: OpenVR (Valve), BSD 3-Clause; see `Packages/com.mystacloud.vreditor/Third-Party Notices.txt`.
