import fs from "node:fs";
import path from "node:path";
import http from "node:http";
import os from "node:os";
import crypto from "node:crypto";
import { spawn } from "node:child_process";

const BRIDGE_REL_DIR = path.join("Library", "UnityProfilerCli", "AgentBridge");
const DISCOVERY_REL_PATH = path.join(BRIDGE_REL_DIR, "bridge.json");
const JOBS_REL_DIR = path.join(BRIDGE_REL_DIR, "Jobs");

/**
 * Resolve the Unity project root from explicit argument, env var, or current working directory.
 */
export function resolveProjectPath(explicitPath) {
  const candidate = explicitPath || process.env.UPC_PROJECT_PATH || process.cwd();
  const full = path.resolve(candidate);
  if (!fs.existsSync(full)) {
    throw new Error(`Unity project directory does not exist: ${full}`);
  }
  return full;
}

/**
 * Read exact Unity Editor version from ProjectSettings/ProjectVersion.txt (e.g. "6000.0.50f1").
 */
export function readProjectUnityVersion(projectPath) {
  const verFile = path.join(projectPath, "ProjectSettings", "ProjectVersion.txt");
  if (!fs.existsSync(verFile)) return "";
  try {
    const raw = fs.readFileSync(verFile, "utf8");
    const m = raw.match(/m_EditorVersion:\s*([^\s\r\n]+)/);
    return m ? m[1].trim() : "";
  } catch {
    return "";
  }
}

function getUnityBinarySubpath() {
  if (process.platform === "win32") return path.join("Editor", "Unity.exe");
  if (process.platform === "darwin") return path.join("Unity.app", "Contents", "MacOS", "Unity");
  return path.join("Editor", "Unity");
}

function collectUnityInstallRoots() {
  const roots = new Set();
  const home = os.homedir();

  const tryReadSecondaryHubPath = (configPath) => {
    if (!fs.existsSync(configPath)) return;
    try {
      const raw = fs.readFileSync(configPath, "utf8").trim();
      if (!raw) return;
      let val = raw;
      try {
        const parsed = JSON.parse(raw);
        if (typeof parsed === "string") val = parsed;
      } catch {}
      if (val && fs.existsSync(val)) roots.add(path.resolve(val));
    } catch {}
  };

  if (process.platform === "win32") {
    const appData = process.env.APPDATA || path.join(home, "AppData", "Roaming");
    tryReadSecondaryHubPath(path.join(appData, "UnityHub", "secondaryInstallPath.json"));
    const candidates = [
      path.join(process.env.ProgramFiles || "C:\\Program Files", "Unity", "Hub", "Editor"),
      "C:\\Unity\\Hub\\Editor",
      "D:\\Unity\\Hub\\Editor",
      "D:\\Unity",
      "C:\\Unity",
      "E:\\Unity",
    ];
    for (const c of candidates) {
      if (fs.existsSync(c)) roots.add(path.resolve(c));
    }
  } else if (process.platform === "darwin") {
    tryReadSecondaryHubPath(path.join(home, "Library", "Application Support", "UnityHub", "secondaryInstallPath.json"));
    const macDefault = "/Applications/Unity/Hub/Editor";
    if (fs.existsSync(macDefault)) roots.add(macDefault);
  } else {
    tryReadSecondaryHubPath(path.join(home, ".config", "UnityHub", "secondaryInstallPath.json"));
    for (const c of [path.join(home, "Unity", "Hub", "Editor"), "/opt/unity/Editor"]) {
      if (fs.existsSync(c)) roots.add(c);
    }
  }

  return Array.from(roots);
}

/**
 * Auto-discover matching Unity Editor executable for the target project:
 * 1) explicit --unity-exe
 * 2) UPC_UNITY_EXE / UNITY_EXE env vars
 * 3) Exact version match via ProjectSettings/ProjectVersion.txt across Unity Hub install roots
 */
