using System;
using System.Collections.Generic;
using YounShin.UnityProfilerCli.Editor.Core.Compat;
using YounShin.UnityProfilerCli.Editor.Core.Models;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace YounShin.UnityProfilerCli.Editor.Collectors
{
    /// <summary>
    /// Fuses optional PlayMode runtime profiler telemetry with static scene hierarchy,
    /// imported asset findings, mounted scene scripts, and Lua VM runtime hotspots into a unified PerfSnapshotPayload.
    /// </summary>
    public static class SnapshotAggregator
    {
        internal static PerfSnapshotPayload BuildSnapshot(RuntimeCaptureTransfer runtimeTransfer)
        {
            PerfSnapshotPayload payload = new PerfSnapshotPayload();
            payload.Meta.SnapshotId = SnapshotStore.GenerateLocalMinuteId();
            payload.Meta.CapturedAtUtc = DateTime.UtcNow.ToString("o");
            payload.Meta.UnityVersion = Application.unityVersion;
            payload.Meta.RenderPipeline = UnityVersionCompat.DetectRenderPipelineName();
            payload.Meta.GraphicsDeviceType = SystemInfo.graphicsDeviceType.ToString();
            payload.Meta.IsBatchMode = Application.isBatchMode;

            Scene activeScene = SceneManager.GetActiveScene();
            payload.Meta.ActiveScenePath = string.IsNullOrEmpty(activeScene.path) ? activeScene.name : activeScene.path;

            HashSet<string> movedSet = null;
            List<string> runtimeAssets = null;

            if (runtimeTransfer != null)
            {
                payload.Meta.CaptureMode = runtimeTransfer.CaptureMode;
                payload.Meta.SampledFrames = runtimeTransfer.SampledFrames;
                payload.Meta.WarmupFramesSkipped = runtimeTransfer.WarmupFramesSkipped;
                payload.Meta.DurationSeconds = runtimeTransfer.DurationSeconds;
                payload.Meta.SceneViewOpenDuringCapture = runtimeTransfer.SceneViewOpen;
                payload.Meta.DeepProfileEnabled = runtimeTransfer.DeepProfileEnabled;
                payload.Meta.GcCallstacksEnabled = runtimeTransfer.GcCallstacksEnabled;
                payload.Meta.VSyncForcedOff = runtimeTransfer.VSyncForcedOff;
                payload.Meta.ProfilerBufferOverflowed = runtimeTransfer.ProfilerBufferOverflowed;
                payload.Meta.LuaHookEnabled = runtimeTransfer.LuaHookEnabled;
                payload.Meta.InvokedMethod = runtimeTransfer.InvokedMethod ?? string.Empty;
                payload.Meta.LoadedScenes = runtimeTransfer.LoadedScenes ?? new List<string>();
                payload.Meta.Notes = runtimeTransfer.Notes ?? new List<string>();

                payload.Runtime = runtimeTransfer.Runtime ?? new RuntimeMetrics();
                payload.TopCpuHotspots = runtimeTransfer.TopCpuHotspots ?? new List<HotspotSample>();
                payload.TopGcHotspots = runtimeTransfer.TopGcHotspots ?? new List<HotspotSample>();
                payload.SpikeEvents = runtimeTransfer.SpikeEvents ?? new List<SpikeEventSample>();
                payload.FrameTimeline = runtimeTransfer.FrameTimeline ?? new List<FrameTimelineSample>();
                payload.RuntimeErrors = runtimeTransfer.RuntimeErrors ?? new List<RuntimeErrorEntry>();
                payload.TopRuntimeMemoryAssets = runtimeTransfer.TopRuntimeMemoryAssets ?? new List<RuntimeMemoryAssetEntry>();
                payload.MovedObjectPaths = runtimeTransfer.MovedObjectPaths ?? new List<string>();
                payload.RuntimeLuaHotspots = runtimeTransfer.RuntimeLuaHotspots ?? new List<LuaRuntimeHotspotEntry>();

                string probeFramework = runtimeTransfer.ProbeFrameworkName;
                if (!string.IsNullOrEmpty(probeFramework) && !string.Equals(probeFramework, "None", StringComparison.OrdinalIgnoreCase))
                {
                    payload.Meta.LuaFrameworkHint = probeFramework;
                }

                movedSet = new HashSet<string>(payload.MovedObjectPaths, StringComparer.Ordinal);
                runtimeAssets = runtimeTransfer.RuntimeLoadedAssetPaths;
            }
            else
            {
                payload.Meta.CaptureMode = CaptureMode.StaticOnly.ToString();
                payload.Meta.SceneViewOpenDuringCapture = UnityVersionCompat.IsSceneViewOpen();
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    Scene s = SceneManager.GetSceneAt(i);
                    if (s.isLoaded)
                    {
                        payload.Meta.LoadedScenes.Add(string.IsNullOrEmpty(s.path) ? s.name : s.path);
                    }
                }
            }

            SceneUiSummary uiSummary;
            RenderBatchingSummary batchingSummary;
            SceneHierarchyScanner.Scan(movedSet, out uiSummary, out batchingSummary);
            if (runtimeTransfer != null && runtimeTransfer.RuntimeMaterialInstanceLeaks != null && runtimeTransfer.RuntimeMaterialInstanceLeaks.Count > 0)
            {
                HashSet<string> existingLeaks = new HashSet<string>(batchingSummary.SuspectedMaterialInstanceLeaks, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < runtimeTransfer.RuntimeMaterialInstanceLeaks.Count; i++)
                {
                    string leak = runtimeTransfer.RuntimeMaterialInstanceLeaks[i];
                    if (!string.IsNullOrEmpty(leak) && existingLeaks.Add(leak))
                    {
                        batchingSummary.SuspectedMaterialInstanceLeaks.Add(leak);
                    }
                }
            }
            payload.UiSummary = uiSummary;
            payload.RenderBatching = batchingSummary;
            payload.AssetFindings = AssetAuditScanner.Scan(runtimeAssets);
            payload.SceneScriptPaths = SceneHierarchyScanner.CollectMountedScriptPaths();

            return payload;
        }

        public static PerfSnapshotPayload BuildStaticSnapshot()
        {
            return BuildSnapshot(null);
        }

        public static PerfSnapshotPayload CaptureStaticOnlyAndSave(out string savedPath)
        {
            PerfSnapshotPayload payload = BuildSnapshot(null);
            savedPath = SnapshotStore.Save(payload);
            return payload;
        }
    }
}
