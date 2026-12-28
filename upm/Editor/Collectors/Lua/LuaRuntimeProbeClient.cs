using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using YounShin.UnityProfilerCli.Editor.Core.Models;
using YounShin.UnityProfilerCli.Editor.Core.Storage;

namespace YounShin.UnityProfilerCli.Editor.Collectors.Lua
{
    /// <summary>
    /// Editor 侧零依赖反射探针客户端：在 PlayMode 采样期间自动探测宿主工程是否导入了可选
    /// <c>Samples~/LuaRuntimeProbe</c>（<c>YounShin.UnityProfilerCli.LuaProbe.LuaRuntimeBridge</c>），
    /// 若已接入则采样 Lua VM 堆内存（<c>collectgarbage("count")</c>）与热点函数列表；未接入时全 O(1) 空返回。
    /// </summary>
    public static class LuaRuntimeProbeClient
    {
        private const string BridgeTypeName = "YounShin.UnityProfilerCli.LuaProbe.LuaRuntimeBridge";

        private static bool _resolved;
        private static int _lastScannedAssemblyCount = -1;
        private static MethodInfo _beginSessionMethod;
        private static MethodInfo _isHookActiveMethod;
        private static MethodInfo _getFrameworkMethod;
        private static MethodInfo _sampleMemoryMethod;
        private static MethodInfo _drainHotspotsMethod;
        private static MethodInfo _endSessionMethod;
        private static readonly object[] _sampleArgsBuffer = new object[1];

        /// <summary>当前宿主工程是否检测到可用的可选 Lua 运行时探针。</summary>
        public static bool IsProbeAvailable
        {
            get
            {
                EnsureResolved();
                return _beginSessionMethod != null || _sampleMemoryMethod != null;
            }
        }

