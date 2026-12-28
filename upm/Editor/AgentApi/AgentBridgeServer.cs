using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using YounShin.UnityProfilerCli.Editor.Collectors;
using YounShin.UnityProfilerCli.Editor.Config;
using YounShin.UnityProfilerCli.Editor.Core.Storage;
using UnityEditor;
using UnityEngine;

namespace YounShin.UnityProfilerCli.Editor.AgentApi
{
    /// <summary>
    /// 零外部依赖的本地回环（127.0.0.1）HTTP/1.1 桥接服务，供外部 AI Coding Agent CLI / MCP 服务器实时驱动 UnityProfilerCli。
    /// <para>
    /// 关键安全与稳定性设计：
    /// 1）使用 <see cref="TcpListener"/> 仅监听 <c>127.0.0.1</c>，规避 Windows <c>HttpListener/http.sys</c> 管理员 ACL 权限问题；
    /// 2）每次启动生成 32 位随机十六进制本地令牌并仅写入 gitignored 的 <c>Library/UnityProfilerCli/AgentBridge/bridge.json</c>；
    /// 3）全部 Unity API 调用经 <see cref="ConcurrentQueue{T}"/> 投递至 <see cref="EditorApplication.update"/> 主线程执行；
    /// 4）在 <c>beforeAssemblyReload</c> 与 <c>quitting</c> 时优雅停服并清理发现文件，避免跨 Domain Reload 残留端口冲突；
    /// 5）在 <c>-batchmode</c> 下默认不自启，避免干扰自动化测试与 CI。
    /// </para>
    /// </summary>
    [InitializeOnLoad]
    public static class AgentBridgeServer
    {
        private sealed class PendingRpcItem
        {
            public AgentCommandEnvelope Request;
            public TaskCompletionSource<AgentResponseEnvelope> Completion;
        }

        private const int MaxRequestBodyBytes = 4 * 1024 * 1024;
        private const int SocketIoTimeoutMs = 10000;
        private const int MainThreadDispatchTimeoutMs = 30000;
        private const int MaxConcurrentConnections = 16;

        private static readonly object SyncRoot = new object();
        private static readonly ConcurrentQueue<PendingRpcItem> PendingQueue = new ConcurrentQueue<PendingRpcItem>();
        private static readonly SemaphoreSlim ConnectionSlots = new SemaphoreSlim(MaxConcurrentConnections, MaxConcurrentConnections);

        private static TcpListener _listener;
        private static CancellationTokenSource _cts;
        private static int _port;
        private static string _authToken = string.Empty;
        private static string _startedAtUtc = string.Empty;
        private static bool _isRunning;
        private static string _lastError = string.Empty;

        /// <summary>桥接服务当前是否正在监听。</summary>
        public static bool IsRunning { get { return _isRunning; } }

        /// <summary>当前绑定的本地回环端口号（未运行时为 0）。</summary>
        public static int Port { get { return _isRunning ? _port : 0; } }

        /// <summary>当前监听的本地回环 URL（如 http://127.0.0.1:48721/）。</summary>
        public static string BaseUrl { get { return _isRunning && _port > 0 ? "http://127.0.0.1:" + _port + "/" : string.Empty; } }

        /// <summary>最近一次启动或运行过程中的错误信息（正常时为空）。</summary>
        public static string LastError { get { return _lastError; } }

        /// <summary>当前会话随机生成的本地鉴权令牌（仅限同进程测试与写入本地 Library 发现清单）。</summary>
        internal static string CurrentAuthToken { get { return _authToken; } }

        /// <summary>
        /// 静态构造函数：注册主线程队列泵与重载/退出清理回调，并在非 Batchmode 且设置开启时自动启动桥接服务。
        /// </summary>
        static AgentBridgeServer()
        {
            EditorApplication.update -= DrainPendingQueueOnMainThread;
            EditorApplication.update += DrainPendingQueueOnMainThread;
            AssemblyReloadEvents.beforeAssemblyReload -= HandleBeforeAssemblyReload;
            AssemblyReloadEvents.beforeAssemblyReload += HandleBeforeAssemblyReload;
            EditorApplication.quitting -= HandleEditorQuitting;
            EditorApplication.quitting += HandleEditorQuitting;

            if (!Application.isBatchMode)
            {
                PerfAgentSettings settings = PerfAgentSettings.LoadFromEditorPrefs();
                if (settings.EnableAgentBridge)
                {
                    Start(settings.AgentBridgePort);
                }
            }
        }

