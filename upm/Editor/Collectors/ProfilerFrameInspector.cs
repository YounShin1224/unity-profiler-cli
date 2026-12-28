using System;
using System.Collections.Generic;
using YounShin.UnityProfilerCli.Editor.Collectors.SpikeAttribution;
using YounShin.UnityProfilerCli.Editor.Core.Models;
using UnityEditor.Profiling;
using UnityEditorInternal;
using UnityEngine;

namespace YounShin.UnityProfilerCli.Editor.Collectors
{
    /// <summary>
    /// Stateless Unity Profiler HierarchyFrameDataView inspector and frame statistics utility.
    /// Reuses scratch buffers on per-frame paths to minimize observer GC allocations,
    /// and supports multi-frame hotspot aggregation to reduce single-frame jitter.
    /// </summary>
    internal static class ProfilerFrameInspector
    {
        public const float MinHotspotCpuSelfMs = 0.01f;
        public const float MinHotspotGcKB = 0.1f;

        private static readonly HashSet<string> NoiseMarkers = new HashSet<string>(StringComparer.Ordinal)
        {
            "EditorLoop",
            "WaitForTargetFPS",
            "Gfx.WaitForPresent",
            "Gfx.WaitForPresentOnGfxThread",
            "WaitForJobGroupID",
            "Profiler.CollectGlobalStats",
            "Semaphore.WaitForSignal",
            "PlayerLoop",
            "Overhead",
            "Others"
        };

        private const int MaxLuaBridgeScanDepth = 16;
        private static readonly List<int> RootChildrenScratch = new List<int>(32);
        private static readonly List<int>[] LuaBridgeChildrenScratch = CreateDepthScratch(MaxLuaBridgeScanDepth + 1);

        private static List<int>[] CreateDepthScratch(int depthSlots)
        {
            List<int>[] arr = new List<int>[depthSlots];
            for (int i = 0; i < depthSlots; i++)
            {
                arr[i] = new List<int>(16);
            }
            return arr;
        }

        public static bool TryReadPlayerLoopSummary(int frameIndex, out float playerLoopMs, out float playerLoopGcKB)
        {
            float unusedLuaMs;
            float unusedLuaGc;
            return TryReadPlayerLoopSummary(frameIndex, false, out playerLoopMs, out playerLoopGcKB, out unusedLuaMs, out unusedLuaGc);
        }