        /// <summary>当前探针是否已实际激活 <c>debug.sethook</c>（兼容 PlayMode 延迟 Attach 场景）。</summary>
        public static bool IsHookActive
        {
            get
            {
                EnsureResolved();
                if (_isHookActiveMethod == null)
                {
                    return false;
                }
                try
                {
                    object ret = _isHookActiveMethod.Invoke(null, null);
                    return ret is bool && (bool)ret;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        /// <summary>当前探针已绑定的规范化 Lua 框架标识（未绑定时返回 "None"）。</summary>
        public static string AttachedFrameworkName
        {
            get
            {
                EnsureResolved();
                if (_getFrameworkMethod == null)
                {
                    return "None";
                }
                try
                {
                    string name = _getFrameworkMethod.Invoke(null, null) as string;
                    return string.IsNullOrEmpty(name) ? "None" : name;
                }
                catch (Exception)
                {
                    return "None";
                }
            }
        }

        private static readonly string[] CommonLuaFrameworkDirs = new string[]
        {
            "Assets/XLua",
            "Assets/ToLua",
            "Assets/SLua",
            "Assets/NLua",
            "Assets/MoonSharp",
            "Assets/LuaFramework",
            "Assets/Plugins/XLua",
            "Assets/Plugins/ToLua",
            "Assets/Plugins/SLua",
            "Assets/Plugins/Lua"
        };

        /// <summary>
        /// Fast O(1) heuristic check for whether a common Lua framework folder exists in the project.
        /// </summary>
        public static bool HasInstalledLuaFrameworkDirectory()
        {
            string root = PerfStoragePaths.ProjectRoot;
            for (int i = 0; i < CommonLuaFrameworkDirs.Length; i++)
            {
                if (Directory.Exists(Path.Combine(root, CommonLuaFrameworkDirs[i])))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>重置反射缓存（仅在测试或手动刷新时调用）。</summary>
        public static void ResetCache()
        {
            _resolved = false;
            _lastScannedAssemblyCount = -1;
            _beginSessionMethod = null;
            _isHookActiveMethod = null;
            _getFrameworkMethod = null;
            _sampleMemoryMethod = null;
            _drainHotspotsMethod = null;
            _endSessionMethod = null;
        }

        /// <summary>
        /// 通知探针开启采样会话；返回探针实际是否成功激活了 <c>debug.sethook</c> 深度热点追踪。
        /// </summary>
        /// <param name="enableDeepHook">是否请求启用 debug.sethook（会显著放大 Lua 耗时）。</param>
        /// <returns>若探针存在且成功激活了深度 Hook 则返回 true，否则返回 false。</returns>
        public static bool BeginSession(bool enableDeepHook)
        {
            EnsureResolved();
            if (_beginSessionMethod == null)
            {
                return false;
            }

            try
            {
                object ret = _beginSessionMethod.Invoke(null, new object[] { enableDeepHook });
                return ret is bool && (bool)ret;
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning("[UnityProfilerCli] Lua probe BeginSession failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 尝试通过可选探针读取当前 Lua VM 堆内存（KB，源自 <c>collectgarbage("count")</c>）。
        /// </summary>
        /// <param name="memoryKB">输出当前 Lua VM 堆内存（KB）。</param>
        /// <returns>探针已绑定且成功读取有效非负值时返回 true。</returns>
        public static bool TrySampleLuaMemoryKB(out float memoryKB)
        {
            memoryKB = 0f;
            EnsureResolved();
            if (_sampleMemoryMethod == null)
            {
                return false;
            }

            try
            {
                _sampleArgsBuffer[0] = 0f;
                object ok = _sampleMemoryMethod.Invoke(null, _sampleArgsBuffer);
                if (ok is bool && (bool)ok && _sampleArgsBuffer[0] is float)
                {
                    float val = (float)_sampleArgsBuffer[0];
                    if (val >= 0f && !float.IsNaN(val) && !float.IsInfinity(val))
                    {
                        memoryKB = val;
                        return true;
                    }
                }
            }
            catch (Exception)
            {
                // 探针采样异常不得中断主采集器
            }
            return false;
        }

        /// <summary>
        /// 提取并清空探针在本次采样期间收集的 Top Lua 热点函数记录。
        /// 约定每条字符串格式：<c>fileOrModule|funcName|line|totalMs|calls</c>。
        /// </summary>
        /// <param name="maxCount">最多返回的条目数。</param>
        /// <returns>解析后的热点条目列表；未安装探针时返回空列表。</returns>
        public static List<LuaRuntimeHotspotEntry> DrainTopLuaHotspots(int maxCount)
        {
            List<LuaRuntimeHotspotEntry> result = new List<LuaRuntimeHotspotEntry>();
            EnsureResolved();
            if (_drainHotspotsMethod == null || maxCount <= 0)
            {
                return result;
            }

            try
            {
                string[] raw = _drainHotspotsMethod.Invoke(null, new object[] { maxCount }) as string[];
                if (raw == null || raw.Length == 0)
                {
                    return result;
                }

                for (int i = 0; i < raw.Length; i++)
                {
                    LuaRuntimeHotspotEntry parsed = ParseProbeHotspotRow(raw[i]);
                    if (parsed != null)
                    {
                        result.Add(parsed);
                    }
                }
            }
            catch (Exception)
            {
                // 静默忽略探针提取异常
            }
            return result;
        }

        /// <summary>
        /// 通知探针结束采样会话并卸载所有临时 Hook，防止退出录制后残留开销。
        /// </summary>
        public static void EndSession()
        {
            EnsureResolved();
            if (_endSessionMethod == null)
            {
                return;
            }

            try
            {
                _endSessionMethod.Invoke(null, null);
            }
            catch (Exception)
            {
                // 静默容错
            }
        }

        /// <summary>
        /// 解析单条探针热点行（格式：<c>fileOrModule|funcName|line|totalMs|calls</c>）。
        /// </summary>
        public static LuaRuntimeHotspotEntry ParseProbeHotspotRow(string row)
        {
            if (string.IsNullOrEmpty(row))
            {
                return null;
            }

            string[] parts = row.Split('|');
            if (parts.Length < 2)
            {
                return null;
            }

            string fileHint = parts[0].Trim();
            string funcName = parts[1].Trim();
            if (string.IsNullOrEmpty(fileHint) && string.IsNullOrEmpty(funcName))
            {
                return null;
            }

            int line = 0;
            if (parts.Length >= 3) int.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out line);
            float totalMs = 0f;
            if (parts.Length >= 4) float.TryParse(parts[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out totalMs);
            int calls = 0;
            if (parts.Length >= 5) int.TryParse(parts[4].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out calls);

            string detail = "Lua probe hotspot";
            if (totalMs > 0f || calls > 0)
            {
                detail = string.Format(
                    CultureInfo.InvariantCulture,
                    "Lua probe hotspot ({0:F2}ms, {1} calls)",
                    totalMs,
                    calls);
            }

            return new LuaRuntimeHotspotEntry
            {
                FileOrModuleHint = fileHint,
                FunctionName = funcName,
                LineNumber = Math.Max(0, line),
                Detail = detail
            };
        }

        private static void EnsureResolved()
        {
            if (_resolved)
            {
                return;
            }

            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            if (_lastScannedAssemblyCount == assemblies.Length)
            {
                return;
            }
            _lastScannedAssemblyCount = assemblies.Length;

            for (int i = 0; i < assemblies.Length; i++)
            {
                Type t = assemblies[i].GetType(BridgeTypeName, false);
                if (t == null) continue;

                const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
                _beginSessionMethod = t.GetMethod("BeginSession", flags);
                _isHookActiveMethod = t.GetMethod("IsHookActive", flags);
                _getFrameworkMethod = t.GetMethod("GetAttachedFrameworkName", flags);
                _sampleMemoryMethod = t.GetMethod("TrySampleLuaMemoryKB", flags);
                _drainHotspotsMethod = t.GetMethod("DrainTopLuaHotspots", flags);
                _endSessionMethod = t.GetMethod("EndSession", flags);
                _resolved = true;
                return;
            }
        }
    }
}
