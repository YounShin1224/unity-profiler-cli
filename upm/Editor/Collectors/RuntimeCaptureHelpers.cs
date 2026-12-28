using System;
using System.Collections.Generic;
using System.Reflection;
using YounShin.UnityProfilerCli.Editor.Core.Models;
using UnityEngine;

namespace YounShin.UnityProfilerCli.Editor.Collectors
{
    /// <summary>
    /// Helper utilities extracted from RuntimeProfilerCollector:
    /// 1) Deduplicated PlayMode Console error/exception capture;
    /// 2) Opt-in static method driver invocation (gated by UPC_ALLOW_INVOKE=1);
    /// 3) Max-pool peak-preserving frame timeline downsampling.
    /// </summary>
    internal static class RuntimeCaptureHelpers
    {
        private const int MaxRuntimeErrorEntries = 15;
        private static readonly object ErrorLock = new object();
        private static readonly Dictionary<string, RuntimeErrorEntry> ErrorMap = new Dictionary<string, RuntimeErrorEntry>(StringComparer.Ordinal);
        private static readonly List<RuntimeErrorEntry> ErrorOrder = new List<RuntimeErrorEntry>();

        public static void ResetErrors()
        {
            lock (ErrorLock)
            {
                ErrorMap.Clear();
                ErrorOrder.Clear();
            }
        }

        public static void RecordError(string condition, string stackTrace, LogType type, float elapsedSeconds)
        {
            if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert)
            {
                return;
            }

            string msg = condition ?? string.Empty;
            if (msg.Length > 400) msg = msg.Substring(0, 400) + "...";
            string trace = stackTrace ?? string.Empty;
            if (trace.Length > 800) trace = trace.Substring(0, 800) + "...";
            string key = type + "|" + msg;

            lock (ErrorLock)
            {
                RuntimeErrorEntry existing;
                if (ErrorMap.TryGetValue(key, out existing))
                {
                    existing.Count++;
                    return;
                }
                if (ErrorOrder.Count >= MaxRuntimeErrorEntries)
                {
                    return;
                }
                RuntimeErrorEntry entry = new RuntimeErrorEntry
                {
                    LogType = type.ToString(),
                    Message = msg,
                    StackTrace = trace,
                    Count = 1,
                    FirstElapsedSeconds = (float)Math.Round(Mathf.Max(0f, elapsedSeconds), 2)
                };
                ErrorMap[key] = entry;
                ErrorOrder.Add(entry);
            }
        }

        public static List<RuntimeErrorEntry> SnapshotErrors()
        {
            lock (ErrorLock)
            {
                return new List<RuntimeErrorEntry>(ErrorOrder);
            }
        }

        public static bool IsInvokeAllowedByEnvironment()
        {
            string val = Environment.GetEnvironmentVariable("UPC_ALLOW_INVOKE");
            return string.Equals(val, "1", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Invokes a parameterless public static method after PlayMode warmup ONLY when UPC_ALLOW_INVOKE=1 is set.
        /// Returns an objective diagnostic note describing the outcome.
        /// </summary>
        public static string InvokeConfiguredStaticMethod(string fullMethodName, float elapsedSeconds, out bool invoked)
        {
            invoked = false;
            if (string.IsNullOrEmpty(fullMethodName))
            {
                return string.Empty;
            }

            if (!IsInvokeAllowedByEnvironment())
            {
                return "Skipped --invoke '" + fullMethodName + "': set UPC_ALLOW_INVOKE=1 (or pass --allow-invoke in batchmode CLI) to permit invoking arbitrary static methods.";
            }

            int lastDot = fullMethodName.LastIndexOf('.');
            if (lastDot <= 0 || lastDot >= fullMethodName.Length - 1)
            {
                return "Failed to invoke '" + fullMethodName + "': expected Namespace.Type.Method.";
            }

            string typeName = fullMethodName.Substring(0, lastDot).Trim();
            string methodName = fullMethodName.Substring(lastDot + 1).Trim();
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            MethodInfo target = null;

            for (int i = 0; i < assemblies.Length; i++)
            {
                Type t = assemblies[i].GetType(typeName, false);
                if (t == null) continue;
                MethodInfo m = t.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                if (m != null)
                {
                    target = m;
                    break;
                }
            }

            if (target == null)
            {
                return "Failed to invoke '" + fullMethodName + "': public static parameterless method not found.";
            }

            try
            {
                target.Invoke(null, null);
                invoked = true;
                return "Invoked '" + fullMethodName + "' after warmup.";
            }
            catch (Exception ex)
            {
                Exception inner = ex.InnerException ?? ex;
                string note = "Invoked '" + fullMethodName + "' threw " + inner.GetType().Name + ": " + inner.Message;
                RecordError(note, inner.StackTrace ?? string.Empty, LogType.Exception, elapsedSeconds);
                return note;
            }
        }

        public static List<FrameTimelineSample> DownsampleTimelinePreservingSpikes(
            List<FrameTimelineSample> raw,
            int maxPoints,
            List<SpikeEventSample> spikes)
        {
            if (raw == null || raw.Count == 0)
            {
                return new List<FrameTimelineSample>();
            }
            if (raw.Count <= maxPoints)
            {
                return new List<FrameTimelineSample>(raw);
            }

            HashSet<int> spikeFrames = new HashSet<int>();
            if (spikes != null)
            {
                for (int i = 0; i < spikes.Count; i++)
                {
                    spikeFrames.Add(spikes[i].FrameIndex);
                }
            }

            List<FrameTimelineSample> result = new List<FrameTimelineSample>(maxPoints);
            double bucketSize = (double)raw.Count / maxPoints;
            for (int b = 0; b < maxPoints; b++)
            {
                int start = (int)Math.Floor(b * bucketSize);
                int end = Math.Min(raw.Count, (int)Math.Floor((b + 1) * bucketSize));
                if (end <= start) end = Math.Min(raw.Count, start + 1);

                FrameTimelineSample best = raw[start];
                for (int i = start + 1; i < end; i++)
                {
                    FrameTimelineSample cand = raw[i];
                    bool candIsSpike = cand.IsSpike || spikeFrames.Contains(cand.FrameIndex);
                    bool bestIsSpike = best.IsSpike || spikeFrames.Contains(best.FrameIndex);
                    if (candIsSpike && !bestIsSpike)
                    {
                        best = cand;
                    }
                    else if (candIsSpike == bestIsSpike && cand.PlayerLoopMs > best.PlayerLoopMs)
                    {
                        best = cand;
                    }
                }
                result.Add(best);
            }
            return result;
        }
    }
}
