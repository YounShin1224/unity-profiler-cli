using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using YounShin.UnityProfilerCli.Editor.Collectors.Lua;
using YounShin.UnityProfilerCli.Editor.Collectors.SpikeAttribution;
using YounShin.UnityProfilerCli.Editor.Config;
using YounShin.UnityProfilerCli.Editor.Core.Compat;
using YounShin.UnityProfilerCli.Editor.Core.Models;
using YounShin.UnityProfilerCli.Editor.Core.Storage;
using Unity.Profiling;
using UnityEditor;
using UnityEditor.Profiling;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace YounShin.UnityProfilerCli.Editor.Collectors
{
    /// <summary>
    /// PlayMode 与 EditMode 之间跨状态中转运行时采集结果的序列化传输载荷。
    /// 在退出 PlayMode 前持久化写入临时 JSON 文件，返回干净的 EditMode 后再由静态扫描器汇总成正式快照。
    /// </summary>
    [Serializable]
    internal class RuntimeCaptureTransfer
    {
        // 采集模式名称（AutoFixedWindow / InteractiveSpike），最终写入快照 Meta.CaptureMode。
        public string CaptureMode;
        // 已统计的有效采样帧数（不含预热帧）。
        public int SampledFrames;
        // 被跳过的预热帧数量。
        public int WarmupFramesSkipped;
        // 整个采样会话的实时时长（秒），由 realtimeSinceStartup 差值计算。
        public float DurationSeconds;
        // 采集期间 SceneView 是否打开；为 true 时渲染计数器可能混入编辑器视图开销。
        public bool SceneViewOpen;
        // 采集时是否处于 Deep Profile 模式。
        public bool DeepProfileEnabled;
        // 是否成功启用了 GC.Alloc 调用栈采集（切换失败时为 false，仅降级为普通采样）。
        public bool GcCallstacksEnabled;
        // 是否强制关闭了 VSync 并解除限帧（用于报告中说明帧耗时口径）。
        public bool VSyncForcedOff;
        // ProfilerDriver 环形缓冲区在采集期间是否发生过覆盖，表示部分帧可能已丢失。
        public bool ProfilerBufferOverflowed;
        // 采集时已加载的场景路径（无路径时回退场景名）。
        public List<string> LoadedScenes = new List<string>();
        // 运行时聚合指标：帧耗时、GC 分配、渲染计数与内存快照。
        public RuntimeMetrics Runtime = new RuntimeMetrics();
        // 按自身耗时（SelfMs）排序的 Top CPU 热点。
        public List<HotspotSample> TopCpuHotspots = new List<HotspotSample>();
        // 按托管分配量（GcKB）排序的 Top GC 热点。
        public List<HotspotSample> TopGcHotspots = new List<HotspotSample>();
        // 交互式录制期间捕获的卡顿峰值事件，最多保留 MaxStoredSpikes 条。
        public List<SpikeEventSample> SpikeEvents = new List<SpikeEventSample>();
        // 降采样（Max-Pool 折峰）后的帧时间线，保证峰值不被压缩掉。
        public List<FrameTimelineSample> FrameTimeline = new List<FrameTimelineSample>();
        // 采样期间发生位移的物体层级路径，供静态合批候选排除使用。
        public List<string> MovedObjectPaths = new List<string>();
        // 运行时内存中已加载的项目资产路径（动态加载资源），用于补充资产审计范围。
        public List<string> RuntimeLoadedAssetPaths = new List<string>();
        // 运行期捕获的 (Instance) 材质泄漏描述；退出 PlayMode 后这些克隆材质即被销毁，无法再扫描。
        public List<string> RuntimeMaterialInstanceLeaks = new List<string>();
        // 采样期间是否通过可选 Lua 探针启用了 debug.sethook 深度热点追踪。
        public bool LuaHookEnabled;
        // 采样期间可选 Lua 探针已绑定的规范化框架标识（如 xLua / ToLua / SLua / NLua / LuaCSharp / MoonSharp）。
        public string ProbeFrameworkName = "None";
        // 可选 Lua 探针或运行时捕获的 Lua 热点函数列表。
        public List<LuaRuntimeHotspotEntry> RuntimeLuaHotspots = new List<LuaRuntimeHotspotEntry>();
        public List<RuntimeErrorEntry> RuntimeErrors = new List<RuntimeErrorEntry>();
        public List<RuntimeMemoryAssetEntry> TopRuntimeMemoryAssets = new List<RuntimeMemoryAssetEntry>();
        public string InvokedMethod = string.Empty;
        // 采集过程中的告警与说明文本，最终并入快照 Meta.Notes。
        public List<string> Notes = new List<string>();
    }

    /// <summary>
    /// 可抗 Domain Reload 的双模式运行时性能采集器：
    /// 1) 自动定窗模式（AutoFixedWindow）：跳过预热帧，定长采样 N 帧并提取 <c>PlayerLoop</c> 统计指标与 P95 热点。
    /// 2) 交互式卡顿录制（InteractiveSpike）：由用户自由游玩操作，在 <c>ProfilerDriver</c> 环形缓冲区覆盖前即时抓取峰值帧调用栈与交互上下文。
    /// </summary>
    [InitializeOnLoad]
    public static class RuntimeProfilerCollector
    {
        /// <summary>SessionState 键：跨 PlayMode/Domain Reload 持久化的待执行状态机动作。</summary>
        private const string KeyPendingAction = "UPC_PendingAction";
        /// <summary>SessionState 键：自动定窗模式的目标采样帧数。</summary>
        private const string KeyTargetFrames = "UPC_TargetFrames";
        /// <summary>SessionState 键：自动定窗模式的预热跳过帧数。</summary>
        private const string KeyWarmupFrames = "UPC_WarmupFrames";
        /// <summary>SessionState 键：交互式录制触发卡顿捕捉的帧耗时阈值（ms）。</summary>
        private const string KeySpikeMsThreshold = "UPC_SpikeMsThreshold";
        /// <summary>SessionState 键：交互式录制触发卡顿捕捉的 GC 分配阈值（KB）。</summary>
        private const string KeySpikeGcThresholdKB = "UPC_SpikeGcThresholdKB";
        /// <summary>SessionState 键：是否启用 <c>GC.Alloc</c> 调用栈采集。</summary>
        private const string KeyEnableGcCallstacks = "UPC_EnableGcCallstacks";
        /// <summary>SessionState 键：采样结束时是否自动退出 PlayMode。</summary>
        private const string KeyExitPlayOnStop = "UPC_ExitPlayOnStop";
        /// <summary>SessionState 键：标记当前是否为临时采集（回调专用事件而不落盘常规快照）。</summary>
        private const string KeyEphemeralCapture = "UPC_IsEphemeralCapture";
        private const string KeyEnableLuaProbe = "UPC_EnableLuaProbe";
        private const string KeyEnableLuaDeepHook = "UPC_EnableLuaDeepHook";
        private const string KeyEnableDeepProfile = "UPC_EnableDeepProfile";
        private const string KeyInvokeMethod = "UPC_InvokeMethod";

        /// <summary>状态机动作：无待办动作。</summary>
        private const string ActionNone = "";
        /// <summary>状态机动作：进入 PlayMode 后启动自动定窗采样。</summary>
        private const string ActionAutoCapture = "AutoCapture";
        /// <summary>状态机动作：进入 PlayMode 后启动交互式卡顿录制。</summary>
        private const string ActionInteractiveRecord = "InteractiveRecord";
        /// <summary>状态机动作：返回 EditMode 后读取中转 JSON 并汇总最终快照。</summary>
        private const string ActionFinalizeInEditMode = "FinalizeInEditMode";

        /// <summary>单次录制按严重度保留的最大卡顿事件数量。</summary>
        private const int MaxStoredSpikes = 5;
        /// <summary>内存中保留的滚动统计窗口与时间轴折峰容量上限。</summary>
        private const int MaxStoredTimelineFrames = 1800;
        /// <summary>落盘快照 JSON 中持久化的最大时间轴采样点数。</summary>
        private const int MaxPersistedTimelinePoints = 300;
        /// <summary>运行时实时刷新热点快照的最大间隔帧数。</summary>
        private const int LiveHotspotRefreshIntervalFrames = 120;

        // 采样会话开关；Domain Reload 后静态字段会复位为 false，因此配合 SessionState 状态机自愈。
        private static bool _isCapturing;
        private static string _pendingInvokeMethod = string.Empty;
        private static bool _invokeExecuted;
        private static string _invokeNote = string.Empty;
        // 本次会话的采集模式，决定是否启用卡顿捕获与 UI 事件标记。
        private static CaptureMode _activeMode = CaptureMode.StaticOnly;
        // 自动定窗模式的目标有效帧数（来自 SessionState 启动参数）。
        private static int _targetFrames = 180;
        // 预热跳过帧数；自动定窗模式取启动参数，交互式录制固定为 15 帧。
        private static int _warmupFrames = 30;
        // 交互式录制的帧耗时卡顿阈值（ms）。
        private static float _spikeMsThreshold = 33.3f;
        // 交互式录制的 GC 分配卡顿阈值（KB）。
        private static float _spikeGcThresholdKB = 64f;
        // 是否请求采集 GC.Alloc 调用栈（实际是否生效由 SamplingConditionGuard 决定）。
        private static bool _enableGcCallstacks = true;

        // 已跳过的预热帧计数。
        private static int _warmupCounter;
        // 已统计的有效采样帧数（不含预热帧）。
        private static int _sampledFrames;
        // 已处理到的 Profiler 帧游标，用于在 OnEditorUpdate 中增量追赶新帧，避免重复统计。
        private static int _lastProcessedProfilerFrame = -1;
        // 环形缓冲区覆盖标记：一旦发现游标落后于 firstFrameIndex 即置位，最终写入快照说明。
        private static bool _bufferOverflowDetected;
        // 采样开始时的 Time.realtimeSinceStartup，用于计算事件相对时间戳。
        private static float _startRealtime;

        // 采样环境守卫（VSync/帧率/Profiler 状态），负责退出时恢复原始设置。
        private static SamplingConditionGuard _guard;
        // 交互式录制专用的 UI 事件标记器；仅 InteractiveSpike 模式下创建。
        private static UiEventTagger _uiTagger;

        // 渲染/内存类 ProfilerRecorder 句柄；不同 Unity 版本可能缺少部分计数器，使用时均先检查 Valid。
        private static ProfilerRecorder _batchesRecorder;
        private static ProfilerRecorder _setPassRecorder;
        private static ProfilerRecorder _drawCallsRecorder;
        private static ProfilerRecorder _trianglesRecorder;
        private static ProfilerRecorder _totalMemRecorder;
        private static ProfilerRecorder _textureMemRecorder;
        private static ProfilerRecorder _meshMemRecorder;

        // 有界尾部窗口样本（最多 MaxStoredTimelineFrames 帧），供 Median/P95 计算使用；
        // 超出后由 AppendBounded 丢弃最早样本，因此超长录制的分位数只反映尾部窗口。
        private static readonly List<float> _playerLoopMsSamples = new List<float>(256);
        // 与 _playerLoopMsSamples 一一对应的 Profiler 帧索引，用于反查 P95 所在帧。
        private static readonly List<int> _playerLoopFrameIndices = new List<int>(256);
        // GC 分配（KB）的尾部窗口样本。
        private static readonly List<float> _gcAllocKBSamples = new List<float>(256);
        // 渲染计数器尾部窗口样本；均值/最大值统计实际走下方独立的 _*Sum/_*SampleCount 累加器，
        // 此处仅做有界追加保留原始样本（当前未参与最终载荷计算）。
        private static readonly List<float> _batchesSamples = new List<float>(256);
        // SetPass 调用数尾部窗口样本（同上，当前仅保留原始样本）。
        private static readonly List<float> _setPassSamples = new List<float>(256);
        // DrawCall 数尾部窗口样本（同上，当前仅保留原始样本）。
        private static readonly List<float> _drawCallsSamples = new List<float>(256);
        // 三角面数尾部窗口样本（同上，当前仅保留原始样本）。
        private static readonly List<float> _trianglesSamples = new List<float>(256);

        // 会话级全局累加器：即使时间轴滑动窗口在 MaxStoredTimelineFrames 处截断，也能保证 Avg/Max 精确覆盖全量帧。
        // 每个渲染 ProfilerRecorder 独立维护采样计数，防止个别计数器无效（如 Batches 无效但 SetPass 有效）时拉偏其他均值。
        private static double _playerLoopSumMs;
        private static float _playerLoopMaxMs;
        private static double _gcAllocSumKB;
        private static float _gcAllocMaxKB;
        private static double _batchesSum;
        private static float _batchesMax;
        private static int _batchesSampleCount;
        private static double _setPassSum;
        private static int _setPassSampleCount;
        private static double _drawCallsSum;
        private static int _drawCallsSampleCount;
        private static double _trianglesSum;
        private static int _trianglesSampleCount;

        // Lua 桥接与可选探针累加器（仅 Lua 工程或接入探针时累加，避免纯 C# 工程任何额外开销）。
        private static bool _luaRuntimeAllowed;
        private static bool _requestLuaDeepHook;
        private static bool _scanLuaBridgeEnabled;
        private static bool _luaHookActive;
        private static double _luaBridgeSumMs;
        private static double _luaBridgeSumGcKB;
        private static int _luaBridgeSampleCount;
        private static double _luaMemSumKB;
        private static int _luaMemSampleCount;
        private static float _lastLuaMemSampleKB;
        private static int _lastLuaMemSampleFrame;
        private static bool _hasLastLuaMemSample;
        private static double _luaMemDeltaSumKB;
        private static int _luaMemDeltaSampleCount;

        // 趁帧数据仍驻留在 ProfilerDriver 环形缓冲区时增量缓存的热点快照，作为结束时兜底。
        private static float _liveBestHotspotScore;
        private static int _lastLiveHotspotSampledFrame;
        private static List<HotspotSample> _liveCachedCpuHotspots = new List<HotspotSample>();
        private static List<HotspotSample> _liveCachedGcHotspots = new List<HotspotSample>();

        // 已捕获的卡顿事件，按综合严重度降序仅保留前 MaxStoredSpikes 条。
        private static readonly List<SpikeEventSample> _capturedSpikes = new List<SpikeEventSample>();
        // 完整时间线（折峰后最多 MaxStoredTimelineFrames 点），落盘前再降采样至 MaxPersistedTimelinePoints。
        private static readonly List<FrameTimelineSample> _timelineSamples = new List<FrameTimelineSample>(256);
        // 采样开始时各 MeshRenderer 的初始世界坐标，键为对象唯一键，用于结束时判定位移。
        private static readonly Dictionary<string, Vector3> _initialRendererPositions = new Dictionary<string, Vector3>(StringComparer.Ordinal);
        // 与 _initialRendererPositions 对应的层级路径，位移判定命中后据此输出可读路径。
        private static readonly Dictionary<string, string> _rendererPaths = new Dictionary<string, string>(StringComparer.Ordinal);

        public static event Action<PerfSnapshotPayload, string> OnSnapshotCompleted;
        public static event Action<PerfSnapshotPayload> OnEphemeralSnapshotCompleted;
        public static event Action<string> OnSnapshotFailed;

        /// <summary>当前是否正在执行运行时采样。</summary>
        public static bool IsCapturing
        {
            get { return _isCapturing; }
        }

        /// <summary>当前激活的采集模式。</summary>
        public static CaptureMode ActiveMode
        {
            get { return _activeMode; }
        }

        /// <summary>当前会话已成功统计的有效采样帧数（不含预热帧）。</summary>
        public static int SampledFrames
        {
            get { return _sampledFrames; }
        }

        /// <summary>自动定窗模式下的目标采样帧数。</summary>
        public static int TargetFrames
        {
            get { return _targetFrames; }
        }

        /// <summary>当前会话已捕获并保留的卡顿峰值事件数量。</summary>
        public static int CapturedSpikeCount
        {
            get { return _capturedSpikes.Count; }
        }

        /// <summary>当前采样会话已持续的实时秒数；未在采样时返回 <c>0</c>。</summary>
        public static float ElapsedSeconds
        {
            get { return _isCapturing ? Mathf.Max(0f, Time.realtimeSinceStartup - _startRealtime) : 0f; }
        }

        /// <summary>
        /// 获取用于编辑器实时曲线绘制的时间轴降采样快照（保留所有峰值尖峰）。
        /// </summary>
        /// <param name="maxPoints">期望返回的最大时间轴点数。</param>
        /// <returns>降采样后的时间轴样本列表。</returns>
        public static List<FrameTimelineSample> GetLiveTimelineSnapshot(int maxPoints = 240)
        {
            return DownsampleTimelinePreservingSpikes(_timelineSamples, maxPoints);
        }

        /// <summary>
        /// 静态构造函数（由 <c>[InitializeOnLoad]</c> 在每次 Domain Reload 后自动触发）：
        /// 重新绑定播放模式切换与编辑器帧更新回调，并自愈因异常重载而泄漏的采样环境状态。
        /// </summary>
        static RuntimeProfilerCollector()
        {
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            EditorApplication.update -= OnEditorUpdate;
            EditorApplication.update += OnEditorUpdate;

            // 若在 PlayMode 采集中途发生意外 Domain Reload，静默恢复被 SamplingConditionGuard 修改的编辑器设置。
            if (!_isCapturing)
            {
                SamplingConditionGuard.RestoreIfLeaked();
            }
        }

        /// <summary>临时中转文件 <c>pending_runtime_transfer.json</c> 的完整路径（访问时自动确保目录存在）。</summary>
        private static string PendingTransferPath
        {
            get
            {
                PerfStoragePaths.EnsureAllDirectories();
                return Path.Combine(PerfStoragePaths.SnapshotsDir, "pending_runtime_transfer.json");
            }
        }

        /// <summary>
        /// 启动自动定窗采样（AutoFixedWindow）：若当前不在 PlayMode 则自动进入播放模式，
        /// 跳过指定预热帧后采集固定帧数并自动退出总结快照。
        /// </summary>
        /// <param name="sampleFrames">目标有效采样帧数（下限钳制为 30）。</param>
        /// <param name="warmupFrames">预热跳过帧数（下限钳制为 0）。</param>
        /// <param name="enableGcCallstacks">是否开启 <c>GC.Alloc</c> 调用栈采集。</param>
        /// <param name="ephemeralCapture">是否为临时采集（仅触发临时事件而不写入常规历史库）。</param>
        /// <param name="luaOptionsOverride">单次采集会话的 Lua 扫描选项覆盖。</param>
        /// <returns>成功发起采样或进入 PlayMode 返回 <c>true</c>；若存在编译错误被拦截则返回 <c>false</c>。</returns>
        public static bool StartAutoCapture(
            int sampleFrames = 180,
            int warmupFrames = 30,
            bool enableGcCallstacks = true,
            bool ephemeralCapture = false,
            bool enableLuaProbe = true,
            bool enableLuaDeepHook = false,
            bool enableDeepProfile = false,
            string invokeMethod = "")
        {
            if (!EditorApplication.isPlaying && EditorUtility.scriptCompilationFailed)
            {
                Debug.LogError("[UnityProfilerCli] Cannot start PlayMode capture while script compilation errors exist.");
                return false;
            }

            SessionState.SetString(KeyPendingAction, ActionAutoCapture);
            SessionState.SetInt(KeyTargetFrames, Math.Max(30, sampleFrames));
            SessionState.SetInt(KeyWarmupFrames, Math.Max(0, warmupFrames));
            SessionState.SetBool(KeyEnableGcCallstacks, enableGcCallstacks);
            SessionState.SetBool(KeyExitPlayOnStop, true);
            SessionState.SetBool(KeyEphemeralCapture, ephemeralCapture);
            SessionState.SetBool(KeyEnableLuaProbe, enableLuaProbe);
            SessionState.SetBool(KeyEnableLuaDeepHook, enableLuaDeepHook);
            SessionState.SetBool(KeyEnableDeepProfile, enableDeepProfile);
            SessionState.SetString(KeyInvokeMethod, invokeMethod != null ? invokeMethod.Trim() : string.Empty);

            if (EditorApplication.isPlaying)
            {
                BeginCaptureSession(CaptureMode.AutoFixedWindow);
            }
            else
            {
                EditorApplication.EnterPlaymode();
            }
            return true;
        }

        /// <summary>
        /// 启动交互式卡顿录制（InteractiveSpike）：允许用户自由操作游戏，
        /// 持续监控帧耗时与 GC 分配并即时抓取峰值帧调用栈与最近 UI 交互标签。
        /// </summary>
        /// <param name="spikeMsThreshold">判定帧耗时卡顿的绝对阈值（ms，下限 10ms）。</param>
        /// <param name="spikeGcThresholdKB">判定 GC 分配尖峰的阈值（KB，下限 8KB）。</param>
        /// <param name="enableGcCallstacks">是否开启 <c>GC.Alloc</c> 调用栈采集。</param>
        /// <param name="ephemeralCapture">是否为临时采集。</param>
        /// <param name="luaOptionsOverride">单次采集会话的 Lua 扫描选项覆盖。</param>
        /// <returns>成功发起录制返回 <c>true</c>；存在脚本编译错误时返回 <c>false</c>。</returns>
        public static bool StartInteractiveRecording(
            float spikeMsThreshold = 33.3f,
            float spikeGcThresholdKB = 64f,
            bool enableGcCallstacks = true,
            bool ephemeralCapture = false,
            bool enableLuaProbe = true,
            bool enableLuaDeepHook = false,
            bool enableDeepProfile = false)
        {
            if (!EditorApplication.isPlaying && EditorUtility.scriptCompilationFailed)
            {
                Debug.LogError("[UnityProfilerCli] Cannot start PlayMode recording while script compilation errors exist.");
                return false;
            }

            SessionState.SetString(KeyPendingAction, ActionInteractiveRecord);
            SessionState.SetFloat(KeySpikeMsThreshold, Math.Max(10f, spikeMsThreshold));
            SessionState.SetFloat(KeySpikeGcThresholdKB, Math.Max(8f, spikeGcThresholdKB));
            SessionState.SetBool(KeyEnableGcCallstacks, enableGcCallstacks);
            SessionState.SetBool(KeyEphemeralCapture, ephemeralCapture);
            SessionState.SetBool(KeyEnableLuaProbe, enableLuaProbe);
            SessionState.SetBool(KeyEnableLuaDeepHook, enableLuaDeepHook);
            SessionState.SetBool(KeyEnableDeepProfile, enableDeepProfile);
            SessionState.SetString(KeyInvokeMethod, string.Empty);

            if (EditorApplication.isPlaying)
            {
                // 在 PlayMode 运行中途发起录制时，停止录制后默认不强制退出 PlayMode（除非外部显式要求）。
                SessionState.SetBool(KeyExitPlayOnStop, false);
                BeginCaptureSession(CaptureMode.InteractiveSpike);
            }
            else
            {
                SessionState.SetBool(KeyExitPlayOnStop, true);
                EditorApplication.EnterPlaymode();
            }
            return true;
        }

        /// <summary>
        /// 在交互式录制期间向 <see cref="UiEventTagger"/> 手动插入一条自定义操作标记。
        /// </summary>
        /// <param name="label">标记描述文本。</param>
        public static void AddInteractiveMark(string label)
        {
            if (_isCapturing && _uiTagger != null)
            {
                _uiTagger.AddManualMark(label);
            }
        }

        /// <summary>
        /// 主动结束当前交互式录制并生成快照。
        /// </summary>
        /// <param name="forceExitPlayMode">是否强制退出 PlayMode。</param>
        public static void StopInteractiveRecording(bool forceExitPlayMode = false)
        {
            if (!_isCapturing)
            {
                return;
            }

            bool shouldExit = forceExitPlayMode || SessionState.GetBool(KeyExitPlayOnStop, true);
            CompleteCaptureAndTransfer(shouldExit);
        }

        /// <summary>
        /// 取消当前待执行或正在进行的采样会话并清理所有采样资源与环境守卫。
        /// </summary>
        public static void CancelCapture()
        {
            SessionState.SetString(KeyPendingAction, ActionNone);
            SessionState.SetBool(KeyEphemeralCapture, false);
            SessionState.SetBool(KeyEnableLuaProbe, true);
            SessionState.SetBool(KeyEnableLuaDeepHook, false);
            SessionState.SetBool(KeyEnableDeepProfile, false);
            SessionState.SetString(KeyInvokeMethod, string.Empty);
            CleanupCaptureSession();
        }

        /// <summary>
        /// 驱动跨 PlayMode 状态转换的采集生命周期状态机：
        /// 进入 PlayMode 时消费启动指令；手动退出 PlayMode 时暂存运行时数据并推迟静态扫描；
        /// 返回 EditMode 后读取中转文件执行最终快照汇总。
        /// </summary>
        private static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            string pending = SessionState.GetString(KeyPendingAction, ActionNone);

            if (state == PlayModeStateChange.EnteredPlayMode)
            {
                if (pending == ActionAutoCapture)
                {
                    BeginCaptureSession(CaptureMode.AutoFixedWindow);
                }
                else if (pending == ActionInteractiveRecord)
                {
                    BeginCaptureSession(CaptureMode.InteractiveSpike);
                }
            }
            else if (state == PlayModeStateChange.ExitingPlayMode)
            {
                if (_isCapturing)
                {
                    // 用户在录制中手动停止播放：先立即落盘运行时中转数据，
                    // 将 EditMode 静态扫描推迟到 EnteredEditMode，确保场景与资产扫描读取的是干净的编辑态数据。
                    CompleteCaptureAndTransfer(false, deferFinalizeToEditMode: true);
                }
            }
            else if (state == PlayModeStateChange.EnteredEditMode)
            {
                if (pending == ActionFinalizeInEditMode)
                {
                    SessionState.SetString(KeyPendingAction, ActionNone);
                    FinalizeTransferredSnapshotInEditMode();
                }
            }
        }

        /// <summary>
        /// 初始化新一轮运行时采样会话：清空历史状态与累加器、记录场景渲染器初始坐标、
        /// 挂载 <see cref="SamplingConditionGuard"/> 与各类 <c>ProfilerRecorder</c>。
        /// </summary>
        /// <param name="mode">本次启动的采集模式。</param>
        private static void BeginCaptureSession(CaptureMode mode)
        {
            // 立即消费并清空待执行动作，防止后续无关的手动 PlayMode 会话被误劫持。
            SessionState.SetString(KeyPendingAction, ActionNone);
            CleanupCaptureSession();

            _activeMode = mode;
            _targetFrames = SessionState.GetInt(KeyTargetFrames, 180);
            _warmupFrames = mode == CaptureMode.AutoFixedWindow ? SessionState.GetInt(KeyWarmupFrames, 30) : 15;
            _spikeMsThreshold = SessionState.GetFloat(KeySpikeMsThreshold, 33.3f);
            _spikeGcThresholdKB = SessionState.GetFloat(KeySpikeGcThresholdKB, 64f);
            _enableGcCallstacks = SessionState.GetBool(KeyEnableGcCallstacks, true);

            _warmupCounter = 0;
            _sampledFrames = 0;
            _bufferOverflowDetected = false;
            _startRealtime = Time.realtimeSinceStartup;

            _playerLoopMsSamples.Clear();
            _playerLoopFrameIndices.Clear();
            _gcAllocKBSamples.Clear();
            _batchesSamples.Clear();
            _setPassSamples.Clear();
            _drawCallsSamples.Clear();
            _trianglesSamples.Clear();
            _playerLoopSumMs = 0.0;
            _playerLoopMaxMs = 0f;
            _gcAllocSumKB = 0.0;
            _gcAllocMaxKB = 0f;
            _batchesSum = 0.0;
            _batchesMax = 0f;
            _batchesSampleCount = 0;
            _setPassSum = 0.0;
            _setPassSampleCount = 0;
            _drawCallsSum = 0.0;
            _drawCallsSampleCount = 0;
            _trianglesSum = 0.0;
            _trianglesSampleCount = 0;
            _luaBridgeSumMs = 0.0;
            _luaBridgeSumGcKB = 0.0;
            _luaBridgeSampleCount = 0;
            _luaMemSumKB = 0.0;
            _luaMemSampleCount = 0;
            _lastLuaMemSampleKB = 0f;
            _lastLuaMemSampleFrame = 0;
            _hasLastLuaMemSample = false;
            _luaMemDeltaSumKB = 0.0;
            _luaMemDeltaSampleCount = 0;
            _liveBestHotspotScore = 0f;
            _lastLiveHotspotSampledFrame = -1000;
            _liveCachedCpuHotspots.Clear();
            _liveCachedGcHotspots.Clear();
            _capturedSpikes.Clear();
            _timelineSamples.Clear();
            _initialRendererPositions.Clear();
            _rendererPaths.Clear();
            RuntimeCaptureHelpers.ResetErrors();
            _pendingInvokeMethod = SessionState.GetString(KeyInvokeMethod, string.Empty);
            _invokeExecuted = false;
            _invokeNote = string.Empty;

            RecordInitialRendererPositions();

            bool enableDeepProfile = SessionState.GetBool(KeyEnableDeepProfile, false);
            _guard = new SamplingConditionGuard(_enableGcCallstacks, enableDeepProfile);
            Application.logMessageReceived -= HandleRuntimeLogMessage;
            Application.logMessageReceived += HandleRuntimeLogMessage;
            _lastProcessedProfilerFrame = ProfilerDriver.lastFrameIndex;

            bool isEphemeral = SessionState.GetBool(KeyEphemeralCapture, false);
            _luaRuntimeAllowed = SessionState.GetBool(KeyEnableLuaProbe, true);
            bool deepHookPref = SessionState.GetBool(KeyEnableLuaDeepHook, PerfAgentSettings.LoadFromEditorPrefs().EnableLuaDeepHook);
            _requestLuaDeepHook = _luaRuntimeAllowed && !isEphemeral && deepHookPref;
            _luaHookActive = _luaRuntimeAllowed && LuaRuntimeProbeClient.BeginSession(_requestLuaDeepHook);
            _scanLuaBridgeEnabled = _luaRuntimeAllowed && (
                LuaRuntimeProbeClient.IsProbeAvailable ||
                LuaRuntimeProbeClient.HasInstalledLuaFrameworkDirectory());

            // 通过版本兼容层启动渲染与内存 ProfilerRecorder（不同 Unity 版本/管线可能缺少部分计数器）。
            _batchesRecorder = UnityVersionCompat.TryStartRecorder(ProfilerCategory.Render, "Batches Count", 1);
            _setPassRecorder = UnityVersionCompat.TryStartRecorder(ProfilerCategory.Render, "SetPass Calls Count", 1);
            _drawCallsRecorder = UnityVersionCompat.TryStartRecorder(ProfilerCategory.Render, "Draw Calls Count", 1);
            _trianglesRecorder = UnityVersionCompat.TryStartRecorder(ProfilerCategory.Render, "Triangles Count", 1);
            _totalMemRecorder = UnityVersionCompat.TryStartRecorder(ProfilerCategory.Memory, "Total Used Memory", 1);
            _textureMemRecorder = UnityVersionCompat.TryStartRecorder(ProfilerCategory.Memory, "Texture Memory", 1);
            _meshMemRecorder = UnityVersionCompat.TryStartRecorder(ProfilerCategory.Memory, "Mesh Memory", 1);

            if (mode == CaptureMode.InteractiveSpike)
            {
                _uiTagger = new UiEventTagger(_startRealtime);
            }

            _isCapturing = true;
            Debug.Log("[UnityProfilerCli] Started " + mode + " capture.");
        }

        /// <summary>
        /// 编辑器主循环轮询：驱动 UI 交互监听，并按顺序追赶处理 <c>ProfilerDriver</c> 环形缓冲区中的新增帧。
        /// </summary>
        private static void OnEditorUpdate()
        {
            if (!_isCapturing || !EditorApplication.isPlaying || EditorApplication.isPaused)
            {
                return;
            }

            if (_uiTagger != null)
            {
                _uiTagger.PollInputEvents();
            }

            int lastFrame = ProfilerDriver.lastFrameIndex;
            int firstFrame = ProfilerDriver.firstFrameIndex;
            if (lastFrame < 0 || lastFrame <= _lastProcessedProfilerFrame)
            {
                return;
            }

            // 环形缓冲区溢出检测（双保险第一道）：若上次处理游标已落后于 firstFrame，则说明部分旧帧已被覆盖驱逐。
            int startFrame = _lastProcessedProfilerFrame < 0 ? lastFrame : _lastProcessedProfilerFrame + 1;
            if (startFrame < firstFrame)
            {
                _bufferOverflowDetected = true;
                startFrame = firstFrame;
            }

            for (int frameIdx = startFrame; frameIdx <= lastFrame; frameIdx++)
            {
                bool isLatestFrameInTick = frameIdx == lastFrame;
                ProcessProfilerFrame(frameIdx, isLatestFrameInTick);
                _lastProcessedProfilerFrame = frameIdx;

                if (_activeMode == CaptureMode.AutoFixedWindow && _sampledFrames >= _targetFrames)
                {
                    CompleteCaptureAndTransfer(SessionState.GetBool(KeyExitPlayOnStop, true));
                    return;
                }
            }
        }

        /// <summary>
        /// 处理单个 Profiler 帧：执行预热跳过、累加全局指标、采样渲染计数器、增量缓存热点、
        /// 检测卡顿尖峰并将该帧折峰追加至时间轴。
        /// </summary>
        /// <param name="frameIndex">Profiler 帧索引。</param>
        /// <param name="sampleRenderCounters">是否在当前帧读取 <c>ProfilerRecorder</c> 最新渲染数值（仅在每次 tick 的最新帧为真）。</param>
        private static void ProcessProfilerFrame(int frameIndex, bool sampleRenderCounters)
        {
            if (_warmupCounter < _warmupFrames)
            {
                _warmupCounter++;
                return;
            }

            if (!_invokeExecuted && !string.IsNullOrEmpty(_pendingInvokeMethod))
            {
                _invokeExecuted = true;
                bool didInvoke;
                _invokeNote = RuntimeCaptureHelpers.InvokeConfiguredStaticMethod(
                    _pendingInvokeMethod,
                    Time.realtimeSinceStartup - _startRealtime,
                    out didInvoke);
            }

            float playerLoopMs;
            float playerLoopGcKB;
            float luaBridgeMs;
            float luaBridgeGcKB;
            if (!ProfilerFrameInspector.TryReadPlayerLoopSummary(
                frameIndex,
                _scanLuaBridgeEnabled,
                out playerLoopMs,
                out playerLoopGcKB,
                out luaBridgeMs,
                out luaBridgeGcKB))
            {
                return;
            }

            _sampledFrames++;
            _playerLoopSumMs += playerLoopMs;
            if (playerLoopMs > _playerLoopMaxMs) _playerLoopMaxMs = playerLoopMs;
            _gcAllocSumKB += playerLoopGcKB;
            if (playerLoopGcKB > _gcAllocMaxKB) _gcAllocMaxKB = playerLoopGcKB;

            if (_scanLuaBridgeEnabled && (luaBridgeMs > 0f || luaBridgeGcKB > 0f))
            {
                _luaBridgeSumMs += luaBridgeMs;
                _luaBridgeSumGcKB += luaBridgeGcKB;
                _luaBridgeSampleCount++;
            }

            ProfilerFrameInspector.AppendBounded(_playerLoopMsSamples, playerLoopMs, MaxStoredTimelineFrames);
            ProfilerFrameInspector.AppendBounded(_playerLoopFrameIndices, frameIndex, MaxStoredTimelineFrames);
            ProfilerFrameInspector.AppendBounded(_gcAllocKBSamples, playerLoopGcKB, MaxStoredTimelineFrames);

            // 每次 EditorUpdate tick 仅在追赶循环的最后一帧采集一次渲染 ProfilerRecorder，
            // 避免补帧时把同一个陈旧的 LastValue 重复记账。各计数器独立计次以防缺失项污染其他均值。
            if (sampleRenderCounters)
            {
                if (_batchesRecorder.Valid)
                {
                    float b = _batchesRecorder.LastValue;
                    _batchesSum += b;
                    if (b > _batchesMax) _batchesMax = b;
                    _batchesSampleCount++;
                    ProfilerFrameInspector.AppendBounded(_batchesSamples, b, MaxStoredTimelineFrames);
                }
                if (_setPassRecorder.Valid)
                {
                    float sp = _setPassRecorder.LastValue;
                    _setPassSum += sp;
                    _setPassSampleCount++;
                    ProfilerFrameInspector.AppendBounded(_setPassSamples, sp, MaxStoredTimelineFrames);
                }
                if (_drawCallsRecorder.Valid)
                {
                    float dc = _drawCallsRecorder.LastValue;
                    _drawCallsSum += dc;
                    _drawCallsSampleCount++;
                    ProfilerFrameInspector.AppendBounded(_drawCallsSamples, dc, MaxStoredTimelineFrames);
                }
                if (_trianglesRecorder.Valid)
                {
                    float tr = _trianglesRecorder.LastValue;
                    _trianglesSum += tr;
                    _trianglesSampleCount++;
                    ProfilerFrameInspector.AppendBounded(_trianglesSamples, tr, MaxStoredTimelineFrames);
                }

                // 若宿主工程已接入可选 Lua 探针且未禁用 Lua 检测，在每 tick 最新帧采样 collectgarbage("count") 并按跨越帧数归一化帧间增长率
                if (_luaRuntimeAllowed)
                {
                    if (_requestLuaDeepHook && !_luaHookActive && LuaRuntimeProbeClient.IsHookActive)
                    {
                        _luaHookActive = true;
                    }

                    float luaMemKB;
                    if (LuaRuntimeProbeClient.TrySampleLuaMemoryKB(out luaMemKB))
                    {
                        _luaMemSumKB += luaMemKB;
                        _luaMemSampleCount++;
                        if (_hasLastLuaMemSample)
                        {
                            int frameSpan = Math.Max(1, _sampledFrames - _lastLuaMemSampleFrame);
                            float delta = luaMemKB - _lastLuaMemSampleKB;
                            // 仅累计正向分配斜率（忽略 Lua GC 触发时的负向骤降）并除以本次 tick 跨越帧数以匹配“每帧”口径
                            if (delta >= 0f)
                            {
                                _luaMemDeltaSumKB += delta / frameSpan;
                                _luaMemDeltaSampleCount++;
                            }
                        }
                        _lastLuaMemSampleKB = luaMemKB;
                        _lastLuaMemSampleFrame = _sampledFrames;
                        _hasLastLuaMemSample = true;
                    }
                }
            }

            // 趁帧数据仍确定驻留在 ProfilerDriver 环形缓冲区内，增量快照高分帧热点，
            // 确保超长录制结束后即便原 P95 帧已被驱逐，仍能输出可信的 CPU/GC 热点榜单。
            float hotspotScore = playerLoopMs + playerLoopGcKB * 0.1f;
            bool shouldRefreshLiveHotspot =
                (_liveCachedCpuHotspots.Count == 0 && _sampledFrames >= 10) ||
                (hotspotScore > _liveBestHotspotScore * 1.15f && _sampledFrames - _lastLiveHotspotSampledFrame >= 20) ||
                (_sampledFrames - _lastLiveHotspotSampledFrame >= LiveHotspotRefreshIntervalFrames);
            if (shouldRefreshLiveHotspot)
            {
                List<HotspotSample> liveCpu;
                List<HotspotSample> liveGc;
                ProfilerFrameInspector.ExtractFrameHotspots(frameIndex, 10, 10, out liveCpu, out liveGc);
                if (liveCpu.Count > 0 || liveGc.Count > 0)
                {
                    if (hotspotScore >= _liveBestHotspotScore || _liveCachedCpuHotspots.Count == 0)
                    {
                        _liveBestHotspotScore = hotspotScore;
                        _liveCachedCpuHotspots = liveCpu;
                        _liveCachedGcHotspots = liveGc;
                    }
                    _lastLiveHotspotSampledFrame = _sampledFrames;
                }
            }

            bool isSpikeFrame = false;
            if (_activeMode == CaptureMode.InteractiveSpike)
            {
                // 交互模式下同时支持绝对阈值与相对动态基线（近期中位数 × 2.5 且 >= 16.6ms）双条件触发卡顿捕获。
                float slidingMedian = ProfilerFrameInspector.ComputeRecentMedian(_playerLoopMsSamples, 60);
                float baselineMs = Mathf.Max(slidingMedian, 0.2f);
                bool timeSpike = playerLoopMs >= _spikeMsThreshold || (playerLoopMs >= baselineMs * 2.5f && playerLoopMs >= 16.6f);
                bool gcSpike = playerLoopGcKB >= _spikeGcThresholdKB;

                if (timeSpike || gcSpike)
                {
                    isSpikeFrame = true;
                    string reason = timeSpike && gcSpike
                        ? "FrameTime+GC Spike"
                        : (timeSpike ? "FrameTime Spike" : "GC Alloc Spike");
                    CaptureSpikeImmediately(frameIndex, playerLoopMs, playerLoopGcKB, reason);
                }
            }
            else if (playerLoopMs >= _spikeMsThreshold || playerLoopGcKB >= _spikeGcThresholdKB)
            {
                isSpikeFrame = true;
            }

            float elapsedSec = (float)Math.Round(Mathf.Max(0f, Time.realtimeSinceStartup - _startRealtime), 2);
            AppendTimelineWithMaxPoolFold(_timelineSamples, new FrameTimelineSample
            {
                FrameIndex = frameIndex,
                ElapsedSeconds = elapsedSec,
                PlayerLoopMs = (float)Math.Round(playerLoopMs, 2),
                GcAllocKB = (float)Math.Round(playerLoopGcKB, 2),
                IsSpike = isSpikeFrame
            }, MaxStoredTimelineFrames);
        }

        /// <summary>
        /// 趁峰值帧尚未被环形缓冲区覆盖，立即提取其 CPU/GC 热点、关联近期 UI 操作上下文与调用栈候选方法，
        /// 并按综合严重度仅保留前 <see cref="MaxStoredSpikes"/> 条记录。
        /// </summary>
        private static void CaptureSpikeImmediately(int frameIndex, float playerLoopMs, float gcKB, string reason)
        {
            List<HotspotSample> cpuTop;
            List<HotspotSample> gcTop;
            ProfilerFrameInspector.ExtractFrameHotspots(frameIndex, 5, 5, out cpuTop, out gcTop);

            float elapsed = Mathf.Max(0f, Time.realtimeSinceStartup - _startRealtime);
            List<string> tags = new List<string>();
            List<string> callbacks = new List<string>();
            if (_uiTagger != null)
            {
                _uiTagger.GetRecentContext(elapsed, 0.5f, out tags, out callbacks);
            }

            // 从已解析的 GC.Alloc 托管调用栈中提取用户方法，补充进候选回调列表提高根因定位命中率。
            HashSet<string> cbSet = new HashSet<string>(callbacks, StringComparer.Ordinal);
            for (int i = 0; i < gcTop.Count; i++)
            {
                List<string> frames = GcCallstackResolver.ParseManagedUserFrames(gcTop[i].ResolvedCallstack, 4);
                for (int j = 0; j < frames.Count; j++)
                {
                    if (cbSet.Add(frames[j]))
                    {
                        callbacks.Add(frames[j]);
                    }
                }
            }

            SpikeEventSample spike = new SpikeEventSample
            {
                FrameIndex = frameIndex,
                ElapsedSeconds = (float)Math.Round(elapsed, 2),
                PlayerLoopMs = (float)Math.Round(playerLoopMs, 2),
                GcAllocKB = (float)Math.Round(gcKB, 2),
                TriggerReason = reason,
                ActionContextTags = tags,
                CandidateCallbackMethods = callbacks,
                TopCpuSamples = cpuTop,
                TopGcSamples = gcTop
            };

            _capturedSpikes.Add(spike);
            _capturedSpikes.Sort((a, b) =>
            {
                float scoreA = a.PlayerLoopMs + a.GcAllocKB * 0.1f;
                float scoreB = b.PlayerLoopMs + b.GcAllocKB * 0.1f;
                return scoreB.CompareTo(scoreA);
            });
            if (_capturedSpikes.Count > MaxStoredSpikes)
            {
                _capturedSpikes.RemoveRange(MaxStoredSpikes, _capturedSpikes.Count - MaxStoredSpikes);
            }
        }

        /// <summary>
        /// 构建运行时中转载荷、清理采样资源、写入临时 JSON 文件，
        /// 并根据参数决定退出 PlayMode 后汇总还是立即在当前模式下完成快照构建。
        /// </summary>
        /// <param name="exitPlayMode">是否主动调用 <c>ExitPlaymode()</c> 返回编辑态后再汇总。</param>
        /// <param name="deferFinalizeToEditMode">是否由外部正在退出 PlayMode 的流程触发，仅挂起待汇总标记。</param>
        private static void CompleteCaptureAndTransfer(bool exitPlayMode, bool deferFinalizeToEditMode = false)
        {
            try
            {
                RuntimeCaptureTransfer transfer = BuildTransferPayload();
                CleanupCaptureSession();

                if (!exitPlayMode && !deferFinalizeToEditMode && EditorApplication.isPlaying)
                {
                    transfer.Notes.Add("Stopped while remaining in PlayMode; static scene scan reflects active PlayMode objects.");
                }

                string json = JsonConvert.SerializeObject(transfer, Formatting.Indented);
                SnapshotStore.WriteFileAtomically(PendingTransferPath, json);

                if (exitPlayMode && EditorApplication.isPlaying)
                {
                    SessionState.SetString(KeyPendingAction, ActionFinalizeInEditMode);
                    EditorApplication.ExitPlaymode();
                }
                else if (deferFinalizeToEditMode)
                {
                    SessionState.SetString(KeyPendingAction, ActionFinalizeInEditMode);
                }
                else
                {
                    SessionState.SetString(KeyPendingAction, ActionNone);
                    FinalizeTransferredSnapshotInEditMode();
                }
            }
            catch (Exception ex)
            {
                CleanupCaptureSession();
                SessionState.SetString(KeyPendingAction, ActionNone);
                Debug.LogError("[UnityProfilerCli] Failed during capture transfer: " + ex);
                NotifySnapshotFailed("Capture transfer failed: " + ex.Message);
            }
        }

        /// <summary>
        /// 汇总当前会话全部运行时指标、渲染均值、内存快照、P95 热点与降采样时间轴，生成中转载荷对象。
        /// </summary>
        private static RuntimeCaptureTransfer BuildTransferPayload()
        {
            RuntimeCaptureTransfer transfer = new RuntimeCaptureTransfer
            {
                CaptureMode = _activeMode.ToString(),
                SampledFrames = _sampledFrames,
                WarmupFramesSkipped = _warmupCounter,
                DurationSeconds = (float)Math.Round(Mathf.Max(0f, Time.realtimeSinceStartup - _startRealtime), 2),
                SceneViewOpen = UnityVersionCompat.IsSceneViewOpen(),
                DeepProfileEnabled = ProfilerDriver.deepProfiling,
                GcCallstacksEnabled = _guard != null && _guard.GcCallstacksActive,
                VSyncForcedOff = _guard != null && _guard.VSyncWasForcedOff,
                ProfilerBufferOverflowed = _bufferOverflowDetected,
                MovedObjectPaths = CollectMovedObjectPaths(),
                RuntimeLoadedAssetPaths = RuntimeLoadedAssetSampler.CaptureLoadedAssetPaths(),
                RuntimeMaterialInstanceLeaks = SceneHierarchyScanner.CaptureRuntimeMaterialInstanceLeaks(),
                LuaHookEnabled = _luaHookActive || (_requestLuaDeepHook && LuaRuntimeProbeClient.IsHookActive),
                ProbeFrameworkName = _luaRuntimeAllowed ? LuaRuntimeProbeClient.AttachedFrameworkName : "None",
                RuntimeLuaHotspots = _luaRuntimeAllowed ? LuaRuntimeProbeClient.DrainTopLuaHotspots(8) : new List<LuaRuntimeHotspotEntry>(),
                RuntimeErrors = RuntimeCaptureHelpers.SnapshotErrors(),
                TopRuntimeMemoryAssets = RuntimeLoadedAssetSampler.CaptureTopMemoryAssets(15),
                InvokedMethod = _invokeExecuted ? _pendingInvokeMethod : string.Empty
            };

            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded)
                {
                    transfer.LoadedScenes.Add(string.IsNullOrEmpty(scene.path) ? scene.name : scene.path);
                }
            }

            RuntimeMetrics rt = transfer.Runtime;
            rt.HasRuntimeData = _sampledFrames > 0 && _playerLoopMsSamples.Count > 0;
            if (rt.HasRuntimeData)
            {
                float avgMs = (float)(_playerLoopSumMs / _sampledFrames);
                float medianMs = ProfilerFrameInspector.ComputePercentile(_playerLoopMsSamples, 0.50f);
                float p95Ms = ProfilerFrameInspector.ComputePercentile(_playerLoopMsSamples, 0.95f);
                float maxMs = _playerLoopMaxMs;

                rt.PlayerLoopAvgMs = (float)Math.Round(avgMs, 2);
                rt.PlayerLoopMedianMs = (float)Math.Round(medianMs, 2);
                rt.PlayerLoopP95Ms = (float)Math.Round(p95Ms, 2);
                rt.PlayerLoopMaxMs = (float)Math.Round(maxMs, 2);
                rt.EstimatedFpsFromMedian = medianMs > 0.001f ? (float)Math.Round(1000f / medianMs, 1) : (float?)null;

                rt.GcAllocAvgKB = (float)Math.Round(_gcAllocSumKB / _sampledFrames, 2);
                rt.GcAllocP95KB = (float)Math.Round(ProfilerFrameInspector.ComputePercentile(_gcAllocKBSamples, 0.95f), 2);
                rt.GcAllocMaxKB = (float)Math.Round(_gcAllocMaxKB, 2);

                rt.BatchesAvg = ComputeOptionalAverage(_batchesSum, _batchesSampleCount, 1);
                if (_batchesSampleCount > 0) rt.BatchesMax = (float)Math.Round(_batchesMax, 1);
                rt.SetPassAvg = ComputeOptionalAverage(_setPassSum, _setPassSampleCount, 1);
                rt.DrawCallsAvg = ComputeOptionalAverage(_drawCallsSum, _drawCallsSampleCount, 1);
                rt.TrianglesAvg = ComputeOptionalAverage(_trianglesSum, _trianglesSampleCount, 0);

                if (_totalMemRecorder.Valid) rt.TotalUsedMemoryMB = (float)Math.Round(_totalMemRecorder.LastValue / (1024f * 1024f), 2);
                if (_textureMemRecorder.Valid) rt.TextureMemoryMB = (float)Math.Round(_textureMemRecorder.LastValue / (1024f * 1024f), 2);
                if (_meshMemRecorder.Valid) rt.MeshMemoryMB = (float)Math.Round(_meshMemRecorder.LastValue / (1024f * 1024f), 2);

                // 仅当至少捕获到 1 帧 Lua 桥接活动时输出，且按全量 _sampledFrames 分摊，与 PlayerLoopAvgMs / GcAllocAvgKB 保持严格同分母口径
                if (_luaBridgeSampleCount > 0 && _sampledFrames > 0)
                {
                    rt.LuaBridgeAvgMs = ComputeOptionalAverage(_luaBridgeSumMs, _sampledFrames, 3);
                    rt.LuaBridgeGcAvgKB = ComputeOptionalAverage(_luaBridgeSumGcKB, _sampledFrames, 2);
                }
                if (_luaMemSampleCount > 0)
                {
                    rt.LuaMemoryAvgKB = ComputeOptionalAverage(_luaMemSumKB, _luaMemSampleCount, 2);
                }
                if (_luaMemDeltaSampleCount > 0)
                {
                    rt.LuaMemoryDeltaKBPerFrame = ComputeOptionalAverage(_luaMemDeltaSumKB, _luaMemDeltaSampleCount, 3);
                }

                int minValidFrame = ProfilerDriver.firstFrameIndex;
                int maxValidFrame = ProfilerDriver.lastFrameIndex;
                List<HotspotSample> cpuTop;
                List<HotspotSample> gcTop;
                ProfilerFrameInspector.ExtractMultiFrameHotspots(
                    _playerLoopMsSamples,
                    _playerLoopFrameIndices,
                    minValidFrame,
                    maxValidFrame,
                    10,
                    10,
                    out cpuTop,
                    out gcTop);

                // 若当前驻留窗口未能提取出有效热点，则回退使用采集期间实时增量缓存的热点快照。
                if (cpuTop.Count == 0 && _liveCachedCpuHotspots.Count > 0)
                {
                    cpuTop = new List<HotspotSample>(_liveCachedCpuHotspots);
                }
                if (gcTop.Count == 0 && _liveCachedGcHotspots.Count > 0)
                {
                    gcTop = new List<HotspotSample>(_liveCachedGcHotspots);
                }

                transfer.TopCpuHotspots = cpuTop;
                transfer.TopGcHotspots = gcTop;
            }

            transfer.SpikeEvents = new List<SpikeEventSample>(_capturedSpikes);
            transfer.FrameTimeline = DownsampleTimelinePreservingSpikes(_timelineSamples, MaxPersistedTimelinePoints, transfer.SpikeEvents);

            if (transfer.SceneViewOpen)
            {
                transfer.Notes.Add("SceneView was open during capture; render counters may include SceneView rendering. PlayerLoop CPU time excludes EditorLoop.");
            }
            if (transfer.ProfilerBufferOverflowed)
            {
                transfer.Notes.Add("ProfilerDriver ring buffer wrapped during capture; consider increasing Profiler Max Frame Count or shortening recording window.");
            }
            if (_sampledFrames > MaxStoredTimelineFrames)
            {
                transfer.Notes.Add("Long recording (" + _sampledFrames + " frames): Avg/Max span all frames while Median/P95 reflect the trailing " + MaxStoredTimelineFrames + "-frame window.");
            }
            if (transfer.Runtime.LuaBridgeAvgMs.HasValue && !transfer.DeepProfileEnabled)
            {
                transfer.Notes.Add("Lua bridge timing without Deep Profile reflects Lua host callbacks and explicit Lua: markers only and may underestimate nested C# interop calls.");
            }
            if (transfer.DeepProfileEnabled)
            {
                transfer.Notes.Add("Deep Profile was enabled during capture; absolute frame timings are inflated — use for relative call-hierarchy ranking.");
            }
            if (!string.IsNullOrEmpty(_invokeNote))
            {
                transfer.Notes.Add(_invokeNote);
            }
            if (transfer.LuaHookEnabled)
            {
                transfer.Notes.Add("Lua debug.sethook was active during capture; Lua execution times are inflated and should be used for relative hotspot attribution only.");
            }

            return transfer;
        }

        /// <summary>
        /// 在干净的 EditMode 下反序列化中转 JSON、删除临时文件，调用 <see cref="SnapshotAggregator.BuildSnapshot"/>
        /// 结合静态扫描生成最终快照并分派完成事件（常规落盘或基准回调）。
        /// </summary>
        private static void FinalizeTransferredSnapshotInEditMode()
        {
            if (!File.Exists(PendingTransferPath))
            {
                NotifySnapshotFailed("Pending runtime capture transfer file was missing after exiting PlayMode.");
                return;
            }

            try
            {
                string json = File.ReadAllText(PendingTransferPath, Encoding.UTF8);
                RuntimeCaptureTransfer transfer = JsonConvert.DeserializeObject<RuntimeCaptureTransfer>(json);
                File.Delete(PendingTransferPath);

                bool isEphemeral = SessionState.GetBool(KeyEphemeralCapture, false);
                SessionState.SetBool(KeyEphemeralCapture, false);
                SessionState.SetBool(KeyEnableLuaProbe, true);
                SessionState.SetBool(KeyEnableLuaDeepHook, false);
                SessionState.SetBool(KeyEnableDeepProfile, false);
                SessionState.SetString(KeyInvokeMethod, string.Empty);
                PerfSnapshotPayload payload = SnapshotAggregator.BuildSnapshot(transfer);

                if (isEphemeral)
                {
                    Action<PerfSnapshotPayload> ephemeralHandler = OnEphemeralSnapshotCompleted;
                    if (ephemeralHandler != null)
                    {
                        ephemeralHandler(payload);
                    }
                    return;
                }

                string savedPath = SnapshotStore.Save(payload);

                Debug.Log("[UnityProfilerCli] Snapshot captured (" + payload.Meta.CaptureMode +
                          ", frames=" + payload.Meta.SampledFrames + ", spikes=" + payload.SpikeEvents.Count +
                          ") -> " + savedPath);

                Action<PerfSnapshotPayload, string> handler = OnSnapshotCompleted;
                if (handler != null)
                {
                    handler(payload, savedPath);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError("[UnityProfilerCli] Failed to finalize runtime snapshot: " + ex);
                NotifySnapshotFailed("Failed to finalize runtime snapshot: " + ex.Message);
            }
        }

        private static void NotifySnapshotFailed(string errorMessage)
        {
            Action<string> failedHandler = OnSnapshotFailed;
            if (failedHandler != null)
            {
                try { failedHandler(errorMessage ?? "Unknown capture failure."); } catch (Exception) { }
            }
        }

        /// <summary>
        /// 在采样开始时记录场景中所有 <c>MeshRenderer</c> 的初始世界坐标与层级路径，
        /// 用于结束后判定哪些物体在运行时发生了位移（辅助静态批处理误标检测）。
        /// </summary>
        private static void RecordInitialRendererPositions()
        {
            MeshRenderer[] renderers = UnityVersionCompat.FindAllSceneObjects<MeshRenderer>();
            for (int i = 0; i < renderers.Length; i++)
            {
                MeshRenderer mr = renderers[i];
                if (mr == null)
                {
                    continue;
                }
                string key = UnityVersionCompat.GetObjectKey(mr);
                _initialRendererPositions[key] = mr.transform.position;
                _rendererPaths[key] = UnityVersionCompat.GetHierarchyPath(mr.transform);
            }
        }

        /// <summary>
        /// 对比采样结束时场景各 <c>MeshRenderer</c> 与初始位置的平方距离（阈值 <c>0.0001</c>，即位移大于 0.01m），
        /// 返回运行时发生移动的物体层级路径列表。
        /// </summary>
        private static List<string> CollectMovedObjectPaths()
        {
            List<string> moved = new List<string>();
            MeshRenderer[] renderers = UnityVersionCompat.FindAllSceneObjects<MeshRenderer>();
            for (int i = 0; i < renderers.Length; i++)
            {
                MeshRenderer mr = renderers[i];
                if (mr == null)
                {
                    continue;
                }
                string key = UnityVersionCompat.GetObjectKey(mr);
                Vector3 initialPos;
                if (_initialRendererPositions.TryGetValue(key, out initialPos))
                {
                    if ((mr.transform.position - initialPos).sqrMagnitude > 0.0001f)
                    {
                        string path;
                        if (_rendererPaths.TryGetValue(key, out path))
                        {
                            moved.Add(path);
                        }
                    }
                }
            }
            return moved;
        }

        /// <summary>
        /// 释放当前采样会话持有的 UI 事件监听、全部 <c>ProfilerRecorder</c> 与 <see cref="SamplingConditionGuard"/>，
        /// 并将 <c>_isCapturing</c> 复位为 <c>false</c>。
        /// </summary>
        private static void CleanupCaptureSession()
        {
            Application.logMessageReceived -= HandleRuntimeLogMessage;
            bool shouldEndLuaProbe = _luaRuntimeAllowed;
            _isCapturing = false;
            _luaRuntimeAllowed = false;
            _requestLuaDeepHook = false;
            _scanLuaBridgeEnabled = false;
            _luaHookActive = false;
            if (shouldEndLuaProbe)
            {
                LuaRuntimeProbeClient.EndSession();
            }

            if (_uiTagger != null)
            {
                _uiTagger.Dispose();
                _uiTagger = null;
            }

            UnityVersionCompat.SafeDisposeRecorder(ref _batchesRecorder);
            UnityVersionCompat.SafeDisposeRecorder(ref _setPassRecorder);
            UnityVersionCompat.SafeDisposeRecorder(ref _drawCallsRecorder);
            UnityVersionCompat.SafeDisposeRecorder(ref _trianglesRecorder);
            UnityVersionCompat.SafeDisposeRecorder(ref _totalMemRecorder);
            UnityVersionCompat.SafeDisposeRecorder(ref _textureMemRecorder);
            UnityVersionCompat.SafeDisposeRecorder(ref _meshMemRecorder);

            if (_guard != null)
            {
                _guard.Dispose();
                _guard = null;
            }
        }

        private static void HandleRuntimeLogMessage(string condition, string stackTrace, LogType type)
        {
            if (!_isCapturing) return;
            RuntimeCaptureHelpers.RecordError(condition, stackTrace, type, Time.realtimeSinceStartup - _startRealtime);
        }

        /// <summary>
        /// 计算可选计数器的平均值；若无有效样本则返回 <c>null</c> 以区分“计数器不可用”和“真实为 0”。
        /// </summary>
        /// <param name="sum">累计总和。</param>
        /// <param name="sampleCount">有效采样次数。</param>
        /// <param name="decimals">保留的小数位数。</param>
        /// <returns>四舍五入后的均值或 <c>null</c>。</returns>
        public static float? ComputeOptionalAverage(double sum, int sampleCount, int decimals)
        {
            if (sampleCount <= 0) return null;
            return (float)Math.Round(sum / sampleCount, decimals);
        }

        /// <summary>
        /// 在有效帧索引范围内查找指标最接近目标值的帧（直接委托至 <see cref="ProfilerFrameInspector.FindFrameClosestToValueInRange"/>）。
        /// </summary>
        public static int FindFrameClosestToValueInRange(
            List<float> values,
            List<int> frameIndices,
            float target,
            int minValidFrame,
            int maxValidFrame)
        {
            return ProfilerFrameInspector.FindFrameClosestToValueInRange(values, frameIndices, target, minValidFrame, maxValidFrame);
        }

        /// <summary>
        /// 追加帧样本并通过 2 合 1 Max-Pool 折峰策略将总数控制在 <paramref name="maxFrames"/> 以内。
        /// 不同于 FIFO 尾部淘汰，该方法可保留从 <c>t=0</c> 至结束的完整录制时间跨度，
        /// 即使在超过 10,000 帧的长录制中也能严格留存早期的卡顿峰值。
        /// </summary>
        /// <param name="timeline">目标时间轴列表。</param>
        /// <param name="sample">待追加的新帧样本。</param>
        /// <param name="maxFrames">时间轴最大容量（内部下限钳制为 32）。</param>
        public static void AppendTimelineWithMaxPoolFold(List<FrameTimelineSample> timeline, FrameTimelineSample sample, int maxFrames)
        {
            if (timeline == null || sample == null) return;
            int cap = Math.Max(32, maxFrames);
            if (timeline.Count >= cap)
            {
                // 相邻两帧两两比较，仅保留得分较高（卡顿/峰值更严重）的一帧，压缩后长度减半。
                int foldedCount = timeline.Count / 2;
                List<FrameTimelineSample> folded = new List<FrameTimelineSample>(foldedCount + 1);
                for (int i = 0; i < foldedCount; i++)
                {
                    FrameTimelineSample a = timeline[i * 2];
                    FrameTimelineSample b = timeline[i * 2 + 1];
                    folded.Add(ScoreTimelineSample(b) > ScoreTimelineSample(a) ? b : a);
                }
                if (timeline.Count % 2 == 1)
                {
                    folded.Add(timeline[timeline.Count - 1]);
                }
                timeline.Clear();
                timeline.AddRange(folded);
            }
            timeline.Add(sample);
        }

        /// <summary>
        /// 基于 Max-Pool 机制的时间轴降采样器：将长录制压缩至最多 <paramref name="maxPoints"/> 个桶，
        /// 严格保留每个桶内耗时最高或标记为 Spike 的峰值样本，并强制锚定所有已捕获的 <see cref="SpikeEventSample"/>。
        /// </summary>
        /// <param name="source">源时间轴样本列表。</param>
        /// <param name="maxPoints">目标最大点数（内部下限钳制为 16）。</param>
        /// <param name="anchorSpikes">可选：需要确保显式出现在输出时间轴上的卡顿事件列表。</param>
        /// <returns>降采样并锚定峰值后的新时间轴列表。</returns>
        public static List<FrameTimelineSample> DownsampleTimelinePreservingSpikes(
            List<FrameTimelineSample> source,
            int maxPoints,
            List<SpikeEventSample> anchorSpikes = null)
        {
            List<FrameTimelineSample> result = new List<FrameTimelineSample>();
            if (source == null || source.Count == 0)
            {
                return result;
            }

            int cap = Math.Max(16, maxPoints);
            if (source.Count <= cap)
            {
                for (int i = 0; i < source.Count; i++)
                {
                    result.Add(source[i]);
                }
            }
            else
            {
                float bucketSize = (float)source.Count / cap;
                for (int b = 0; b < cap; b++)
                {
                    int start = (int)Math.Floor(b * bucketSize);
                    int end = Math.Min(source.Count, (int)Math.Floor((b + 1) * bucketSize));
                    if (end <= start) end = Math.Min(source.Count, start + 1);

                    FrameTimelineSample best = source[start];
                    float bestScore = ScoreTimelineSample(best);
                    for (int i = start + 1; i < end; i++)
                    {
                        FrameTimelineSample cand = source[i];
                        float score = ScoreTimelineSample(cand);
                        if (score > bestScore)
                        {
                            best = cand;
                            bestScore = score;
                        }
                    }
                    result.Add(best);
                }
            }

            // 锚定保证：确保每条已捕获的 SpikeEventSample 都明确落点并高亮标记在持久化时间轴中。
            if (anchorSpikes != null && anchorSpikes.Count > 0 && result.Count > 0)
            {
                for (int s = 0; s < anchorSpikes.Count; s++)
                {
                    SpikeEventSample sp = anchorSpikes[s];
                    if (sp == null) continue;

                    int nearestIdx = 0;
                    int nearestDist = int.MaxValue;
                    for (int i = 0; i < result.Count; i++)
                    {
                        int d = Math.Abs(result[i].FrameIndex - sp.FrameIndex);
                        if (d < nearestDist)
                        {
                            nearestDist = d;
                            nearestIdx = i;
                        }
                    }

                    // 若该卡顿帧已存在则直接打标；否则在不覆盖已有卡顿点的前提下替换距离最近的普通点。
                    if (nearestDist == 0)
                    {
                        result[nearestIdx].IsSpike = true;
                    }
                    else if (!result[nearestIdx].IsSpike)
                    {
                        result[nearestIdx] = new FrameTimelineSample
                        {
                            FrameIndex = sp.FrameIndex,
                            ElapsedSeconds = sp.ElapsedSeconds,
                            PlayerLoopMs = sp.PlayerLoopMs,
                            GcAllocKB = sp.GcAllocKB,
                            IsSpike = true
                        };
                    }
                }
                result.Sort((a, b) => a.FrameIndex.CompareTo(b.FrameIndex));
            }

            return result;
        }

        /// <summary>
        /// 为时间轴样本计算用于折峰与降采样竞选的综合严重度分数：
        /// 显式卡顿帧附加 <c>100000f</c> 绝对高权重，确保不会在压缩中被普通帧覆盖。
        /// </summary>
        private static float ScoreTimelineSample(FrameTimelineSample s)
        {
            if (s == null) return -1f;
            return (s.IsSpike ? 100000f : 0f) + s.PlayerLoopMs + s.GcAllocKB * 0.1f;
        }
    }
}
