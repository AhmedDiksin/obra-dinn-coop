using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace ObraDinnCoop.Sync
{
    public static class FocusAndInput
    {
        public static bool UnlockCursor;
        public static bool SuppressGameInput;

        private static readonly object _inputLock = new object();
        private static readonly HashSet<int> _pendingDown = new HashSet<int>();
        private static readonly HashSet<int> _activeDown = new HashSet<int>();
        private static readonly HashSet<int> _pendingUp = new HashSet<int>();
        private static readonly HashSet<int> _activeUp = new HashSet<int>();
        private static readonly HashSet<int> _heldButtons = new HashSet<int>();
        private static readonly Dictionary<int, float> _axisOverrides = new Dictionary<int, float>();
        private static int _lastFrameCount = -1;

        public static bool ShouldPreventCursorLock
        {
            get { return CoopConfig.BridgePort > 0 || UnlockCursor; }
        }

        public static void Initialize()
        {
            Application.runInBackground = true;
            if (CoopConfig.HasResOverride)
            {
                ApplyConfiguredResolution();
            }
            if (ShouldPreventCursorLock)
            {
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
        }

        public static void Tick()
        {
            int frame = Time.frameCount;
            if (frame != _lastFrameCount)
            {
                _lastFrameCount = frame;
                lock (_inputLock)
                {
                    _activeDown.Clear();
                    foreach (int id in _pendingDown)
                    {
                        _activeDown.Add(id);
                    }
                    _pendingDown.Clear();

                    _activeUp.Clear();
                    foreach (int id in _pendingUp)
                    {
                        _activeUp.Add(id);
                    }
                    _pendingUp.Clear();
                }
            }

            if (ShouldPreventCursorLock)
            {
                if (Cursor.lockState != CursorLockMode.None)
                {
                    Cursor.lockState = CursorLockMode.None;
                }
                if (!Cursor.visible)
                {
                    Cursor.visible = true;
                }
            }
        }

        public static void QueuePulse(int actionId)
        {
            lock (_inputLock)
            {
                _pendingDown.Add(actionId);
                _pendingUp.Add(actionId);
            }
        }

        public static void SetHeld(int actionId, bool held)
        {
            lock (_inputLock)
            {
                if (held)
                {
                    if (_heldButtons.Add(actionId))
                    {
                        _pendingDown.Add(actionId);
                    }
                }
                else
                {
                    if (_heldButtons.Remove(actionId))
                    {
                        _pendingUp.Add(actionId);
                    }
                }
            }
        }

        public static void SetAxis(int actionId, float value)
        {
            lock (_inputLock)
            {
                if (Mathf.Abs(value) < 0.0001f)
                {
                    _axisOverrides.Remove(actionId);
                }
                else
                {
                    _axisOverrides[actionId] = value;
                }
            }
        }

        public static void ClearSyntheticInputs()
        {
            lock (_inputLock)
            {
                _pendingDown.Clear();
                _activeDown.Clear();
                _pendingUp.Clear();
                _activeUp.Clear();
                _heldButtons.Clear();
                _axisOverrides.Clear();
            }
        }

        public static void ApplyConfiguredResolution()
        {
            int w = CoopConfig.ResWidth;
            int h = CoopConfig.ResHeight;
            if (w <= 0 || h <= 0)
            {
                return;
            }
            Screen.SetResolution(w, h, false);
            ApplyFrameRateFromCommandLine();
        }

        private static void ApplyFrameRateFromCommandLine()
        {
            if (CommandLine._30fps)
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = 30;
            }
            else if (CommandLine._60fps)
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = 60;
            }
            else if (CommandLine.freefps)
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = -1;
            }
            else if (CommandLine.syncfps)
            {
                QualitySettings.vSyncCount = 1;
                Application.targetFrameRate = -1;
            }
            else
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = 60;
            }
        }

        [HarmonyPatch(typeof(PreUpdater), "OnApplicationFocus", new Type[] { typeof(bool) })]
        private static class PatchPreUpdaterOnApplicationFocus
        {
            private static bool Prefix(bool focus)
            {
                if (CoopConfig.IsTestMode)
                {
                    return false;
                }
                return true;
            }
        }

        [HarmonyPatch(typeof(Game), "OnApplicationFocus", new Type[] { typeof(bool) })]
        private static class PatchGameOnApplicationFocus
        {
            private static bool Prefix(bool focus)
            {
                if (CoopConfig.IsTestMode)
                {
                    return false;
                }
                return true;
            }
        }

        [HarmonyPatch(typeof(ScreenHelper), "ApplyScreenResolution")]
        private static class PatchScreenHelperApplyScreenResolution
        {
            private static bool Prefix()
            {
                if (!CoopConfig.HasResOverride)
                {
                    return true;
                }
                ApplyConfiguredResolution();
                return false;
            }
        }

        [HarmonyPatch(typeof(RInput), "UpdateMousePosition", new Type[] { typeof(bool) })]
        private static class PatchRInputUpdateMousePosition
        {
            private static bool Prefix(bool appHasFocus)
            {
                if (ShouldPreventCursorLock)
                {
                    Cursor.lockState = CursorLockMode.None;
                    Cursor.visible = true;
                    return false;
                }
                return true;
            }
        }

        [HarmonyPatch(typeof(RInput), "set_mode", new Type[] { typeof(RInput.Mode) })]
        private static class PatchRInputSetMode
        {
            private static void Postfix()
            {
                if (ShouldPreventCursorLock)
                {
                    Cursor.lockState = CursorLockMode.None;
                    Cursor.visible = true;
                }
            }
        }

        [HarmonyPatch(typeof(ScreenHelper), "Update")]
        private static class PatchScreenHelperUpdate
        {
            private static void Postfix()
            {
                if (ShouldPreventCursorLock)
                {
                    Cursor.visible = true;
                }
            }
        }

        [HarmonyPatch(typeof(RInput), "GetAxis", new Type[] { typeof(int) })]
        private static class PatchRInputGetAxis
        {
            private static void Postfix(int actionIndex, ref float __result)
            {
                if (SuppressGameInput)
                {
                    __result = 0f;
                    return;
                }
                lock (_inputLock)
                {
                    float val;
                    if (_axisOverrides.TryGetValue(actionIndex, out val))
                    {
                        __result = val;
                    }
                }
            }
        }

        [HarmonyPatch(typeof(RInput), "GetButton", new Type[] { typeof(int) })]
        private static class PatchRInputGetButton
        {
            private static void Postfix(int actionIndex, ref bool __result)
            {
                if (SuppressGameInput)
                {
                    __result = false;
                    return;
                }
                if (__result)
                {
                    return;
                }
                lock (_inputLock)
                {
                    if (_heldButtons.Contains(actionIndex) || _activeDown.Contains(actionIndex))
                    {
                        __result = true;
                    }
                }
            }
        }

        [HarmonyPatch(typeof(RInput), "GetButtonDown", new Type[] { typeof(int) })]
        private static class PatchRInputGetButtonDown
        {
            private static void Postfix(int actionIndex, ref bool __result)
            {
                if (SuppressGameInput)
                {
                    __result = false;
                    return;
                }
                if (__result)
                {
                    return;
                }
                lock (_inputLock)
                {
                    if (_activeDown.Contains(actionIndex))
                    {
                        __result = true;
                    }
                }
            }
        }

        [HarmonyPatch(typeof(RInput), "GetButtonUp", new Type[] { typeof(int) })]
        private static class PatchRInputGetButtonUp
        {
            private static void Postfix(int actionIndex, ref bool __result)
            {
                if (SuppressGameInput)
                {
                    __result = false;
                    return;
                }
                if (__result)
                {
                    return;
                }
                lock (_inputLock)
                {
                    if (_activeUp.Contains(actionIndex))
                    {
                        __result = true;
                    }
                }
            }
        }

        [HarmonyPatch(typeof(RInput), "GetButtonDownWhileMuted", new Type[] { typeof(int) })]
        private static class PatchRInputGetButtonDownWhileMuted
        {
            private static void Postfix(int actionIndex, ref bool __result)
            {
                if (SuppressGameInput)
                {
                    __result = false;
                    return;
                }
                if (__result)
                {
                    return;
                }
                lock (_inputLock)
                {
                    if (_activeDown.Contains(actionIndex))
                    {
                        __result = true;
                    }
                }
            }
        }
    }
}
