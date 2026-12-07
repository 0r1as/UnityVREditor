using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace MystaCloud.VREditor
{
    /// <summary>One thing an object field could be set to.</summary>
    sealed class VRPickCandidate
    {
        public string Name;
        public string Where;      // folder, "Scene", "Built-in"
        public string Path;       // asset path, loaded only when picked (main assets)
        public Object Object;     // already loaded (scene objects, sub-assets, built-ins)
        public Texture Icon;
        public bool CheckComponent; // a prefab that may or may not carry the wanted component

        public Object Load(Type type)
        {
            if (Object != null) return Object;
            if (string.IsNullOrEmpty(Path)) return null;
            if (typeof(Component).IsAssignableFrom(type))
                return AssetDatabase.LoadAssetAtPath<GameObject>(Path) is GameObject go ? go.GetComponent(type) : null;
            return AssetDatabase.LoadAssetAtPath(Path, type);
        }
    }

    /// <summary>
    /// Finds what an object reference field accepts: matching scene objects and assets (sub-assets
    /// such as meshes in models and sprites in textures included), and a few built-ins.
    /// </summary>
    static class VRObjectPicker
    {
        const int k_MaxSceneObjects = 5000;
        const int k_MaxAssets = 5000;
        const int k_MaxPrefabChecks = 60; // component fields: prefabs loaded to check, per search

        static readonly MethodInfo s_FieldInfoFromProperty = Type.GetType("UnityEditor.ScriptAttributeUtility, UnityEditor")?
            .GetMethod("GetFieldInfoFromProperty", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        static Dictionary<string, Type> s_TypesByName;
        static readonly Dictionary<string, bool> s_PrefabHas = new Dictionary<string, bool>();

        /// <summary>The type an object reference property accepts (UnityEngine.Object if unknown).</summary>
        public static Type FieldType(SerializedProperty prop)
        {
            if (s_FieldInfoFromProperty != null)
            {
                try
                {
                    var args = new object[] { prop, null };
                    s_FieldInfoFromProperty.Invoke(null, args);
                    if (args[1] is Type t)
                    {
                        if (t.IsArray) t = t.GetElementType();
                        else if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>)) t = t.GetGenericArguments()[0];
                        if (typeof(Object).IsAssignableFrom(t)) return t;
                    }
                }
                catch (Exception) { /* fall back to the type name below */ }
            }
            // Built-in components have no C# fields: their type name is "PPtr<Material>" or "PPtr<$Material>".
            string name = prop.type;
            if (name.StartsWith("PPtr<") && name.EndsWith(">")) name = name.Substring(5, name.Length - 6).TrimStart('$');
            return TypeByName(name) ?? typeof(Object);
        }

        static Type TypeByName(string name)
        {
            if (s_TypesByName == null)
            {
                s_TypesByName = new Dictionary<string, Type>();
                foreach (var t in TypeCache.GetTypesDerivedFrom<Object>())
                    if (!s_TypesByName.ContainsKey(t.Name) || t.Namespace?.StartsWith("UnityEngine") == true) s_TypesByName[t.Name] = t;
                s_TypesByName["Object"] = typeof(Object);
            }
            return s_TypesByName.TryGetValue(name, out var type) ? type : null;
        }

        public static bool AllowsSceneObjects(Type type) => type == typeof(GameObject) || typeof(Component).IsAssignableFrom(type) || type == typeof(Object);

        /// <summary>What a scene object you point at gives this field (null if it gives nothing).</summary>
        public static Object FromSceneObject(GameObject hit, Type type)
        {
            if (hit == null) return null;
            if (type == typeof(GameObject) || type == typeof(Object)) return VRManipulator.SelectionTarget(hit);
            if (typeof(Component).IsAssignableFrom(type)) return hit.GetComponentInParent(type, true);
            return null;
        }

        /// <summary>Everything the field could be set to, scene objects first, then Assets, Packages, built-ins.</summary>
        public static List<VRPickCandidate> Gather(Type type)
        {
            var list = new List<VRPickCandidate>();
            bool component = typeof(Component).IsAssignableFrom(type);
            bool gameObject = type == typeof(GameObject);

            if (component || gameObject)
                for (int s = 0; s < SceneManager.sceneCount && list.Count < k_MaxSceneObjects; s++)
                {
                    var scene = SceneManager.GetSceneAt(s);
                    if (!scene.isLoaded) continue;
                    foreach (var root in scene.GetRootGameObjects())
                        foreach (var t in root.GetComponentsInChildren<Transform>(true))
                        {
                            if ((t.hideFlags & HideFlags.HideInHierarchy) != 0) continue;
                            if (gameObject) list.Add(SceneCandidate(t.gameObject, t.gameObject));
                            else
                                foreach (var c in t.GetComponents(type))
                                    list.Add(SceneCandidate(c, t.gameObject));
                            if (list.Count >= k_MaxSceneObjects) break;
                        }
                }

            var assets = new List<VRPickCandidate>();
            var seen = new HashSet<string>();
            string filter = gameObject || component ? "t:Prefab" : type == typeof(Object) ? "" : "t:" + type.Name;
            foreach (var guid in AssetDatabase.FindAssets(filter))
            {
                if (assets.Count >= k_MaxAssets) break;
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path) || !seen.Add(path) || AssetDatabase.IsValidFolder(path)) continue;
                string where = System.IO.Path.GetDirectoryName(path)?.Replace('\\', '/');
                if (gameObject || component)
                {
                    assets.Add(new VRPickCandidate { Name = System.IO.Path.GetFileNameWithoutExtension(path), Where = where, Path = path, Icon = AssetDatabase.GetCachedIcon(path), CheckComponent = component });
                    continue;
                }
                var main = AssetDatabase.GetMainAssetTypeAtPath(path);
                if (main != null && type.IsAssignableFrom(main))
                    assets.Add(new VRPickCandidate { Name = System.IO.Path.GetFileNameWithoutExtension(path), Where = where, Path = path, Icon = AssetDatabase.GetCachedIcon(path) });
                else if (!IsUiFile(path))
                    // Meshes inside models, sprites inside textures, ... (not the icons inside UI themes and style sheets)
                    foreach (var sub in AssetDatabase.LoadAllAssetRepresentationsAtPath(path))
                        if (sub != null && type.IsInstanceOfType(sub))
                            assets.Add(new VRPickCandidate { Name = sub.name, Where = path, Object = sub, Icon = AssetPreview.GetMiniThumbnail(sub) });
            }
            if (gameObject)
                foreach (var guid in AssetDatabase.FindAssets("t:Model"))
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    if (!seen.Add(path)) continue;
                    assets.Add(new VRPickCandidate { Name = System.IO.Path.GetFileNameWithoutExtension(path), Where = System.IO.Path.GetDirectoryName(path)?.Replace('\\', '/'), Path = path, Icon = AssetDatabase.GetCachedIcon(path) });
                }
            list.AddRange(assets.OrderBy(a => a.Where.StartsWith("Assets") ? 0 : 1).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase));
            AddBuiltIns(type, list);
            return list;
        }

        static bool IsUiFile(string path) =>
            path.EndsWith(".tss", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".uss", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".uxml", StringComparison.OrdinalIgnoreCase);

        static VRPickCandidate SceneCandidate(Object o, GameObject go) => new VRPickCandidate
        {
            Name = go.name,
            Where = go.transform.parent != null ? "Scene: in " + go.transform.parent.name : "Scene",
            Object = o,
            Icon = AssetPreview.GetMiniThumbnail(o),
        };

        static void AddBuiltIns(Type type, List<VRPickCandidate> list)
        {
            void Add(Object o)
            {
                if (o != null && type.IsInstanceOfType(o))
                    list.Add(new VRPickCandidate { Name = o.name, Where = "Built-in", Object = o, Icon = AssetPreview.GetMiniThumbnail(o) });
            }
            try
            {
                if (type.IsAssignableFrom(typeof(Material)))
                {
                    Add(AssetDatabase.GetBuiltinExtraResource<Material>("Default-Material.mat"));
                    Add(AssetDatabase.GetBuiltinExtraResource<Material>("Sprites-Default.mat"));
                }
                if (type.IsAssignableFrom(typeof(Mesh)))
                    foreach (var mesh in PrimitiveMeshes()) Add(mesh);
            }
            catch (Exception) { /* a missing built-in just isn't offered */ }
        }

        static Mesh[] s_PrimitiveMeshes;

        // The meshes Unity's own Cube, Sphere, ... use (taken from a temporary primitive).
        static Mesh[] PrimitiveMeshes()
        {
            if (s_PrimitiveMeshes != null) return s_PrimitiveMeshes;
            var meshes = new List<Mesh>();
            foreach (PrimitiveType p in new[] { PrimitiveType.Cube, PrimitiveType.Sphere, PrimitiveType.Capsule, PrimitiveType.Cylinder, PrimitiveType.Plane, PrimitiveType.Quad })
            {
                var go = GameObject.CreatePrimitive(p);
                go.hideFlags = HideFlags.HideAndDontSave;
                var mesh = go.GetComponent<MeshFilter>().sharedMesh;
                Object.DestroyImmediate(go);
                if (mesh != null) meshes.Add(mesh);
            }
            return s_PrimitiveMeshes = meshes.ToArray();
        }

        /// <summary>
        /// The candidates matching a search (every word in the name or location). Prefabs for
        /// component fields are only checked (loaded) when they match, a few per search.
        /// </summary>
        public static List<VRPickCandidate> Filter(List<VRPickCandidate> all, string query, Type type)
        {
            var words = (query ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var result = new List<VRPickCandidate>();
            int checks = 0;
            foreach (var c in all)
            {
                bool match = true;
                foreach (var w in words)
                    if (c.Name.IndexOf(w, StringComparison.OrdinalIgnoreCase) < 0 && (c.Where == null || c.Where.IndexOf(w, StringComparison.OrdinalIgnoreCase) < 0)) { match = false; break; }
                if (!match) continue;
                if (c.CheckComponent)
                {
                    if (words.Length == 0) continue; // only searched for: checking every prefab would be slow
                    if (!s_PrefabHas.TryGetValue(c.Path, out bool has))
                    {
                        if (checks++ >= k_MaxPrefabChecks) continue;
                        has = AssetDatabase.LoadAssetAtPath<GameObject>(c.Path) is GameObject go && go.GetComponent(type) != null;
                        s_PrefabHas[c.Path] = has;
                    }
                    if (!has) continue;
                }
                result.Add(c);
            }
            return result;
        }

        /// <summary>Forget cached prefab checks (the project changed).</summary>
        public static void ClearCache() => s_PrefabHas.Clear();

        public static string TypeLabel(Type type) => type == typeof(Object) ? "Object" : ObjectNames.NicifyVariableName(type.Name);
    }

    /// <summary>An object reference field: icon and name of what it points to; trigger opens the picker.</summary>
    sealed class VRObjectField : Button, IVRField
    {
        readonly Func<Object> m_Get;
        readonly Type m_Type;
        readonly Image m_Icon;
        readonly Label m_Name;

        public VRObjectField(Func<Object> get, Type type, Action click) : base(click)
        {
            m_Get = get;
            m_Type = type;
            AddToClassList("vre-button");
            AddToClassList("vre-objectfield");
            m_Icon = new Image { pickingMode = PickingMode.Ignore };
            m_Icon.AddToClassList("vre-objectfield-icon");
            Add(m_Icon);
            m_Name = new Label { pickingMode = PickingMode.Ignore };
            m_Name.AddToClassList("vre-objectfield-name");
            Add(m_Name);
            Refresh();
        }

        public void Refresh()
        {
            var o = m_Get();
            m_Name.text = o != null ? $"{o.name}  ▾" : $"None ({VRObjectPicker.TypeLabel(m_Type)})  ▾";
            m_Name.EnableInClassList("vre-dim", o == null);
            m_Icon.image = o != null ? AssetPreview.GetMiniThumbnail(o) : null;
            m_Icon.style.display = o != null ? DisplayStyle.Flex : DisplayStyle.None;
        }
    }
}
