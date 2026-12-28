using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace YounShin.UnityProfilerCli.LuaProbe
{
    /// <summary>
    /// Lua-CSharp（<c>nuskey8/Lua-CSharp</c>，<c>Lua.LuaState</c>）运行时胶水适配器。
    /// 通过反射调用 <c>Lua.LuaStateExtensions.DoStringAsync(state, source, chunkName, cancellationToken)</c>
    /// 并仅在返回的 <c>ValueTask&lt;LuaValue[]&gt;</c> 同步完成时提取结果（避免阻塞 Unity 主线程）。
    /// 注意：Lua-CSharp 为纯 C# 托管堆 VM，其 <c>collectgarbage("count")</c> 会无条件触发 .NET <c>GC.Collect()</c> 且无返回值，
    /// 因此本适配器明确声明 <see cref="SupportsMemoryCount"/> = false（内存分配直接由 Unity Profiler GC 指标覆盖），
    /// 同时保留 <see cref="SupportsDeepHook"/> = true 以支持其内置 <c>debug.sethook</c> 热点追踪（需宿主打开 Debug 与 OS 标准库）。
    /// </summary>
    public sealed class LuaCSharpVmAdapter : ILuaVmAdapter
    {
        private object _luaState;
        private MethodInfo _doStringAsyncMethod;
        private int _doStringParamCount;
        private MethodInfo _tryReadBool;
        private MethodInfo _tryReadDouble;
        private MethodInfo _tryReadString;
        private PropertyInfo _taskIsCompletedProp;
        private MethodInfo _taskGetAwaiterMethod;
        private MethodInfo _taskAsTaskMethod;
        private MethodInfo _awaiterGetResultMethod;
        private FieldInfo _luaValueTypeField;
        private PropertyInfo _luaValueTypeProp;

        public string FrameworkName { get { return "LuaCSharp"; } }
        public bool SupportsMemoryCount { get { return false; } }
        public bool SupportsDeepHook { get { return true; } }

        public bool TryBind(object vmInstance)
        {
            if (vmInstance == null)
            {
                return false;
            }

            Type stateType = vmInstance.GetType();
            if (!IsLuaCSharpStateType(stateType))
            {
                return false;
            }

            ResetCache();

            Type extType = stateType.Assembly.GetType("Lua.LuaStateExtensions", false);
            if (extType == null)
            {
                return false;
            }

            if (!FindDoStringAsync(extType, stateType))
            {
                return false;
            }

            Type luaValueType = stateType.Assembly.GetType("Lua.LuaValue", false);
            if (luaValueType == null || !CacheLuaValueUnpackers(luaValueType))
            {
                ResetCache();
                return false;
            }

            _luaState = vmInstance;
            return true;
        }

        public bool TryEval(string code, string chunkName, Type expectedReturnType, out object firstResult)
        {
            firstResult = null;
            if (_luaState == null || _doStringAsyncMethod == null)
            {
                return false;
            }

            try
            {
                object[] invokeArgs;
                if (_doStringParamCount == 4)
                {
                    invokeArgs = new object[] { _luaState, code, chunkName, CancellationToken.None };
                }
                else if (_doStringParamCount == 3)
                {
                    invokeArgs = new object[] { _luaState, code, chunkName };
                }
                else
                {
                    invokeArgs = new object[] { _luaState, code };
                }

                object taskObj = _doStringAsyncMethod.Invoke(null, invokeArgs);
                if (taskObj == null)
                {
                    return false;
                }

                if (_taskIsCompletedProp == null)
                {
                    Type taskType = taskObj.GetType();
                    _taskIsCompletedProp = taskType.GetProperty("IsCompleted", BindingFlags.Public | BindingFlags.Instance);
                    _taskGetAwaiterMethod = taskType.GetMethod("GetAwaiter", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                    _taskAsTaskMethod = taskType.GetMethod("AsTask", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                }

                // 仅提取同步完成的 ValueTask，绝不在 Unity 主线程同步等待未完成异步任务以防死锁；
                // 对意外未完成的任务附加只读异常观察，避免 UnobservedTaskException 泄漏。
                if (_taskIsCompletedProp != null)
                {
                    object completed = _taskIsCompletedProp.GetValue(taskObj, null);
                    if (!(completed is bool) || !(bool)completed)
                    {
                        ObservePendingTaskFault(taskObj);
                        return false;
                    }
                }

                if (_taskGetAwaiterMethod == null)
                {
                    return false;
                }

                object awaiter = _taskGetAwaiterMethod.Invoke(taskObj, null);
                if (awaiter == null)
                {
                    return false;
                }

                if (_awaiterGetResultMethod == null)
                {
                    _awaiterGetResultMethod = awaiter.GetType().GetMethod("GetResult", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                }
                if (_awaiterGetResultMethod == null)
                {
                    return false;
                }

                Array values = _awaiterGetResultMethod.Invoke(awaiter, null) as Array;
                if (values != null && values.Length > 0)
                {
                    object firstLuaValue = values.GetValue(0);
                    firstResult = UnpackLuaValue(firstLuaValue, expectedReturnType);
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
            _luaState = null;
            ResetCache();
        }

        private bool FindDoStringAsync(Type extType, Type stateType)
        {
            MethodInfo[] methods = extType.GetMethods(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.Name != "DoStringAsync" || m.IsGenericMethodDefinition) continue;
                if (m.ReturnType == typeof(void)) continue;

                // 期望返回 ValueTask<LuaValue[]>（泛型参数为数组类型），排除返回 ValueTask<int> 的 Memory<LuaValue> 重载
                if (!m.ReturnType.IsGenericType) continue;
                Type[] retArgs = m.ReturnType.GetGenericArguments();
                if (retArgs.Length != 1 || !retArgs[0].IsArray) continue;

                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length < 2 || !ps[0].ParameterType.IsAssignableFrom(stateType) || ps[1].ParameterType != typeof(string))
                {
                    continue;
                }

                if (ps.Length == 4 && ps[2].ParameterType == typeof(string) && ps[3].ParameterType == typeof(CancellationToken))
                {
                    _doStringAsyncMethod = m;
                    _doStringParamCount = 4;
                    return true;
                }
                if (ps.Length == 3 && ps[2].ParameterType == typeof(string) && _doStringAsyncMethod == null)
                {
                    _doStringAsyncMethod = m;
                    _doStringParamCount = 3;
                }
                else if (ps.Length == 2 && _doStringAsyncMethod == null)
                {
                    _doStringAsyncMethod = m;
                    _doStringParamCount = 2;
                }
            }
            return _doStringAsyncMethod != null;
        }

        private bool CacheLuaValueUnpackers(Type luaValueType)
        {
            _luaValueTypeField = luaValueType.GetField("Type", BindingFlags.Public | BindingFlags.Instance);
            _luaValueTypeProp = luaValueType.GetProperty("Type", BindingFlags.Public | BindingFlags.Instance);

            MethodInfo[] methods = luaValueType.GetMethods(BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.Name != "TryRead" || !m.IsGenericMethodDefinition || m.GetGenericArguments().Length != 1)
                {
                    continue;
                }
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 1 && ps[0].IsOut)
                {
                    _tryReadBool = TryMakeGeneric(m, typeof(bool));
                    _tryReadDouble = TryMakeGeneric(m, typeof(double));
                    _tryReadString = TryMakeGeneric(m, typeof(string));
                    return _tryReadBool != null && _tryReadDouble != null && _tryReadString != null;
                }
            }
            return false;
        }

        private object UnpackLuaValue(object luaValue, Type expectedReturnType)
        {
            if (luaValue == null)
            {
                return null;
            }

            if (expectedReturnType == typeof(bool))
            {
                object v;
                return InvokeTryRead(_tryReadBool, luaValue, out v) ? v : null;
            }
            if (expectedReturnType == typeof(double) || expectedReturnType == typeof(float))
            {
                object v;
                return InvokeTryRead(_tryReadDouble, luaValue, out v) ? v : null;
            }
            if (expectedReturnType == typeof(string))
            {
                object v;
                return InvokeTryRead(_tryReadString, luaValue, out v) ? v : null;
            }

            string typeTag = ReadLuaValueTypeTag(luaValue);
            if (string.Equals(typeTag, "Boolean", StringComparison.Ordinal))
            {
                object v;
                return InvokeTryRead(_tryReadBool, luaValue, out v) ? v : null;
            }
            if (string.Equals(typeTag, "Number", StringComparison.Ordinal))
            {
                object v;
                return InvokeTryRead(_tryReadDouble, luaValue, out v) ? v : null;
            }
            if (string.Equals(typeTag, "String", StringComparison.Ordinal))
            {
                object v;
                return InvokeTryRead(_tryReadString, luaValue, out v) ? v : null;
            }

            return null;
        }

        private string ReadLuaValueTypeTag(object luaValue)
        {
            object tag = null;
            if (_luaValueTypeField != null) tag = _luaValueTypeField.GetValue(luaValue);
            else if (_luaValueTypeProp != null) tag = _luaValueTypeProp.GetValue(luaValue, null);
            return tag != null ? tag.ToString() : string.Empty;
        }

        private static bool InvokeTryRead(MethodInfo method, object target, out object value)
        {
            value = null;
            if (method == null) return false;
            object[] args = new object[1];
            object ok = method.Invoke(target, args);
            if (ok is bool && (bool)ok)
            {
                value = args[0];
                return true;
            }
            return false;
        }

        private static MethodInfo TryMakeGeneric(MethodInfo def, Type arg)
        {
            try { return def.MakeGenericMethod(arg); }
            catch (Exception) { return null; }
        }

        private static bool IsLuaCSharpStateType(Type type)
        {
            for (Type cur = type; cur != null; cur = cur.BaseType)
            {
                if (string.Equals(cur.FullName, "Lua.LuaState", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private void ObservePendingTaskFault(object taskObj)
        {
            if (taskObj == null) return;
            try
            {
                Task asTask = taskObj as Task;
                if (asTask == null && _taskAsTaskMethod != null)
                {
                    asTask = _taskAsTaskMethod.Invoke(taskObj, null) as Task;
                }
                if (asTask != null)
                {
                    asTask.ContinueWith(
                        delegate(Task t) { Exception ignored = t.Exception; },
                        TaskContinuationOptions.OnlyOnFaulted);
                }
            }
            catch (Exception)
            {
                // 静默兜底
            }
        }

        private void ResetCache()
        {
            _doStringAsyncMethod = null;
            _doStringParamCount = 0;
            _tryReadBool = null;
            _tryReadDouble = null;
            _tryReadString = null;
            _taskIsCompletedProp = null;
            _taskGetAwaiterMethod = null;
            _taskAsTaskMethod = null;
            _awaiterGetResultMethod = null;
            _luaValueTypeField = null;
            _luaValueTypeProp = null;
        }
    }
}
