using System;
using System.Collections.Generic;
using YounShin.UnityProfilerCli.Editor.Core.Compat;
using YounShin.UnityProfilerCli.Editor.Core.Models;
using UnityEditor;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace YounShin.UnityProfilerCli.Editor.Collectors
{
    /// <summary>
    /// 场景层级静态扫描器：检测已加载场景中的 UGUI 隐患（Canvas 动静混排、冗余 <c>RaycastTarget</c> 与全屏遮罩风险标记、
    /// 嵌套 <see cref="LayoutGroup"/>/<see cref="ContentSizeFitter"/>）以及 3D 静态合批与 GPU Instancing 优化机会。
    /// 仅基于 <see cref="Graphic"/> 基类工作，因此在零 TextMeshPro 依赖下同时覆盖 UGUI 与 TMP。
    /// </summary>
    public static class SceneHierarchyScanner
    {
        /// <summary>判定 Canvas 存在动静混排重建风险的最小 <see cref="Graphic"/> 子节点数量阈值。</summary>
        private const int CanvasMixMinGraphics = 25;
        /// <summary>推荐开启 GPU Instancing 或评估 SRP Batcher 的最少共享渲染器数量阈值。</summary>
        private const int InstancingMinSharedRenderers = 10;
        /// <summary>判定疑似材质实例化（<c>(Instance)</c>）泄漏的最小克隆实例数阈值。</summary>
        private const int MaterialInstanceLeakThreshold = 5;

        /// <summary>用于辅助识别全屏点击拦截器/遮罩节点的名称关键字列表（全小写子串匹配）。</summary>
        private static readonly string[] BlockerNameHints = new string[]
        {
            "blocker", "mask", "overlay", "backdrop", "dim", "modal", "shield", "clickcatcher", "raycast"
        };

        /// <summary>
        /// 执行完整的场景层级扫描，同时产出 UI 诊断汇总与渲染合批诊断汇总。
        /// </summary>
        /// <param name="movedObjectPaths">运行时采样期间发生位移的对象层级路径集合，用于静态合批排除。</param>
        /// <param name="uiSummary">输出的 UI 性能隐患汇总。</param>
        /// <param name="batchingSummary">输出的 3D 渲染合批与材质实例化汇总。</param>
        public static void Scan(
            HashSet<string> movedObjectPaths,
            out SceneUiSummary uiSummary,
            out RenderBatchingSummary batchingSummary)
        {
            uiSummary = ScanUi();
            batchingSummary = ScanRenderBatching(movedObjectPaths);
        }

        /// <summary>
        /// 扫描所有已加载场景中的 <see cref="Canvas"/> 与 <see cref="Graphic"/>，统计冗余射线检测、动静混排与嵌套布局风险。
        /// </summary>
        /// <returns>场景 UI 扫描汇总结果。</returns>
        public static SceneUiSummary ScanUi()
        {
            SceneUiSummary summary = new SceneUiSummary();
            Canvas[] canvases = UnityVersionCompat.FindAllSceneObjects<Canvas>();
            Graphic[] allGraphics = UnityVersionCompat.FindAllSceneObjects<Graphic>();

            summary.TotalCanvasCount = canvases.Length;
            summary.TotalGraphicCount = allGraphics.Length;

            // 按所属最近父级 Canvas 对所有有效场景 Graphic 分组（忽略 Prefab 资产等无效场景对象）。
            Dictionary<Canvas, List<Graphic>> byCanvas = new Dictionary<Canvas, List<Graphic>>();
            for (int i = 0; i < allGraphics.Length; i++)
            {
                Graphic g = allGraphics[i];
                if (g == null || !g.gameObject.scene.IsValid())
                {
                    continue;
                }

                Canvas parentCanvas = g.canvas;
                if (parentCanvas == null)
                {
                    parentCanvas = g.GetComponentInParent<Canvas>();
                }
                if (parentCanvas == null)
                {
                    continue;
                }

                List<Graphic> list;
                if (!byCanvas.TryGetValue(parentCanvas, out list))
                {
                    list = new List<Graphic>();
                    byCanvas[parentCanvas] = list;
                }
                list.Add(g);
            }

            foreach (KeyValuePair<Canvas, List<Graphic>> kvp in byCanvas)
            {
                Canvas canvas = kvp.Key;
                List<Graphic> graphics = kvp.Value;
                string canvasPath = UnityVersionCompat.GetHierarchyPath(canvas.transform);
                RectTransform canvasRect = canvas.GetComponent<RectTransform>();
                float canvasArea = canvasRect != null ? Mathf.Abs(canvasRect.rect.width * canvasRect.rect.height) : 0f;

                // 1. 检查冗余 RaycastTarget，并区分“疑似全屏遮罩/拦截层”以避免自动化误关拦截事件。
                RaycastRedundancyGroup rayGroup = new RaycastRedundancyGroup
                {
                    CanvasPath = canvasPath
                };

                for (int i = 0; i < graphics.Count; i++)
                {
                    Graphic g = graphics[i];
                    if (!g.raycastTarget)
                    {
                        continue;
                    }

                    if (HasInteractiveHandler(g.gameObject))
                    {
                        continue;
                    }

                    string gPath = UnityVersionCompat.GetHierarchyPath(g.transform);
                    bool suspectedBlocker = IsSuspectedFullScreenBlocker(g, canvasArea);
                    if (suspectedBlocker)
                    {
                        rayGroup.SuspectedBlockerCount++;
                        // 限制样本路径数量，防止大型 UI 场景撑爆报告上下文。
                        if (rayGroup.SuspectedBlockerPaths.Count < 8)
                        {
                            rayGroup.SuspectedBlockerPaths.Add(gPath);
                        }
                    }
                    else
                    {
                        rayGroup.RedundantCount++;
                        // 常规冗余样本最多保留 12 条供定位参考。
                        if (rayGroup.SampleGraphicPaths.Count < 12)
                        {
                            rayGroup.SampleGraphicPaths.Add(gPath);
                        }
                    }
                }

                if (rayGroup.RedundantCount > 0 || rayGroup.SuspectedBlockerCount > 0)
                {
                    summary.TotalRedundantRaycastTargets += rayGroup.RedundantCount;
                    summary.RaycastGroups.Add(rayGroup);
                }

                // 2. 检查 Canvas 动静混排风险（同一 Canvas 下 Graphic 过多且直属包含高频动态驱动组件）。
                if (graphics.Count >= CanvasMixMinGraphics)
                {
                    List<string> dynamicDrivers = FindDynamicDriversUnderCanvas(canvas);
                    if (dynamicDrivers.Count > 0)
                    {
                        CanvasRiskItem risk = new CanvasRiskItem
                        {
                            CanvasPath = canvasPath,
                            GraphicCount = graphics.Count,
                            DynamicDriverCount = dynamicDrivers.Count
                        };
                        // 最多采样 6 个动态驱动节点用于报告展示。
                        int limit = Math.Min(6, dynamicDrivers.Count);
                        for (int d = 0; d < limit; d++)
                        {
                            risk.DynamicDriverSamples.Add(dynamicDrivers[d]);
                        }
                        summary.CanvasRisks.Add(risk);
                    }
                }
            }

            // 3. 检查嵌套的 LayoutGroup 与 ContentSizeFitter（级联布局重建开销大）。
            LayoutGroup[] layoutGroups = UnityVersionCompat.FindAllSceneObjects<LayoutGroup>();
            HashSet<string> nestedPaths = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < layoutGroups.Length; i++)
            {
                LayoutGroup lg = layoutGroups[i];
                if (lg == null || !lg.gameObject.scene.IsValid())
                {
                    continue;
                }

                if (HasAncestorLayoutOrFitter(lg.transform))
                {
                    string path = UnityVersionCompat.GetHierarchyPath(lg.transform);
                    if (nestedPaths.Add(path) && summary.NestedLayoutPaths.Count < 16)
                    {
                        summary.NestedLayoutPaths.Add(path);
                    }
                }
            }

            ContentSizeFitter[] fitters = UnityVersionCompat.FindAllSceneObjects<ContentSizeFitter>();
            for (int i = 0; i < fitters.Length; i++)
            {
                ContentSizeFitter fitter = fitters[i];
                if (fitter == null || !fitter.gameObject.scene.IsValid())
                {
                    continue;
                }

                if (HasAncestorLayoutOrFitter(fitter.transform))
                {
                    string path = UnityVersionCompat.GetHierarchyPath(fitter.transform);
                    if (nestedPaths.Add(path) && summary.NestedLayoutPaths.Count < 16)
                    {
                        summary.NestedLayoutPaths.Add(path);
                    }
                }
            }

            return summary;
        }

        /// <summary>
        /// 扫描已加载场景中的 <see cref="MeshRenderer"/>，识别可静态合批候选对象、共享材质合批/Instancing 机会及疑似材质实例泄漏。
        /// </summary>
        /// <param name="movedObjectPaths">运行时采样期间发生位移的对象路径集合，命中者将被排除出静态合批候选。</param>
        /// <returns>3D 渲染合批诊断汇总结果。</returns>
        public static RenderBatchingSummary ScanRenderBatching(HashSet<string> movedObjectPaths)
        {
            RenderBatchingSummary summary = new RenderBatchingSummary();
            MeshRenderer[] renderers = UnityVersionCompat.FindAllSceneObjects<MeshRenderer>();
            summary.TotalSkinnedMeshRenderers = UnityVersionCompat.FindAllSceneObjects<SkinnedMeshRenderer>().Length;
            summary.TotalSpriteRenderers = UnityVersionCompat.FindAllSceneObjects<SpriteRenderer>().Length;
            summary.TotalParticleSystems = UnityVersionCompat.FindAllSceneObjects<ParticleSystem>().Length;
            bool isSrp = UnityVersionCompat.IsScriptableRenderPipeline();
            string pipelineName = UnityVersionCompat.DetectRenderPipelineName();

            Dictionary<Material, int> sharedMaterialCounts = new Dictionary<Material, int>();
            Dictionary<string, int> instanceNameCounts = new Dictionary<string, int>(StringComparer.Ordinal);

            for (int i = 0; i < renderers.Length; i++)
            {
                MeshRenderer mr = renderers[i];
                if (mr == null || !mr.gameObject.scene.IsValid())
                {
                    continue;
                }

                summary.TotalMeshRenderers++;
                string goPath = UnityVersionCompat.GetHierarchyPath(mr.transform);

                // 静态合批候选排除条件：已标记 Static Batching、采集期曾位移、或父级存在 Rigidbody/Animator 动态组件。
                bool isStatic = UnityVersionCompat.IsBatchingStatic(mr.gameObject);
                bool movedDuringPlay = movedObjectPaths != null && movedObjectPaths.Contains(goPath);
                bool hasDynamicComp = mr.GetComponentInParent<Rigidbody>() != null ||
                                      mr.GetComponentInParent<Animator>() != null;

                if (!isStatic && !movedDuringPlay && !hasDynamicComp)
                {
                    summary.NonStaticCandidateCount++;
                    // 最多保留 16 个未静态标记的样本路径。
                    if (summary.NonStaticCandidateSamples.Count < 16)
                    {
                        summary.NonStaticCandidateSamples.Add(goPath);
                    }
                }

                Material[] mats = mr.sharedMaterials;
                if (mats == null)
                {
                    continue;
                }

                for (int m = 0; m < mats.Length; m++)
                {
                    Material mat = mats[m];
                    if (mat == null)
                    {
                        continue;
                    }

                    // 名称以 " (Instance)" 结尾说明代码曾访问 renderer.material 产生克隆材质实例。
                    if (mat.name.EndsWith(" (Instance)", StringComparison.Ordinal))
                    {
                        string baseName = mat.name.Substring(0, mat.name.Length - " (Instance)".Length);
                        int instCount;
                        instanceNameCounts.TryGetValue(baseName, out instCount);
                        instanceNameCounts[baseName] = instCount + 1;
                        continue;
                    }

                    int count;
                    sharedMaterialCounts.TryGetValue(mat, out count);
                    sharedMaterialCounts[mat] = count + 1;
                }
            }

            foreach (KeyValuePair<Material, int> kvp in sharedMaterialCounts)
            {
                if (kvp.Value < InstancingMinSharedRenderers)
                {
                    continue;
                }

                Material mat = kvp.Key;
                string assetPath = AssetDatabase.GetAssetPath(mat);
                // 仅统计磁盘上存在材质资产的共享材质，排除运行时动态材质。
                if (string.IsNullOrEmpty(assetPath))
                {
                    continue;
                }

                if (!mat.enableInstancing)
                {
                    string note = isSrp
                        ? "Active pipeline is " + pipelineName + "; prefer SRP Batcher compatibility over GPU Instancing unless instancing is explicitly needed."
                        : "Built-in pipeline; enabling GPU Instancing on shared material can reduce draw call batches.";

                    summary.InstancingOpportunities.Add(new MaterialInstancingGroup
                    {
                        MaterialAssetPath = assetPath,
                        MaterialName = mat.name,
                        ShaderName = mat.shader != null ? mat.shader.name : "None",
                        RendererCount = kvp.Value,
                        InstancingEnabled = mat.enableInstancing,
                        RenderPipelineNote = note
                    });
                }
            }

            foreach (KeyValuePair<string, int> kvp in instanceNameCounts)
            {
                if (kvp.Value >= MaterialInstanceLeakThreshold)
                {
                    summary.SuspectedMaterialInstanceLeaks.Add(kvp.Key + " (Instance x" + kvp.Value + ")");
                }
            }

            return summary;
        }

        /// <summary>
        /// 在 Play Mode 对象仍存活时捕获运行期 <c>(Instance)</c> 材质泄漏；
        /// 退出 Play Mode 后运行时克隆材质会被销毁，编辑态静态扫描将无法察觉。
        /// </summary>
        /// <returns>疑似材质实例化泄漏的汇总描述列表。</returns>
        public static List<string> CaptureRuntimeMaterialInstanceLeaks()
        {
            List<string> leaks = new List<string>();
            MeshRenderer[] renderers = UnityVersionCompat.FindAllSceneObjects<MeshRenderer>();
            Dictionary<string, int> instanceNameCounts = new Dictionary<string, int>(StringComparer.Ordinal);

            for (int i = 0; i < renderers.Length; i++)
            {
                MeshRenderer mr = renderers[i];
                if (mr == null || !mr.gameObject.scene.IsValid())
                {
                    continue;
                }

                Material[] mats = mr.sharedMaterials;
                if (mats == null)
                {
                    continue;
                }

                for (int m = 0; m < mats.Length; m++)
                {
                    Material mat = mats[m];
                    if (mat == null || !mat.name.EndsWith(" (Instance)", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string baseName = mat.name.Substring(0, mat.name.Length - " (Instance)".Length);
                    int count;
                    instanceNameCounts.TryGetValue(baseName, out count);
                    instanceNameCounts[baseName] = count + 1;
                }
            }

            foreach (KeyValuePair<string, int> kvp in instanceNameCounts)
            {
                if (kvp.Value >= MaterialInstanceLeakThreshold)
                {
                    leaks.Add(kvp.Key + " (Instance x" + kvp.Value + ")");
                }
            }

            return leaks;
        }

        /// <summary>
        /// Collect unique project-local C# script paths (under Assets/) currently mounted on MonoBehaviours in loaded scenes.
        /// Lets external AI agents immediately locate live scene scripts without brittle regex smell scanners.
        /// </summary>
        public static List<string> CollectMountedScriptPaths()
        {
            List<string> paths = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            MonoBehaviour[] behaviours = UnityVersionCompat.FindAllSceneObjects<MonoBehaviour>();

            for (int i = 0; i < behaviours.Length; i++)
            {
                MonoBehaviour mb = behaviours[i];
                if (mb == null || !mb.gameObject.scene.IsValid())
                {
                    continue;
                }

                MonoScript script = MonoScript.FromMonoBehaviour(mb);
                if (script == null)
                {
                    continue;
                }

                string path = AssetDatabase.GetAssetPath(script);
                if (!string.IsNullOrEmpty(path) &&
                    path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) &&
                    path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                    seen.Add(path))
                {
                    paths.Add(path);
                }
            }

            paths.Sort(StringComparer.OrdinalIgnoreCase);
            return paths;
        }

        /// <summary>
        /// 判断给定 UI 对象是否承担交互或裁剪职责，若为 true 则其 <c>raycastTarget</c> 不应被视作冗余。
        /// </summary>
        /// <param name="go">待检测的 UI <see cref="GameObject"/>。</param>
        /// <returns>若具有交互处理器、父级 <see cref="Selectable"/> 引用或 <see cref="Mask"/> 组件则返回 true。</returns>
        private static bool HasInteractiveHandler(GameObject go)
        {
            if (go.GetComponent<Selectable>() != null || go.GetComponent<IEventSystemHandler>() != null)
            {
                return true;
            }

            // 若当前 Graphic 是祖先 Selectable 的 targetGraphic（例如 Button 的子级 Image/Label），需保留其射线检测能力。
            Selectable parentSelectable = go.GetComponentInParent<Selectable>();
            if (parentSelectable != null && parentSelectable.targetGraphic != null && parentSelectable.targetGraphic.gameObject == go)
            {
                return true;
            }

            // Mask 组件依赖 Graphic 渲染模板缓冲，且可能参与射线穿透过滤，保留不误报。
            if (go.GetComponent<Mask>() != null)
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// 根据节点命名关键字与相对于所属 Canvas 的面积占比（≥ 65%），识别疑似全屏遮罩/点击拦截层。
        /// </summary>
        /// <param name="graphic">待判断的 <see cref="Graphic"/> 组件。</param>
        /// <param name="canvasArea">所属 Canvas 的矩形面积。</param>
        /// <returns>疑似遮罩或全屏拦截层时返回 true。</returns>
        internal static bool IsSuspectedFullScreenBlocker(Graphic graphic, float canvasArea)
        {
            // 先按常见遮罩命名关键字快速命中。
            string lowerName = graphic.gameObject.name.ToLowerInvariant();
            for (int i = 0; i < BlockerNameHints.Length; i++)
            {
                if (lowerName.IndexOf(BlockerNameHints[i], StringComparison.Ordinal) >= 0)
                {
                    return true;
                }
            }

            // 再按面积占比兜底识别：覆盖 Canvas 面积达到 65% 及以上的无交互面板视为疑似遮罩。
            if (canvasArea > 1f)
            {
                RectTransform rt = graphic.rectTransform;
                if (rt != null)
                {
                    float area = Mathf.Abs(rt.rect.width * rt.rect.height);
                    if (area / canvasArea >= 0.65f)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// 查找直接隶属于指定根 <see cref="Canvas"/>（不包含已用子 Canvas 隔离的子树）的动态驱动组件。
        /// </summary>
        /// <param name="rootCanvas">待检查的根 Canvas。</param>
        /// <returns>动态驱动节点的层级路径列表。</returns>
        private static List<string> FindDynamicDriversUnderCanvas(Canvas rootCanvas)
        {
            List<string> drivers = new List<string>();
            Transform[] children = rootCanvas.GetComponentsInChildren<Transform>(true);

            for (int i = 0; i < children.Length; i++)
            {
                Transform child = children[i];
                if (child == null || child == rootCanvas.transform)
                {
                    continue;
                }

                // 跳过已被子 Canvas 隔离的子节点（子 Canvas 已阻断网格重建向上传播）。
                Canvas nearestCanvas = child.GetComponentInParent<Canvas>();
                if (nearestCanvas != rootCanvas)
                {
                    continue;
                }

                // 动画器、滑块、滚动视图与滚动条会高频脏标顶点/布局，与静态元素混排易引发整画布重建。
                if (child.GetComponent<Animator>() != null ||
                    child.GetComponent<Slider>() != null ||
                    child.GetComponent<ScrollRect>() != null ||
                    child.GetComponent<Scrollbar>() != null)
                {
                    drivers.Add(UnityVersionCompat.GetHierarchyPath(child));
                }
            }

            return drivers;
        }

        /// <summary>
        /// 向上遍历祖先节点（在遇到 <see cref="Canvas"/> 边界前停止），检测是否存在其他 <see cref="LayoutGroup"/> 或 <see cref="ContentSizeFitter"/>。
        /// </summary>
        /// <param name="t">起始节点的 <see cref="Transform"/>。</param>
        /// <returns>存在祖先布局或自适应组件时返回 true。</returns>
        private static bool HasAncestorLayoutOrFitter(Transform t)
        {
            Transform parent = t.parent;
            while (parent != null)
            {
                // 到达 Canvas 边界说明已被独立画布隔开，停止向上查找。
                if (parent.GetComponent<Canvas>() != null)
                {
                    return false;
                }
                if (parent.GetComponent<LayoutGroup>() != null || parent.GetComponent<ContentSizeFitter>() != null)
                {
                    return true;
                }
                parent = parent.parent;
            }
            return false;
        }
    }
}