export function discoverUnityExe(projectPath, explicitExe = "") {
  const direct = explicitExe || process.env.UPC_UNITY_EXE || process.env.UNITY_EXE || "";
  const projectVersion = projectPath ? readProjectUnityVersion(projectPath) : "";
  if (direct) {
    return {
      unityExe: direct,
      source: explicitExe ? "flag" : "env",
      projectVersion,
      installedVersions: [],
    };
  }

  const binSubpath = getUnityBinarySubpath();
  const roots = collectUnityInstallRoots();
  const installed = [];

  for (const root of roots) {
    if (projectVersion) {
      const exactCandidate = path.join(root, projectVersion, binSubpath);
      if (fs.existsSync(exactCandidate)) {
        return {
          unityExe: exactCandidate,
          source: "auto-exact",
          projectVersion,
          installedVersions: [{ version: projectVersion, unityExe: exactCandidate }],
        };
      }
    }

    try {
      for (const entry of fs.readdirSync(root, { withFileTypes: true })) {
        if (!entry.isDirectory()) continue;
        const candidate = path.join(root, entry.name, binSubpath);
        if (fs.existsSync(candidate)) {
          installed.push({ version: entry.name, unityExe: candidate });
        }
      }
    } catch {}
  }

  // If project has no ProjectVersion.txt (or brand new) and exactly 1 Unity version is installed, use it.
  if (!projectVersion && installed.length === 1) {
    return {
      unityExe: installed[0].unityExe,
      source: "auto-single",
      projectVersion,
      installedVersions: installed,
    };
  }

  return {
    unityExe: "",
    source: "not-found",
    projectVersion,
    installedVersions: installed,
  };
}

/**
 * Resolve the Unity Editor executable for headless -batchmode execution.
 */
export function resolveUnityExe(explicitExe, projectPath = "") {
  return discoverUnityExe(projectPath, explicitExe).unityExe;
}

/**
 * Detect whether a Unity Editor process currently holds the project lock (Temp/UnityLockfile).
 * Prevents blindly spawning -batchmode into a guaranteed lock collision when Unity GUI is open
 * but hasn't finished importing the UPM package / starting the loopback bridge yet.
 */
export function hasUnityLockfile(projectPath) {
  return fs.existsSync(path.join(projectPath, "Temp", "UnityLockfile"));
}

/**
 * Extract structured failure diagnostics from Unity batchmode logs when Unity exits before writing response JSON.
 */
export function parseBatchmodeFailure(logText, exitCode) {
  const text = String(logText || "");
  const compileErrors = [];
  const csRegex = /^[^\r\n]*error CS\d+:[^\r\n]*/gm;
  let m;
  while ((m = csRegex.exec(text)) !== null && compileErrors.length < 20) {
    const line = m[0].trim();
    if (!compileErrors.includes(line)) compileErrors.push(line);
  }

  let category = "batchmode_error";
  let hint = "";
  if (/Another Unity instance is running|Multiple Unity instances cannot open the same project/i.test(text)) {
    category = "project_locked";
    hint = "Another Unity Editor instance already holds this project lock. Focus the open Unity Editor window once so the loopback bridge activates.";
  } else if (compileErrors.length > 0 || /Scripts have compiler errors/i.test(text)) {
    category = "compile_error";
    hint = `Unity failed to compile project scripts (${compileErrors.length} error(s) extracted). Fix compiler errors before running batchmode capture.`;
  } else if (/An error occurred while resolving packages|UPM|Package Manager.*failed|Cannot perform upm operation/i.test(text)) {
    category = "upm_error";
    hint = "Unity Package Manager failed to resolve packages (check git connectivity and Packages/manifest.json).";
  } else if (/No valid Unity Editor license|LicensingClient|Activation failed/i.test(text)) {
    category = "license_error";
    hint = "Unity batchmode reported a licensing/activation error.";
  }

  return {
    category,
    exitCode,
    hint,
    compileErrors,
    logTail: text.slice(-1500),
  };
}

/**
 * Read Library/UnityProfilerCli/AgentBridge/bridge.json if present.
 */
