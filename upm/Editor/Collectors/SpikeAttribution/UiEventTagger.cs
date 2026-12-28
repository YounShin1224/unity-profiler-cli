using System;
using System.Collections.Generic;
using System.Reflection;
using YounShin.UnityProfilerCli.Editor.Core.Compat;
using UnityEditor;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace YounShin.UnityProfilerCli.Editor.Collectors.SpikeAttribution
{
    /// <summary>
    /// 单条用户交互事件记录，用于将卡顿峰值帧关联回最近触发的 UI 操作或手动标记。
    /// </summary>
    public class ActionEventRecord
    {
        /// <summary>事件发生时距离本次采样开始的实时秒数。</summary>
        public float ElapsedSeconds;
        /// <summary>可读的交互标签（例如按钮层级路径或手动标记文本）。</summary>
        public string Tag;
        /// <summary>与该事件关联的持久化回调或兜底推测出的业务方法列表。</summary>
        public List<string> PersistentCallbacks = new List<string>();
    }

    /// <summary>
    /// 在交互式卡顿录制（Interactive Spike Recording）期间跟踪用户 UI 操作
    /// （<c>Button</c>/<c>Toggle</c>/<c>Slider</c>/<c>Dropdown</c> 监听与持久化回调解析）、
    /// 手动标记，以及同时兼容新 Input System 与旧 Legacy Input Manager 的按键/点击事件。
    /// </summary>
    public sealed class UiEventTagger : IDisposable
    {
        /// <summary>内存中最保留的最近交互事件条数上限。</summary>
        private const int MaxStoredEvents = 128;
        /// <summary>Hierarchy 发生变更后，动态重扫新实例化 UI 控件的最小节流间隔（秒）。</summary>
        private const float DynamicRescanIntervalSeconds = 0.75f;

        // 按时间顺序追加的交互事件环形缓冲，超过 MaxStoredEvents 时从头部丢弃最早记录。
        private readonly List<ActionEventRecord> _events = new List<ActionEventRecord>();
        // 每个已注入监听器的卸载委托，Dispose 时统一回调以移除监听，避免遗留到场景对象上。
        private readonly List<Action> _detachActions = new List<Action>();
        // 已挂载组件的唯一键集合（类型前缀 + 对象键），用于增量扫描时跳过重复挂载。
        private readonly HashSet<string> _hookedComponentKeys = new HashSet<string>(StringComparer.Ordinal);
        // 采样开始时的 realtimeSinceStartup，作为事件相对时间戳的基准。
        private readonly float _startRealtime;
        // 上次动态重扫 UI 的实时时间，用于 0.75s 节流。
        private float _lastDynamicScanRealtime;
        // Hierarchy 变更脏标记；仅在 PollInputEvents 中按节流间隔消费，避免在回调里直接扫场景。
        private bool _hierarchyDirty;
        // 幂等释放标记，防止 Dispose 重复执行卸载逻辑。
        private bool _disposed;
        // EventSystem 上一次选中的对象，用于检测选中项切换事件。
        private GameObject _lastSelectedGo;

#if UPC_HAS_INPUT_SYSTEM && !ENABLE_LEGACY_INPUT_MANAGER
        // 仅启用新 Input System 且关闭旧输入管理器时，通过反射缓存 Keyboard/Mouse/ButtonControl 属性避免硬依赖程序集。
        private PropertyInfo _keyboardCurrentProp;
        private PropertyInfo _keyboardAnyKeyProp;
        private PropertyInfo _buttonWasPressedProp;
        private PropertyInfo _mouseCurrentProp;
        private PropertyInfo _mouseLeftButtonProp;
        private bool _inputSystemReflectionInit;
#endif

        /// <summary>
        /// 初始化交互事件标记器，立即挂载当前场景已有 UI 控件并订阅场景加载与 Hierarchy 变更通知。
        /// </summary>
        /// <param name="startRealtime">采样启动时的 <c>Time.realtimeSinceStartup</c> 基准时间戳。</param>
        public UiEventTagger(float startRealtime)
        {
            _startRealtime = startRealtime;
            _lastDynamicScanRealtime = startRealtime;
            _hierarchyDirty = false;
            AttachSceneUiListeners();
            SceneManager.sceneLoaded += HandleSceneLoaded;
            EditorApplication.hierarchyChanged += HandleHierarchyChanged;
        }

        /// <summary>
        /// 响应编辑器 Hierarchy 变更事件，仅置脏标记而不在回调中直接扫描场景以降低卡顿开销。
        /// </summary>
        private void HandleHierarchyChanged()
        {
            if (!_disposed)
            {
                _hierarchyDirty = true;
            }
        }

        /// <summary>
        /// 响应新场景加载完成事件，立即清除脏标记并补挂新场景内的 UI 控件监听。
        /// </summary>
        /// <param name="scene">已加载的场景。</param>
        /// <param name="mode">场景加载模式。</param>
        private void HandleSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (!_disposed)
            {
                _hierarchyDirty = false;
                RefreshDynamicUiListeners();
            }
        }

        /// <summary>
        /// 增量挂载运行时动态实例化的 UI 控件（例如动态弹出的 Prefab 菜单、背包、对话框），
        /// 通过对象唯一键跳过已挂载的实例以避免重复监听。
        /// </summary>
        /// <returns>本次新成功挂载监听器的 UI 控件数量。</returns>
        public int RefreshDynamicUiListeners()
        {
            int added = 0;

            Button[] buttons = UnityVersionCompat.FindAllSceneObjects<Button>();
            for (int i = 0; i < buttons.Length; i++)
            {
                Button btn = buttons[i];
                if (btn == null) continue;
                // 使用类型前缀 "B:" + UnityVersionCompat.GetObjectKey 去重，防止不同组件共享 ID 发生冲突。
                string key = "B:" + UnityVersionCompat.GetObjectKey(btn);
                if (!_hookedComponentKeys.Add(key)) continue;

                string path = UnityVersionCompat.GetHierarchyPath(btn.transform);
                UnityAction handler = () =>
                {
                    List<string> callbacks = ExtractPersistentCallbacks(btn.onClick);
                    AppendRuntimeHandlerFallback(btn.gameObject, callbacks);
                    RecordEvent("UI Click: " + path, callbacks);
                };
                btn.onClick.AddListener(handler);
                _detachActions.Add(() =>
                {
                    if (btn != null) btn.onClick.RemoveListener(handler);
                });
                added++;
            }

            Toggle[] toggles = UnityVersionCompat.FindAllSceneObjects<Toggle>();
            for (int i = 0; i < toggles.Length; i++)
            {
                Toggle toggle = toggles[i];
                if (toggle == null) continue;
                string key = "T:" + UnityVersionCompat.GetObjectKey(toggle);
                if (!_hookedComponentKeys.Add(key)) continue;

                string path = UnityVersionCompat.GetHierarchyPath(toggle.transform);
                UnityAction<bool> handler = (val) =>
                {
                    List<string> callbacks = ExtractPersistentCallbacks(toggle.onValueChanged);
                    AppendRuntimeHandlerFallback(toggle.gameObject, callbacks);
                    RecordEvent("UI Toggle (" + (val ? "On" : "Off") + "): " + path, callbacks);
                };
                toggle.onValueChanged.AddListener(handler);
                _detachActions.Add(() =>
                {
                    if (toggle != null) toggle.onValueChanged.RemoveListener(handler);
                });
                added++;
            }

            Slider[] sliders = UnityVersionCompat.FindAllSceneObjects<Slider>();
            for (int i = 0; i < sliders.Length; i++)
            {
                Slider slider = sliders[i];
                if (slider == null) continue;
                string key = "S:" + UnityVersionCompat.GetObjectKey(slider);
                if (!_hookedComponentKeys.Add(key)) continue;

                string path = UnityVersionCompat.GetHierarchyPath(slider.transform);
                UnityAction<float> handler = (val) =>
                {
                    List<string> callbacks = ExtractPersistentCallbacks(slider.onValueChanged);
                    AppendRuntimeHandlerFallback(slider.gameObject, callbacks);
                    RecordEvent("UI Slider: " + path, callbacks);
                };
                slider.onValueChanged.AddListener(handler);
                _detachActions.Add(() =>
                {
                    if (slider != null) slider.onValueChanged.RemoveListener(handler);
                });
                added++;
            }

            Dropdown[] dropdowns = UnityVersionCompat.FindAllSceneObjects<Dropdown>();
            for (int i = 0; i < dropdowns.Length; i++)
            {
                Dropdown dd = dropdowns[i];
                if (dd == null) continue;
                string key = "D:" + UnityVersionCompat.GetObjectKey(dd);
                if (!_hookedComponentKeys.Add(key)) continue;

                string path = UnityVersionCompat.GetHierarchyPath(dd.transform);
                UnityAction<int> handler = (idx) =>
                {
                    List<string> callbacks = ExtractPersistentCallbacks(dd.onValueChanged);
                    AppendRuntimeHandlerFallback(dd.gameObject, callbacks);
                    RecordEvent("UI Dropdown[" + idx + "]: " + path, callbacks);
                };
                dd.onValueChanged.AddListener(handler);
                _detachActions.Add(() =>
                {
                    if (dd != null) dd.onValueChanged.RemoveListener(handler);
                });
                added++;
            }

            return added;
        }

        /// <summary>
        /// 挂载当前场景中所有可交互 UI 控件的监听器（直接委托至 <see cref="RefreshDynamicUiListeners"/>）。
        /// </summary>
        public void AttachSceneUiListeners()
        {
            RefreshDynamicUiListeners();
        }

        /// <summary>
        /// 每帧/每次 EditorUpdate 轮询动态 UI 挂载需求、<c>EventSystem</c> 选中项变化及键鼠输入事件。
        /// </summary>
        public void PollInputEvents()
        {
            if (_disposed)
            {
                return;
            }

            // 仅当 Hierarchy 实际发生变化且距上次扫描超过节流间隔（0.75s）时才重扫 UI，
            // 保证静态场景下的轮询开销几乎为零，同时避免动态频繁 Instantiate 引起自身采样抖动。
            float nowRealtime = Time.realtimeSinceStartup;
            if (_hierarchyDirty && nowRealtime - _lastDynamicScanRealtime >= DynamicRescanIntervalSeconds)
            {
                _lastDynamicScanRealtime = nowRealtime;
                _hierarchyDirty = false;
                RefreshDynamicUiListeners();
            }

            EventSystem es = EventSystem.current;
            if (es != null && es.currentSelectedGameObject != null && es.currentSelectedGameObject != _lastSelectedGo)
            {
                _lastSelectedGo = es.currentSelectedGameObject;
                string selectedPath = UnityVersionCompat.GetHierarchyPath(_lastSelectedGo.transform);
                List<string> fallbackCbs = new List<string>();
                AppendRuntimeHandlerFallback(_lastSelectedGo, fallbackCbs);
                RecordEvent("UI Select: " + selectedPath, fallbackCbs);
            }

            // 输入系统双模式兼容：优先旧版 Input Manager，仅启用新版 Input System 时走反射轮询。
#if ENABLE_LEGACY_INPUT_MANAGER
            if (Input.GetMouseButtonDown(0))
            {
                string selected = _lastSelectedGo != null ? UnityVersionCompat.GetHierarchyPath(_lastSelectedGo.transform) : "GameView";
                RecordEvent("MouseDown(L): " + selected, null);
            }
            else if (Input.anyKeyDown)
            {
                string chars = Input.inputString;
                string label = !string.IsNullOrEmpty(chars) ? "KeyDown: " + chars.Trim() : "KeyDown";
                RecordEvent(label, null);
            }
#elif UPC_HAS_INPUT_SYSTEM
            PollNewInputSystemViaReflection();
#endif
        }

#if UPC_HAS_INPUT_SYSTEM && !ENABLE_LEGACY_INPUT_MANAGER
        /// <summary>
        /// 在纯新 Input System 工程中，通过延迟反射读取鼠标左键与键盘任意键的 <c>wasPressedThisFrame</c> 状态，
        /// 避免对 <c>Unity.InputSystem</c> 程序集产生编译期硬依赖。
        /// </summary>
        private void PollNewInputSystemViaReflection()
        {
            if (!_inputSystemReflectionInit)
            {
                _inputSystemReflectionInit = true;
                Type keyboardType = Type.GetType("UnityEngine.InputSystem.Keyboard, Unity.InputSystem");
                Type mouseType = Type.GetType("UnityEngine.InputSystem.Mouse, Unity.InputSystem");
                if (keyboardType != null)
                {
                    _keyboardCurrentProp = keyboardType.GetProperty("current", BindingFlags.Public | BindingFlags.Static);
                    _keyboardAnyKeyProp = keyboardType.GetProperty("anyKey", BindingFlags.Public | BindingFlags.Instance);
                }
                if (mouseType != null)
                {
                    _mouseCurrentProp = mouseType.GetProperty("current", BindingFlags.Public | BindingFlags.Static);
                    _mouseLeftButtonProp = mouseType.GetProperty("leftButton", BindingFlags.Public | BindingFlags.Instance);
                }
                Type btnCtrlType = Type.GetType("UnityEngine.InputSystem.Controls.ButtonControl, Unity.InputSystem");
                if (btnCtrlType != null)
                {
                    _buttonWasPressedProp = btnCtrlType.GetProperty("wasPressedThisFrame", BindingFlags.Public | BindingFlags.Instance);
                }
            }

            if (_buttonWasPressedProp == null)
            {
                return;
            }

            try
            {
                if (_mouseCurrentProp != null && _mouseLeftButtonProp != null)
                {
                    object mouse = _mouseCurrentProp.GetValue(null, null);
                    if (mouse != null)
                    {
                        object leftBtn = _mouseLeftButtonProp.GetValue(mouse, null);
                        if (leftBtn != null && (bool)_buttonWasPressedProp.GetValue(leftBtn, null))
                        {
                            string selected = _lastSelectedGo != null ? UnityVersionCompat.GetHierarchyPath(_lastSelectedGo.transform) : "GameView";
                            RecordEvent("MouseDown(L): " + selected, null);
                            return;
                        }
                    }
                }

                if (_keyboardCurrentProp != null && _keyboardAnyKeyProp != null)
                {
                    object kb = _keyboardCurrentProp.GetValue(null, null);
                    if (kb != null)
                    {
                        object anyKey = _keyboardAnyKeyProp.GetValue(kb, null);
                        if (anyKey != null && (bool)_buttonWasPressedProp.GetValue(anyKey, null))
                        {
                            RecordEvent("KeyDown (InputSystem)", null);
                        }
                    }
                }
            }
            catch (Exception)
            {
                // 反射读取失败属于非致命问题，不影响已挂载的 UI 控件事件监听继续工作。
            }
        }
#endif

        /// <summary>
        /// 手动在当前时间点插入一条自定义交互标记（如“打开背包”、“切换副本”）。
        /// </summary>
        /// <param name="label">标记文本；为空时使用默认标签 <c>"Manual Mark"</c>。</param>
        public void AddManualMark(string label)
        {
            string clean = string.IsNullOrEmpty(label) ? "Manual Mark" : "Mark: " + label.Trim();
            RecordEvent(clean, null);
        }

        /// <summary>
        /// 逆序检索目标卡顿时刻之前回看窗口内的交互事件标签与关联回调方法。
        /// </summary>
        /// <param name="eventElapsedSeconds">卡顿帧发生时距离采样开始的秒数。</param>
        /// <param name="lookbackWindowSeconds">向前关联事件的时间窗口长度（秒）。</param>
        /// <param name="tags">输出：带时间戳前缀的去重事件标签列表。</param>
        /// <param name="callbacks">输出：去重后的候选回调方法名列表。</param>
        public void GetRecentContext(
            float eventElapsedSeconds,
            float lookbackWindowSeconds,
            out List<string> tags,
            out List<string> callbacks)
        {
            tags = new List<string>();
            callbacks = new List<string>();
            HashSet<string> tagSet = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> cbSet = new HashSet<string>(StringComparer.Ordinal);

            float minTime = eventElapsedSeconds - lookbackWindowSeconds;
            for (int i = _events.Count - 1; i >= 0; i--)
            {
                ActionEventRecord rec = _events[i];
                // 事件按时间单调追加，一旦早于窗口下界即可提前终止扫描。
                if (rec.ElapsedSeconds < minTime)
                {
                    break;
                }
                // 容忍 50ms 的时钟微偏差，但忽略明显晚于当前卡顿帧的事件。
                if (rec.ElapsedSeconds > eventElapsedSeconds + 0.05f)
                {
                    continue;
                }

                string formatted = "[" + rec.ElapsedSeconds.ToString("F2") + "s] " + rec.Tag;
                if (tagSet.Add(formatted))
                {
                    tags.Add(formatted);
                }

                for (int j = 0; j < rec.PersistentCallbacks.Count; j++)
                {
                    string cb = rec.PersistentCallbacks[j];
                    if (cbSet.Add(cb))
                    {
                        callbacks.Add(cb);
                    }
                }
            }
        }

        /// <summary>
        /// 将单条交互事件追加至有界列表，超出 <see cref="MaxStoredEvents"/> 时按 FIFO 丢弃最早记录。
        /// </summary>
        /// <param name="tag">事件标签。</param>
        /// <param name="callbacks">关联的回调方法列表，可为空。</param>
        private void RecordEvent(string tag, List<string> callbacks)
        {
            float elapsed = Mathf.Max(0f, Time.realtimeSinceStartup - _startRealtime);
            ActionEventRecord rec = new ActionEventRecord
            {
                ElapsedSeconds = elapsed,
                Tag = tag
            };
            if (callbacks != null && callbacks.Count > 0)
            {
                rec.PersistentCallbacks.AddRange(callbacks);
            }

            _events.Add(rec);
            if (_events.Count > MaxStoredEvents)
            {
                _events.RemoveAt(0);
            }
        }

        /// <summary>
        /// 提取 <c>UnityEventBase</c> 上在 Inspector 中序列化的持久化监听目标与方法名。
        /// </summary>
        /// <param name="unityEvent">待检查的 Unity 事件对象。</param>
        /// <returns>格式为 <c>FullTypeName.MethodName</c> 的持久化回调列表。</returns>
        public static List<string> ExtractPersistentCallbacks(UnityEventBase unityEvent)
        {
            List<string> results = new List<string>();
            if (unityEvent == null)
            {
                return results;
            }

            int count = unityEvent.GetPersistentEventCount();
            for (int i = 0; i < count; i++)
            {
                UnityEngine.Object target = unityEvent.GetPersistentTarget(i);
                string methodName = unityEvent.GetPersistentMethodName(i);
                if (target != null && !string.IsNullOrEmpty(methodName))
                {
                    results.Add(target.GetType().FullName + "." + methodName);
                }
            }
            return results;
        }

        /// <summary>
        /// 当回调通过 C# 代码的 <c>AddListener()</c> 或 <c>IPointerClickHandler</c> 动态绑定
        /// （Inspector 中不存在持久化目标）时，回退扫描该物体及其直接父面板上的自定义 <c>MonoBehaviour</c> 作为候选处理器。
        /// </summary>
        /// <param name="go">触发交互的 UI <c>GameObject</c>。</param>
        /// <param name="callbacks">候选回调输出列表；仅在当前列表为空时执行兜底收集。</param>
        private static void AppendRuntimeHandlerFallback(GameObject go, List<string> callbacks)
        {
            if (go == null || callbacks == null || callbacks.Count > 0)
            {
                return;
            }

            MonoBehaviour[] localBehaviours = go.GetComponents<MonoBehaviour>();
            CollectCustomHandlerTypes(localBehaviours, callbacks);

            // 若按钮本体上未挂载业务脚本，则继续检查直接父级（常见于 Panel 管理子按钮的场景）。
            if (callbacks.Count == 0 && go.transform.parent != null)
            {
                MonoBehaviour[] parentBehaviours = go.transform.parent.GetComponents<MonoBehaviour>();
                CollectCustomHandlerTypes(parentBehaviours, callbacks);
            }
        }

        /// <summary>
        /// 从组件数组中筛选非引擎/非 TMPro 命名空间的自定义脚本类型并生成候选方法标签（最多 3 个）。
        /// </summary>
        /// <param name="behaviours">待筛选的 <c>MonoBehaviour</c> 数组。</param>
        /// <param name="output">用于追加候选方法名的输出列表。</param>
        private static void CollectCustomHandlerTypes(MonoBehaviour[] behaviours, List<string> output)
        {
            if (behaviours == null) return;
            for (int i = 0; i < behaviours.Length && output.Count < 3; i++)
            {
                MonoBehaviour mb = behaviours[i];
                if (mb == null) continue;
                Type t = mb.GetType();
                string ns = t.Namespace ?? string.Empty;
                if (ns.StartsWith("UnityEngine", StringComparison.Ordinal) ||
                    ns.StartsWith("TMPro", StringComparison.Ordinal))
                {
                    continue;
                }

                // 实现 IPointerClickHandler 时优先提示 OnPointerClick，否则统一提示 OnClick 作为检索锚点。
                string suffix = mb is IPointerClickHandler ? ".OnPointerClick" : ".OnClick";
                string entry = t.FullName + suffix;
                if (!output.Contains(entry))
                {
                    output.Add(entry);
                }
            }
        }

        /// <summary>
        /// 幂等取消订阅场景/Hierarchy 事件并安全卸载所有已动态注入的 UI 监听器。
        /// </summary>
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            SceneManager.sceneLoaded -= HandleSceneLoaded;
            EditorApplication.hierarchyChanged -= HandleHierarchyChanged;

            for (int i = 0; i < _detachActions.Count; i++)
            {
                try
                {
                    _detachActions[i]();
                }
                catch (Exception)
                {
                    // 忽略退出播放模式时已被销毁的场景对象所引发的异常。
                }
            }
            _detachActions.Clear();
            _hookedComponentKeys.Clear();
        }
    }
}