        public static bool TryReadPlayerLoopSummary(
            int frameIndex,
            bool scanLuaBridge,
            out float playerLoopMs,
            out float playerLoopGcKB,
            out float luaBridgeMs,
            out float luaBridgeGcKB)
        {
            playerLoopMs = 0f;
            playerLoopGcKB = 0f;
            luaBridgeMs = 0f;
            luaBridgeGcKB = 0f;

            HierarchyFrameDataView view = null;
            try
            {
                HierarchyFrameDataView.ViewModes modes =
                    HierarchyFrameDataView.ViewModes.MergeSamplesWithTheSameName |
                    HierarchyFrameDataView.ViewModes.HideEditorOnlySamples;

                view = ProfilerDriver.GetHierarchyFrameDataView(
                    frameIndex,
                    0,
                    modes,
                    HierarchyFrameDataView.columnTotalTime,
                    false);

                if (view == null || !view.valid)
                {
                    return false;
                }

                int rootId = view.GetRootItemID();
                RootChildrenScratch.Clear();
                view.GetItemChildren(rootId, RootChildrenScratch);

                int playerLoopId = FindChildByName(view, RootChildrenScratch, "PlayerLoop");
                if (playerLoopId != HierarchyFrameDataView.invalidSampleId)
                {
                    playerLoopMs = view.GetItemColumnDataAsFloat(playerLoopId, HierarchyFrameDataView.columnTotalTime);
                    float gcBytes = view.GetItemColumnDataAsFloat(playerLoopId, HierarchyFrameDataView.columnGcMemory);
                    playerLoopGcKB = gcBytes / 1024f;
                    if (scanLuaBridge)
                    {
                        float bridgeGcBytes = 0f;
                        AccumulateLuaBridgeSubtree(view, playerLoopId, 0, MaxLuaBridgeScanDepth, ref luaBridgeMs, ref bridgeGcBytes);
                        luaBridgeGcKB = bridgeGcBytes / 1024f;
                    }
                    return true;
                }

                float sumMs = 0f;
                float sumGcBytes = 0f;
                float fallbackBridgeGcBytes = 0f;
                for (int i = 0; i < RootChildrenScratch.Count; i++)
                {
                    int childId = RootChildrenScratch[i];
                    string name = view.GetItemName(childId);
                    if (name == "EditorLoop" || name == "WaitForTargetFPS" || name == "Gfx.WaitForPresent")
                    {
                        continue;
                    }
                    sumMs += view.GetItemColumnDataAsFloat(childId, HierarchyFrameDataView.columnTotalTime);
                    sumGcBytes += view.GetItemColumnDataAsFloat(childId, HierarchyFrameDataView.columnGcMemory);
                    if (scanLuaBridge)
                    {
                        AccumulateLuaBridgeSubtree(view, childId, 0, 12, ref luaBridgeMs, ref fallbackBridgeGcBytes);
                    }
                }

                playerLoopMs = sumMs;
                playerLoopGcKB = sumGcBytes / 1024f;
                luaBridgeGcKB = fallbackBridgeGcBytes / 1024f;
                return sumMs > 0f || RootChildrenScratch.Count > 0;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                RootChildrenScratch.Clear();
                if (view != null)
                {
                    view.Dispose();
                }
            }
        }

        private static void AccumulateLuaBridgeSubtree(
            HierarchyFrameDataView view,
            int nodeId,
            int depth,
            int maxDepth,
            ref float bridgeMs,
            ref float bridgeGcBytes)
        {
            if (depth > maxDepth || depth >= LuaBridgeChildrenScratch.Length || !view.HasItemChildren(nodeId))
            {
                return;
            }

            List<int> children = LuaBridgeChildrenScratch[depth];
            children.Clear();
            view.GetItemChildren(nodeId, children);
            for (int i = 0; i < children.Count; i++)
            {
                int childId = children[i];
                string name = view.GetItemName(childId);
                if (string.IsNullOrEmpty(name) || name == "EditorLoop") continue;

                if (GcCallstackResolver.IsLuaBridgeFrame(name))
                {
                    bridgeMs += view.GetItemColumnDataAsFloat(childId, HierarchyFrameDataView.columnTotalTime);
                    bridgeGcBytes += view.GetItemColumnDataAsFloat(childId, HierarchyFrameDataView.columnGcMemory);
                    continue;
                }

                AccumulateLuaBridgeSubtree(view, childId, depth + 1, maxDepth, ref bridgeMs, ref bridgeGcBytes);
            }
            children.Clear();
        }

        private sealed class HotspotAccumulator
        {
            public string Name;
            public string Path;
            public double SelfMsSum;
            public double TotalMsSum;
            public double GcKBSum;
            public long CallsSum;
            public int ObservedFrames;
            public float PeakScore;
            public int PeakFrameIndex;
            public string BestCallstack = string.Empty;
        }

