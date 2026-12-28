using System;
using System.Globalization;
using System.Reflection;

namespace YounShin.UnityProfilerCli.LuaProbe
{
    /// <summary>
    /// MoonSharp（<c>MoonSharp.Interpreter.Script</c>）运行时胶水适配器。
    /// 匹配标准 <c>DynValue DoString(string code, Table globalContext = null, string codeFriendlyName = null)</c> 签名并解包 <c>DynValue</c>。
    /// 能力边界（基于 MoonSharp 官方源码）：
    /// 1) 纯 C# 托管堆 VM，<c>collectgarbage("count")</c> 返回 <c>DynValue.Nil</c>，故 <see cref="SupportsMemoryCount"/> = false（托管内存由 Unity Profiler GC 统计）；
    /// 2) 不支持 <c>debug.sethook</c>，故 <see cref="SupportsDeepHook"/> = false；
    /// 3) 录制会话期间自动开启并恢复 <c>Script.PerformanceStats.Enabled</c>，通过 <see cref="TryDrainNativeHotspots"/> 导出窗口期内 <c>PerformanceCounter.Execution</c> 增量耗时与次数。
    /// </summary>
    public sealed class MoonSharpVmAdapter : ILuaVmAdapter
    {
        private object _script;
        private MethodInfo _doString3;
        private MethodInfo _doString1;
        private PropertyInfo _perfStatsProp;
        private PropertyInfo _perfEnabledProp;
        private MethodInfo _getCounterResultMethod;
        private object _executionCounterEnum;
        private PropertyInfo _resultCounterProp;
        private PropertyInfo _resultInstancesProp;

        private bool _hadPrevPerfEnabled;
        private bool _prevPerfEnabled;
        private long _baselineExecMs;
        private int _baselineExecInstances;
        private bool _sessionStarted;

        public string FrameworkName { get { return "MoonSharp"; } }
        public bool SupportsMemoryCount { get { return false; } }
        public bool SupportsDeepHook { get { return false; } }

        public bool TryBind(object vmInstance)
        {
            if (vmInstance == null)
            {
                return false;
            }

            Type scriptType = vmInstance.GetType();
            if (!IsMoonSharpScriptType(scriptType))
            {
                return false;
            }

            ResetCache();
            CacheDoStringMethods(scriptType);
            if (_doString3 == null && _doString1 == null)
            {
                return false;
            }

            CachePerformanceStatsMembers(scriptType);
            _script = vmInstance;
            return true;
        }

