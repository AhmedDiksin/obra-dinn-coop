using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using ObraDinnCoop.Bridge;
using ObraDinnCoop.Net;
using ObraDinnCoop.Steam;
using ObraDinnCoop.Sync;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace ObraDinnCoop.UI
{
    /// <summary>
    /// Native in-game Co-op menu embedded directly inside Obra Dinn's Title and Pause menus
    /// using cloned native buttons and ListPanel. Fully navigable by controller (D-pad/Stick, A/B, LB/RB)
    /// and mouse/keyboard with zero floating external menu window.
    /// </summary>
    public static class CoopNativeMenu
    {
        private enum Submenu
        {
            Root,
            Friends,
            DirectConnect,
            Controls
        }

        private sealed class HostContext
        {
            public bool IsTitle;
            public TitleRoot TitleRoot;
            public SettingsMenu SettingsMenu;
            public PageTemplate PageTemplate;
            public AudioKit AudioKit;
            public Button CoopButton;
            public Text CoopButtonText;
            public ListPanel ListPanel;
        }

        private static bool _initialized;
        private static HostContext _activeHost;
        private static Submenu _activeSubmenu = Submenu.Root;
        private static bool _menuOpen;
        private static bool _refreshQueued;
        private static float _nextAutoRefreshAt;
        private static bool _suppressOnItemClose;
        private static string _lastRenderedSpecSig = string.Empty;

        // Cached reflection fields for TitleRoot & SettingsMenu internals.
        private static FieldInfo _fiTitleSettingsMenu;
        private static FieldInfo _fiSettingsListPanel;
        private static FieldInfo _fiSettingsAudioKit;
        private static FieldInfo _fiSettingsPageTemplate;
        private static FieldInfo _fiListPanelSpec;
        private static FieldInfo _fiListPanelButtons;
        private static FieldInfo _fiListPanelCurPage;
        private static FieldInfo _fiListPanelNumItemsPerPage;
        private static bool _reflectionResolved;

        // Optional minimal single-line keyboard prompt (ONLY when user chooses "Enter IP or Code...").
        private static bool _textPromptOpen;
        private static string _textPromptValue = string.Empty;
        private static bool _focusTextPromptNextGui;

        // Saved Direct Connect port presets (controller-friendly cycling!).
        private static readonly int[] PortPresets = new int[] { 27777, 27778, 27779, 27780, 27015 };
        private static int _portIndex;
        private static string _lastDirectIp = "127.0.0.1";

        private static readonly Dictionary<int, HostContext> _hosts = new Dictionary<int, HostContext>();

        public static bool IsOpen { get { return _menuOpen; } }
        public static bool IsTextPromptOpen { get { return _textPromptOpen; } }
        public static string TextPromptValue { get { return _textPromptValue; } set { _textPromptValue = value ?? string.Empty; } }

        public static void Initialize()
        {
            if (_initialized)
            {
                return;
            }
            _initialized = true;
            ResolveReflection();
            Plugin.PatchModule(typeof(CoopNativeMenu), "CoopNativeMenu");
            RegisterBridgeVerbs();

            SessionManager.OnPeerConnected += OnStateChanged;
            SessionManager.OnPeerDisconnected += OnStateChanged;
            SteamService.OnReady += OnStateChanged;
            SteamService.OnLobbyHosted += OnStateChanged;
            SteamService.OnInviteReceived += OnInviteChanged;
            SteamService.OnLobbyFailed += OnSteamError;
            Plugin.LogInfo("CoopNativeMenu initialized.");
        }

        public static void Shutdown()
        {
            if (!_initialized)
            {
                return;
            }
            _initialized = false;
            SessionManager.OnPeerConnected -= OnStateChanged;
            SessionManager.OnPeerDisconnected -= OnStateChanged;
            SteamService.OnReady -= OnStateChanged;
            SteamService.OnLobbyHosted -= OnStateChanged;
            SteamService.OnInviteReceived -= OnInviteChanged;
            SteamService.OnLobbyFailed -= OnSteamError;
            _menuOpen = false;
            _textPromptOpen = false;
            _activeHost = null;
            _hosts.Clear();
        }

        private static void OnStateChanged()
        {
            _refreshQueued = true;
        }

        private static void OnStateChanged(string a, byte b)
        {
            _refreshQueued = true;
        }

        private static void OnInviteChanged(string from)
        {
            _refreshQueued = true;
        }

        private static void OnSteamError(string err)
        {
            _refreshQueued = true;
        }

        private static void ResolveReflection()
        {
            if (_reflectionResolved)
            {
                return;
            }
            _reflectionResolved = true;
            BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            _fiTitleSettingsMenu = typeof(TitleRoot).GetField("settingsMenu", flags);
            _fiSettingsListPanel = typeof(SettingsMenu).GetField("listPanel", flags);
            _fiSettingsAudioKit = typeof(SettingsMenu).GetField("audioKit", flags);
            _fiSettingsPageTemplate = typeof(SettingsMenu).GetField("pageTemplate", flags);
            _fiListPanelSpec = typeof(ListPanel).GetField("spec", flags);
            _fiListPanelButtons = typeof(ListPanel).GetField("listButtons", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            _fiListPanelCurPage = typeof(ListPanel).GetField("curPage", flags);
            _fiListPanelNumItemsPerPage = typeof(ListPanel).GetField("numItemsPerPage", flags);
        }

        public static void Tick()
        {
            if (!_initialized)
            {
                return;
            }

            // Close menu automatically if the host GameObject was destroyed or deactivated (e.g. scene switch).
            if (_menuOpen && (_activeHost == null || _activeHost.ListPanel == null || _activeHost.PageTemplate == null || !_activeHost.PageTemplate.gameObject.activeInHierarchy))
            {
                _menuOpen = false;
                _textPromptOpen = false;
                _activeHost = null;
            }

            // Update dynamic button label (e.g. "CO-OP *" when invited, "CO-OP (1)" when connected).
            foreach (KeyValuePair<int, HostContext> kv in _hosts)
            {
                HostContext ctx = kv.Value;
                if (ctx != null && ctx.CoopButtonText != null && ctx.CoopButton != null && ctx.CoopButton.gameObject.activeInHierarchy)
                {
                    string want = GetCoopButtonLabel();
                    if (ctx.CoopButtonText.text != want)
                    {
                        ctx.CoopButtonText.text = want;
                    }
                }
            }

            if (_menuOpen && !_textPromptOpen && _activeHost != null)
            {
                // Keep friends/status fresh while the native Co-op ListPanel is open.
                float now = Time.realtimeSinceStartup;
                if (_refreshQueued || (now >= _nextAutoRefreshAt && (_activeSubmenu == Submenu.Friends || (_activeSubmenu == Submenu.Root && (SessionManager.IsConnected || SteamService.IsBusy)))))
                {
                    _refreshQueued = false;
                    _nextAutoRefreshAt = now + 1.5f;
                    OpenSubmenu(_activeSubmenu, true);
                }
            }
        }

        public static bool TryOpenActiveContext()
        {
            if (_menuOpen)
            {
                CloseMenu(true);
                return true;
            }

            string scene = GetActiveSceneName();
            if (string.Equals(scene, "Title", StringComparison.Ordinal) || UnityEngine.Object.FindObjectOfType<TitleRoot>() != null)
            {
                TitleRoot tr = UnityEngine.Object.FindObjectOfType<TitleRoot>();
                if (tr != null && tr.titleOceanPageTemplate != null && tr.titleOceanPageTemplate.gameObject.activeInHierarchy)
                {
                    HostContext ctx = EnsureTitleHost(tr);
                    if (ctx != null)
                    {
                        OpenMenu(ctx, Submenu.Root);
                        return true;
                    }
                }
            }
            if (SettingsMenu.it != null && SettingsMenu.it.mode == SettingsMenu.Mode.Pause && SettingsMenu.it.gameObject.activeInHierarchy)
            {
                HostContext ctx = EnsurePauseHost(SettingsMenu.it);
                if (ctx != null)
                {
                    OpenMenu(ctx, Submenu.Root);
                    return true;
                }
            }
            return false;
        }

        public static bool CloseTextPrompt()
        {
            if (!_textPromptOpen)
            {
                return false;
            }
            _textPromptOpen = false;
            FocusAndInput.BlockGameInputForOneFrame();
            if (_activeHost != null && _activeHost.ListPanel != null)
            {
                _activeHost.ListPanel.SetCurrentSelection();
            }
            return true;
        }

        public static void SubmitTextPrompt()
        {
            string val = (_textPromptValue ?? string.Empty).Trim();
            _textPromptOpen = false;
            FocusAndInput.BlockGameInputForOneFrame();
            if (string.IsNullOrEmpty(val))
            {
                if (_activeHost != null && _activeHost.ListPanel != null)
                {
                    _activeHost.ListPanel.SetCurrentSelection();
                }
                return;
            }

            ulong lobby;
            if (SteamService.TryParseLobbyId(val, out lobby))
            {
                SessionManager.JoinSteam(lobby);
                CoopOverlayUI.AddToast("Joining Steam lobby...");
                CloseMenu(true);
                return;
            }

            string host = val;
            int port = PortPresets[_portIndex];
            string parsedHost;
            int parsedPort;
            if (CoopConfig.TryParseHostPort(val, out parsedHost, out parsedPort))
            {
                host = parsedHost;
                port = parsedPort;
            }
            _lastDirectIp = host;
            SessionManager.Join(host, port);
            CoopOverlayUI.AddToast("Joining " + host + ":" + port + "...");
            CloseMenu(true);
        }

        public static void SetFocusTextPromptNextGui()
        {
            _focusTextPromptNextGui = true;
        }

        public static bool ConsumeFocusTextPromptNextGui()
        {
            if (_focusTextPromptNextGui)
            {
                _focusTextPromptNextGui = false;
                return true;
            }
            return false;
        }

        public static bool HandleBackOrPauseIfOpen(bool isPauseButton)
        {
            if (!_menuOpen)
            {
                return false;
            }
            if (_textPromptOpen)
            {
                CloseTextPrompt();
                return true;
            }
            PlaySound(_activeHost, "popup-close");
            if (isPauseButton)
            {
                CloseMenu(true);
                return true;
            }
            if (_activeSubmenu != Submenu.Root)
            {
                OpenSubmenu(Submenu.Root, false);
                return true;
            }
            CloseMenu(true);
            return true;
        }

        private static string GetCoopButtonLabel()
        {
            if (SteamService.HasInvite && !SessionManager.IsConnected)
            {
                return "CO-OP (!)";
            }
            if (SessionManager.IsConnected)
            {
                return "CO-OP (ON)";
            }
            if (SessionManager.State == SessionState.Hosting || SessionManager.State == SessionState.Connecting)
            {
                return "CO-OP (...)";
            }
            return "CO-OP";
        }

        private static void OpenMenu(HostContext ctx, Submenu submenu)
        {
            if (ctx == null || ctx.ListPanel == null || ctx.PageTemplate == null)
            {
                return;
            }
            _activeHost = ctx;
            _menuOpen = true;
            _textPromptOpen = false;
            _lastRenderedSpecSig = string.Empty;
            ctx.PageTemplate.interactable = false;
            if (ctx.CoopButton != null)
            {
                ctx.CoopButton.interactable = false;
            }
            PlaySound(ctx, "popup-open");
            OpenSubmenu(submenu, false);
        }

        private static void CloseMenu(bool playCloseSound)
        {
            HostContext ctx = _activeHost;
            _menuOpen = false;
            _textPromptOpen = false;
            _activeSubmenu = Submenu.Root;
            _activeHost = null;
            _lastRenderedSpecSig = string.Empty;

            if (ctx != null)
            {
                if (ctx.ListPanel != null && ctx.ListPanel.gameObject.activeSelf)
                {
                    ctx.ListPanel.gameObject.SetActive(false);
                }
                if (ctx.PageTemplate != null)
                {
                    ctx.PageTemplate.interactable = true;
                    if (ctx.CoopButton != null)
                    {
                        ctx.CoopButton.interactable = true;
                    }
                    if (ctx.CoopButton != null && ctx.CoopButton.isActiveAndEnabled)
                    {
                        SelectionHelper.SetCurrent(ctx.CoopButton);
                    }
                }
                if (playCloseSound)
                {
                    PlaySound(ctx, "popup-close");
                }
            }
        }

        private static string GetSelectedItemKey(ListPanel lp)
        {
            if (lp == null || lp.curSpec == null || lp.curSpec.items == null)
            {
                return string.Empty;
            }
            int idx = lp.selectedIndex;
            try
            {
                GameObject selGo = EventSystem.current != null ? EventSystem.current.currentSelectedGameObject : null;
                if (selGo != null && _fiListPanelButtons != null)
                {
                    List<ListButton> btns = _fiListPanelButtons.GetValue(lp) as List<ListButton>;
                    int curPage = _fiListPanelCurPage != null ? (int)_fiListPanelCurPage.GetValue(lp) : 0;
                    int perPage = _fiListPanelNumItemsPerPage != null ? (int)_fiListPanelNumItemsPerPage.GetValue(lp) : 0;
                    if (btns != null)
                    {
                        for (int i = 0; i < btns.Count; i++)
                        {
                            if (btns[i] != null && btns[i].button != null && btns[i].button.gameObject == selGo)
                            {
                                idx = curPage * perPage + i;
                                break;
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            if (idx >= 0 && idx < lp.curSpec.items.Count && lp.curSpec.items[idx] != null && lp.curSpec.items[idx].texts != null && lp.curSpec.items[idx].texts.Length > 0)
            {
                return ExtractSelectionKey(lp.curSpec.items[idx].texts[0]);
            }
            return string.Empty;
        }

        private static string ExtractSelectionKey(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }
            int colon = text.IndexOf(':');
            if (colon > 0)
            {
                return text.Substring(0, colon);
            }
            int paren = text.IndexOf(" (", StringComparison.Ordinal);
            if (paren > 0)
            {
                return text.Substring(0, paren);
            }
            return text;
        }

        private static string BuildSpecSignature(Submenu submenu, ListPanel.Spec spec)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.Append((int)submenu).Append('|').Append(spec.title ?? string.Empty);
            if (spec.items != null)
            {
                for (int i = 0; i < spec.items.Count; i++)
                {
                    ListPanel.Item it = spec.items[i];
                    sb.Append('\n');
                    if (it != null)
                    {
                        sb.Append(it.grey ? 'g' : 'a');
                        if (it.texts != null)
                        {
                            for (int c = 0; c < it.texts.Length; c++)
                            {
                                sb.Append('\t').Append(it.texts[c] ?? string.Empty);
                            }
                        }
                    }
                }
            }
            return sb.ToString();
        }

        private static void OpenSubmenu(Submenu submenu, bool preserveIndex)
        {
            if (_activeHost == null || _activeHost.ListPanel == null)
            {
                return;
            }
            bool sameSubmenu = preserveIndex && _activeSubmenu == submenu && _activeHost.ListPanel.isOpen;
            string prevKey = sameSubmenu ? GetSelectedItemKey(_activeHost.ListPanel) : string.Empty;
            int prevIndex = sameSubmenu ? _activeHost.ListPanel.selectedIndex : 0;
            _activeSubmenu = submenu;
            _nextAutoRefreshAt = Time.realtimeSinceStartup + 1.5f;

            ListPanel.Spec spec = BuildSpec(submenu);
            string sig = BuildSpecSignature(submenu, spec);
            if (sameSubmenu && string.Equals(sig, _lastRenderedSpecSig, StringComparison.Ordinal))
            {
                return;
            }
            _lastRenderedSpecSig = sig;

            int firstSelectable = 0;
            for (int i = 0; i < spec.items.Count; i++)
            {
                if (spec.items[i] != null && !spec.items[i].grey)
                {
                    firstSelectable = i;
                    break;
                }
            }
            int chosenIndex = firstSelectable;
            if (sameSubmenu && !string.IsNullOrEmpty(prevKey))
            {
                bool matched = false;
                for (int i = 0; i < spec.items.Count; i++)
                {
                    ListPanel.Item it = spec.items[i];
                    if (it != null && !it.grey && it.texts != null && it.texts.Length > 0
                        && string.Equals(ExtractSelectionKey(it.texts[0]), prevKey, StringComparison.Ordinal))
                    {
                        chosenIndex = i;
                        matched = true;
                        break;
                    }
                }
                if (!matched && spec.items.Count > 0)
                {
                    int clamped = Mathf.Clamp(prevIndex, 0, spec.items.Count - 1);
                    chosenIndex = (spec.items[clamped] != null && !spec.items[clamped].grey) ? clamped : firstSelectable;
                }
            }
            else if (preserveIndex && spec.items.Count > 0)
            {
                int clamped = Mathf.Clamp(prevIndex, 0, spec.items.Count - 1);
                chosenIndex = (spec.items[clamped] != null && !spec.items[clamped].grey) ? clamped : firstSelectable;
            }
            spec.selectedIndex = chosenIndex;
            spec.outsideAlpha = 1.0f;
            spec.manualBackHandling = true;
            spec.onItemSelected = HandleItemSelected;

            _suppressOnItemClose = true;
            _activeHost.ListPanel.transform.SetAsLastSibling();
            // Ensure the dim backdrop spans the full canvas cleanly at widescreen resolutions.
            if (_activeHost.ListPanel.outsideImage != null)
            {
                RectTransform outRt = _activeHost.ListPanel.outsideImage.rectTransform;
                if (outRt != null)
                {
                    outRt.anchorMin = Vector2.zero;
                    outRt.anchorMax = Vector2.one;
                    outRt.offsetMin = new Vector2(-400f, -200f);
                    outRt.offsetMax = new Vector2(400f, 200f);
                }
            }
            _activeHost.ListPanel.playOpenCloseSounds = false;
            _activeHost.ListPanel.Open(spec, ListPanel.Mode.Normal);
            _suppressOnItemClose = false;
        }

        private static ListPanel.Spec BuildSpec(Submenu submenu)
        {
            switch (submenu)
            {
                case Submenu.Friends:
                    return BuildFriendsSpec();
                case Submenu.DirectConnect:
                    return BuildDirectConnectSpec();
                case Submenu.Controls:
                    return BuildControlsSpec();
                default:
                    return BuildRootSpec();
            }
        }

        private static ListPanel.Spec BuildRootSpec()
        {
            string title = "CO-OP";
            if (SessionManager.IsConnected)
            {
                // Quantize RTT to 5ms buckets so normal 1-2ms jitter never forces ListPanel redraws.
                int rtt = ((int)Math.Round(SessionManager.RttMs / 5.0)) * 5;
                title = "CO-OP - " + rtt + " MS";
            }
            else if (SteamService.IsHostingLobby)
            {
                title = "CO-OP - HOSTING";
            }
            else if (SessionManager.State == SessionState.Hosting)
            {
                title = "CO-OP - UDP HOST";
            }

            ListPanel.Spec spec = new ListPanel.Spec(null, title, null);

            if (SteamService.HasInvite && !SessionManager.IsConnected)
            {
                AddAction(spec, "Accept Invite from " + SteamService.InviteFrom, delegate
                {
                    SteamService.AcceptInvite();
                    CloseMenu(false);
                });
                AddAction(spec, "Dismiss Invite", delegate
                {
                    SteamService.ClearInvite();
                    OpenSubmenu(Submenu.Root, false);
                });
            }

            if (SessionManager.IsConnected)
            {
                string peerNick = string.IsNullOrEmpty(SessionManager.PeerNick) ? "Partner" : SessionManager.PeerNick;
                string pScene = CoopOverlayUI.FormatSceneDisplay(RemotePlayerPuppet.CurrentScene);
                string held = PlayerSync.GetHeldStateLabel(RemotePlayerPuppet.CurrentHeldState);
                spec.items.Add(new ListPanel.Item(peerNick + " - " + pScene + " (" + held + ")", null, false, true));

                if (BookSync.PartnerBookOpen && !string.Equals(GetActiveSceneName(), "Title", StringComparison.Ordinal))
                {
                    string lbl = string.IsNullOrEmpty(BookSync.PartnerPageLabel) ? "Logbook" : BookSync.PartnerPageLabel;
                    AddAction(spec, "Follow Partner's Book (" + lbl + ")", delegate
                    {
                        bool fromPause = _activeHost != null && !_activeHost.IsTitle;
                        CloseMenu(false);
                        BookSync.FollowPartnerBookNow(fromPause);
                    });
                }

                AddAction(spec, BookSync.FollowPartnerPage ? "Auto-Follow Book: ON" : "Auto-Follow Book: OFF", delegate
                {
                    BookSync.SetFollowPartnerPage(!BookSync.FollowPartnerPage);
                    CoopOverlayUI.AddToast(BookSync.FollowPartnerPage ? "Auto-follow Logbook: ON" : "Auto-follow Logbook: OFF");
                    OpenSubmenu(Submenu.Root, true);
                });

                AddAction(spec, CoopOverlayUI.ShowHudPill ? "Corner Status HUD: ON" : "Corner Status HUD: OFF", delegate
                {
                    CoopOverlayUI.SetShowHudPill(!CoopOverlayUI.ShowHudPill);
                    OpenSubmenu(Submenu.Root, true);
                });

                AddAction(spec, "Resync State", delegate
                {
                    if (SessionManager.IsHost)
                    {
                        SessionManager.SendFullSnapshot();
                        CoopOverlayUI.AddToast("Sent full state snapshot.");
                    }
                    else
                    {
                        SessionManager.RequestResync();
                        CoopOverlayUI.AddToast("Requested full state resync.");
                    }
                    CloseMenu(true);
                });

                if (SteamService.IsHostingLobby)
                {
                    AddSteamHostActions(spec);
                }

                AddAction(spec, "Disconnect", delegate
                {
                    SessionManager.Disconnect();
                    CoopOverlayUI.AddToast("Disconnected from co-op.");
                    OpenSubmenu(Submenu.Root, false);
                });
            }
            else
            {
                if (SteamService.State == SteamState.Starting)
                {
                    spec.items.Add(new ListPanel.Item("Steam: Connecting...", null, false, true));
                }
                else if (SteamService.State == SteamState.Failed)
                {
                    AddAction(spec, "Retry Steam (" + ShortError(SteamService.Error) + ")", delegate
                    {
                        SteamService.Retry();
                        OpenSubmenu(Submenu.Root, false);
                    });
                }
                else if (SteamService.IsBusy)
                {
                    spec.items.Add(new ListPanel.Item("Waiting for Steam...", null, false, true));
                }
                else if (SteamService.IsHostingLobby)
                {
                    AddSteamHostActions(spec);
                    AddAction(spec, "Steam Friends (" + SteamService.GetOnlineFriends().Count + ")", delegate
                    {
                        OpenSubmenu(Submenu.Friends, false);
                    });
                }
                else if (SteamService.IsReady)
                {
                    AddAction(spec, "Host on Steam", delegate
                    {
                        SessionManager.HostSteam();
                        OpenSubmenu(Submenu.Root, false);
                    });
                    AddAction(spec, "Steam Friends (" + SteamService.GetOnlineFriends().Count + ")", delegate
                    {
                        OpenSubmenu(Submenu.Friends, false);
                    });
                }

                if (SessionManager.State == SessionState.Hosting || SessionManager.State == SessionState.Connecting)
                {
                    AddAction(spec, "Stop Hosting / Cancel", delegate
                    {
                        SessionManager.Disconnect();
                        CoopOverlayUI.AddToast("Co-op session stopped.");
                        OpenSubmenu(Submenu.Root, false);
                    });
                }

                AddAction(spec, "Direct IP or Code...", delegate
                {
                    OpenSubmenu(Submenu.DirectConnect, false);
                });

                AddAction(spec, CoopOverlayUI.ShowHudPill ? "Corner Status HUD: ON" : "Corner Status HUD: OFF", delegate
                {
                    CoopOverlayUI.SetShowHudPill(!CoopOverlayUI.ShowHudPill);
                    OpenSubmenu(Submenu.Root, true);
                });
            }

            AddAction(spec, "Controls", delegate
            {
                OpenSubmenu(Submenu.Controls, false);
            });
            AddAction(spec, "Back", delegate
            {
                CloseMenu(true);
            });

            return spec;
        }

        private static void AddSteamHostActions(ListPanel.Spec spec)
        {
            if (SteamService.CanUseOverlay)
            {
                AddAction(spec, "Invite Friend via Steam...", delegate
                {
                    SteamService.OpenInviteOverlay();
                });
            }
            AddAction(spec, "Copy Lobby Code", delegate
            {
                GUIUtility.systemCopyBuffer = SteamService.LobbyId.ToString();
                CoopOverlayUI.AddToast("Lobby code copied.");
            });
        }

        private static ListPanel.Spec BuildFriendsSpec()
        {
            ListPanel.Spec spec = new ListPanel.Spec(null, "STEAM FRIENDS", null);
            List<SteamFriend> friends = SteamService.GetOnlineFriends();
            if (friends.Count == 0)
            {
                spec.items.Add(new ListPanel.Item("No friends online", null, false, true));
            }
            else
            {
                for (int i = 0; i < friends.Count; i++)
                {
                    SteamFriend f = friends[i];
                    if (f.Lobby != 0 && !SessionManager.IsHost)
                    {
                        SteamFriend joinTarget = f;
                        AddAction(spec, f.Name + "  [JOIN]", delegate
                        {
                            SessionManager.JoinSteam(joinTarget.Lobby);
                            CoopOverlayUI.AddToast("Joining " + joinTarget.Name + "...");
                            CloseMenu(false);
                        });
                    }
                    else
                    {
                        SteamFriend inviteTarget = f;
                        AddAction(spec, f.Name + "  [INVITE]", delegate
                        {
                            if (!SteamService.IsHostingLobby && !SteamService.IsBusy)
                            {
                                SessionManager.HostSteam();
                            }
                            SteamService.InviteFriend(inviteTarget.Id);
                            CoopOverlayUI.AddToast("Invited " + inviteTarget.Name + ".");
                        });
                    }
                }
            }
            AddAction(spec, "Back", delegate
            {
                OpenSubmenu(Submenu.Root, false);
            });
            return spec;
        }

        private static ListPanel.Spec BuildDirectConnectSpec()
        {
            int port = PortPresets[_portIndex];
            ListPanel.Spec spec = new ListPanel.Spec(null, "DIRECT CONNECT", null);

            AddAction(spec, "Host UDP (Port " + port + ")", delegate
            {
                SessionManager.Host(port);
                CoopOverlayUI.AddToast("Hosting on UDP port " + port);
                OpenSubmenu(Submenu.Root, false);
            });

            string clip = string.Empty;
            try { clip = (GUIUtility.systemCopyBuffer ?? string.Empty).Trim(); } catch { }
            ulong clipLobby;
            string clipHost;
            int clipPort;
            if (!string.IsNullOrEmpty(clip) && (SteamService.TryParseLobbyId(clip, out clipLobby) || CoopConfig.TryParseHostPort(clip, out clipHost, out clipPort)))
            {
                string target = clip;
                AddAction(spec, "Join Clipboard (" + ShortLabel(target, 20) + ")", delegate
                {
                    ulong l;
                    string h;
                    int p;
                    if (SteamService.TryParseLobbyId(target, out l))
                    {
                        SessionManager.JoinSteam(l);
                        CoopOverlayUI.AddToast("Joining Steam lobby...");
                    }
                    else if (CoopConfig.TryParseHostPort(target, out h, out p))
                    {
                        _lastDirectIp = h;
                        SessionManager.Join(h, p);
                        CoopOverlayUI.AddToast("Joining " + h + ":" + p + "...");
                    }
                    CloseMenu(false);
                });
            }

            AddAction(spec, "Join " + _lastDirectIp + ":" + port, delegate
            {
                SessionManager.Join(_lastDirectIp, port);
                CoopOverlayUI.AddToast("Joining " + _lastDirectIp + ":" + port + "...");
                CloseMenu(false);
            });

            AddAction(spec, "Port: " + port + " (Cycle)", delegate
            {
                _portIndex = (_portIndex + 1) % PortPresets.Length;
                OpenSubmenu(Submenu.DirectConnect, true);
            });

            AddAction(spec, "Enter IP or Lobby Code...", delegate
            {
                _textPromptValue = !string.IsNullOrEmpty(clip) && clip.Length <= 64 ? clip : (_lastDirectIp + ":" + port);
                _textPromptOpen = true;
                _focusTextPromptNextGui = true;
                OpenSubmenu(Submenu.DirectConnect, true);
            });

            AddAction(spec, "Back", delegate
            {
                OpenSubmenu(Submenu.Root, false);
            });
            return spec;
        }

        private static ListPanel.Spec BuildControlsSpec()
        {
            ListPanel.Spec spec = new ListPanel.Spec(null, "CO-OP CONTROLS", null);
            spec.alignments = new TextAnchor[] { TextAnchor.MiddleLeft, TextAnchor.MiddleRight };
            spec.items.Add(new ListPanel.Item(new string[] { "Follow Book / Ping", "R3 / F" }, null, false, true));
            spec.items.Add(new ListPanel.Item(new string[] { "Ping Clue / Portrait", "L3 / G" }, null, false, true));
            spec.items.Add(new ListPanel.Item(new string[] { "Quick Chat", "T" }, null, false, true));
            spec.items.Add(new ListPanel.Item(new string[] { "Toggle Corner HUD", "F9" }, null, false, true));
            spec.items.Add(new ListPanel.Item(new string[] { "Co-op Menu", "Title / Pause" }, null, false, true));
            spec.items.Add(new ListPanel.Item(new string[] { "Back", string.Empty }, (Action)delegate
            {
                OpenSubmenu(Submenu.Root, false);
            }, false, false));
            return spec;
        }

        private static void AddAction(ListPanel.Spec spec, string label, Action action)
        {
            spec.items.Add(new ListPanel.Item(label, action, false, false));
        }

        private static void HandleItemSelected(ListPanel.Spec spec, ListPanel.Item item)
        {
            if (_suppressOnItemClose)
            {
                return;
            }
            if (item == null)
            {
                // Back / clicked outside.
                if (_activeSubmenu != Submenu.Root)
                {
                    PlaySound(_activeHost, "popup-close");
                    OpenSubmenu(Submenu.Root, false);
                }
                else
                {
                    CloseMenu(true);
                }
                return;
            }
            Action act = item.data as Action;
            if (act != null)
            {
                PlaySound(_activeHost, "tap");
                act();
            }
            else
            {
                // Info row clicked - keep menu open.
                OpenSubmenu(_activeSubmenu, true);
            }
        }

        private static string ShortError(string err)
        {
            if (string.IsNullOrEmpty(err)) return "Unavailable";
            return err.Length > 20 ? err.Substring(0, 17) + "..." : err;
        }

        private static string ShortLabel(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Length > max ? s.Substring(0, max - 3) + "..." : s;
        }

        private static void PlaySound(HostContext ctx, string soundId)
        {
            if (ctx != null && ctx.AudioKit != null)
            {
                try { ctx.AudioKit.Play(soundId); } catch { }
            }
        }

        private static string GetActiveSceneName()
        {
            try
            {
                Scene s = SceneManager.GetActiveScene();
                return s.IsValid() ? (s.name ?? string.Empty) : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        // ---- Native Button & ListPanel Cloning ----

        private static HostContext EnsureTitleHost(TitleRoot tr)
        {
            if (tr == null || tr.titleOceanPageTemplate == null)
            {
                return null;
            }
            int key = tr.GetInstanceID();
            HostContext existing;
            if (_hosts.TryGetValue(key, out existing) && existing.CoopButton != null && existing.ListPanel != null)
            {
                return existing;
            }

            try
            {
                ResolveReflection();
                PageTemplate pt = tr.titleOceanPageTemplate;
                PageItem settingsItem = pt.FindPageItem("settings");
                PageItem quitItem = pt.FindPageItem("quit");
                PageItem beginItem = pt.FindPageItem("begin");
                if (settingsItem == null || settingsItem.selectable == null)
                {
                    return null;
                }

                SettingsMenu sm = _fiTitleSettingsMenu != null ? (_fiTitleSettingsMenu.GetValue(tr) as SettingsMenu) : null;
                if (sm == null)
                {
                    sm = tr.GetComponentInChildren<SettingsMenu>(true);
                }
                ListPanel templateList = null;
                if (sm != null)
                {
                    templateList = _fiSettingsListPanel != null ? (_fiSettingsListPanel.GetValue(sm) as ListPanel) : null;
                    if (templateList == null)
                    {
                        // SettingsMenu starts inactive on Title, so its Init() hasn't populated the private field yet.
                        templateList = sm.GetComponentInChildren<ListPanel>(true);
                    }
                }
                if (templateList == null)
                {
                    Plugin.LogWarning("EnsureTitleHost: could not find ListPanel template under TitleRoot.");
                    return null;
                }

                // Log exact native button hierarchy for diagnostics.
                RectTransform dbgB = beginItem != null ? (beginItem.transform as RectTransform) : null;
                RectTransform dbgS = settingsItem.transform as RectTransform;
                RectTransform dbgQ = quitItem != null ? (quitItem.transform as RectTransform) : null;
                Plugin.LogInfo(string.Format(
                    "Title buttons: begin={0} settings={1} quit={2} parent={3} lg={4} listPanel={5}",
                    dbgB != null ? dbgB.anchoredPosition.ToString() : "null",
                    dbgS != null ? dbgS.anchoredPosition.ToString() : "null",
                    dbgQ != null ? dbgQ.anchoredPosition.ToString() : "null",
                    settingsItem.transform.parent != null ? settingsItem.transform.parent.name : "null",
                    settingsItem.transform.parent != null && settingsItem.transform.parent.GetComponent<LayoutGroup>() != null,
                    templateList.name));

                // Clone the native "BEGIN" bordered text button on TitleOcean (settings/quit are icon-only buttons).
                PageItem sourceBtnItem = (beginItem != null && beginItem.gameObject != null && beginItem.GetComponentInChildren<Button>(true) != null && beginItem.GetComponentInChildren<Text>(true) != null)
                    ? beginItem
                    : settingsItem;
                GameObject btnGo = UnityEngine.Object.Instantiate(sourceBtnItem.gameObject, sourceBtnItem.transform.parent, false);
                btnGo.name = "ObraDinnCoop_TitleButton";
                btnGo.SetActive(true);

                // Strip PageItem/LocalizedUi from all children so PageTemplate.Refresh won't hide or overwrite our button.
                PageItem[] clonedPis = btnGo.GetComponentsInChildren<PageItem>(true);
                for (int i = 0; i < clonedPis.Length; i++)
                {
                    clonedPis[i].id = string.Empty;
                    clonedPis[i].staticStringId = string.Empty;
                    UnityEngine.Object.Destroy(clonedPis[i]);
                }
                LocalizedUi[] locs = btnGo.GetComponentsInChildren<LocalizedUi>(true);
                for (int i = 0; i < locs.Length; i++)
                {
                    UnityEngine.Object.Destroy(locs[i]);
                }

                Button btn = btnGo.GetComponentInChildren<Button>(true);
                Text txt = btnGo.GetComponentInChildren<Text>(true);
                if (btn == null || txt == null)
                {
                    Plugin.LogWarning("EnsureTitleHost: cloned button missing Button or Text (btn=" + (btn != null) + ", txt=" + (txt != null) + ").");
                    UnityEngine.Object.Destroy(btnGo);
                    return null;
                }
                txt.text = GetCoopButtonLabel();
                btn.interactable = true;

                // Position cleanly above BEGIN (same X column, zero overlap with logo, ocean reflection, or credit).
                RectTransform bgRt = beginItem != null ? (beginItem.transform as RectTransform) : null;
                RectTransform bRt = btnGo.transform as RectTransform;
                if (bgRt != null && bRt != null)
                {
                    float btnH = Mathf.Max(bgRt.rect.height, bgRt.sizeDelta.y);
                    if (btnH < 30f) btnH = 52f;
                    // On TitleOcean (960x540 / 800x450 canvas), BEGIN sits around (150, -170); stack CO-OP neatly above it.
                    bRt.anchorMin = bgRt.anchorMin;
                    bRt.anchorMax = bgRt.anchorMax;
                    bRt.pivot = bgRt.pivot;
                    bRt.sizeDelta = bgRt.sizeDelta;
                    bRt.anchoredPosition = new Vector2(bgRt.anchoredPosition.x, bgRt.anchoredPosition.y + btnH + 14f);
                    // Wait: if canvas height puts BEGIN near bottom, also keep CO-OP cleanly below the ship horizon.
                    Plugin.LogInfo(string.Format("Title CO-OP button placed at {0} (BEGIN={1}, size={2})",
                        bRt.anchoredPosition, bgRt.anchoredPosition, bgRt.sizeDelta));
                }

                // Also keep Title CO-OP button enabled even when TitleOcean PageTemplate has no explicit ref to it.
                btnGo.transform.SetAsLastSibling();

                // Clone ListPanel directly under TitleRoot canvas (so it works even while settingsMenu is inactive).
                Transform canvasParent = pt.transform.parent != null ? pt.transform.parent : (pt.canvas != null ? pt.canvas.transform : pt.transform);
                GameObject listGo = UnityEngine.Object.Instantiate(templateList.gameObject, canvasParent, false);
                listGo.name = "ObraDinnCoop_TitleListPanel";
                listGo.SetActive(false);
                ListPanel lp = listGo.GetComponent<ListPanel>();
                lp.audioKit = tr.audioKit;
                lp.playOpenCloseSounds = false;

                HostContext ctx = new HostContext();
                ctx.IsTitle = true;
                ctx.TitleRoot = tr;
                ctx.PageTemplate = pt;
                ctx.AudioKit = tr.audioKit;
                ctx.CoopButton = btn;
                ctx.CoopButtonText = txt;
                ctx.ListPanel = lp;
                _hosts[key] = ctx;

                btn.onClick = new Button.ButtonClickedEvent();
                btn.onClick.AddListener(delegate
                {
                    if (!Monitor.blackingOut)
                    {
                        OpenMenu(ctx, Submenu.Root);
                    }
                });

                RebuildVerticalNavigation(pt, btn);
                Plugin.LogInfo("Injected native CO-OP button into Title menu.");
                return ctx;
            }
            catch (Exception ex)
            {
                Plugin.LogError("EnsureTitleHost failed: " + ex);
                return null;
            }
        }

        private static HostContext EnsurePauseHost(SettingsMenu sm)
        {
            if (sm == null || sm.mode != SettingsMenu.Mode.Pause)
            {
                return null;
            }
            int key = sm.GetInstanceID();
            HostContext existing;
            if (_hosts.TryGetValue(key, out existing) && existing.CoopButton != null && existing.ListPanel != null)
            {
                // Re-apply 3-button bottom row spacing because SettingsMenu.Refresh() resets holder-done.position.
                ApplyPauseButtonRowLayout(existing.PageTemplate, existing.CoopButton);
                return existing;
            }

            try
            {
                ResolveReflection();
                PageTemplate pt = _fiSettingsPageTemplate != null ? (_fiSettingsPageTemplate.GetValue(sm) as PageTemplate) : sm.GetComponent<PageTemplate>();
                ListPanel templateList = _fiSettingsListPanel != null ? (_fiSettingsListPanel.GetValue(sm) as ListPanel) : null;
                if (templateList == null)
                {
                    templateList = sm.GetComponentInChildren<ListPanel>(true);
                }
                AudioKit audioKit = _fiSettingsAudioKit != null ? (_fiSettingsAudioKit.GetValue(sm) as AudioKit) : null;
                if (pt == null || templateList == null)
                {
                    Plugin.LogWarning("EnsurePauseHost: missing PageTemplate or ListPanel.");
                    return null;
                }

                PageItem controlsItem = pt.FindPageItem("controls");
                PageItem doneItem = pt.FindPageItem("holder-done");
                PageItem quitItem = pt.FindPageItem("holder-quit");
                PageItem sourceItem = controlsItem;
                if (sourceItem == null)
                {
                    for (int i = 0; i < pt.pageItems.Count; i++)
                    {
                        if (pt.pageItems[i] != null && pt.pageItems[i].isButton)
                        {
                            sourceItem = pt.pageItems[i];
                            break;
                        }
                    }
                }
                if (sourceItem == null)
                {
                    return null;
                }

                // Clone holder-quit (it is a crisp native serif text button; holder-done is a checkmark icon with no Text).
                GameObject btnTemplate = (quitItem != null && quitItem.GetComponentInChildren<Button>(true) != null && quitItem.GetComponentInChildren<Text>(true) != null)
                    ? quitItem.gameObject
                    : sourceItem.gameObject;

                // Place right next to holder-quit / holder-done on the bottom row of Pause menu.
                GameObject btnGo = UnityEngine.Object.Instantiate(btnTemplate, btnTemplate.transform.parent, false);
                btnGo.name = "ObraDinnCoop_PauseButton";
                btnGo.SetActive(true);

                PageItem[] pis = btnGo.GetComponentsInChildren<PageItem>(true);
                for (int i = 0; i < pis.Length; i++)
                {
                    pis[i].id = string.Empty;
                    pis[i].staticStringId = string.Empty;
                    UnityEngine.Object.Destroy(pis[i]);
                }
                LocalizedUi[] locs = btnGo.GetComponentsInChildren<LocalizedUi>(true);
                for (int i = 0; i < locs.Length; i++)
                {
                    UnityEngine.Object.Destroy(locs[i]);
                }

                Button btn = btnGo.GetComponentInChildren<Button>(true);
                Text txt = btnGo.GetComponentInChildren<Text>(true);
                if (btn == null || txt == null)
                {
                    Plugin.LogWarning("EnsurePauseHost: cloned Pause button missing Button or Text.");
                    UnityEngine.Object.Destroy(btnGo);
                    return null;
                }
                txt.text = GetCoopButtonLabel();
                btn.interactable = true;

                // Clone ListPanel directly under Pause canvas so SettingsMenu.state never conflicts.
                Transform canvasParent = templateList.transform.parent;
                GameObject listGo = UnityEngine.Object.Instantiate(templateList.gameObject, canvasParent, false);
                listGo.name = "ObraDinnCoop_PauseListPanel";
                listGo.SetActive(false);
                ListPanel lp = listGo.GetComponent<ListPanel>();
                lp.audioKit = audioKit;
                lp.playOpenCloseSounds = false;

                HostContext ctx = new HostContext();
                ctx.IsTitle = false;
                ctx.SettingsMenu = sm;
                ctx.PageTemplate = pt;
                ctx.AudioKit = audioKit;
                ctx.CoopButton = btn;
                ctx.CoopButtonText = txt;
                ctx.ListPanel = lp;
                _hosts[key] = ctx;

                // Position cleanly between Quit To Title and checkmark on Pause menu bottom row.
                ApplyPauseButtonRowLayout(pt, btn);

                btn.onClick = new Button.ButtonClickedEvent();
                btn.onClick.AddListener(delegate
                {
                    if (!Monitor.blackingOut)
                    {
                        OpenMenu(ctx, Submenu.Root);
                    }
                });

                RebuildPauseNavigation(pt, quitItem, doneItem, btn);
                Plugin.LogInfo("Injected native CO-OP button into Pause menu.");
                return ctx;
            }
            catch (Exception ex)
            {
                Plugin.LogError("EnsurePauseHost failed: " + ex);
                return null;
            }
        }

        private static void ApplyPauseButtonRowLayout(PageTemplate pt, Button coopBtn)
        {
            if (pt == null || coopBtn == null)
            {
                return;
            }
            PageItem doneItem = pt.FindPageItem("holder-done");
            PageItem quitItem = pt.FindPageItem("holder-quit");
            Transform holder = coopBtn.transform.parent != null && coopBtn.transform.parent.name.StartsWith("ObraDinnCoop_")
                ? coopBtn.transform.parent
                : coopBtn.transform;
            RectTransform bRt = holder as RectTransform;
            if (doneItem != null && quitItem != null && bRt != null)
            {
                RectTransform dRt = doneItem.transform as RectTransform;
                RectTransform qRt = quitItem.transform as RectTransform;
                if (dRt != null && qRt != null)
                {
                    float y = dRt.anchoredPosition.y;
                    qRt.anchoredPosition = new Vector2(-180f, y);
                    bRt.anchorMin = qRt.anchorMin;
                    bRt.anchorMax = qRt.anchorMax;
                    bRt.pivot = qRt.pivot;
                    bRt.sizeDelta = qRt.sizeDelta;
                    bRt.anchoredPosition = new Vector2(12f, y);
                    dRt.anchoredPosition = new Vector2(180f, y);
                }
            }
        }

        private static void RebuildVerticalNavigation(PageTemplate pt, Button added)
        {
            List<Button> buttons = new List<Button>();
            for (int i = 0; i < pt.selectableInfos.Count; i++)
            {
                Button b = pt.selectableInfos[i].selectable as Button;
                if (b != null && b.isActiveAndEnabled && b != added && !buttons.Contains(b))
                {
                    buttons.Add(b);
                }
            }
            if (added != null && !buttons.Contains(added))
            {
                buttons.Add(added);
            }

            // Sort top-to-bottom by screen/world Y so D-pad/stick order always matches visual order.
            buttons.Sort(delegate(Button a, Button b)
            {
                return b.transform.position.y.CompareTo(a.transform.position.y);
            });

            for (int i = 0; i < buttons.Count; i++)
            {
                Navigation nav = new Navigation();
                nav.mode = Navigation.Mode.Explicit;
                nav.selectOnUp = i > 0 ? buttons[i - 1] : buttons[buttons.Count - 1];
                nav.selectOnDown = i < buttons.Count - 1 ? buttons[i + 1] : buttons[0];
                buttons[i].navigation = nav;
            }
            // Note: Do NOT add our cloned button to pt.selectableInfos because its cloned PageItem
            // was intentionally stripped/destroyed; OpenMenu/CloseMenu manage CoopButton.interactable directly.
        }

        private static void RebuildPauseNavigation(PageTemplate pt, PageItem quitItem, PageItem doneItem, Button coopBtn)
        {
            Button quitBtn = quitItem != null ? (quitItem.GetComponentInChildren<Button>(true)) : null;
            Button doneBtn = doneItem != null ? (doneItem.GetComponentInChildren<Button>(true)) : null;
            if (coopBtn == null || quitBtn == null || doneBtn == null)
            {
                RebuildVerticalNavigation(pt, coopBtn);
                return;
            }

            // Wire horizontal navigation cleanly on the bottom row: Quit <-> Co-op <-> Resume.
            Navigation qNav = quitBtn.navigation;
            Navigation cNav = new Navigation();
            Navigation dNav = doneBtn.navigation;

            qNav.mode = Navigation.Mode.Explicit;
            dNav.mode = Navigation.Mode.Explicit;
            cNav.mode = Navigation.Mode.Explicit;

            qNav.selectOnRight = coopBtn;
            cNav.selectOnLeft = quitBtn;
            cNav.selectOnRight = doneBtn;
            cNav.selectOnUp = qNav.selectOnUp != null ? qNav.selectOnUp : dNav.selectOnUp;
            cNav.selectOnDown = qNav.selectOnDown != null ? qNav.selectOnDown : dNav.selectOnDown;
            dNav.selectOnLeft = coopBtn;

            quitBtn.navigation = qNav;
            coopBtn.navigation = cNav;
            doneBtn.navigation = dNav;
        }

        private static void RegisterBridgeVerbs()
        {
            CoopBridgeServer.Register("ui.coopMenu", delegate(Dictionary<string, object> p)
            {
                string action = global::ObraDinnCoop.Bridge.SimpleJson.GetString(p, "action", "status");
                if (action == "open")
                {
                    TryOpenActiveContext();
                }
                else if (action == "openPause")
                {
                    // Activate additive Pause scene just like Game.Update does on Esc/Start.
                    MethodInfo mi = typeof(Game).GetMethod("ActivateScene", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                    Scene pauseScene = SceneManager.GetSceneByName("Pause");
                    if (mi != null && pauseScene.IsValid() && pauseScene.isLoaded)
                    {
                        mi.Invoke(null, new object[] { pauseScene });
                    }
                }
                else if (action == "close")
                {
                    CloseMenu(false);
                }
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["open"] = _menuOpen;
                res["submenu"] = _activeSubmenu.ToString();
                res["textPromptOpen"] = _textPromptOpen;
                res["scene"] = GetActiveSceneName();
                return res;
            });
        }

        // ---- Harmony Patches ----

        [HarmonyPatch(typeof(TitleRoot), "Refresh")]
        private static class PatchTitleRootRefresh
        {
            private static void Postfix(TitleRoot __instance)
            {
                EnsureTitleHost(__instance);
            }
        }

        [HarmonyPatch(typeof(TitleRoot), "Update")]
        private static class PatchTitleRootUpdate
        {
            private static bool Prefix()
            {
                if (!_menuOpen || _activeHost == null || !_activeHost.IsTitle)
                {
                    return true;
                }
                if (_textPromptOpen)
                {
                    return false;
                }
                if (RInput.GetButtonDown(10))
                {
                    HandleBackOrPauseIfOpen(false);
                    return false;
                }
                if (RInput.GetButtonDown(27))
                {
                    HandleBackOrPauseIfOpen(true);
                    return false;
                }
                return true;
            }
        }

        [HarmonyPatch(typeof(SettingsMenu), "Refresh")]
        private static class PatchSettingsMenuRefresh
        {
            private static void Postfix(SettingsMenu __instance)
            {
                if (__instance != null && __instance.mode == SettingsMenu.Mode.Pause)
                {
                    EnsurePauseHost(__instance);
                }
            }
        }

        [HarmonyPatch(typeof(SettingsMenu), "Update")]
        private static class PatchSettingsMenuUpdate
        {
            private static bool Prefix()
            {
                if (!_menuOpen || _activeHost == null || _activeHost.IsTitle)
                {
                    return true;
                }
                if (_textPromptOpen)
                {
                    return false;
                }
                if (RInput.GetButtonDown(10))
                {
                    HandleBackOrPauseIfOpen(false);
                    return false;
                }
                if (RInput.GetButtonDown(27))
                {
                    HandleBackOrPauseIfOpen(true);
                    return false;
                }
                return false;
            }
        }
    }
}