export function readDiscoveryManifest(projectPath) {
  const discoveryPath = path.join(projectPath, DISCOVERY_REL_PATH);
  if (!fs.existsSync(discoveryPath)) {
    return null;
  }
  try {
    const raw = fs.readFileSync(discoveryPath, "utf8");
    const info = JSON.parse(raw);
    if (!info || !info.port || !info.token) {
      return null;
    }
    return info;
  } catch {
    return null;
  }
}

/**
 * Read persisted job JSON directly from Library/UnityProfilerCli/AgentBridge/Jobs/<jobId>.json.
 */
export function readPersistedJobFile(projectPath, jobId) {
  if (!jobId || !/^[A-Za-z0-9_.-]+$/.test(jobId) || jobId.includes("..")) {
    return null;
  }
  const jobPath = path.join(projectPath, JOBS_REL_DIR, `${jobId}.json`);
  if (!fs.existsSync(jobPath)) {
    return null;
  }
  try {
    return JSON.parse(fs.readFileSync(jobPath, "utf8"));
  } catch {
    return null;
  }
}

function loopbackRequest({ host = "127.0.0.1", port, method, reqPath, headers = {}, body = null, timeoutMs = 30000 }) {
  return new Promise((resolve, reject) => {
    const bodyBuf = body != null ? Buffer.from(body, "utf8") : null;
    const reqHeaders = { ...headers };
    if (bodyBuf != null) {
      reqHeaders["Content-Type"] = "application/json; charset=utf-8";
      reqHeaders["Content-Length"] = String(bodyBuf.length);
    }

    const req = http.request(
      {
        host,
        port,
        method,
        path: reqPath,
        headers: reqHeaders,
        timeout: timeoutMs,
      },
      (res) => {
        const chunks = [];
        res.on("data", (c) => chunks.push(c));
        res.on("end", () => {
          const text = Buffer.concat(chunks).toString("utf8");
          let json = null;
          try {
            json = text ? JSON.parse(text) : null;
          } catch {
            json = null;
          }
          resolve({ statusCode: res.statusCode || 0, text, json });
        });
      }
    );

    req.on("timeout", () => {
      req.destroy(new Error(`Loopback HTTP timeout after ${timeoutMs}ms`));
    });
    req.on("error", (err) => reject(err));

    if (bodyBuf != null) {
      req.write(bodyBuf);
    }
    req.end();
  });
}

