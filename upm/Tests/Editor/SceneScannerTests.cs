using System.Collections.Generic;
using NUnit.Framework;
using YounShin.UnityProfilerCli.Editor.Collectors;
using YounShin.UnityProfilerCli.Editor.Core.Models;
using UnityEngine;
using UnityEngine.UI;

namespace YounShin.UnityProfilerCli.Editor.Tests
{
    /// <summary>
    /// 场景层级静态扫描器单元测试，验证 UI 冗余射线检测、疑似遮罩识别、Canvas 动静混排、
    /// 嵌套布局组以及动态/物理物体的静态合批候选过滤。
    /// </summary>
    public class SceneScannerTests
    {
        // 每个用例独立的场景根节点，所有被测对象都挂在它下面，便于 TearDown 一次性清理
        private GameObject _testRoot;

        /// <summary>
        /// 每个测试前创建独立根节点以隔离测试层级对象。
        /// </summary>
        [SetUp]
        public void SetUp()
        {
            _testRoot = new GameObject("_UPC_SceneScannerTestRoot");
        }

        /// <summary>
        /// 每个测试后销毁临时测试根节点。
        /// </summary>
        [TearDown]
        public void TearDown()
        {
            if (_testRoot != null)
            {
                Object.DestroyImmediate(_testRoot);
                _testRoot = null;
            }
        }

        /// <summary>
        /// 验证 <see cref="SceneHierarchyScanner.ScanUi"/> 能准确识别 26 个装饰性冗余 raycastTarget、
        /// 排除交互按钮与疑似全屏遮罩、检测动静混排风险并记录嵌套 LayoutGroup 路径。
        /// </summary>
        [Test]
        public void SceneHierarchyScanner_DetectsRedundantRaycastsBlockersCanvasMixAndNestedLayout()
        {
            GameObject canvasGo = new GameObject("TestHUDCanvas", typeof(RectTransform), typeof(Canvas), typeof(GraphicRaycaster));
            canvasGo.transform.SetParent(_testRoot.transform, false);
            RectTransform canvasRt = canvasGo.GetComponent<RectTransform>();
            canvasRt.sizeDelta = new Vector2(1920f, 1080f);

            // 26 个开启 raycastTarget=true 的装饰性 Image（同时触发冗余射线检测与 >=25 节点的 Canvas 混排风险）
            for (int i = 0; i < 26; i++)
            {
                GameObject imgGo = new GameObject("DecoIcon_" + i, typeof(RectTransform), typeof(Image));
                imgGo.transform.SetParent(canvasGo.transform, false);
                imgGo.GetComponent<RectTransform>().sizeDelta = new Vector2(64f, 64f);
                imgGo.GetComponent<Image>().raycastTarget = true;
            }

            // 1 个可交互 Button，其目标 Image 不得被计为冗余
            GameObject btnGo = new GameObject("ActionButton", typeof(RectTransform), typeof(Image), typeof(Button));
            btnGo.transform.SetParent(canvasGo.transform, false);
            btnGo.GetComponent<Button>().targetGraphic = btnGo.GetComponent<Image>();
            btnGo.GetComponent<Image>().raycastTarget = true;

            // 1 个疑似全屏遮罩（必须与安全冗余列表分离）
            GameObject blockerGo = new GameObject("ModalBlocker", typeof(RectTransform), typeof(Image));
            blockerGo.transform.SetParent(canvasGo.transform, false);
            blockerGo.GetComponent<RectTransform>().sizeDelta = new Vector2(1920f, 1080f);
            blockerGo.GetComponent<Image>().raycastTarget = true;

            // 同一 Canvas 上的 1 个动态驱动组件（Slider），用于触发 CanvasDynamicStaticMix
            GameObject sliderGo = new GameObject("HpSlider", typeof(RectTransform), typeof(Slider));
            sliderGo.transform.SetParent(canvasGo.transform, false);

            // 嵌套 LayoutGroup 结构
            GameObject outerLayout = new GameObject("OuterLayout", typeof(RectTransform), typeof(VerticalLayoutGroup));
            outerLayout.transform.SetParent(canvasGo.transform, false);
            GameObject innerLayout = new GameObject("InnerLayout", typeof(RectTransform), typeof(HorizontalLayoutGroup));
            innerLayout.transform.SetParent(outerLayout.transform, false);

            SceneUiSummary ui = SceneHierarchyScanner.ScanUi();
            string expectedCanvasPath = "_UPC_SceneScannerTestRoot/TestHUDCanvas";

            Assert.GreaterOrEqual(ui.TotalCanvasCount, 1);
            RaycastRedundancyGroup hudGroup = FindGroup(ui.RaycastGroups, expectedCanvasPath);
            Assert.IsNotNull(hudGroup, "Expected raycast group for " + expectedCanvasPath);
            Assert.AreEqual(26, hudGroup.RedundantCount, "Exactly 26 decorative images should be redundant (Button and Blocker excluded).");
            Assert.AreEqual(1, hudGroup.SuspectedBlockerCount, "ModalBlocker should be classified as suspected blocker.");

            Assert.IsTrue(HasCanvasRisk(ui.CanvasRisks, expectedCanvasPath), "Expected Canvas dynamic/static mix risk.");
            Assert.IsTrue(ui.NestedLayoutPaths.Contains(expectedCanvasPath + "/OuterLayout/InnerLayout"), "Expected nested layout path.");
        }

