# Optional Multi-Framework Lua Runtime Probe (`Samples~/LuaRuntimeProbe`)

本可选 Sample 为 Unity Lua 工程提供零第三方 DLL 编译依赖的运行时探针桥接（不带 `.asmdef`，所有框架均通过轻量反射胶水适配器 `Adapters/` 接入，误导入纯 C# 工程也不会产生编译报错）。

## 1. 一行接入现有业务工程

在游戏初始化 Lua VM 之后调用（按实例类型自动匹配对应框架适配器）：

```csharp
YounShin.UnityProfilerCli.LuaProbe.LuaRuntimeBridge.Attach(myLuaVm);
```

在释放 Lua VM 之前调用：

```csharp
YounShin.UnityProfilerCli.LuaProbe.LuaRuntimeBridge.Detach();
```

若使用魔改或自研 Lua 框架，可实现 `ILuaVmAdapter` 并调用 `LuaRuntimeBridge.RegisterAdapter(() => new MyCustomAdapter())`。

## 2. 当前内置胶水适配器

| 框架 | 传入对象类型 | `collectgarbage("count")` | `debug.sethook` |
| :--- | :--- | :---: | :---: |
| **xLua** | `XLua.LuaEnv` | 支持 | 支持 |
| **ToLua / LuaFramework / uLua** | `LuaInterface.LuaState`（或 `LuaClient`） | 支持 | 支持 |
| **SLua** | `SLua.LuaState`（或 `SLua.LuaSvr`） | 支持 | 支持 |
| **NLua** | `NLua.Lua` | 支持 | 支持 |
| **Lua-CSharp**（`nuskey8/Lua-CSharp`） | `Lua.LuaState` | 跳过（纯 C# 堆，避免误触发 `GC.Collect`） | 支持（需开启 Debug/OS 库） |
| **MoonSharp** | `MoonSharp.Interpreter.Script` | 跳过（纯 C# 堆，`collectgarbage("count")` 返回 Nil） | 不支持（改用 `PerformanceStats.Execution` 增量统计） |

> 对纯 C# 托管堆 VM（Lua-CSharp / MoonSharp），其内存分配本身发生在托管堆，已直接由 Unity Profiler `GcAllocAvgKB` 与 Level 1 桥接统计覆盖；探针绝不调用会误触发 .NET `GC.Collect()` 的接口。

## 3. 低失真手动打点辅助

业务入口可直接调用 `lua_profiler_hook.sample("Module", "Func", fn)` 产生 `Lua:<Module>:<Func>` Unity Profiler Marker（自动兼容 xLua `CS.`、ToLua/SLua `UnityEngine.` 与 NLua `luanet.import_type`）。
