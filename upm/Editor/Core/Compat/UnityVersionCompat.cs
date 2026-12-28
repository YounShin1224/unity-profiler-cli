using System;
using System.Collections.Generic;
using Unity.Profiling;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace YounShin.UnityProfilerCli.Editor.Core.Compat
{
    /// <summary>
    /// 跨版本兼容性辅助工具类，覆盖 Unity 2020.3 LTS 至 Unity 6。
    /// 严格遵循 C# 8.0 子集（不使用文件级命名空间、目标类型 new 或范围/索引运算符）。
    /// </summary>
    public static class UnityVersionCompat
    {
        // 设计原则：全项目所有“跨版本会变的 Unity API”都必须集中在本类里做 #if 分支，
        // 其余业务代码只调用这里的统一封装，从而保证一套源码在 2020.3 ~ 6.x 都能编译。

        /// <summary>
        /// 查找当前场景中指定类型的全部对象（包含未激活对象）。
        /// </summary>
        /// <typeparam name="T">UnityEngine.Object 的派生类型。</typeparam>
        /// <returns>匹配的对象数组。</returns>
        public static T[] FindAllSceneObjects<T>() where T : UnityEngine.Object
        {
            // 按 Unity 主版本切换对象查找 API，规避旧版废弃警告及 Unity 6.4 签名变更。
#if UNITY_6000_4_OR_NEWER
            return UnityEngine.Object.FindObjectsByType<T>(FindObjectsInactive.Include);
#elif UNITY_2023_1_OR_NEWER
            return UnityEngine.Object.FindObjectsByType<T>(FindObjectsInactive.Include, FindObjectsSortMode.None);
#else
            return UnityEngine.Object.FindObjectsOfType<T>(true);
#endif
        }

        /// <summary>
        /// 获取 Unity 对象的跨版本唯一字符串键，用于字典索引与去重。
        /// </summary>
        /// <param name="obj">目标 Unity 对象。</param>
        /// <returns>对象唯一标识字符串；若对象为空则返回空字符串。</returns>
        public static string GetObjectKey(UnityEngine.Object obj)
        {
            if (obj == null)
            {
                return string.Empty;
            }
            // Unity 6.3 起推荐使用 EntityId 替代已废弃的 GetInstanceID。
#if UNITY_6000_3_OR_NEWER
            return obj.GetEntityId().ToString();
#else
            return obj.GetInstanceID().ToString();
#endif
        }

        /// <summary>
        /// 检测当前项目启用的渲染管线名称（Built-in / URP / HDRP / CustomSRP）。
        /// </summary>
        /// <returns>包含管线类型与资产类名的可读名称。</returns>
        public static string DetectRenderPipelineName()
        {
            RenderPipelineAsset asset = GraphicsSettings.currentRenderPipeline;
            // 未配置 currentRenderPipeline 即代表使用内置管线（Built-in）。
            if (asset == null)
            {
                return "Built-in";
            }

            string typeName = asset.GetType().Name;
            if (typeName.IndexOf("Universal", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "URP (" + typeName + ")";
            }

            if (typeName.IndexOf("HD", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "HDRP (" + typeName + ")";
            }

            return "CustomSRP (" + typeName + ")";
        }

        /// <summary>
        /// 判断当前项目是否使用可编程渲染管线（SRP，如 URP/HDRP）。
        /// </summary>
        /// <returns>若已配置 currentRenderPipeline 则返回 true。</returns>
        public static bool IsScriptableRenderPipeline()
        {
            return GraphicsSettings.currentRenderPipeline != null;
        }

        /// <summary>
        /// 检查指定 GameObject 是否标记了 BatchingStatic 静态合批标志。
        /// </summary>
        /// <param name="go">目标 GameObject。</param>
        /// <returns>若包含 BatchingStatic 标志则返回 true；对象为空时返回 false。</returns>
        public static bool IsBatchingStatic(GameObject go)
        {
            if (go == null)
            {
                return false;
            }
            // 临时抑制 StaticEditorFlags.BatchingStatic 在新版 Unity 中的废弃警告（0618）。
#pragma warning disable 0618
            StaticEditorFlags flags = GameObjectUtility.GetStaticEditorFlags(go);
            return (flags & StaticEditorFlags.BatchingStatic) != 0;
#pragma warning restore 0618
        }

        /// <summary>
        /// 尝试启动指定类别与统计项名称的 ProfilerRecorder。
        /// </summary>
        /// <param name="category">Profiler 统计类别。</param>
        /// <param name="statName">计数器名称。</param>
        /// <param name="capacity">环形缓冲区采样容量。</param>
        /// <returns>有效的 ProfilerRecorder；若当前版本或平台不支持则返回默认无效实例。</returns>
        public static ProfilerRecorder TryStartRecorder(ProfilerCategory category, string statName, int capacity)
        {
            // 不同 Unity 版本 / 平台支持的计数器集合不同，启动失败时静默降级而不是抛异常中断采集。
            try
            {
                ProfilerRecorder recorder = ProfilerRecorder.StartNew(category, statName, capacity);
                if (recorder.Valid)
                {
                    return recorder;
                }
                recorder.Dispose();
            }
            catch (Exception)
            {
                // 当前 Unity 版本或平台不支持该计数器；调用方会将无效 recorder 视作空指标。
            }

            return default(ProfilerRecorder);
        }

        /// <summary>
        /// 安全释放 ProfilerRecorder 并将其重置为默认值，避免重复释放。
        /// </summary>
        /// <param name="recorder">待释放的 ProfilerRecorder 引用。</param>
        public static void SafeDisposeRecorder(ref ProfilerRecorder recorder)
        {
            if (recorder.Valid)
            {
                recorder.Dispose();
            }
            recorder = default(ProfilerRecorder);
        }

        /// <summary>
        /// 判断当前编辑器中是否至少打开了一个 Scene 视图窗口。
        /// </summary>
        /// <returns>存在打开的 SceneView 时返回 true。</returns>
        public static bool IsSceneViewOpen()
        {
            return SceneView.sceneViews != null && SceneView.sceneViews.Count > 0;
        }

        /// <summary>
        /// 构建指定 Transform 在场景层级中的完整路径（以 "/" 分隔）。
        /// </summary>
        /// <param name="transform">目标 Transform。</param>
        /// <returns>从根节点到目标节点的层级路径；若为空则返回空字符串。</returns>
        public static string GetHierarchyPath(Transform transform)
        {
            if (transform == null)
            {
                return string.Empty;
            }

            // 从叶子节点逐级向上收集名称，最后反转得到“根/…/叶”的顺序。
            List<string> parts = new List<string>(8);
            Transform current = transform;
            while (current != null)
            {
                parts.Add(current.name);
                current = current.parent;
            }

            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }
    }
}