function sleep(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

export function isProcessAlive(pid) {
  if (!Number.isInteger(pid) || pid <= 0) {
    return false;
  }
  try {
    process.kill(pid, 0);
    return true;
  } catch (err) {
    return Boolean(err && err.code === "EPERM");
  }
}

function isRetriableError(err) {
  if (!err) return false;
  const code = err.code || "";
  if (code === "ECONNREFUSED" || code === "ECONNRESET" || code === "EPIPE" || code === "ETIMEDOUT") {
    return true;
  }
  const msg = String(err.message || "");
  return msg.includes("restarting") || msg.includes("Domain Reload") || msg.includes("timeout");
}

export async function probeBridge(projectPath, timeoutMs = 2000) {
  const manifest = readDiscoveryManifest(projectPath);
  if (!manifest) {
    return { reachable: false, manifest: null, health: null };
  }
  try {
    const res = await loopbackRequest({
      host: manifest.host || "127.0.0.1",
      port: manifest.port,
      method: "GET",
      reqPath: "/health",
      timeoutMs,
    });
    if (res.statusCode === 200 && res.json && res.json.ok) {
      return { reachable: true, manifest, health: res.json };
    }
    return { reachable: false, manifest, health: res.json };
  } catch {
    return { reachable: false, manifest, health: null };
  }
}

export async function callLiveBridge(projectPath, command, params = {}, options = {}) {
  const reloadWaitMs = options.reloadWaitMs ?? 20000;
  const requestTimeoutMs = options.requestTimeoutMs ?? 35000;
  const deadline = Date.now() + Math.max(0, reloadWaitMs);
  let lastError = null;

  while (true) {
    const manifest = readDiscoveryManifest(projectPath);
    if (manifest) {
      try {
        const res = await loopbackRequest({
          host: manifest.host || "127.0.0.1",
          port: manifest.port,
          method: "POST",
          reqPath: "/rpc",
          headers: { "X-UPC-Token": manifest.token },
          body: JSON.stringify({ command, params: params || {} }),
          timeoutMs: requestTimeoutMs,
        });

        if (res.statusCode === 200 && res.json) {
          const isReloadMsg =
            !res.json.ok &&
            typeof res.json.error === "string" &&
            (res.json.error.includes("Domain Reload") || res.json.error.includes("restarting"));
          if (!isReloadMsg) {
            return res.json;
          }
          lastError = new Error(res.json.error);
        } else if (res.statusCode === 503 || res.statusCode === 401) {
          lastError = new Error(
            (res.json && res.json.error) || `Bridge returned HTTP ${res.statusCode}`
          );
        } else {
          return (
            res.json || {
              ok: false,
              apiVersion: "2.0",
              command,
              status: "failed",
              error: `Bridge returned HTTP ${res.statusCode}: ${res.text}`,
            }
          );
        }
      } catch (err) {
        lastError = err;
        if (!isRetriableError(err)) {
          throw err;
        }
      }
    } else {
      lastError = new Error(
        `No active Unity Profiler CLI bridge found at ${path.join(projectPath, DISCOVERY_REL_PATH)}`
      );
    }

    if (Date.now() >= deadline) {
      throw lastError || new Error("Unable to reach Unity Profiler CLI bridge.");
    }
    await sleep(450);
  }
}

function killProcessTree(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return Promise.resolve();
  if (process.platform === "win32") {
    return new Promise((resolve) => {
      const killer = spawn("taskkill", ["/pid", String(pid), "/T", "/F"], {
        stdio: "ignore",
        windowsHide: true,
      });
      killer.on("error", () => resolve());
      killer.on("exit", () => resolve());
    });
  }
  try {
    process.kill(pid, "SIGKILL");
  } catch {}
  return Promise.resolve();
}

export function callBatchmodeCli(projectPath, command, params = {}, options = {}) {
  const discovered = discoverUnityExe(projectPath, options.unityExe);
  const unityExe = discovered.unityExe;
  if (!unityExe) {
    const installedHint =
      discovered.installedVersions.length > 0
        ? ` Installed versions detected: ${discovered.installedVersions.map((v) => `${v.version} (${v.unityExe})`).join(", ")}.`
        : "";
    throw new Error(
      `Could not auto-discover Unity executable for project version '${discovered.projectVersion || "unknown"}'.${installedHint} ` +
        `Pass --unity-exe or set UPC_UNITY_EXE (or UNITY_EXE).`
    );
  }
  if (!fs.existsSync(unityExe)) {
    throw new Error(`Unity executable not found: ${unityExe}`);
  }

  if (options.verbose) {
    process.stderr.write(`[unity-profiler-cli] batchmode spawn: ${unityExe} (source=${discovered.source}, command=${command})\n`);
  }

  const runId = crypto.randomBytes(6).toString("hex");
  const tmpDir = path.join(os.tmpdir(), `upc_agent_${runId}`);
  fs.mkdirSync(tmpDir, { recursive: true });
  const reqFile = path.join(tmpDir, "request.json");
  const respFile = path.join(tmpDir, "response.json");
  const logFile = path.join(tmpDir, "unity_batch.log");

  fs.writeFileSync(reqFile, JSON.stringify({ command, params: params || {} }, null, 2), "utf8");

  const args = ["-batchmode", "-projectPath", projectPath];
  if (command !== "capture_runtime") {
    args.push("-nographics");
  }
  args.push(
    "-executeMethod",
    "YounShin.UnityProfilerCli.Editor.AgentApi.AgentHeadlessCli.Execute",
    "-logFile",
    logFile
  );

  const env = {
    ...process.env,
    UPC_AGENT_REQUEST_FILE: reqFile,
    UPC_AGENT_RESPONSE_FILE: respFile,
  };
  if (options.scenePath) {
    env.UPC_AGENT_SCENE_PATH = options.scenePath;
  }
  if (options.allowInvoke) {
    env.UPC_ALLOW_INVOKE = "1";
  }

  const timeoutMs = options.timeoutMs ?? 240000;

  return new Promise((resolve, reject) => {
    const child = spawn(unityExe, args, { env, stdio: "ignore", windowsHide: true });
    let settled = false;

    const timer = setTimeout(async () => {
      if (!settled) {
        settled = true;
        await killProcessTree(child.pid);
        try {
          child.kill();
        } catch {}
        await sleep(300);
        cleanupDir(tmpDir);
        reject(new Error(`Unity batchmode timed out after ${timeoutMs}ms (command=${command}); terminated process tree.`));
      }
    }, timeoutMs);

    child.on("error", (err) => {
      if (!settled) {
        settled = true;
        clearTimeout(timer);
        cleanupDir(tmpDir);
        reject(err);
      }
    });

    child.on("exit", (code) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      try {
        if (fs.existsSync(respFile)) {
          const parsed = JSON.parse(fs.readFileSync(respFile, "utf8"));
          cleanupDir(tmpDir);
          resolve(parsed);
          return;
        }
        const logText = fs.existsSync(logFile) ? fs.readFileSync(logFile, "utf8") : "";
        const diag = parseBatchmodeFailure(logText, code);
        cleanupDir(tmpDir);
        const err = new Error(
          diag.hint
            ? `[${diag.category}] ${diag.hint} (exit=${code})`
            : `Unity batchmode exited with code ${code} without writing response JSON.`
        );
        err.details = diag;
        reject(err);
      } catch (err) {
        cleanupDir(tmpDir);
        reject(err);
      }
    });
  });
}

