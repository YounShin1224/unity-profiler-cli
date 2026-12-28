using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace YounShin.UnityProfilerCli.Editor.Core.Models
{
    public enum CaptureMode
    {
        StaticOnly = 0,
        AutoFixedWindow = 1,
        InteractiveSpike = 2
    }

    /// <summary>
    /// Complete persisted telemetry snapshot (Schema v3.1): objective runtime profiler telemetry,
    /// spike events, runtime Console errors/exceptions, top runtime loaded memory assets,
    /// scene UI/batching introspection, imported asset findings, mounted scene scripts, and Lua VM runtime hotspots.
    /// </summary>
    [Serializable]
    public class PerfSnapshotPayload
    {
        [JsonProperty("schemaVersion")]
        public string SchemaVersion = "3.1";

        [JsonProperty("meta")]
        public SnapshotMetaInfo Meta = new SnapshotMetaInfo();

        [JsonProperty("runtime")]
        public RuntimeMetrics Runtime = new RuntimeMetrics();

        [JsonProperty("topCpuHotspots")]
        public List<HotspotSample> TopCpuHotspots = new List<HotspotSample>();

        [JsonProperty("topGcHotspots")]
        public List<HotspotSample> TopGcHotspots = new List<HotspotSample>();

        [JsonProperty("spikeEvents")]
        public List<SpikeEventSample> SpikeEvents = new List<SpikeEventSample>();

        [JsonProperty("frameTimeline")]
        public List<FrameTimelineSample> FrameTimeline = new List<FrameTimelineSample>();

        [JsonProperty("runtimeErrors")]
        public List<RuntimeErrorEntry> RuntimeErrors = new List<RuntimeErrorEntry>();

        [JsonProperty("topRuntimeMemoryAssets")]
        public List<RuntimeMemoryAssetEntry> TopRuntimeMemoryAssets = new List<RuntimeMemoryAssetEntry>();

        [JsonProperty("uiSummary")]
        public SceneUiSummary UiSummary = new SceneUiSummary();

        [JsonProperty("renderBatching")]
        public RenderBatchingSummary RenderBatching = new RenderBatchingSummary();

        [JsonProperty("assetFindings")]
        public List<AssetFinding> AssetFindings = new List<AssetFinding>();

        [JsonProperty("sceneScriptPaths")]
        public List<string> SceneScriptPaths = new List<string>();

        [JsonProperty("runtimeLuaHotspots")]
        public List<LuaRuntimeHotspotEntry> RuntimeLuaHotspots = new List<LuaRuntimeHotspotEntry>();

        [JsonProperty("movedObjectPaths")]
        public List<string> MovedObjectPaths = new List<string>();
    }

    [Serializable]
    public class SnapshotMetaInfo
    {
        [JsonProperty("snapshotId")]
        public string SnapshotId = string.Empty;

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

        [JsonProperty("captureMode")]
        public string CaptureMode = "StaticOnly";

        [JsonProperty("activeScenePath")]
        public string ActiveScenePath = string.Empty;

        [JsonProperty("loadedScenes")]
        public List<string> LoadedScenes = new List<string>();

        [JsonProperty("sampledFrames")]
        public int SampledFrames;

        [JsonProperty("warmupFramesSkipped")]
        public int WarmupFramesSkipped;

        [JsonProperty("durationSeconds")]
        public float DurationSeconds;

        [JsonProperty("sceneViewOpenDuringCapture")]
        public bool SceneViewOpenDuringCapture;

        [JsonProperty("deepProfileEnabled")]
        public bool DeepProfileEnabled;

        [JsonProperty("gcCallstacksEnabled")]
        public bool GcCallstacksEnabled;

        [JsonProperty("vSyncForcedOff")]
        public bool VSyncForcedOff;

        [JsonProperty("profilerBufferOverflowed")]
        public bool ProfilerBufferOverflowed;

        [JsonProperty("luaFrameworkHint")]
        public string LuaFrameworkHint = "None";

        [JsonProperty("luaHookEnabled")]
        public bool LuaHookEnabled;

        [JsonProperty("invokedMethod")]
        public string InvokedMethod = string.Empty;

        [JsonProperty("notes")]
        public List<string> Notes = new List<string>();
    }

    [Serializable]
    public class RuntimeMetrics
    {
        [JsonProperty("hasRuntimeData")]
        public bool HasRuntimeData;

        [JsonProperty("playerLoopAvgMs")]
        public float? PlayerLoopAvgMs;

        [JsonProperty("playerLoopMedianMs")]
        public float? PlayerLoopMedianMs;

        [JsonProperty("playerLoopP95Ms")]
        public float? PlayerLoopP95Ms;

        [JsonProperty("playerLoopMaxMs")]
        public float? PlayerLoopMaxMs;

        [JsonProperty("estimatedFpsFromMedian")]
        public float? EstimatedFpsFromMedian;

        [JsonProperty("gcAllocAvgKB")]
        public float? GcAllocAvgKB;

        [JsonProperty("gcAllocP95KB")]
        public float? GcAllocP95KB;

        [JsonProperty("gcAllocMaxKB")]
        public float? GcAllocMaxKB;

        [JsonProperty("batchesAvg")]
        public float? BatchesAvg;

        [JsonProperty("batchesMax")]
        public float? BatchesMax;

        [JsonProperty("setPassAvg")]
        public float? SetPassAvg;

        [JsonProperty("drawCallsAvg")]
        public float? DrawCallsAvg;

        [JsonProperty("trianglesAvg")]
        public float? TrianglesAvg;

        [JsonProperty("totalUsedMemoryMB")]
        public float? TotalUsedMemoryMB;

        [JsonProperty("textureMemoryMB")]
        public float? TextureMemoryMB;

        [JsonProperty("meshMemoryMB")]
        public float? MeshMemoryMB;

        [JsonProperty("luaBridgeAvgMs")]
        public float? LuaBridgeAvgMs;

        [JsonProperty("luaBridgeGcAvgKB")]
        public float? LuaBridgeGcAvgKB;

        [JsonProperty("luaMemoryAvgKB")]
        public float? LuaMemoryAvgKB;

        [JsonProperty("luaMemoryDeltaKBPerFrame")]
        public float? LuaMemoryDeltaKBPerFrame;
    }

    [Serializable]
    public class HotspotSample
    {
        [JsonProperty("name")]
        public string Name = string.Empty;

        [JsonProperty("path")]
        public string Path = string.Empty;

        [JsonProperty("selfMs")]
        public float SelfMs;

        [JsonProperty("totalMs")]
        public float TotalMs;

        [JsonProperty("gcKB")]
        public float GcKB;

        [JsonProperty("calls")]
        public int Calls;

        [JsonProperty("frameIndex")]
        public int FrameIndex;

        [JsonProperty("resolvedCallstack")]
        public string ResolvedCallstack = string.Empty;
    }

    [Serializable]
    public class RuntimeErrorEntry
    {
        [JsonProperty("logType")]
        public string LogType = string.Empty;

        [JsonProperty("message")]
        public string Message = string.Empty;

        [JsonProperty("stackTrace")]
        public string StackTrace = string.Empty;

        [JsonProperty("count")]
        public int Count;

        [JsonProperty("firstElapsedSeconds")]
        public float FirstElapsedSeconds;
    }

    [Serializable]
    public class RuntimeMemoryAssetEntry
    {
        [JsonProperty("name")]
        public string Name = string.Empty;

        [JsonProperty("assetPath")]
        public string AssetPath = string.Empty;

        [JsonProperty("assetType")]
        public string AssetType = string.Empty;

        [JsonProperty("detail")]
        public string Detail = string.Empty;

        [JsonProperty("memoryMB")]
        public float MemoryMB;
    }

    [Serializable]
    public class LuaRuntimeHotspotEntry
    {
        [JsonProperty("fileOrModuleHint")]
        public string FileOrModuleHint = string.Empty;

        [JsonProperty("functionName")]
        public string FunctionName = string.Empty;

        [JsonProperty("lineNumber")]
        public int LineNumber;

        [JsonProperty("detail")]
        public string Detail = string.Empty;
    }

    [Serializable]
    public class SpikeEventSample
    {
        [JsonProperty("frameIndex")]
        public int FrameIndex;

        [JsonProperty("elapsedSeconds")]
        public float ElapsedSeconds;

        [JsonProperty("playerLoopMs")]
        public float PlayerLoopMs;

        [JsonProperty("gcAllocKB")]
        public float GcAllocKB;

        [JsonProperty("triggerReason")]
        public string TriggerReason = string.Empty;

        [JsonProperty("actionContextTags")]
        public List<string> ActionContextTags = new List<string>();

        [JsonProperty("candidateCallbackMethods")]
        public List<string> CandidateCallbackMethods = new List<string>();

        [JsonProperty("topCpuSamples")]
        public List<HotspotSample> TopCpuSamples = new List<HotspotSample>();

        [JsonProperty("topGcSamples")]
        public List<HotspotSample> TopGcSamples = new List<HotspotSample>();
    }

    [Serializable]
    public class FrameTimelineSample
    {
        [JsonProperty("frameIndex")]
        public int FrameIndex;

        [JsonProperty("elapsedSeconds")]
        public float ElapsedSeconds;

        [JsonProperty("playerLoopMs")]
        public float PlayerLoopMs;

        [JsonProperty("gcAllocKB")]
        public float GcAllocKB;

        [JsonProperty("isSpike")]
        public bool IsSpike;
    }

    [Serializable]
    public class SceneUiSummary
    {
        [JsonProperty("totalCanvasCount")]
        public int TotalCanvasCount;

        [JsonProperty("totalGraphicCount")]
        public int TotalGraphicCount;

        [JsonProperty("totalRedundantRaycastTargets")]
        public int TotalRedundantRaycastTargets;

        [JsonProperty("canvasRisks")]
        public List<CanvasRiskItem> CanvasRisks = new List<CanvasRiskItem>();

        [JsonProperty("raycastGroups")]
        public List<RaycastRedundancyGroup> RaycastGroups = new List<RaycastRedundancyGroup>();

        [JsonProperty("nestedLayoutPaths")]
        public List<string> NestedLayoutPaths = new List<string>();
    }

    [Serializable]
    public class CanvasRiskItem
    {
        [JsonProperty("canvasPath")]
        public string CanvasPath = string.Empty;

        [JsonProperty("graphicCount")]
        public int GraphicCount;

        [JsonProperty("dynamicDriverCount")]
        public int DynamicDriverCount;

        [JsonProperty("dynamicDriverSamples")]
        public List<string> DynamicDriverSamples = new List<string>();
    }

    [Serializable]
    public class RaycastRedundancyGroup
    {
        [JsonProperty("canvasPath")]
        public string CanvasPath = string.Empty;

        [JsonProperty("redundantCount")]
        public int RedundantCount;

        [JsonProperty("suspectedBlockerCount")]
        public int SuspectedBlockerCount;

        [JsonProperty("sampleGraphicPaths")]
        public List<string> SampleGraphicPaths = new List<string>();

        [JsonProperty("suspectedBlockerPaths")]
        public List<string> SuspectedBlockerPaths = new List<string>();
    }

    [Serializable]
    public class RenderBatchingSummary
    {
        [JsonProperty("totalMeshRenderers")]
        public int TotalMeshRenderers;

        [JsonProperty("totalSkinnedMeshRenderers")]
        public int TotalSkinnedMeshRenderers;

        [JsonProperty("totalSpriteRenderers")]
        public int TotalSpriteRenderers;

        [JsonProperty("totalParticleSystems")]
        public int TotalParticleSystems;

        [JsonProperty("nonStaticCandidateCount")]
        public int NonStaticCandidateCount;

        [JsonProperty("nonStaticCandidateSamples")]
        public List<string> NonStaticCandidateSamples = new List<string>();

        [JsonProperty("instancingOpportunities")]
        public List<MaterialInstancingGroup> InstancingOpportunities = new List<MaterialInstancingGroup>();

        [JsonProperty("suspectedMaterialInstanceLeaks")]
        public List<string> SuspectedMaterialInstanceLeaks = new List<string>();
    }

    [Serializable]
    public class MaterialInstancingGroup
    {
        [JsonProperty("materialAssetPath")]
        public string MaterialAssetPath = string.Empty;

        [JsonProperty("materialName")]
        public string MaterialName = string.Empty;

        [JsonProperty("shaderName")]
        public string ShaderName = string.Empty;

        [JsonProperty("rendererCount")]
        public int RendererCount;

        [JsonProperty("instancingEnabled")]
        public bool InstancingEnabled;

        [JsonProperty("renderPipelineNote")]
        public string RenderPipelineNote = string.Empty;
    }

    [Serializable]
    public class AssetFinding
    {
        [JsonProperty("kind")]
        public string Kind = string.Empty;

        [JsonProperty("assetPath")]
        public string AssetPath = string.Empty;

        [JsonProperty("assetType")]
        public string AssetType = string.Empty;

        [JsonProperty("source")]
        public string Source = "SceneDependency";

        [JsonProperty("detail")]
        public string Detail = string.Empty;

        [JsonProperty("estimatedMemoryKB")]
        public long EstimatedMemoryKB;
    }
}
