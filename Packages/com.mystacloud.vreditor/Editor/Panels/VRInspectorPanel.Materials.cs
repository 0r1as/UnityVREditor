using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace MystaCloud.VREditor
{
    // The Inspector's material sections: one per material on the object's renderers, listing the
    // shader's properties (colours, numbers, ranges, toggles, choices, textures with tiling/offset).
    sealed partial class VRInspectorPanel
    {
        const string k_CopyFolder = "Assets/Materials";

        // Unity's own post-edit step for materials: runs the shader's editor (URP Lit, Standard, ...)
        // so keywords and render state follow the new values, as on the desktop.
        static readonly MethodInfo s_ValidateMaterial = Type.GetType("UnityEditor.ShaderGUIUtility, UnityEditor")?
            .GetMethod("ValidateMaterial", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(Material) }, null);

        Material[] m_Materials = Array.Empty<Material>();

        Material[] CurrentMaterials() => m_Target == null ? Array.Empty<Material>() :
            m_Target.GetComponents<Renderer>().SelectMany(r => r.sharedMaterials).ToArray();

        bool MaterialsChanged() => !CurrentMaterials().SequenceEqual(m_Materials);

        void BuildMaterials()
        {
            m_Materials = CurrentMaterials();
            var done = new HashSet<Material>();
            foreach (var r in m_Target.GetComponents<Renderer>())
            {
                var mats = r.sharedMaterials;
                for (int slot = 0; slot < mats.Length; slot++)
                {
                    var m = mats[slot];
                    if (m == null || !done.Add(m)) continue;
                    var body = Section($"{m.name} (Material)", typeof(Material), null);
                    if (body == null) continue;
                    BuildMaterial(body, m, r, slot);
                }
            }
        }

        static bool IsEditable(Material m)
        {
            if (!EditorUtility.IsPersistent(m)) return (m.hideFlags & HideFlags.NotEditable) == 0; // saved in the scene
            string path = AssetDatabase.GetAssetPath(m);
            return path.StartsWith("Assets/") && path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase)
                && AssetDatabase.IsMainAsset(m) && AssetDatabase.IsOpenForEdit(m);
        }

        void BuildMaterial(VisualElement body, Material m, Renderer renderer, int slot)
        {
            var shaderName = new Label("Shader: " + (m.shader != null ? m.shader.name : "none"));
            shaderName.AddToClassList("vre-material-note");
            body.Add(shaderName);

            if (!IsEditable(m))
            {
                string path = AssetDatabase.GetAssetPath(m);
                string why = string.IsNullOrEmpty(path) || path.StartsWith("Resources/") || path.StartsWith("Library/") ? "This is one of Unity's built-in materials"
                    : path.StartsWith("Packages/") ? "This material belongs to a package"
                    : !path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase) ? "This material is inside an imported file" : "This material is read-only";
                var note = new Label($"{why}, so it can't be changed. Make a copy in {k_CopyFolder} to edit it (this object then uses the copy).");
                note.AddToClassList("vre-material-note");
                note.style.whiteSpace = WhiteSpace.Normal;
                body.Add(note);
                var buttons = new VisualElement();
                buttons.AddToClassList("vre-field-buttons");
                buttons.Add(MakeButton("Make editable copy", () => MakeCopy(m, renderer)));
                body.Add(buttons);
                return;
            }

            var shared = new Label("Changes apply to every object using this material.");
            shared.AddToClassList("vre-material-note");
            body.Add(shared);

            var shader = m.shader;
            if (shader == null) return;
            for (int index = 0; index < shader.GetPropertyCount(); index++)
            {
                var flags = shader.GetPropertyFlags(index);
                if ((flags & (ShaderPropertyFlags.HideInInspector | ShaderPropertyFlags.PerRendererData)) != 0) continue;
                string name = shader.GetPropertyName(index), label = shader.GetPropertyDescription(index), undo = $"VR Change {m.name} {label}";
                string[] attributes = shader.GetPropertyAttributes(index);
                var kind = shader.GetPropertyType(index);
                foreach (var a in attributes)
                    if (a.StartsWith("Header(") && a.EndsWith(")"))
                    {
                        var h = new Label(a.Substring(7, a.Length - 8));
                        h.AddToClassList("vre-material-header");
                        body.Add(h);
                    }

                void Write(Action change) => EditMaterial(m, undo, change);

                switch (kind)
                {
                    case ShaderPropertyType.Color:
                        body.Add(Row(label, ColorButton(label, () => m.GetColor(name), c => Write(() => m.SetColor(name, c)), undo)));
                        break;
                    case ShaderPropertyType.Vector:
                        body.Add(Row(label, Numbers(new[] { "X", "Y", "Z", "W" }, i => m.GetVector(name)[i], (i, v) => Write(() => { var x = m.GetVector(name); x[i] = (float)v; m.SetVector(name, x); }), false, undo)));
                        break;
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range:
                    case (ShaderPropertyType)5: // Int (named only from Unity 2021.1)
                        body.Add(Row(label, NumberControl(m, shader, index, attributes, undo, Write)));
                        break;
                    case ShaderPropertyType.Texture:
                        BuildTexture(body, m, shader, index, label, undo, Write);
                        break;
                }
            }
        }

        VisualElement NumberControl(Material m, Shader shader, int index, string[] attributes, string undo, Action<Action> write)
        {
            string name = shader.GetPropertyName(index);
            var kind = shader.GetPropertyType(index);
            bool isInt = (int)kind == 5;
            double Get() => isInt ? m.GetInteger(name) : m.GetFloat(name);
            void Set(double v) => write(() => { if (isInt) m.SetInteger(name, (int)Math.Round(v)); else m.SetFloat(name, (float)v); });

            foreach (var a in attributes)
            {
                string drawer = a.Contains("(") ? a.Substring(0, a.IndexOf('(')) : a;
                if (drawer == "Toggle" || drawer == "ToggleOff" || drawer == "MaterialToggle" || drawer == "ToggleUI")
                    return Track(new VRCheck(() => Get() > 0.5, v => Set(v ? 1 : 0), undo));
                if ((drawer == "Enum" || drawer == "KeywordEnum") && TryChoices(a, drawer == "KeywordEnum", out var names, out var values))
                    return ChoiceButton(names, () => Array.FindIndex(values, x => Math.Abs(x - Get()) < 0.001), i => Set(values[i]), undo);
            }
            bool integer = isInt || attributes.Contains("IntRange");
            var n = new VRDragNumber(null, Get, Set, integer, undo);
            if (kind == ShaderPropertyType.Range) { var r = shader.GetPropertyRangeLimits(index); n.Min = r.x; n.Max = r.y; }
            return Track(n);
        }

        // [Enum(Off,0,On,1)], [Enum(UnityEngine.Rendering.CullMode)], [KeywordEnum(A,B,C)]
        static bool TryChoices(string attribute, bool keyword, out string[] names, out float[] values)
        {
            names = null; values = null;
            int open = attribute.IndexOf('('), close = attribute.LastIndexOf(')');
            if (open < 0 || close <= open) return false;
            var parts = attribute.Substring(open + 1, close - open - 1).Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
            if (parts.Length == 0) return false;
            if (keyword)
            {
                names = parts;
                values = Enumerable.Range(0, parts.Length).Select(i => (float)i).ToArray();
                return true;
            }
            if (parts.Length == 1)
            {
                // [Enum(UnityEngine.Rendering.BlendMode)]: a full name first, then a short one.
                var enums = TypeCache.GetTypesDerivedFrom<Enum>();
                var type = enums.FirstOrDefault(t => t.FullName == parts[0]) ?? enums.FirstOrDefault(t => t.Name == parts[0]);
                if (type == null) return false;
                names = Enum.GetNames(type);
                values = names.Select(n => Convert.ToSingle(Enum.Parse(type, n))).ToArray();
                return true;
            }
            if (parts.Length % 2 != 0) return false;
            names = new string[parts.Length / 2];
            values = new float[parts.Length / 2];
            for (int i = 0; i < names.Length; i++)
            {
                names[i] = parts[i * 2];
                if (!float.TryParse(parts[i * 2 + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i])) return false;
            }
            return true;
        }

        VisualElement ChoiceButton(string[] names, Func<int> get, Action<int> set, string undo)
        {
            return Track(new VREnumButton(() => { int i = get(); return i >= 0 && i < names.Length ? names[i] : "—"; }, () =>
            {
                var list = new ScrollView();
                list.AddToClassList("vre-overlay-list");
                for (int i = 0; i < names.Length; i++)
                {
                    int index = i;
                    var b = MakeButton(names[i], () =>
                    {
                        VRUndoGroup.Once(undo, () => set(index));
                        CloseOverlay();
                    });
                    b.AddToClassList("vre-overlay-item");
                    b.EnableInClassList("vre-on", i == get());
                    list.Add(b);
                }
                ShowOverlay(list);
            }));
        }

        void BuildTexture(VisualElement body, Material m, Shader shader, int index, string label, string undo, Action<Action> write)
        {
            string name = shader.GetPropertyName(index);
            Type type = shader.GetPropertyTextureDimension(index) switch
            {
                TextureDimension.Tex2D => typeof(Texture2D),
                TextureDimension.Cube => typeof(Cubemap),
                TextureDimension.Tex3D => typeof(Texture3D),
                TextureDimension.Tex2DArray => typeof(Texture2DArray),
                _ => typeof(Texture),
            };
            void Assign(Object o) { VRUndoGroup.Once(undo, () => write(() => m.SetTexture(name, o as Texture))); RefreshValues(); }
            body.Add(Row(label, Track(new VRObjectField(() => m.GetTexture(name), type, () => OpenPicker(label, type, () => m.GetTexture(name), Assign)))));
            if ((shader.GetPropertyFlags(index) & ShaderPropertyFlags.NoScaleOffset) != 0) return;
            var tiling = Numbers(new[] { "X", "Y" }, i => m.GetTextureScale(name)[i], (i, v) => write(() => { var s = m.GetTextureScale(name); s[i] = (float)v; m.SetTextureScale(name, s); }), false, undo);
            var offset = Numbers(new[] { "X", "Y" }, i => m.GetTextureOffset(name)[i], (i, v) => write(() => { var o = m.GetTextureOffset(name); o[i] = (float)v; m.SetTextureOffset(name, o); }), false, undo);
            var t = Row("   Tiling", tiling);
            tiling.Query<VRDragNumber>().ForEach(n => n.Title = label + " tiling");
            offset.Query<VRDragNumber>().ForEach(n => n.Title = label + " offset");
            body.Add(t);
            body.Add(Row("   Offset", offset));
        }

        static void EditMaterial(Material m, string undo, Action change)
        {
            Undo.RecordObject(m, undo);
            change();
            MaterialEditor.ApplyMaterialPropertyDrawers(m); // [Toggle(KEYWORD)] and friends
            try { s_ValidateMaterial?.Invoke(null, new object[] { m }); }
            catch (Exception e) { VRLog.Warn($"The shader's editor couldn't update {m.name}: {(e.InnerException ?? e).Message}"); }
            EditorUtility.SetDirty(m);
        }

        void MakeCopy(Material m, Renderer renderer)
        {
            if (!AssetDatabase.IsValidFolder(k_CopyFolder)) AssetDatabase.CreateFolder("Assets", k_CopyFolder.Substring("Assets/".Length));
            string path = AssetDatabase.GenerateUniqueAssetPath($"{k_CopyFolder}/{m.name}.mat");
            var copy = new Material(m) { name = System.IO.Path.GetFileNameWithoutExtension(path) };
            AssetDatabase.CreateAsset(copy, path);
            VRUndoGroup.Once($"VR Use {copy.name}", () =>
            {
                Undo.RecordObject(renderer, $"VR Use {copy.name}");
                var mats = renderer.sharedMaterials;
                for (int i = 0; i < mats.Length; i++)
                    if (mats[i] == m) mats[i] = copy;
                renderer.sharedMaterials = mats;
            });
            VRLog.Info($"Made {path} and gave it to {renderer.name}");
            m_Dirty = true;
        }
    }
}
