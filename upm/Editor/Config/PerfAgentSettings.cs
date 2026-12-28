using System;
using UnityEditor;

namespace YounShin.UnityProfilerCli.Editor.Config
{
    /// <summary>
    /// Minimal headless bridge and Lua probe defaults stored in EditorPrefs with env var overrides
    /// (UPC_BRIDGE_DISABLED / UPC_BRIDGE_PORT). Never writes anything under Assets/.
    /// </summary>
    [Serializable]
    public class PerfAgentSettings
    {
        public bool EnableAgentBridge = true;
        public int AgentBridgePort = 0;
        public bool EnableLuaDeepHook = false;

        private const string Prefix = "UPC_Cfg_";

        public static PerfAgentSettings LoadFromEditorPrefs()
        {
            PerfAgentSettings s = new PerfAgentSettings();
            s.EnableAgentBridge = EditorPrefs.GetBool(Prefix + "AgentBridge", true);
            string disabledEnv = Environment.GetEnvironmentVariable("UPC_BRIDGE_DISABLED");
            if (string.Equals(disabledEnv, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(disabledEnv, "true", StringComparison.OrdinalIgnoreCase))
            {
                s.EnableAgentBridge = false;
            }

            int rawBridgePort = EditorPrefs.GetInt(Prefix + "AgentPort", 0);
            string portEnv = Environment.GetEnvironmentVariable("UPC_BRIDGE_PORT");
            int envPort;
            if (!string.IsNullOrEmpty(portEnv) && int.TryParse(portEnv.Trim(), out envPort))
            {
                rawBridgePort = envPort;
            }
            s.AgentBridgePort = (rawBridgePort == 0 || (rawBridgePort >= 1024 && rawBridgePort <= 65535)) ? rawBridgePort : 0;
            s.EnableLuaDeepHook = EditorPrefs.GetBool(Prefix + "LuaDeepHook", false);
            return s;
        }

        public void SaveToEditorPrefs()
        {
            EditorPrefs.SetBool(Prefix + "AgentBridge", EnableAgentBridge);
            EditorPrefs.SetInt(Prefix + "AgentPort", AgentBridgePort);
            EditorPrefs.SetBool(Prefix + "LuaDeepHook", EnableLuaDeepHook);
        }
    }
}
