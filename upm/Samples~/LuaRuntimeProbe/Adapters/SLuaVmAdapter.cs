using System;
using System.Reflection;
using System.Text;

namespace YounShin.UnityProfilerCli.LuaProbe
{
    /// <summary>
    /// SLua（<c>SLua.LuaState</c> / <c>SLua.LuaSvr+MainState</c>）运行时胶水适配器。
    /// 优先匹配 <c>bool doBuffer(byte[], string, out object)</c> 以区分 Lua pcall 失败与正常空返回，
    /// 回退匹配标准 <c>object doString(string str, string chunkname)</c> 与 <c>object doString(string str)</c>，
    /// 同时兼容直接传入 <c>SLua.LuaSvr</c> 时自动解包 <c>LuaSvr.mainState</c> / <c>luaState</c>。
    /// </summary>
    public sealed class SLuaVmAdapter : ILuaVmAdapter
    {
        private object _luaState;
        private MethodInfo _doBufferMethod;
        private MethodInfo _doString2;
        private MethodInfo _doString1;
        private MethodInfo _disposeMethod;

        public string FrameworkName { get { return "SLua"; } }
        public bool SupportsMemoryCount { get { return true; } }
        public bool SupportsDeepHook { get { return true; } }

        public bool TryBind(object vmInstance)
        {
            if (vmInstance == null)
            {
                return false;
            }

            object resolved = UnwrapSLuaState(vmInstance);
            if (resolved == null)
            {
                return false;
            }

            Type stateType = resolved.GetType();
            if (!IsSLuaStateType(stateType))
            {
                return false;
            }

            _doBufferMethod = null;
            _doString2 = null;
            _doString1 = null;
            CacheMethods(stateType);
            if (_doBufferMethod == null && _doString2 == null && _doString1 == null)
            {
                return false;
            }

            _luaState = resolved;
            _disposeMethod = stateType.GetMethod("Dispose", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            return true;
        }

        public bool TryEval(string code, string chunkName, Type expectedReturnType, out object firstResult)
        {
            firstResult = null;
            if (_luaState == null)
            {
                return false;
            }

            try
            {
                object raw;
                if (_doBufferMethod != null)
                {
                    object[] args = new object[] { Encoding.UTF8.GetBytes(code), chunkName, null };
                    object ok = _doBufferMethod.Invoke(_luaState, args);
                    if (!(ok is bool) || !(bool)ok)
                    {
                        return false;
                    }
                    raw = args[2];
                }
                else if (_doString2 != null)
                {
                    raw = _doString2.Invoke(_luaState, new object[] { code, chunkName });
                    if (raw == null && expectedReturnType != null && expectedReturnType != typeof(object))
                    {
                        return false;
                    }
                }
                else if (_doString1 != null)
                {
                    raw = _doString1.Invoke(_luaState, new object[] { code });
                    if (raw == null && expectedReturnType != null && expectedReturnType != typeof(object))
                    {
                        return false;
                    }
                }
                else
                {
                    return false;
                }

                object[] arr = raw as object[];
                firstResult = arr != null ? (arr.Length > 0 ? arr[0] : null) : raw;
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

        public void OnSessionBegin(bool enableDeepHook) { }
        public void OnSessionEnd() { }

        public bool TryDrainNativeHotspots(int maxCount, out string[] rows)
        {
            rows = null;
            return false;
        }

        public void Unbind(bool disposeOwnedVm)
        {
            if (disposeOwnedVm && _luaState != null && _disposeMethod != null)
            {
                try { _disposeMethod.Invoke(_luaState, null); } catch (Exception) { }
            }
            _luaState = null;
            _doBufferMethod = null;
            _doString2 = null;
            _doString1 = null;
            _disposeMethod = null;
        }

        private void CacheMethods(Type stateType)
        {
            Type objByRef = typeof(object).MakeByRefType();
            MethodInfo[] methods = stateType.GetMethods(BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.IsGenericMethodDefinition) continue;

                ParameterInfo[] ps = m.GetParameters();
                if (string.Equals(m.Name, "doBuffer", StringComparison.Ordinal) &&
                    m.ReturnType == typeof(bool) &&
                    ps.Length == 3 &&
                    ps[0].ParameterType == typeof(byte[]) &&
                    ps[1].ParameterType == typeof(string) &&
                    ps[2].IsOut &&
                    ps[2].ParameterType == objByRef)
                {
                    _doBufferMethod = m;
                    continue;
                }

                bool isMatchName = string.Equals(m.Name, "doString", StringComparison.Ordinal) ||
                                   string.Equals(m.Name, "DoString", StringComparison.Ordinal);
                if (!isMatchName) continue;

                if (ps.Length == 2 && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == typeof(string))
                {
                    if (_doString2 == null || m.Name == "doString")
                    {
                        _doString2 = m;
                    }
                }
                else if (ps.Length == 1 && ps[0].ParameterType == typeof(string))
                {
                    if (_doString1 == null || m.Name == "doString")
                    {
                        _doString1 = m;
                    }
                }
            }
        }

        private static object UnwrapSLuaState(object vmInstance)
        {
            if (IsSLuaStateType(vmInstance.GetType()))
            {
                return vmInstance;
            }

            // 兼容业务直接传入 SLua.LuaSvr 实例，读取其静态 mainState 或实例 luaState 字段/属性
            Type t = vmInstance.GetType();
            if (string.Equals(t.FullName, "SLua.LuaSvr", StringComparison.Ordinal))
            {
                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
                FieldInfo mainField = t.GetField("mainState", flags) ?? t.GetField("luaState", flags);
                if (mainField != null)
                {
                    object state = mainField.GetValue(mainField.IsStatic ? null : vmInstance);
                    if (state != null && IsSLuaStateType(state.GetType()))
                    {
                        return state;
                    }
                }

                PropertyInfo mainProp = t.GetProperty("mainState", flags) ?? t.GetProperty("luaState", flags);
                if (mainProp != null && mainProp.CanRead && mainProp.GetIndexParameters().Length == 0)
                {
                    MethodInfo getter = mainProp.GetGetMethod(true);
                    if (getter != null)
                    {
                        object state = mainProp.GetValue(getter.IsStatic ? null : vmInstance, null);
                        if (state != null && IsSLuaStateType(state.GetType()))
                        {
                            return state;
                        }
                    }
                }
            }

            return null;
        }

        private static bool IsSLuaStateType(Type type)
        {
            for (Type cur = type; cur != null; cur = cur.BaseType)
            {
                if (string.Equals(cur.FullName, "SLua.LuaState", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
