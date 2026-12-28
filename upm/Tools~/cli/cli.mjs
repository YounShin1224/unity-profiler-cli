#!/usr/bin/env node
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import {
  invokeCommand,
  waitForCaptureJob,
  refreshAssetsAndWait,
  resolveProjectPath,
  discoverUnityExe,
  probeBridge,
  hasUnityLockfile,
} from "./bridge-client.mjs";
import {
  listScenesLocal,
  listSnapshotsLocal,
  buildDomainSliceLocal,
  diffSnapshotsLocal,
  ensureUpmPackageInManifest,
  DEFAULT_UPM_PACKAGE_BASE_URL,
  DEFAULT_UPM_PACKAGE_URL,
} from "./local-store.mjs";

function printHelp() {
  const text = `unity-profiler-cli — Headless Unity Runtime Profiler CLI (0-dependency Node ESM)

Usage:
  node <path-to-cli.mjs> <command> [options]
  npx github:YounShin1224/unity-profiler-cli <command> [options]

Global Options:
  --project <path>                Unity project root (defaults to UPC_PROJECT_PATH or cwd)
  --mode <auto|live|batchmode>    Transport mode (default: auto; Unity.exe auto-discovered from ProjectVersion.txt)
  --unity-exe <path>              Explicit Unity.exe override (or UPC_UNITY_EXE / UNITY_EXE)
  --scene <path>                  Target scene path (Assets/...unity; switches active scene unless dirty)
  --timeout <sec>                 Overall timeout in seconds (default: 180)
  --compact                       Emit single-line JSON (applies to both success and error output)
  --verbose                       Emit diagnostic transport/timing trace to stderr (keeps stdout pure JSON)

Primary Commands:
  init                            [offline local] Add UPM package to Packages/manifest.json & check readiness
                                  [--ref <tag|branch>] [--package-url <url>]
  status                          Check Unity version, render pipeline, active scene, compileErrors, Lua probe & bridge
  refresh                         Call AssetDatabase.Refresh() and wait across Domain Reload for compileErrors [--no-wait]
  capture <static|runtime|interactive>
                                  Capture static introspection or PlayMode runtime telemetry (+ errors & top memory assets)
    static:                       [--no-save] [--scene <path>]
    runtime:                      [--frames 120] [--warmup 30] [--no-gc-callstacks] [--deep-profile]
                                  [--invoke <Namespace.Type.Method> --allow-invoke] [--no-lua-probe] [--lua-deep-hook]
                                  [--scene <path>] [--no-wait]
    interactive:                  --action <start|mark|stop|cancel> [--spike-ms 33.3] [--spike-gc 64]
                                  [--no-gc-callstacks] [--deep-profile] [--no-lua-probe] [--lua-deep-hook]
                                  [--scene <path>] [--label "Action"] [--no-exit] [--no-wait]
  slice <CpuGc|RenderUi|Asset|Spikes|Lua>
                                  [offline local] Fetch token-budgeted raw domain telemetry [--snapshot latest] [--token-budget 4000]
  diff                            [offline local] Objective Before/After scalar, hotspot diff & comparability warnings
                                  [--before <id>] [--after latest] [--noise-band 8]

Secondary Commands:
  scenes                          [offline local] List project scenes (EditorBuildSettings + Assets/*.unity)
  snapshots                       [offline local] List persisted snapshots [--limit 20]
  job                             Query async PlayMode capture job [--job-id <id>]
`;
  process.stdout.write(text);
}

function parseArgs(argv) {
  const positionals = [];
  const flags = {};
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    if (arg.startsWith("--")) {
      const eq = arg.indexOf("=");
      if (eq >= 0) {
        flags[arg.slice(2, eq)] = arg.slice(eq + 1);
      } else {
        const key = arg.slice(2);
        const next = argv[i + 1];
        if (next != null && !next.startsWith("--")) {
          flags[key] = next;
          i++;
        } else {
          flags[key] = true;
        }
      }
    } else if (arg === "-h") {
      flags.help = true;
    } else {
      positionals.push(arg);
    }
  }
  return { positionals, flags };
}

function parseFiniteNumber(raw, flagName) {
  const num = Number(raw);
  if (!Number.isFinite(num)) {
    throw new Error(`Invalid numeric value for --${flagName}: '${raw}'.`);
  }
  return num;
}

function formatJson(obj, compact) {
  return compact ? JSON.stringify(obj) : JSON.stringify(obj, null, 2);
}

function okLocal(command, data) {
  return {
    ok: true,
    apiVersion: "2.0",
    command,
    status: "completed",
    jobId: "",
    error: "",
    data,
  };
}

function resolveRealPathSafe(p) {
  try {
    return fs.realpathSync(p);
  } catch {
    return path.resolve(p);
  }
}

