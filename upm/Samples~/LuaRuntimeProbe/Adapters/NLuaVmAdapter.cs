using System;
using System.Reflection;

namespace YounShin.UnityProfilerCli.LuaProbe
{
    /// <summary>
    /// NLua（<c>NLua.Lua</c>，底层 KeraLua / 原生 C Lua 5.4）运行时胶水适配器。
    /// 匹配标准 <c>NLua/NLua</c> 的 2 参数重载 <c>object[] DoString(string chunk, string chunkName = "chunk")</c>。
    /// </summary>
    public sealed class NLuaVmAdapter : ILuaVmAdapter
    {
        private object _lua;
        private MethodInfo _doString2;
        private MethodInfo _doString1;
        private MethodInfo _disposeMethod;

        public string FrameworkName { get { return "NLua"; } }
        public bool SupportsMemoryCount { get { return true; } }
        public bool SupportsDeepHook { get { return true; } }

        public bool TryBind(object vmInstance)
        {
            if (vmInstance == null)
            {
                return false;
            }

            Type luaType = vmInstance.GetType();
            if (!IsNLuaType(luaType))
            {
                return false;
            }

            _doString2 = null;
            _doString1 = null;
            CacheMethods(luaType);
            if (_doString2 == null && _doString1 == null)
            {
                return false;
            }

            _lua = vmInstance;
            _disposeMethod = luaType.GetMethod("Dispose", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            return true;
        }

        public bool TryEval(string code, string chunkName, Type expectedReturnType, out object firstResult)
        {
            firstResult = null;
            if (_lua == null)
            {
                return false;
            }

            try
            {
                object[] res;
                if (_doString2 != null)
                {
                    res = _doString2.Invoke(_lua, new object[] { code, chunkName }) as object[];
                }
                else if (_doString1 != null)
                {
                    res = _doString1.Invoke(_lua, new object[] { code }) as object[];
                }
                else
                {
                    return false;
                }

                if (res != null && res.Length > 0)
                {
                    firstResult = res[0];
                }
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
            if (disposeOwnedVm && _lua != null && _disposeMethod != null)
            {
                try { _disposeMethod.Invoke(_lua, null); } catch (Exception) { }
            }
            _lua = null;
            _doString2 = null;
            _doString1 = null;
            _disposeMethod = null;
        }

        private void CacheMethods(Type luaType)
        {
            MethodInfo[] methods = luaType.GetMethods(BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.Name != "DoString" || m.IsGenericMethodDefinition || m.ReturnType != typeof(object[]))
                {
                    continue;
                }
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 2 && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == typeof(string))
                {
                    _doString2 = m;
                }
                else if (ps.Length == 1 && ps[0].ParameterType == typeof(string))
                {
                    _doString1 = m;
                }
            }
        }

        private static bool IsNLuaType(Type type)
        {
            for (Type cur = type; cur != null; cur = cur.BaseType)
            {
                if (string.Equals(cur.FullName, "NLua.Lua", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
