using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using ObraDinnCoop.UI;
using UnityEngine;

namespace ObraDinnCoop.Sync
{
    public static class FocusAndInput
    {
        public static bool UnlockCursor;
        public static bool SuppressGameInput;

        private sealed class TimedAction
        {
            public int ActionId;
            public float EndRealTime;
            public bool IsAxis;
            public float AxisValue;
            public bool Released;
        }

        private static readonly object _inputLock = new object();
        private static readonly HashSet<int> _pendingDown = new HashSet<int>();
        private static readonly HashSet<int> _activeDown = new HashSet<int>();
        private static readonly HashSet<int> _pendingUp = new HashSet<int>();
        private static readonly HashSet<int> _activeUp = new HashSet<int>();
        private static readonly HashSet<int> _heldButtons = new HashSet<int>();
        private static readonly Dictionary<int, float> _axisOverrides = new Dictionary<int, float>();
        private static int _lastFrameCount = -1;

        // Timed human-control input queue (strictly gated on CoopConfig.BridgePort > 0).
        private static readonly List<TimedAction> _timedActions = new List<TimedAction>();
        private static readonly HashSet<int> _pendingSynthKeys = new HashSet<int>();
        private static readonly HashSet<int> _activeSynthKeys = new HashSet<int>();
        private static readonly HashSet<int> _consumedSynthKeys = new HashSet<int>();

        // Relative mouse-look accumulator spread smoothly across durationMs on realtimeSinceStartup.
        private static float _lookRemainingDx;
        private static float _lookRemainingDy;
        private static float _lookEndRealTime;
        private static float _lookLastRealTime;
        private static bool _lookActive;

        // 2D synthetic cursor (in top-left GUI pixels and bottom-left Unity screen pixels).
        private static bool _hasSyntheticCursor;
        private static Vector2 _syntheticGuiPos;
        private static Vector2 _syntheticScreenPos;
        private static float _syntheticMouseActiveUntil = -10f;

        // Synthetic Unity UI mouse button click state (for CustomPointerInputModule.StateForMouseButton).
        private static int _mouseClickButton = -1;
        private static int _mouseClickStage; // 0=idle, 1=hover frame, 2=down edge (1 frame), 3=held, 4=up edge (1 frame)
        private static float _mouseClickDownEndTime;

        // One-frame grace suppression when closing overlay via Escape/Enter so keys never leak.
        private static int _suppressUntilFrame = -1;
        private static bool _wasPreventingCursorLock;
        private static float _lastJoystickInputRealTime = -100f;
        private static bool _rewiredReflectionResolved;
        private static PropertyInfo _piReInputIsReady;
        private static PropertyInfo _piReInputControllers;
        private static MethodInfo _miGetLastActiveController;
        private static PropertyInfo _piControllerType;
        private static PropertyInfo _piControllersJoysticks;
        private static PropertyInfo _piControllerButtons;
        private static PropertyInfo _piButtonJustPressed;
        private static PropertyInfo _piButtonElementIdentifier;
        private static PropertyInfo _piElementIdentifierName;

        private static void ResolveRewiredReflection()
        {
            if (_rewiredReflectionResolved)
            {
                return;
            }
            _rewiredReflectionResolved = true;
            try
            {
                Type reInputType = Type.GetType("Rewired.ReInput, Rewired_Core");
                if (reInputType == null)
                {
                    return;
                }
                _piReInputIsReady = reInputType.GetProperty("isReady", BindingFlags.Public | BindingFlags.Static);
                _piReInputControllers = reInputType.GetProperty("controllers", BindingFlags.Public | BindingFlags.Static);
                if (_piReInputControllers != null && _piReInputControllers.PropertyType != null)
                {
                    Type ctrlHelperType = _piReInputControllers.PropertyType;
                    _miGetLastActiveController = ctrlHelperType.GetMethod("GetLastActiveController", Type.EmptyTypes);
                    if (_miGetLastActiveController != null && _miGetLastActiveController.ReturnType != null)
                    {
                        _piControllerType = _miGetLastActiveController.ReturnType.GetProperty("type", BindingFlags.Public | BindingFlags.Instance);
                    }
                    _piControllersJoysticks = ctrlHelperType.GetProperty("Joysticks", BindingFlags.Public | BindingFlags.Instance);
                }
                Type controllerType = Type.GetType("Rewired.Controller, Rewired_Core");
                if (controllerType != null)
                {
                    _piControllerButtons = controllerType.GetProperty("Buttons", BindingFlags.Public | BindingFlags.Instance);
                }
                Type btnType = Type.GetType("Rewired.Controller+Button, Rewired_Core");
                if (btnType != null)
                {
                    _piButtonJustPressed = btnType.GetProperty("justPressed", BindingFlags.Public | BindingFlags.Instance);
                    _piButtonElementIdentifier = btnType.GetProperty("elementIdentifier", BindingFlags.Public | BindingFlags.Instance);
                }
                Type elemIdType = Type.GetType("Rewired.ControllerElementIdentifier, Rewired_Core");
                if (elemIdType != null)
                {
                    _piElementIdentifierName = elemIdType.GetProperty("name", BindingFlags.Public | BindingFlags.Instance);
                }
            }
            catch
            {
            }
        }

