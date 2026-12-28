using System;

namespace YounShin.UnityProfilerCli.LuaProbe
{
    /// <summary>
    /// Pluggable Lua VM reflection adapter contract (zero third-party compile dependencies, C# 7.3+ compatible).
    /// Custom or modified Lua frameworks can implement this interface and register via LuaRuntimeBridge.RegisterAdapter.
    /// </summary>
    public interface ILuaVmAdapter
    {
        string FrameworkName { get; }
        bool SupportsMemoryCount { get; }
        bool SupportsDeepHook { get; }
        bool TryBind(object vmInstance);
        bool TryEval(string code, string chunkName, Type expectedReturnType, out object firstResult);
        bool TryExec(string code, string chunkName);
        void OnSessionBegin(bool enableDeepHook);
        void OnSessionEnd();
        bool TryDrainNativeHotspots(int maxCount, out string[] rows);
        void Unbind(bool disposeOwnedVm);
    }
}
