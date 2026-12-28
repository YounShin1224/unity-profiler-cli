using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using YounShin.UnityProfilerCli.Editor.Core.Models;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace YounShin.UnityProfilerCli.Editor.Collectors
{
    /// <summary>
    /// Objective importer introspection for project assets referenced by loaded scenes or loaded at runtime.
    /// Reads active build target platform texture overrides (with accurate bpp estimates) and enforces
    /// scan count/time guards so large projects never stall Editor or batchmode runs.
    /// </summary>
    public static class AssetAuditScanner
    {
        private const int DefaultMaxEntries = 40;
        private const int DefaultMaxAssetsToInspect = 300;
        private const double DefaultMaxScanSeconds = 8.0;

        private static readonly MethodInfo InternalGetWidthAndHeightMethod = typeof(TextureImporter).GetMethod(
            "GetWidthAndHeight",
            BindingFlags.Instance | BindingFlags.NonPublic);

        public static List<AssetFinding> Scan(
            List<string> runtimeLoadedAssetPaths,
            int maxEntries = DefaultMaxEntries,
            int maxAssetsToInspect = DefaultMaxAssetsToInspect,
            double maxScanSeconds = DefaultMaxScanSeconds)
        {
            List<AssetFinding> entries = new List<AssetFinding>();
            Dictionary<string, string> candidatePaths = CollectCandidateAssetPaths(runtimeLoadedAssetPaths);

            string platformName = MapBuildTargetToPlatformName(EditorUserBuildSettings.activeBuildTarget);
            int total = candidatePaths.Count;
            int inspectCap = Math.Max(1, maxAssetsToInspect);
            int idx = 0;
            bool showProgress = total >= 80 && !Application.isBatchMode;
            Stopwatch sw = Stopwatch.StartNew();

            try
            {
                foreach (KeyValuePair<string, string> kvp in candidatePaths)
                {
                    if (idx >= inspectCap || sw.Elapsed.TotalSeconds >= maxScanSeconds)
                    {
                        break;
                    }
                    idx++;
                    if (showProgress && idx % 10 == 0)
                    {
                        bool canceled = EditorUtility.DisplayCancelableProgressBar(
                            "UnityProfilerCli - Inspecting Assets",
                            "Scanning (" + idx + "/" + Math.Min(total, inspectCap) + "): " + kvp.Key,
                            (float)idx / Math.Min(total, inspectCap));
                        if (canceled) break;
                    }

                    InspectSingleAsset(kvp.Key, kvp.Value, platformName, entries);
                }
            }
            finally
            {
                if (showProgress) EditorUtility.ClearProgressBar();
            }

            entries.Sort(delegate(AssetFinding a, AssetFinding b)
            {
                return b.EstimatedMemoryKB.CompareTo(a.EstimatedMemoryKB);
            });

            int limit = Math.Max(1, maxEntries);
            if (entries.Count > limit)
            {
                entries.RemoveRange(limit, entries.Count - limit);
            }
            return entries;
        }

        private static Dictionary<string, string> CollectCandidateAssetPaths(List<string> runtimeLoadedAssetPaths)
        {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded || string.IsNullOrEmpty(scene.path)) continue;

                string[] deps = AssetDatabase.GetDependencies(scene.path, true);
                for (int d = 0; d < deps.Length; d++)
                {
                    string dep = deps[d];
                    if (IsProjectAsset(dep) && !map.ContainsKey(dep))
                    {
                        map[dep] = "SceneDependency";
                    }
                }
            }

            if (runtimeLoadedAssetPaths != null)
            {
                for (int i = 0; i < runtimeLoadedAssetPaths.Count; i++)
                {
                    string p = runtimeLoadedAssetPaths[i];
                    if (IsProjectAsset(p) && !map.ContainsKey(p))
                    {
                        map[p] = "RuntimeLoaded";
                    }
                }
            }

            return map;
        }

        private static bool IsProjectAsset(string path)
        {
            return !string.IsNullOrEmpty(path) && path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase);
        }

        private static void InspectSingleAsset(string assetPath, string source, string platformName, List<AssetFinding> output)
        {
            AssetImporter importer = AssetImporter.GetAtPath(assetPath);
            if (importer == null) return;

            TextureImporter texImporter = importer as TextureImporter;
            if (texImporter != null)
            {
                InspectTexture(assetPath, source, platformName, texImporter, output);
                return;
            }

            ModelImporter modelImporter = importer as ModelImporter;
            if (modelImporter != null)
            {
                InspectModel(assetPath, source, modelImporter, output);
                return;
            }

            AudioImporter audioImporter = importer as AudioImporter;
            if (audioImporter != null)
            {
                InspectAudio(assetPath, source, audioImporter, output);
            }
        }

        private static void InspectTexture(string assetPath, string source, string platformName, TextureImporter importer, List<AssetFinding> output)
        {
            TextureImporterPlatformSettings plat = !string.IsNullOrEmpty(platformName)
                ? importer.GetPlatformTextureSettings(platformName)
                : null;
            bool hasOverride = plat != null && plat.overridden;
            int effectiveMaxSize = hasOverride && plat.maxTextureSize > 0 ? plat.maxTextureSize : importer.maxTextureSize;
            TextureImporterCompression effectiveCompression = hasOverride ? plat.textureCompression : importer.textureCompression;

            int width;
            int height;
            TryGetTextureDimensions(importer, assetPath, effectiveMaxSize, out width, out height);
            if (width <= 0 || height <= 0) return;

            double bpp = EstimateTextureBitsPerPixel(hasOverride ? plat.format : TextureImporterFormat.Automatic, effectiveCompression, importer.DoesSourceTextureHaveAlpha());
            long estKB = Math.Max(4L, (long)Math.Round(((double)width * height * bpp) / (8.0 * 1024.0)));
            if (importer.mipmapEnabled) estKB = (long)(estKB * 1.33);
            if (importer.isReadable) estKB *= 2L;

            bool uncompressed = effectiveCompression == TextureImporterCompression.Uncompressed || bpp >= 24.0;
            List<string> flags = new List<string>();
            if (uncompressed) flags.Add("Uncompressed");
            if (importer.isReadable) flags.Add("ReadWrite");
            if (importer.textureType == TextureImporterType.Default && !importer.mipmapEnabled) flags.Add("NoMipmap");

            string kind = flags.Count > 0 ? string.Join(",", flags.ToArray()) : "ImportedTexture";
            string basis = hasOverride
                ? "platform=" + platformName + " override (format=" + plat.format + ")"
                : "default (compression=" + effectiveCompression + ")";
            string detail = width + "x" + height +
                            ", type=" + importer.textureType +
                            ", " + basis +
                            ", maxSize=" + effectiveMaxSize +
                            ", bpp=" + bpp.ToString("0.##", CultureInfo.InvariantCulture) +
                            ", mipmap=" + importer.mipmapEnabled +
                            ", readWrite=" + importer.isReadable;

            output.Add(new AssetFinding
            {
                Kind = kind,
                AssetPath = assetPath,
                AssetType = "Texture2D",
                Source = source,
                Detail = detail,
                EstimatedMemoryKB = estKB
            });
        }

        public static double EstimateTextureBitsPerPixel(
            TextureImporterFormat format,
            TextureImporterCompression compression,
            bool hasAlpha)
        {
            if (format != TextureImporterFormat.Automatic)
            {
                string fmt = format.ToString();
                if (fmt.IndexOf("ASTC_4x4", StringComparison.OrdinalIgnoreCase) >= 0) return 8.0;
                if (fmt.IndexOf("ASTC_5x5", StringComparison.OrdinalIgnoreCase) >= 0) return 5.12;
                if (fmt.IndexOf("ASTC_6x6", StringComparison.OrdinalIgnoreCase) >= 0) return 3.56;
                if (fmt.IndexOf("ASTC_8x8", StringComparison.OrdinalIgnoreCase) >= 0) return 2.0;
                if (fmt.IndexOf("ASTC_10x10", StringComparison.OrdinalIgnoreCase) >= 0) return 1.28;
                if (fmt.IndexOf("ASTC_12x12", StringComparison.OrdinalIgnoreCase) >= 0) return 0.89;
                if (fmt.IndexOf("ETC2_RGBA8", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    fmt.IndexOf("DXT5", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    fmt.IndexOf("BC7", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    fmt.IndexOf("BC5", StringComparison.OrdinalIgnoreCase) >= 0) return 8.0;
                if (fmt.IndexOf("ETC2_RGB", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    fmt.IndexOf("ETC_RGB", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    fmt.IndexOf("DXT1", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    fmt.IndexOf("BC4", StringComparison.OrdinalIgnoreCase) >= 0) return 4.0;
                if (fmt.IndexOf("RGBAHalf", StringComparison.OrdinalIgnoreCase) >= 0) return 64.0;
                if (fmt.IndexOf("RGBAFloat", StringComparison.OrdinalIgnoreCase) >= 0) return 128.0;
                if (fmt.IndexOf("RGBA32", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    fmt.IndexOf("ARGB32", StringComparison.OrdinalIgnoreCase) >= 0) return 32.0;
                if (fmt.IndexOf("RGB24", StringComparison.OrdinalIgnoreCase) >= 0) return 24.0;
                if (fmt.IndexOf("RGBA16", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    fmt.IndexOf("RGB565", StringComparison.OrdinalIgnoreCase) >= 0) return 16.0;
            }

            if (compression == TextureImporterCompression.Uncompressed)
            {
                return hasAlpha ? 32.0 : 24.0;
            }
            return hasAlpha ? 8.0 : 4.0;
        }

        private static string MapBuildTargetToPlatformName(BuildTarget target)
        {
            switch (target)
            {
                case BuildTarget.Android: return "Android";
                case BuildTarget.iOS: return "iPhone";
                case BuildTarget.WebGL: return "WebGL";
                case BuildTarget.StandaloneWindows:
                case BuildTarget.StandaloneWindows64:
                case BuildTarget.StandaloneOSX:
                case BuildTarget.StandaloneLinux64:
                    return "Standalone";
                default:
                    return "Standalone";
            }
        }

        private static void InspectModel(string assetPath, string source, ModelImporter importer, List<AssetFinding> output)
        {
            int totalTris = 0;
            int totalVerts = 0;
            UnityEngine.Object[] subAssets = AssetDatabase.LoadAllAssetRepresentationsAtPath(assetPath);
            for (int i = 0; i < subAssets.Length; i++)
            {
                Mesh mesh = subAssets[i] as Mesh;
                if (mesh == null) continue;
                totalVerts += mesh.vertexCount;
                for (int s = 0; s < mesh.subMeshCount; s++)
                {
                    totalTris += (int)(mesh.GetIndexCount(s) / 3u);
                }
            }

            if (totalTris <= 0 && totalVerts <= 0) return;

            GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            bool hasLod = prefab != null && prefab.GetComponentInChildren<LODGroup>(true) != null;

            long estKB = Math.Max(8L, (long)totalVerts * 32L / 1024L);
            if (importer.isReadable) estKB *= 2L;

            List<string> flags = new List<string>();
            if (importer.isReadable) flags.Add("ReadWrite");
            if (!hasLod) flags.Add("NoLOD");

            output.Add(new AssetFinding
            {
                Kind = flags.Count > 0 ? string.Join(",", flags.ToArray()) : "ImportedModel",
                AssetPath = assetPath,
                AssetType = "Model",
                Source = source,
                Detail = totalTris + " tris, " + totalVerts + " verts, hasLOD=" + hasLod + ", readWrite=" + importer.isReadable,
                EstimatedMemoryKB = estKB
            });
        }

        private static void InspectAudio(string assetPath, string source, AudioImporter importer, List<AssetFinding> output)
        {
            AudioClip clip = AssetDatabase.LoadAssetAtPath<AudioClip>(assetPath);
            if (clip == null) return;

            AudioImporterSampleSettings settings = importer.defaultSampleSettings;
            long estPcmKB = (long)(clip.length * clip.frequency * clip.channels * 2.0 / 1024.0);
            long estKB = settings.loadType == AudioClipLoadType.DecompressOnLoad
                ? estPcmKB
                : Math.Max(16L, estPcmKB / 8L);

            output.Add(new AssetFinding
            {
                Kind = settings.loadType.ToString(),
                AssetPath = assetPath,
                AssetType = "AudioClip",
                Source = source,
                Detail = clip.length.ToString("F1", CultureInfo.InvariantCulture) + "s, " +
                         clip.channels + "ch, " + clip.frequency + "Hz, loadType=" + settings.loadType +
                         ", format=" + settings.compressionFormat,
                EstimatedMemoryKB = estKB
            });
        }

        private static void TryGetTextureDimensions(TextureImporter importer, string assetPath, int maxSizeCap, out int width, out int height)
        {
            width = 0;
            height = 0;

#if UNITY_2021_2_OR_NEWER
            if (importer != null)
            {
                importer.GetSourceTextureWidthAndHeight(out width, out height);
                if (width > 0 && height > 0)
                {
                    ClampToMaxTextureSize(maxSizeCap, ref width, ref height);
                    return;
                }
            }
#else
            if (importer != null && InternalGetWidthAndHeightMethod != null)
            {
                try
                {
                    object[] args = new object[] { 0, 0 };
                    InternalGetWidthAndHeightMethod.Invoke(importer, args);
                    width = (int)args[0];
                    height = (int)args[1];
                    if (width > 0 && height > 0)
                    {
                        ClampToMaxTextureSize(maxSizeCap, ref width, ref height);
                        return;
                    }
                }
                catch (Exception)
                {
                    // Fall back to AssetDatabase.LoadAssetAtPath.
                }
            }
#endif

            Texture2D tex = AssetDatabase.LoadAssetAtPath<Texture2D>(assetPath);
            if (tex != null)
            {
                width = tex.width;
                height = tex.height;
            }
        }

        private static void ClampToMaxTextureSize(int cap, ref int width, ref int height)
        {
            if (cap > 0 && (width > cap || height > cap))
            {
                float scale = (float)cap / Math.Max(width, height);
                width = Math.Max(1, (int)Math.Round(width * scale));
                height = Math.Max(1, (int)Math.Round(height * scale));
            }
        }
    }
}