        public bool TryEval(string code, string chunkName, Type expectedReturnType, out object firstResult)
        {
            firstResult = null;
            if (_script == null)
            {
                return false;
            }

            try
            {
                object dynVal;
                if (_doString3 != null)
                {
                    dynVal = _doString3.Invoke(_script, new object[] { code, null, chunkName });
                }
                else if (_doString1 != null)
                {
                    dynVal = _doString1.Invoke(_script, new object[] { code });
                }
                else
                {
                    return false;
                }

                firstResult = UnpackDynValue(dynVal, expectedReturnType);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public bool TryExec(string code, string chunkName)
        {
            object unused;
            return TryEval(code, chunkName, typeof(object), out unused);
        }

        public void OnSessionBegin(bool enableDeepHook)
        {
            _sessionStarted = false;
            _hadPrevPerfEnabled = false;
            object perfStats = GetPerformanceStatsObject();
            if (perfStats == null || _perfEnabledProp == null)
            {
                return;
            }

            try
            {
                object cur = _perfEnabledProp.GetValue(perfStats, null);
                if (cur is bool)
                {
                    _prevPerfEnabled = (bool)cur;
                    _hadPrevPerfEnabled = true;
                }
                _perfEnabledProp.SetValue(perfStats, true, null);
                ReadExecutionCounter(perfStats, out _baselineExecMs, out _baselineExecInstances);
                _sessionStarted = true;
            }
            catch (Exception)
            {
                _sessionStarted = false;
            }
        }

        public bool TryDrainNativeHotspots(int maxCount, out string[] rows)
        {
            rows = null;
            if (!_sessionStarted || maxCount <= 0)
            {
                return false;
            }

            object perfStats = GetPerformanceStatsObject();
            if (perfStats == null)
            {
                return false;
            }

            long curMs;
            int curInstances;
            if (!ReadExecutionCounter(perfStats, out curMs, out curInstances))
            {
                return false;
            }

            long deltaMs = Math.Max(0L, curMs - _baselineExecMs);
            int deltaInstances = Math.Max(0, curInstances - _baselineExecInstances);
            _baselineExecMs = curMs;
            _baselineExecInstances = curInstances;

            if (deltaMs <= 0L && deltaInstances <= 0)
            {
                rows = new string[0];
                return true;
            }

            rows = new string[]
            {
                string.Format(
                    CultureInfo.InvariantCulture,
                    "MoonSharp|Script.Execution|0|{0:F3}|{1}",
                    (double)deltaMs,
                    deltaInstances)
            };
            return true;
        }

        public void OnSessionEnd()
        {
            object perfStats = GetPerformanceStatsObject();
            if (perfStats != null && _perfEnabledProp != null && _hadPrevPerfEnabled)
            {
                try { _perfEnabledProp.SetValue(perfStats, _prevPerfEnabled, null); } catch (Exception) { }
            }
            _sessionStarted = false;
            _hadPrevPerfEnabled = false;
        }

        public void Unbind(bool disposeOwnedVm)
        {
            OnSessionEnd();
            _script = null;
            ResetCache();
        }

        private void CacheDoStringMethods(Type scriptType)
        {
            MethodInfo[] methods = scriptType.GetMethods(BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.Name != "DoString" || m.IsGenericMethodDefinition) continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 3 &&
                    ps[0].ParameterType == typeof(string) &&
                    ps[2].ParameterType == typeof(string))
                {
                    _doString3 = m;
                }
                else if (ps.Length == 1 && ps[0].ParameterType == typeof(string))
                {
                    _doString1 = m;
                }
            }
        }

        private void CachePerformanceStatsMembers(Type scriptType)
        {
            _perfStatsProp = scriptType.GetProperty("PerformanceStats", BindingFlags.Public | BindingFlags.Instance);
            if (_perfStatsProp == null) return;

            Type statsType = _perfStatsProp.PropertyType;
            _perfEnabledProp = statsType.GetProperty("Enabled", BindingFlags.Public | BindingFlags.Instance);

            Type counterEnumType = scriptType.Assembly.GetType("MoonSharp.Interpreter.Diagnostics.PerformanceCounter", false);
            if (counterEnumType != null && counterEnumType.IsEnum)
            {
                try
                {
                    _executionCounterEnum = Enum.Parse(counterEnumType, "Execution", false);
                    _getCounterResultMethod = statsType.GetMethod(
                        "GetPerformanceCounterResult",
                        BindingFlags.Public | BindingFlags.Instance,
                        null,
                        new Type[] { counterEnumType },
                        null);
                }
                catch (Exception)
                {
                    _executionCounterEnum = null;
                    _getCounterResultMethod = null;
                }
            }
        }

        private object GetPerformanceStatsObject()
        {
            if (_script == null || _perfStatsProp == null) return null;
            try { return _perfStatsProp.GetValue(_script, null); }
            catch (Exception) { return null; }
        }