function cleanupDir(dir) {
  try {
    fs.rmSync(dir, { recursive: true, force: true });
  } catch {}
}

export async function invokeCommand({
  projectPath,
  command,
  params = {},
  mode = "auto",
  unityExe = "",
  scenePath = "",
  allowInvoke = false,
  verbose = false,
  reloadWaitMs = 6000,
  timeoutMs = 180000,
}) {
  const resolvedProject = resolveProjectPath(projectPath);
  const discovered = discoverUnityExe(resolvedProject, unityExe);
  const effectiveUnityExe = discovered.unityExe;

  if (verbose) {
    process.stderr.write(`[unity-profiler-cli] invokeCommand: command=${command} mode=${mode} project=${resolvedProject}\n`);
  }

  if (mode === "batchmode") {
    return callBatchmodeCli(resolvedProject, command, params, {
      unityExe: effectiveUnityExe,
      scenePath,
      allowInvoke,
      verbose,
      timeoutMs,
    });
  }

  if (mode === "live") {
    return callLiveBridge(resolvedProject, command, params, {
      reloadWaitMs,
      requestTimeoutMs: Math.min(timeoutMs, 60000),
    });
  }

  const probe = await probeBridge(resolvedProject, 1500);
  if (probe.reachable) {
    if (verbose) {
      process.stderr.write(`[unity-profiler-cli] using live bridge at ${probe.manifest.url}\n`);
    }
    return callLiveBridge(resolvedProject, command, params, {
      reloadWaitMs,
      requestTimeoutMs: Math.min(timeoutMs, 60000),
    });
  }

  if (probe.manifest) {
    if (isProcessAlive(probe.manifest.pid)) {
      try {
        return await callLiveBridge(resolvedProject, command, params, {
          reloadWaitMs: Math.max(reloadWaitMs, 12000),
          requestTimeoutMs: Math.min(timeoutMs, 60000),
        });
      } catch (liveErr) {
        if (!effectiveUnityExe) {
          throw liveErr;
        }
      }
    } else if (!effectiveUnityExe) {
      throw new Error(
        `Stale Unity Profiler CLI bridge manifest found at '${path.join(resolvedProject, DISCOVERY_REL_PATH)}' ` +
          `(PID ${probe.manifest.pid} is no longer running). Reopen the project in Unity Editor, ` +
          `or pass --unity-exe / set UPC_UNITY_EXE for headless -batchmode fallback.`
      );
    }
  }

  if (effectiveUnityExe) {
    if (hasUnityLockfile(resolvedProject)) {
      const err = new Error(
        `[project_locked] Unity Editor currently holds the project lock (Temp/UnityLockfile exists), ` +
          `but the loopback bridge is not reachable yet. Focus the open Unity Editor window once so UPM finishes importing and [InitializeOnLoad] starts the 127.0.0.1 bridge.`
      );
      err.details = { category: "project_locked", lockfilePresent: true };
      throw err;
    }
    return callBatchmodeCli(resolvedProject, command, params, {
      unityExe: effectiveUnityExe,
      scenePath,
      allowInvoke,
      verbose,
      timeoutMs,
    });
  }

  throw new Error(
    `Unity Profiler CLI bridge is not reachable for project '${resolvedProject}' and no matching Unity Editor was auto-discovered. ` +
      `Focus the open Unity Editor once after installing the UPM package, or pass --unity-exe / set UPC_UNITY_EXE.`
  );
}

