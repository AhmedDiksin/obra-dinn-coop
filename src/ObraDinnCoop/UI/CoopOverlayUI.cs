using System;
using System.Collections.Generic;
using ObraDinnCoop.Net;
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

        private static bool _initialized;
        private static bool _panelOpen;
        private static bool _chatOpen;
        private static bool _focusChatNextGui;

        private static string _hostPortText = "27777";
        private static string _joinIpText = "127.0.0.1";
        private static string _joinPortText = "27777";
        private static string _nickText = "Inspector";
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

        public static void Initialize()
        {
            if (_initialized)
            {
                return;
            }
            _initialized = true;
            _nickText = string.IsNullOrEmpty(CoopConfig.Nick) ? "Inspector" : CoopConfig.Nick;

            SessionManager.OnPeerConnected += HandlePeerConnected;
            SessionManager.OnPeerDisconnected += HandlePeerDisconnected;
            SessionManager.OnChatReceived += HandleChatReceived;
            PlayerSync.OnToast += AddToast;
            WorldSync.OnToast += AddToast;
            BookSync.OnToast += AddToast;
            MemorySync.OnToast += AddToast;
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

            _panelOpen = false;
            _chatOpen = false;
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
        }

        public static void Tick()
        {
            if (!_initialized)
            {
                return;
            }

            // Toggle main Co-op panel on F8.
            if (Input.GetKeyDown(KeyCode.F8))
            {
                _panelOpen = !_panelOpen;
                if (_panelOpen)
                {
                    _nickText = string.IsNullOrEmpty(CoopConfig.Nick) ? "Inspector" : CoopConfig.Nick;
                }
                else
                {
                    _chatOpen = false;
                }
                FocusAndInput.UnlockCursor = _panelOpen || _chatOpen;
            }

            // Quick-open chat input with T when connected and not already typing.
            if (Input.GetKeyDown(KeyCode.T) && SessionManager.IsConnected && !IsCapturingInput)
            {
                _chatOpen = true;
                _focusChatNextGui = true;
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

            // World-to-screen partner & ping labels (hidden inside the logbook overlay).
            if (!bookOpen && !RemotePlayerPuppet.IsNonPlayScene(GetActiveSceneName()))
            {
                DrawWorldLabels();
            }

            // Always-light corner status pill when connected.
            if (SessionManager.IsConnected)
            {
                DrawStatusPill();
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

        private static void DrawStatusPill()
        {
            string peerNick = string.IsNullOrEmpty(SessionManager.PeerNick) ? "Partner" : SessionManager.PeerNick;
            string pScene = FormatSceneDisplay(RemotePlayerPuppet.CurrentScene);
            string held = PlayerSync.GetHeldStateLabel(RemotePlayerPuppet.CurrentHeldState);
            int rtt = (int)Math.Round(SessionManager.RttMs);

            string text = string.Format("CO-OP | {0}: {1} ({2}) | {3} ms", peerNick, pScene, held, rtt);
            Vector2 size = _stylePill.CalcSize(new GUIContent(text));
            float w = size.x + 18f;
            float h = 24f;
            Rect r = new Rect(Screen.width - w - 12f, 12f, w, h);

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

            if (RemotePlayerPuppet.IsVisible)
            {
                string nick = string.IsNullOrEmpty(SessionManager.PeerNick) ? "Partner" : SessionManager.PeerNick;
                DrawProjectedTag(cam, RemotePlayerPuppet.HeadWorldPosition, "[" + nick + "]");
            }

            List<PlayerSync.ActiveCluePing> pings = PlayerSync.GetActivePingsForUI();
            for (int i = 0; i < pings.Count; i++)
            {
                PlayerSync.ActiveCluePing p = pings[i];
                if (p == null) continue;
                DrawProjectedTag(cam, p.Position + new Vector3(0f, 1.85f, 0f), "[PING: " + p.Label + "]");
            }
        }

        private static void DrawProjectedTag(Camera cam, Vector3 worldPos, string text)
        {
            Vector3 sp = cam.WorldToScreenPoint(worldPos);
            if (sp.z <= 0.1f || sp.z > 49f)
            {
                return;
            }
            if (sp.x < 0f || sp.x > Screen.width || sp.y < 0f || sp.y > Screen.height)
            {
                return;
            }

            Vector2 sz = _styleWorldTag.CalcSize(new GUIContent(text));
            float w = sz.x + 10f;
            float h = sz.y + 4f;
            float guiX = Mathf.Clamp(sp.x - w * 0.5f, 4f, Screen.width - w - 4f);
            float guiY = Mathf.Clamp((Screen.height - sp.y) - h, 4f, Screen.height - h - 4f);
            Rect r = new Rect(guiX, guiY, w, h);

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
                    FocusAndInput.UnlockCursor = _panelOpen;
                    ev.Use();
                    return;
                }
            }

            GUI.Label(new Rect(r.x + 8f, r.y + 6f, 44f, 22f), "CHAT:", _styleLabelBold);
            GUI.SetNextControlName("ObraDinnCoop_QuickChat");
            _chatDraft = GUI.TextField(new Rect(r.x + 54f, r.y + 6f, w - 122f, 22f), _chatDraft, 200, _styleField);

            if (_focusChatNextGui)
            {
                _focusChatNextGui = false;
                GUI.FocusControl("ObraDinnCoop_QuickChat");
            }

            if (GUI.Button(new Rect(r.x + w - 62f, r.y + 6f, 54f, 22f), "SEND", _styleButton) || submit)
            {
                string trimmed = _chatDraft != null ? _chatDraft.Trim() : string.Empty;
                if (!string.IsNullOrEmpty(trimmed))
                {
                    SessionManager.SendChat(trimmed);
                }
                _chatDraft = string.Empty;
                _chatOpen = false;
                FocusAndInput.UnlockCursor = _panelOpen;
            }
        }

        private static void DrawCoopPanel()
        {
            float w = 360f;
            float h = 452f;
            Rect r = new Rect(16f, 16f, w, h);
            DrawBorderedBox(r, _texBg, _texCream, 1f);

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
            GUI.Label(new Rect(x, y + 2f, 68f, 20f), "NICK:", _styleLabel);
            string newNick = GUI.TextField(new Rect(x + 70f, y, innerW - 70f, 22f), _nickText, 24, _styleField);
            if (newNick != _nickText)
            {
                _nickText = newNick;
                CoopConfig.SetNick(_nickText);
            }
            y += 28f;

            // Host row
            GUI.Label(new Rect(x, y + 2f, 68f, 20f), "HOST PORT:", _styleLabel);
            _hostPortText = GUI.TextField(new Rect(x + 70f, y, 90f, 22f), _hostPortText, 5, _styleField);
            if (GUI.Button(new Rect(x + 168f, y, innerW - 168f, 22f), "HOST", _styleButton))
            {
                CoopConfig.SetNick(_nickText);
                int port = ParsePort(_hostPortText, 27777);
                _hostPortText = port.ToString();
                SessionManager.Host(port);
                AddToast("Hosting on UDP port " + port);
            }
            y += 28f;

            // Join row
            GUI.Label(new Rect(x, y + 2f, 68f, 20f), "JOIN IP:", _styleLabel);
            _joinIpText = GUI.TextField(new Rect(x + 70f, y, 118f, 22f), _joinIpText, 64, _styleField);
            _joinPortText = GUI.TextField(new Rect(x + 192f, y, 56f, 22f), _joinPortText, 5, _styleField);
            if (GUI.Button(new Rect(x + 252f, y, innerW - 252f, 22f), "JOIN", _styleButton))
            {
                CoopConfig.SetNick(_nickText);
                int port = ParsePort(_joinPortText, 27777);
                _joinPortText = port.ToString();
                string ip = string.IsNullOrEmpty(_joinIpText) ? "127.0.0.1" : _joinIpText.Trim();
                SessionManager.Join(ip, port);
                AddToast("Joining " + ip + ":" + port + "...");
            }
            y += 28f;

            // Disconnect / Resync buttons
            float halfW = (innerW - 8f) * 0.5f;
            if (GUI.Button(new Rect(x, y, halfW, 22f), "DISCONNECT", _styleButton))
            {
                SessionManager.Disconnect();
                AddToast("Disconnected from co-op session.");
            }
            if (GUI.Button(new Rect(x + halfW + 8f, y, halfW, 22f), "RESYNC", _styleButton))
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
            y += 30f;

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
                    string.Format("ROLE: {0}  |  PORT: {1}  |  RTT: {2} ms", role, SessionManager.LocalPort, rtt), _styleLabel);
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

            Event ev = Event.current;
            bool sendPanelChat = false;
            if (ev != null && ev.type == EventType.KeyDown &&
                (ev.keyCode == KeyCode.Return || ev.keyCode == KeyCode.KeypadEnter) &&
                GUI.GetNameOfFocusedControl() == "ObraDinnCoop_PanelChat")
            {
                sendPanelChat = true;
                ev.Use();
            }

            GUI.SetNextControlName("ObraDinnCoop_PanelChat");
            _chatDraft = GUI.TextField(new Rect(x, y, innerW - 64f, 22f), _chatDraft, 200, _styleField);
            if (GUI.Button(new Rect(x + innerW - 58f, y, 58f, 22f), "SEND", _styleButton) || sendPanelChat)
            {
                string trimmed = _chatDraft != null ? _chatDraft.Trim() : string.Empty;
                if (!string.IsNullOrEmpty(trimmed))
                {
                    SessionManager.SendChat(trimmed);
                    _chatScroll.y = 99999f;
                }
                _chatDraft = string.Empty;
            }
            y += 28f;

            GUI.Label(new Rect(x, y, innerW, 18f), "F8 Menu | G Ping Clue | T Chat", _styleLabelMuted);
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