        /// <summary>
        /// 启动本地回环桥接服务。若 <paramref name="preferredPort"/> 为 0，则按工程路径确定性选取 48700~49699 端口，
        /// 冲突时自动回退到操作系统分配的空闲端口。
        /// </summary>
        /// <param name="preferredPort">首选端口（0 表示自动分配）。</param>
        /// <returns>启动成功返回 true。</returns>
        public static bool Start(int preferredPort = 0)
        {
            lock (SyncRoot)
            {
                if (_isRunning)
                {
                    return true;
                }

                _lastError = string.Empty;
                try
                {
                    int candidatePort = preferredPort > 0 ? preferredPort : ComputeDeterministicPort(PerfStoragePaths.ProjectRoot);
                    TcpListener listener = TryBindLoopback(candidatePort);
                    if (listener == null)
                    {
                        listener = TryBindLoopback(0);
                    }
                    if (listener == null)
                    {
                        _lastError = "Unable to bind any loopback port on 127.0.0.1.";
                        return false;
                    }

                    _listener = listener;
                    _port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    _authToken = GenerateSecureTokenHex(16);
                    _startedAtUtc = DateTime.UtcNow.ToString("o");
                    _cts = new CancellationTokenSource();
                    _isRunning = true;

                    WriteDiscoveryManifest();
                    CancellationToken token = _cts.Token;
                    _ = Task.Run(delegate { return AcceptLoopAsync(listener, token); });
                    return true;
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    StopInternal(false);
                    return false;
                }
            }
        }

        /// <summary>
        /// 停止本地回环桥接服务、快速失败等待队列中的请求并清理属于本会话的发现清单。
        /// </summary>
        public static void Stop()
        {
            lock (SyncRoot)
            {
                StopInternal(true);
            }
        }

        /// <summary>
        /// 按指定首选端口重启桥接服务（用于设置变更后立即生效）。
        /// </summary>
        public static bool Restart(int preferredPort = 0)
        {
            Stop();
            return Start(preferredPort);
        }

        /// <summary>
        /// 主动在当前 Unity 主线程处理待决 RPC 队列（默认由 <see cref="EditorApplication.update"/> 自动泵送）。
        /// </summary>
        public static void ProcessPendingRequests()
        {
            DrainPendingQueueOnMainThread();
        }

        private static void HandleBeforeAssemblyReload()
        {
            Stop();
        }

        private static void HandleEditorQuitting()
        {
            Stop();
        }

        private static void StopInternal(bool removeDiscovery)
        {
            string tokenToMatch = _authToken;
            _isRunning = false;

            try
            {
                if (_cts != null)
                {
                    _cts.Cancel();
                    _cts.Dispose();
                    _cts = null;
                }
            }
            catch (Exception)
            {
            }

            try
            {
                if (_listener != null)
                {
                    _listener.Stop();
                    _listener = null;
                }
            }
            catch (Exception)
            {
            }

            _port = 0;
            _authToken = string.Empty;

            // 让等待主线程调度的在途请求立即返回失败，便于外部 CLI/MCP 感知 Domain Reload 并重试
            PendingRpcItem item;
            while (PendingQueue.TryDequeue(out item))
            {
                item.Completion.TrySetResult(new AgentResponseEnvelope
                {
                    Ok = false,
                    Command = item.Request != null ? item.Request.Command : string.Empty,
                    Status = "failed",
                    Error = "Unity AgentBridge is restarting (Domain Reload or shutdown). Retry shortly."
                });
            }

            if (removeDiscovery)
            {
                TryDeleteOwnedDiscoveryManifest(tokenToMatch);
            }
        }

