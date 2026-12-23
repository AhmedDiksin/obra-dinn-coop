using System;
using System.Collections.Generic;
using ObraDinnCoop.Net;
using ObraDinnCoop.Steam;
using ObraDinnCoop.Sync;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace ObraDinnCoop.UI
{
    /// <summary>
    /// Monochrome IMGUI overlay styled to match Obra Dinn's 1-bit palette.
    /// F8 toggles Co-op Panel; T quick-opens chat focus when connected.
    /// All toast fades run strictly on Time.realtimeSinceStartup.
    /// </summary>
    public static class CoopOverlayUI
    {
        private const float ToastDurationSeconds = 5.0f;
        private const float ToastFadeSeconds = 1.0f;
        private const int MaxVisibleToasts = 5;

        private sealed class ToastEntry
        {
            public string Text;
            public float CreatedRealTime;
        }

        private sealed class SyntheticClick
        {
            public float GuiX;
            public float GuiY;
            public int Button;
        }

        private static bool _initialized;
        private static bool _panelOpen;
        private static bool _chatOpen;
        private static bool _showHudPill = true;
        private static bool _focusChatNextGui;
        private static bool _ignoreNextOpeningChar;
        private static string _syntheticFocusedField = string.Empty;
        private static string _pendingFocusControl = string.Empty;

        // Live IMGUI rects updated every OnGUI pass for exact pixel hit-testing.
        private static Rect _rectPanel;
        private static Rect _rectNickField;
        private static Rect _rectHostPortField;
        private static Rect _rectHostBtn;
        private static Rect _rectJoinIpField;
        private static Rect _rectJoinPortField;
        private static Rect _rectJoinBtn;
        private static Rect _rectDisconnectBtn;
        private static Rect _rectResyncBtn;
        private static Rect _rectHudToggleBtn;
        private static Rect _rectFollowBookBtn;
        private static Rect _rectPanelChatField;
        private static Rect _rectPanelSendBtn;
        private static Rect _rectQuickChatBar;
        private static Rect _rectQuickChatField;
        private static Rect _rectQuickChatSendBtn;
        private static Rect _lastHudStatusRect;

        private struct SteamButtonHit
        {
            public Rect Area;
            public Action Action;
        }

        // Steam buttons drawn this pass, so synthetic clicks can reach a list of varying length.
        private static readonly List<SteamButtonHit> _steamButtons = new List<SteamButtonHit>();
        private static Vector2 _friendsScroll = Vector2.zero;

        private static readonly object _synthLock = new object();
        private static readonly Queue<SyntheticClick> _pendingClicks = new Queue<SyntheticClick>();
        private static readonly Queue<string> _pendingTypeText = new Queue<string>();
        private static readonly Queue<KeyCode> _pendingSynthKeys = new Queue<KeyCode>();

        private static string _hostPortText = "27777";
        private static string _joinIpText = "127.0.0.1";
        private static string _joinPortText = "27777";
        private static string _nickText = CoopConfig.DefaultNick;
        private static string _chatDraft = string.Empty;
        private static Vector2 _chatScroll = Vector2.zero;

        private static readonly List<ToastEntry> _toasts = new List<ToastEntry>();

        // Cached monochrome 1-bit palette swatches and styles
        private static readonly Color ColBg = new Color(0.07f, 0.07f, 0.06f, 0.94f);
        private static readonly Color ColPillBg = new Color(0.07f, 0.07f, 0.06f, 0.86f);
        private static readonly Color ColCream = new Color(0.92f, 0.91f, 0.84f, 1.0f);
        private static readonly Color ColMuted = new Color(0.66f, 0.65f, 0.58f, 1.0f);
        private static readonly Color ColInputBg = new Color(0.14f, 0.14f, 0.12f, 1.0f);
        private static readonly Color ColBtnBg = new Color(0.16f, 0.16f, 0.14f, 1.0f);
        private static readonly Color ColBtnHover = new Color(0.92f, 0.91f, 0.84f, 1.0f);

        private static Texture2D _texBg;
        private static Texture2D _texPillBg;
        private static Texture2D _texCream;
        private static Texture2D _texInputBg;
        private static Texture2D _texBtnBg;
        private static Texture2D _texBtnHover;

        private static GUIStyle _stylePanel;
        private static GUIStyle _styleLabel;
        private static GUIStyle _styleLabelBold;
        private static GUIStyle _styleLabelMuted;
        private static GUIStyle _styleButton;
        private static GUIStyle _styleField;
        private static GUIStyle _stylePill;
        private static GUIStyle _styleWorldTag;
        private static GUIStyle _styleToast;
        private static bool _stylesBuilt;

        public static bool IsCapturingInput
        {
            get { return _panelOpen || _chatOpen; }
        }

        public static void QueueSyntheticClick(float guiX, float guiY, int button)
        {
            if (CoopConfig.BridgePort <= 0)
            {
                return;
            }
            lock (_synthLock)
            {
                SyntheticClick c = new SyntheticClick();
                c.GuiX = guiX;
                c.GuiY = guiY;
                c.Button = button;
                _pendingClicks.Enqueue(c);
            }
        }

        public static void QueueSyntheticTypeText(string text)
        {
            if (CoopConfig.BridgePort <= 0 || string.IsNullOrEmpty(text))
            {
                return;
            }
            lock (_synthLock)
            {
                _pendingTypeText.Enqueue(text);
            }
        }

        public static void QueueSyntheticKey(KeyCode key)
        {
            if (CoopConfig.BridgePort <= 0)
            {
                return;
            }
            lock (_synthLock)
            {
                _pendingSynthKeys.Enqueue(key);
            }
        }

        public static void ClearSyntheticActions()
        {
            lock (_synthLock)
            {
                _pendingClicks.Clear();
                _pendingTypeText.Clear();
                _pendingSynthKeys.Clear();
            }
        }

        public static void Initialize()
        {
            if (_initialized)
            {
                return;
            }
            _initialized = true;
            _nickText = string.IsNullOrEmpty(CoopConfig.Nick) ? CoopConfig.DefaultNick : CoopConfig.Nick;

            SessionManager.OnPeerConnected += HandlePeerConnected;
            SessionManager.OnPeerDisconnected += HandlePeerDisconnected;
            SessionManager.OnChatReceived += HandleChatReceived;
            PlayerSync.OnToast += AddToast;
            WorldSync.OnToast += AddToast;
            BookSync.OnToast += AddToast;
            MemorySync.OnToast += AddToast;
            SteamService.OnReady += HandleSteamReady;
            SteamService.OnInviteReceived += HandleSteamInvite;
            SteamService.OnLobbyHosted += HandleSteamHosted;
            SteamService.OnLobbyFailed += AddToast;
        }

        public static void Shutdown()
        {
            if (!_initialized)
            {
                return;
            }
            _initialized = false;

            SessionManager.OnPeerConnected -= HandlePeerConnected;
            SessionManager.OnPeerDisconnected -= HandlePeerDisconnected;
            SessionManager.OnChatReceived -= HandleChatReceived;
            PlayerSync.OnToast -= AddToast;
            WorldSync.OnToast -= AddToast;
            BookSync.OnToast -= AddToast;
            MemorySync.OnToast -= AddToast;
            SteamService.OnReady -= HandleSteamReady;
            SteamService.OnInviteReceived -= HandleSteamInvite;
            SteamService.OnLobbyHosted -= HandleSteamHosted;
            SteamService.OnLobbyFailed -= AddToast;

            _panelOpen = false;
            _chatOpen = false;
            _syntheticFocusedField = string.Empty;
            _pendingFocusControl = string.Empty;
            ClearSyntheticActions();
            FocusAndInput.UnlockCursor = false;
            FocusAndInput.SuppressGameInput = false;

            DestroyTextures();
            _stylesBuilt = false;
        }

        public static void AddToast(string msg)
        {
            if (string.IsNullOrEmpty(msg))
            {
                return;
            }
            ToastEntry entry = new ToastEntry();
            entry.Text = msg;
            entry.CreatedRealTime = Time.realtimeSinceStartup;
            _toasts.Add(entry);
            while (_toasts.Count > MaxVisibleToasts * 2)
            {
                _toasts.RemoveAt(0);
            }
            try
            {
                FlightRecorder.Record("ui.toast", new Dictionary<string, object> { { "text", msg } });
            }
            catch
            {
            }
        }

        public static void Tick()
        {
            if (!_initialized)
            {
                return;
            }

            // Toggle main Co-op panel on F8 (physical or synthetic bridge keypress).
            if (Input.GetKeyDown(KeyCode.F8) || FocusAndInput.ConsumeSyntheticKeyDown(KeyCode.F8))
            {
                _panelOpen = !_panelOpen;
                if (_panelOpen)
                {
                    _nickText = string.IsNullOrEmpty(CoopConfig.Nick) ? CoopConfig.DefaultNick : CoopConfig.Nick;
                    _syntheticFocusedField = "panelChat";
                    _pendingFocusControl = "ObraDinnCoop_PanelChat";
                }
                else
                {
                    _chatOpen = false;
                    _syntheticFocusedField = string.Empty;
                    FocusAndInput.BlockGameInputForOneFrame();
                }
                FocusAndInput.UnlockCursor = _panelOpen || _chatOpen;
            }

            // Toggle top-right CO-OP status pill with F9.
            if (Input.GetKeyDown(KeyCode.F9) || FocusAndInput.ConsumeSyntheticKeyDown(KeyCode.F9))
            {
                _showHudPill = !_showHudPill;
            }

            // Quick-open chat input with T when connected and not already typing.
            if ((Input.GetKeyDown(KeyCode.T) || FocusAndInput.ConsumeSyntheticKeyDown(KeyCode.T)) &&
                SessionManager.IsConnected && !IsCapturingInput)
            {
                _chatOpen = true;
                _focusChatNextGui = true;
                _ignoreNextOpeningChar = true;
                _syntheticFocusedField = "quickChat";
                FocusAndInput.UnlockCursor = true;
            }

            // Keep UnlockCursor and input suppression synchronized with overlay state.
            FocusAndInput.UnlockCursor = _panelOpen || _chatOpen;
            FocusAndInput.SuppressGameInput = IsCapturingInput;

            // Prune expired toasts using unscaled real time.
            float now = Time.realtimeSinceStartup;
            for (int i = _toasts.Count - 1; i >= 0; i--)
            {
                if (now - _toasts[i].CreatedRealTime >= ToastDurationSeconds)
                {
                    _toasts.RemoveAt(i);
                }
            }
        }

        public static void OnGUI()
        {
            if (!_initialized)
            {
                return;
            }

            EnsureStyles();

            bool bookOpen = IsBookOpen();
            string statusText = null;
            if (SessionManager.IsConnected && _showHudPill)
            {
                _lastHudStatusRect = ComputeStatusPillRect(out statusText);
            }
            else
            {
                _lastHudStatusRect = new Rect(0f, 0f, 0f, 0f);
            }

            // World-to-screen partner & ping labels (hidden inside the logbook overlay).
            if (!bookOpen && !RemotePlayerPuppet.IsNonPlayScene(GetActiveSceneName()))
            {
                DrawWorldLabels();
            }

            // Optional lightweight spoiler-free badge showing which page partner has open.
            if (bookOpen && SessionManager.IsConnected && !string.IsNullOrEmpty(BookSync.PartnerPageLabel))
            {
                string followTag = BookSync.FollowPartnerPage ? " [FOLLOW]" : string.Empty;
                string badge = "Partner: " + BookSync.PartnerPageLabel + followTag;
                Vector2 bsz = _stylePill.CalcSize(new GUIContent(badge));
                float bw = bsz.x + 16f;
                float bh = 22f;
                Rect br = new Rect(Screen.width - bw - 12f, Screen.height - bh - 12f, bw, bh);
                DrawBorderedBox(br, _texPillBg, _texCream, 1f);
                GUI.Label(br, badge, _stylePill);
            }

            // Always-light corner status pill when connected (toggleable via F9 or F8 panel).
            if (SessionManager.IsConnected && _showHudPill)
            {
                DrawStatusPill(_lastHudStatusRect, statusText);
            }

            // Fading bottom-left toast stack.
            DrawToasts();

            // Quick chat bar when opened via T without full panel.
            if (_chatOpen && !_panelOpen)
            {
                DrawQuickChatBar();
            }

            // Full F8 Co-op Panel.
            if (_panelOpen)
            {
                DrawCoopPanel();
            }

            // Process queued synthetic overlay actions once per frame on Repaint using live IMGUI rects.
            if (CoopConfig.BridgePort > 0 && Event.current != null && Event.current.type == EventType.Repaint)
            {
                ProcessSyntheticOverlayActions();
            }

            // Draw visible 1-bit crosshair at synthetic cursor position (bridge/test mode only).
            if (CoopConfig.BridgePort > 0 && FocusAndInput.HasSyntheticCursor && (IsCapturingInput || RInput.mode == RInput.Mode.Ui))
            {
                DrawSyntheticCursor(FocusAndInput.SyntheticGuiPosition);
            }
        }

        private static string FormatSceneDisplay(string scene)
        {
            if (string.IsNullOrEmpty(scene))
            {
                return "?";
            }
            if (scene == "Ship" || scene == "Office" || scene == "Title" || scene == "Intro" || scene == "Tally" || scene == "Credits")
            {
                return scene;
            }
            if (scene.StartsWith("d0", StringComparison.Ordinal))
            {
                return "In Memory";
            }
            return "In Game";
        }

        private static Rect ComputeStatusPillRect(out string text)
        {
            string peerNick = string.IsNullOrEmpty(SessionManager.PeerNick) ? "Partner" : SessionManager.PeerNick;
            string pScene = FormatSceneDisplay(RemotePlayerPuppet.CurrentScene);
            string held = PlayerSync.GetHeldStateLabel(RemotePlayerPuppet.CurrentHeldState);
            int rtt = (int)Math.Round(SessionManager.RttMs);

            text = string.Format("CO-OP | {0}: {1} ({2}) | {3} ms", peerNick, pScene, held, rtt);
            Vector2 size = _stylePill.CalcSize(new GUIContent(text));
            float w = size.x + 18f;
            float h = 24f;
            return new Rect(Screen.width - w - 12f, 12f, w, h);
        }

        private static bool OverlapsHudStatus(Rect r, float pad)
        {
            if (_lastHudStatusRect.width <= 0f || _lastHudStatusRect.height <= 0f)
            {
                return false;
            }
            Rect expanded = new Rect(
                _lastHudStatusRect.x - pad,
                _lastHudStatusRect.y - pad,
                _lastHudStatusRect.width + pad * 2f,
                _lastHudStatusRect.height + pad * 2f);
            return r.Overlaps(expanded);
        }

        private static void DrawStatusPill(Rect r, string text)
        {
            DrawBorderedBox(r, _texPillBg, _texCream, 1f);
            GUI.Label(r, text, _stylePill);
        }

        private static void DrawWorldLabels()
        {
            Player pl = Player.instance;
            if (pl == null || pl.mainCamera == null)
            {
                return;
            }
            Camera cam = pl.mainCamera;
            _drawnWorldTagRects.Clear();

            if (RemotePlayerPuppet.IsVisible && !RemotePlayerPuppet.IsCulledClose)
            {
                string nick = string.IsNullOrEmpty(SessionManager.PeerNick) ? "Partner" : SessionManager.PeerNick;
                DrawProjectedTag(cam, RemotePlayerPuppet.HeadWorldPosition, "[" + nick + "]", false);
            }

            List<PlayerSync.ActiveCluePing> pings = PlayerSync.GetActivePingsForUI();
            for (int i = 0; i < pings.Count; i++)
            {
                PlayerSync.ActiveCluePing p = pings[i];
                if (p == null) continue;
                DrawPingIndicator(cam, p);
            }
        }

        private static readonly List<Rect> _drawnWorldTagRects = new List<Rect>(8);

        private static void DrawProjectedTag(Camera cam, Vector3 worldPos, string text, bool avoidOverlap)
        {
            // Use WorldToViewportPoint (normalized 0..1) scaled to Screen.width/height so
            // labels stay locked to world positions even when Obra Dinn's 1-bit camera renders
            // at an internal resolution different from the display window (e.g. 960x540 -> 1920x1080).
            Vector3 vp = cam.WorldToViewportPoint(worldPos);
            if (vp.z <= 0.1f || vp.z > 49f)
            {
                return;
            }
            if (vp.x < 0f || vp.x > 1f || vp.y < 0f || vp.y > 1f)
            {
                return;
            }
            float spX = vp.x * Screen.width;
            float spY = vp.y * Screen.height;

            Vector2 sz = _styleWorldTag.CalcSize(new GUIContent(text));
            float w = sz.x + 10f;
            float h = sz.y + 4f;
            float guiX = Mathf.Clamp(spX - w * 0.5f, 4f, Screen.width - w - 4f);
            float guiY = Mathf.Clamp((Screen.height - spY) - h, 4f, Screen.height - h - 4f);
            Rect r = new Rect(guiX, guiY, w, h);

            if (avoidOverlap)
            {
                for (int i = 0; i < _drawnWorldTagRects.Count; i++)
                {
                    Rect existing = _drawnWorldTagRects[i];
                    if (r.Overlaps(existing))
                    {
                        r.y = Mathf.Clamp(existing.y - h - 4f, 4f, Screen.height - h - 4f);
                    }
                }
            }

            if (OverlapsHudStatus(r, 4f))
            {
                return;
            }

            DrawBorderedBox(r, _texPillBg, _texCream, 1f);
            GUI.Label(r, text, _styleWorldTag);
            _drawnWorldTagRects.Add(r);
        }

        private static void DrawPingIndicator(Camera cam, PlayerSync.ActiveCluePing p)
        {
            Vector3 worldPos = p.Position + new Vector3(0f, 1.85f, 0f);
            Vector3 vp = cam.WorldToViewportPoint(worldPos);
            Vector3 sp = new Vector3(vp.x * Screen.width, vp.y * Screen.height, vp.z);
            const float margin = 20f;

            bool inFront = sp.z > 0.1f;
            bool inside = inFront
                && sp.x >= margin && sp.x <= (Screen.width - margin)
                && sp.y >= margin && sp.y <= (Screen.height - margin);

            if (inside && sp.z <= 49f)
            {
                DrawProjectedTag(cam, worldPos, "[PING: " + p.Label + "]", true);
                return;
            }

            // Off-screen or behind-camera directional indicator.
            float cx = Screen.width * 0.5f;
            float cy = Screen.height * 0.5f;
            float dx = sp.x - cx;
            float dy = (Screen.height - sp.y) - cy;
            if (sp.z < 0f)
            {
                dx = -dx;
                dy = -dy;
            }
            if (Mathf.Abs(dx) < 0.001f && Mathf.Abs(dy) < 0.001f)
            {
                dy = 1f;
            }

            int distM = Mathf.Max(0, Mathf.RoundToInt(Vector3.Distance(cam.transform.position, p.Position)));
            string baseLabel = string.IsNullOrEmpty(p.Label) ? "Clue" : p.Label;
            float normX = dx / Mathf.Max(1f, cx - margin);
            float normY = dy / Mathf.Max(1f, cy - margin);
            string text;
            if (Mathf.Abs(normX) >= Mathf.Abs(normY))
            {
                text = dx < 0f
                    ? string.Format("\u25C4 {0} ({1}m)", baseLabel, distM)
                    : string.Format("{0} ({1}m) \u25BA", baseLabel, distM);
            }
            else
            {
                text = dy < 0f
                    ? string.Format("\u25B2 {0} ({1}m)", baseLabel, distM)
                    : string.Format("\u25BC {0} ({1}m)", baseLabel, distM);
            }

            Vector2 sz = _styleWorldTag.CalcSize(new GUIContent(text));
            float w = sz.x + 12f;
            float h = sz.y + 6f;
            float minX = 12f + w * 0.5f;
            float maxX = Mathf.Max(minX, Screen.width - 12f - w * 0.5f);
            float minY = 12f + h * 0.5f;
            float maxY = Mathf.Max(minY, Screen.height - 12f - h * 0.5f);
            float halfW = Mathf.Max(1f, (maxX - minX) * 0.5f);
            float halfH = Mathf.Max(1f, (maxY - minY) * 0.5f);

            float sx = Mathf.Abs(dx) > 0.0001f ? halfW / Mathf.Abs(dx) : float.MaxValue;
            float sy = Mathf.Abs(dy) > 0.0001f ? halfH / Mathf.Abs(dy) : float.MaxValue;
            float s = Mathf.Min(sx, sy);

            float centerX = Mathf.Clamp(cx + dx * s, minX, maxX);
            float centerY = Mathf.Clamp(cy + dy * s, minY, maxY);
            Rect r = new Rect(centerX - w * 0.5f, centerY - h * 0.5f, w, h);

            if (OverlapsHudStatus(r, 4f))
            {
                r.y = Mathf.Clamp(_lastHudStatusRect.yMax + 8f, 12f, Mathf.Max(12f, Screen.height - h - 12f));
            }

            DrawBorderedBox(r, _texPillBg, _texCream, 1f);
            GUI.Label(r, text, _styleWorldTag);
        }

        private static void DrawToasts()
        {
            int count = _toasts.Count;
            if (count == 0)
            {
                return;
            }

            float now = Time.realtimeSinceStartup;
            int start = Math.Max(0, count - MaxVisibleToasts);
            int visibleIndex = 0;
            Color prevColor = GUI.color;

            for (int i = count - 1; i >= start; i--)
            {
                ToastEntry t = _toasts[i];
                float age = now - t.CreatedRealTime;
                if (age >= ToastDurationSeconds)
                {
                    continue;
                }
                float alpha = 1f;
                float fadeStart = ToastDurationSeconds - ToastFadeSeconds;
                if (age > fadeStart)
                {
                    alpha = Mathf.Clamp01((ToastDurationSeconds - age) / ToastFadeSeconds);
                }

                GUIContent gc = new GUIContent(t.Text);
                Vector2 sz = _styleToast.CalcSize(gc);
                float w = Mathf.Min(Mathf.Max(180f, sz.x + 18f), Screen.width * 0.55f);
                float h = 24f;
                float y = Screen.height - 16f - h - visibleIndex * (h + 6f);
                if (_chatOpen && !_panelOpen)
                {
                    y -= 42f;
                }
                Rect r = new Rect(14f, y, w, h);

                GUI.color = new Color(1f, 1f, 1f, alpha);
                DrawBorderedBox(r, _texPillBg, _texCream, 1f);
                GUI.Label(new Rect(r.x + 8f, r.y, r.width - 12f, r.height), gc, _styleToast);
                visibleIndex++;
            }

            GUI.color = prevColor;
        }

        private static void DrawQuickChatBar()
        {
            float w = Mathf.Min(420f, Screen.width - 28f);
            float h = 34f;
            Rect r = new Rect(14f, Screen.height - h - 14f, w, h);
            _rectQuickChatBar = r;
            DrawBorderedBox(r, _texBg, _texCream, 1f);

            Event ev = Event.current;
            bool submit = false;
            if (ev != null && ev.type == EventType.KeyDown)
            {
                if (ev.keyCode == KeyCode.Return || ev.keyCode == KeyCode.KeypadEnter)
                {
                    submit = true;
                    ev.Use();
                }
                else if (ev.keyCode == KeyCode.Escape)
                {
                    _chatOpen = false;
                    _syntheticFocusedField = string.Empty;
                    FocusAndInput.UnlockCursor = _panelOpen;
                    FocusAndInput.BlockGameInputForOneFrame();
                    ev.Use();
                    return;
                }
                else if (ev.keyCode == KeyCode.Tab)
                {
                    ev.Use();
                }
                else if (_ignoreNextOpeningChar && (ev.character == 't' || ev.character == 'T' || ev.keyCode == KeyCode.T))
                {
                    _ignoreNextOpeningChar = false;
                    ev.Use();
                }
            }
            if (_ignoreNextOpeningChar && ev != null && ev.type == EventType.Repaint)
            {
                _ignoreNextOpeningChar = false;
            }

            GUI.Label(new Rect(r.x + 8f, r.y + 6f, 44f, 22f), "CHAT:", _styleLabelBold);
            _rectQuickChatField = new Rect(r.x + 54f, r.y + 6f, w - 122f, 22f);
            GUI.SetNextControlName("ObraDinnCoop_QuickChat");
            _chatDraft = GUI.TextField(_rectQuickChatField, _chatDraft, 200, _styleField);

            if (_focusChatNextGui)
            {
                _focusChatNextGui = false;
                GUI.FocusControl("ObraDinnCoop_QuickChat");
                _syntheticFocusedField = "quickChat";
            }

            _rectQuickChatSendBtn = new Rect(r.x + w - 62f, r.y + 6f, 54f, 22f);
            if (GUI.Button(_rectQuickChatSendBtn, "SEND", _styleButton) || submit)
            {
                DoSendChat(true);
            }
        }

        private static void DrawCoopPanel()
        {
            float panelX = Screen.height <= 480 ? 12f : 16f;
            float panelY = Screen.height <= 480 ? 10f : 16f;
            float w = Mathf.Min(360f, Screen.width - panelX * 2f);
            float h = Mathf.Min(SteamService.State == SteamState.Off ? 480f : 540f, Screen.height - panelY * 2f);
            Rect r = new Rect(panelX, panelY, w, h);
            _rectPanel = r;
            DrawBorderedBox(r, _texBg, _texCream, 1f);

            Event ev = Event.current;
            if (ev != null && ev.type == EventType.KeyDown)
            {
                if (ev.keyCode == KeyCode.Escape)
                {
                    _panelOpen = false;
                    _chatOpen = false;
                    _syntheticFocusedField = string.Empty;
                    FocusAndInput.UnlockCursor = false;
                    FocusAndInput.BlockGameInputForOneFrame();
                    ev.Use();
                    return;
                }
                if (ev.keyCode == KeyCode.Tab)
                {
                    ev.Use();
                }
            }

            if (!string.IsNullOrEmpty(_pendingFocusControl))
            {
                string target = _pendingFocusControl;
                _pendingFocusControl = string.Empty;
                GUI.FocusControl(target);
            }

            float x = r.x + 12f;
            float innerW = w - 24f;
            float y = r.y + 10f;

            // Header
            GUI.Label(new Rect(x, y, 200f, 22f), "OBRA DINN CO-OP", _styleLabelBold);
            string stateStr = SessionManager.State.ToString().ToUpper();
            GUI.Label(new Rect(x + 190f, y, innerW - 190f, 22f), stateStr, _styleLabelMuted);
            y += 22f;
            DrawHLine(x, y, innerW);
            y += 8f;

            // Nickname row
            GUI.Label(new Rect(x, y + 2f, 76f, 20f), "NICK:", _styleLabel);
            _rectNickField = new Rect(x + 78f, y, innerW - 78f, 22f);
            GUI.SetNextControlName("ObraDinnCoop_Nick");
            string newNick = GUI.TextField(_rectNickField, _nickText, 24, _styleField);
            if (newNick != _nickText)
            {
                _nickText = newNick;
                CoopConfig.SetNick(_nickText);
            }
            y += 28f;

            if (SteamService.State != SteamState.Off)
            {
                y = DrawSteamRows(x, y, innerW);
            }

            // Host row
            GUI.Label(new Rect(x, y + 2f, 76f, 20f), "HOST PORT:", _styleLabel);
            _rectHostPortField = new Rect(x + 78f, y, 82f, 22f);
            GUI.SetNextControlName("ObraDinnCoop_HostPort");
            _hostPortText = GUI.TextField(_rectHostPortField, _hostPortText, 5, _styleField);
            _rectHostBtn = new Rect(x + 168f, y, innerW - 168f, 22f);
            if (GUI.Button(_rectHostBtn, "HOST", _styleButton))
            {
                DoHost();
            }
            y += 28f;

            // Join row
            GUI.Label(new Rect(x, y + 2f, 76f, 20f), "JOIN IP:", _styleLabel);
            _rectJoinIpField = new Rect(x + 78f, y, 110f, 22f);
            GUI.SetNextControlName("ObraDinnCoop_JoinIp");
            _joinIpText = GUI.TextField(_rectJoinIpField, _joinIpText, 64, _styleField);
            _rectJoinPortField = new Rect(x + 192f, y, 56f, 22f);
            GUI.SetNextControlName("ObraDinnCoop_JoinPort");
            _joinPortText = GUI.TextField(_rectJoinPortField, _joinPortText, 5, _styleField);
            _rectJoinBtn = new Rect(x + 252f, y, innerW - 252f, 22f);
            if (GUI.Button(_rectJoinBtn, "JOIN", _styleButton))
            {
                DoJoin();
            }
            y += 28f;

            // Disconnect / Resync buttons
            float halfW = (innerW - 8f) * 0.5f;
            _rectDisconnectBtn = new Rect(x, y, halfW, 22f);
            if (GUI.Button(_rectDisconnectBtn, "DISCONNECT", _styleButton))
            {
                DoDisconnect();
            }
            _rectResyncBtn = new Rect(x + halfW + 8f, y, halfW, 22f);
            if (GUI.Button(_rectResyncBtn, "RESYNC", _styleButton))
            {
                DoResync();
            }
            y += 26f;

            // QoL toggles: top-right HUD pill visibility & optional Logbook page follow
            _rectHudToggleBtn = new Rect(x, y, halfW, 22f);
            if (GUI.Button(_rectHudToggleBtn, _showHudPill ? "HUD: ON (F9)" : "HUD: OFF (F9)", _styleButton))
            {
                _showHudPill = !_showHudPill;
            }
            _rectFollowBookBtn = new Rect(x + halfW + 8f, y, halfW, 22f);
            if (GUI.Button(_rectFollowBookBtn, BookSync.FollowPartnerPage ? "FOLLOW BOOK: ON" : "FOLLOW BOOK: OFF", _styleButton))
            {
                BookSync.SetFollowPartnerPage(!BookSync.FollowPartnerPage);
                AddToast(BookSync.FollowPartnerPage ? "Following partner's Logbook page." : "Independent Logbook browsing.");
            }
            y += 28f;

            DrawHLine(x, y, innerW);
            y += 6f;

            // Status / Partner telemetry
            string err = SessionManager.LastError;
            if (!string.IsNullOrEmpty(err))
            {
                GUI.Label(new Rect(x, y, innerW, 18f), "ERR: " + err, _styleLabelMuted);
                y += 18f;
            }

            if (SessionManager.IsConnected)
            {
                string role = SessionManager.IsHost ? "Host" : "Guest";
                int rtt = (int)Math.Round(SessionManager.RttMs);
                GUI.Label(new Rect(x, y, innerW, 18f),
                    string.Format("ROLE: {0}  |  {1}  |  RTT: {2} ms", role,
                        SessionManager.TransportKind == "steam" ? "STEAM" : "PORT: " + SessionManager.LocalPort, rtt), _styleLabel);
                y += 18f;

                string peerNick = string.IsNullOrEmpty(SessionManager.PeerNick) ? "Partner" : SessionManager.PeerNick;
                string pScene = string.IsNullOrEmpty(RemotePlayerPuppet.CurrentScene) ? "-" : FormatSceneDisplay(RemotePlayerPuppet.CurrentScene);
                string held = PlayerSync.GetHeldStateLabel(RemotePlayerPuppet.CurrentHeldState);
                string distText = "-";
                if (RemotePlayerPuppet.HasPose && Player.instance != null &&
                    string.Equals(RemotePlayerPuppet.CurrentScene, GetActiveSceneName(), StringComparison.Ordinal))
                {
                    distText = Vector3.Distance(Player.instance.footPos, RemotePlayerPuppet.CurrentPosition).ToString("0.0") + " m";
                }
                GUI.Label(new Rect(x, y, innerW, 18f),
                    string.Format("PARTNER: {0}  |  DIST: {1}", peerNick, distText), _styleLabel);
                y += 18f;
                GUI.Label(new Rect(x, y, innerW, 18f),
                    string.Format("SCENE: {0} ({1})", pScene, held), _styleLabelMuted);
                y += 22f;
            }
            else
            {
                GUI.Label(new Rect(x, y, innerW, 18f), "No partner connected.", _styleLabelMuted);
                y += 22f;
            }

            DrawHLine(x, y, innerW);
            y += 6f;

            if (SteamService.IsReady && !SessionManager.IsConnected)
            {
                // Nobody to chat with yet, so the space lists who can be invited or joined.
                DrawFriendList(x, y, innerW, r.yMax - y - 32f);
                GUI.Label(new Rect(x, r.yMax - 26f, innerW, 18f), "F8 Menu | F9 HUD | G/L3 Ping | T Chat | Esc", _styleLabelMuted);
                return;
            }

            // Chat log
            GUI.Label(new Rect(x, y, innerW, 18f), "CHAT", _styleLabelBold);
            y += 20f;

            float chatH = (r.y + h) - y - 58f;
            if (chatH < 60f) chatH = 60f;
            Rect chatOuter = new Rect(x, y, innerW, chatH);
            DrawBorderedBox(chatOuter, _texInputBg, _texCream, 1f);

            List<object> history = SessionManager.GetChatHistory();
            float lineH = 18f;
            float contentH = Math.Max(chatH - 6f, history.Count * lineH + 4f);
            Rect viewRect = new Rect(0f, 0f, innerW - 18f, contentH);
            _chatScroll = GUI.BeginScrollView(new Rect(chatOuter.x + 2f, chatOuter.y + 2f, innerW - 4f, chatH - 4f), _chatScroll, viewRect);
            for (int i = 0; i < history.Count; i++)
            {
                Dictionary<string, object> entry = history[i] as Dictionary<string, object>;
                if (entry == null) continue;
                string s = global::ObraDinnCoop.Bridge.SimpleJson.GetString(entry, "sender", "?");
                string txt = global::ObraDinnCoop.Bridge.SimpleJson.GetString(entry, "text", string.Empty);
                GUI.Label(new Rect(4f, i * lineH, innerW - 22f, lineH), s + ": " + txt, _styleLabel);
            }
            GUI.EndScrollView();

            y += chatH + 6f;

            bool sendPanelChat = false;
            if (ev != null && ev.type == EventType.KeyDown &&
                (ev.keyCode == KeyCode.Return || ev.keyCode == KeyCode.KeypadEnter) &&
                GUI.GetNameOfFocusedControl() == "ObraDinnCoop_PanelChat")
            {
                sendPanelChat = true;
                ev.Use();
            }

            _rectPanelChatField = new Rect(x, y, innerW - 64f, 22f);
            GUI.SetNextControlName("ObraDinnCoop_PanelChat");
            _chatDraft = GUI.TextField(_rectPanelChatField, _chatDraft, 200, _styleField);
            _rectPanelSendBtn = new Rect(x + innerW - 58f, y, 58f, 22f);
            if (GUI.Button(_rectPanelSendBtn, "SEND", _styleButton) || sendPanelChat)
            {
                DoSendChat(false);
            }
            y += 26f;

            GUI.Label(new Rect(x, y, innerW, 18f), "F8 Menu | F9 HUD | G/L3 Ping | T Chat | Esc", _styleLabelMuted);
        }

        private static float DrawSteamRows(float x, float y, float innerW)
        {
            if (Event.current != null && Event.current.type == EventType.Repaint)
            {
                _steamButtons.Clear();
            }

            GUI.Label(new Rect(x, y + 2f, 76f, 20f), "STEAM:", _styleLabel);
            Rect main = new Rect(x + 78f, y, innerW - 78f, 22f);
            float halfW = (main.width - 8f) * 0.5f;
            Rect left = new Rect(main.x, y, halfW, 22f);
            Rect right = new Rect(main.x + halfW + 8f, y, halfW, 22f);

            if (SteamService.State == SteamState.Starting)
            {
                GUI.Label(new Rect(main.x, y + 2f, main.width, 20f), "Connecting to Steam...", _styleLabelMuted);
            }
            else if (SteamService.State == SteamState.Failed)
            {
                GUI.Label(new Rect(main.x, y + 2f, main.width - 66f, 20f), SteamService.Error, _styleLabelMuted);
                SteamButton(new Rect(main.xMax - 60f, y, 60f, 22f), "RETRY", SteamService.Retry);
            }
            else if (SteamService.HasInvite && !SessionManager.IsConnected)
            {
                SteamButton(new Rect(main.x, y, main.width - 34f, 22f), "JOIN " + SteamService.InviteFrom, SteamService.AcceptInvite);
                SteamButton(new Rect(main.xMax - 28f, y, 28f, 22f), "X", SteamService.ClearInvite);
            }
            else if (SteamService.IsBusy)
            {
                GUI.Label(new Rect(main.x, y + 2f, main.width, 20f), "Waiting for Steam...", _styleLabelMuted);
            }
            else if (SteamService.IsHostingLobby)
            {
                if (SteamService.CanUseOverlay)
                {
                    SteamButton(left, "INVITE...", SteamService.OpenInviteOverlay);
                    SteamButton(right, "COPY CODE", CopyLobbyCode);
                }
                else
                {
                    SteamButton(main, "COPY LOBBY CODE", CopyLobbyCode);
                }
            }
            else if (SteamService.IsInLobby)
            {
                GUI.Label(new Rect(main.x, y + 2f, main.width, 20f), "In a friend's lobby", _styleLabelMuted);
            }
            else
            {
                SteamButton(main, "HOST ON STEAM", DoSteamHost);
            }
            return y + 28f;
        }

        private static void DrawFriendList(float x, float y, float innerW, float height)
        {
            GUI.Label(new Rect(x, y, innerW, 18f), "STEAM FRIENDS ONLINE", _styleLabelBold);
            y += 20f;
            height = Math.Max(48f, height - 20f);
            Rect outer = new Rect(x, y, innerW, height);
            DrawBorderedBox(outer, _texInputBg, _texCream, 1f);

            List<SteamFriend> friends = SteamService.GetOnlineFriends();
            if (friends.Count == 0)
            {
                GUI.Label(new Rect(x + 6f, y + 4f, innerW - 12f, 22f), "No friends online.", _styleLabelMuted);
                return;
            }

            const float rowH = 24f;
            Rect view = new Rect(outer.x + 2f, outer.y + 2f, innerW - 4f, height - 4f);
            float rowW = view.width - 18f;
            _friendsScroll = GUI.BeginScrollView(view, _friendsScroll, new Rect(0f, 0f, rowW, Math.Max(view.height - 2f, friends.Count * rowH)));
            for (int i = 0; i < friends.Count; i++)
            {
                SteamFriend f = friends[i];
                float rowY = i * rowH;
                GUI.Label(new Rect(4f, rowY + 1f, rowW - 76f, 22f), f.Name, f.InSpacewar ? _styleLabel : _styleLabelMuted);
                Rect btn = new Rect(rowW - 66f, rowY + 1f, 64f, 21f);
                // Synthetic clicks use screen coordinates; rows scrolled out of view are not clickable.
                Rect hit = new Rect(btn.x + view.x - _friendsScroll.x, btn.y + view.y - _friendsScroll.y, btn.width, btn.height);
                bool visible = hit.y >= view.y && hit.yMax <= view.yMax;
                if (f.Lobby != 0 && !SessionManager.IsHost)
                {
                    SteamButton(btn, hit, visible, "JOIN", delegate { DoSteamJoin(f); });
                }
                else
                {
                    SteamButton(btn, hit, visible, "INVITE", delegate { DoSteamInvite(f); });
                }
            }
            GUI.EndScrollView();
        }

        private static void SteamButton(Rect r, string label, Action action)
        {
            SteamButton(r, r, true, label, action);
        }

        private static void SteamButton(Rect r, Rect screenRect, bool visible, string label, Action action)
        {
            if (visible && Event.current != null && Event.current.type == EventType.Repaint)
            {
                SteamButtonHit hit = new SteamButtonHit();
                hit.Area = screenRect;
                hit.Action = action;
                _steamButtons.Add(hit);
            }
            if (GUI.Button(r, label, _styleButton))
            {
                action();
            }
        }

        private static void DoSteamHost()
        {
            CoopConfig.SetNick(_nickText);
            SessionManager.HostSteam();
        }

        private static void DoSteamJoin(SteamFriend f)
        {
            CoopConfig.SetNick(_nickText);
            SessionManager.JoinSteam(f.Lobby);
            AddToast("Joining " + f.Name + "...");
        }

        private static void DoSteamInvite(SteamFriend f)
        {
            if (!SteamService.IsHostingLobby && !SteamService.IsBusy)
            {
                DoSteamHost();
            }
            SteamService.InviteFriend(f.Id);
            AddToast("Invited " + f.Name + ".");
        }

        private static void CopyLobbyCode()
        {
            GUIUtility.systemCopyBuffer = SteamService.LobbyId.ToString();
            AddToast("Lobby code copied. Your friend can paste it into JOIN IP.");
        }

        private static void HandleSteamReady()
        {
            if (_nickText == CoopConfig.DefaultNick)
            {
                _nickText = CoopConfig.Nick;
            }
        }

        private static void HandleSteamHosted()
        {
            AddToast("Steam lobby open. Invite a friend from the F8 menu.");
        }

        private static void HandleSteamInvite(string friend)
        {
            AddToast(friend + " invited you. Press F8 to join.");
        }

        private static void DoHost()
        {
            CoopConfig.SetNick(_nickText);
            int port = ParsePort(_hostPortText, 27777);
            _hostPortText = port.ToString();
            SessionManager.Host(port);
            AddToast("Hosting on UDP port " + port);
        }

        private static void DoJoin()
        {
            CoopConfig.SetNick(_nickText);
            int port = ParsePort(_joinPortText, 27777);
            _joinPortText = port.ToString();
            string ip = string.IsNullOrEmpty(_joinIpText) ? "127.0.0.1" : _joinIpText.Trim();
            ulong lobby;
            if (SteamService.TryParseLobbyId(ip, out lobby))
            {
                SessionManager.JoinSteam(lobby);
                AddToast("Joining Steam lobby...");
                return;
            }
            SessionManager.Join(ip, port);
            AddToast("Joining " + ip + ":" + port + "...");
        }

        private static void DoDisconnect()
        {
            SessionManager.Disconnect();
            AddToast("Disconnected from co-op session.");
        }

        private static void DoResync()
        {
            if (SessionManager.IsHost)
            {
                SessionManager.SendFullSnapshot();
                AddToast("Sent full state snapshot to partner.");
            }
            else
            {
                SessionManager.RequestResync();
                AddToast("Requested full state resync.");
            }
        }

        private static void DoSendChat(bool closeQuickChat)
        {
            string trimmed = _chatDraft != null ? _chatDraft.Trim() : string.Empty;
            if (!string.IsNullOrEmpty(trimmed))
            {
                SessionManager.SendChat(trimmed);
                _chatScroll.y = 99999f;
            }
            _chatDraft = string.Empty;
            if (closeQuickChat)
            {
                _chatOpen = false;
                _syntheticFocusedField = string.Empty;
                FocusAndInput.UnlockCursor = _panelOpen;
                FocusAndInput.BlockGameInputForOneFrame();
            }
        }

        private static void ProcessSyntheticOverlayActions()
        {
            List<SyntheticClick> clicks = null;
            List<string> texts = null;
            List<KeyCode> keys = null;

            lock (_synthLock)
            {
                if (_pendingClicks.Count > 0)
                {
                    clicks = new List<SyntheticClick>(_pendingClicks);
                    _pendingClicks.Clear();
                }
                if (_pendingTypeText.Count > 0)
                {
                    texts = new List<string>(_pendingTypeText);
                    _pendingTypeText.Clear();
                }
                if (_pendingSynthKeys.Count > 0)
                {
                    keys = new List<KeyCode>(_pendingSynthKeys);
                    _pendingSynthKeys.Clear();
                }
            }

            if (clicks != null)
            {
                for (int i = 0; i < clicks.Count; i++)
                {
                    HandleSyntheticClick(clicks[i]);
                }
            }
            if (texts != null)
            {
                for (int i = 0; i < texts.Count; i++)
                {
                    ApplySyntheticTypeText(texts[i]);
                }
            }
            if (keys != null)
            {
                for (int i = 0; i < keys.Count; i++)
                {
                    ApplySyntheticOverlayKey(keys[i]);
                }
            }
        }

        private static void HandleSyntheticClick(SyntheticClick c)
        {
            Vector2 pt = new Vector2(c.GuiX, c.GuiY);
            if (c.Button != 0)
            {
                _syntheticFocusedField = string.Empty;
                return;
            }

            if (_panelOpen)
            {
                if (SteamService.State != SteamState.Off)
                {
                    for (int i = 0; i < _steamButtons.Count; i++)
                    {
                        if (_steamButtons[i].Area.Contains(pt))
                        {
                            _steamButtons[i].Action();
                            return;
                        }
                    }
                }
                if (_rectHostBtn.Contains(pt))
                {
                    DoHost();
                    return;
                }
                if (_rectJoinBtn.Contains(pt))
                {
                    DoJoin();
                    return;
                }
                if (_rectDisconnectBtn.Contains(pt))
                {
                    DoDisconnect();
                    return;
                }
                if (_rectResyncBtn.Contains(pt))
                {
                    DoResync();
                    return;
                }
                if (_rectHudToggleBtn.Contains(pt))
                {
                    _showHudPill = !_showHudPill;
                    return;
                }
                if (_rectFollowBookBtn.Contains(pt))
                {
                    BookSync.SetFollowPartnerPage(!BookSync.FollowPartnerPage);
                    AddToast(BookSync.FollowPartnerPage ? "Following partner's Logbook page." : "Independent Logbook browsing.");
                    return;
                }
                if (_rectPanelSendBtn.Contains(pt))
                {
                    DoSendChat(false);
                    return;
                }
                if (_rectNickField.Contains(pt))
                {
                    _syntheticFocusedField = "nick";
                    _pendingFocusControl = "ObraDinnCoop_Nick";
                    return;
                }
                if (_rectHostPortField.Contains(pt))
                {
                    _syntheticFocusedField = "hostPort";
                    _pendingFocusControl = "ObraDinnCoop_HostPort";
                    return;
                }
                if (_rectJoinIpField.Contains(pt))
                {
                    _syntheticFocusedField = "joinIp";
                    _pendingFocusControl = "ObraDinnCoop_JoinIp";
                    return;
                }
                if (_rectJoinPortField.Contains(pt))
                {
                    _syntheticFocusedField = "joinPort";
                    _pendingFocusControl = "ObraDinnCoop_JoinPort";
                    return;
                }
                if (_rectPanelChatField.Contains(pt))
                {
                    _syntheticFocusedField = "panelChat";
                    _pendingFocusControl = "ObraDinnCoop_PanelChat";
                    return;
                }
                if (!_rectPanel.Contains(pt))
                {
                    _syntheticFocusedField = string.Empty;
                }
                return;
            }

            if (_chatOpen)
            {
                if (_rectQuickChatSendBtn.Contains(pt))
                {
                    DoSendChat(true);
                    return;
                }
                if (_rectQuickChatField.Contains(pt))
                {
                    _syntheticFocusedField = "quickChat";
                    _pendingFocusControl = "ObraDinnCoop_QuickChat";
                    return;
                }
                if (!_rectQuickChatBar.Contains(pt))
                {
                    _syntheticFocusedField = string.Empty;
                }
            }
        }

        private static void ApplySyntheticTypeText(string text)
        {
            if (string.IsNullOrEmpty(text) || !IsCapturingInput)
            {
                return;
            }
            if (string.IsNullOrEmpty(_syntheticFocusedField))
            {
                _syntheticFocusedField = _chatOpen && !_panelOpen ? "quickChat" : "panelChat";
            }

            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '\b')
                {
                    ApplySyntheticBackspace();
                }
                else if (ch == '\r' || ch == '\n')
                {
                    ApplySyntheticOverlayKey(KeyCode.Return);
                }
                else if (ch >= 32 && ch < 127)
                {
                    AppendCharToFocusedField(ch);
                }
            }
        }

        private static void AppendCharToFocusedField(char ch)
        {
            if (_syntheticFocusedField == "nick")
            {
                if (_nickText == null) _nickText = string.Empty;
                if (_nickText.Length < 24)
                {
                    _nickText = _nickText + ch;
                    CoopConfig.SetNick(_nickText);
                }
            }
            else if (_syntheticFocusedField == "hostPort")
            {
                if (_hostPortText == null) _hostPortText = string.Empty;
                if (_hostPortText.Length < 5) _hostPortText = _hostPortText + ch;
            }
            else if (_syntheticFocusedField == "joinIp")
            {
                if (_joinIpText == null) _joinIpText = string.Empty;
                if (_joinIpText.Length < 64) _joinIpText = _joinIpText + ch;
            }
            else if (_syntheticFocusedField == "joinPort")
            {
                if (_joinPortText == null) _joinPortText = string.Empty;
                if (_joinPortText.Length < 5) _joinPortText = _joinPortText + ch;
            }
            else if (_syntheticFocusedField == "panelChat" || _syntheticFocusedField == "quickChat")
            {
                if (_chatDraft == null) _chatDraft = string.Empty;
                if (_chatDraft.Length < 200) _chatDraft = _chatDraft + ch;
            }
        }

        private static void ApplySyntheticBackspace()
        {
            if (_syntheticFocusedField == "nick" && !string.IsNullOrEmpty(_nickText))
            {
                _nickText = _nickText.Substring(0, _nickText.Length - 1);
                CoopConfig.SetNick(_nickText);
            }
            else if (_syntheticFocusedField == "hostPort" && !string.IsNullOrEmpty(_hostPortText))
            {
                _hostPortText = _hostPortText.Substring(0, _hostPortText.Length - 1);
            }
            else if (_syntheticFocusedField == "joinIp" && !string.IsNullOrEmpty(_joinIpText))
            {
                _joinIpText = _joinIpText.Substring(0, _joinIpText.Length - 1);
            }
            else if (_syntheticFocusedField == "joinPort" && !string.IsNullOrEmpty(_joinPortText))
            {
                _joinPortText = _joinPortText.Substring(0, _joinPortText.Length - 1);
            }
            else if ((_syntheticFocusedField == "panelChat" || _syntheticFocusedField == "quickChat") && !string.IsNullOrEmpty(_chatDraft))
            {
                _chatDraft = _chatDraft.Substring(0, _chatDraft.Length - 1);
            }
        }

        private static void ApplySyntheticOverlayKey(KeyCode key)
        {
            if (key == KeyCode.Escape)
            {
                _chatOpen = false;
                _panelOpen = false;
                _syntheticFocusedField = string.Empty;
                FocusAndInput.UnlockCursor = false;
                FocusAndInput.BlockGameInputForOneFrame();
                return;
            }
            if (key == KeyCode.Backspace)
            {
                ApplySyntheticBackspace();
                return;
            }
            if (key == KeyCode.Return || key == KeyCode.KeypadEnter)
            {
                if (_chatOpen && !_panelOpen)
                {
                    DoSendChat(true);
                }
                else if (_panelOpen)
                {
                    if (_syntheticFocusedField == "panelChat")
                    {
                        DoSendChat(false);
                    }
                    else if (_syntheticFocusedField == "hostPort")
                    {
                        DoHost();
                    }
                    else if (_syntheticFocusedField == "joinIp" || _syntheticFocusedField == "joinPort")
                    {
                        DoJoin();
                    }
                }
            }
        }

        private static void DrawSyntheticCursor(Vector2 pos)
        {
            if (_texBg == null || _texCream == null)
            {
                return;
            }
            float x = Mathf.Round(pos.x);
            float y = Mathf.Round(pos.y);
            // Dark 3px-wide outline so the 1-bit crosshair stands out on both light and dark pixels.
            GUI.DrawTexture(new Rect(x - 6f, y - 1f, 13f, 3f), _texBg);
            GUI.DrawTexture(new Rect(x - 1f, y - 6f, 3f, 13f), _texBg);
            // Crisp cream inner crosshair.
            GUI.DrawTexture(new Rect(x - 5f, y, 11f, 1f), _texCream);
            GUI.DrawTexture(new Rect(x, y - 5f, 1f, 11f), _texCream);
        }

        private static void HandlePeerConnected(string peerNick, byte peerId)
        {
            string label = string.IsNullOrEmpty(peerNick) ? "Partner" : peerNick;
            AddToast(label + " connected.");
        }

        private static void HandlePeerDisconnected()
        {
            AddToast("Partner disconnected.");
        }

        private static void HandleChatReceived(string sender, string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }
            string s = string.IsNullOrEmpty(sender) ? "?" : sender;
            AddToast(s + ": " + text);
            _chatScroll.y = 99999f;
        }

        private static int ParsePort(string text, int fallback)
        {
            int p;
            if (int.TryParse(text, out p) && p > 0 && p <= 65535)
            {
                return p;
            }
            return fallback;
        }

        private static bool IsBookOpen()
        {
            try
            {
                return Book.active != null;
            }
            catch
            {
                return false;
            }
        }

        private static string GetActiveSceneName()
        {
            try
            {
                Scene active = SceneManager.GetActiveScene();
                if (active.IsValid())
                {
                    return active.name ?? string.Empty;
                }
            }
            catch
            {
            }
            return string.Empty;
        }

        private static void DrawBorderedBox(Rect r, Texture2D fill, Texture2D border, float thickness)
        {
            if (fill != null)
            {
                GUI.DrawTexture(r, fill);
            }
            if (border != null && thickness > 0f)
            {
                GUI.DrawTexture(new Rect(r.x, r.y, r.width, thickness), border);
                GUI.DrawTexture(new Rect(r.x, r.yMax - thickness, r.width, thickness), border);
                GUI.DrawTexture(new Rect(r.x, r.y, thickness, r.height), border);
                GUI.DrawTexture(new Rect(r.xMax - thickness, r.y, thickness, r.height), border);
            }
        }

        private static void DrawHLine(float x, float y, float width)
        {
            if (_texCream != null)
            {
                GUI.DrawTexture(new Rect(x, y, width, 1f), _texCream);
            }
        }

        private static Texture2D MakeTex(Color c)
        {
            Texture2D t = new Texture2D(1, 1, TextureFormat.ARGB32, false);
            t.hideFlags = HideFlags.HideAndDontSave;
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }

        private static void DestroyTextures()
        {
            if (_texBg != null) { UnityEngine.Object.Destroy(_texBg); _texBg = null; }
            if (_texPillBg != null) { UnityEngine.Object.Destroy(_texPillBg); _texPillBg = null; }
            if (_texCream != null) { UnityEngine.Object.Destroy(_texCream); _texCream = null; }
            if (_texInputBg != null) { UnityEngine.Object.Destroy(_texInputBg); _texInputBg = null; }
            if (_texBtnBg != null) { UnityEngine.Object.Destroy(_texBtnBg); _texBtnBg = null; }
            if (_texBtnHover != null) { UnityEngine.Object.Destroy(_texBtnHover); _texBtnHover = null; }
        }

        private static void EnsureStyles()
        {
            if (_stylesBuilt && _texBg != null)
            {
                return;
            }

            _texBg = MakeTex(ColBg);
            _texPillBg = MakeTex(ColPillBg);
            _texCream = MakeTex(ColCream);
            _texInputBg = MakeTex(ColInputBg);
            _texBtnBg = MakeTex(ColBtnBg);
            _texBtnHover = MakeTex(ColBtnHover);

            _stylePanel = new GUIStyle(GUI.skin.box);
            _stylePanel.normal.background = _texBg;
            _stylePanel.normal.textColor = ColCream;

            _styleLabel = new GUIStyle(GUI.skin.label);
            _styleLabel.fontSize = 12;
            _styleLabel.normal.textColor = ColCream;
            _styleLabel.wordWrap = false;
            _styleLabel.clipping = TextClipping.Clip;

            _styleLabelBold = new GUIStyle(_styleLabel);
            _styleLabelBold.fontStyle = FontStyle.Bold;

            _styleLabelMuted = new GUIStyle(_styleLabel);
            _styleLabelMuted.normal.textColor = ColMuted;

            _styleButton = new GUIStyle(GUI.skin.button);
            _styleButton.fontSize = 11;
            _styleButton.fontStyle = FontStyle.Bold;
            _styleButton.normal.background = _texBtnBg;
            _styleButton.normal.textColor = ColCream;
            _styleButton.hover.background = _texBtnHover;
            _styleButton.hover.textColor = ColBg;
            _styleButton.active.background = _texBtnHover;
            _styleButton.active.textColor = ColBg;
            _styleButton.focused.background = _texBtnBg;
            _styleButton.focused.textColor = ColCream;
            _styleButton.border = new RectOffset(1, 1, 1, 1);

            _styleField = new GUIStyle(GUI.skin.textField);
            _styleField.fontSize = 12;
            _styleField.normal.background = _texInputBg;
            _styleField.normal.textColor = ColCream;
            _styleField.focused.background = _texInputBg;
            _styleField.focused.textColor = ColCream;
            _styleField.padding = new RectOffset(4, 4, 2, 2);

            _stylePill = new GUIStyle(_styleLabel);
            _stylePill.alignment = TextAnchor.MiddleCenter;
            _stylePill.fontStyle = FontStyle.Bold;
            _stylePill.fontSize = 11;

            _styleWorldTag = new GUIStyle(_styleLabel);
            _styleWorldTag.alignment = TextAnchor.MiddleCenter;
            _styleWorldTag.fontStyle = FontStyle.Bold;
            _styleWorldTag.fontSize = 11;

            _styleToast = new GUIStyle(_styleLabel);
            _styleToast.alignment = TextAnchor.MiddleLeft;
            _styleToast.fontSize = 11;

            _stylesBuilt = true;
        }
    }
}