        /// <summary>
        /// Extracts and averages CPU/GC hotspots across up to 5 distinct representative frames
        /// (P50, P75, P90, P95, Max inside [minValidFrame, maxValidFrame]) to suppress single-frame jitter.
        /// FrameIndex records the peak frame where each hotspot scored highest.
        /// </summary>
        public static void ExtractMultiFrameHotspots(
            List<float> values,
            List<int> frameIndices,
            int minValidFrame,
            int maxValidFrame,
            int maxCpu,
            int maxGc,
            out List<HotspotSample> topCpu,
            out List<HotspotSample> topGc)
        {
            topCpu = new List<HotspotSample>();
            topGc = new List<HotspotSample>();

            List<int> repFrames = SelectRepresentativeFrames(values, frameIndices, minValidFrame, maxValidFrame);
            if (repFrames.Count == 0)
            {
                return;
            }
            if (repFrames.Count == 1)
            {
                ExtractFrameHotspots(repFrames[0], maxCpu, maxGc, out topCpu, out topGc);
                return;
            }

            Dictionary<string, HotspotAccumulator> map = new Dictionary<string, HotspotAccumulator>(StringComparer.Ordinal);
            int successfulFrames = 0;

            for (int f = 0; f < repFrames.Count; f++)
            {
                List<HotspotSample> frameAll = ExtractAllFrameSamples(repFrames[f]);
                if (frameAll.Count == 0) continue;
                successfulFrames++;

                for (int i = 0; i < frameAll.Count; i++)
                {
                    HotspotSample s = frameAll[i];
                    string key = s.Name + "|" + s.Path;
                    HotspotAccumulator acc;
                    if (!map.TryGetValue(key, out acc))
                    {
                        acc = new HotspotAccumulator
                        {
                            Name = s.Name,
                            Path = s.Path,
                            PeakScore = -1f,
                            PeakFrameIndex = s.FrameIndex
                        };
                        map[key] = acc;
                    }

                    acc.SelfMsSum += s.SelfMs;
                    acc.TotalMsSum += s.TotalMs;
                    acc.GcKBSum += s.GcKB;
                    acc.CallsSum += s.Calls;
                    acc.ObservedFrames++;

                    float score = s.SelfMs + (s.GcKB * 0.05f);
                    if (score > acc.PeakScore)
                    {
                        acc.PeakScore = score;
                        acc.PeakFrameIndex = s.FrameIndex;
                    }
                    if (!string.IsNullOrEmpty(s.ResolvedCallstack) &&
                        s.ResolvedCallstack.Length > acc.BestCallstack.Length)
                    {
                        acc.BestCallstack = s.ResolvedCallstack;
                    }
                }
            }

            if (successfulFrames == 0)
            {
                return;
            }

            List<HotspotSample> aggregated = new List<HotspotSample>(map.Count);
            foreach (KeyValuePair<string, HotspotAccumulator> kvp in map)
            {
                HotspotAccumulator acc = kvp.Value;
                float avgSelf = (float)Math.Round(acc.SelfMsSum / successfulFrames, 3);
                float avgTotal = (float)Math.Round(acc.TotalMsSum / successfulFrames, 3);
                float avgGc = (float)Math.Round(acc.GcKBSum / successfulFrames, 2);
                int avgCalls = Math.Max(1, (int)Math.Round((double)acc.CallsSum / Math.Max(1, acc.ObservedFrames)));

                aggregated.Add(new HotspotSample
                {
                    Name = acc.Name,
                    Path = acc.Path,
                    SelfMs = avgSelf,
                    TotalMs = avgTotal,
                    GcKB = avgGc,
                    Calls = avgCalls,
                    FrameIndex = acc.PeakFrameIndex,
                    ResolvedCallstack = acc.BestCallstack
                });
            }

            List<HotspotSample> cpuSorted = new List<HotspotSample>(aggregated);
            cpuSorted.Sort((a, b) => b.SelfMs.CompareTo(a.SelfMs));
            for (int i = 0; i < cpuSorted.Count && topCpu.Count < maxCpu; i++)
            {
                if (cpuSorted[i].SelfMs >= MinHotspotCpuSelfMs) topCpu.Add(cpuSorted[i]);
            }

            List<HotspotSample> gcSorted = new List<HotspotSample>(aggregated);
            gcSorted.Sort((a, b) => b.GcKB.CompareTo(a.GcKB));
            for (int i = 0; i < gcSorted.Count && topGc.Count < maxGc; i++)
            {
                if (gcSorted[i].GcKB >= MinHotspotGcKB) topGc.Add(gcSorted[i]);
            }
        }