export async function waitForCaptureJob(projectPath, jobId, options = {}) {
  const resolvedProject = resolveProjectPath(projectPath);
  const timeoutMs = options.timeoutMs ?? 180000;
  const pollIntervalMs = options.pollIntervalMs ?? 1000;
  const deadline = Date.now() + timeoutMs;

  while (Date.now() < deadline) {
    const diskJob = readPersistedJobFile(resolvedProject, jobId);
    if (diskJob && diskJob.status && diskJob.status !== "running" && diskJob.status !== "pending") {
      return {
        ok: diskJob.status === "completed",
        apiVersion: "2.0",
        command: "job_status",
        status: diskJob.status,
        jobId: diskJob.jobId || jobId,
        error: diskJob.error || "",
        data: diskJob,
      };
    }

    try {
      const resp = await callLiveBridge(
        resolvedProject,
        "job_status",
        { jobId },
        { reloadWaitMs: 3000, requestTimeoutMs: 10000 }
      );
      if (resp && resp.status && resp.status !== "running" && resp.status !== "pending") {
        return resp;
      }
    } catch {
      // Expected while Unity enters/exits PlayMode and reloads assemblies.
    }

    await sleep(pollIntervalMs);
  }

  throw new Error(`Timed out after ${timeoutMs}ms waiting for capture job '${jobId}'.`);
}

export async function waitForEditorReady(projectPath, options = {}) {
  const resolvedProject = resolveProjectPath(projectPath);
  const timeoutMs = options.timeoutMs ?? 120000;
  const pollIntervalMs = options.pollIntervalMs ?? 600;
  const deadline = Date.now() + timeoutMs;

  while (Date.now() < deadline) {
    try {
      const resp = await callLiveBridge(
        resolvedProject,
        "status",
        {},
        { reloadWaitMs: Math.min(4000, Math.max(500, deadline - Date.now())), requestTimeoutMs: 10000 }
      );
      if (resp && resp.ok && resp.data && !resp.data.isCompiling) {
        return resp;
      }
    } catch {
      // Expected briefly while Unity reloads assemblies.
    }
    await sleep(pollIntervalMs);
  }

  throw new Error(`Timed out after ${timeoutMs}ms waiting for Unity Editor to finish compiling.`);
}

export async function refreshAssetsAndWait({
  projectPath,
  mode = "auto",
  unityExe = "",
  scenePath = "",
  verbose = false,
  wait = true,
  settleMs = 350,
  timeoutMs = 120000,
  pollIntervalMs = 600,
}) {
  const resp = await invokeCommand({
    projectPath,
    command: "refresh_assets",
    params: {},
    mode,
    unityExe,
    scenePath,
    verbose,
    timeoutMs,
  });

  if (!wait || !resp || !resp.ok || mode === "batchmode") {
    return resp;
  }

  if (settleMs > 0) {
    await sleep(settleMs);
  }

  const ready = await waitForEditorReady(projectPath, { timeoutMs, pollIntervalMs });
  return {
    ...ready,
    command: "refresh_assets",
    data: {
      refreshed: true,
      ...(ready.data || {}),
    },
  };
}
