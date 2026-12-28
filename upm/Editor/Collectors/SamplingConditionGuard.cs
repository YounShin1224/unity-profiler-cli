using System;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace YounShin.UnityProfilerCli.Editor.Collectors
{
    /// <summary>
    /// Temporarily isolates VSync, targetFrameRate, ProfilerDriver recording, optional GC.Alloc callstacks,
    /// and optional Deep Profiling during PlayMode capture, with SessionState-backed leak recovery across Domain Reloads.
    /// </summary>
    public sealed class SamplingConditionGuard : IDisposable
    {
        private const string KeyActive = "UPC_Guard_Active";
        private const string KeyPrevVSync = "UPC_Guard_VSync";
        private const string KeyPrevTargetFps = "UPC_Guard_TargetFps";
        private const string KeyPrevProfEnabled = "UPC_Guard_ProfEnabled";
        private const string KeyPrevProfEditor = "UPC_Guard_ProfEditor";
        private const string KeyPrevMemMode = "UPC_Guard_MemMode";
        private const string KeyPrevDeepProfile = "UPC_Guard_DeepProfile";

        private bool _disposed;
        private readonly int _prevVSyncCount;
        private readonly int _prevTargetFrameRate;
        private readonly bool _prevProfilerEnabled;
        private readonly bool _prevProfileEditor;
        private readonly ProfilerMemoryRecordMode _prevMemoryRecordMode;
        private readonly bool _prevDeepProfiling;

        public bool VSyncWasForcedOff { get; private set; }
        public bool GcCallstacksActive { get; private set; }
        public bool DeepProfileActive { get; private set; }

        public SamplingConditionGuard(bool enableGcCallstacks, bool enableDeepProfile = false)
        {
            if (SessionState.GetBool(KeyActive, false))
            {
                _prevVSyncCount = SessionState.GetInt(KeyPrevVSync, QualitySettings.vSyncCount);
                _prevTargetFrameRate = SessionState.GetInt(KeyPrevTargetFps, Application.targetFrameRate);
                _prevProfilerEnabled = SessionState.GetBool(KeyPrevProfEnabled, ProfilerDriver.enabled);
                _prevProfileEditor = SessionState.GetBool(KeyPrevProfEditor, ProfilerDriver.profileEditor);
                _prevMemoryRecordMode = (ProfilerMemoryRecordMode)SessionState.GetInt(KeyPrevMemMode, (int)ProfilerDriver.memoryRecordMode);
                _prevDeepProfiling = SessionState.GetBool(KeyPrevDeepProfile, ProfilerDriver.deepProfiling);
            }
            else
            {
                _prevVSyncCount = QualitySettings.vSyncCount;
                _prevTargetFrameRate = Application.targetFrameRate;
                _prevProfilerEnabled = ProfilerDriver.enabled;
                _prevProfileEditor = ProfilerDriver.profileEditor;
                _prevMemoryRecordMode = ProfilerDriver.memoryRecordMode;
                _prevDeepProfiling = ProfilerDriver.deepProfiling;

                SessionState.SetInt(KeyPrevVSync, _prevVSyncCount);
                SessionState.SetInt(KeyPrevTargetFps, _prevTargetFrameRate);
                SessionState.SetBool(KeyPrevProfEnabled, _prevProfilerEnabled);
                SessionState.SetBool(KeyPrevProfEditor, _prevProfileEditor);
                SessionState.SetInt(KeyPrevMemMode, (int)_prevMemoryRecordMode);
                SessionState.SetBool(KeyPrevDeepProfile, _prevDeepProfiling);
                SessionState.SetBool(KeyActive, true);
            }

            if (QualitySettings.vSyncCount != 0)
            {
                QualitySettings.vSyncCount = 0;
            }
            Application.targetFrameRate = -1;
            VSyncWasForcedOff = true;

            ProfilerDriver.profileEditor = false;
            if (enableDeepProfile)
            {
                try
                {
                    ProfilerDriver.deepProfiling = true;
                    DeepProfileActive = ProfilerDriver.deepProfiling;
                }
                catch (Exception)
                {
                    DeepProfileActive = false;
                }
            }
            ProfilerDriver.enabled = true;

            if (enableGcCallstacks)
            {
                try
                {
                    ProfilerDriver.memoryRecordMode = ProfilerMemoryRecordMode.GCAlloc;
                    GcCallstacksActive = true;
                }
                catch (Exception)
                {
                    GcCallstacksActive = false;
                }
            }
        }

        public static bool RestoreIfLeaked()
        {
            if (!SessionState.GetBool(KeyActive, false))
            {
                return false;
            }

            try
            {
                int prevVSync = SessionState.GetInt(KeyPrevVSync, QualitySettings.vSyncCount);
                int prevFps = SessionState.GetInt(KeyPrevTargetFps, Application.targetFrameRate);
                bool prevProf = SessionState.GetBool(KeyPrevProfEnabled, false);
                bool prevProfEd = SessionState.GetBool(KeyPrevProfEditor, false);
                ProfilerMemoryRecordMode prevMem = (ProfilerMemoryRecordMode)SessionState.GetInt(KeyPrevMemMode, (int)ProfilerMemoryRecordMode.None);
                bool prevDeep = SessionState.GetBool(KeyPrevDeepProfile, false);

                if (QualitySettings.vSyncCount != prevVSync)
                {
                    QualitySettings.vSyncCount = prevVSync;
                }
                Application.targetFrameRate = prevFps;
                ProfilerDriver.memoryRecordMode = prevMem;
                ProfilerDriver.deepProfiling = prevDeep;
                ProfilerDriver.profileEditor = prevProfEd;
                ProfilerDriver.enabled = prevProf;
            }
            catch (Exception)
            {
                // Ignore recovery errors so KeyActive is always cleared.
            }
            finally
            {
                SessionState.SetBool(KeyActive, false);
            }

            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                if (QualitySettings.vSyncCount != _prevVSyncCount)
                {
                    QualitySettings.vSyncCount = _prevVSyncCount;
                }
                Application.targetFrameRate = _prevTargetFrameRate;
                ProfilerDriver.memoryRecordMode = _prevMemoryRecordMode;
                ProfilerDriver.deepProfiling = _prevDeepProfiling;
                ProfilerDriver.profileEditor = _prevProfileEditor;
                ProfilerDriver.enabled = _prevProfilerEnabled;
            }
            catch (Exception)
            {
                // Best-effort restore on shutdown.
            }
            finally
            {
                SessionState.SetBool(KeyActive, false);
            }
        }
    }
}
