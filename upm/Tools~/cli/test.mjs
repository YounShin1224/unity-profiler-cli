import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import os from "node:os";
import http from "node:http";
import { spawn } from "node:child_process";
import { fileURLToPath } from "node:url";
import {
  invokeCommand,
  waitForCaptureJob,
  refreshAssetsAndWait,
  readProjectUnityVersion,
  parseBatchmodeFailure,
} from "./bridge-client.mjs";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const CLI_PATH = path.join(__dirname, "cli.mjs");

function createMockProject() {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "upc_cli_test_"));
  fs.mkdirSync(path.join(dir, "Library", "UnityProfilerCli", "AgentBridge", "Jobs"), { recursive: true });
  fs.mkdirSync(path.join(dir, "Library", "UnityProfilerCli", "Snapshots"), { recursive: true });
  fs.mkdirSync(path.join(dir, "Assets", "Scenes"), { recursive: true });
  fs.mkdirSync(path.join(dir, "Packages"), { recursive: true });
  fs.mkdirSync(path.join(dir, "ProjectSettings"), { recursive: true });
  fs.writeFileSync(path.join(dir, "Packages", "manifest.json"), JSON.stringify({ dependencies: {} }, null, 2), "utf8");
  fs.writeFileSync(path.join(dir, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.0.50f1\n", "utf8");
  fs.writeFileSync(path.join(dir, "Assets", "Scenes", "Boot.unity"), "", "utf8");
  fs.writeFileSync(path.join(dir, "Assets", "Scenes", "Battle.unity"), "", "utf8");
  fs.writeFileSync(
    path.join(dir, "ProjectSettings", "EditorBuildSettings.asset"),
    `%YAML 1.1\nEditorBuildSettings:\n  m_Scenes:\n  - enabled: 1\n    path: Assets/Scenes/Boot.unity\n  - enabled: 0\n    path: Assets/Scenes/Battle.unity\n`,
    "utf8"
  );
  return dir;
}

function writeSnapshot(projectDir, filename, payload) {
  const full = path.join(projectDir, "Library", "UnityProfilerCli", "Snapshots", filename);
  fs.writeFileSync(full, JSON.stringify(payload, null, 2), "utf8");
  return full;
}

function writeBridgeManifest(projectDir, port, token, pid = process.pid) {
  const manifestPath = path.join(projectDir, "Library", "UnityProfilerCli", "AgentBridge", "bridge.json");
  fs.writeFileSync(
    manifestPath,
    JSON.stringify({
      protocolVersion: "2.0",
      projectRoot: projectDir,
      unityVersion: "6000.0.50f1",
      pid,
      host: "127.0.0.1",
      port,
      url: `http://127.0.0.1:${port}/`,
      token,
    }),
    "utf8"
  );
}

function startMockBridge(projectDir, token, handler) {
  return new Promise((resolve) => {
    const server = http.createServer((req, res) => {
      if (req.method === "GET" && req.url === "/health") {
        res.writeHead(200, { "Content-Type": "application/json" });
        res.end(JSON.stringify({ ok: true, status: "ready" }));
        return;
      }
      if (req.method === "POST" && req.url === "/rpc") {
        if (req.headers["x-upc-token"] !== token) {
          res.writeHead(401, { "Content-Type": "application/json" });
          res.end(JSON.stringify({ ok: false, error: "Unauthorized" }));
          return;
        }
        const chunks = [];
        req.on("data", (c) => chunks.push(c));
        req.on("end", () => {
          const payload = JSON.parse(Buffer.concat(chunks).toString("utf8"));
          const out = handler(payload);
          const status = out._httpStatus || 200;
          delete out._httpStatus;
          res.writeHead(status, { "Content-Type": "application/json" });
          res.end(JSON.stringify(out));
        });
        return;
      }
      res.writeHead(404);
      res.end();
    });
    server.listen(0, "127.0.0.1", () => {
      const port = server.address().port;
      writeBridgeManifest(projectDir, port, token);
      resolve({ server, port });
    });
  });
}

function runCli(args, cliScript = CLI_PATH) {
  return new Promise((resolve) => {
    const child = spawn(process.execPath, [cliScript, ...args], {
      stdio: ["ignore", "pipe", "pipe"],
    });
    let stdout = "";
    let stderr = "";
    child.stdout.on("data", (d) => (stdout += d.toString("utf8")));
    child.stderr.on("data", (d) => (stderr += d.toString("utf8")));
    child.on("close", (code) => {
      let parsed = null;
      try {
        parsed = stdout.trim() ? JSON.parse(stdout) : null;
      } catch {
        parsed = null;
      }
      resolve({ code, stdout, stderr, json: parsed });
    });
  });
}

test("offline local commands: init, scenes, snapshots, slice (all domains), and diff (with comparability warnings & hotspot diff)", async () => {
  const proj = createMockProject();
  try {
    assert.equal(readProjectUnityVersion(proj), "6000.0.50f1");

    // init adds pinned package ref atomically and preserves 4-space indentation
    fs.writeFileSync(path.join(proj, "Packages", "manifest.json"), JSON.stringify({ dependencies: {} }, null, 4) + "\n", "utf8");
    const init1 = await runCli(["init", "--project", proj, "--ref", "v0.1.0", "--compact", "--verbose"]);
    assert.equal(init1.code, 0);
    assert.equal(init1.json.data.updated, true);
    assert.match(init1.json.data.packageUrl, /#v0\.1\.0$/);
    assert.equal(init1.json.data.projectUnityVersion, "6000.0.50f1");
    assert.match(init1.stderr, /\[unity-profiler-cli\]/);
    const manifestAfter = fs.readFileSync(path.join(proj, "Packages", "manifest.json"), "utf8");
    assert.match(manifestAfter, /\n    "dependencies":/);

    const init2 = await runCli(["init", "--project", proj, "--ref", "v0.1.0", "--compact"]);
    assert.equal(init2.code, 0);
    assert.equal(init2.json.data.alreadyInstalled, true);
    assert.equal(init2.json.data.updated, false);

    // scenes runs locally in 0ms
    const scenes = await runCli(["scenes", "--project", proj]);
    assert.equal(scenes.code, 0);
    assert.equal(scenes.json.data.length, 2);
    assert.equal(scenes.json.data[0].path, "Assets/Scenes/Boot.unity");
    assert.equal(scenes.json.data[0].buildEnabled, true);
    assert.equal(scenes.json.data[0].buildIndex, 0);

    // Write two persisted snapshots directly
    writeSnapshot(proj, "snap_before.json", {
      meta: { snapshotId: "snap_before", unityVersion: "6000.0.50f1", renderPipeline: "Built-in", captureMode: "AutoFixedWindow", activeScenePath: "Assets/Scenes/Boot.unity", deepProfileEnabled: false, sampledFrames: 120, luaFrameworkHint: "xLua", notes: [] },
      runtime: { hasRuntimeData: true, playerLoopMedianMs: 20, gcAllocAvgKB: 100, batchesAvg: 150, textureMemoryMB: 200, luaBridgeAvgMs: 4, luaMemoryAvgKB: 4096 },
      topCpuHotspots: [{ name: "Enemy.Update", selfMs: 8.5, totalMs: 10, gcKB: 32 }],
      topGcHotspots: [{ name: "Enemy.Update", selfMs: 8.5, totalMs: 10, gcKB: 32 }],
      runtimeErrors: [{ logType: "Exception", message: "NullReferenceException", count: 12 }],
      topRuntimeMemoryAssets: [{ name: "HugeTex", assetPath: "Assets/Huge.png", assetType: "Texture2D", detail: "4096x4096", memoryMB: 64 }],
      runtimeLuaHotspots: [{ fileOrModuleHint: "battle.lua", functionName: "tick", lineNumber: 42, detail: "3.2ms" }],
      uiSummary: { totalRedundantRaycastTargets: 20 },
      assetFindings: [{ kind: "TextureUncompressed", assetPath: "Assets/Huge.png", estimatedMemoryKB: 65536 }],
      sceneScriptPaths: ["Assets/Scripts/Enemy.cs"],
    });
    writeSnapshot(proj, "snap_after.json", {
      meta: { snapshotId: "snap_after", unityVersion: "6000.0.50f1", renderPipeline: "URP", captureMode: "AutoFixedWindow", activeScenePath: "Assets/Scenes/Boot.unity", deepProfileEnabled: true, sampledFrames: 45, luaFrameworkHint: "xLua", notes: [] },
      runtime: { hasRuntimeData: true, playerLoopMedianMs: 14, gcAllocAvgKB: 25, batchesAvg: 120, textureMemoryMB: 140 },
      topCpuHotspots: [{ name: "Enemy.Update", selfMs: 2.0, totalMs: 2.5, gcKB: 2 }],
      topGcHotspots: [{ name: "Enemy.Update", selfMs: 2.0, totalMs: 2.5, gcKB: 2 }],
      runtimeErrors: [],
      topRuntimeMemoryAssets: [],
      uiSummary: { totalRedundantRaycastTargets: 0 },
      assetFindings: [],
      sceneScriptPaths: ["Assets/Scripts/Enemy.cs"],
    });

    const snaps = await runCli(["snapshots", "--project", proj, "--limit", "5"]);
    assert.equal(snaps.code, 0);
    assert.equal(snaps.json.data.length, 2);

    const sliceCpu = await runCli(["slice", "CpuGc", "--project", proj, "--snapshot", "snap_before"]);
    assert.equal(sliceCpu.code, 0);
    assert.equal(sliceCpu.json.data.slice.runtimeErrors.length, 1);
    assert.equal(sliceCpu.json.data.slice.sceneScriptPaths[0], "Assets/Scripts/Enemy.cs");

    const sliceAsset = await runCli(["slice", "Asset", "--project", proj, "--snapshot", "snap_before"]);
    assert.equal(sliceAsset.code, 0);
    assert.equal(sliceAsset.json.data.slice.topRuntimeMemoryAssets[0].name, "HugeTex");

    const sliceLua = await runCli(["slice", "Lua", "--project", proj, "--snapshot", "snap_before"]);
    assert.equal(sliceLua.code, 0);
    assert.equal(sliceLua.json.data.slice.luaRuntime.frameworkHint, "xLua");
    assert.equal(sliceLua.json.data.slice.runtimeLuaHotspots.length, 1);

    const diff = await runCli(["diff", "--project", proj, "--before", "snap_before", "--after", "snap_after", "--noise-band", "8"]);
    assert.equal(diff.code, 0);
    assert.equal(diff.json.data.playerLoopMedianMs.delta, -6);
    assert.equal(diff.json.data.playerLoopMedianMs.deltaPct, -30);
    assert.equal(diff.json.data.playerLoopMedianMs.beyondNoiseBand, true);
    assert.equal(diff.json.data.runtimeErrorCountBefore, 1);
    assert.equal(diff.json.data.runtimeErrorCountAfter, 0);
    assert.equal(diff.json.data.topCpuHotspotDiff[0].name, "Enemy.Update");
    assert.equal(diff.json.data.topCpuHotspotDiff[0].delta, -6.5);
    assert.ok(diff.json.data.comparabilityWarnings.length >= 3);
    assert.match(diff.json.data.summary, /COMPARABILITY WARNING/i);
  } finally {
    fs.rmSync(proj, { recursive: true, force: true });
  }
});

test("capture static/runtime/interactive forwards scenePath, --deep-profile, --invoke, Lua probe flags, default wait & --no-wait", async () => {
  const proj = createMockProject();
  const captured = {};

  const { server } = await startMockBridge(proj, "tok_capture_1", (req) => {
    captured[req.command] = req.params;
    if (req.command === "status") {
      return { ok: true, apiVersion: "2.0", command: "status", status: "completed", data: { unityVersion: "6000.0.50f1" } };
    }
    if (req.command === "capture_static") {
      return { ok: true, apiVersion: "2.0", command: "capture_static", status: "completed", data: { snapshotId: "snap_static" } };
    }
    if (req.command === "capture_runtime") {
      return { ok: true, apiVersion: "2.0", command: "capture_runtime", status: "running", jobId: "job_rt_1", data: { jobId: "job_rt_1", status: "running" } };
    }
    if (req.command === "job_status") {
      return { ok: true, apiVersion: "2.0", command: "job_status", status: "completed", jobId: "job_rt_1", data: { jobId: "job_rt_1", status: "completed", snapshotId: "snap_rt_done" } };
    }
    if (req.command.startsWith("capture_interactive_") || req.command === "capture_cancel") {
      return { ok: true, apiVersion: "2.0", command: req.command, status: "completed", data: { ok: true } };
    }
    return { ok: false, command: req.command, error: "unexpected" };
  });

  try {
    const status = await runCli(["status", "--project", proj, "--compact"]);
    assert.equal(status.code, 0);
    assert.equal(status.stdout.trim().includes("\n"), false);

    const stat = await runCli(["capture", "static", "--project", proj, "--scene", "Assets/Scenes/Battle.unity"]);
    assert.equal(stat.code, 0);
    assert.equal(captured.capture_static.scenePath, "Assets/Scenes/Battle.unity");

    // --invoke without --allow-invoke must fail closed
    const blockedInvoke = await runCli([
      "capture", "runtime", "--project", proj, "--invoke", "Game.PerfScenario.SpawnWave", "--compact",
    ]);
    assert.equal(blockedInvoke.code, 1);
    assert.match(blockedInvoke.json.error, /--allow-invoke/i);

    const rtWait = await runCli([
      "capture", "runtime", "--project", proj, "--frames", "90",
      "--scene", "Assets/Scenes/Battle.unity", "--deep-profile",
      "--invoke", "Game.PerfScenario.SpawnWave", "--allow-invoke", "--lua-deep-hook",
    ]);
    assert.equal(rtWait.code, 0);
    assert.equal(rtWait.json.data.snapshotId, "snap_rt_done");
    assert.equal(captured.capture_runtime.frames, 90);
    assert.equal(captured.capture_runtime.enableDeepProfile, true);
    assert.equal(captured.capture_runtime.invokeMethod, "Game.PerfScenario.SpawnWave");
    assert.equal(captured.capture_runtime.enableLuaDeepHook, true);

    const rtNoWait = await runCli(["capture", "runtime", "--project", proj, "--no-lua-probe", "--no-wait"]);
    assert.equal(rtNoWait.code, 0);
    assert.equal(rtNoWait.json.status, "running");
    assert.equal(captured.capture_runtime.enableLuaProbe, false);

    const iStart = await runCli(["capture", "interactive", "--action", "start", "--project", proj, "--spike-ms", "25", "--deep-profile"]);
    assert.equal(iStart.code, 0);
    assert.equal(captured.capture_interactive_start.spikeMsThreshold, 25);
    assert.equal(captured.capture_interactive_start.enableDeepProfile, true);

    const iMark = await runCli(["capture", "interactive", "--action", "mark", "--label", "OpenBag", "--project", proj]);
    assert.equal(iMark.code, 0);
    assert.equal(captured.capture_interactive_mark.label, "OpenBag");

    const iStop = await runCli(["capture", "interactive", "--action", "stop", "--project", proj]);
    assert.equal(iStop.code, 0);

    const iCancel = await runCli(["capture", "interactive", "--action", "cancel", "--project", proj]);
    assert.equal(iCancel.code, 0);

    const badNum = await runCli(["capture", "runtime", "--project", proj, "--frames", "abc", "--compact"]);
    assert.equal(badNum.code, 1);
    assert.equal(badNum.stdout.trim().includes("\n"), false);
    assert.match(badNum.json.error, /Invalid numeric value/i);
  } finally {
    server.close();
    fs.rmSync(proj, { recursive: true, force: true });
  }
});

test("bridge-client survives Domain Reload (503 -> new port & rotated token) and fails fast on stale dead PID", async () => {
  const proj = createMockProject();
  // Use fake version so auto-discovery does not fall back to local Unity.exe during stale-PID unit test
  fs.writeFileSync(path.join(proj, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 9999.9.9f9\n", "utf8");
  let callsOnFirst = 0;

  const second = await startMockBridge(proj, "tok_after_reload", (req) => {
    if (req.command === "job_status") {
      return {
        ok: true,
        apiVersion: "2.0",
        command: "job_status",
        status: "completed",
        jobId: req.params.jobId,
        data: { jobId: req.params.jobId, status: "completed", snapshotId: "202612280200" },
      };
    }
    return { ok: true, command: req.command, status: "completed", data: {} };
  });

  const first = await startMockBridge(proj, "tok_before_reload", (req) => {
    callsOnFirst++;
    if (callsOnFirst === 1) {
      setTimeout(() => writeBridgeManifest(proj, second.port, "tok_after_reload"), 200);
      return {
        _httpStatus: 503,
        ok: false,
        command: req.command,
        status: "failed",
        error: "Unity AgentBridge is restarting (Domain Reload or shutdown).",
      };
    }
    return { ok: false, error: "should not reach first bridge twice" };
  });

  try {
    const finalJob = await waitForCaptureJob(proj, "job_reload_test", { timeoutMs: 8000, pollIntervalMs: 250 });
    assert.equal(finalJob.ok, true);
    assert.equal(finalJob.data.snapshotId, "202612280200");
  } finally {
    first.server.close();
    second.server.close();
  }

  writeBridgeManifest(proj, 1, "stale_token", 99999999);
  const startedAt = Date.now();
  try {
    await assert.rejects(
      () => invokeCommand({ projectPath: proj, command: "status", mode: "auto" }),
      /Stale Unity Profiler CLI bridge manifest/i
    );
    assert.ok(Date.now() - startedAt < 4000);
  } finally {
    fs.rmSync(proj, { recursive: true, force: true });
  }
});

test("refresh waits across compilation by default and surfaces compileErrors", async () => {
  const proj = createMockProject();
  let statusPolls = 0;

  const { server } = await startMockBridge(proj, "tok_refresh_1", (req) => {
    if (req.command === "refresh_assets") {
      return { ok: true, apiVersion: "2.0", command: "refresh_assets", status: "completed", data: { refreshed: true, isCompiling: true, compileErrors: [] } };
    }
    if (req.command === "status") {
      statusPolls++;
      if (statusPolls === 1) {
        return { ok: true, apiVersion: "2.0", command: "status", status: "completed", data: { isCompiling: true, scriptCompilationFailed: false, compileErrors: [] } };
      }
      return {
        ok: true,
        apiVersion: "2.0",
        command: "status",
        status: "completed",
        data: {
          isCompiling: false,
          scriptCompilationFailed: true,
          compileErrors: ["Assets/Scripts/Bad.cs(12,5): error CS1002: ; expected"],
        },
      };
    }
    return { ok: true, command: req.command, status: "completed", data: {} };
  });

  try {
    const refreshed = await refreshAssetsAndWait({
      projectPath: proj,
      wait: true,
      settleMs: 30,
      pollIntervalMs: 40,
      timeoutMs: 5000,
    });
    assert.equal(refreshed.ok, true);
    assert.equal(refreshed.data.isCompiling, false);
    assert.equal(refreshed.data.scriptCompilationFailed, true);
    assert.equal(refreshed.data.compileErrors.length, 1);

    const noWait = await runCli(["refresh", "--no-wait", "--project", proj]);
    assert.equal(noWait.code, 0);
    assert.equal(noWait.json.data.isCompiling, true);
  } finally {
    server.close();
    fs.rmSync(proj, { recursive: true, force: true });
  }
});

test("Temp/UnityLockfile fast-fails before batchmode collision & parseBatchmodeFailure extracts structured errors", async () => {
  const proj = createMockProject();
  try {
    fs.mkdirSync(path.join(proj, "Temp"), { recursive: true });
    fs.writeFileSync(path.join(proj, "Temp", "UnityLockfile"), "", "utf8");

    await assert.rejects(
      () => invokeCommand({ projectPath: proj, command: "status", mode: "auto", unityExe: process.execPath }),
      /project_locked/i
    );

    const compileDiag = parseBatchmodeFailure(
      "Assets/Foo.cs(10,5): error CS1002: ; expected\nScripts have compiler errors.",
      1
    );
    assert.equal(compileDiag.category, "compile_error");
    assert.equal(compileDiag.compileErrors.length, 1);

    const lockDiag = parseBatchmodeFailure("Another Unity instance is running with this project open.", 1);
    assert.equal(lockDiag.category, "project_locked");
  } finally {
    fs.rmSync(proj, { recursive: true, force: true });
  }
});
