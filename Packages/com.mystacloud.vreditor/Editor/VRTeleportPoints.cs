using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// Saved viewpoints for the active scene, kept in UserSettings/VREditor/TeleportPoints/&lt;scene GUID&gt;.json:
    /// per user, outside the scene, and stable when the scene is renamed or moved.
    /// </summary>
    sealed class VRTeleportPoints
    {
        [Serializable]
        public struct Point
        {
            public Vector3 position; // floor point
            public float yaw;        // degrees, facing direction
        }

        [Serializable]
        class FileData
        {
            public List<Point> points = new List<Point>();
        }

        FileData m_Data = new FileData();
        string m_ScenePath, m_FilePath;

        public IReadOnlyList<Point> Points => m_Data.points;

        /// <summary>False when the active scene has never been saved (no GUID to key the file on).</summary>
        public bool CanSave => m_FilePath != null;

        /// <summary>Loads the active scene's points if the active scene changed.</summary>
        DateTime m_FileTime;
        double m_NextFileCheck;

        /// <summary>The points file was changed outside the VR Editor (checked once a second): read it again.</summary>
        bool FileChanged()
        {
            if (m_FilePath == null || EditorApplication.timeSinceStartup < m_NextFileCheck) return false;
            m_NextFileCheck = EditorApplication.timeSinceStartup + 1.0;
            return File.Exists(m_FilePath) && File.GetLastWriteTimeUtc(m_FilePath) != m_FileTime;
        }

        public void Refresh()
        {
            string scenePath = SceneManager.GetActiveScene().path;
            if (scenePath == m_ScenePath && !FileChanged()) return;
            m_ScenePath = scenePath;
            m_Data = new FileData();
            m_FilePath = null;

            string guid = string.IsNullOrEmpty(scenePath) ? null : AssetDatabase.AssetPathToGUID(scenePath);
            if (string.IsNullOrEmpty(guid)) return;
            string root = Directory.GetParent(Application.dataPath).FullName;
            m_FilePath = Path.Combine(root, "UserSettings", "VREditor", "TeleportPoints", guid + ".json");
            if (!File.Exists(m_FilePath)) return;
            try
            {
                m_FileTime = File.GetLastWriteTimeUtc(m_FilePath);
                m_Data = JsonUtility.FromJson<FileData>(File.ReadAllText(m_FilePath)) ?? new FileData();
                m_Data.points ??= new List<Point>();
                VRLog.Info($"Loaded {m_Data.points.Count} teleport point(s) for {scenePath}");
            }
            catch (Exception e)
            {
                VRLog.Error($"Could not read teleport points from {m_FilePath}: {e.Message}");
                m_Data = new FileData();
            }
        }

        public void Add(Vector3 floorPoint, float yaw)
        {
            m_Data.points.Add(new Point { position = floorPoint, yaw = yaw });
            Save();
        }

        public void RemoveAt(int index)
        {
            m_Data.points.RemoveAt(index);
            Save();
        }

        void Save()
        {
            if (m_FilePath == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(m_FilePath));
                string tmp = m_FilePath + ".tmp";
                File.WriteAllText(tmp, JsonUtility.ToJson(m_Data, true));
                if (File.Exists(m_FilePath)) File.Delete(m_FilePath);
                File.Move(tmp, m_FilePath);
                m_FileTime = File.GetLastWriteTimeUtc(m_FilePath); // our own write: no need to read it back
            }
            catch (Exception e)
            {
                VRLog.Error($"Could not save teleport points to {m_FilePath}: {e.Message}");
            }
        }
    }
}
