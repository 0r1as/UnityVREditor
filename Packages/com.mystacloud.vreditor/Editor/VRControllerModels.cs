using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using UnityEditor;
using UnityEngine;
using Valve.VR;
using Object = UnityEngine.Object;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// The real 3D models of the controllers in use, from SteamVR (IVRRenderModels): whatever the
    /// user holds (Index, Vive, Touch...) looks like itself. Models made of components (body,
    /// trigger, buttons, stick) are drawn per component at the pose SteamVR reports each frame, so
    /// pulled triggers and pushed sticks move. Loading is asynchronous; until a hand's model is ready
    /// (or if it can't be loaded) <see cref="GetParts"/> returns false and the caller draws its fallback.
    /// </summary>
    sealed class VRControllerModels
    {
        static string k_ShaderPath => VRPaths.Asset("Editor/Shaders/ControllerModel.shader");
        static readonly Color k_UntexturedColor = new Color(0.55f, 0.56f, 0.6f);
        // On Linux (and macOS) the render model structs use 4-byte packing; see openvr_api.cs.
        static readonly bool s_Packed = Application.platform != RuntimePlatform.WindowsEditor;

        enum LoadState { Loading, Ready, Failed }

        sealed class Model
        {
            public string Name;
            public LoadState State;
            public Mesh Mesh;
            public int TextureId = -1;
        }

        sealed class Tex
        {
            public LoadState State;
            public Texture2D Texture;
            public Material Material;
        }

        sealed class Part
        {
            public string Component; // null: the whole model, no per-component pose
            public Model Model;
        }

        sealed class Controller
        {
            public uint Device = OpenVR.k_unTrackedDeviceIndexInvalid;
            public string ModelName;
            public readonly List<Part> Parts = new List<Part>();
            public bool Reported;
        }

        public struct DrawPart
        {
            public Mesh Mesh;
            public Material Material;
            public Matrix4x4 Local; // relative to the device's raw pose (Unity coordinates)
        }

        readonly Shader m_Shader;
        readonly Material m_Untextured;
        readonly Dictionary<string, Model> m_Models = new Dictionary<string, Model>();
        readonly Dictionary<int, Tex> m_Textures = new Dictionary<int, Tex>();
        readonly Controller[] m_Hands = { new Controller(), new Controller() };
        readonly StringBuilder m_Sb = new StringBuilder(256);

        public VRControllerModels()
        {
            m_Shader = AssetDatabase.LoadAssetAtPath<Shader>(k_ShaderPath);
            if (m_Shader == null || ShaderUtil.ShaderHasError(m_Shader))
            {
                VRLog.Warn($"Controller model shader missing or broken at {k_ShaderPath}; showing simple controller shapes");
                m_Shader = null;
                return;
            }
            m_Untextured = NewMaterial(null);
            m_Untextured.SetColor("_Color", k_UntexturedColor);
        }

        Material NewMaterial(Texture2D tex)
        {
            var m = new Material(m_Shader) { name = "VREditorControllerModel", hideFlags = HideFlags.HideAndDontSave };
            if (tex != null) m.mainTexture = tex;
            return m;
        }

        /// <summary>Once per frame: notice controller changes and advance loading.</summary>
        public void Update(VRInput input)
        {
            if (m_Shader == null || OpenVR.RenderModels == null) return;
            for (int h = 0; h < 2; h++)
            {
                uint device = input.Hands[h].DeviceIndex;
                var c = m_Hands[h];
                if (device != c.Device) Setup(c, device, (Hand)h);
                foreach (var part in c.Parts)
                {
                    if (part.Model.State == LoadState.Loading) Poll(part.Model);
                    if (part.Model.State == LoadState.Ready && part.Model.TextureId >= 0) PollTexture(part.Model.TextureId);
                }
                if (!c.Reported && c.Parts.Count > 0 && ReadyToDraw(c))
                {
                    c.Reported = true;
                    VRLog.Info($"{(Hand)h} controller: SteamVR model '{c.ModelName}' ({c.Parts.Count} part(s))");
                }
            }
        }

        /// <summary>Parts to draw for a hand, or false if its model isn't (fully) loaded.</summary>
        /// <summary>Why the last GetParts returned false (for the log).</summary>
        public string WhyNot { get; private set; }

        public bool GetParts(int hand, VRInput input, List<DrawPart> parts)
        {
            parts.Clear();
            if (m_Shader == null) { WhyNot = "no shader"; return false; }
            var c = m_Hands[hand];
            if (c.Parts.Count == 0) { WhyNot = $"no parts (model '{c.ModelName}')"; return false; }
            if (!ReadyToDraw(c)) { WhyNot = $"model '{c.ModelName}' still loading or failed"; return false; }
            int hidden = 0, noState = 0;

            var renderModels = OpenVR.RenderModels;
            var mode = new RenderModel_ControllerMode_State_t();
            foreach (var part in c.Parts)
            {
                if (part.Model.State != LoadState.Ready) continue; // failed component: leave it out
                var local = Matrix4x4.identity;
                if (part.Component != null && renderModels != null)
                {
                    var state = new RenderModel_ComponentState_t();
                    if (renderModels.GetComponentStateForDevicePath(c.ModelName, part.Component, input.Hands[hand].Source, ref mode, ref state))
                    {
                        if ((state.uProperties & (uint)EVRComponentProperty.IsVisible) == 0) { hidden++; continue; }
                        local = VRCameraRig.ToUnity(state.mTrackingToComponentRenderModel);
                    }
                    else noState++;
                }
                parts.Add(new DrawPart { Mesh = part.Model.Mesh, Material = MaterialFor(part.Model), Local = local });
            }
            WhyNot = parts.Count > 0 ? null : $"model '{c.ModelName}': {c.Parts.Count} part(s), {hidden} reported invisible, {noState} without component state";
            return parts.Count > 0;
        }

        bool ReadyToDraw(Controller c)
        {
            bool any = false;
            foreach (var part in c.Parts)
            {
                if (part.Model.State == LoadState.Loading) return false;
                if (part.Model.State != LoadState.Ready) continue;
                if (part.Model.TextureId >= 0 && m_Textures.TryGetValue(part.Model.TextureId, out var t) && t.State == LoadState.Loading) return false;
                any = true;
            }
            return any;
        }

        Material MaterialFor(Model model) =>
            model.TextureId >= 0 && m_Textures.TryGetValue(model.TextureId, out var t) && t.Material != null ? t.Material : m_Untextured;

        // --- Finding the model and its components

        void Setup(Controller c, uint device, Hand hand)
        {
            c.Device = device;
            c.ModelName = null;
            c.Parts.Clear();
            c.Reported = false;
            if (device == OpenVR.k_unTrackedDeviceIndexInvalid || OpenVR.System == null) return;

            var err = ETrackedPropertyError.TrackedProp_Success;
            m_Sb.Clear();
            OpenVR.System.GetStringTrackedDeviceProperty(device, ETrackedDeviceProperty.Prop_RenderModelName_String, m_Sb, (uint)m_Sb.Capacity, ref err);
            if (err != ETrackedPropertyError.TrackedProp_Success || m_Sb.Length == 0)
            {
                VRLog.Warn($"{hand} controller (device {device}) has no SteamVR render model name ({err}); showing a simple shape");
                return;
            }
            c.ModelName = m_Sb.ToString();

            var rm = OpenVR.RenderModels;
            uint count = rm.GetComponentCount(c.ModelName);
            for (uint i = 0; i < count; i++)
            {
                m_Sb.Clear();
                if (rm.GetComponentName(c.ModelName, i, m_Sb, (uint)m_Sb.Capacity) == 0) continue;
                string component = m_Sb.ToString();
                m_Sb.Clear();
                // Components without geometry (tip, base, handgrip...) only mark positions.
                if (rm.GetComponentRenderModelName(c.ModelName, component, m_Sb, (uint)m_Sb.Capacity) == 0 || m_Sb.Length == 0) continue;
                c.Parts.Add(new Part { Component = component, Model = GetModel(m_Sb.ToString()) });
            }
            if (c.Parts.Count == 0) c.Parts.Add(new Part { Component = null, Model = GetModel(c.ModelName) });
        }

        Model GetModel(string name)
        {
            if (!m_Models.TryGetValue(name, out var m))
                m_Models[name] = m = new Model { Name = name, State = LoadState.Loading };
            return m;
        }

        // --- Loading geometry

        void Poll(Model model)
        {
            var ptr = IntPtr.Zero;
            var err = OpenVR.RenderModels.LoadRenderModel_Async(model.Name, ref ptr);
            if (err == EVRRenderModelError.Loading) return;
            if (err != EVRRenderModelError.None || ptr == IntPtr.Zero)
            {
                model.State = LoadState.Failed;
                VRLog.Warn($"SteamVR render model '{model.Name}' failed to load: {err}");
                return;
            }
            try
            {
                var rm = new RenderModel_t();
                if (s_Packed) Marshal.PtrToStructure<RenderModel_t_Packed>(ptr).Unpack(ref rm);
                else rm = Marshal.PtrToStructure<RenderModel_t>(ptr);
                model.Mesh = BuildMesh(model.Name, rm);
                model.TextureId = rm.diffuseTextureId;
                model.State = model.Mesh != null ? LoadState.Ready : LoadState.Failed;
            }
            finally
            {
                OpenVR.RenderModels.FreeRenderModel(ptr);
            }
        }

        static Mesh BuildMesh(string name, RenderModel_t rm)
        {
            int vertexCount = (int)rm.unVertexCount, triangleCount = (int)rm.unTriangleCount;
            if (vertexCount == 0 || triangleCount == 0 || rm.rVertexData == IntPtr.Zero || rm.rIndexData == IntPtr.Zero) return null;

            // RenderModel_Vertex_t: position (3), normal (3), uv (2) floats. OpenVR is right-handed: flip z.
            var raw = new float[vertexCount * 8];
            Marshal.Copy(rm.rVertexData, raw, 0, raw.Length);
            var positions = new Vector3[vertexCount];
            var normals = new Vector3[vertexCount];
            var uvs = new Vector2[vertexCount];
            for (int i = 0, o = 0; i < vertexCount; i++, o += 8)
            {
                positions[i] = new Vector3(raw[o], raw[o + 1], -raw[o + 2]);
                normals[i] = new Vector3(raw[o + 3], raw[o + 4], -raw[o + 5]);
                // OpenVR's v runs from the texture data's first row; Unity puts raw texture data's first
                // row at v = 0 as well, so the coordinates are used as they are.
                uvs[i] = new Vector2(raw[o + 6], raw[o + 7]);
            }

            // 16-bit indices; the z flip mirrors the mesh, so reverse each triangle's winding.
            var rawIndices = new short[triangleCount * 3];
            Marshal.Copy(rm.rIndexData, rawIndices, 0, rawIndices.Length);
            var triangles = new int[rawIndices.Length];
            for (int t = 0; t < rawIndices.Length; t += 3)
            {
                triangles[t] = rawIndices[t + 2] & 0xFFFF;
                triangles[t + 1] = rawIndices[t + 1] & 0xFFFF;
                triangles[t + 2] = rawIndices[t] & 0xFFFF;
            }

            var mesh = new Mesh { name = "VREditor " + name, hideFlags = HideFlags.HideAndDontSave };
            if (vertexCount > 65535) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            mesh.vertices = positions;
            mesh.normals = normals;
            mesh.uv = uvs;
            mesh.triangles = triangles;
            mesh.RecalculateBounds();
            return mesh;
        }

        // --- Loading textures

        void PollTexture(int id)
        {
            if (!m_Textures.TryGetValue(id, out var t)) m_Textures[id] = t = new Tex { State = LoadState.Loading };
            if (t.State != LoadState.Loading) return;

            var ptr = IntPtr.Zero;
            var err = OpenVR.RenderModels.LoadTexture_Async(id, ref ptr);
            if (err == EVRRenderModelError.Loading) return;
            if (err != EVRRenderModelError.None || ptr == IntPtr.Zero)
            {
                t.State = LoadState.Failed;
                VRLog.Warn($"SteamVR render model texture {id} failed to load ({err}); controller drawn untextured");
                return;
            }
            try
            {
                var map = new RenderModel_TextureMap_t();
                if (s_Packed) Marshal.PtrToStructure<RenderModel_TextureMap_t_Packed>(ptr).Unpack(ref map);
                else map = Marshal.PtrToStructure<RenderModel_TextureMap_t>(ptr);
                t.Texture = BuildTexture(id, map);
                if (t.Texture != null) t.Material = NewMaterial(t.Texture);
                t.State = t.Texture != null ? LoadState.Ready : LoadState.Failed;
            }
            finally
            {
                OpenVR.RenderModels.FreeTexture(ptr);
            }
        }

        static Texture2D BuildTexture(int id, RenderModel_TextureMap_t map)
        {
            int w = map.unWidth, h = map.unHeight;
            if (w == 0 || h == 0 || map.rubTextureMapData == IntPtr.Zero) return null;

            TextureFormat format;
            bool linear, blocks;
            int unitBytes; // bytes per pixel, or per 4x4 block
            switch (map.format)
            {
                case EVRRenderModelTextureFormat.RGBA8_SRGB: format = TextureFormat.RGBA32; linear = false; blocks = false; unitBytes = 4; break;
                case EVRRenderModelTextureFormat.BC4: format = TextureFormat.BC4; linear = true; blocks = true; unitBytes = 8; break;
                case EVRRenderModelTextureFormat.BC7: format = TextureFormat.BC7; linear = true; blocks = true; unitBytes = 16; break;
                case EVRRenderModelTextureFormat.BC7_SRGB: format = TextureFormat.BC7; linear = false; blocks = true; unitBytes = 16; break;
                case EVRRenderModelTextureFormat.RGBA16_FLOAT: format = TextureFormat.RGBAHalf; linear = true; blocks = false; unitBytes = 8; break;
                default:
                    VRLog.Warn($"SteamVR render model texture {id} has format {map.format}, which isn't supported; controller drawn untextured");
                    return null;
            }
            if (!SystemInfo.SupportsTextureFormat(format))
            {
                VRLog.Warn($"This GPU/graphics API can't sample {format}; controller drawn untextured");
                return null;
            }

            int mips = Math.Max(1, (int)map.unMipLevels);
            Texture2D tex;
            if (format == TextureFormat.RGBA32 && mips == 1)
            {
                // Uncompressed with no mips: upload level 0 and let Unity build the mip chain.
                var bytes = new byte[w * h * 4];
                Marshal.Copy(map.rubTextureMapData, bytes, 0, bytes.Length);
                tex = new Texture2D(w, h, format, true, linear);
                tex.SetPixelData(bytes, 0);
                tex.Apply(true, true);
            }
            else
            {
                int size = 0;
                for (int m = 0; m < mips; m++)
                {
                    int mw = Math.Max(1, w >> m), mh = Math.Max(1, h >> m);
                    size += blocks ? ((mw + 3) / 4) * ((mh + 3) / 4) * unitBytes : mw * mh * unitBytes;
                }
                tex = new Texture2D(w, h, format, mips, linear);
                tex.LoadRawTextureData(map.rubTextureMapData, size);
                tex.Apply(false, true);
            }
            tex.name = "VREditor render model texture " + id;
            tex.hideFlags = HideFlags.HideAndDontSave;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Trilinear;
            tex.anisoLevel = 4;
            return tex;
        }

        public void Destroy()
        {
            foreach (var m in m_Models.Values)
                if (m.Mesh) Object.DestroyImmediate(m.Mesh);
            foreach (var t in m_Textures.Values)
            {
                if (t.Material) Object.DestroyImmediate(t.Material);
                if (t.Texture) Object.DestroyImmediate(t.Texture);
            }
            if (m_Untextured) Object.DestroyImmediate(m_Untextured);
            m_Models.Clear();
            m_Textures.Clear();
        }
    }
}
