using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YounShin.UnityProfilerCli.Editor.Core.Models;

namespace YounShin.UnityProfilerCli.Editor.AgentApi
{
    [Serializable]
    public class AgentCommandEnvelope
    {
        [JsonProperty("command")]
        public string Command = string.Empty;

        [JsonProperty("params")]
        public JObject Params = new JObject();
    }

    [Serializable]
    public class AgentResponseEnvelope
    {
        [JsonProperty("ok")]
        public bool Ok;

        [JsonProperty("apiVersion")]
        public string ApiVersion = "2.0";

        [JsonProperty("command")]
        public string Command = string.Empty;

        [JsonProperty("status")]
        public string Status = "completed";

        [JsonProperty("jobId")]
        public string JobId = string.Empty;

        [JsonProperty("error")]
        public string Error = string.Empty;

        [JsonProperty("data")]
        public object Data;
    }

    [Serializable]
    public class AgentBridgeDiscoveryInfo
    {
        [JsonProperty("protocolVersion")]
        public string ProtocolVersion = "2.0";

        [JsonProperty("projectRoot")]
        public string ProjectRoot = string.Empty;

        [JsonProperty("unityVersion")]
        public string UnityVersion = string.Empty;

        [JsonProperty("pid")]
        public int Pid;

        [JsonProperty("host")]
        public string Host = "127.0.0.1";

        [JsonProperty("port")]
        public int Port;

        [JsonProperty("url")]
        public string Url = string.Empty;

        [JsonProperty("token")]
        public string Token = string.Empty;

        [JsonProperty("startedAtUtc")]
        public string StartedAtUtc = string.Empty;

        [JsonProperty("updatedAtUtc")]
        public string UpdatedAtUtc = string.Empty;
    }

    [Serializable]
    public class AgentStatusPayload
    {
        [JsonProperty("protocolVersion")]
        public string ProtocolVersion = "2.0";

        [JsonProperty("unityVersion")]
        public string UnityVersion = string.Empty;

        [JsonProperty("renderPipeline")]
        public string RenderPipeline = string.Empty;

        [JsonProperty("projectRoot")]
        public string ProjectRoot = string.Empty;

        [JsonProperty("activeScenePath")]
        public string ActiveScenePath = string.Empty;

        [JsonProperty("loadedScenes")]
        public List<string> LoadedScenes = new List<string>();

        [JsonProperty("isPlaying")]
        public bool IsPlaying;

        [JsonProperty("isCompiling")]
        public bool IsCompiling;

        [JsonProperty("scriptCompilationFailed")]
        public bool ScriptCompilationFailed;

        [JsonProperty("compileErrors")]
        public List<string> CompileErrors = new List<string>();

        [JsonProperty("isCapturing")]
        public bool IsCapturing;

        [JsonProperty("activeCaptureMode")]
        public string ActiveCaptureMode = string.Empty;

        [JsonProperty("sampledFrames")]
        public int SampledFrames;

        [JsonProperty("targetFrames")]
        public int TargetFrames;

        [JsonProperty("capturedSpikeCount")]
        public int CapturedSpikeCount;

        [JsonProperty("hasLatestSnapshot")]
        public bool HasLatestSnapshot;

        [JsonProperty("latestSnapshotId")]
        public string LatestSnapshotId = string.Empty;

        [JsonProperty("latestSnapshotCaptureMode")]
        public string LatestSnapshotCaptureMode = string.Empty;

        [JsonProperty("luaProbeAvailable")]
        public bool LuaProbeAvailable;

        [JsonProperty("luaProbeFramework")]
        public string LuaProbeFramework = "None";

        [JsonProperty("luaDeepHookEnabled")]
        public bool LuaDeepHookEnabled;

        [JsonProperty("bridgeRunning")]
        public bool BridgeRunning;

        [JsonProperty("bridgeUrl")]
        public string BridgeUrl = string.Empty;

        [JsonProperty("bridgePort")]
        public int BridgePort;

        [JsonProperty("pid")]
        public int Pid;
    }

    [Serializable]
    public class AgentRefreshAssetsPayload
    {
        [JsonProperty("refreshed")]
        public bool Refreshed;

        [JsonProperty("isCompiling")]
        public bool IsCompiling;

        [JsonProperty("scriptCompilationFailed")]
        public bool ScriptCompilationFailed;

        [JsonProperty("compileErrors")]
        public List<string> CompileErrors = new List<string>();
    }

    [Serializable]
    public class AgentStaticCounts
    {
        [JsonProperty("totalCanvasCount")]
        public int TotalCanvasCount;

        [JsonProperty("totalGraphicCount")]
        public int TotalGraphicCount;

        [JsonProperty("redundantRaycastTargets")]
        public int RedundantRaycastTargets;

        [JsonProperty("canvasRisks")]
        public int CanvasRisks;

