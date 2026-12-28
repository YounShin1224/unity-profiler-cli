import fs from "node:fs";
import path from "node:path";
import crypto from "node:crypto";

const SNAPSHOTS_REL_DIR = path.join("Library", "UnityProfilerCli", "Snapshots");
const LAST_SNAPSHOT_REL = path.join(SNAPSHOTS_REL_DIR, "last_snapshot.json");
export const DEFAULT_UPM_PACKAGE_BASE_URL = "https://github.com/YounShin1224/unity-profiler-cli.git?path=/upm";
export const DEFAULT_UPM_PACKAGE_REF = "v0.1.0";
export const DEFAULT_UPM_PACKAGE_URL = `${DEFAULT_UPM_PACKAGE_BASE_URL}#${DEFAULT_UPM_PACKAGE_REF}`;
export const UPM_PACKAGE_NAME = "com.younshin.unity-profiler-cli";

function readJsonSafe(filePath) {
  try {
    return JSON.parse(fs.readFileSync(filePath, "utf8"));
  } catch {
    return null;
  }
}

/**
 * List project scenes directly from disk (Assets/*.unity + ProjectSettings/EditorBuildSettings.asset) in 0ms.
 */
export function listScenesLocal(projectPath) {
  const buildMap = new Map();
  const buildSettingsPath = path.join(projectPath, "ProjectSettings", "EditorBuildSettings.asset");
  if (fs.existsSync(buildSettingsPath)) {
    try {
      const yaml = fs.readFileSync(buildSettingsPath, "utf8");
      const entryRegex = /-\s*enabled:\s*(\d+)\s*[\r\n]+\s*path:\s*([^\r\n]+)/g;
      let match;
      let enabledIdx = 0;
      while ((match = entryRegex.exec(yaml)) !== null) {
        const enabled = match[1] === "1";
        const scenePath = match[2].trim().replace(/^['"]|['"]$/g, "").replace(/\\/g, "/");
        if (scenePath && !buildMap.has(scenePath.toLowerCase())) {
          buildMap.set(scenePath.toLowerCase(), {
            inBuildSettings: true,
            buildEnabled: enabled,
            buildIndex: enabled ? enabledIdx : -1,
          });
        }
        if (enabled) enabledIdx++;
      }
    } catch {
      // Ignore malformed YAML and still list Assets/**/*.unity.
    }
  }

  const assetsDir = path.join(projectPath, "Assets");
  const seen = new Set();
  const items = [];

  function walkAssets(dir) {
    if (!fs.existsSync(dir)) return;
    let entries;
    try {
      entries = fs.readdirSync(dir, { withFileTypes: true });
    } catch {
      return;
    }
    for (const entry of entries) {
      if (entry.name.startsWith(".")) continue;
      const full = path.join(dir, entry.name);
      if (entry.isDirectory()) {
        walkAssets(full);
      } else if (entry.name.toLowerCase().endsWith(".unity")) {
        const rel = path.relative(projectPath, full).replace(/\\/g, "/");
        const key = rel.toLowerCase();
        if (seen.has(key)) continue;
        seen.add(key);
        const bs = buildMap.get(key);
        items.push({
          path: rel,
          inBuildSettings: Boolean(bs),
          buildEnabled: Boolean(bs && bs.buildEnabled),
          buildIndex: bs ? bs.buildIndex : -1,
        });
      }
    }
  }

  walkAssets(assetsDir);

  items.sort((a, b) => {
    if (a.buildEnabled !== b.buildEnabled) return a.buildEnabled ? -1 : 1;
    if (a.buildIndex >= 0 && b.buildIndex >= 0 && a.buildIndex !== b.buildIndex) {
      return a.buildIndex - b.buildIndex;
    }
    return a.path.localeCompare(b.path, undefined, { sensitivity: "base" });
  });

  return items;
}

/**
 * List persisted snapshot files under Library/UnityProfilerCli/Snapshots/ in 0ms.
 */
export function listSnapshotFilesLocal(projectPath) {
  const dir = path.join(projectPath, SNAPSHOTS_REL_DIR);
  if (!fs.existsSync(dir)) return [];
  const entries = fs
    .readdirSync(dir, { withFileTypes: true })
    .filter((e) => e.isFile() && e.name.toLowerCase().endsWith(".json") && e.name.toLowerCase() !== "last_snapshot.json")
    .map((e) => {
      const full = path.join(dir, e.name);
      let mtimeMs = 0;
      try {
        mtimeMs = fs.statSync(full).mtimeMs;
      } catch {}
      return { full, name: e.name, mtimeMs };
    });

  entries.sort((a, b) => b.mtimeMs - a.mtimeMs || b.name.localeCompare(a.name));
  return entries.map((e) => e.full);
}

export function listSnapshotsLocal(projectPath, limit = 20) {
  const files = listSnapshotFilesLocal(projectPath);
  const max = Math.max(1, Math.min(200, Number(limit) || 20));
  const result = [];
  for (const filePath of files) {
    if (result.length >= max) break;
    const snap = readJsonSafe(filePath);
    if (!snap) continue;
    const meta = snap.meta || {};
    const rt = snap.runtime || {};
    result.push({
      snapshotId: meta.snapshotId || path.basename(filePath, ".json"),
      filePath,
      captureMode: meta.captureMode || "",
      activeScenePath: meta.activeScenePath || "",
      capturedAtUtc: meta.capturedAtUtc || "",
      sampledFrames: meta.sampledFrames || 0,
      spikeCount: Array.isArray(snap.spikeEvents) ? snap.spikeEvents.length : 0,
      runtimeErrorCount: Array.isArray(snap.runtimeErrors) ? snap.runtimeErrors.length : 0,
      playerLoopMedianMs: rt.playerLoopMedianMs ?? null,
      gcAllocAvgKB: rt.gcAllocAvgKB ?? null,
    });
  }
  return result;
}

export function resolveSnapshotLocal(projectPath, snapshotId = "latest") {
  const snapsDir = path.resolve(projectPath, SNAPSHOTS_REL_DIR);
  const id = (snapshotId || "latest").trim();

  if (!id || id.toLowerCase() === "latest") {
    const lastPath = path.join(projectPath, LAST_SNAPSHOT_REL);
    if (fs.existsSync(lastPath)) {
      const snap = readJsonSafe(lastPath);
      if (snap) return { snapshot: snap, filePath: lastPath };
    }
    const files = listSnapshotFilesLocal(projectPath);
    if (files.length > 0) {
      const snap = readJsonSafe(files[0]);
      if (snap) return { snapshot: snap, filePath: files[0] };
    }
    return null;
  }

  // Direct file path inside Snapshots directory
  const resolvedCandidate = path.resolve(id);
  if (
    fs.existsSync(resolvedCandidate) &&
    resolvedCandidate.toLowerCase().startsWith(snapsDir.toLowerCase() + path.sep)
  ) {
    const snap = readJsonSafe(resolvedCandidate);
    if (snap) return { snapshot: snap, filePath: resolvedCandidate };
  }

  const files = listSnapshotFilesLocal(projectPath);
  for (const filePath of files) {
    const stem = path.basename(filePath, ".json");
    if (stem.toLowerCase() === id.toLowerCase()) {
      const snap = readJsonSafe(filePath);
      if (snap) return { snapshot: snap, filePath };
    }
    const snap = readJsonSafe(filePath);
    if (snap && snap.meta && String(snap.meta.snapshotId || "").toLowerCase() === id.toLowerCase()) {
      return { snapshot: snap, filePath };
    }
  }
  return null;
}

function buildCompactMeta(meta = {}) {
  const out = {
    snapshotId: meta.snapshotId || "",
    unityVersion: meta.unityVersion || "",
    renderPipeline: meta.renderPipeline || "",
    graphicsDeviceType: meta.graphicsDeviceType || "",
    isBatchMode: Boolean(meta.isBatchMode),
    captureMode: meta.captureMode || "",
    activeScenePath: meta.activeScenePath || "",
    sampledFrames: meta.sampledFrames || 0,
    durationSeconds: meta.durationSeconds || 0,
    sceneViewOpen: Boolean(meta.sceneViewOpenDuringCapture),
    deepProfileEnabled: Boolean(meta.deepProfileEnabled),
    gcCallstacksEnabled: Boolean(meta.gcCallstacksEnabled),
    vSyncForcedOff: Boolean(meta.vSyncForcedOff),
    profilerBufferOverflowed: Boolean(meta.profilerBufferOverflowed),
  };
  if (meta.invokedMethod) out.invokedMethod = meta.invokedMethod;
  if (meta.luaFrameworkHint && String(meta.luaFrameworkHint).toLowerCase() !== "none") {
    out.luaFrameworkHint = meta.luaFrameworkHint;
  }
  if (meta.luaHookEnabled) out.luaHookEnabled = true;
  return out;
}

function resolveArrayByPath(root, dottedPath) {
  const parts = dottedPath.split(".");
  let cur = root;
  for (const part of parts) {
    if (!cur || typeof cur !== "object") return null;
    cur = cur[part];
  }
  return Array.isArray(cur) ? cur : null;
}

function enforceCharBudget(root, charBudget, trimOrder) {
  let json = JSON.stringify(root);
  if (json.length <= charBudget) return { root, json };

  // Trim nested raycast sample paths first
  const rayGroups = resolveArrayByPath(root, "uiSummary.raycastGroups");
  if (rayGroups) {
    for (let i = rayGroups.length - 1; i >= 0 && json.length > charBudget; i--) {
      const samples = rayGroups[i] && rayGroups[i].sampleGraphicPaths;
      if (Array.isArray(samples) && samples.length > 2) {
        while (samples.length > 2 && json.length > charBudget) {
          samples.pop();
        }
        json = JSON.stringify(root);
      }
    }
  }

  let truncated = false;
  for (const fieldPath of trimOrder) {
    if (json.length <= charBudget) break;
    const arr = resolveArrayByPath(root, fieldPath);
    if (!arr || arr.length <= 1) continue;
    let est = json.length;
    let removed = false;
    while (arr.length > 1 && est > charBudget) {
      const dropped = arr.pop();
      est = Math.max(0, est - JSON.stringify(dropped).length - 1);
      removed = true;
    }
    if (removed) {
      truncated = true;
      json = JSON.stringify(root);
    }
  }

  for (const fieldPath of trimOrder) {
    if (json.length <= charBudget) break;
    const arr = resolveArrayByPath(root, fieldPath);
    if (!arr || arr.length === 0) continue;
    arr.length = 0;
    truncated = true;
    json = JSON.stringify(root);
  }

  if (truncated) {
    root.truncatedByBudget = true;
    json = JSON.stringify(root);
  }
  return { root, json };
}

/**
 * Build a token-budgeted domain telemetry slice in 0ms directly from a persisted snapshot JSON.
 */
export function buildDomainSliceLocal(projectPath, domain, snapshotId = "latest", tokenBudget = 4000) {
  const resolved = resolveSnapshotLocal(projectPath, snapshotId);
  if (!resolved) {
    throw new Error(`Snapshot not found: ${snapshotId || "latest"}`);
  }

  const snap = resolved.snapshot;
  const rt = snap.runtime || {};
  const norm = String(domain || "").trim().toLowerCase();
  const clampedBudget = Math.max(600, Math.min(32000, Number(tokenBudget) || 4000));
  const charBudget = Math.max(1500, clampedBudget * 3);

  let root;
  let trimOrder;

  if (norm === "cpugc" || norm === "cpu" || norm === "gc") {
    root = {
      meta: buildCompactMeta(snap.meta),
      runtime: {
        hasRuntimeData: Boolean(rt.hasRuntimeData),
        playerLoopAvgMs: rt.playerLoopAvgMs ?? null,
        playerLoopMedianMs: rt.playerLoopMedianMs ?? null,
        playerLoopP95Ms: rt.playerLoopP95Ms ?? null,
        playerLoopMaxMs: rt.playerLoopMaxMs ?? null,
        estimatedFpsFromMedian: rt.estimatedFpsFromMedian ?? null,
        gcAllocAvgKB: rt.gcAllocAvgKB ?? null,
        gcAllocP95KB: rt.gcAllocP95KB ?? null,
        gcAllocMaxKB: rt.gcAllocMaxKB ?? null,
      },
      topCpuHotspots: structuredClone(snap.topCpuHotspots || []),
      topGcHotspots: structuredClone(snap.topGcHotspots || []),
      spikeEvents: structuredClone(snap.spikeEvents || []),
      runtimeErrors: structuredClone(snap.runtimeErrors || []),
      sceneScriptPaths: structuredClone(snap.sceneScriptPaths || []),
    };
    trimOrder = ["sceneScriptPaths", "runtimeErrors", "spikeEvents", "topGcHotspots", "topCpuHotspots"];
  } else if (norm === "renderui" || norm === "render" || norm === "ui") {
    root = {
      meta: buildCompactMeta(snap.meta),
      renderRuntime: {
        batchesAvg: rt.batchesAvg ?? null,
        batchesMax: rt.batchesMax ?? null,
        setPassAvg: rt.setPassAvg ?? null,
        drawCallsAvg: rt.drawCallsAvg ?? null,
        trianglesAvg: rt.trianglesAvg ?? null,
      },
      uiSummary: structuredClone(snap.uiSummary || {}),
      renderBatching: structuredClone(snap.renderBatching || {}),
    };
    trimOrder = [
      "uiSummary.nestedLayoutPaths",
      "renderBatching.nonStaticCandidateSamples",
      "renderBatching.suspectedMaterialInstanceLeaks",
      "renderBatching.instancingOpportunities",
      "uiSummary.raycastGroups",
      "uiSummary.canvasRisks",
    ];
  } else if (norm === "asset" || norm === "assets" || norm === "memory") {
    const findings = structuredClone(snap.assetFindings || []);
    findings.sort((a, b) => (b.estimatedMemoryKB || 0) - (a.estimatedMemoryKB || 0));
    const memAssets = structuredClone(snap.topRuntimeMemoryAssets || []);
    memAssets.sort((a, b) => (b.memoryMB || 0) - (a.memoryMB || 0));
    root = {
      meta: buildCompactMeta(snap.meta),
      memoryRuntime: {
        totalUsedMemoryMB: rt.totalUsedMemoryMB ?? null,
        textureMemoryMB: rt.textureMemoryMB ?? null,
        meshMemoryMB: rt.meshMemoryMB ?? null,
      },
      topRuntimeMemoryAssets: memAssets,
      assetFindings: findings,
    };
    trimOrder = ["assetFindings", "topRuntimeMemoryAssets"];
  } else if (norm === "spikes" || norm === "spike") {
    const spikes = structuredClone(snap.spikeEvents || []);
    root = {
      meta: buildCompactMeta(snap.meta),
      spikeCount: spikes.length,
      spikeEvents: spikes,
      runtimeErrors: structuredClone(snap.runtimeErrors || []),
      frameTimeline: structuredClone(snap.frameTimeline || []),
      sceneScriptPaths: structuredClone(snap.sceneScriptPaths || []),
    };
    trimOrder = ["frameTimeline", "sceneScriptPaths", "runtimeErrors", "spikeEvents"];
  } else if (norm === "lua") {
    root = {
      meta: buildCompactMeta(snap.meta),
      luaRuntime: {
        frameworkHint: (snap.meta && snap.meta.luaFrameworkHint) || "None",
        hookEnabled: Boolean(snap.meta && snap.meta.luaHookEnabled),
        luaBridgeAvgMs: rt.luaBridgeAvgMs ?? null,
        luaBridgeGcAvgKB: rt.luaBridgeGcAvgKB ?? null,
        luaMemoryAvgKB: rt.luaMemoryAvgKB ?? null,
        luaMemoryDeltaKBPerFrame: rt.luaMemoryDeltaKBPerFrame ?? null,
      },
      runtimeLuaHotspots: structuredClone(snap.runtimeLuaHotspots || []),
      notes: structuredClone((snap.meta && snap.meta.notes) || []),
    };
    trimOrder = ["notes", "runtimeLuaHotspots"];
  } else {
    throw new Error(`Unsupported slice domain '${domain}'. Expected CpuGc, RenderUi, Asset, Spikes, or Lua.`);
  }

  const trimmed = enforceCharBudget(root, charBudget, trimOrder);
  return {
    snapshotId: (snap.meta && snap.meta.snapshotId) || path.basename(resolved.filePath, ".json"),
    snapshotPath: resolved.filePath,
    domain,
    tokenBudget: clampedBudget,
    charLength: trimmed.json.length,
    slice: trimmed.root,
  };
}

function computeMetricDelta(before, after, noiseBandPct) {
  const b = typeof before === "number" && Number.isFinite(before) ? before : null;
  const a = typeof after === "number" && Number.isFinite(after) ? after : null;
  if (b === null || a === null) {
    return { before: b, after: a, delta: null, deltaPct: null, beyondNoiseBand: false };
  }
  const rawDelta = a - b;
  const delta = Number(rawDelta.toFixed(4));
  let deltaPct = null;
  let beyondNoiseBand = false;
  if (Math.abs(b) > 0.0001) {
    deltaPct = Number(((rawDelta / b) * 100).toFixed(2));
    beyondNoiseBand = Math.abs(deltaPct) >= noiseBandPct;
  } else if (Math.abs(rawDelta) > 0.0001) {
    beyondNoiseBand = true;
  }
  return { before: b, after: a, delta, deltaPct, beyondNoiseBand };
}

function diffHotspotLists(beforeList, afterList, field, maxCount = 8) {
  const bMap = new Map();
  const aMap = new Map();
  for (const item of beforeList || []) {
    if (!item || !item.name) continue;
    const prev = bMap.get(item.name) || 0;
    bMap.set(item.name, Math.max(prev, Number(item[field]) || 0));
  }
  for (const item of afterList || []) {
    if (!item || !item.name) continue;
    const prev = aMap.get(item.name) || 0;
    aMap.set(item.name, Math.max(prev, Number(item[field]) || 0));
  }
  const names = new Set([...bMap.keys(), ...aMap.keys()]);
  const rows = [];
  for (const name of names) {
    const b = Number((bMap.get(name) || 0).toFixed(3));
    const a = Number((aMap.get(name) || 0).toFixed(3));
    const delta = Number((a - b).toFixed(3));
    rows.push({ name, before: b, after: a, delta });
  }
  rows.sort((x, y) => Math.abs(y.delta) - Math.abs(x.delta) || Math.max(y.before, y.after) - Math.max(x.before, x.after));
  return rows.slice(0, maxCount);
}

function buildComparabilityWarnings(bMeta = {}, aMeta = {}) {
  const warnings = [];
  const checkStr = (field, label) => {
    const bv = String(bMeta[field] || "");
    const av = String(aMeta[field] || "");
    if (bv && av && bv !== av) {
      warnings.push(`${label} differs (${bv} vs ${av}).`);
    }
  };
  const checkBool = (field, label) => {
    const bv = Boolean(bMeta[field]);
    const av = Boolean(aMeta[field]);
    if (bv !== av) {
      warnings.push(`${label} differs (${bv} vs ${av}); timings may not be directly comparable.`);
    }
  };

  checkStr("unityVersion", "unityVersion");
  checkStr("renderPipeline", "renderPipeline");
  checkStr("captureMode", "captureMode");
  checkStr("activeScenePath", "activeScenePath");
  checkStr("graphicsDeviceType", "graphicsDeviceType");
  checkBool("isBatchMode", "isBatchMode");
  checkBool("deepProfileEnabled", "deepProfileEnabled");
  checkBool("luaHookEnabled", "luaHookEnabled");
  checkBool("sceneViewOpenDuringCapture", "sceneViewOpenDuringCapture");

  if (bMeta.deepProfileEnabled && aMeta.deepProfileEnabled) {
    warnings.push("Both snapshots used Deep Profile; absolute timings are inflated.");
  }
  if (bMeta.luaHookEnabled && aMeta.luaHookEnabled) {
    warnings.push("Both snapshots used Lua debug.sethook; Lua timings are inflated.");
  }

  const bf = Number(bMeta.sampledFrames) || 0;
  const af = Number(aMeta.sampledFrames) || 0;
  if (bf > 0 && af > 0 && (bf / af >= 2.0 || af / bf >= 2.0)) {
    warnings.push(`sampledFrames differs significantly (${bf} vs ${af}).`);
  }
  return warnings;
}

/**
 * Pure objective Before/After snapshot diff computed offline in Node (includes comparability warnings + scalar & hotspot diffs).
 */
export function diffSnapshotsLocal(projectPath, beforeId, afterId = "latest", noiseBandPct = 8.0) {
  const afterResolved = resolveSnapshotLocal(projectPath, afterId || "latest");
  if (!afterResolved) {
    throw new Error(`After snapshot not found: ${afterId || "latest"}`);
  }

  let beforeResolved = null;
  if (beforeId) {
    beforeResolved = resolveSnapshotLocal(projectPath, beforeId);
  } else {
    const files = listSnapshotFilesLocal(projectPath);
    const afterFull = path.resolve(afterResolved.filePath).toLowerCase();
    const afterSnapId = String((afterResolved.snapshot.meta && afterResolved.snapshot.meta.snapshotId) || "").toLowerCase();
    for (const filePath of files) {
      if (path.resolve(filePath).toLowerCase() === afterFull) continue;
      const snap = readJsonSafe(filePath);
      if (!snap) continue;
      const sid = String((snap.meta && snap.meta.snapshotId) || "").toLowerCase();
      if (afterSnapId && sid === afterSnapId) continue;
      beforeResolved = { snapshot: snap, filePath };
      break;
    }
  }

  if (!beforeResolved) {
    throw new Error("Before snapshot not found. Provide --before <snapshotId> or capture at least two snapshots.");
  }

  const bSnap = beforeResolved.snapshot;
  const aSnap = afterResolved.snapshot;
  const bRt = bSnap.runtime || {};
  const aRt = aSnap.runtime || {};
  const noise = Math.max(0, Math.min(50, Number(noiseBandPct) || 8.0));
  const tightNoise = Math.min(noise, 5.0);

  const comparabilityWarnings = buildComparabilityWarnings(bSnap.meta, aSnap.meta);
  const playerLoopMedianMs = computeMetricDelta(bRt.playerLoopMedianMs, aRt.playerLoopMedianMs, noise);
  const playerLoopP95Ms = computeMetricDelta(bRt.playerLoopP95Ms, aRt.playerLoopP95Ms, noise);
  const gcAllocAvgKB = computeMetricDelta(bRt.gcAllocAvgKB, aRt.gcAllocAvgKB, noise);
  const batchesAvg = computeMetricDelta(bRt.batchesAvg, aRt.batchesAvg, tightNoise);
  const drawCallsAvg = computeMetricDelta(bRt.drawCallsAvg, aRt.drawCallsAvg, tightNoise);
  const textureMemoryMB = computeMetricDelta(bRt.textureMemoryMB, aRt.textureMemoryMB, tightNoise);
  const totalUsedMemoryMB = computeMetricDelta(bRt.totalUsedMemoryMB, aRt.totalUsedMemoryMB, noise);
  const luaBridgeAvgMs = computeMetricDelta(bRt.luaBridgeAvgMs, aRt.luaBridgeAvgMs, noise);
  const luaMemoryAvgKB = computeMetricDelta(bRt.luaMemoryAvgKB, aRt.luaMemoryAvgKB, tightNoise);

  const bFindings = bSnap.assetFindings || [];
  const aFindings = aSnap.assetFindings || [];

  const parts = [];
  const fmt = (label, m, unit) => {
    if (m.before !== null && m.after !== null) {
      const pct = m.deltaPct !== null ? ` (${m.deltaPct > 0 ? "+" : ""}${m.deltaPct.toFixed(1)}%)` : "";
      parts.push(`${label}: ${m.before.toFixed(2)}${unit} -> ${m.after.toFixed(2)}${unit}${pct}`);
    }
  };
  fmt("PlayerLoopMedianMs", playerLoopMedianMs, "ms");
  fmt("GcAllocAvgKB", gcAllocAvgKB, "KB");
  fmt("BatchesAvg", batchesAvg, "");
  fmt("TextureMemoryMB", textureMemoryMB, "MB");
  if (comparabilityWarnings.length > 0) {
    parts.push(`[COMPARABILITY WARNING: ${comparabilityWarnings.length} capture condition mismatch(es)]`);
  }

  return {
    beforeSnapshotId: (bSnap.meta && bSnap.meta.snapshotId) || path.basename(beforeResolved.filePath, ".json"),
    afterSnapshotId: (aSnap.meta && aSnap.meta.snapshotId) || path.basename(afterResolved.filePath, ".json"),
    noiseBandPct: noise,
    comparabilityWarnings,
    playerLoopMedianMs,
    playerLoopP95Ms,
    gcAllocAvgKB,
    batchesAvg,
    drawCallsAvg,
    textureMemoryMB,
    totalUsedMemoryMB,
    luaBridgeAvgMs,
    luaMemoryAvgKB,
    redundantRaycastsBefore: (bSnap.uiSummary && bSnap.uiSummary.totalRedundantRaycastTargets) || 0,
    redundantRaycastsAfter: (aSnap.uiSummary && aSnap.uiSummary.totalRedundantRaycastTargets) || 0,
    assetFindingsBefore: bFindings.length,
    assetFindingsAfter: aFindings.length,
    nonStaticCandidatesBefore: (bSnap.renderBatching && bSnap.renderBatching.nonStaticCandidateCount) || 0,
    nonStaticCandidatesAfter: (aSnap.renderBatching && aSnap.renderBatching.nonStaticCandidateCount) || 0,
    instancingOpportunitiesBefore: (bSnap.renderBatching && Array.isArray(bSnap.renderBatching.instancingOpportunities) && bSnap.renderBatching.instancingOpportunities.length) || 0,
    instancingOpportunitiesAfter: (aSnap.renderBatching && Array.isArray(aSnap.renderBatching.instancingOpportunities) && aSnap.renderBatching.instancingOpportunities.length) || 0,
    spikeCountBefore: Array.isArray(bSnap.spikeEvents) ? bSnap.spikeEvents.length : 0,
    spikeCountAfter: Array.isArray(aSnap.spikeEvents) ? aSnap.spikeEvents.length : 0,
    runtimeErrorCountBefore: Array.isArray(bSnap.runtimeErrors) ? bSnap.runtimeErrors.length : 0,
    runtimeErrorCountAfter: Array.isArray(aSnap.runtimeErrors) ? aSnap.runtimeErrors.length : 0,
    topCpuHotspotDiff: diffHotspotLists(bSnap.topCpuHotspots, aSnap.topCpuHotspots, "selfMs", 8),
    topGcHotspotDiff: diffHotspotLists(bSnap.topGcHotspots, aSnap.topGcHotspots, "gcKB", 8),
    summary: parts.length > 0 ? parts.join("; ") : "No measurable runtime metric delta.",
  };
}

function detectJsonIndent(rawText) {
  const m = rawText.match(/\r?\n([ \t]+)"/);
  return m ? m[1] : 2;
}

/**
 * Atomically and idempotently add com.younshin.unity-profiler-cli to <project>/Packages/manifest.json,
 * preserving the original indentation style and line ending.
 */
export function ensureUpmPackageInManifest(projectPath, packageUrl = DEFAULT_UPM_PACKAGE_URL) {
  const manifestPath = path.join(projectPath, "Packages", "manifest.json");
  if (!fs.existsSync(manifestPath)) {
    throw new Error(`Unity manifest.json not found at ${manifestPath}`);
  }
  const raw = fs.readFileSync(manifestPath, "utf8");
  const parsed = JSON.parse(raw);
  if (!parsed || typeof parsed !== "object") {
    throw new Error(`Invalid manifest.json at ${manifestPath}`);
  }
  if (!parsed.dependencies || typeof parsed.dependencies !== "object") {
    parsed.dependencies = {};
  }
  const existing = parsed.dependencies[UPM_PACKAGE_NAME];
  const alreadyInstalled = typeof existing === "string" && existing.length > 0;
  let updated = false;
  if (!alreadyInstalled || (packageUrl && existing !== packageUrl)) {
    parsed.dependencies[UPM_PACKAGE_NAME] = packageUrl || DEFAULT_UPM_PACKAGE_URL;
    const indent = detectJsonIndent(raw);
    const eol = raw.includes("\r\n") ? "\r\n" : "\n";
    const serialized = JSON.stringify(parsed, null, indent).replace(/\n/g, eol) + eol;
    const tmpPath = `${manifestPath}.${crypto.randomBytes(4).toString("hex")}.tmp`;
    fs.writeFileSync(tmpPath, serialized, "utf8");
    try {
      fs.renameSync(tmpPath, manifestPath);
    } catch (err) {
      try {
        fs.copyFileSync(tmpPath, manifestPath);
      } finally {
        try { fs.unlinkSync(tmpPath); } catch {}
      }
    }
    updated = true;
  }
  return {
    manifestPath,
    packageName: UPM_PACKAGE_NAME,
    packageUrl: parsed.dependencies[UPM_PACKAGE_NAME],
    alreadyInstalled,
    updated,
  };
}
