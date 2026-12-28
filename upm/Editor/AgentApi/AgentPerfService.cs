using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YounShin.UnityProfilerCli.Editor.Collectors;
using YounShin.UnityProfilerCli.Editor.Collectors.Lua;
using YounShin.UnityProfilerCli.Editor.Config;
using YounShin.UnityProfilerCli.Editor.Core.Compat;
using YounShin.UnityProfilerCli.Editor.Core.Models;
using YounShin.UnityProfilerCli.Editor.Core.Storage;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace YounShin.UnityProfilerCli.Editor.AgentApi
{
    /// <summary>
    /// Pure read-only Unity telemetry facade shared by AgentBridgeServer (live loopback) and AgentHeadlessCli (-batchmode).
    /// Exposes status, refresh_assets, list_scenes, list_snapshots, capture_static/runtime/interactive, job_status, get_slice, and diff_snapshots.
    /// </summary>
    [InitializeOnLoad]
    public static class AgentPerfService
    {
        private const string KeyActiveCaptureJobId = "UPC_AgentApi_ActiveCaptureJobId";
        private const string KeyCompileErrorsJson = "UPC_AgentApi_CompileErrorsJson";
        private const int MaxStoredCompileErrors = 50;
        private const int SummaryHotspotPreviewLimit = 5;
        private const int SummaryScriptPreviewLimit = 30;

        private static readonly object CompileErrorsLock = new object();
        private static readonly List<string> LatestCompileErrors = new List<string>();

        public static event Action<AgentJobState> OnCaptureJobFinalized;

        static AgentPerfService()
        {
            RuntimeProfilerCollector.OnSnapshotCompleted -= HandleRuntimeSnapshotCompleted;
            RuntimeProfilerCollector.OnSnapshotCompleted += HandleRuntimeSnapshotCompleted;
            RuntimeProfilerCollector.OnSnapshotFailed -= HandleRuntimeSnapshotFailed;
            RuntimeProfilerCollector.OnSnapshotFailed += HandleRuntimeSnapshotFailed;

            CompilationPipeline.compilationStarted -= HandleCompilationStarted;
            CompilationPipeline.compilationStarted += HandleCompilationStarted;
            CompilationPipeline.assemblyCompilationFinished -= HandleAssemblyCompilationFinished;
            CompilationPipeline.assemblyCompilationFinished += HandleAssemblyCompilationFinished;

            LoadPersistedCompileErrors();
        }

        public static AgentResponseEnvelope Dispatch(AgentCommandEnvelope request)
        {
            if (request == null || string.IsNullOrEmpty(request.Command))
            {
                return ErrorResponse(string.Empty, "Missing required 'command' field.");
            }

            string cmd = request.Command.Trim().ToLowerInvariant();
            JObject p = request.Params ?? new JObject();

            try
            {
                TryOpenTargetSceneIfRequested(GetStringParam(p, "scenePath", string.Empty));

                switch (cmd)
                {
                    case "status":
                        return OkResponse(cmd, GetStatus());

                    case "refresh_assets":
                        return OkResponse(cmd, RefreshAssets());

                    case "capture_static":
                    {
                        bool save = GetBoolParam(p, "save", true);
                        return OkResponse(cmd, CaptureStaticSnapshot(save));
                    }

                    case "capture_runtime":
                    {
                        int frames = GetIntParam(p, "frames", 120, 30, 600);
                        int warmup = GetIntParam(p, "warmup", 30, 0, 120);
                        bool gcCallstacks = GetBoolParam(p, "enableGcCallstacks", true);
                        bool luaProbe = GetBoolParam(p, "enableLuaProbe", true);
                        bool luaDeepHook = GetBoolParam(p, "enableLuaDeepHook", false);
                        bool deepProfile = GetBoolParam(p, "enableDeepProfile", false);
                        string invokeMethod = GetStringParam(p, "invokeMethod", string.Empty);
                        AgentJobState job = StartRuntimeCaptureJob(frames, warmup, gcCallstacks, luaProbe, luaDeepHook, deepProfile, invokeMethod);
                        AgentResponseEnvelope resp = OkResponse(cmd, job);
                        resp.Status = job.Status;
                        resp.JobId = job.JobId;
                        return resp;
                    }

                    case "capture_interactive_start":
                    {
                        float spikeMs = GetFloatParam(p, "spikeMsThreshold", 33.3f, 10f, 1000f);
                        float spikeGc = GetFloatParam(p, "spikeGcThresholdKB", 64f, 8f, 102400f);
                        bool gcCallstacks = GetBoolParam(p, "enableGcCallstacks", true);
                        bool luaProbe = GetBoolParam(p, "enableLuaProbe", true);
                        bool luaDeepHook = GetBoolParam(p, "enableLuaDeepHook", false);
                        bool deepProfile = GetBoolParam(p, "enableDeepProfile", false);
                        AgentJobState job = StartInteractiveCaptureJob(spikeMs, spikeGc, gcCallstacks, luaProbe, luaDeepHook, deepProfile);
                        AgentResponseEnvelope resp = OkResponse(cmd, job);
                        resp.Status = job.Status;
                        resp.JobId = job.JobId;
                        return resp;
                    }

                    case "capture_interactive_mark":
                    {
                        string label = GetStringParam(p, "label", "AgentMark");
                        RuntimeProfilerCollector.AddInteractiveMark(label);
                        return OkResponse(cmd, new { marked = true, label = label });
                    }

                    case "capture_interactive_stop":
                    {
                        bool exitPlayMode = GetBoolParam(p, "exitPlayMode", true);
                        AgentJobState job = StopInteractiveCaptureJob(exitPlayMode);
                        AgentResponseEnvelope resp = OkResponse(cmd, job);
                        resp.Status = job.Status;
                        resp.JobId = job.JobId;
                        return resp;
                    }

                    case "capture_cancel":
                    {
                        CancelActiveCaptureJob();
                        return OkResponse(cmd, new { cancelled = true });
                    }

                    case "job_status":
                    {
                        string jobId = GetStringParam(p, "jobId", string.Empty);
                        if (string.IsNullOrEmpty(jobId))
                        {
                            jobId = SessionState.GetString(KeyActiveCaptureJobId, string.Empty);
                        }
                        if (string.IsNullOrEmpty(jobId))
                        {
                            return ErrorResponse(cmd, "Missing 'jobId' and no active capture job found.");
                        }
                        AgentJobState job = GetJob(jobId);
                        if (job == null)
                        {
                            return ErrorResponse(cmd, "Capture job not found: " + jobId);
                        }
                        AgentResponseEnvelope resp = OkResponse(cmd, job);
                        resp.Status = job.Status;
                        resp.JobId = job.JobId;
                        return resp;
                    }

                    default:
                        return ErrorResponse(
                            cmd,
                            "Unknown command '" + cmd + "'. Supported Unity RPC commands: status, refresh_assets, capture_static, capture_runtime, capture_interactive_start, capture_interactive_mark, capture_interactive_stop, capture_cancel, job_status.");
                }
            }
            catch (Exception ex)
            {
                return ErrorResponse(cmd, ex.Message);
            }
        }

        public static AgentStatusPayload GetStatus()
        {
            Scene active = SceneManager.GetActiveScene();
            List<string> loadedScenes = new List<string>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene s = SceneManager.GetSceneAt(i);
                if (s.isLoaded)
                {
                    loadedScenes.Add(string.IsNullOrEmpty(s.path) ? s.name : s.path);
                }
            }

            PerfSnapshotPayload latestSnap = SnapshotStore.LoadLast();
            PerfAgentSettings settings = PerfAgentSettings.LoadFromEditorPrefs();

            return new AgentStatusPayload
            {
                UnityVersion = Application.unityVersion,
                RenderPipeline = UnityVersionCompat.DetectRenderPipelineName(),
                ProjectRoot = PerfStoragePaths.ProjectRoot,
                ActiveScenePath = string.IsNullOrEmpty(active.path) ? active.name : active.path,
                LoadedScenes = loadedScenes,
                IsPlaying = EditorApplication.isPlaying,
                IsCompiling = EditorApplication.isCompiling,
                ScriptCompilationFailed = EditorUtility.scriptCompilationFailed,
                CompileErrors = GetRecentCompileErrors(),
                IsCapturing = RuntimeProfilerCollector.IsCapturing,
                ActiveCaptureMode = RuntimeProfilerCollector.IsCapturing ? RuntimeProfilerCollector.ActiveMode.ToString() : string.Empty,
                SampledFrames = RuntimeProfilerCollector.SampledFrames,
                TargetFrames = RuntimeProfilerCollector.TargetFrames,
                CapturedSpikeCount = RuntimeProfilerCollector.CapturedSpikeCount,
                HasLatestSnapshot = latestSnap != null,
                LatestSnapshotId = latestSnap != null && latestSnap.Meta != null ? latestSnap.Meta.SnapshotId : string.Empty,
                LatestSnapshotCaptureMode = latestSnap != null && latestSnap.Meta != null ? latestSnap.Meta.CaptureMode : string.Empty,
                LuaProbeAvailable = LuaRuntimeProbeClient.IsProbeAvailable,
                LuaProbeFramework = LuaRuntimeProbeClient.AttachedFrameworkName,
                LuaDeepHookEnabled = settings.EnableLuaDeepHook,
                BridgeRunning = AgentBridgeServer.IsRunning,
                BridgeUrl = AgentBridgeServer.IsRunning ? AgentBridgeServer.BaseUrl : string.Empty,
                BridgePort = AgentBridgeServer.IsRunning ? AgentBridgeServer.Port : 0,
                Pid = Process.GetCurrentProcess().Id
            };
        }

        public static AgentRefreshAssetsPayload RefreshAssets()
        {
            if (EditorApplication.isPlaying)
            {
                throw new InvalidOperationException("Cannot refresh assets while Unity is in PlayMode.");
            }
            if (RuntimeProfilerCollector.IsCapturing)
            {
                throw new InvalidOperationException("Cannot refresh assets while a runtime capture is in progress.");
            }

            AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
            return new AgentRefreshAssetsPayload
            {
                Refreshed = true,
                IsCompiling = EditorApplication.isCompiling,
                ScriptCompilationFailed = EditorUtility.scriptCompilationFailed,
                CompileErrors = GetRecentCompileErrors()
            };
        }

        public static AgentSnapshotSummary CaptureStaticSnapshot(bool save = true)
        {
            string savedPath = string.Empty;
            PerfSnapshotPayload payload = save
                ? SnapshotAggregator.CaptureStaticOnlyAndSave(out savedPath)
                : SnapshotAggregator.BuildStaticSnapshot();
            return BuildSnapshotSummary(payload, savedPath);
        }

        public static AgentJobState StartRuntimeCaptureJob(
            int sampleFrames = 120,
            int warmupFrames = 30,
            bool enableGcCallstacks = true,
            bool enableLuaProbe = true,
            bool enableLuaDeepHook = false,
            bool enableDeepProfile = false,
            string invokeMethod = "")
        {
            if (RuntimeProfilerCollector.IsCapturing)
            {
                throw new InvalidOperationException("A runtime capture session is already in progress. Call 'capture_cancel' or wait for it to finish.");
            }
            if (!EditorApplication.isPlaying && EditorUtility.scriptCompilationFailed)
            {
                throw new InvalidOperationException("Cannot start PlayMode capture while script compilation errors exist.");
            }
            if (!string.IsNullOrEmpty(invokeMethod) && !RuntimeCaptureHelpers.IsInvokeAllowedByEnvironment())
            {
                throw new UnauthorizedAccessException(
                    "Executing '--invoke' is disabled by default for safety. Set environment variable UPC_ALLOW_INVOKE=1 " +
                    "(or pass --allow-invoke alongside --invoke in headless batchmode CLI) to explicitly permit invoking static methods.");
            }

            AgentJobState job = CreateJob("capture_runtime", Math.Max(30, sampleFrames), "Starting PlayMode runtime capture.");
            SessionState.SetString(KeyActiveCaptureJobId, job.JobId);
            SaveJob(job);

            bool started = RuntimeProfilerCollector.StartAutoCapture(
                sampleFrames,
                warmupFrames,
                enableGcCallstacks,
                ephemeralCapture: false,
                enableLuaProbe: enableLuaProbe,
                enableLuaDeepHook: enableLuaDeepHook,
                enableDeepProfile: enableDeepProfile,
                invokeMethod: invokeMethod);

            if (!started)
            {
                SessionState.SetString(KeyActiveCaptureJobId, string.Empty);
                job.Status = "failed";
                job.Error = "RuntimeProfilerCollector.StartAutoCapture returned false.";
                job.UpdatedAtUtc = DateTime.UtcNow.ToString("o");
                job.CompletedAtUtc = job.UpdatedAtUtc;
                SaveJob(job);
            }
            return job;
        }

        public static AgentJobState StartInteractiveCaptureJob(
            float spikeMsThreshold = 33.3f,
            float spikeGcThresholdKB = 64f,
            bool enableGcCallstacks = true,
            bool enableLuaProbe = true,
            bool enableLuaDeepHook = false,
            bool enableDeepProfile = false)
        {
            if (RuntimeProfilerCollector.IsCapturing)
            {
                throw new InvalidOperationException("A runtime capture session is already in progress.");
            }
            if (!EditorApplication.isPlaying && EditorUtility.scriptCompilationFailed)
            {
                throw new InvalidOperationException("Cannot start interactive capture while script compilation errors exist.");
            }

            AgentJobState job = CreateJob("capture_interactive", 0, "Interactive spike recording active.");
            SessionState.SetString(KeyActiveCaptureJobId, job.JobId);
            SaveJob(job);

            bool started = RuntimeProfilerCollector.StartInteractiveRecording(
                spikeMsThreshold,
                spikeGcThresholdKB,
                enableGcCallstacks,
                ephemeralCapture: false,
                enableLuaProbe: enableLuaProbe,
                enableLuaDeepHook: enableLuaDeepHook,
                enableDeepProfile: enableDeepProfile);

            if (!started)
            {
                SessionState.SetString(KeyActiveCaptureJobId, string.Empty);
                job.Status = "failed";
                job.Error = "RuntimeProfilerCollector.StartInteractiveRecording returned false.";
                job.UpdatedAtUtc = DateTime.UtcNow.ToString("o");
                job.CompletedAtUtc = job.UpdatedAtUtc;
                SaveJob(job);
            }
            return job;
        }

        public static AgentJobState StopInteractiveCaptureJob(bool exitPlayMode = true)
        {
            string activeJobId = SessionState.GetString(KeyActiveCaptureJobId, string.Empty);
            AgentJobState job = !string.IsNullOrEmpty(activeJobId)
                ? LoadJob(activeJobId)
                : CreateJob("capture_interactive", 0, "Finalizing interactive capture.");
            if (job == null)
            {
                job = CreateJob("capture_interactive", 0, "Finalizing interactive capture.");
                SessionState.SetString(KeyActiveCaptureJobId, job.JobId);
            }

            job.Message = "Stopping interactive recording and finalizing snapshot.";
            job.UpdatedAtUtc = DateTime.UtcNow.ToString("o");
            SaveJob(job);

            RuntimeProfilerCollector.StopInteractiveRecording(exitPlayMode);
            return GetJob(job.JobId) ?? job;
        }

        public static void CancelActiveCaptureJob()
        {
            string activeJobId = SessionState.GetString(KeyActiveCaptureJobId, string.Empty);
            SessionState.SetString(KeyActiveCaptureJobId, string.Empty);
            RuntimeProfilerCollector.CancelCapture();

            if (!string.IsNullOrEmpty(activeJobId))
            {
                AgentJobState job = LoadJob(activeJobId);
                if (job != null && string.Equals(job.Status, "running", StringComparison.OrdinalIgnoreCase))
                {
                    job.Status = "cancelled";
                    job.Message = "Capture cancelled by caller.";
                    job.UpdatedAtUtc = DateTime.UtcNow.ToString("o");
                    job.CompletedAtUtc = job.UpdatedAtUtc;
                    SaveJob(job);
                }
            }
        }

        public static AgentJobState GetJob(string jobId)
        {
            AgentJobState job = LoadJob(jobId);
            if (job == null) return null;

            if (string.Equals(job.Status, "running", StringComparison.OrdinalIgnoreCase) &&
                RuntimeProfilerCollector.IsCapturing)
            {
                job.SampledFrames = RuntimeProfilerCollector.SampledFrames;
                job.TargetFrames = RuntimeProfilerCollector.TargetFrames;
                job.ElapsedSeconds = RuntimeProfilerCollector.ElapsedSeconds;
                job.CapturedSpikeCount = RuntimeProfilerCollector.CapturedSpikeCount;
                job.UpdatedAtUtc = DateTime.UtcNow.ToString("o");
            }
            return job;
        }

        public static AgentSnapshotSummary BuildSnapshotSummary(PerfSnapshotPayload snapshot, string snapshotPath = "")
        {
            if (snapshot == null) throw new ArgumentNullException("snapshot");

            bool hasLuaTelemetry = snapshot.Runtime != null &&
                                   (snapshot.Runtime.LuaBridgeAvgMs.HasValue || snapshot.Runtime.LuaMemoryAvgKB.HasValue);

            List<HotspotSample> topCpu = new List<HotspotSample>();
            if (snapshot.TopCpuHotspots != null)
            {
                int n = Math.Min(SummaryHotspotPreviewLimit, snapshot.TopCpuHotspots.Count);
                for (int i = 0; i < n; i++) topCpu.Add(snapshot.TopCpuHotspots[i]);
            }

            List<HotspotSample> topGc = new List<HotspotSample>();
            if (snapshot.TopGcHotspots != null)
            {
                int n = Math.Min(SummaryHotspotPreviewLimit, snapshot.TopGcHotspots.Count);
                for (int i = 0; i < n; i++) topGc.Add(snapshot.TopGcHotspots[i]);
            }

            List<RuntimeErrorEntry> topErrors = new List<RuntimeErrorEntry>();
            if (snapshot.RuntimeErrors != null)
            {
                int n = Math.Min(SummaryHotspotPreviewLimit, snapshot.RuntimeErrors.Count);
                for (int i = 0; i < n; i++) topErrors.Add(snapshot.RuntimeErrors[i]);
            }

            List<RuntimeMemoryAssetEntry> topMem = new List<RuntimeMemoryAssetEntry>();
            if (snapshot.TopRuntimeMemoryAssets != null)
            {
                int n = Math.Min(SummaryHotspotPreviewLimit, snapshot.TopRuntimeMemoryAssets.Count);
                for (int i = 0; i < n; i++) topMem.Add(snapshot.TopRuntimeMemoryAssets[i]);
            }

            List<string> scripts = new List<string>();
            if (snapshot.SceneScriptPaths != null)
            {
                int n = Math.Min(SummaryScriptPreviewLimit, snapshot.SceneScriptPaths.Count);
                for (int i = 0; i < n; i++) scripts.Add(snapshot.SceneScriptPaths[i]);
            }

            return new AgentSnapshotSummary
            {
                SnapshotId = snapshot.Meta != null ? snapshot.Meta.SnapshotId : string.Empty,
                SnapshotPath = snapshotPath ?? string.Empty,
                CaptureMode = snapshot.Meta != null ? snapshot.Meta.CaptureMode : string.Empty,
                CapturedAtUtc = snapshot.Meta != null ? snapshot.Meta.CapturedAtUtc : string.Empty,
                UnityVersion = snapshot.Meta != null ? snapshot.Meta.UnityVersion : string.Empty,
                RenderPipeline = snapshot.Meta != null ? snapshot.Meta.RenderPipeline : string.Empty,
                GraphicsDeviceType = snapshot.Meta != null ? snapshot.Meta.GraphicsDeviceType : string.Empty,
                IsBatchMode = snapshot.Meta != null && snapshot.Meta.IsBatchMode,
                ActiveScenePath = snapshot.Meta != null ? snapshot.Meta.ActiveScenePath : string.Empty,
                SampledFrames = snapshot.Meta != null ? snapshot.Meta.SampledFrames : 0,
                DurationSeconds = snapshot.Meta != null ? snapshot.Meta.DurationSeconds : 0f,
                SpikeCount = snapshot.SpikeEvents != null ? snapshot.SpikeEvents.Count : 0,
                LuaFrameworkHint = snapshot.Meta != null ? snapshot.Meta.LuaFrameworkHint : "None",
                LuaHookEnabled = snapshot.Meta != null && snapshot.Meta.LuaHookEnabled,
                HasLuaRuntimeTelemetry = hasLuaTelemetry,
                Notes = snapshot.Meta != null && snapshot.Meta.Notes != null ? new List<string>(snapshot.Meta.Notes) : new List<string>(),
                Runtime = snapshot.Runtime ?? new RuntimeMetrics(),
                TopCpuHotspots = topCpu,
                TopGcHotspots = topGc,
                RuntimeErrorCount = snapshot.RuntimeErrors != null ? snapshot.RuntimeErrors.Count : 0,
                RuntimeErrors = topErrors,
                TopRuntimeMemoryAssets = topMem,
                StaticCounts = new AgentStaticCounts
                {
                    TotalCanvasCount = snapshot.UiSummary != null ? snapshot.UiSummary.TotalCanvasCount : 0,
                    TotalGraphicCount = snapshot.UiSummary != null ? snapshot.UiSummary.TotalGraphicCount : 0,
                    RedundantRaycastTargets = snapshot.UiSummary != null ? snapshot.UiSummary.TotalRedundantRaycastTargets : 0,
                    CanvasRisks = snapshot.UiSummary != null && snapshot.UiSummary.CanvasRisks != null ? snapshot.UiSummary.CanvasRisks.Count : 0,
                    NestedLayouts = snapshot.UiSummary != null && snapshot.UiSummary.NestedLayoutPaths != null ? snapshot.UiSummary.NestedLayoutPaths.Count : 0,
                    TotalMeshRenderers = snapshot.RenderBatching != null ? snapshot.RenderBatching.TotalMeshRenderers : 0,
                    NonStaticCandidates = snapshot.RenderBatching != null ? snapshot.RenderBatching.NonStaticCandidateCount : 0,
                    InstancingOpportunities = snapshot.RenderBatching != null && snapshot.RenderBatching.InstancingOpportunities != null ? snapshot.RenderBatching.InstancingOpportunities.Count : 0,
                    MaterialInstanceLeaks = snapshot.RenderBatching != null && snapshot.RenderBatching.SuspectedMaterialInstanceLeaks != null ? snapshot.RenderBatching.SuspectedMaterialInstanceLeaks.Count : 0,
                    AssetFindings = snapshot.AssetFindings != null ? snapshot.AssetFindings.Count : 0,
                    SceneScriptCount = snapshot.SceneScriptPaths != null ? snapshot.SceneScriptPaths.Count : 0,
                    RuntimeLuaHotspotCount = snapshot.RuntimeLuaHotspots != null ? snapshot.RuntimeLuaHotspots.Count : 0
                },
                SceneScriptPaths = scripts
            };
        }

        private static void HandleRuntimeSnapshotCompleted(PerfSnapshotPayload payload, string savedPath)
        {
            string activeJobId = SessionState.GetString(KeyActiveCaptureJobId, string.Empty);
            if (string.IsNullOrEmpty(activeJobId))
            {
                return;
            }

            SessionState.SetString(KeyActiveCaptureJobId, string.Empty);
            AgentJobState job = LoadJob(activeJobId) ?? CreateJob("capture_runtime", 0, string.Empty);
            job.JobId = activeJobId;
            job.Status = "completed";
            job.UpdatedAtUtc = DateTime.UtcNow.ToString("o");
            job.CompletedAtUtc = job.UpdatedAtUtc;
            job.SnapshotId = payload != null && payload.Meta != null ? payload.Meta.SnapshotId : string.Empty;
            job.SnapshotPath = savedPath ?? string.Empty;
            job.SampledFrames = payload != null && payload.Meta != null ? payload.Meta.SampledFrames : 0;
            job.ElapsedSeconds = payload != null && payload.Meta != null ? payload.Meta.DurationSeconds : 0f;
            job.CapturedSpikeCount = payload != null && payload.SpikeEvents != null ? payload.SpikeEvents.Count : 0;
            job.Message = "Runtime snapshot captured successfully.";

            if (payload != null)
            {
                try
                {
                    job.Summary = BuildSnapshotSummary(payload, savedPath);
                }
                catch (Exception ex)
                {
                    job.Error = "Snapshot saved, but summary generation failed: " + ex.Message;
                }
            }

            SaveJob(job);

            Action<AgentJobState> handler = OnCaptureJobFinalized;
            if (handler != null)
            {
                handler(job);
            }
        }

        private static void HandleRuntimeSnapshotFailed(string errorMessage)
        {
            string activeJobId = SessionState.GetString(KeyActiveCaptureJobId, string.Empty);
            if (string.IsNullOrEmpty(activeJobId))
            {
                return;
            }

            SessionState.SetString(KeyActiveCaptureJobId, string.Empty);
            AgentJobState job = LoadJob(activeJobId) ?? CreateJob("capture_runtime", 0, string.Empty);
            job.JobId = activeJobId;
            job.Status = "failed";
            job.UpdatedAtUtc = DateTime.UtcNow.ToString("o");
            job.CompletedAtUtc = job.UpdatedAtUtc;
            job.Error = string.IsNullOrEmpty(errorMessage) ? "Runtime capture finalization failed." : errorMessage;
            job.Message = "Runtime capture failed.";
            SaveJob(job);

            Action<AgentJobState> handler = OnCaptureJobFinalized;
            if (handler != null)
            {
                handler(job);
            }
        }

        private static void TryOpenTargetSceneIfRequested(string scenePath)
        {
            if (string.IsNullOrEmpty(scenePath))
            {
                return;
            }

            string normalized = scenePath.Trim().Replace('\\', '/');
            if (normalized.Contains("..") || !normalized.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ||
                !normalized.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Invalid scenePath '" + scenePath + "'. Must be a project-relative Assets/.../*.unity path without '..'.");
            }

            string fullPath = Path.GetFullPath(Path.Combine(PerfStoragePaths.ProjectRoot, normalized));
            string assetsRoot = Path.GetFullPath(Path.Combine(PerfStoragePaths.ProjectRoot, "Assets"));
            if (!fullPath.StartsWith(assetsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
            {
                throw new FileNotFoundException("Target scene not found: " + normalized);
            }

            Scene active = SceneManager.GetActiveScene();
            if (!string.IsNullOrEmpty(active.path) &&
                string.Equals(active.path.Replace('\\', '/'), normalized, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (EditorApplication.isPlaying)
            {
                throw new InvalidOperationException("Cannot switch scene while Unity is in PlayMode.");
            }
            if (RuntimeProfilerCollector.IsCapturing)
            {
                throw new InvalidOperationException("Cannot switch scene while a runtime capture is in progress.");
            }

            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene loaded = SceneManager.GetSceneAt(i);
                if (loaded.isLoaded && loaded.isDirty)
                {
                    throw new InvalidOperationException(
                        "Cannot switch scene to '" + normalized + "' because currently loaded scene '" +
                        (string.IsNullOrEmpty(loaded.path) ? loaded.name : loaded.path) + "' has unsaved changes.");
                }
            }

            EditorSceneManager.OpenScene(normalized, OpenSceneMode.Single);
        }

        private static AgentJobState CreateJob(string command, int targetFrames, string message)
        {
            string now = DateTime.UtcNow.ToString("o");
            string suffix = Guid.NewGuid().ToString("N").Substring(0, 6);
            return new AgentJobState
            {
                JobId = "job_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss") + "_" + suffix,
                Command = command,
                Status = "running",
                StartedAtUtc = now,
                UpdatedAtUtc = now,
                Message = message,
                TargetFrames = targetFrames
            };
        }

        private static string GetJobFilePath(string jobId)
        {
            if (string.IsNullOrEmpty(jobId) || jobId.Contains("..") || jobId.Contains("/") || jobId.Contains("\\"))
            {
                return string.Empty;
            }
            PerfStoragePaths.EnsureDirectory(PerfStoragePaths.AgentBridgeJobsDir);
            return Path.Combine(PerfStoragePaths.AgentBridgeJobsDir, jobId + ".json");
        }

        private static void SaveJob(AgentJobState job)
        {
            if (job == null || string.IsNullOrEmpty(job.JobId)) return;
            string path = GetJobFilePath(job.JobId);
            if (string.IsNullOrEmpty(path)) return;
            SnapshotStore.WriteFileAtomically(path, JsonConvert.SerializeObject(job, Formatting.Indented));
        }

        private static AgentJobState LoadJob(string jobId)
        {
            string path = GetJobFilePath(jobId);
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try
            {
                return JsonConvert.DeserializeObject<AgentJobState>(File.ReadAllText(path, Encoding.UTF8));
            }
            catch
            {
                return null;
            }
        }

        private static void HandleCompilationStarted(object context)
        {
            lock (CompileErrorsLock)
            {
                LatestCompileErrors.Clear();
                PersistCompileErrorsLocked();
            }
        }

        private static void HandleAssemblyCompilationFinished(string assemblyPath, CompilerMessage[] messages)
        {
            if (messages == null || messages.Length == 0) return;
            lock (CompileErrorsLock)
            {
                for (int i = 0; i < messages.Length && LatestCompileErrors.Count < MaxStoredCompileErrors; i++)
                {
                    CompilerMessage msg = messages[i];
                    if (msg.type != CompilerMessageType.Error) continue;
                    string formatted = string.IsNullOrEmpty(msg.file)
                        ? msg.message
                        : string.Format("{0}({1},{2}): {3}", msg.file, msg.line, msg.column, msg.message);
                    if (!LatestCompileErrors.Contains(formatted))
                    {
                        LatestCompileErrors.Add(formatted);
                    }
                }
                PersistCompileErrorsLocked();
            }
        }

        private static void PersistCompileErrorsLocked()
        {
            try
            {
                SessionState.SetString(KeyCompileErrorsJson, JsonConvert.SerializeObject(LatestCompileErrors, Formatting.None));
            }
            catch
            {
                // Best-effort only.
            }
        }

        private static void LoadPersistedCompileErrors()
        {
            lock (CompileErrorsLock)
            {
                LatestCompileErrors.Clear();
                string raw = SessionState.GetString(KeyCompileErrorsJson, string.Empty);
                if (string.IsNullOrEmpty(raw)) return;
                try
                {
                    List<string> parsed = JsonConvert.DeserializeObject<List<string>>(raw);
                    if (parsed != null) LatestCompileErrors.AddRange(parsed);
                }
                catch
                {
                    // Ignore corrupted SessionState.
                }
            }
        }

        public static List<string> GetRecentCompileErrors()
        {
            lock (CompileErrorsLock)
            {
                return new List<string>(LatestCompileErrors);
            }
        }

        private static AgentResponseEnvelope OkResponse(string command, object data)
        {
            return new AgentResponseEnvelope
            {
                Ok = true,
                Command = command,
                Status = "completed",
                Data = data
            };
        }

        private static AgentResponseEnvelope ErrorResponse(string command, string error)
        {
            return new AgentResponseEnvelope
            {
                Ok = false,
                Command = command,
                Status = "failed",
                Error = error ?? "Unknown error."
            };
        }

        private static string GetStringParam(JObject obj, string name, string defaultVal)
        {
            JToken tok = obj != null ? obj[name] : null;
            if (tok == null || tok.Type == JTokenType.Null) return defaultVal;
            return tok.Value<string>() ?? defaultVal;
        }

        private static bool GetBoolParam(JObject obj, string name, bool defaultVal)
        {
            JToken tok = obj != null ? obj[name] : null;
            if (tok == null || tok.Type == JTokenType.Null) return defaultVal;
            if (tok.Type == JTokenType.Boolean) return tok.Value<bool>();
            bool parsed;
            return bool.TryParse(tok.ToString(), out parsed) ? parsed : defaultVal;
        }

        private static int GetIntParam(JObject obj, string name, int defaultVal, int minVal, int maxVal)
        {
            JToken tok = obj != null ? obj[name] : null;
            int val = defaultVal;
            if (tok != null && tok.Type != JTokenType.Null)
            {
                if (tok.Type == JTokenType.Integer) val = tok.Value<int>();
                else int.TryParse(tok.ToString(), out val);
            }
            return Math.Max(minVal, Math.Min(maxVal, val));
        }

        private static float GetFloatParam(JObject obj, string name, float defaultVal, float minVal, float maxVal)
        {
            JToken tok = obj != null ? obj[name] : null;
            float val = defaultVal;
            if (tok != null && tok.Type != JTokenType.Null)
            {
                if (tok.Type == JTokenType.Float || tok.Type == JTokenType.Integer) val = tok.Value<float>();
                else float.TryParse(tok.ToString(), out val);
            }
            return Math.Max(minVal, Math.Min(maxVal, val));
        }
    }
}
