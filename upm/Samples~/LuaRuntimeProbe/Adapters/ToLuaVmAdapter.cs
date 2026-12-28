using System;
using System.Reflection;

namespace YounShin.UnityProfilerCli.LuaProbe
{
    /// <summary>
    /// ToLua / LuaFramework / uLua（<c>LuaInterface.LuaState</c>）运行时胶水适配器。
    /// 兼容标准 <c>topameng/tolua</c> 的 <c>T DoString&lt;T&gt;(string, string)</c> 与 <c>void DoString(string, string)</c>，
    /// 同时兼容部分老 uLua/魔改分支的 <c>object[] DoString(string, string)</c>，以及传入 <c>LuaClient</c> 自动解包 <c>GetMainState()</c>。
    /// </summary>
    public sealed class ToLuaVmAdapter : ILuaVmAdapter
    {
        private object _luaState;
        private MethodInfo _doStringVoid2;
        private MethodInfo _doStringVoid1;
        private MethodInfo _doStringBool;
        private MethodInfo _doStringDouble;
        private MethodInfo _doStringString;
        private MethodInfo _doStringObject;
        private MethodInfo _doStringArray2;
        private MethodInfo _doStringArray1;
        private MethodInfo _disposeMethod;

        public string FrameworkName { get { return "ToLua"; } }
        public bool SupportsMemoryCount { get { return true; } }
        public bool SupportsDeepHook { get { return true; } }

        public bool TryBind(object vmInstance)
        {
            if (vmInstance == null)
            {
                return false;
            }

            object resolved = UnwrapLuaState(vmInstance);
            if (resolved == null)
            {
                return false;
            }

            Type stateType = resolved.GetType();
            if (!IsToLuaStateType(stateType))
            {
                return false;
            }

            ResetMethodCache();
            CacheMethods(stateType);

            bool hasEval = _doStringObject != null || _doStringDouble != null || _doStringBool != null ||
                           _doStringArray2 != null || _doStringArray1 != null;
            if (!hasEval)
            {
                ResetMethodCache();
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
                MethodInfo genericTarget = SelectGenericDoString(expectedReturnType);
                if (genericTarget != null)
                {
                    firstResult = genericTarget.Invoke(_luaState, new object[] { code, chunkName });
                    return true;
                }

                if (_doStringArray2 != null)
                {
                    object[] arr = _doStringArray2.Invoke(_luaState, new object[] { code, chunkName }) as object[];
                    if (arr != null && arr.Length > 0)
                    {
                        firstResult = arr[0];
                    }
                    return true;
                }

                if (_doStringArray1 != null)
                {
                    object[] arr = _doStringArray1.Invoke(_luaState, new object[] { code }) as object[];
                    if (arr != null && arr.Length > 0)
                    {
                        firstResult = arr[0];
                    }
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
            return false;
        }

        public bool TryExec(string code, string chunkName)
        {
            if (_luaState == null)
            {
                return false;
            }

            try
            {
                if (_doStringVoid2 != null)
                {
                    _doStringVoid2.Invoke(_luaState, new object[] { code, chunkName });
                    return true;
                }
                if (_doStringVoid1 != null)
                {
                    _doStringVoid1.Invoke(_luaState, new object[] { code });
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }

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
            _disposeMethod = null;
            ResetMethodCache();
        }

        private MethodInfo SelectGenericDoString(Type expectedReturnType)
        {
            if (expectedReturnType == typeof(bool) && _doStringBool != null) return _doStringBool;
            if ((expectedReturnType == typeof(double) || expectedReturnType == typeof(float)) && _doStringDouble != null) return _doStringDouble;
            if (expectedReturnType == typeof(string) && _doStringString != null) return _doStringString;
            return _doStringObject;
        }

        private void CacheMethods(Type stateType)
        {
            MethodInfo[] methods = stateType.GetMethods(BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.Name != "DoString") continue;
                ParameterInfo[] ps = m.GetParameters();

                if (m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1 &&
                    ps.Length == 2 && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == typeof(string))
                {
                    _doStringBool = TryMakeGeneric(m, typeof(bool));
                    _doStringDouble = TryMakeGeneric(m, typeof(double));
                    _doStringString = TryMakeGeneric(m, typeof(string));
                    _doStringObject = TryMakeGeneric(m, typeof(object));
                    continue;
                }

                if (m.IsGenericMethodDefinition) continue;

                if (m.ReturnType == typeof(void))
                {
                    if (ps.Length == 2 && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == typeof(string))
                    {
                        _doStringVoid2 = m;
                    }
                    else if (ps.Length == 1 && ps[0].ParameterType == typeof(string))
                    {
                        _doStringVoid1 = m;
                    }
                }
                else if (m.ReturnType == typeof(object[]))
                {
                    if (ps.Length == 2 && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == typeof(string))
                    {
                        _doStringArray2 = m;
                    }
                    else if (ps.Length == 1 && ps[0].ParameterType == typeof(string))
                    {
                        _doStringArray1 = m;
                    }
                }
            }
        }

        private static MethodInfo TryMakeGeneric(MethodInfo def, Type argType)
        {
            try { return def.MakeGenericMethod(argType); }
            catch (Exception) { return null; }
        }

        private static object UnwrapLuaState(object vmInstance)
        {
            if (IsToLuaStateType(vmInstance.GetType()))
            {
                return vmInstance;
            }

            // 兼容业务直接传入 ToLua 的 LuaClient（调用静态/实例 GetMainState 或读取 luaState 字段）
            Type t = vmInstance.GetType();
            if (t.Name == "LuaClient" || (t.FullName != null && t.FullName.IndexOf("LuaClient", StringComparison.Ordinal) >= 0))
            {
                MethodInfo getMain = t.GetMethod("GetMainState", BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (getMain != null)
                {
                    try
                    {
                        object state = getMain.Invoke(getMain.IsStatic ? null : vmInstance, null);
                        if (state != null && IsToLuaStateType(state.GetType()))
                        {
                            return state;
                        }
                    }
                    catch (Exception) { }
                }

                FieldInfo f = t.GetField("luaState", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null)
                {
                    object state = f.GetValue(vmInstance);
                    if (state != null && IsToLuaStateType(state.GetType()))
                    {
                        return state;
                    }
                }
            }

            return null;
        }

        private static bool IsToLuaStateType(Type type)
        {
            for (Type cur = type; cur != null; cur = cur.BaseType)
            {
                if (string.Equals(cur.FullName, "LuaInterface.LuaState", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private void ResetMethodCache()
        {
            _doStringVoid2 = null;
            _doStringVoid1 = null;
            _doStringBool = null;
            _doStringDouble = null;
            _doStringString = null;
            _doStringObject = null;
            _doStringArray2 = null;
            _doStringArray1 = null;
        }
    }
}
