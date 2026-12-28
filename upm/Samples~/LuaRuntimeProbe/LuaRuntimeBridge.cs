using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace YounShin.UnityProfilerCli.LuaProbe
{
    /// <summary>
    /// Optional multi-framework Lua runtime probe bridge (located in Samples~/LuaRuntimeProbe, zero third-party Lua DLL dependencies).
    /// Call LuaRuntimeBridge.Attach(myLuaVm) once after initializing your Lua VM to enable:
    /// 1) Lua VM heap sampling via collectgarbage("count") on native C/LuaJIT VMs (xLua, ToLua, SLua, NLua);
    /// 2) Optional debug.sethook hotspot ranking (compatible with Lua 5.1 / LuaJIT / 5.2 / 5.3 / 5.4, preserving existing hooks).
    /// </summary>
    public static class LuaRuntimeBridge
    {
        private static readonly List<Func<ILuaVmAdapter>> CustomAdapterFactories = new List<Func<ILuaVmAdapter>>();

        private static ILuaVmAdapter _activeAdapter;
        private static bool _hookInstalled;
        private static bool _sessionRequested;
        private static bool _pendingDeepHook;
        private static bool _sessionHookActive;
        private static bool _loggedInstallWarning;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticStateOnPlayModeEnter()
        {
            if (_activeAdapter != null)
            {
                try { DetachInternal(true); } catch (Exception) { }
            }
            _activeAdapter = null;
            _hookInstalled = false;
            _sessionRequested = false;
            _pendingDeepHook = false;
            _sessionHookActive = false;
            _loggedInstallWarning = false;
        }

        // Cross-version Lua probe script (Lua 5.1 / LuaJIT / 5.2 / 5.3 / 5.4):
        // handles tail return, recursion depth > 256, pcall unwind, and preserves any existing debug.sethook.
        private const string EmbeddedProbeLua =
            "local _upc = rawget(_G, '__UPC_PROBE__')\n" +
            "if not _upc then\n" +
            "    _upc = {\n" +
            "        active = false,\n" +
            "        paused = false,\n" +
            "        hookInstalledByUs = false,\n" +
            "        prevHook = nil,\n" +
            "        prevMask = nil,\n" +
            "        prevCount = nil,\n" +
            "        stats = {},\n" +
            "        stack = {},\n" +
            "        overflowDepth = 0\n" +
            "    }\n" +
            "    rawset(_G, '__UPC_PROBE__', _upc)\n" +
            "    local function normalize_src(src)\n" +
            "        if not src or src == '' then return 'unknown' end\n" +
            "        local inner = string.match(src, '^%[string \"(.*)\"%]$')\n" +
            "        if inner and inner ~= '' then src = inner end\n" +
            "        local first = string.sub(src, 1, 1)\n" +
            "        if (first == '@' or first == '=') and #src > 1 then\n" +
            "            src = string.sub(src, 2)\n" +
            "        end\n" +
            "        return src\n" +
            "    end\n" +
            "    local function record_frame(entry, now)\n" +
            "        local dtMs = math.max(0, (now - entry.t0) * 1000.0)\n" +
            "        local rec = _upc.stats[entry.key]\n" +
            "        if not rec then\n" +
            "            rec = { ms = 0, calls = 0 }\n" +
            "            _upc.stats[entry.key] = rec\n" +
            "        end\n" +
            "        rec.ms = rec.ms + dtMs\n" +
            "        rec.calls = rec.calls + 1\n" +
            "    end\n" +
            "    local function hook(event)\n" +
            "        if not _upc.active or _upc.paused then return end\n" +
            "        if event == 'tail return' then\n" +
            "            if _upc.overflowDepth > 0 then\n" +
            "                _upc.overflowDepth = _upc.overflowDepth - 1\n" +
            "            elseif #_upc.stack > 0 then\n" +
            "                local entry = _upc.stack[#_upc.stack]\n" +
            "                _upc.stack[#_upc.stack] = nil\n" +
            "                record_frame(entry, os.clock())\n" +
            "            end\n" +
            "            return\n" +
            "        end\n" +
            "        local info = debug.getinfo(2, 'nSl')\n" +
            "        if not info or info.what ~= 'Lua' then return end\n" +
            "        local rawSource = info.source or ''\n" +
            "        local rawShort = info.short_src or 'unknown'\n" +
            "        if string.sub(rawSource, 1, 5) == '=upc_' then\n" +
            "            return\n" +
            "        end\n" +
            "        local srcInput = (string.sub(rawSource, 1, 1) == '@' and #rawSource > 1) and rawSource or rawShort\n" +
            "        local src = normalize_src(srcInput)\n" +
            "        local line = info.linedefined or 0\n" +
            "        local now = os.clock()\n" +
            "        if event == 'call' then\n" +
            "            if #_upc.stack < 256 then\n" +
            "                local name = info.name or ('line_' .. tostring(line))\n" +
            "                _upc.stack[#_upc.stack + 1] = { key = src .. '|' .. name .. '|' .. tostring(line), src = src, line = line, t0 = now }\n" +
            "            else\n" +
            "                _upc.overflowDepth = _upc.overflowDepth + 1\n" +
            "            end\n" +
            "        elseif event == 'tail call' then\n" +
            "            if _upc.overflowDepth == 0 then\n" +
            "                local topIdx = #_upc.stack\n" +
            "                local name = info.name or ('line_' .. tostring(line))\n" +
            "                if topIdx > 0 then\n" +
            "                    record_frame(_upc.stack[topIdx], now)\n" +
            "                    _upc.stack[topIdx] = { key = src .. '|' .. name .. '|' .. tostring(line), src = src, line = line, t0 = now }\n" +
            "                else\n" +
            "                    _upc.stack[1] = { key = src .. '|' .. name .. '|' .. tostring(line), src = src, line = line, t0 = now }\n" +
            "                end\n" +
            "            end\n" +
            "        elseif event == 'return' then\n" +
            "            if _upc.overflowDepth > 0 then\n" +
            "                _upc.overflowDepth = _upc.overflowDepth - 1\n" +
            "                return\n" +
            "            end\n" +
            "            local idx = #_upc.stack\n" +
            "            while idx > 0 do\n" +
            "                local entry = _upc.stack[idx]\n" +
            "                if entry.src == src and entry.line == line then\n" +
            "                    for k = #_upc.stack, idx, -1 do\n" +
            "                        _upc.stack[k] = nil\n" +
            "                    end\n" +
            "                    record_frame(entry, now)\n" +
            "                    break\n" +
            "                end\n" +
            "                idx = idx - 1\n" +
            "            end\n" +
            "        end\n" +
            "    end\n" +
            "    function _upc.mem_kb()\n" +
            "        if type(collectgarbage) ~= 'function' then return nil end\n" +
            "        local wasPaused = _upc.paused\n" +
            "        _upc.paused = true\n" +
            "        local kb = collectgarbage('count')\n" +
            "        _upc.paused = wasPaused\n" +
            "        return kb\n" +
            "    end\n" +
            "    function _upc.begin(enableHook)\n" +
            "        _upc.paused = true\n" +
            "        _upc.stats = {}\n" +
            "        _upc.stack = {}\n" +
            "        _upc.overflowDepth = 0\n" +
            "        if enableHook and debug and debug.sethook and os and os.clock then\n" +
            "            if not _upc.hookInstalledByUs and debug.gethook then\n" +
            "                local pf, pm, pc = debug.gethook()\n" +
            "                if pf ~= hook then\n" +
            "                    _upc.prevHook, _upc.prevMask, _upc.prevCount = pf, pm, pc\n" +
            "                end\n" +
            "            end\n" +
            "            _upc.active = true\n" +
            "            _upc.hookInstalledByUs = true\n" +
            "            _upc.paused = false\n" +
            "            debug.sethook(hook, 'cr')\n" +
            "            return true\n" +
            "        end\n" +
            "        _upc.active = false\n" +
            "        _upc.paused = false\n" +
            "        return false\n" +
            "    end\n" +
            "    function _upc.drain(maxCount)\n" +
            "        local wasPaused = _upc.paused\n" +
            "        _upc.paused = true\n" +
            "        local arr = {}\n" +
            "        for k, v in pairs(_upc.stats) do\n" +
            "            arr[#arr + 1] = { key = k, ms = v.ms, calls = v.calls }\n" +
            "        end\n" +
            "        table.sort(arr, function(a, b) return a.ms > b.ms end)\n" +
            "        local out = {}\n" +
            "        local n = math.min(maxCount or 8, #arr)\n" +
            "        for i = 1, n do\n" +
            "            out[i] = string.format('%s|%.3f|%d', arr[i].key, arr[i].ms, arr[i].calls)\n" +
            "        end\n" +
            "        _upc.stats = {}\n" +
            "        _upc.stack = {}\n" +
            "        _upc.overflowDepth = 0\n" +
            "        _upc.paused = wasPaused\n" +
            "        return table.concat(out, '\\n')\n" +
            "    end\n" +
            "    function _upc.stop()\n" +
            "        _upc.active = false\n" +
            "        _upc.paused = false\n" +
            "        if _upc.hookInstalledByUs then\n" +
            "            _upc.hookInstalledByUs = false\n" +
            "            if debug and debug.sethook then\n" +
            "                if _upc.prevHook then\n" +
            "                    debug.sethook(_upc.prevHook, _upc.prevMask or '', _upc.prevCount or 0)\n" +
            "                else\n" +
            "                    debug.sethook()\n" +
            "                end\n" +
            "            end\n" +
            "            _upc.prevHook, _upc.prevMask, _upc.prevCount = nil, nil, nil\n" +
            "        end\n" +
            "    end\n" +
            "end\n" +
            "return rawget(_G, '__UPC_PROBE__') ~= nil\n";

        /// <summary>
        /// 注册自定义 Lua 框架适配器工厂（优先于内置适配器匹配），便于魔改或自研 Lua 框架无缝接入。
        /// </summary>
        public static void RegisterAdapter(Func<ILuaVmAdapter> factory)
        {
            if (factory != null && !CustomAdapterFactories.Contains(factory))
            {
                CustomAdapterFactories.Add(factory);
            }
        }

        /// <summary>清空用户注册的自定义适配器工厂（主要用于测试隔离）。</summary>
        public static void ClearCustomAdapters()
        {
            CustomAdapterFactories.Clear();
        }

        /// <summary>
        /// 绑定业务工程的 Lua VM 实例（自动识别支持的框架类型）。
        /// 若采集会话在 <c>Attach</c> 之前已启动（例如 PlayMode 入口先于 <c>Start</c> 执行），此处会自动补齐会话与深度 Hook 激活。
        /// </summary>
        /// <param name="luaVm">任意受支持的 Lua VM 实例（如 <c>XLua.LuaEnv</c>、<c>LuaInterface.LuaState</c>、<c>SLua.LuaState</c> 等）。</param>
        /// <returns>成功匹配并绑定适配器时返回 true；未匹配任何适配器时返回 false 并输出提示。</returns>
        public static bool Attach(object luaVm)
        {
            if (luaVm == null)
            {
                return false;
            }

            if (_activeAdapter != null)
            {
                DetachInternal(false);
            }

            ILuaVmAdapter matched = ResolveAdapterFor(luaVm);
            if (matched == null)
            {
                Debug.LogWarning("[UnityProfilerCli] No Lua VM adapter matched instance type '" + luaVm.GetType().FullName +
                    "'. You can implement ILuaVmAdapter and call LuaRuntimeBridge.RegisterAdapter(...).");
                return false;
            }

            _activeAdapter = matched;
            _hookInstalled = false;
            _loggedInstallWarning = false;

            bool needsLuaScript = _activeAdapter.SupportsMemoryCount || _activeAdapter.SupportsDeepHook;
            bool scriptReady = !needsLuaScript || EnsureProbeScriptInstalled();
            if (!scriptReady)
            {
                _activeAdapter.Unbind(false);
                _activeAdapter = null;
                _hookInstalled = false;
                return false;
            }

            if (_sessionRequested)
            {
                ActivateSessionOnCurrentAdapter(_pendingDeepHook);
            }
            return true;
        }

        /// <summary>
        /// 解除已绑定的 Lua VM 实例并恢复/卸载由本探针挂载的调试 Hook。
        /// </summary>
        public static void Detach()
        {
            DetachInternal(true);
        }

        private static void DetachInternal(bool clearSessionRequest)
        {
            if (clearSessionRequest)
            {
                EndSession();
            }
            else if (_activeAdapter != null)
            {
                if (_hookInstalled)
                {
                    _activeAdapter.TryExec("if __UPC_PROBE__ then __UPC_PROBE__.stop() end", "=upc_stop");
                }
                try { _activeAdapter.OnSessionEnd(); } catch (Exception) { }
                _sessionHookActive = false;
            }

            if (_activeAdapter != null)
            {
                _activeAdapter.Unbind(false);
                _activeAdapter = null;
            }
            _hookInstalled = false;
        }

        /// <summary>
        /// 供 Editor 侧 <c>LuaRuntimeProbeClient</c> 反射调用：返回当前已绑定探针的规范化框架名（未绑定时返回 "None"）。
        /// </summary>
        public static string GetAttachedFrameworkName()
        {
            return _activeAdapter != null && !string.IsNullOrEmpty(_activeAdapter.FrameworkName)
                ? _activeAdapter.FrameworkName
                : "None";
        }

        /// <summary>
        /// 供 Editor 侧 <c>LuaRuntimeProbeClient</c> 反射调用：查询当前会话是否已成功激活深度 Hook（含延迟 Attach 激活场景）。
        /// </summary>
        public static bool IsHookActive()
        {
            return _sessionHookActive;
        }

        /// <summary>
        /// 供 Editor 侧 <c>LuaRuntimeProbeClient</c> 反射调用：启动一次录制会话。
        /// 若当前尚未 <see cref="Attach"/> Lua VM，将记录待激活标志并在后续 <see cref="Attach"/> 时自动生效。
        /// </summary>
        public static bool BeginSession(bool enableDeepHook)
        {
            _sessionRequested = true;
            _pendingDeepHook = enableDeepHook;
            _sessionHookActive = false;

            if (_activeAdapter == null)
            {
                return false;
            }

            bool needsLuaScript = _activeAdapter.SupportsMemoryCount || _activeAdapter.SupportsDeepHook;
            if (needsLuaScript && !EnsureProbeScriptInstalled())
            {
                return false;
            }

            return ActivateSessionOnCurrentAdapter(enableDeepHook);
        }

        /// <summary>
        /// 供 Editor 侧 <c>LuaRuntimeProbeClient</c> 反射调用：读取当前 Lua VM 堆内存（KB）。
        /// 对纯 C# 托管堆 VM（<see cref="ILuaVmAdapter.SupportsMemoryCount"/> 为 false）安全返回 false，不触发 .NET GC。
        /// </summary>
        public static bool TrySampleLuaMemoryKB(out float memoryKB)
        {
            memoryKB = 0f;
            if (_activeAdapter == null || !_activeAdapter.SupportsMemoryCount || !EnsureProbeScriptInstalled())
            {
                return false;
            }

            object raw;
            if (_activeAdapter.TryEval("return __UPC_PROBE__.mem_kb()", "=upc_mem", typeof(double), out raw) && raw != null)
            {
                try
                {
                    memoryKB = Convert.ToSingle(raw, CultureInfo.InvariantCulture);
                    return memoryKB >= 0f && !float.IsNaN(memoryKB) && !float.IsInfinity(memoryKB);
                }
                catch (Exception)
                {
                    return false;
                }
            }
            return false;
        }

        /// <summary>
        /// 供 Editor 侧 <c>LuaRuntimeProbeClient</c> 反射调用：提取并清空本次会话的 Top Lua 热点列表。
        /// </summary>
        public static string[] DrainTopLuaHotspots(int maxCount)
        {
            if (_activeAdapter == null || maxCount <= 0)
            {
                return new string[0];
            }

            if (_activeAdapter.SupportsDeepHook && EnsureProbeScriptInstalled())
            {
                object raw;
                if (_activeAdapter.TryEval("return __UPC_PROBE__.drain(" + Math.Max(1, maxCount) + ")", "=upc_drain", typeof(string), out raw) &&
                    raw is string)
                {
                    string joined = (string)raw;
                    if (!string.IsNullOrEmpty(joined))
                    {
                        return joined.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    }
                }
                return new string[0];
            }

            string[] nativeRows;
            if (_activeAdapter.TryDrainNativeHotspots(maxCount, out nativeRows) && nativeRows != null)
            {
                return nativeRows;
            }
            return new string[0];
        }

        /// <summary>
        /// 供 Editor 侧 <c>LuaRuntimeProbeClient</c> 反射调用：结束会话并恢复/卸载由本探针安装的 debug.sethook。
        /// </summary>
        public static void EndSession()
        {
            _sessionRequested = false;
            _pendingDeepHook = false;
            if (_activeAdapter != null)
            {
                if (_hookInstalled)
                {
                    _activeAdapter.TryExec("if __UPC_PROBE__ then __UPC_PROBE__.stop() end", "=upc_stop");
                }
                try { _activeAdapter.OnSessionEnd(); } catch (Exception) { }
            }
            _sessionHookActive = false;
        }

        private static ILuaVmAdapter ResolveAdapterFor(object vmInstance)
        {
            for (int i = 0; i < CustomAdapterFactories.Count; i++)
            {
                try
                {
                    ILuaVmAdapter custom = CustomAdapterFactories[i]();
                    if (custom != null && custom.TryBind(vmInstance))
                    {
                        return custom;
                    }
                }
                catch (Exception)
                {
                    // 单个自定义适配器探测异常不得阻塞内置适配器匹配
                }
            }

            ILuaVmAdapter[] builtIns = CreateBuiltInAdapters();
            for (int i = 0; i < builtIns.Length; i++)
            {
                try
                {
                    if (builtIns[i] != null && builtIns[i].TryBind(vmInstance))
                    {
                        return builtIns[i];
                    }
                }
                catch (Exception)
                {
                    // 单个适配器探测异常静默跳过
                }
            }
            return null;
        }

        private static ILuaVmAdapter[] CreateBuiltInAdapters()
        {
            return new ILuaVmAdapter[]
            {
                new XLuaVmAdapter(),
                new ToLuaVmAdapter(),
                new SLuaVmAdapter(),
                new NLuaVmAdapter(),
                new LuaCSharpVmAdapter(),
                new MoonSharpVmAdapter()
            };
        }

        private static bool ActivateSessionOnCurrentAdapter(bool enableDeepHook)
        {
            if (_activeAdapter == null)
            {
                _sessionHookActive = false;
                return false;
            }

            try { _activeAdapter.OnSessionBegin(enableDeepHook); } catch (Exception) { }

            if (!_activeAdapter.SupportsDeepHook)
            {
                _sessionHookActive = false;
                return false;
            }

            string code = enableDeepHook
                ? "return __UPC_PROBE__.begin(true)"
                : "return __UPC_PROBE__.begin(false)";
            object raw;
            if (_activeAdapter.TryEval(code, "=upc_begin", typeof(bool), out raw) && raw is bool)
            {
                _sessionHookActive = (bool)raw;
            }
            else
            {
                _sessionHookActive = false;
            }
            return _sessionHookActive;
        }

        private static bool EnsureProbeScriptInstalled()
        {
            if (_activeAdapter == null)
            {
                return false;
            }
            if (_hookInstalled)
            {
                return true;
            }

            object raw;
            if (_activeAdapter.TryEval(EmbeddedProbeLua, "=upc_probe_init", typeof(bool), out raw) &&
                raw is bool && (bool)raw)
            {
                _hookInstalled = true;
                return true;
            }

            if (!_loggedInstallWarning)
            {
                _loggedInstallWarning = true;
                Debug.LogWarning("[UnityProfilerCli] Failed to install embedded Lua probe script into attached " +
                    _activeAdapter.FrameworkName + " VM.");
            }
            return false;
        }
    }
}
