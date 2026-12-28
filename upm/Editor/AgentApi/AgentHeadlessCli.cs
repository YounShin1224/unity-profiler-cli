using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace YounShin.UnityProfilerCli.Editor.AgentApi
{
    /// <summary>
    /// 面向外部 AI Agent 与 CI 的 Unity <c>-batchmode -executeMethod</c> 无界面入口（当 Unity GUI 未打开时的回退通道）。
    /// <para>
    /// 调用示例：
    /// <c>Unity.exe -batchmode -projectPath &lt;proj&gt; -executeMethod YounShin.UnityProfilerCli.Editor.AgentApi.AgentHeadlessCli.Execute</c>
    /// 通过环境变量读取请求与写出结构化 JSON：
    /// - <c>UPC_AGENT_REQUEST_FILE</c>（完整 <see cref="AgentCommandEnvelope"/> JSON 文件，优先）
    /// - 或 <c>UPC_AGENT_COMMAND</c> + 可选 <c>UPC_AGENT_PARAMS_JSON</c>
    /// - 可选 <c>UPC_AGENT_SCENE_PATH</c>（执行前先打开指定场景，便于静态扫描/PlayMode 采集针对特定场景）
    /// - <c>UPC_AGENT_RESPONSE_FILE</c>（结构化响应输出路径）
    /// </para>
    /// 注意：执行 <c>capture_runtime</c> 时不要传 <c>-quit</c>（也不要传 <c>-nographics</c> 以确保渲染计数器正常），
    /// 进程将在 PlayMode 采集跨越 Domain Reload 并收敛后自动写出响应文件并调用 <see cref="EditorApplication.Exit"/>。
    /// </summary>
    [InitializeOnLoad]
    public static class AgentHeadlessCli
    {
        private const string KeyExitOnJobDone = "UPC_AgentHeadless_ExitOnJobDone";
        private const string KeyPendingJobId = "UPC_AgentHeadless_PendingJobId";
        private const string KeyResponseFile = "UPC_AgentHeadless_ResponseFile";

        static AgentHeadlessCli()
        {
            AgentPerfService.OnCaptureJobFinalized -= HandleCaptureJobFinalized;
            AgentPerfService.OnCaptureJobFinalized += HandleCaptureJobFinalized;
        }

        /// <summary>
        /// Batchmode 执行入口：解析环境变量请求并经 <see cref="AgentPerfService.Dispatch"/> 执行。
        /// </summary>
        public static void Execute()
        {
            string responseFile = Environment.GetEnvironmentVariable("UPC_AGENT_RESPONSE_FILE") ?? string.Empty;
            try
            {
                AgentCommandEnvelope request = ReadRequestFromEnvironment();

                // 可选在执行命令前切换目标场景：注入 params.scenePath，交由 AgentPerfService 统一做路径安全校验与打开
                string scenePath = Environment.GetEnvironmentVariable("UPC_AGENT_SCENE_PATH");
                if (!string.IsNullOrEmpty(scenePath) && request != null)
                {
                    if (request.Params == null)
                    {
                        request.Params = new JObject();
                    }
                    if (request.Params["scenePath"] == null)
                    {
                        request.Params["scenePath"] = scenePath.Trim();
                    }
                }

                string normalizedCmd = request != null && !string.IsNullOrEmpty(request.Command)
                    ? request.Command.Trim().ToLowerInvariant()
                    : string.Empty;
                if (normalizedCmd == "capture_interactive_start" ||
                    normalizedCmd == "capture_interactive_mark" ||
                    normalizedCmd == "capture_interactive_stop")
                {
                    AgentResponseEnvelope unsupported = new AgentResponseEnvelope
                    {
                        Ok = false,
                        Command = normalizedCmd,
                        Status = "failed",
                        Error = "Interactive spike recording requires a live Unity Editor GUI session (mode='live'), not -batchmode."
                    };
                    WriteResponse(responseFile, unsupported);
                    EditorApplication.delayCall += delegate { EditorApplication.Exit(1); };
                    return;
                }

                AgentResponseEnvelope response = AgentPerfService.Dispatch(request);

                // 若启动的是异步 PlayMode 运行期采集任务，延后退出并等待跨 Domain Reload 完成后写回最终结果
                if (response.Ok &&
                    string.Equals(response.Status, "running", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(response.JobId) &&
                    string.Equals(response.Command, "capture_runtime", StringComparison.OrdinalIgnoreCase))
                {
                    SessionState.SetBool(KeyExitOnJobDone, true);
                    SessionState.SetString(KeyPendingJobId, response.JobId);
                    SessionState.SetString(KeyResponseFile, responseFile);
                    WriteResponse(responseFile, response);
                    Debug.Log("[UnityProfilerCli.AgentHeadlessCli] Waiting for PlayMode capture job " + response.JobId + " to finalize...");
                    return;
                }

                WriteResponse(responseFile, response);
                Debug.Log("[UnityProfilerCli.AgentHeadlessCli] Command '" + response.Command + "' completed (ok=" + response.Ok + ").");
                int code = response.Ok ? 0 : 1;
                EditorApplication.delayCall += delegate { EditorApplication.Exit(code); };
            }
            catch (Exception ex)
            {
                AgentResponseEnvelope err = new AgentResponseEnvelope
                {
                    Ok = false,
                    Status = "failed",
                    Error = ex.Message
                };
                WriteResponse(responseFile, err);
                Debug.LogError("[UnityProfilerCli.AgentHeadlessCli] Execution failed: " + ex);
                EditorApplication.delayCall += delegate { EditorApplication.Exit(1); };
            }
        }

        private static void HandleCaptureJobFinalized(AgentJobState job)
        {
            if (!SessionState.GetBool(KeyExitOnJobDone, false))
            {
                return;
            }

            string expectedJobId = SessionState.GetString(KeyPendingJobId, string.Empty);
            if (!string.IsNullOrEmpty(expectedJobId) && job != null &&
                !string.Equals(expectedJobId, job.JobId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string responseFile = SessionState.GetString(KeyResponseFile, string.Empty);
            SessionState.SetBool(KeyExitOnJobDone, false);
            SessionState.SetString(KeyPendingJobId, string.Empty);
            SessionState.SetString(KeyResponseFile, string.Empty);

            bool ok = job != null && string.Equals(job.Status, "completed", StringComparison.OrdinalIgnoreCase);
            AgentResponseEnvelope finalResponse = new AgentResponseEnvelope
            {
                Ok = ok,
                Command = "capture_runtime",
                Status = job != null ? job.Status : "failed",
                JobId = job != null ? job.JobId : expectedJobId,
                Error = job != null ? job.Error : "Job state missing.",
                Data = job
            };

            WriteResponse(responseFile, finalResponse);
            Debug.Log("[UnityProfilerCli.AgentHeadlessCli] Capture job finalized (ok=" + ok + "): " + finalResponse.JobId);
            EditorApplication.delayCall += delegate { EditorApplication.Exit(ok ? 0 : 1); };
        }

        private static AgentCommandEnvelope ReadRequestFromEnvironment()
        {
            string reqFile = Environment.GetEnvironmentVariable("UPC_AGENT_REQUEST_FILE");
            if (!string.IsNullOrEmpty(reqFile) && File.Exists(reqFile))
            {
                string raw = File.ReadAllText(reqFile, Encoding.UTF8);
                AgentCommandEnvelope fromFile = JsonConvert.DeserializeObject<AgentCommandEnvelope>(raw);
                if (fromFile == null)
                {
                    throw new InvalidOperationException("Failed to deserialize request JSON from " + reqFile);
                }
                return fromFile;
            }

            string cmd = Environment.GetEnvironmentVariable("UPC_AGENT_COMMAND");
            if (string.IsNullOrEmpty(cmd))
            {
                throw new InvalidOperationException("Set UPC_AGENT_REQUEST_FILE or UPC_AGENT_COMMAND before invoking AgentHeadlessCli.Execute.");
            }

            string paramsRaw = Environment.GetEnvironmentVariable("UPC_AGENT_PARAMS_JSON");
            JObject parsedParams = !string.IsNullOrEmpty(paramsRaw) ? JObject.Parse(paramsRaw) : new JObject();
            return new AgentCommandEnvelope
            {
                Command = cmd.Trim(),
                Params = parsedParams
            };
        }

        private static void WriteResponse(string responseFile, AgentResponseEnvelope response)
        {
            string json = JsonConvert.SerializeObject(response, Formatting.Indented);
            if (!string.IsNullOrEmpty(responseFile))
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(responseFile));
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                File.WriteAllText(responseFile, json, new UTF8Encoding(false));
            }
            Debug.Log("[UnityProfilerCli.AgentHeadlessCli.JSON]\n" + json);
        }
    }
}
