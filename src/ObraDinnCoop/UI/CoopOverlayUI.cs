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
    /// Minimalist 1-bit monochrome HUD overlay matching Obra Dinn's palette.
    /// No external floating menu window: Co-op hosting/joining/settings live natively
    /// inside the Title and Pause menus (CoopNativeMenu).
    /// Controls: R3/F follows partner's Logbook page on command, L3/G drops a clue ping,
    /// T opens quick chat on keyboard, F9 toggles the top-right status pill.
    /// </summary>
    public static class CoopOverlayUI
    {
        private const float ToastDurationSeconds = 5.0f;
        private const float ToastFadeSeconds = 1.0f;
        private const float BookPromptHighlightSeconds = 6.0f;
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
        private static bool _chatOpen;
        private static bool _showHudPill = true;
        private static bool _focusChatNextGui;
        private static bool _ignoreNextOpeningChar;
        private static string _syntheticFocusedField = string.Empty;

        private static Rect _rectQuickChatBar;
        private static Rect _rectQuickChatField;
        private static Rect _rectQuickChatSendBtn;
        private static Rect _rectTextPromptBox;
        private static Rect _rectTextPromptField;
        private static Rect _rectTextPromptOkBtn;
        private static Rect _rectTextPromptCancelBtn;
        private static Rect _lastHudStatusRect;

        private static readonly object _synthLock = new object();
        private static readonly Queue<SyntheticClick> _pendingClicks = new Queue<SyntheticClick>();
        private static readonly Queue<string> _pendingTypeText = new Queue<string>();
        private static readonly Queue<KeyCode> _pendingSynthKeys = new Queue<KeyCode>();

        private static string _chatDraft = string.Empty;
        private static readonly List<ToastEntry> _toasts = new List<ToastEntry>();

        // Cached monochrome 1-bit palette swatches and styles.
        private static readonly Color ColBg = new Color(0.07f, 0.07f, 0.06f, 0.94f);
        private static readonly Color ColPillBg = new Color(0.07f, 0.07f, 0.06f, 0.86f);
        private static readonly Color ColHighlightBg = new Color(0.14f, 0.14f, 0.11f, 0.96f);
        private static readonly Color ColCream = new Color(0.92f, 0.91f, 0.84f, 1.0f);
        private static readonly Color ColMuted = new Color(0.66f, 0.65f, 0.58f, 1.0f);
        private static readonly Color ColInputBg = new Color(0.14f, 0.14f, 0.12f, 1.0f);
        private static readonly Color ColBtnBg = new Color(0.16f, 0.16f, 0.14f, 1.0f);
        private static readonly Color ColBtnHover = new Color(0.92f, 0.91f, 0.84f, 1.0f);

        private static Texture2D _texBg;
        private static Texture2D _texPillBg;
        private static Texture2D _texHighlightBg;
        private static Texture2D _texCream;
        private static Texture2D _texInputBg;
        private static Texture2D _texBtnBg;
        private static Texture2D _texBtnHover;

        private static GUIStyle _styleLabel;
        private static GUIStyle _styleLabelBold;
        private static GUIStyle _styleLabelMuted;
        private static GUIStyle _styleButton;
        private static GUIStyle _styleField;
        private static GUIStyle _stylePill;
        private static GUIStyle _styleWorldTag;
        private static GUIStyle _styleToast;
        private static bool _stylesBuilt;
        private static int _lastBuiltScreenHeight;
        private static float _uiScale = 1f;

        public static bool ShowHudPill { get { return _showHudPill; } }

        public static void SetShowHudPill(bool show)
        {
            _showHudPill = show;
        }

        public static bool IsCapturingInput
        {
            get { return _chatOpen || CoopNativeMenu.IsTextPromptOpen; }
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

            SessionManager.OnPeerConnected += HandlePeerConnected;
            SessionManager.OnPeerDisconnected += HandlePeerDisconnected;
            SessionManager.OnChatReceived += HandleChatReceived;
            PlayerSync.OnToast += AddToast;
            WorldSync.OnToast += AddToast;
            BookSync.OnToast += AddToast;
            MemorySync.OnToast += AddToast;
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
            SteamService.OnInviteReceived -= HandleSteamInvite;
            SteamService.OnLobbyHosted -= HandleSteamHosted;
            SteamService.OnLobbyFailed -= AddToast;

            _chatOpen = false;
            _syntheticFocusedField = string.Empty;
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

            // F8 no longer opens an external floating menu; open the native Title/Pause Co-op menu when available.
            if (Input.GetKeyDown(KeyCode.F8) || FocusAndInput.ConsumeSyntheticKeyDown(KeyCode.F8))
            {
                if (!CoopNativeMenu.TryOpenActiveContext())
                {
                    AddToast("Open Pause Menu (Esc / Start) -> Co-op.");
                }
            }

            // Toggle top-right CO-OP status pill with F9.
            if (Input.GetKeyDown(KeyCode.F9) || FocusAndInput.ConsumeSyntheticKeyDown(KeyCode.F9))
            {
                _showHudPill = !_showHudPill;
            }

            // One-button Follow Partner's Book / Jump to Pinged Portrait command (R3 on controller / F on keyboard).
            // Works both while exploring (opens Book & flips to partner's page/ping) and inside the Book.
            if (!IsCapturingInput && !CoopNativeMenu.IsOpen && BookSync.CanFollowPartnerBookNow())
            {
                if (FocusAndInput.ConsumeFollowBookPressed())
                {
                    string scene = GetActiveSceneName();
                    if (!string.Equals(scene, "Pause", StringComparison.Ordinal))
                    {
                        if (BookSync.HasActiveRemoteBookPing())
                        {
                            BookSync.JumpToActiveBookPing(false);
                        }
                        else
                        {
                            BookSync.FollowPartnerBookNow(false);
                        }
                    }
                }
            }

            // Quick-open chat input with T when connected during play/book (never over Title or Pause menus).
            if ((Input.GetKeyDown(KeyCode.T) || FocusAndInput.ConsumeSyntheticKeyDown(KeyCode.T)) &&
                SessionManager.IsConnected && !IsCapturingInput && !CoopNativeMenu.IsOpen && !IsPauseMenuOpen() &&
                !RemotePlayerPuppet.IsNonPlayScene(GetActiveSceneName()))
            {
                _chatOpen = true;
                _focusChatNextGui = true;
                _ignoreNextOpeningChar = true;
                _syntheticFocusedField = "quickChat";
                FocusAndInput.UnlockCursor = true;
            }

            // Keep UnlockCursor and input suppression synchronized with active text input.
            bool textCapturing = IsCapturingInput;
            FocusAndInput.UnlockCursor = textCapturing;
            FocusAndInput.SuppressGameInput = textCapturing;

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

            string scene = GetActiveSceneName();
            bool bookOpen = IsBookOpen();
            bool pauseOpen = IsPauseMenuOpen();
            bool inNonPlay = RemotePlayerPuppet.IsNonPlayScene(scene) || pauseOpen;

            string statusText = null;
            if (SessionManager.IsConnected && _showHudPill && !CoopNativeMenu.IsOpen && !pauseOpen)
            {
                _lastHudStatusRect = ComputeStatusPillRect(out statusText);
            }
            else
            {
                _lastHudStatusRect = new Rect(0f, 0f, 0f, 0f);
            }

            // World-to-screen partner & ping labels (hidden inside the logbook overlay and menus).
            if (!bookOpen && !inNonPlay && !CoopNativeMenu.IsOpen)
            {
                DrawWorldLabels();
            }

            // Spoiler-free partner Logbook notification & on-command Follow / Jump-to-Ping prompt pill (bottom-right).
            if (SessionManager.IsConnected && (BookSync.PartnerBookOpen || BookSync.HasActiveRemoteBookPing()) && !CoopNativeMenu.IsOpen && !pauseOpen && (bookOpen || !inNonPlay))
            {
                DrawPartnerBookNotification(bookOpen);
            }

            // Always-light corner status pill when connected (toggleable via F9 or native Co-op menu).
            if (SessionManager.IsConnected && _showHudPill && !CoopNativeMenu.IsOpen && !pauseOpen)
            {
                DrawStatusPill(_lastHudStatusRect, statusText);
            }

            // Persistent 1-bit sync banner when waiting at exit door or Logbook reveal barrier.
            if (SessionManager.IsConnected && !CoopNativeMenu.IsOpen && !pauseOpen && !inNonPlay)
            {
                string barrierText = MemorySync.GetActiveBarrierBannerText();
                if (!string.IsNullOrEmpty(barrierText))
                {
                    DrawBarrierBanner(barrierText);
                }
            }

            // Fading bottom-left toast stack.
            DrawToasts();

            // Quick chat bar when opened via T.
            if (_chatOpen)
            {
                DrawQuickChatBar();
            }

            // Minimal single-line IP/lobby code prompt (only when chosen inside native Direct Connect menu).
            if (CoopNativeMenu.IsTextPromptOpen)
            {
                DrawDirectIpTextPrompt();
            }

            // Process queued synthetic overlay actions once per frame on Repaint.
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

        public static string FormatSceneDisplay(string scene)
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

        private static void DrawPartnerBookNotification(bool localBookOpen)
        {
            string label = string.IsNullOrEmpty(BookSync.PartnerPageLabel) ? "Logbook" : BookSync.PartnerPageLabel;
            string peerNick = string.IsNullOrEmpty(SessionManager.PeerNick) ? "Partner" : SessionManager.PeerNick;
            string promptKey = FocusAndInput.GetFollowBookPromptKey();
            float now = Time.realtimeSinceStartup;
            bool recentlyChanged = (now - BookSync.PartnerPageChangedAt) < BookPromptHighlightSeconds
                || (now - BookSync.PartnerBookOpenedAt) < BookPromptHighlightSeconds;

            string text;
            bool highlighted = false;

            BookSync.ActiveBookPing remotePing = BookSync.GetActiveBookPingForDisplay();
            if (remotePing != null && !remotePing.IsLocal && !(localBookOpen && BookFocusOverlay.IsActivePingVisibleOnScreen()))
            {
                string pingLabel = string.IsNullOrEmpty(remotePing.Label) ? "Logbook" : remotePing.Label;
                string sender = string.IsNullOrEmpty(remotePing.SenderNick) ? peerNick : remotePing.SenderNick;
                text = string.Format("{0} pinged {1}  [{2}] View", sender, pingLabel, promptKey);
                highlighted = true;
            }
            else if (BookSync.FollowPartnerPage)
            {
                text = "Partner: " + label + " [AUTO]";
            }
            else if (localBookOpen && BookSync.IsLocalOnPartnerPage())
            {
                text = "Partner: " + label + " (here)";
            }
            else if (!localBookOpen && recentlyChanged)
            {
                text = string.Format("{0} in Logbook ({1})  [{2}] Follow", peerNick, label, promptKey);
                highlighted = true;
            }
            else
            {
                text = string.Format("Partner: {0}  [{1}] Follow", label, promptKey);
                highlighted = recentlyChanged;
            }

            GUIContent gc = new GUIContent(text);
            Vector2 sz = _stylePill.CalcSize(gc);
            float padX = Mathf.Round(20f * _uiScale);
            float margin = Mathf.Round(12f * _uiScale);
            float border = Mathf.Max(1f, Mathf.Round((highlighted ? 2f : 1f) * _uiScale));
            float w = Mathf.Min(sz.x + padX, Screen.width * 0.65f);
            float h = Mathf.Round((highlighted ? 28f : 24f) * _uiScale);
            Rect r = new Rect(Screen.width - w - margin, Screen.height - h - margin, w, h);

            DrawBorderedBox(r, highlighted ? _texHighlightBg : _texPillBg, _texCream, border);
            GUI.Label(r, gc, _stylePill);
        }

        private static void DrawBarrierBanner(string text)
        {
            GUIContent gc = new GUIContent(text);
            Vector2 sz = _stylePill.CalcSize(gc);
            float padX = Mathf.Round(24f * _uiScale);
            float h = Mathf.Round(28f * _uiScale);
            float margin = Mathf.Round(16f * _uiScale);
            float border = Mathf.Max(1f, Mathf.Round(1.5f * _uiScale));
            float w = Mathf.Min(sz.x + padX, Screen.width * 0.72f);
            Rect r = new Rect((Screen.width - w) * 0.5f, Screen.height - h - margin, w, h);
            DrawBorderedBox(r, _texHighlightBg, _texCream, border);
            GUI.Label(r, gc, _stylePill);
        }

        private static Rect ComputeStatusPillRect(out string text)
        {
            string peerNick = string.IsNullOrEmpty(SessionManager.PeerNick) ? "Partner" : SessionManager.PeerNick;
            string pScene = FormatSceneDisplay(RemotePlayerPuppet.CurrentScene);
            string held = PlayerSync.GetHeldStateLabel(RemotePlayerPuppet.CurrentHeldState);
            int rtt = (int)Math.Round(SessionManager.RttMs);

            text = string.Format("CO-OP | {0}: {1} ({2}) | {3} ms", peerNick, pScene, held, rtt);
            Vector2 size = _stylePill.CalcSize(new GUIContent(text));
            float padX = Mathf.Round(18f * _uiScale);
            float margin = Mathf.Round(12f * _uiScale);
            float w = size.x + padX;
            float h = Mathf.Round(24f * _uiScale);
            return new Rect(Screen.width - w - margin, margin, w, h);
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
            float border = Mathf.Max(1f, Mathf.Round(_uiScale));
            DrawBorderedBox(r, _texPillBg, _texCream, border);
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
            float padX = Mathf.Round(10f * _uiScale);
            float padY = Mathf.Round(4f * _uiScale);
            float edge = Mathf.Round(4f * _uiScale);
            float border = Mathf.Max(1f, Mathf.Round(_uiScale));
            float w = sz.x + padX;
            float h = sz.y + padY;
            float guiX = Mathf.Clamp(spX - w * 0.5f, edge, Screen.width - w - edge);
            float guiY = Mathf.Clamp((Screen.height - spY) - h, edge, Screen.height - h - edge);
            Rect r = new Rect(guiX, guiY, w, h);

            if (avoidOverlap)
            {
                for (int i = 0; i < _drawnWorldTagRects.Count; i++)
                {
                    Rect existing = _drawnWorldTagRects[i];
                    if (r.Overlaps(existing))
                    {
                        r.y = Mathf.Clamp(existing.y - h - edge, edge, Screen.height - h - edge);
                    }
                }
            }

            if (OverlapsHudStatus(r, edge))
            {
                return;
            }

            DrawBorderedBox(r, _texPillBg, _texCream, border);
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
            float padX = Mathf.Round(12f * _uiScale);
            float padY = Mathf.Round(6f * _uiScale);
            float edge = Mathf.Round(12f * _uiScale);
            float border = Mathf.Max(1f, Mathf.Round(_uiScale));
            float w = sz.x + padX;
            float h = sz.y + padY;
            float minX = edge + w * 0.5f;
            float maxX = Mathf.Max(minX, Screen.width - edge - w * 0.5f);
            float minY = edge + h * 0.5f;
            float maxY = Mathf.Max(minY, Screen.height - edge - h * 0.5f);
            float halfW = Mathf.Max(1f, (maxX - minX) * 0.5f);
            float halfH = Mathf.Max(1f, (maxY - minY) * 0.5f);

            float sx = Mathf.Abs(dx) > 0.0001f ? halfW / Mathf.Abs(dx) : float.MaxValue;
            float sy = Mathf.Abs(dy) > 0.0001f ? halfH / Mathf.Abs(dy) : float.MaxValue;
            float s = Mathf.Min(sx, sy);

            float centerX = Mathf.Clamp(cx + dx * s, minX, maxX);
            float centerY = Mathf.Clamp(cy + dy * s, minY, maxY);
            Rect r = new Rect(centerX - w * 0.5f, centerY - h * 0.5f, w, h);

            if (OverlapsHudStatus(r, Mathf.Round(4f * _uiScale)))
            {
                r.y = Mathf.Clamp(_lastHudStatusRect.yMax + Mathf.Round(8f * _uiScale), edge, Mathf.Max(edge, Screen.height - h - edge));
            }

            DrawBorderedBox(r, _texPillBg, _texCream, border);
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
                float padX = Mathf.Round(18f * _uiScale);
                float minW = Mathf.Round(180f * _uiScale);
                float w = Mathf.Min(Mathf.Max(minW, sz.x + padX), Screen.width * 0.55f);
                float h = Mathf.Round(24f * _uiScale);
                float gap = Mathf.Round(6f * _uiScale);
                float marginX = Mathf.Round(14f * _uiScale);
                float marginY = Mathf.Round(16f * _uiScale);
                float y = Screen.height - marginY - h - visibleIndex * (h + gap);
                if (_chatOpen)
                {
                    y -= Mathf.Round(42f * _uiScale);
                }
                Rect r = new Rect(marginX, y, w, h);
                float border = Mathf.Max(1f, Mathf.Round(_uiScale));
                float textInset = Mathf.Round(8f * _uiScale);

                GUI.color = new Color(1f, 1f, 1f, alpha);
                DrawBorderedBox(r, _texPillBg, _texCream, border);
                GUI.Label(new Rect(r.x + textInset, r.y, r.width - textInset * 1.5f, r.height), gc, _styleToast);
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
                    FocusAndInput.UnlockCursor = false;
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
                DoSendChat();
            }
        }

        private static void DrawDirectIpTextPrompt()
        {
            float w = Mathf.Min(360f, Screen.width - 32f);
            float h = 92f;
            Rect r = new Rect((Screen.width - w) * 0.5f, (Screen.height - h) * 0.5f, w, h);
            _rectTextPromptBox = r;
            DrawBorderedBox(r, _texBg, _texCream, 2f);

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
                    CoopNativeMenu.CloseTextPrompt();
                    ev.Use();
                    return;
                }
            }

            GUI.Label(new Rect(r.x + 12f, r.y + 10f, w - 24f, 20f), "ENTER IP:PORT OR LOBBY CODE", _styleLabelBold);
            _rectTextPromptField = new Rect(r.x + 12f, r.y + 34f, w - 24f, 24f);
            GUI.SetNextControlName("ObraDinnCoop_DirectPrompt");
            CoopNativeMenu.TextPromptValue = GUI.TextField(_rectTextPromptField, CoopNativeMenu.TextPromptValue, 64, _styleField);

            if (CoopNativeMenu.ConsumeFocusTextPromptNextGui())
            {
                GUI.FocusControl("ObraDinnCoop_DirectPrompt");
                _syntheticFocusedField = "directPrompt";
            }

            float btnW = (w - 32f) * 0.5f;
            _rectTextPromptOkBtn = new Rect(r.x + 12f, r.y + 62f, btnW, 22f);
            _rectTextPromptCancelBtn = new Rect(r.x + 20f + btnW, r.y + 62f, btnW, 22f);
            if (GUI.Button(_rectTextPromptOkBtn, "JOIN", _styleButton) || submit)
            {
                CoopNativeMenu.SubmitTextPrompt();
            }
            else if (GUI.Button(_rectTextPromptCancelBtn, "CANCEL", _styleButton))
            {
                CoopNativeMenu.CloseTextPrompt();
            }
        }

        private static void DoSendChat()
        {
            string trimmed = _chatDraft != null ? _chatDraft.Trim() : string.Empty;
            if (!string.IsNullOrEmpty(trimmed))
            {
                SessionManager.SendChat(trimmed);
            }
            _chatDraft = string.Empty;
            _chatOpen = false;
            _syntheticFocusedField = string.Empty;
            FocusAndInput.UnlockCursor = false;
            FocusAndInput.BlockGameInputForOneFrame();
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
            if (CoopNativeMenu.IsTextPromptOpen)
            {
                if (_rectTextPromptOkBtn.Contains(pt)) CoopNativeMenu.SubmitTextPrompt();
                else if (_rectTextPromptCancelBtn.Contains(pt)) CoopNativeMenu.CloseTextPrompt();
                else if (_rectTextPromptField.Contains(pt)) _syntheticFocusedField = "directPrompt";
                return;
            }
            if (_chatOpen)
            {
                if (_rectQuickChatSendBtn.Contains(pt)) DoSendChat();
                else if (_rectQuickChatField.Contains(pt)) _syntheticFocusedField = "quickChat";
                else if (!_rectQuickChatBar.Contains(pt)) _syntheticFocusedField = string.Empty;
            }
        }

        private static void ApplySyntheticTypeText(string text)
        {
            if (string.IsNullOrEmpty(text) || !IsCapturingInput)
            {
                return;
            }
            string target = CoopNativeMenu.IsTextPromptOpen ? "directPrompt" : "quickChat";
            if (!string.IsNullOrEmpty(_syntheticFocusedField))
            {
                target = _syntheticFocusedField;
            }
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '\b') ApplySyntheticBackspace(target);
                else if (ch == '\r' || ch == '\n') ApplySyntheticOverlayKey(KeyCode.Return);
                else if (ch >= 32 && ch < 127)
                {
                    if (target == "directPrompt")
                    {
                        if (CoopNativeMenu.TextPromptValue.Length < 64)
                            CoopNativeMenu.TextPromptValue += ch;
                    }
                    else
                    {
                        if (_chatDraft.Length < 200)
                            _chatDraft += ch;
                    }
                }
            }
        }

        private static void ApplySyntheticBackspace(string target)
        {
            if (target == "directPrompt")
            {
                string v = CoopNativeMenu.TextPromptValue;
                if (!string.IsNullOrEmpty(v)) CoopNativeMenu.TextPromptValue = v.Substring(0, v.Length - 1);
            }
            else if (!string.IsNullOrEmpty(_chatDraft))
            {
                _chatDraft = _chatDraft.Substring(0, _chatDraft.Length - 1);
            }
        }

        private static void ApplySyntheticOverlayKey(KeyCode key)
        {
            if (key == KeyCode.Escape)
            {
                if (CoopNativeMenu.IsTextPromptOpen)
                {
                    CoopNativeMenu.CloseTextPrompt();
                    return;
                }
                _chatOpen = false;
                _syntheticFocusedField = string.Empty;
                FocusAndInput.UnlockCursor = false;
                FocusAndInput.BlockGameInputForOneFrame();
                return;
            }
            if (key == KeyCode.Backspace)
            {
                ApplySyntheticBackspace(CoopNativeMenu.IsTextPromptOpen ? "directPrompt" : "quickChat");
                return;
            }
            if (key == KeyCode.Return || key == KeyCode.KeypadEnter)
            {
                if (CoopNativeMenu.IsTextPromptOpen) CoopNativeMenu.SubmitTextPrompt();
                else if (_chatOpen) DoSendChat();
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
            GUI.DrawTexture(new Rect(x - 6f, y - 1f, 13f, 3f), _texBg);
            GUI.DrawTexture(new Rect(x - 1f, y - 6f, 3f, 13f), _texBg);
            GUI.DrawTexture(new Rect(x - 5f, y, 11f, 1f), _texCream);
            GUI.DrawTexture(new Rect(x, y - 5f, 1f, 11f), _texCream);
        }

        private static void HandleSteamHosted()
        {
            AddToast("Steam lobby open. Invite a friend via Pause / Title -> Co-op.");
        }

        private static void HandleSteamInvite(string friend)
        {
            AddToast(friend + " invited you. Open Title / Pause -> Co-op to join.");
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
        }

        private static bool IsPauseMenuOpen()
        {
            try
            {
                return SettingsMenu.it != null && SettingsMenu.it.mode == SettingsMenu.Mode.Pause && SettingsMenu.it.gameObject.activeInHierarchy;
            }
            catch
            {
                return false;
            }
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
            if (_texHighlightBg != null) { UnityEngine.Object.Destroy(_texHighlightBg); _texHighlightBg = null; }
            if (_texCream != null) { UnityEngine.Object.Destroy(_texCream); _texCream = null; }
            if (_texInputBg != null) { UnityEngine.Object.Destroy(_texInputBg); _texInputBg = null; }
            if (_texBtnBg != null) { UnityEngine.Object.Destroy(_texBtnBg); _texBtnBg = null; }
            if (_texBtnHover != null) { UnityEngine.Object.Destroy(_texBtnHover); _texBtnHover = null; }
        }

        private static void EnsureStyles()
        {
            int curH = Screen.height;
            float wantScale = Mathf.Clamp(curH / 720f, 1.0f, 2.25f);
            if (_stylesBuilt && _texBg != null && _lastBuiltScreenHeight == curH)
            {
                return;
            }
            _lastBuiltScreenHeight = curH;
            _uiScale = wantScale;

            if (_texBg == null)
            {
                _texBg = MakeTex(ColBg);
                _texPillBg = MakeTex(ColPillBg);
                _texHighlightBg = MakeTex(ColHighlightBg);
                _texCream = MakeTex(ColCream);
                _texInputBg = MakeTex(ColInputBg);
                _texBtnBg = MakeTex(ColBtnBg);
                _texBtnHover = MakeTex(ColBtnHover);
            }

            int baseFont = Mathf.RoundToInt(12f * _uiScale);
            int smallFont = Mathf.RoundToInt(11f * _uiScale);

            _styleLabel = new GUIStyle(GUI.skin.label);
            _styleLabel.fontSize = baseFont;
            _styleLabel.normal.textColor = ColCream;
            _styleLabel.wordWrap = false;
            _styleLabel.clipping = TextClipping.Clip;

            _styleLabelBold = new GUIStyle(_styleLabel);
            _styleLabelBold.fontStyle = FontStyle.Bold;

            _styleLabelMuted = new GUIStyle(_styleLabel);
            _styleLabelMuted.normal.textColor = ColMuted;

            _styleButton = new GUIStyle(GUI.skin.button);
            _styleButton.fontSize = smallFont;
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
            _styleField.fontSize = baseFont;
            _styleField.normal.background = _texInputBg;
            _styleField.normal.textColor = ColCream;
            _styleField.focused.background = _texInputBg;
            _styleField.focused.textColor = ColCream;
            _styleField.padding = new RectOffset(4, 4, 2, 2);

            _stylePill = new GUIStyle(_styleLabel);
            _stylePill.alignment = TextAnchor.MiddleCenter;
            _stylePill.fontStyle = FontStyle.Bold;
            _stylePill.fontSize = smallFont;

            _styleWorldTag = new GUIStyle(_styleLabel);
            _styleWorldTag.alignment = TextAnchor.MiddleCenter;
            _styleWorldTag.fontStyle = FontStyle.Bold;
            _styleWorldTag.fontSize = smallFont;

            _styleToast = new GUIStyle(_styleLabel);
            _styleToast.alignment = TextAnchor.MiddleLeft;
            _styleToast.fontSize = smallFont;

            _stylesBuilt = true;
        }
    }
}
