using System.IO;
using NUnit.Framework;
using YounShin.UnityProfilerCli.Editor.Collectors;
using YounShin.UnityProfilerCli.Editor.Core.Models;
using UnityEditorInternal;
using UnityEngine;

namespace YounShin.UnityProfilerCli.Editor.Tests
{
    public class SnapshotStoreAndCompatTests
    {
        [Test]
        public void SnapshotStore_RoundTripsPayloadWithNullableMetricsAndSpikes()
        {
            PerfSnapshotPayload payload = new PerfSnapshotPayload();
            payload.Meta.SnapshotId = "unit_test_roundtrip";
            payload.Meta.CaptureMode = CaptureMode.InteractiveSpike.ToString();
            payload.Runtime.HasRuntimeData = true;
            payload.Runtime.PlayerLoopMedianMs = 14.25f;
            payload.Runtime.TrianglesAvg = null;
            payload.SceneScriptPaths.Add("Assets/Scripts/Enemy.cs");
            payload.SpikeEvents.Add(new SpikeEventSample
            {
                FrameIndex = 123,
                ElapsedSeconds = 4.5f,
                PlayerLoopMs = 68.4f,
                GcAllocKB = 512.0f,
                TriggerReason = "FrameTime+GC Spike",
                ActionContextTags = new System.Collections.Generic.List<string> { "[4.40s] UI Click: HUD/BtnOpenBag" }
            });

            string savedPath = SnapshotStore.Save(payload, "test_roundtrip.json", false);
            try
            {
                Assert.IsTrue(File.Exists(savedPath));
                StringAssert.Contains("Library", savedPath);

                PerfSnapshotPayload loaded = SnapshotStore.LoadFromPath(savedPath);
                Assert.IsNotNull(loaded);
                Assert.AreEqual("unit_test_roundtrip", loaded.Meta.SnapshotId);
                Assert.AreEqual(14.25f, loaded.Runtime.PlayerLoopMedianMs);
                Assert.IsNull(loaded.Runtime.TrianglesAvg);
                Assert.AreEqual(1, loaded.SpikeEvents.Count);
                Assert.AreEqual(1, loaded.SceneScriptPaths.Count);
                Assert.AreEqual("Assets/Scripts/Enemy.cs", loaded.SceneScriptPaths[0]);
                Assert.AreEqual("None", loaded.Meta.LuaFrameworkHint);
                Assert.IsNull(loaded.Runtime.LuaBridgeAvgMs);
                Assert.IsNull(loaded.Runtime.LuaMemoryAvgKB);
            }
            finally
            {
                if (File.Exists(savedPath))
                {
                    File.Delete(savedPath);
                }
            }
        }

        [Test]
        public void SamplingConditionGuard_RestoresSettingsOnDispose()
        {
            int origVSync = QualitySettings.vSyncCount;
            int origTargetFps = Application.targetFrameRate;
            bool origProfEnabled = ProfilerDriver.enabled;

            using (SamplingConditionGuard guard = new SamplingConditionGuard(false))
            {
                Assert.AreEqual(0, QualitySettings.vSyncCount);
                Assert.AreEqual(-1, Application.targetFrameRate);
                Assert.IsTrue(ProfilerDriver.enabled);
                Assert.IsTrue(guard.VSyncWasForcedOff);
            }

            Assert.AreEqual(origVSync, QualitySettings.vSyncCount);
            Assert.AreEqual(origTargetFps, Application.targetFrameRate);
            Assert.AreEqual(origProfEnabled, ProfilerDriver.enabled);
        }

        [Test]
        public void SamplingConditionGuard_RestoreIfLeakedRecoversInterruptedSessionState()
        {
            int origVSync = QualitySettings.vSyncCount;
            int origTargetFps = Application.targetFrameRate;
            bool origProfEnabled = ProfilerDriver.enabled;

            SamplingConditionGuard leaked = new SamplingConditionGuard(false);
            Assert.IsNotNull(leaked);
            Assert.AreEqual(0, QualitySettings.vSyncCount);
            Assert.IsTrue(ProfilerDriver.enabled);

            bool recovered = SamplingConditionGuard.RestoreIfLeaked();
            Assert.IsTrue(recovered);
            Assert.AreEqual(origVSync, QualitySettings.vSyncCount);
            Assert.AreEqual(origTargetFps, Application.targetFrameRate);
            Assert.AreEqual(origProfEnabled, ProfilerDriver.enabled);
            Assert.IsFalse(SamplingConditionGuard.RestoreIfLeaked());
        }
    }
}