        private static List<int> SelectRepresentativeFrames(
            List<float> values,
            List<int> frameIndices,
            int minValidFrame,
            int maxValidFrame)
        {
            List<int> chosen = new List<int>(5);
            if (values == null || frameIndices == null || values.Count == 0 || values.Count != frameIndices.Count)
            {
                return chosen;
            }

            float[] quantiles = new float[] { 0.50f, 0.75f, 0.90f, 0.95f, 1.00f };
            HashSet<int> seen = new HashSet<int>();
            for (int q = 0; q < quantiles.Length; q++)
            {
                float target = ComputePercentile(values, quantiles[q]);
                int frame = FindFrameClosestToValueInRange(values, frameIndices, target, minValidFrame, maxValidFrame);
                if (frame >= 0 && seen.Add(frame))
                {
                    chosen.Add(frame);
                }
            }
            return chosen;
        }

        public static void ExtractFrameHotspots(
            int frameIndex,
            int maxCpu,
            int maxGc,
            out List<HotspotSample> topCpu,
            out List<HotspotSample> topGc)
        {
            topCpu = new List<HotspotSample>();
            topGc = new List<HotspotSample>();

            List<HotspotSample> allSamples = ExtractAllFrameSamples(frameIndex);
            if (allSamples.Count == 0) return;

            List<HotspotSample> cpuSorted = new List<HotspotSample>(allSamples);
            cpuSorted.Sort((a, b) => b.SelfMs.CompareTo(a.SelfMs));
            for (int i = 0; i < cpuSorted.Count && topCpu.Count < maxCpu; i++)
            {
                if (cpuSorted[i].SelfMs >= MinHotspotCpuSelfMs) topCpu.Add(cpuSorted[i]);
            }

            List<HotspotSample> gcSorted = new List<HotspotSample>(allSamples);
            gcSorted.Sort((a, b) => b.GcKB.CompareTo(a.GcKB));
            for (int i = 0; i < gcSorted.Count && topGc.Count < maxGc; i++)
            {
                if (gcSorted[i].GcKB >= MinHotspotGcKB) topGc.Add(gcSorted[i]);
            }
        }

        private static List<HotspotSample> ExtractAllFrameSamples(int frameIndex)
        {
            List<HotspotSample> allSamples = new List<HotspotSample>(128);
            HierarchyFrameDataView view = null;
            try
            {
                HierarchyFrameDataView.ViewModes modes =
                    HierarchyFrameDataView.ViewModes.MergeSamplesWithTheSameName |
                    HierarchyFrameDataView.ViewModes.HideEditorOnlySamples;

                view = ProfilerDriver.GetHierarchyFrameDataView(
                    frameIndex,
                    0,
                    modes,
                    HierarchyFrameDataView.columnSelfTime,
                    false);

                if (view == null || !view.valid)
                {
                    return allSamples;
                }

                int rootId = view.GetRootItemID();
                List<int> rootChildren = new List<int>();
                view.GetItemChildren(rootId, rootChildren);

                int startNode = FindChildByName(view, rootChildren, "PlayerLoop");
                if (startNode == HierarchyFrameDataView.invalidSampleId)
                {
                    startNode = rootId;
                }

                TraverseSubtree(view, startNode, frameIndex, 0, 12, allSamples);
            }
            catch (Exception)
            {
                // Expected if the frame was evicted from the ProfilerDriver ring buffer.
            }
            finally
            {
                if (view != null)
                {
                    view.Dispose();
                }
            }
            return allSamples;
        }