        [JsonProperty("nestedLayouts")]
        public int NestedLayouts;

        [JsonProperty("totalMeshRenderers")]
        public int TotalMeshRenderers;

        [JsonProperty("nonStaticCandidates")]
        public int NonStaticCandidates;

        [JsonProperty("instancingOpportunities")]
        public int InstancingOpportunities;

        [JsonProperty("materialInstanceLeaks")]
        public int MaterialInstanceLeaks;

        [JsonProperty("assetFindings")]
        public int AssetFindings;

        [JsonProperty("sceneScriptCount")]
        public int SceneScriptCount;

        [JsonProperty("runtimeLuaHotspotCount")]
        public int RuntimeLuaHotspotCount;
    }

    /// <summary>
    /// Objective compact summary returned immediately after capture_static / capture_runtime / capture_interactive_stop.
    /// Contains zero diagnosis verdicts or routing decisions; full persisted telemetry lives at SnapshotPath and via get_slice.
    /// </summary>
    [Serializable]
    public class AgentSnapshotSummary
    {
        [JsonProperty("snapshotId")]
        public string SnapshotId = string.Empty;

        [JsonProperty("snapshotPath")]
        public string SnapshotPath = string.Empty;

        [JsonProperty("captureMode")]
        public string CaptureMode = string.Empty;

        [JsonProperty("capturedAtUtc")]
        public string CapturedAtUtc = string.Empty;

        [JsonProperty("unityVersion")]
        public string UnityVersion = string.Empty;

        [JsonProperty("renderPipeline")]
        public string RenderPipeline = string.Empty;

        [JsonProperty("graphicsDeviceType")]
        public string GraphicsDeviceType = string.Empty;

        [JsonProperty("isBatchMode")]
        public bool IsBatchMode;

        [JsonProperty("activeScenePath")]
        public string ActiveScenePath = string.Empty;

        [JsonProperty("sampledFrames")]
        public int SampledFrames;

        [JsonProperty("durationSeconds")]
        public float DurationSeconds;

        [JsonProperty("spikeCount")]
        public int SpikeCount;

        [JsonProperty("luaFrameworkHint")]
        public string LuaFrameworkHint = "None";

        [JsonProperty("luaHookEnabled")]
        public bool LuaHookEnabled;

        [JsonProperty("hasLuaRuntimeTelemetry")]
        public bool HasLuaRuntimeTelemetry;

        [JsonProperty("notes")]
        public List<string> Notes = new List<string>();

        [JsonProperty("runtime")]
        public RuntimeMetrics Runtime = new RuntimeMetrics();

        [JsonProperty("topCpuHotspots")]
        public List<HotspotSample> TopCpuHotspots = new List<HotspotSample>();

        [JsonProperty("topGcHotspots")]
        public List<HotspotSample> TopGcHotspots = new List<HotspotSample>();

        [JsonProperty("runtimeErrorCount")]
        public int RuntimeErrorCount;

        [JsonProperty("runtimeErrors")]
        public List<RuntimeErrorEntry> RuntimeErrors = new List<RuntimeErrorEntry>();

        [JsonProperty("topRuntimeMemoryAssets")]
        public List<RuntimeMemoryAssetEntry> TopRuntimeMemoryAssets = new List<RuntimeMemoryAssetEntry>();

        [JsonProperty("staticCounts")]
        public AgentStaticCounts StaticCounts = new AgentStaticCounts();

        [JsonProperty("sceneScriptPaths")]
        public List<string> SceneScriptPaths = new List<string>();
    }

    [Serializable]
    public class AgentJobState
    {
        [JsonProperty("jobId")]
        public string JobId = string.Empty;

        [JsonProperty("command")]
        public string Command = string.Empty;

        [JsonProperty("status")]
        public string Status = "running";

        [JsonProperty("startedAtUtc")]
        public string StartedAtUtc = string.Empty;

        [JsonProperty("updatedAtUtc")]
        public string UpdatedAtUtc = string.Empty;

        [JsonProperty("completedAtUtc")]
        public string CompletedAtUtc = string.Empty;

        [JsonProperty("message")]
        public string Message = string.Empty;

        [JsonProperty("error")]
        public string Error = string.Empty;

        [JsonProperty("sampledFrames")]
        public int SampledFrames;

        [JsonProperty("targetFrames")]
        public int TargetFrames;

        [JsonProperty("elapsedSeconds")]
        public float ElapsedSeconds;

        [JsonProperty("capturedSpikeCount")]
        public int CapturedSpikeCount;

        [JsonProperty("snapshotId")]
        public string SnapshotId = string.Empty;

        [JsonProperty("snapshotPath")]
        public string SnapshotPath = string.Empty;

        [JsonProperty("summary")]
        public AgentSnapshotSummary Summary;
    }
}