        /// <summary>
        /// 验证 <see cref="SceneHierarchyScanner.ScanRenderBatching"/> 仅保留真正静止的候选物体，
        /// 排除运行期发生位移的物体及挂载了 <see cref="Rigidbody"/> 的物理物体。
        /// </summary>
        [Test]
        public void SceneHierarchyScanner_ExcludesMovedAndRigidbodyObjectsFromStaticCandidates()
        {
            GameObject staticCube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            staticCube.name = "PropStaticCandidate";
            staticCube.transform.SetParent(_testRoot.transform, false);

            GameObject movedCube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            movedCube.name = "PropMovedDuringPlay";
            movedCube.transform.SetParent(_testRoot.transform, false);

            GameObject physCube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            physCube.name = "PropWithRigidbody";
            physCube.transform.SetParent(_testRoot.transform, false);
            physCube.AddComponent<Rigidbody>();

            string prefix = "_UPC_SceneScannerTestRoot/";
            HashSet<string> moved = new HashSet<string> { prefix + "PropMovedDuringPlay" };
            RenderBatchingSummary batching = SceneHierarchyScanner.ScanRenderBatching(moved);

            Assert.IsTrue(batching.NonStaticCandidateSamples.Contains(prefix + "PropStaticCandidate"));
            Assert.IsFalse(batching.NonStaticCandidateSamples.Contains(prefix + "PropMovedDuringPlay"));
            Assert.IsFalse(batching.NonStaticCandidateSamples.Contains(prefix + "PropWithRigidbody"));
        }

        /// <summary>
        /// 在扫描结果列表中按完整 Canvas 路径查找对应的冗余射线分组。
        /// </summary>
        private static RaycastRedundancyGroup FindGroup(List<RaycastRedundancyGroup> groups, string canvasPath)
        {
            for (int i = 0; i < groups.Count; i++)
            {
                if (groups[i].CanvasPath == canvasPath)
                {
                    return groups[i];
                }
            }
            return null;
        }

        /// <summary>
        /// 判断指定 Canvas 路径是否命中了任何动静混排或布局风险条目。
        /// </summary>
        private static bool HasCanvasRisk(List<CanvasRiskItem> risks, string canvasPath)
        {
            for (int i = 0; i < risks.Count; i++)
            {
                if (risks[i].CanvasPath == canvasPath)
                {
                    return true;
                }
            }
            return false;
        }
    }
}
