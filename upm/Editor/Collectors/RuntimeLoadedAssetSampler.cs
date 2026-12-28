using System;
using System.Collections.Generic;
using System.Globalization;
using YounShin.UnityProfilerCli.Editor.Core.Models;
using UnityEditor;
using UnityEngine;
using UnityEngine.Profiling;

namespace YounShin.UnityProfilerCli.Editor.Collectors
{
    /// <summary>
    /// Samples currently loaded runtime objects (Texture2D, RenderTexture, Mesh, AudioClip) during PlayMode,
    /// capturing both Assets/ paths for importer auditing and the top runtime memory-consuming assets.
    /// </summary>
    public static class RuntimeLoadedAssetSampler
    {
        public static List<string> CaptureLoadedAssetPaths()
        {
            HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            CollectPaths<Texture2D>(paths);
            CollectPaths<Mesh>(paths);
            CollectPaths<AudioClip>(paths);

            List<string> sorted = new List<string>(paths);
            sorted.Sort(StringComparer.OrdinalIgnoreCase);
            return sorted;
        }

        /// <summary>
        /// Captures the top N runtime loaded Texture2D, RenderTexture, Mesh, and AudioClip objects ranked by Profiler.GetRuntimeMemorySizeLong.
        /// Includes runtime-generated objects (such as RenderTextures) whose AssetPath may be empty.
        /// </summary>
        public static List<RuntimeMemoryAssetEntry> CaptureTopMemoryAssets(int maxCount = 15)
        {
            List<RuntimeMemoryAssetEntry> all = new List<RuntimeMemoryAssetEntry>();
            int limit = Math.Max(1, maxCount);

            CollectMemoryEntries<Texture2D>(all, "Texture2D", delegate(Texture2D t)
            {
                return t.width + "x" + t.height + " " + t.format + (t.isReadable ? " RW" : string.Empty);
            });
            CollectMemoryEntries<RenderTexture>(all, "RenderTexture", delegate(RenderTexture rt)
            {
                return rt.width + "x" + rt.height + " " + rt.format + " depth=" + rt.depth;
            });
            CollectMemoryEntries<Mesh>(all, "Mesh", delegate(Mesh m)
            {
                int tris = 0;
                for (int s = 0; s < m.subMeshCount; s++)
                {
                    tris += (int)(m.GetIndexCount(s) / 3u);
                }
                return m.vertexCount + " verts, " + tris + " tris" + (m.isReadable ? " RW" : string.Empty);
            });
            CollectMemoryEntries<AudioClip>(all, "AudioClip", delegate(AudioClip a)
            {
                return a.length.ToString("F1", CultureInfo.InvariantCulture) + "s " + a.channels + "ch " + a.loadType;
            });

            all.Sort(delegate(RuntimeMemoryAssetEntry a, RuntimeMemoryAssetEntry b)
            {
                return b.MemoryMB.CompareTo(a.MemoryMB);
            });

            if (all.Count > limit)
            {
                all.RemoveRange(limit, all.Count - limit);
            }
            return all;
        }

        private static void CollectPaths<T>(HashSet<string> output) where T : UnityEngine.Object
        {
            T[] loaded = Resources.FindObjectsOfTypeAll<T>();
            for (int i = 0; i < loaded.Length; i++)
            {
                T asset = loaded[i];
                if (asset == null) continue;
                string path = AssetDatabase.GetAssetPath(asset);
                if (!string.IsNullOrEmpty(path) && path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                {
                    output.Add(path);
                }
            }
        }

        private static void CollectMemoryEntries<T>(
            List<RuntimeMemoryAssetEntry> output,
            string assetType,
            Func<T, string> describe) where T : UnityEngine.Object
        {
            T[] loaded = Resources.FindObjectsOfTypeAll<T>();
            for (int i = 0; i < loaded.Length; i++)
            {
                T obj = loaded[i];
                if (obj == null) continue;

                // Skip hidden editor-internal icons/gizmos without a user asset path except RenderTextures
                string path = AssetDatabase.GetAssetPath(obj) ?? string.Empty;
                bool isEditorInternal = (obj.hideFlags & HideFlags.HideAndDontSave) != 0 &&
                                        string.IsNullOrEmpty(path) &&
                                        !(obj is RenderTexture);
                if (isEditorInternal) continue;
                if (!string.IsNullOrEmpty(path) && !path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                long bytes = Profiler.GetRuntimeMemorySizeLong(obj);
                if (bytes < 64 * 1024) continue; // Ignore tiny <64KB objects

                float mb = (float)Math.Round(bytes / (1024.0 * 1024.0), 3);
                output.Add(new RuntimeMemoryAssetEntry
                {
                    Name = obj.name ?? string.Empty,
                    AssetPath = path,
                    AssetType = assetType,
                    Detail = describe(obj),
                    MemoryMB = mb
                });
            }
        }
    }
}