        private static bool CheckRewiredStickClick(bool rightStick, out bool hadRewiredJoystick)
        {
            hadRewiredJoystick = false;
            try
            {
                ResolveRewiredReflection();
                if (_piReInputIsReady == null || _piReInputControllers == null || _piControllersJoysticks == null
                    || _piControllerButtons == null || _piButtonJustPressed == null || _piButtonElementIdentifier == null
                    || _piElementIdentifierName == null)
                {
                    return false;
                }
                object readyObj = _piReInputIsReady.GetValue(null, null);
                if (!(readyObj is bool) || !(bool)readyObj)
                {
                    return false;
                }
                object ctrls = _piReInputControllers.GetValue(null, null);
                if (ctrls == null)
                {
                    return false;
                }
                System.Collections.IList joys = _piControllersJoysticks.GetValue(ctrls, null) as System.Collections.IList;
                if (joys == null || joys.Count == 0)
                {
                    return false;
                }
                hadRewiredJoystick = true;
                for (int i = 0; i < joys.Count; i++)
                {
                    object joy = joys[i];
                    if (joy == null) continue;
                    System.Collections.IList buttons = _piControllerButtons.GetValue(joy, null) as System.Collections.IList;
                    if (buttons == null) continue;
                    for (int b = 0; b < buttons.Count; b++)
                    {
                        object btn = buttons[b];
                        if (btn == null) continue;
                        object jp = _piButtonJustPressed.GetValue(btn, null);
                        if (!(jp is bool) || !(bool)jp) continue;
                        object elem = _piButtonElementIdentifier.GetValue(btn, null);
                        if (elem == null) continue;
                        string name = _piElementIdentifierName.GetValue(elem, null) as string;
                        if (string.IsNullOrEmpty(name)) continue;
                        if (rightStick)
                        {
                            if (name.IndexOf("Right Stick", StringComparison.OrdinalIgnoreCase) >= 0
                                || string.Equals(name, "R3", StringComparison.OrdinalIgnoreCase))
                            {
                                _lastJoystickInputRealTime = Time.realtimeSinceStartup;
                                return true;
                            }
                        }
                        else
                        {
                            if (name.IndexOf("Left Stick", StringComparison.OrdinalIgnoreCase) >= 0
                                || string.Equals(name, "L3", StringComparison.OrdinalIgnoreCase))
                            {
                                _lastJoystickInputRealTime = Time.realtimeSinceStartup;
                                return true;
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        public static bool IsUsingController()
        {
            try
            {
                ResolveRewiredReflection();
                if (_piReInputIsReady != null && _piReInputControllers != null && _miGetLastActiveController != null && _piControllerType != null)
                {
                    object readyObj = _piReInputIsReady.GetValue(null, null);
                    if (readyObj is bool && (bool)readyObj)
                    {
                        object ctrls = _piReInputControllers.GetValue(null, null);
                        if (ctrls != null)
                        {
                            object last = _miGetLastActiveController.Invoke(ctrls, null);
                            if (last != null)
                            {
                                object ctype = _piControllerType.GetValue(last, null);
                                if (ctype != null)
                                {
                                    return string.Equals(ctype.ToString(), "Joystick", StringComparison.Ordinal);
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            return (Time.realtimeSinceStartup - _lastJoystickInputRealTime) < 15f;
        }

        public static string GetFollowBookPromptKey()
        {
            return IsUsingController() ? "R3" : "F";
        }

        public static string GetPingPromptKey()
        {
            return IsUsingController() ? "L3" : "G";
        }

        public static bool ConsumeFollowBookPressed()
        {
            if (IsGameInputSuppressed)
            {
                return false;
            }
            bool hadRewiredJoy;
            bool joy = CheckRewiredStickClick(true, out hadRewiredJoy);
            if (!joy && !hadRewiredJoy && Input.GetKeyDown(KeyCode.JoystickButton9))
            {
                joy = true;
                _lastJoystickInputRealTime = Time.realtimeSinceStartup;
            }
            return joy || Input.GetKeyDown(KeyCode.F) || ConsumeSyntheticKeyDown(KeyCode.F);
        }

        public static bool ConsumePingPressed()
        {
            if (IsGameInputSuppressed)
            {
                return false;
            }
            bool hadRewiredJoy;
            bool joy = CheckRewiredStickClick(false, out hadRewiredJoy);
            if (!joy && !hadRewiredJoy && Input.GetKeyDown(KeyCode.JoystickButton8))
            {
                joy = true;
                _lastJoystickInputRealTime = Time.realtimeSinceStartup;
            }
            return joy || Input.GetKeyDown(KeyCode.G) || ConsumeSyntheticKeyDown(KeyCode.G);
        }

        // Cached reflection fields for MouseLook NaN guard.
        private static bool _mouseLookFieldsResolved;
        private static FieldInfo _fiSmootherX;
        private static FieldInfo _fiSmootherY;
        private static FieldInfo _fiSmootherCount;
        private static FieldInfo _fiSmootherNextAddIndex;
        private static FieldInfo _fiSmootherVals;

        public static bool ShouldPreventCursorLock
        {
            get { return CoopConfig.BridgePort > 0 || UnlockCursor; }
        }

        public static bool IsGameInputSuppressed
        {
            get { return SuppressGameInput || Time.frameCount <= _suppressUntilFrame; }
        }

        public static bool HasSyntheticCursor
        {
            get { return CoopConfig.BridgePort > 0 && _hasSyntheticCursor; }
        }

        public static Vector2 SyntheticGuiPosition
        {
            get { return _syntheticGuiPos; }
        }

        public static Vector2 SyntheticScreenPosition
        {
            get { return _syntheticScreenPos; }
        }

        public static bool IsSyntheticMouseActive
        {
            get { return CoopConfig.BridgePort > 0 && Time.realtimeSinceStartup <= _syntheticMouseActiveUntil; }
        }

        public static void BlockGameInputForOneFrame()
        {
            _suppressUntilFrame = Time.frameCount + 1;
            try
            {
                RInput.MuteForOneFrame();
            }
            catch
            {
            }
            try
            {
                Game.BlockPauseMenuForOneFrame();
            }
            catch
            {
            }
        }

        public static bool ConsumeSyntheticKeyDown(KeyCode key)
        {
            if (CoopConfig.BridgePort <= 0)
            {
                return false;
            }
            int code = (int)key;
            lock (_inputLock)
            {
                if (_activeSynthKeys.Contains(code) && !_consumedSynthKeys.Contains(code))
                {
                    _consumedSynthKeys.Add(code);
                    return true;
                }
            }
            return false;
        }

        public static void QueueSyntheticKeyDown(KeyCode key)
        {
            if (CoopConfig.BridgePort <= 0)
            {
                return;
            }
            lock (_inputLock)
            {
                _pendingSynthKeys.Add((int)key);
            }
        }

        public static void Initialize()
        {
            Application.runInBackground = true;
            if (CoopConfig.HasResOverride)
            {
                ApplyConfiguredResolution();
            }
            else if (ShouldApplyDefaultResolution())
            {
                ApplyDefaultResolution();
            }
            else
            {
                ApplyFrameRateFromCommandLine();
            }
            if (ShouldPreventCursorLock)
            {
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
            _wasPreventingCursorLock = ShouldPreventCursorLock;
        }

        public static void Tick()
        {
            float now = Time.realtimeSinceStartup;
            int frame = Time.frameCount;
            bool isNewFrame = (frame != _lastFrameCount);

            if (isNewFrame)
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

                    _activeSynthKeys.Clear();
                    _consumedSynthKeys.Clear();
                    foreach (int k in _pendingSynthKeys)
                    {
                        _activeSynthKeys.Add(k);
                    }
                    _pendingSynthKeys.Clear();

                    TickTimedActionsLocked(now);
                    TickMouseLookLocked(now);
                    TickMouseClickStateLocked(now);
                }
            }

            bool prevent = ShouldPreventCursorLock;
            if (prevent)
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
            else if (_wasPreventingCursorLock)
            {
                // Restore cursor lock immediately when closing F8/chat during normal non-bridge play.
                if (Application.isFocused)
                {
                    Cursor.lockState = CursorLockMode.Locked;
                    Cursor.visible = false;
                }
            }
            _wasPreventingCursorLock = prevent;
        }

        private static void TickTimedActionsLocked(float now)
        {
            if (_timedActions.Count == 0)
            {
                return;
            }

            bool recalcAxes = false;
            for (int i = _timedActions.Count - 1; i >= 0; i--)
            {
                TimedAction act = _timedActions[i];
                if (now >= act.EndRealTime)
                {
                    if (!act.IsAxis)
                    {
                        if (_heldButtons.Remove(act.ActionId))
                        {
                            _activeUp.Add(act.ActionId);
                        }
                    }
                    else
                    {
                        recalcAxes = true;
                    }
                    _timedActions.RemoveAt(i);
                }
                else if (act.IsAxis)
                {
                    recalcAxes = true;
                }
            }

            if (recalcAxes)
            {
                // Recompute timed axis sums cleanly so opposing keys (W+S or A+D) cancel properly.
                Dictionary<int, float> sums = new Dictionary<int, float>();
                for (int i = 0; i < _timedActions.Count; i++)
                {
                    TimedAction act = _timedActions[i];
                    if (!act.IsAxis)
                    {
                        continue;
                    }
                    float prev;
                    if (sums.TryGetValue(act.ActionId, out prev))
                    {
                        sums[act.ActionId] = prev + act.AxisValue;
                    }
                    else
                    {
                        sums[act.ActionId] = act.AxisValue;
                    }
                }

                // Clear managed movement/scroll axes before reapplying active timed sums.
                int[] managedAxes = new int[] { 0, 1, 49 };
                for (int i = 0; i < managedAxes.Length; i++)
                {
                    int aid = managedAxes[i];
                    float val;
                    if (sums.TryGetValue(aid, out val) && Mathf.Abs(val) > 0.0001f)
                    {
                        _axisOverrides[aid] = Mathf.Clamp(val, -1f, 1f);
                    }
                    else
                    {
                        _axisOverrides.Remove(aid);
                    }
                }
            }
        }

        private static void TickMouseLookLocked(float now)
        {
            if (!_lookActive)
            {
                return;
            }

            float dt = now - _lookLastRealTime;
            if (dt < 0f) dt = 0f;
            _lookLastRealTime = now;

            float remainingTime = _lookEndRealTime - now;
            float frac;
            if (remainingTime <= 0.001f)
            {
                frac = 1f;
            }
            else
            {
                float denom = dt + remainingTime;
                frac = denom > 0.0001f ? Mathf.Clamp01(dt / denom) : 1f;
                if (frac <= 0f)
                {
                    frac = Mathf.Clamp01(0.016f / denom);
                }
            }

            float stepX = _lookRemainingDx * frac;
            float stepY = _lookRemainingDy * frac;

            // MouseLook.Update() ignores any axis sample with |val| > 100f; clamp safely to [-90, 90].
            if (stepX > 90f) stepX = 90f;
            if (stepX < -90f) stepX = -90f;
            if (stepY > 90f) stepY = 90f;
            if (stepY < -90f) stepY = -90f;

            _lookRemainingDx -= stepX;
            _lookRemainingDy -= stepY;

            if (float.IsNaN(stepX) || float.IsInfinity(stepX)) stepX = 0f;
            if (float.IsNaN(stepY) || float.IsInfinity(stepY)) stepY = 0f;

            if (Mathf.Abs(stepX) > 0.0001f)
            {
                _axisOverrides[2] = stepX;
            }
            else
            {
                _axisOverrides.Remove(2);
            }

            if (Mathf.Abs(stepY) > 0.0001f)
            {
                _axisOverrides[3] = stepY;
            }
            else
            {
                _axisOverrides.Remove(3);
            }

            _syntheticMouseActiveUntil = now + 0.5f;

            if (remainingTime <= 0.001f || (Mathf.Abs(_lookRemainingDx) < 0.001f && Mathf.Abs(_lookRemainingDy) < 0.001f))
            {
                _lookRemainingDx = 0f;
                _lookRemainingDy = 0f;
                _lookActive = false;
                _axisOverrides.Remove(2);
                _axisOverrides.Remove(3);
            }
        }

        private static void TickMouseClickStateLocked(float now)
        {
            if (_mouseClickStage == 1)
            {
                // Advance to pressed edge on the frame after positioning cursor so hover raycast updates first.
                _mouseClickStage = 2;
                _mouseClickDownEndTime = now + 0.05f;
            }
            else if (_mouseClickStage == 2)
            {
                // Down edge lasts exactly one frame, matching Input.GetMouseButtonDown.
                _mouseClickStage = 3;
            }
            else if (_mouseClickStage == 3)
            {
                if (now >= _mouseClickDownEndTime)
                {
                    _mouseClickStage = 4;
                }
            }
            else if (_mouseClickStage == 4)
            {
                // Up edge lasts exactly one frame, matching Input.GetMouseButtonUp.
                _mouseClickStage = 0;
                _mouseClickButton = -1;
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
                _timedActions.Clear();
                _pendingSynthKeys.Clear();
                _activeSynthKeys.Clear();
                _consumedSynthKeys.Clear();
                _lookRemainingDx = 0f;
                _lookRemainingDy = 0f;
                _lookActive = false;
                _mouseClickStage = 0;
                _mouseClickButton = -1;
            }
            CoopOverlayUI.ClearSyntheticActions();
        }

        /// <summary>
        /// Converts 800x450 top-left screenshot coords to Unity top-left GUI coords
        /// and bottom-left screen coords (matching RInput.mousePosition).
        /// </summary>
        public static void SetSyntheticCursorFrom800x450(float x800, float y450)
        {
            if (CoopConfig.BridgePort <= 0)
            {
                return;
            }
            float sw = Mathf.Max(1f, (float)Screen.width);
            float sh = Mathf.Max(1f, (float)Screen.height);
            float gx = Mathf.Clamp((x800 / 800f) * sw, 0f, sw);
            float gy = Mathf.Clamp((y450 / 450f) * sh, 0f, sh);
            float sx = gx;
            float sy = sh - gy;

            _hasSyntheticCursor = true;
            _syntheticGuiPos = new Vector2(gx, gy);
            _syntheticScreenPos = new Vector2(sx, sy);
            _syntheticMouseActiveUntil = Time.realtimeSinceStartup + 5.0f;

            try
            {
                RInput.mousePosition = _syntheticScreenPos;
            }
            catch
            {
            }
        }

        /// <summary>
        /// Queues pure human-controls input (strictly gated on CoopConfig.BridgePort > 0).
        /// Never sleeps on the main thread; holds/deltas expire on Time.realtimeSinceStartup.
        /// </summary>
        public static Dictionary<string, object> QueueHumanInput(
            List<string> keys,
            bool hasLook,
            float mouseDx,
            float mouseDy,
            bool hasMove,
            float moveX,
            float moveY,
            bool hasClick,
            float clickX,
            float clickY,
            string button,
            string typeText,
            int durationMs)
        {
            if (CoopConfig.BridgePort <= 0)
            {
                throw new InvalidOperationException("input.human is only available when CoopConfig.BridgePort > 0");
            }

            if (durationMs < 50) durationMs = 50;
            if (durationMs > 2000) durationMs = 2000;
            float durationSec = durationMs / 1000f;
            float now = Time.realtimeSinceStartup;
            float endTime = now + durationSec;

            List<string> queuedKeys = new List<string>();
            List<string> ignoredKeys = new List<string>();
            bool isRightBtn = string.Equals(button, "right", StringComparison.OrdinalIgnoreCase);
            bool overlayOpen = CoopOverlayUI.IsCapturingInput;
            RInput.Mode mode = RInput.Mode.Play;
            try
            {
                mode = RInput.mode;
            }
            catch
            {
            }

            if (hasMove)
            {
                SetSyntheticCursorFrom800x450(moveX, moveY);
            }

            if (hasClick)
            {
                SetSyntheticCursorFrom800x450(clickX, clickY);
                if (overlayOpen)
                {
                    // Route strictly to live IMGUI overlay rects so clicks never leak behind F8/chat.
                    CoopOverlayUI.QueueSyntheticClick(_syntheticGuiPos.x, _syntheticGuiPos.y, isRightBtn ? 1 : 0);
                }
                else
                {
                    lock (_inputLock)
                    {
                        _mouseClickButton = isRightBtn ? 1 : 0;
                        _mouseClickStage = 1;
                    }
                    // When in 3D play mode, also emit the real RInput interact/examine action.
                    if (mode == RInput.Mode.Play)
                    {
                        QueuePulse(isRightBtn ? 53 : 4);
                    }
                }
            }

            if (hasLook && !overlayOpen)
            {
                if (float.IsNaN(mouseDx) || float.IsInfinity(mouseDx)) mouseDx = 0f;
                if (float.IsNaN(mouseDy) || float.IsInfinity(mouseDy)) mouseDy = 0f;
                lock (_inputLock)
                {
                    _lookRemainingDx += mouseDx;
                    _lookRemainingDy += mouseDy;
                    _lookLastRealTime = now;
                    _lookEndRealTime = endTime;
                    _lookActive = true;
                    _syntheticMouseActiveUntil = endTime + 0.5f;
                }
            }

            if (!string.IsNullOrEmpty(typeText))
            {
                CoopOverlayUI.QueueSyntheticTypeText(typeText);
            }

            if (keys != null)
            {
                for (int i = 0; i < keys.Count; i++)
                {
                    string rawKey = keys[i];
                    if (string.IsNullOrEmpty(rawKey))
                    {
                        continue;
                    }
                    string k = rawKey.Trim().ToLowerInvariant();
                    bool handled = ApplyHumanKey(k, endTime, mode, overlayOpen);
                    if (handled)
                    {
                        queuedKeys.Add(rawKey.Trim());
                    }
                    else
                    {
                        ignoredKeys.Add(rawKey.Trim());
                    }
                }
            }

            Dictionary<string, object> res = new Dictionary<string, object>();
            res["durationMs"] = durationMs;
            res["overlayCapturing"] = overlayOpen;
            res["mode"] = mode.ToString();
            List<object> qkObj = new List<object>();
            for (int i = 0; i < queuedKeys.Count; i++) qkObj.Add(queuedKeys[i]);
            res["queuedKeys"] = qkObj;
            if (ignoredKeys.Count > 0)
            {
                List<object> igObj = new List<object>();
                for (int i = 0; i < ignoredKeys.Count; i++) igObj.Add(ignoredKeys[i]);
                res["ignoredKeys"] = igObj;
            }
            if (hasClick)
            {
                res["clicked"] = true;
                res["clickTarget"] = overlayOpen ? "overlay" : "game";
                res["cursorX"] = Math.Round(_syntheticGuiPos.x, 1);
                res["cursorY"] = Math.Round(_syntheticGuiPos.y, 1);
                res["button"] = isRightBtn ? "right" : "left";
            }
            else if (hasMove)
            {
                res["cursorX"] = Math.Round(_syntheticGuiPos.x, 1);
                res["cursorY"] = Math.Round(_syntheticGuiPos.y, 1);
            }
            if (hasLook && !overlayOpen)
            {
                res["mouseDx"] = Math.Round(mouseDx, 2);
                res["mouseDy"] = Math.Round(mouseDy, 2);
            }
            if (!string.IsNullOrEmpty(typeText))
            {
                res["typedLen"] = typeText.Length;
            }
            return res;
        }

        private static bool ApplyHumanKey(string k, float endTime, RInput.Mode mode, bool overlayOpen)
        {
            // Overlay & hotkey keys always go through the exact same path as real Input.GetKeyDown.
            if (k == "f8")
            {
                QueueSyntheticKeyDown(KeyCode.F8);
                return true;
            }
            if (k == "f9")
            {
                QueueSyntheticKeyDown(KeyCode.F9);
                return true;
            }
            if (k == "f" || k == "r3")
            {
                if (overlayOpen)
                {
                    if (k == "f") CoopOverlayUI.QueueSyntheticTypeText("f");
                }
                else
                {
                    QueueSyntheticKeyDown(KeyCode.F);
                }
                return true;
            }
            if (k == "l3")
            {
                if (!overlayOpen)
                {
                    QueueSyntheticKeyDown(KeyCode.G);
                }
                return true;
            }
            if (k == "t")
            {
                if (overlayOpen)
                {
                    CoopOverlayUI.QueueSyntheticTypeText("t");
                }
                else
                {
                    QueueSyntheticKeyDown(KeyCode.T);
                }
                return true;
            }
            if (k == "g")
            {
                if (overlayOpen)
                {
                    CoopOverlayUI.QueueSyntheticTypeText("g");
                }
                else
                {
                    QueueSyntheticKeyDown(KeyCode.G);
                }
                return true;
            }

            if (k == "escape" || k == "esc")
            {
                if (overlayOpen)
                {
                    CoopOverlayUI.QueueSyntheticKey(KeyCode.Escape);
                }
                else
                {
                    // Verified from Game.cs:157 (27 = Pause) and ProfilesMenu.cs:66 / SettingsMenu.cs:126 / Book.cs:334 (10 = Back/Cancel).
                    QueuePulse(27);
                    if (mode == RInput.Mode.Ui)
                    {
                        QueuePulse(10);
                    }
                }
                return true;
            }

            if (k == "enter" || k == "return")
            {
                if (overlayOpen)
                {
                    CoopOverlayUI.QueueSyntheticKey(KeyCode.Return);
                }
                else
                {
                    // Verified from Intro.cs:61 / FolioNav.cs:88 / ListPanel.cs:289 / Book.cs:432 (17 = UI Confirm/Advance).
                    QueuePulse(17);
                }
                return true;
            }

            if (k == "backspace")
            {
                if (overlayOpen)
                {
                    CoopOverlayUI.QueueSyntheticKey(KeyCode.Backspace);
                }
                else
                {
                    // Verified from Book.cs:334 / ProfilesMenu.cs:66 (10 = Back/Cancel).
                    QueuePulse(10);
                }
                return true;
            }

            // When overlay is capturing input, never leak gameplay keys to RInput!
            if (overlayOpen)
            {
                if (k == "tab")
                {
                    // Tab while typing in overlay must not open the Book.
                    return true;
                }
                if (k == "space")
                {
                    CoopOverlayUI.QueueSyntheticTypeText(" ");
                    return true;
                }
                if (k.Length == 1)
                {
                    CoopOverlayUI.QueueSyntheticTypeText(k);
                    return true;
                }
                return false;
            }

            // Movement axes (W/S -> axis 1, A/D -> axis 0).
            if (k == "w")
            {
                QueueTimedAxis(1, 1f, endTime);
                return true;
            }
            if (k == "s")
            {
                QueueTimedAxis(1, -1f, endTime);
                return true;
            }
            if (k == "a")
            {
                QueueTimedAxis(0, -1f, endTime);
                return true;
            }
            if (k == "d")
            {
                QueueTimedAxis(0, 1f, endTime);
                return true;
            }

            // Primary Interact / Watch / Skip Dialog.
            if (k == "e")
            {
                QueueTimedButton(4, endTime);
                return true;
            }

            if (k == "leftclick" || k == "mouse0")
            {
                if (mode == RInput.Mode.Ui)
                {
                    // Verified from FolioNav.cs:88 (17 = UI Confirm/Advance).
                    QueuePulse(17);
                }
                else
                {
                    QueueTimedButton(4, endTime);
                }
                lock (_inputLock)
                {
                    _mouseClickButton = 0;
                    _mouseClickStage = 1;
                }
                _syntheticMouseActiveUntil = endTime + 0.5f;
                return true;
            }

            if (k == "rightclick" || k == "mouse1")
            {
                if (mode == RInput.Mode.Ui)
                {
                    // Verified from Book.cs:334 / FolioNav.cs:88 / ListPanel.cs:289 (10 = Back, 44 = Mouse Back).
                    QueuePulse(10);
                    QueuePulse(44);
                }
                else
                {
                    QueueTimedButton(53, endTime);
                }
                lock (_inputLock)
                {
                    _mouseClickButton = 1;
                    _mouseClickStage = 1;
                }
                _syntheticMouseActiveUntil = endTime + 0.5f;
                return true;
            }

            if (k == "tab")
            {
                QueuePulse(28);
                return true;
            }

            if (k == "space")
            {
                if (mode == RInput.Mode.Ui)
                {
                    QueuePulse(17);
                }
                else
                {
                    QueueTimedButton(4, endTime);
                }
                return true;
            }

            // Book Prev / Next / Scroll.
            if (k == "q" || k == "pageup" || k == "left")
            {
                QueueTimedButton(21, endTime);
                return true;
            }
            if (k == "pagedown" || k == "right")
            {
                QueueTimedButton(22, endTime);
                return true;
            }
            if (k == "up")
            {
                QueueTimedButton(51, endTime);
                return true;
            }
            if (k == "down")
            {
                QueueTimedButton(52, endTime);
                return true;
            }
            if (k == "scrollup")
            {
                QueueTimedAxis(49, 1f, endTime);
                return true;
            }
            if (k == "scrolldown")
            {
                QueueTimedAxis(49, -1f, endTime);
                return true;
            }

            return false;
        }

        private static void QueueTimedButton(int actionId, float endTime)
        {
            lock (_inputLock)
            {
                TimedAction act = new TimedAction();
                act.ActionId = actionId;
                act.EndRealTime = endTime;
                act.IsAxis = false;
                _timedActions.Add(act);
                if (_heldButtons.Add(actionId))
                {
                    _pendingDown.Add(actionId);
                }
            }
        }

        private static void QueueTimedAxis(int actionId, float value, float endTime)
        {
            lock (_inputLock)
            {
                TimedAction act = new TimedAction();
                act.ActionId = actionId;
                act.EndRealTime = endTime;
                act.IsAxis = true;
                act.AxisValue = value;
                _timedActions.Add(act);

                // Apply immediately for the current frame.
                float sum = 0f;
                for (int i = 0; i < _timedActions.Count; i++)
                {
                    TimedAction existing = _timedActions[i];
                    if (existing.IsAxis && existing.ActionId == actionId)
                    {
                        sum += existing.AxisValue;
                    }
                }
                if (Mathf.Abs(sum) < 0.0001f)
                {
                    _axisOverrides.Remove(actionId);
                }
                else
                {
                    _axisOverrides[actionId] = Mathf.Clamp(sum, -1f, 1f);
                }
            }
        }

        private static void ResolveMouseLookFields()
        {
            if (_mouseLookFieldsResolved)
            {
                return;
            }
            _mouseLookFieldsResolved = true;
            try
            {
                _fiSmootherX = typeof(MouseLook).GetField("smootherX", BindingFlags.Instance | BindingFlags.NonPublic);
                _fiSmootherY = typeof(MouseLook).GetField("smootherY", BindingFlags.Instance | BindingFlags.NonPublic);
                Type smootherType = typeof(MouseLook).GetNestedType("Smoother", BindingFlags.NonPublic);
                if (smootherType != null)
                {
                    _fiSmootherCount = smootherType.GetField("count", BindingFlags.Instance | BindingFlags.NonPublic);
                    _fiSmootherNextAddIndex = smootherType.GetField("nextAddIndex", BindingFlags.Instance | BindingFlags.NonPublic);
                    _fiSmootherVals = smootherType.GetField("vals", BindingFlags.Instance | BindingFlags.NonPublic);
                }
            }
            catch
            {
            }
        }

        private static void SanitizeSmoother(object smoother)
        {
            if (smoother == null || _fiSmootherCount == null || _fiSmootherNextAddIndex == null)
            {
                return;
            }
            int count = (int)_fiSmootherCount.GetValue(smoother);
            int nextIdx = (int)_fiSmootherNextAddIndex.GetValue(smoother);
            if (count <= 0)
            {
                // Obra Dinn's Smoother.Zero() sets count=0 without resetting nextAddIndex=0,
                // which causes stale samples or 0/0=NaN on average.
                if (nextIdx != 0)
                {
                    _fiSmootherNextAddIndex.SetValue(smoother, 0);
                }
                if (_fiSmootherVals != null)
                {
                    List<float> vals = _fiSmootherVals.GetValue(smoother) as List<float>;
                    if (vals != null)
                    {
                        for (int i = 0; i < vals.Count; i++)
                        {
                            vals[i] = 0f;
                        }
                    }
                }
            }
            else if (_fiSmootherVals != null)
            {
                List<float> vals = _fiSmootherVals.GetValue(smoother) as List<float>;
                if (vals != null)
                {
                    for (int i = 0; i < vals.Count; i++)
                    {
                        if (float.IsNaN(vals[i]) || float.IsInfinity(vals[i]))
                        {
                            vals[i] = 0f;
                        }
                    }
                }
            }
        }

        private static bool ShouldApplyDefaultResolution()
        {
            return !CoopConfig.IsTestMode && !CoopConfig.HasResOverride && CoopConfig.DefaultWidth > 0 && CoopConfig.DefaultHeight > 0;
        }

        private static void ApplyDefaultResolution()
        {
            int w = CoopConfig.DefaultWidth;
            int h = CoopConfig.DefaultHeight;
            int bestRefresh = 0;
            try
            {
                UnityEngine.Resolution[] all = Screen.resolutions;
                if (all != null && all.Length > 0)
                {
                    int maxW = 0;
                    int maxH = 0;
                    for (int i = 0; i < all.Length; i++)
                    {
                        if (all[i].width > maxW || (all[i].width == maxW && all[i].height > maxH))
                        {
                            maxW = all[i].width;
                            maxH = all[i].height;
                        }
                    }
                    if (maxW > 0 && maxH > 0 && (w > maxW || h > maxH))
                    {
                        w = maxW;
                        h = maxH;
                    }
                    for (int i = 0; i < all.Length; i++)
                    {
                        if (all[i].width == w && all[i].height == h && all[i].refreshRate > bestRefresh)
                        {
                            bestRefresh = all[i].refreshRate;
                        }
                    }
                }
            }
            catch
            {
            }
            bool full = Screen.fullScreen;
            Screen.SetResolution(w, h, full, bestRefresh);
            Plugin.LogInfo(string.Format("Resolution configured: {0}x{1}@{2}Hz {3}", w, h, bestRefresh > 0 ? bestRefresh.ToString() : "default", full ? "fullscreen" : "windowed"));
            ApplyFrameRateFromCommandLine();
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

        public static void ApplyFrameRateFromCommandLine()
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
            else if (CoopConfig.UncapFrameRate && !CoopConfig.IsTestMode)
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = -1;
            }
            else
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = 60;
            }
            Plugin.LogInfo(string.Format("Frame rate configured: targetFrameRate={0}, vSyncCount={1}",
                Application.targetFrameRate, QualitySettings.vSyncCount));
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
                if (CoopConfig.HasResOverride)
                {
                    ApplyConfiguredResolution();
                    return false;
                }
                if (ShouldApplyDefaultResolution())
                {
                    ApplyDefaultResolution();
                    return false;
                }
                return true;
            }

            private static void Postfix()
            {
                if (!CoopConfig.HasResOverride && !ShouldApplyDefaultResolution())
                {
                    ApplyFrameRateFromCommandLine();
                }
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

        [HarmonyPatch(typeof(RInput), "get_mouseIsActive")]
        private static class PatchRInputMouseIsActive
        {
            private static void Postfix(ref bool __result)
            {
                if (!__result && IsSyntheticMouseActive)
                {
                    __result = true;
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
                if (IsGameInputSuppressed)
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

        [HarmonyPatch(typeof(RInput), "GetAxisAsButton", new Type[] { typeof(int) })]
        private static class PatchRInputGetAxisAsButton
        {
            private static void Postfix(int actionIndex, ref bool __result)
            {
                if (IsGameInputSuppressed)
                {
                    __result = false;
                }
            }
        }

        [HarmonyPatch(typeof(RInput), "GetButton", new Type[] { typeof(int) })]
        private static class PatchRInputGetButton
        {
            private static void Postfix(int actionIndex, ref bool __result)
            {
                if (IsGameInputSuppressed)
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

        [HarmonyPatch(typeof(RInput), "GetButtonRepeating", new Type[] { typeof(int) })]
        private static class PatchRInputGetButtonRepeating
        {
            private static void Postfix(int actionIndex, ref bool __result)
            {
                if (IsGameInputSuppressed)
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
                    if (_activeDown.Contains(actionIndex) || _heldButtons.Contains(actionIndex))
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
                if (IsGameInputSuppressed)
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
                if (IsGameInputSuppressed)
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
                if (IsGameInputSuppressed)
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

        [HarmonyPatch(typeof(RInput), "get_anyButton")]
        private static class PatchRInputAnyButton
        {
            private static void Postfix(ref bool __result)
            {
                if (IsGameInputSuppressed)
                {
                    __result = false;
                }
            }
        }

        [HarmonyPatch(typeof(MouseLook), "Update")]
        private static class PatchMouseLookUpdate
        {
            private static void Prefix(MouseLook __instance)
            {
                if (__instance == null)
                {
                    return;
                }
                ResolveMouseLookFields();
                try
                {
                    if (_fiSmootherX != null)
                    {
                        SanitizeSmoother(_fiSmootherX.GetValue(__instance));
                    }
                    if (_fiSmootherY != null)
                    {
                        SanitizeSmoother(_fiSmootherY.GetValue(__instance));
                    }
                    if (float.IsNaN(__instance.rotationY) || float.IsInfinity(__instance.rotationY))
                    {
                        __instance.rotationY = 0f;
                    }
                }
                catch
                {
                }
            }

            private static void Postfix(MouseLook __instance)
            {
                if (__instance == null)
                {
                    return;
                }
                if (float.IsNaN(__instance.rotationY) || float.IsInfinity(__instance.rotationY))
                {
                    __instance.rotationY = 0f;
                }
                Vector3 e = __instance.transform.localEulerAngles;
                if (float.IsNaN(e.x) || float.IsNaN(e.y) || float.IsNaN(e.z) ||
                    float.IsInfinity(e.x) || float.IsInfinity(e.y) || float.IsInfinity(e.z))
                {
                    __instance.transform.localEulerAngles = new Vector3(
                        (float.IsNaN(e.x) || float.IsInfinity(e.x)) ? 0f : e.x,
                        (float.IsNaN(e.y) || float.IsInfinity(e.y)) ? 0f : e.y,
                        0f);
                }
            }
        }

        [HarmonyPatch(typeof(CustomPointerInputModule), "StateForMouseButton", new Type[] { typeof(int) })]
        private static class PatchCustomPointerStateForMouseButton
        {
            private static void Postfix(int buttonId, ref UnityEngine.EventSystems.PointerEventData.FramePressState __result)
            {
                if (CoopConfig.BridgePort <= 0 || IsGameInputSuppressed)
                {
                    return;
                }
                if (buttonId != _mouseClickButton)
                {
                    return;
                }
                if (_mouseClickStage == 2 && __result == UnityEngine.EventSystems.PointerEventData.FramePressState.NotChanged)
                {
                    __result = UnityEngine.EventSystems.PointerEventData.FramePressState.Pressed;
                }
                else if (_mouseClickStage == 4 && __result == UnityEngine.EventSystems.PointerEventData.FramePressState.NotChanged)
                {
                    __result = UnityEngine.EventSystems.PointerEventData.FramePressState.Released;
                }
            }
        }
    }
}