        private static TcpListener TryBindLoopback(int port)
        {
            TcpListener listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                return listener;
            }
            catch (Exception)
            {
                if (listener != null)
                {
                    try { listener.Stop(); } catch (Exception) { }
                }
                return null;
            }
        }

        private static async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = null;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    if (!ConnectionSlots.Wait(0))
                    {
                        TcpClient rejected = client;
                        _ = Task.Run(delegate
                        {
                            using (rejected)
                            {
                                try
                                {
                                    rejected.SendTimeout = 2000;
                                    using (NetworkStream s = rejected.GetStream())
                                    {
                                        WriteHttpJson(s, 503, "Service Unavailable", new AgentResponseEnvelope
                                        {
                                            Ok = false,
                                            Status = "failed",
                                            Error = "Too many concurrent local bridge connections."
                                        });
                                    }
                                }
                                catch (Exception) { }
                            }
                        });
                        continue;
                    }

                    TcpClient captured = client;
                    _ = Task.Run(async delegate
                    {
                        try
                        {
                            await HandleClientAsync(captured, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            ConnectionSlots.Release();
                        }
                    });
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (ct.IsCancellationRequested) break;
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    if (client != null)
                    {
                        try { client.Close(); } catch (Exception) { }
                    }
                    if (ct.IsCancellationRequested) break;
                }
            }
        }

        private static async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = SocketIoTimeoutMs;
                    client.SendTimeout = SocketIoTimeoutMs;
                    using (NetworkStream stream = client.GetStream())
                    {
                        string method;
                        string path;
                        Dictionary<string, string> headers;
                        string body;
                        string parseError;
                        if (!TryReadHttpRequest(stream, out method, out path, out headers, out body, out parseError))
                        {
                            WriteHttpJson(stream, 400, "Bad Request", new AgentResponseEnvelope
                            {
                                Ok = false,
                                Status = "failed",
                                Error = parseError
                            });
                            return;
                        }

                        // 剔除查询字符串以便精确匹配路由
                        int qIdx = path.IndexOf('?');
                        string cleanPath = qIdx >= 0 ? path.Substring(0, qIdx) : path;

                        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(cleanPath, "/health", StringComparison.OrdinalIgnoreCase))
                        {
                            object health = new
                            {
                                ok = true,
                                apiVersion = "2.0",
                                status = "ready",
                                pid = Process.GetCurrentProcess().Id,
                                port = _port,
                                startedAtUtc = _startedAtUtc
                            };
                            WriteHttpJson(stream, 200, "OK", health);
                            return;
                        }

                        if (!string.Equals(cleanPath, "/rpc", StringComparison.OrdinalIgnoreCase))
                        {
                            WriteHttpJson(stream, 404, "Not Found", new AgentResponseEnvelope
                            {
                                Ok = false,
                                Status = "failed",
                                Error = "Endpoint not found. Use GET /health or POST /rpc."
                            });
                            return;
                        }

                        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
                        {
                            WriteHttpJson(stream, 405, "Method Not Allowed", new AgentResponseEnvelope
                            {
                                Ok = false,
                                Status = "failed",
                                Error = "POST required for /rpc."
                            });
                            return;
                        }

                        // 本地鉴权校验：必须携带 bridge.json 中的随机令牌
                        if (!IsAuthorized(headers))
                        {
                            WriteHttpJson(stream, 401, "Unauthorized", new AgentResponseEnvelope
                            {
                                Ok = false,
                                Status = "failed",
                                Error = "Invalid or missing X-UPC-Token header."
                            });
                            return;
                        }

                        AgentCommandEnvelope req;
                        try
                        {
                            req = JsonConvert.DeserializeObject<AgentCommandEnvelope>(body);
                        }
                        catch (Exception ex)
                        {
                            WriteHttpJson(stream, 400, "Bad Request", new AgentResponseEnvelope
                            {
                                Ok = false,
                                Status = "failed",
                                Error = "Invalid JSON payload: " + ex.Message
                            });
                            return;
                        }

                        if (req == null || string.IsNullOrEmpty(req.Command))
                        {
                            WriteHttpJson(stream, 400, "Bad Request", new AgentResponseEnvelope
                            {
                                Ok = false,
                                Status = "failed",
                                Error = "Missing 'command' in JSON payload."
                            });
                            return;
                        }

                        PendingRpcItem pending = new PendingRpcItem
                        {
                            Request = req,
                            Completion = new TaskCompletionSource<AgentResponseEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously)
                        };
                        PendingQueue.Enqueue(pending);

                        Task completed = await Task.WhenAny(pending.Completion.Task, Task.Delay(MainThreadDispatchTimeoutMs, ct)).ConfigureAwait(false);
                        if (completed != pending.Completion.Task)
                        {
                            WriteHttpJson(stream, 503, "Service Unavailable", new AgentResponseEnvelope
                            {
                                Ok = false,
                                Command = req.Command,
                                Status = "failed",
                                Error = "Timed out waiting for Unity main thread (Editor may be busy or reloading)."
                            });
                            return;
                        }

                        AgentResponseEnvelope response = pending.Completion.Task.Result;
                        WriteHttpJson(stream, 200, "OK", response);
                    }
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                }
            }
        }

        /// <summary>
        /// 在 Unity 主线程逐帧排空待处理 RPC 队列，保证所有编辑器 API 调用线程安全。
        /// </summary>
        private static void DrainPendingQueueOnMainThread()
        {
            if (PendingQueue.IsEmpty)
            {
                return;
            }

            int processed = 0;
            PendingRpcItem item;
            while (processed < 8 && PendingQueue.TryDequeue(out item))
            {
                processed++;
                AgentResponseEnvelope resp;
                try
                {
                    resp = AgentPerfService.Dispatch(item.Request);
                }
                catch (Exception ex)
                {
                    resp = new AgentResponseEnvelope
                    {
                        Ok = false,
                        Command = item.Request != null ? item.Request.Command : string.Empty,
                        Status = "failed",
                        Error = ex.Message
                    };
                }
                item.Completion.TrySetResult(resp);
            }
        }

        private static bool IsAuthorized(Dictionary<string, string> headers)
        {
            string expected = _authToken;
            if (string.IsNullOrEmpty(expected) || headers == null)
            {
                return false;
            }

            string provided = null;
            string tokenHeader;
            if (headers.TryGetValue("x-upc-token", out tokenHeader) && !string.IsNullOrEmpty(tokenHeader))
            {
                provided = tokenHeader.Trim();
            }
            else
            {
                string authHeader;
                if (headers.TryGetValue("authorization", out authHeader) &&
                    !string.IsNullOrEmpty(authHeader) &&
                    authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    provided = authHeader.Substring(7).Trim();
                }
            }

            return FixedTimeEquals(expected, provided);
        }

        private static bool FixedTimeEquals(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || a.Length != b.Length)
            {
                return false;
            }
            int diff = 0;
            for (int i = 0; i < a.Length; i++)
            {
                diff |= a[i] ^ b[i];
            }
            return diff == 0;
        }

        private sealed class BufferedStreamReader
        {
            private readonly NetworkStream _stream;
            private readonly byte[] _buf = new byte[4096];
            private int _offset;
            private int _count;

            public BufferedStreamReader(NetworkStream stream)
            {
                _stream = stream;
            }

            public int ReadByte()
            {
                if (_offset >= _count)
                {
                    _count = _stream.Read(_buf, 0, _buf.Length);
                    _offset = 0;
                    if (_count <= 0) return -1;
                }
                return _buf[_offset++];
            }

            public bool ReadExact(byte[] dest, int length)
            {
                int written = 0;
                while (written < length)
                {
                    int avail = _count - _offset;
                    if (avail > 0)
                    {
                        int take = Math.Min(avail, length - written);
                        Buffer.BlockCopy(_buf, _offset, dest, written, take);
                        _offset += take;
                        written += take;
                    }
                    else
                    {
                        int n = _stream.Read(dest, written, length - written);
                        if (n <= 0) return false;
                        written += n;
                    }
                }
                return true;
            }

            public string ReadAsciiLine()
            {
                StringBuilder sb = new StringBuilder();
                while (sb.Length < 1024)
                {
                    int val = ReadByte();
                    if (val < 0) return null;
                    char c = (char)val;
                    if (c == '\n')
                    {
                        if (sb.Length > 0 && sb[sb.Length - 1] == '\r') sb.Length--;
                        return sb.ToString();
                    }
                    sb.Append(c);
                }
                return null;
            }
        }

        private static bool TryReadHttpRequest(
            NetworkStream stream,
            out string method,
            out string path,
            out Dictionary<string, string> headers,
            out string body,
            out string error)
        {
            method = string.Empty;
            path = string.Empty;
            headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            body = string.Empty;
            error = string.Empty;

            BufferedStreamReader reader = new BufferedStreamReader(stream);
            const int maxHeaderBytes = 32 * 1024;
            MemoryStream headerBuf = new MemoryStream(512);
            int matched = 0;
            while (headerBuf.Length < maxHeaderBytes)
            {
                int val = reader.ReadByte();
                if (val < 0)
                {
                    error = "Unexpected EOF while reading HTTP headers.";
                    return false;
                }
                byte b = (byte)val;
                headerBuf.WriteByte(b);
                if ((matched == 0 && b == '\r') ||
                    (matched == 1 && b == '\n') ||
                    (matched == 2 && b == '\r') ||
                    (matched == 3 && b == '\n'))
                {
                    matched++;
                    if (matched == 4) break;
                }
                else
                {
                    matched = (b == '\r') ? 1 : 0;
                }
            }

            if (matched != 4)
            {
                error = "HTTP headers exceed limit or missing CRLFCRLF terminator.";
                return false;
            }

            string headerText = Encoding.ASCII.GetString(headerBuf.ToArray());
            string[] lines = headerText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0 || string.IsNullOrEmpty(lines[0]))
            {
                error = "Empty HTTP request line.";
                return false;
            }

            string[] reqParts = lines[0].Split(' ');
            if (reqParts.Length < 2)
            {
                error = "Malformed HTTP request line.";
                return false;
            }
            method = reqParts[0].Trim();
            path = reqParts[1].Trim();

            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrEmpty(line)) break;
                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    string k = line.Substring(0, colon).Trim();
                    string v = line.Substring(colon + 1).Trim();
                    headers[k] = v;
                }
            }

            string expectHeader;
            if (headers.TryGetValue("expect", out expectHeader) &&
                expectHeader.IndexOf("100-continue", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                byte[] contBytes = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                stream.Write(contBytes, 0, contBytes.Length);
                stream.Flush();
            }

            string transferEnc;
            if (headers.TryGetValue("transfer-encoding", out transferEnc) &&
                transferEnc.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return TryReadChunkedBody(reader, out body, out error);
            }

            string clRaw;
            if (headers.TryGetValue("content-length", out clRaw))
            {
                int contentLength;
                if (!int.TryParse(clRaw, out contentLength) || contentLength < 0 || contentLength > MaxRequestBodyBytes)
                {
                    error = "Invalid or oversized Content-Length.";
                    return false;
                }
                if (contentLength > 0)
                {
                    byte[] bodyBytes = new byte[contentLength];
                    if (!reader.ReadExact(bodyBytes, contentLength))
                    {
                        error = "Unexpected EOF while reading HTTP body.";
                        return false;
                    }
                    body = Encoding.UTF8.GetString(bodyBytes);
                }
            }

            return true;
        }

        private static bool TryReadChunkedBody(BufferedStreamReader reader, out string body, out string error)
        {
            body = string.Empty;
            error = string.Empty;
            MemoryStream ms = new MemoryStream();
            while (true)
            {
                string sizeLine = reader.ReadAsciiLine();
                if (sizeLine == null)
                {
                    error = "Unexpected EOF in chunked body.";
                    return false;
                }
                int semi = sizeLine.IndexOf(';');
                if (semi >= 0) sizeLine = sizeLine.Substring(0, semi);
                int chunkSize;
                if (!int.TryParse(sizeLine.Trim(), System.Globalization.NumberStyles.HexNumber, null, out chunkSize) || chunkSize < 0)
                {
                    error = "Invalid chunk size.";
                    return false;
                }
                if (chunkSize == 0)
                {
                    reader.ReadAsciiLine();
                    break;
                }
                if (ms.Length + chunkSize > MaxRequestBodyBytes)
                {
                    error = "Chunked body exceeds maximum allowed size.";
                    return false;
                }
                byte[] chunk = new byte[chunkSize];
                if (!reader.ReadExact(chunk, chunkSize))
                {
                    error = "Unexpected EOF while reading chunk data.";
                    return false;
                }
                ms.Write(chunk, 0, chunkSize);
                reader.ReadAsciiLine();
            }

            body = Encoding.UTF8.GetString(ms.ToArray());
            return true;
        }

        private static void WriteHttpJson(NetworkStream stream, int statusCode, string reason, object payload)
        {
            string json = JsonConvert.SerializeObject(payload, Formatting.None);
            byte[] bodyBytes = new UTF8Encoding(false).GetBytes(json);
            string header =
                "HTTP/1.1 " + statusCode + " " + reason + "\r\n" +
                "Content-Type: application/json; charset=utf-8\r\n" +
                "Content-Length: " + bodyBytes.Length + "\r\n" +
                "Connection: close\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            stream.Write(headerBytes, 0, headerBytes.Length);
            stream.Write(bodyBytes, 0, bodyBytes.Length);
            stream.Flush();
        }

        private static void WriteDiscoveryManifest()
        {
            PerfStoragePaths.EnsureAllDirectories();
            AgentBridgeDiscoveryInfo info = new AgentBridgeDiscoveryInfo
            {
                ProjectRoot = PerfStoragePaths.ProjectRoot,
                UnityVersion = Application.unityVersion,
                Pid = Process.GetCurrentProcess().Id,
                Host = "127.0.0.1",
                Port = _port,
                Url = BaseUrl,
                Token = _authToken,
                StartedAtUtc = _startedAtUtc,
                UpdatedAtUtc = DateTime.UtcNow.ToString("o")
            };

            string json = JsonConvert.SerializeObject(info, Formatting.Indented);
            SnapshotStore.WriteFileAtomically(PerfStoragePaths.AgentBridgeDiscoveryPath, json);
        }

        private static void TryDeleteOwnedDiscoveryManifest(string expectedToken)
        {
            try
            {
                string path = PerfStoragePaths.AgentBridgeDiscoveryPath;
                if (!File.Exists(path)) return;
                if (!string.IsNullOrEmpty(expectedToken))
                {
                    AgentBridgeDiscoveryInfo existing = JsonConvert.DeserializeObject<AgentBridgeDiscoveryInfo>(File.ReadAllText(path, Encoding.UTF8));
                    if (existing != null && !string.Equals(existing.Token, expectedToken, StringComparison.Ordinal))
                    {
                        return;
                    }
                }
                File.Delete(path);
            }
            catch (Exception)
            {
            }
        }

        private static int ComputeDeterministicPort(string projectRoot)
        {
            unchecked
            {
                uint hash = 2166136261u;
                string s = (projectRoot ?? string.Empty).ToLowerInvariant();
                for (int i = 0; i < s.Length; i++)
                {
                    hash ^= s[i];
                    hash *= 16777619u;
                }
                return 48700 + (int)(hash % 1000u);
            }
        }

        private static string GenerateSecureTokenHex(int numBytes)
        {
            byte[] buf = new byte[numBytes];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(buf);
            }
            StringBuilder sb = new StringBuilder(numBytes * 2);
            for (int i = 0; i < buf.Length; i++)
            {
                sb.Append(buf[i].ToString("x2"));
            }
            return sb.ToString();
        }
    }
}
