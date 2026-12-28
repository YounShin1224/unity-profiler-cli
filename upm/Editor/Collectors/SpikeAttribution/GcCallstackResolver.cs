using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor.Profiling;

namespace YounShin.UnityProfilerCli.Editor.Collectors.SpikeAttribution
{
    /// <summary>
    /// Resolves managed GC.Alloc callstacks from Unity's HierarchyFrameDataView,
    /// aggregates distinct merged-sample callstacks, and identifies Lua bridge marker prefixes.
    /// </summary>
    public static class GcCallstackResolver
    {
        private const int MaxMergedSamplesToInspect = 8;
        private const int MaxDistinctStacks = 4;
        private const int MaxCombinedCallstackChars = 1600;

        private static readonly string[] IgnoredPrefixes = new string[]
        {
            "UnityEngine.",
            "UnityEditor.",
            "Unity.",
            "System.",
            "Mono.",
            "MS.",
            "TMPro.",
            "Newtonsoft.",
            "YounShin.UnityProfilerCli.",
            "GC.Alloc",
            "PlayerLoop"
        };

        private static readonly string[] LuaBridgePrefixes = new string[]
        {
            "XLua.",
            "CSObjectWrap.",
            "LuaInterface.",
            "ToLua.",
            "SLua.",
            "NLua.",
            "KeraLua.",
            "Lua.LuaState.",
            "Lua.LuaStateExtensions.",
            "Lua.LuaFunction.",
            "Lua.Runtime.",
            "Lua.Standard.",
            "Lua.CodeAnalysis.",
            "MoonSharp.Interpreter.",
            "Lua:",
            "LuaBehaviour."
        };

        private static readonly Regex ManagedFrameRegex = new Regex(
            @"(?:^|\s|at\s+)(?<type>[A-Za-z_][A-Za-z0-9_\.<>+]*)(?::|\.)(?<method>[A-Za-z_][A-Za-z0-9_<>]*)\s*\(",
            RegexOptions.Compiled);

        /// <summary>
        /// Resolves raw managed callstack(s) from a HierarchyFrameDataView item.
        /// In MergeSamplesWithTheSameName mode, inspects up to 8 merged samples and deduplicates distinct callstacks
        /// so multiple allocation sites merged under one sample name are not silently dropped.
        /// </summary>
        public static string TryResolveRawCallstack(HierarchyFrameDataView view, int itemId)
        {
            if (view == null || !view.valid || itemId == HierarchyFrameDataView.invalidSampleId)
            {
                return string.Empty;
            }

            try
            {
                int mergedCount = view.GetItemMergedSamplesCount(itemId);
                if (mergedCount > 1)
                {
                    int toInspect = Math.Min(mergedCount, MaxMergedSamplesToInspect);
                    HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
                    List<string> distinct = new List<string>(MaxDistinctStacks);

                    for (int i = 0; i < toInspect && distinct.Count < MaxDistinctStacks; i++)
                    {
                        string merged = view.ResolveItemMergedSampleCallstack(itemId, i);
                        if (!string.IsNullOrEmpty(merged))
                        {
                            string trimmed = merged.Trim();
                            if (seen.Add(trimmed))
                            {
                                distinct.Add(trimmed);
                            }
                        }
                    }

                    if (distinct.Count == 1)
                    {
                        return TruncateCallstack(distinct[0]);
                    }
                    if (distinct.Count > 1)
                    {
                        StringBuilder sb = new StringBuilder();
                        for (int i = 0; i < distinct.Count; i++)
                        {
                            if (i > 0) sb.Append("\n---\n");
                            sb.Append(distinct[i]);
                            if (sb.Length >= MaxCombinedCallstackChars) break;
                        }
                        return TruncateCallstack(sb.ToString());
                    }
                }

                string resolved = view.ResolveItemCallstack(itemId);
                if (!string.IsNullOrEmpty(resolved))
                {
                    return TruncateCallstack(resolved.Trim());
                }

                if (mergedCount == 1)
                {
                    string singleMerged = view.ResolveItemMergedSampleCallstack(itemId, 0);
                    if (!string.IsNullOrEmpty(singleMerged))
                    {
                        return TruncateCallstack(singleMerged.Trim());
                    }
                }
            }
            catch (Exception)
            {
                // Expected when a non-GC marker lacks callstack metadata.
            }

            return string.Empty;
        }

        public static List<string> ParseManagedUserFrames(string rawCallstack, int maxFrames = 6)
        {
            List<string> results = new List<string>();
            if (string.IsNullOrEmpty(rawCallstack))
            {
                return results;
            }

            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            string[] lines = rawCallstack.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length && results.Count < maxFrames; i++)
            {
                string line = lines[i].Trim();
                if (string.IsNullOrEmpty(line)) continue;

                Match match = ManagedFrameRegex.Match(line);
                if (!match.Success) continue;

                string typeName = match.Groups["type"].Value;
                string methodName = match.Groups["method"].Value;
                if (IsIgnoredPrefix(typeName) ||
                    IsIgnoredPrefix(typeName + "." + methodName) ||
                    IsLuaBridgeFrame(typeName) ||
                    IsLuaBridgeFrame(typeName + "." + methodName))
                {
                    continue;
                }

                int plusIdx = typeName.IndexOf('+');
                if (plusIdx > 0)
                {
                    string nested = typeName.Substring(plusIdx + 1);
                    typeName = typeName.Substring(0, plusIdx);
                    int lt = nested.IndexOf('<');
                    int gt = nested.IndexOf('>');
                    if (lt >= 0 && gt > lt + 1)
                    {
                        methodName = nested.Substring(lt + 1, gt - lt - 1);
                    }
                }

                if (methodName == ".ctor" || methodName == ".cctor") continue;

                string candidate = typeName + "." + methodName;
                if (seen.Add(candidate))
                {
                    results.Add(candidate);
                }
            }

            return results;
        }

        public static bool IsLuaBridgeFrame(string symbolOrMarker)
        {
            if (string.IsNullOrEmpty(symbolOrMarker)) return false;

            string trimmed = symbolOrMarker.Trim();
            for (int i = 0; i < LuaBridgePrefixes.Length; i++)
            {
                if (trimmed.StartsWith(LuaBridgePrefixes[i], StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return trimmed.StartsWith("CSObjectWrap.", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.IndexOf(".CSObjectWrap.", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string TruncateCallstack(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= MaxCombinedCallstackChars)
            {
                return text ?? string.Empty;
            }
            return text.Substring(0, MaxCombinedCallstackChars) + "\n... [truncated]";
        }

        private static bool IsIgnoredPrefix(string typeName)
        {
            for (int i = 0; i < IgnoredPrefixes.Length; i++)
            {
                if (typeName.StartsWith(IgnoredPrefixes[i], StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
