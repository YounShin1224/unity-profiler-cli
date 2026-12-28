using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using YounShin.UnityProfilerCli.Editor.AgentApi;
using YounShin.UnityProfilerCli.Editor.Collectors;
using YounShin.UnityProfilerCli.Editor.Collectors.Lua;
using YounShin.UnityProfilerCli.Editor.Collectors.SpikeAttribution;
using YounShin.UnityProfilerCli.Editor.Core.Models;
using YounShin.UnityProfilerCli.Editor.Core.Storage;
using UnityEngine;
using UnityEngine.UI;

namespace YounShin.UnityProfilerCli.Editor.Tests
{
    public class AgentApiTests
    {
        private GameObject _root;

        [SetUp]
        public void SetUp()
        {
            _root = new GameObject("_UPC_AgentApiTestRoot");
        }

        [TearDown]
        public void TearDown()
        {
            if (_root != null)
            {
                UnityEngine.Object.DestroyImmediate(_root);
                _root = null;
            }
        }

        [Test]
        public void Dispatch_StatusAndStaticCapture_ReturnObjectiveTelemetryWithoutVerdicts()
        {
            GameObject canvasGo = new GameObject("TestCanvas", typeof(RectTransform), typeof(Canvas), typeof(GraphicRaycaster));
            canvasGo.transform.SetParent(_root.transform, false);
            canvasGo.GetComponent<RectTransform>().sizeDelta = new Vector2(1920f, 1080f);

            for (int i = 0; i < 6; i++)
            {
                GameObject img = new GameObject("Deco_" + i, typeof(RectTransform), typeof(Image));
                img.transform.SetParent(canvasGo.transform, false);
                img.GetComponent<RectTransform>().sizeDelta = new Vector2(32f, 32f);
                img.GetComponent<Image>().raycastTarget = true;
            }

            AgentResponseEnvelope statusResp = AgentPerfService.Dispatch(new AgentCommandEnvelope { Command = "status" });
            Assert.IsTrue(statusResp.Ok);
            AgentStatusPayload status = statusResp.Data as AgentStatusPayload;
            Assert.IsNotNull(status);
            Assert.IsFalse(string.IsNullOrEmpty(status.UnityVersion));

            AgentResponseEnvelope capResp = AgentPerfService.Dispatch(new AgentCommandEnvelope
            {
                Command = "capture_static",
                Params = JObject.Parse("{\"save\":false}")
            });
            Assert.IsTrue(capResp.Ok);
            AgentSnapshotSummary summary = capResp.Data as AgentSnapshotSummary;
            Assert.IsNotNull(summary);
            Assert.GreaterOrEqual(summary.StaticCounts.RedundantRaycastTargets, 6);
        }

        [Test]
        public void Dispatch_InvalidScenePathRejection()
        {
            AgentResponseEnvelope badTraversal = AgentPerfService.Dispatch(new AgentCommandEnvelope
            {
                Command = "capture_static",
                Params = JObject.Parse("{\"save\":false,\"scenePath\":\"Assets/../Outside.unity\"}")
            });
            Assert.IsFalse(badTraversal.Ok);

            AgentResponseEnvelope missingScene = AgentPerfService.Dispatch(new AgentCommandEnvelope
            {
                Command = "capture_static",
                Params = JObject.Parse("{\"save\":false,\"scenePath\":\"Assets/NonExistent_UPC_999.unity\"}")
            });
            Assert.IsFalse(missingScene.Ok);
        }

        [Test]
        public void RuntimeLoadedAssetSampler_AssetBpp_CallstackParser_And_InvokeGate_WorkCleanly()
        {
            List<RuntimeMemoryAssetEntry> memAssets = RuntimeLoadedAssetSampler.CaptureTopMemoryAssets(10);
            Assert.IsNotNull(memAssets);

            LuaRuntimeHotspotEntry parsed = LuaRuntimeProbeClient.ParseProbeHotspotRow("ui.lua|refresh|18|2.50|10");
            Assert.IsNotNull(parsed);
            Assert.AreEqual("ui.lua", parsed.FileOrModuleHint);
            Assert.AreEqual("refresh", parsed.FunctionName);
            Assert.AreEqual(18, parsed.LineNumber);

            Assert.AreEqual(2.0, AssetAuditScanner.EstimateTextureBitsPerPixel(UnityEditor.TextureImporterFormat.ASTC_8x8, UnityEditor.TextureImporterCompression.Compressed, true), 0.01);
            Assert.AreEqual(8.0, AssetAuditScanner.EstimateTextureBitsPerPixel(UnityEditor.TextureImporterFormat.BC7, UnityEditor.TextureImporterCompression.Compressed, true), 0.01);
            Assert.AreEqual(32.0, AssetAuditScanner.EstimateTextureBitsPerPixel(UnityEditor.TextureImporterFormat.Automatic, UnityEditor.TextureImporterCompression.Uncompressed, true), 0.01);

            List<string> frames = GcCallstackResolver.ParseManagedUserFrames(
                "UnityEngine.GameObject:GetComponent()\nGame.BagPanel+<CoRefresh>d__3:MoveNext()\nGame.HudController:Update()");
            Assert.AreEqual(2, frames.Count);
            Assert.AreEqual("Game.BagPanel.CoRefresh", frames[0]);
            Assert.AreEqual("Game.HudController.Update", frames[1]);

            // --invoke must fail closed when UPC_ALLOW_INVOKE is not explicitly enabled
            string prevInvokeEnv = Environment.GetEnvironmentVariable("UPC_ALLOW_INVOKE");
            try
            {
                Environment.SetEnvironmentVariable("UPC_ALLOW_INVOKE", null);
                AgentResponseEnvelope blockedInvoke = AgentPerfService.Dispatch(new AgentCommandEnvelope
                {
                    Command = "capture_runtime",
                    Params = JObject.Parse("{\"frames\":30,\"invokeMethod\":\"Game.PerfDriver.Spawn\"}")
                });
                Assert.IsFalse(blockedInvoke.Ok);
                StringAssert.Contains("UPC_ALLOW_INVOKE", blockedInvoke.Error);
            }
            finally
            {
                Environment.SetEnvironmentVariable("UPC_ALLOW_INVOKE", prevInvokeEnv);
            }
        }