        private static void TraverseSubtree(
            HierarchyFrameDataView view,
            int nodeId,
            int frameIndex,
            int depth,
            int maxDepth,
            List<HotspotSample> output)
        {
            if (depth > maxDepth) return;

            List<int> children = new List<int>();
            view.GetItemChildren(nodeId, children);
            for (int i = 0; i < children.Count; i++)
            {
                int childId = children[i];
                string name = view.GetItemName(childId);
                if (string.IsNullOrEmpty(name) || name == "EditorLoop") continue;

                float selfMs = view.GetItemColumnDataAsFloat(childId, HierarchyFrameDataView.columnSelfTime);
                float totalMs = view.GetItemColumnDataAsFloat(childId, HierarchyFrameDataView.columnTotalTime);
                float gcBytes = view.GetItemColumnDataAsFloat(childId, HierarchyFrameDataView.columnGcMemory);
                float gcKB = gcBytes / 1024f;

                if (!NoiseMarkers.Contains(name) && (selfMs >= MinHotspotCpuSelfMs || gcKB >= MinHotspotGcKB))
                {
                    int calls = 0;
                    int.TryParse(view.GetItemColumnData(childId, HierarchyFrameDataView.columnCalls), out calls);

                    string rawCallstack = string.Empty;
                    if (gcKB >= MinHotspotGcKB || name == "GC.Alloc")
                    {
                        rawCallstack = GcCallstackResolver.TryResolveRawCallstack(view, childId);
                    }

                    output.Add(new HotspotSample
                    {
                        Name = name,
                        Path = view.GetItemPath(childId),
                        SelfMs = (float)Math.Round(selfMs, 3),
                        TotalMs = (float)Math.Round(totalMs, 3),
                        GcKB = (float)Math.Round(gcKB, 2),
                        Calls = calls,
                        FrameIndex = frameIndex,
                        ResolvedCallstack = rawCallstack
                    });
                }

                if (view.HasItemChildren(childId))
                {
                    TraverseSubtree(view, childId, frameIndex, depth + 1, maxDepth, output);
                }
            }
        }

        private static int FindChildByName(HierarchyFrameDataView view, List<int> children, string targetName)
        {
            for (int i = 0; i < children.Count; i++)
            {
                if (view.GetItemName(children[i]) == targetName)
                {
                    return children[i];
                }
            }
            return HierarchyFrameDataView.invalidSampleId;
        }

        public static float ComputePercentile(List<float> values, float percentile)
        {
            if (values == null || values.Count == 0) return 0f;
            List<float> sorted = new List<float>(values);
            sorted.Sort();
            int index = Mathf.Clamp((int)Math.Ceiling(percentile * sorted.Count) - 1, 0, sorted.Count - 1);
            return sorted[index];
        }

        public static float ComputeRecentMedian(List<float> values, int window)
        {
            if (values == null || values.Count < 5) return 0f;
            int start = Math.Max(0, values.Count - window);
            List<float> slice = new List<float>(values.Count - start);
            for (int i = start; i < values.Count; i++) slice.Add(values[i]);
            slice.Sort();
            return slice[slice.Count / 2];
        }

        public static void AppendBounded<T>(List<T> list, T value, int maxCount)
        {
            if (list.Count >= maxCount)
            {
                list.RemoveAt(0);
            }
            list.Add(value);
        }

        public static int FindFrameClosestToValueInRange(
            List<float> values,
            List<int> frameIndices,
            float target,
            int minValidFrame,
            int maxValidFrame)
        {
            if (values == null || frameIndices == null || values.Count == 0 || values.Count != frameIndices.Count)
            {
                return -1;
            }

            int bestIdx = -1;
            float bestDiff = float.MaxValue;
            for (int i = 0; i < values.Count; i++)
            {
                int f = frameIndices[i];
                if (minValidFrame >= 0 && f < minValidFrame) continue;
                if (maxValidFrame >= 0 && f > maxValidFrame) continue;

                float diff = Math.Abs(values[i] - target);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestIdx = i;
                }
            }
            return bestIdx >= 0 ? frameIndices[bestIdx] : -1;
        }
    }
}