export async function runCli(argv = process.argv.slice(2)) {
  const { positionals, flags } = parseArgs(argv);
  const compact = Boolean(flags.compact);

  try {
    const command = (positionals[0] || "").trim().toLowerCase();
    const subcommand = (positionals[1] || "").trim();

    if (!command || command === "help" || flags.help) {
      printHelp();
      process.exit(0);
    }

    const projectPath = resolveProjectPath(typeof flags.project === "string" ? flags.project : "");
    const mode = typeof flags.mode === "string" ? flags.mode : "auto";
    const unityExe = typeof flags["unity-exe"] === "string" ? flags["unity-exe"] : "";
    const scenePath = typeof flags.scene === "string" ? flags.scene : "";
    const verbose = Boolean(flags.verbose);
    const allowInvoke = Boolean(flags["allow-invoke"]) ||
      String(process.env.UPC_ALLOW_INVOKE || "").toLowerCase() === "1" ||
      String(process.env.UPC_ALLOW_INVOKE || "").toLowerCase() === "true";
    const timeoutSec =
      flags.timeout != null && flags.timeout !== true
        ? parseFiniteNumber(flags.timeout, "timeout")
        : 180;
    if (timeoutSec <= 0) {
      throw new Error("--timeout must be greater than 0.");
    }
    const timeoutMs = timeoutSec * 1000;

    if (verbose) {
      process.stderr.write(`[unity-profiler-cli] command=${command} sub=${subcommand || "-"} project=${projectPath}\n`);
    }

    // Offline local commands (read directly from disk without cold-starting Unity)
    if (command === "init") {
      let pkgUrl = DEFAULT_UPM_PACKAGE_URL;
      if (typeof flags["package-url"] === "string" && flags["package-url"].trim()) {
        pkgUrl = flags["package-url"].trim();
      } else if (typeof flags.ref === "string" && flags.ref.trim()) {
        pkgUrl = `${DEFAULT_UPM_PACKAGE_BASE_URL}#${flags.ref.trim()}`;
      }
      const manifest = ensureUpmPackageInManifest(projectPath, pkgUrl);
      const discovered = discoverUnityExe(projectPath, unityExe);
      const bridge = await probeBridge(projectPath, 1000);
      const response = okLocal("init", {
        projectRoot: projectPath,
        ...manifest,
        projectUnityVersion: discovered.projectVersion,
        unityExe: discovered.unityExe,
        unityExeSource: discovered.source,
        unityLockfilePresent: hasUnityLockfile(projectPath),
        bridgeReachable: bridge.reachable,
        bridgeUrl: bridge.reachable && bridge.manifest ? bridge.manifest.url : "",
      });
      process.stdout.write(`${formatJson(response, compact)}\n`);
      process.exit(0);
    }

    if (command === "scenes") {
      const scenes = listScenesLocal(projectPath);
      process.stdout.write(`${formatJson(okLocal("scenes", scenes), compact)}\n`);
      process.exit(0);
    }

    if (command === "snapshots") {
      const limit = flags.limit != null && flags.limit !== true ? parseFiniteNumber(flags.limit, "limit") : 20;
      const snaps = listSnapshotsLocal(projectPath, limit);
      process.stdout.write(`${formatJson(okLocal("snapshots", snaps), compact)}\n`);
      process.exit(0);
    }

    if (command === "slice") {
      const domain = subcommand || (typeof flags.domain === "string" ? flags.domain : "");
      if (!domain) {
        throw new Error("slice requires a domain: CpuGc, RenderUi, Asset, Spikes, or Lua.");
      }
      const snapshotId = typeof flags.snapshot === "string" ? flags.snapshot : "latest";
      const tokenBudget =
        flags["token-budget"] != null && flags["token-budget"] !== true
          ? parseFiniteNumber(flags["token-budget"], "token-budget")
          : 4000;
      const data = buildDomainSliceLocal(projectPath, domain, snapshotId, tokenBudget);
      process.stdout.write(`${formatJson(okLocal("slice", data), compact)}\n`);
      process.exit(0);
    }

    if (command === "diff") {
      const beforeId = typeof flags.before === "string" ? flags.before : "";
      const afterId = typeof flags.after === "string" ? flags.after : "latest";
      const noiseBandPct =
        flags["noise-band"] != null && flags["noise-band"] !== true
          ? parseFiniteNumber(flags["noise-band"], "noise-band")
          : 8.0;
      const data = diffSnapshotsLocal(projectPath, beforeId, afterId, noiseBandPct);
      process.stdout.write(`${formatJson(okLocal("diff", data), compact)}\n`);
      process.exit(0);
    }

    if (command === "refresh") {
      const response = await refreshAssetsAndWait({
        projectPath,
        mode,
        unityExe,
        scenePath,
        verbose,
        wait: !flags["no-wait"],
        timeoutMs,
      });
      process.stdout.write(`${formatJson(response, compact)}\n`);
      process.exit(response && response.ok ? 0 : 1);
    }

    // Unity-backed commands
    let rpcCommand = "";
    let params = {};
    let shouldWaitForJob = false;

    switch (command) {
      case "status":
        rpcCommand = "status";
        break;

      case "capture": {
        const sub = subcommand.toLowerCase();
        if (sub === "static") {
          rpcCommand = "capture_static";
          params.save = !flags["no-save"];
          if (scenePath) params.scenePath = scenePath;
        } else if (sub === "runtime") {
          rpcCommand = "capture_runtime";
          if (flags.frames != null && flags.frames !== true) {
            params.frames = parseFiniteNumber(flags.frames, "frames");
          }
          if (flags.warmup != null && flags.warmup !== true) {
            params.warmup = parseFiniteNumber(flags.warmup, "warmup");
          }
          if (flags["no-gc-callstacks"]) params.enableGcCallstacks = false;
          if (flags["deep-profile"]) params.enableDeepProfile = true;
          if (typeof flags.invoke === "string" && flags.invoke.trim()) {
            if (!allowInvoke) {
              throw new Error(
                "Using '--invoke' executes arbitrary static C# code and is blocked by default. " +
                  "Pass '--allow-invoke' (for headless batchmode) or set UPC_ALLOW_INVOKE=1 in the Unity Editor environment."
              );
            }
            params.invokeMethod = flags.invoke.trim();
          }
          if (flags["no-lua-probe"]) params.enableLuaProbe = false;
          if (flags["lua-deep-hook"]) params.enableLuaDeepHook = true;
          if (scenePath) params.scenePath = scenePath;
          shouldWaitForJob = !flags["no-wait"];
        } else if (sub === "interactive") {
          const action = typeof flags.action === "string" ? flags.action.trim().toLowerCase() : "";
          if (action === "start") {
            rpcCommand = "capture_interactive_start";
            if (flags["spike-ms"] != null && flags["spike-ms"] !== true) {
              params.spikeMsThreshold = parseFiniteNumber(flags["spike-ms"], "spike-ms");
            }
            if (flags["spike-gc"] != null && flags["spike-gc"] !== true) {
              params.spikeGcThresholdKB = parseFiniteNumber(flags["spike-gc"], "spike-gc");
            }
            if (flags["no-gc-callstacks"]) params.enableGcCallstacks = false;
            if (flags["deep-profile"]) params.enableDeepProfile = true;
            if (flags["no-lua-probe"]) params.enableLuaProbe = false;
            if (flags["lua-deep-hook"]) params.enableLuaDeepHook = true;
            if (scenePath) params.scenePath = scenePath;
          } else if (action === "mark") {
            rpcCommand = "capture_interactive_mark";
            params.label = typeof flags.label === "string" ? flags.label : "AgentMark";
          } else if (action === "stop") {
            rpcCommand = "capture_interactive_stop";
            params.exitPlayMode = !flags["no-exit"];
            shouldWaitForJob = !flags["no-wait"];
          } else if (action === "cancel") {
            rpcCommand = "capture_cancel";
          } else {
            throw new Error("capture interactive requires --action <start|mark|stop|cancel>.");
          }
        } else {
          throw new Error("capture requires a subcommand: static, runtime, or interactive.");
        }
        break;
      }

      case "job":
        rpcCommand = "job_status";
        if (typeof flags["job-id"] === "string") params.jobId = flags["job-id"];
        break;

      default:
        throw new Error(`Unknown CLI command '${command}'. Run with --help to see available commands.`);
    }

    let response = await invokeCommand({
      projectPath,
      command: rpcCommand,
      params,
      mode,
      unityExe,
      scenePath,
      allowInvoke,
      verbose,
      timeoutMs,
    });

    if (
      shouldWaitForJob &&
      response &&
      response.ok &&
      response.jobId &&
      (response.status === "running" || response.status === "pending")
    ) {
      response = await waitForCaptureJob(projectPath, response.jobId, { timeoutMs });
    }

    process.stdout.write(`${formatJson(response, compact)}\n`);
    process.exit(response && response.ok ? 0 : 1);
  } catch (err) {
    const failure = {
      ok: false,
      apiVersion: "2.0",
      status: "failed",
      error: err && err.message ? err.message : String(err),
    };
    if (err && err.details) {
      failure.details = err.details;
    }
    process.stdout.write(`${formatJson(failure, compact)}\n`);
    process.exit(1);
  }
}

const isDirectEntry =
  process.argv[1] &&
  resolveRealPathSafe(process.argv[1]) === resolveRealPathSafe(fileURLToPath(import.meta.url));
if (isDirectEntry) {
  runCli(process.argv.slice(2));
}
