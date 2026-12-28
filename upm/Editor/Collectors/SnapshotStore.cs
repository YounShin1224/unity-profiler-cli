using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using YounShin.UnityProfilerCli.Editor.Core.Models;
using YounShin.UnityProfilerCli.Editor.Core.Storage;
using UnityEngine;

namespace YounShin.UnityProfilerCli.Editor.Collectors
{
    /// <summary>
    /// Atomic snapshot persistence under Library/UnityProfilerCli/Snapshots/ with automatic retention pruning.
    /// </summary>
    public static class SnapshotStore
    {
        public const int MaxRetainedSnapshots = 50;

        private static readonly JsonSerializerSettings SerializerSettings = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Include
        };

        public static string GenerateLocalMinuteId()
        {
            return DateTime.Now.ToString("yyyyMMddHHmm");
        }

        public static string Save(PerfSnapshotPayload payload, string customFileName = null, bool updateLastPointer = true)
        {
            if (payload == null)
            {
                throw new ArgumentNullException("payload");
            }

            PerfStoragePaths.EnsureAllDirectories();
            if (string.IsNullOrEmpty(payload.Meta.SnapshotId))
            {
                payload.Meta.SnapshotId = GenerateLocalMinuteId();
            }

            if (string.IsNullOrEmpty(payload.Meta.CapturedAtUtc))
            {
                payload.Meta.CapturedAtUtc = DateTime.UtcNow.ToString("o");
            }

            string targetPath;
            if (string.IsNullOrEmpty(customFileName))
            {
                string baseId = payload.Meta.SnapshotId;
                string candidateId = baseId;
                targetPath = Path.Combine(PerfStoragePaths.SnapshotsDir, candidateId + ".json");
                int suffix = 2;
                while (File.Exists(targetPath))
                {
                    candidateId = baseId + "_" + suffix;
                    targetPath = Path.Combine(PerfStoragePaths.SnapshotsDir, candidateId + ".json");
                    suffix++;
                }
                payload.Meta.SnapshotId = candidateId;
            }
            else
            {
                targetPath = Path.Combine(PerfStoragePaths.SnapshotsDir, customFileName);
            }

            string json = JsonConvert.SerializeObject(payload, SerializerSettings);
            WriteFileAtomically(targetPath, json);
            if (updateLastPointer)
            {
                WriteFileAtomically(PerfStoragePaths.LastSnapshotPath, json);
            }

            if (string.IsNullOrEmpty(customFileName))
            {
                PruneOldSnapshots(MaxRetainedSnapshots);
            }
            return targetPath;
        }

        public static PerfSnapshotPayload LoadLast()
        {
            return LoadFromPath(PerfStoragePaths.LastSnapshotPath);
        }

        public static PerfSnapshotPayload LoadFromPath(string filePath)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            {
                return null;
            }

            try
            {
                string json = File.ReadAllText(filePath, Encoding.UTF8);
                return JsonConvert.DeserializeObject<PerfSnapshotPayload>(json);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[UnityProfilerCli] Failed to load snapshot '" + filePath + "': " + ex.Message);
                return null;
            }
        }

        public static string SerializeCompact(PerfSnapshotPayload payload)
        {
            if (payload == null) return "{}";
            return JsonConvert.SerializeObject(payload, Formatting.None);
        }

        internal static void WriteFileAtomically(string destinationPath, string content)
        {
            string dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmpPath = destinationPath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            File.WriteAllText(tmpPath, content, new UTF8Encoding(false));
            try
            {
                if (File.Exists(destinationPath))
                {
                    File.Replace(tmpPath, destinationPath, null);
                }
                else
                {
                    File.Move(tmpPath, destinationPath);
                }
            }
            catch (Exception)
            {
                File.Copy(tmpPath, destinationPath, true);
                try { File.Delete(tmpPath); } catch (Exception) { }
            }
        }

        private static void PruneOldSnapshots(int maxRetained)
        {
            try
            {
                string dir = PerfStoragePaths.SnapshotsDir;
                if (!Directory.Exists(dir)) return;

                string[] files = Directory.GetFiles(dir, "*.json");
                System.Collections.Generic.List<FileInfo> regular = new System.Collections.Generic.List<FileInfo>(files.Length);
                for (int i = 0; i < files.Length; i++)
                {
                    string name = Path.GetFileName(files[i]);
                    if (string.Equals(name, "last_snapshot.json", StringComparison.OrdinalIgnoreCase)) continue;
                    regular.Add(new FileInfo(files[i]));
                }

                if (regular.Count <= maxRetained) return;
                regular.Sort(delegate(FileInfo a, FileInfo b) { return b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc); });
                for (int i = maxRetained; i < regular.Count; i++)
                {
                    try { regular[i].Delete(); } catch (Exception) { }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[UnityProfilerCli] Failed to prune old snapshots: " + ex.Message);
            }
        }
    }
}
