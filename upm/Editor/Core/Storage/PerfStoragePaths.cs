using System;
using System.IO;
using UnityEngine;

namespace YounShin.UnityProfilerCli.Editor.Core.Storage
{
    /// <summary>
    /// Persistent non-version-controlled storage paths under Library/UnityProfilerCli/.
    /// Keeps snapshots, bridge discovery manifests, and async capture jobs isolated from Assets/ and Git.
    /// </summary>
    public static class PerfStoragePaths
    {
        public static string ProjectRoot
        {
            get
            {
                DirectoryInfo parent = Directory.GetParent(Application.dataPath);
                return parent != null ? parent.FullName : Environment.CurrentDirectory;
            }
        }

        public static string RootDir
        {
            get { return Path.Combine(ProjectRoot, "Library", "UnityProfilerCli"); }
        }

        public static string SnapshotsDir
        {
            get { return Path.Combine(RootDir, "Snapshots"); }
        }

        public static string AgentBridgeDir
        {
            get { return Path.Combine(RootDir, "AgentBridge"); }
        }

        public static string AgentBridgeJobsDir
        {
            get { return Path.Combine(AgentBridgeDir, "Jobs"); }
        }

        public static string AgentBridgeDiscoveryPath
        {
            get { return Path.Combine(AgentBridgeDir, "bridge.json"); }
        }

        public static string LastSnapshotPath
        {
            get { return Path.Combine(SnapshotsDir, "last_snapshot.json"); }
        }

        public static string EnsureDirectory(string path)
        {
            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
            }
            return path;
        }

        public static void EnsureAllDirectories()
        {
            EnsureDirectory(RootDir);
            EnsureDirectory(SnapshotsDir);
            EnsureDirectory(AgentBridgeDir);
            EnsureDirectory(AgentBridgeJobsDir);
        }
    }
}