        private bool ReadExecutionCounter(object perfStats, out long counterMs, out int instances)
        {
            counterMs = 0L;
            instances = 0;
            if (perfStats == null || _getCounterResultMethod == null || _executionCounterEnum == null)
            {
                return false;
            }

            try
            {
                object result = _getCounterResultMethod.Invoke(perfStats, new object[] { _executionCounterEnum });
                if (result == null) return false;

                if (_resultCounterProp == null)
                {
                    Type resType = result.GetType();
                    _resultCounterProp = resType.GetProperty("Counter", BindingFlags.Public | BindingFlags.Instance);
                    _resultInstancesProp = resType.GetProperty("Instances", BindingFlags.Public | BindingFlags.Instance);
                }

                if (_resultCounterProp != null)
                {
                    object c = _resultCounterProp.GetValue(result, null);
                    if (c != null) counterMs = Convert.ToInt64(c, CultureInfo.InvariantCulture);
                }
                if (_resultInstancesProp != null)
                {
                    object inst = _resultInstancesProp.GetValue(result, null);
                    if (inst != null) instances = Convert.ToInt32(inst, CultureInfo.InvariantCulture);
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static object UnpackDynValue(object dynVal, Type expectedReturnType)
        {
            if (dynVal == null) return null;
            Type dvType = dynVal.GetType();
            PropertyInfo typeProp = dvType.GetProperty("Type", BindingFlags.Public | BindingFlags.Instance);
            string tag = typeProp != null && typeProp.GetValue(dynVal, null) != null
                ? typeProp.GetValue(dynVal, null).ToString()
                : string.Empty;

            if (string.Equals(tag, "Nil", StringComparison.Ordinal) || string.Equals(tag, "Void", StringComparison.Ordinal))
            {
                return null;
            }

            if (string.Equals(tag, "Tuple", StringComparison.Ordinal))
            {
                PropertyInfo tupleProp = dvType.GetProperty("Tuple", BindingFlags.Public | BindingFlags.Instance);
                Array tuple = tupleProp != null ? tupleProp.GetValue(dynVal, null) as Array : null;
                if (tuple != null && tuple.Length > 0)
                {
                    return UnpackDynValue(tuple.GetValue(0), expectedReturnType);
                }
                return null;
            }

            if (string.Equals(tag, "Boolean", StringComparison.Ordinal))
            {
                PropertyInfo p = dvType.GetProperty("Boolean", BindingFlags.Public | BindingFlags.Instance);
                if (p != null) return p.GetValue(dynVal, null);
            }
            if (string.Equals(tag, "Number", StringComparison.Ordinal))
            {
                PropertyInfo p = dvType.GetProperty("Number", BindingFlags.Public | BindingFlags.Instance);
                if (p != null) return p.GetValue(dynVal, null);
            }
            if (string.Equals(tag, "String", StringComparison.Ordinal))
            {
                PropertyInfo p = dvType.GetProperty("String", BindingFlags.Public | BindingFlags.Instance);
                if (p != null) return p.GetValue(dynVal, null);
            }

            if (string.IsNullOrEmpty(tag))
            {
                if (expectedReturnType == typeof(bool))
                {
                    PropertyInfo p = dvType.GetProperty("Boolean", BindingFlags.Public | BindingFlags.Instance);
                    if (p != null) return p.GetValue(dynVal, null);
                }
                if (expectedReturnType == typeof(double) || expectedReturnType == typeof(float))
                {
                    PropertyInfo p = dvType.GetProperty("Number", BindingFlags.Public | BindingFlags.Instance);
                    if (p != null) return p.GetValue(dynVal, null);
                }
                if (expectedReturnType == typeof(string))
                {
                    PropertyInfo p = dvType.GetProperty("String", BindingFlags.Public | BindingFlags.Instance);
                    if (p != null) return p.GetValue(dynVal, null);
                }
            }

            MethodInfo toObj = dvType.GetMethod("ToObject", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            return toObj != null ? toObj.Invoke(dynVal, null) : dynVal;
        }

        private static bool IsMoonSharpScriptType(Type type)
        {
            for (Type cur = type; cur != null; cur = cur.BaseType)
            {
                if (string.Equals(cur.FullName, "MoonSharp.Interpreter.Script", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private void ResetCache()
        {
            _doString3 = null;
            _doString1 = null;
            _perfStatsProp = null;
            _perfEnabledProp = null;
            _getCounterResultMethod = null;
            _executionCounterEnum = null;
            _resultCounterProp = null;
            _resultInstancesProp = null;
            _hadPrevPerfEnabled = false;
            _prevPerfEnabled = false;
            _baselineExecMs = 0L;
            _baselineExecInstances = 0;
            _sessionStarted = false;
        }
    }
}