        [Test]
        public void AgentBridgeServer_LoopbackHealthAndTokenProtectedRpc()
        {
            bool wasRunning = AgentBridgeServer.IsRunning;
            try
            {
                if (!wasRunning)
                {
                    Assert.IsTrue(AgentBridgeServer.Start(0), "Loopback AgentBridgeServer should start cleanly.");
                }

                string discoveryPath = PerfStoragePaths.AgentBridgeDiscoveryPath;
                Assert.IsTrue(File.Exists(discoveryPath));
                JObject manifest = JObject.Parse(File.ReadAllText(discoveryPath, Encoding.UTF8));
                string baseUrl = (string)manifest["url"];
                string token = (string)manifest["token"];

                // /health is unauthenticated loopback GET
                HttpWebRequest healthReq = (HttpWebRequest)WebRequest.Create(baseUrl + "health");
                healthReq.Method = "GET";
                healthReq.Proxy = null;
                healthReq.Timeout = 3000;
                using (HttpWebResponse resp = (HttpWebResponse)healthReq.GetResponse())
                {
                    Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
                }

                // /rpc without token must return 401
                HttpWebRequest unauthReq = (HttpWebRequest)WebRequest.Create(baseUrl + "rpc");
                unauthReq.Method = "POST";
                unauthReq.Proxy = null;
                unauthReq.Timeout = 3000;
                unauthReq.ContentType = "application/json";
                byte[] body = Encoding.UTF8.GetBytes("{\"command\":\"status\",\"params\":{}}");
                using (Stream s = unauthReq.GetRequestStream()) s.Write(body, 0, body.Length);
                try
                {
                    using (unauthReq.GetResponse()) { Assert.Fail("Expected 401 Unauthorized"); }
                }
                catch (WebException wex)
                {
                    HttpWebResponse errResp = wex.Response as HttpWebResponse;
                    Assert.IsNotNull(errResp);
                    Assert.AreEqual(HttpStatusCode.Unauthorized, errResp.StatusCode);
                }

                // /rpc with valid X-UPC-Token dispatched via ProcessPendingRequests on main thread
                HttpWebRequest authedReq = (HttpWebRequest)WebRequest.Create(baseUrl + "rpc");
                authedReq.Method = "POST";
                authedReq.Proxy = null;
                authedReq.Timeout = 5000;
                authedReq.ContentType = "application/json";
                authedReq.Headers.Add("X-UPC-Token", token);

                string responseText = null;
                Exception workerEx = null;
                Thread worker = new Thread(delegate()
                {
                    try
                    {
                        using (Stream s = authedReq.GetRequestStream()) s.Write(body, 0, body.Length);
                        using (HttpWebResponse resp = (HttpWebResponse)authedReq.GetResponse())
                        using (StreamReader reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                        {
                            responseText = reader.ReadToEnd();
                        }
                    }
                    catch (Exception ex)
                    {
                        workerEx = ex;
                    }
                });
                worker.Start();

                DateTime deadline = DateTime.UtcNow.AddSeconds(4);
                while (worker.IsAlive && DateTime.UtcNow < deadline)
                {
                    AgentBridgeServer.ProcessPendingRequests();
                    Thread.Sleep(15);
                }
                worker.Join(1000);

                Assert.IsNull(workerEx, workerEx != null ? workerEx.ToString() : string.Empty);
                Assert.IsFalse(string.IsNullOrEmpty(responseText));
                JObject rpcOut = JObject.Parse(responseText);
                Assert.IsTrue((bool)rpcOut["ok"]);
                Assert.AreEqual("status", (string)rpcOut["command"]);
            }
            finally
            {
                if (!wasRunning)
                {
                    AgentBridgeServer.Stop();
                }
            }
        }
    }
}
