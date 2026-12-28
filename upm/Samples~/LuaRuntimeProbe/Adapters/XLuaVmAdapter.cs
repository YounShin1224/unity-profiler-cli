using System;
using System.Reflection;

namespace YounShin.UnityProfilerCli.LuaProbe
{
    /// <summary>
    /// xLua (XLua.LuaEnv) runtime reflection adapter.
    /// Matches object[] DoString(string chunk, string chunkName = "chunk", LuaTable env = null).
    /// </summary>
    public sealed class XLuaVmAdapter : ILuaVmAdapter
    {
        private object _luaEnv;
        private MethodInfo _doStringMethod;
        private MethodInfo _disposeMethod;

        public string FrameworkName { get { return "xLua"; } }
        public bool SupportsMemoryCount { get { return true; } }
        public bool SupportsDeepHook { get { return true; } }

        public bool TryBind(object vmInstance)
        {
            if (vmInstance == null) return false;

            Type envType = vmInstance.GetType();
            if (!IsXLuaEnvType(envType)) return false;

            MethodInfo doString = FindXLuaDoString(envType);
            if (doString == null) return false;

            _luaEnv = vmInstance;
            _doStringMethod = doString;
            _disposeMethod = envType.GetMethod("Dispose", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            return true;
        }

        public bool TryEval(string code, string chunkName, Type expectedReturnType, out object firstResult)
        {
            firstResult = null;
            if (_luaEnv == null || _doStringMethod == null) return false;

            try
            {
                object[] res = _doStringMethod.Invoke(_luaEnv, new object[] { code, chunkName, null }) as object[];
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
            return TryEval(code, chunkName, null, out unused);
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
            if (disposeOwnedVm && _luaEnv != null && _disposeMethod != null)
            {
                try { _disposeMethod.Invoke(_luaEnv, null); } catch (Exception) { }
            }
            _luaEnv = null;
            _doStringMethod = null;
            _disposeMethod = null;
        }

        private static bool IsXLuaEnvType(Type type)
        {
            for (Type cur = type; cur != null; cur = cur.BaseType)
            {
                if (string.Equals(cur.FullName, "XLua.LuaEnv", StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private static MethodInfo FindXLuaDoString(Type envType)
        {
            MethodInfo[] methods = envType.GetMethods(BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < methods.Length; i++)
            {
                if (methods[i].Name != "DoString" || methods[i].IsGenericMethodDefinition) continue;
                ParameterInfo[] ps = methods[i].GetParameters();
                if (ps.Length == 3 &&
                    ps[0].ParameterType == typeof(string) &&
                    ps[1].ParameterType == typeof(string) &&
                    methods[i].ReturnType == typeof(object[]))
                {
                    return methods[i];
                }
            }
            return null;
        }
    }
}
