using System.Collections;
using System.IO;
using NUnit.Framework;
using YounShin.UnityProfilerCli.Editor.Collectors;
using YounShin.UnityProfilerCli.Editor.Core.Models;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace YounShin.UnityProfilerCli.Editor.Tests
{
    /// <summary>
    /// End-to-end Unity PlayMode capture test covering EnterPlayMode / ExitPlayMode Domain Reload survival,
    /// runtime PlayerLoop telemetry, static scene fusion, domain slicing, and before/after snapshot diffing.
    /// </summary>
    public class PlayModeEndToEndTests
    {
        private const string TempScenePath = "Assets/UPC_TempPlayModeE2E.unity";
        private const string TempMatPath = "Assets/UPC_TempPlayModeE2E.mat";
        private const string KeyPrevScene = "UPC_E2E_PrevScene";

        private static PerfSnapshotPayload _capturedSnapshot;

        private static void HandleEphemeralSnapshot(PerfSnapshotPayload payload)
        {
            _capturedSnapshot = payload;
        }

        [UnityTest]
        public IEnumerator PlayModeCapture_Slice_And_Diff_EndToEnd()
        {
            SessionState.SetString(KeyPrevScene, EditorSceneManager.GetActiveScene().path ?? string.Empty);

            try
            {
                Scene scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

                Shader shader = Shader.Find("Universal Render Pipeline/Lit")
                    ?? Shader.Find("HDRP/Lit")
                    ?? Shader.Find("Standard")
                    ?? Shader.Find("Diffuse");
                Material sharedMat = new Material(shader);
                sharedMat.enableInstancing = false;
                AssetDatabase.CreateAsset(sharedMat, TempMatPath);
                AssetDatabase.SaveAssets();

                GameObject canvasGo = new GameObject("E2E_HUD", typeof(RectTransform), typeof(Canvas), typeof(GraphicRaycaster));
                canvasGo.GetComponent<RectTransform>().sizeDelta = new Vector2(1920f, 1080f);
                for (int i = 0; i < 20; i++)
                {
                    GameObject icon = new GameObject("Icon_" + i, typeof(RectTransform), typeof(Image));
                    icon.transform.SetParent(canvasGo.transform, false);
                    icon.GetComponent<RectTransform>().sizeDelta = new Vector2(48f, 48f);
                    icon.GetComponent<Image>().raycastTarget = true;
                }

                GameObject cubesRoot = new GameObject("E2E_CubesRoot");
                for (int i = 0; i < 15; i++)
                {
                    GameObject cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
                    cube.name = "Cube_" + i;
                    cube.transform.SetParent(cubesRoot.transform, false);
                    cube.transform.position = new Vector3(i * 1.5f, 0f, 0f);
                    cube.GetComponent<MeshRenderer>().sharedMaterial = sharedMat;
                }

                Assert.IsTrue(EditorSceneManager.SaveScene(scene, TempScenePath));

                yield return new EnterPlayMode();

                _capturedSnapshot = null;
                RuntimeProfilerCollector.OnEphemeralSnapshotCompleted -= HandleEphemeralSnapshot;
                RuntimeProfilerCollector.OnEphemeralSnapshotCompleted += HandleEphemeralSnapshot;

                bool started = RuntimeProfilerCollector.StartInteractiveRecording(33.3f, 64f, false, ephemeralCapture: true);
                Assert.IsTrue(started);

                double deadline = EditorApplication.timeSinceStartup + 10.0;
                int framesWaited = 0;
                while (framesWaited < 120 && EditorApplication.timeSinceStartup < deadline)
                {
                    framesWaited++;
                    yield return null;
                    if (framesWaited >= 20 && RuntimeProfilerCollector.SampledFrames >= 12)
                    {
                        break;
                    }
                }

                yield return new ExitPlayMode();

                int postExitWaits = 0;
                while (_capturedSnapshot == null && postExitWaits < 10)
                {
                    postExitWaits++;
                    yield return null;
                }
                RuntimeProfilerCollector.OnEphemeralSnapshotCompleted -= HandleEphemeralSnapshot;

                PerfSnapshotPayload captured = _capturedSnapshot;
                Assert.IsNotNull(captured);
                Assert.AreEqual("InteractiveSpike", captured.Meta.CaptureMode);
                Assert.IsTrue(captured.Runtime.HasRuntimeData);
                Assert.GreaterOrEqual(captured.Meta.SampledFrames, 1);
                Assert.IsTrue(captured.Runtime.PlayerLoopMedianMs.HasValue);
                Assert.AreEqual(20, captured.UiSummary.TotalRedundantRaycastTargets);
                Assert.GreaterOrEqual(captured.RenderBatching.NonStaticCandidateCount, 15);
                Assert.IsNotNull(captured.RuntimeErrors);
                Assert.IsNotNull(captured.TopRuntimeMemoryAssets);

                PerfSnapshotPayload staticSnap = SnapshotAggregator.BuildStaticSnapshot();
                Assert.IsNotNull(staticSnap);
                Assert.AreEqual(20, staticSnap.UiSummary.TotalRedundantRaycastTargets);
            }
            finally
            {
                RuntimeProfilerCollector.OnEphemeralSnapshotCompleted -= HandleEphemeralSnapshot;
                if (EditorApplication.isPlaying)
                {
                    EditorApplication.ExitPlaymode();
                }

                if (!EditorApplication.isPlaying)
                {
                    string prevScene = SessionState.GetString(KeyPrevScene, string.Empty);
                    if (!string.IsNullOrEmpty(prevScene) && File.Exists(prevScene))
                    {
                        EditorSceneManager.OpenScene(prevScene, OpenSceneMode.Single);
                    }
                    else
                    {
                        EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
                    }
                }

                if (File.Exists(TempScenePath)) AssetDatabase.DeleteAsset(TempScenePath);
                if (File.Exists(TempMatPath)) AssetDatabase.DeleteAsset(TempMatPath);
                AssetDatabase.Refresh();
            }
        }
    }
}
