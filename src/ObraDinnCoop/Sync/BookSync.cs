using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using ObraDinnCoop.Bridge;
using ObraDinnCoop.Net;
using ObraDinnCoop.UI;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace ObraDinnCoop.Sync
{
    public static class BookSync
    {
        public static event Action<string> OnToast;

        private const byte RevealKindPage = 1;
        private const byte RevealKindChapter = 2;
        private const byte RevealKindChart = 3;
        private const float RevealBarrierTimeoutSeconds = 45.0f;
        private const float PartnerFateToastDebounceSeconds = 2.5f;
        private const float FocusPollIntervalSeconds = 0.10f;

        // In-Logbook partner focus & portrait ping kinds (strictly spoiler-safe separation:
        // Face targets never map to true Manifest names; Manifest rows never map to true Faces).
        public const byte FocusKindNone = 0;
        public const byte FocusKindFace = 1;
        public const byte FocusKindManifestName = 2;
        public const byte FocusKindMoment = 3;
        public const byte FocusKindChapter = 4;
        public const byte FocusKindPage = 5;
        public const byte FolioSourceNone = 255;
        public const float BookPingLifetimeSeconds = 8.0f;

        public sealed class BookFocusState
        {
            public byte Kind;
            public string TargetId = string.Empty;
            public string PageId = string.Empty;
            public byte FolioSource = FolioSourceNone;
            public string FolioContextId = string.Empty;
            public bool IsEditing;
            public float UpdatedRealTime;
        }

        public sealed class ActiveBookPing
        {
            public uint PingId;
            public byte Kind;
            public string TargetId = string.Empty;
            public string PageId = string.Empty;
            public byte FolioSource = FolioSourceNone;
            public string FolioContextId = string.Empty;
            public string Label = string.Empty;
            public string SenderNick = string.Empty;
            public bool IsLocal;
            public float CreatedRealTime;
        }

        private static bool _initialized;

        // Live partner focus & in-Logbook portrait/entry ping state.
        private static BookFocusState _localFocus = new BookFocusState();
        private static BookFocusState _lastSentFocus = new BookFocusState();
        private static bool _forceResendFocus;
        private static float _nextFocusPollTime;
        private static BookFocusState _partnerFocus = new BookFocusState();
        private static ActiveBookPing _activeBookPing;
        private static uint _nextBookPingSeq = 1;
        private static AudioClip _cachedBookPingClip;
        private static bool _triedBookPingClip;

        // Logbook page-follow state: independent browsing by default with on-command Follow
        // (R3 on controller / F on keyboard) plus optional auto-follow toggle in Co-op menu.
        private static bool _followPartnerPage;
        private static string _lastSentPageId = string.Empty;
        private static string _lastNavPageId = string.Empty;
        private static float _nextPagePollTime;
        private static string _partnerPageId = string.Empty;
        private static string _partnerNavPageId = string.Empty;
        private static string _partnerPageLabel = string.Empty;
        private static float _partnerPageChangedAt = -100f;
        private static float _partnerBookOpenedAt = -100f;
        private static bool _partnerBookOpen;

        // Pending jump target when opening the book on command or waiting for page-turn anim to finish.
        private static string _pendingGoToPageId = string.Empty;
        private static float _pendingGoToDeadline;
        private static bool _pendingGoToFromCommand;
        private static bool _pendingGoToShowToast;
        private static string _pendingGoToLabel = string.Empty;
        private static byte _pendingGoToFolioSource = FolioSourceNone;
        private static string _pendingGoToFolioContextId = string.Empty;
        private static byte _pendingGoToFocusKind = FocusKindNone;
        private static string _pendingGoToFocusTargetId = string.Empty;

        // Post-navigation centering onto a specific folio pin or manifest row once roll anim completes.
        private static byte _pendingCenterKind = FocusKindNone;
        private static string _pendingCenterTargetId = string.Empty;
        private static string _pendingCenterPageId = string.Empty;
        private static float _pendingCenterDeadline;

        public static bool FollowPartnerPage { get { return _followPartnerPage; } }
        public static bool PartnerBookOpen { get { return _partnerBookOpen && !string.IsNullOrEmpty(_partnerPageId); } }
        public static string PartnerPageId { get { return _partnerPageId; } }
        public static string PartnerNavPageId { get { return _partnerNavPageId; } }
        public static string PartnerPageLabel { get { return _partnerPageLabel; } }
        public static float PartnerPageChangedAt { get { return _partnerPageChangedAt; } }
        public static float PartnerBookOpenedAt { get { return _partnerBookOpenedAt; } }
        public static BookFocusState PartnerFocus { get { return _partnerFocus; } }
        public static BookFocusState LocalFocus { get { return _localFocus; } }

        public static ActiveBookPing GetActiveBookPingForDisplay()
        {
            if (_activeBookPing == null)
            {
                return null;
            }
            if ((Time.realtimeSinceStartup - _activeBookPing.CreatedRealTime) >= BookPingLifetimeSeconds)
            {
                _activeBookPing = null;
                return null;
            }
            return _activeBookPing;
        }

        public static bool HasActiveRemoteBookPing()
        {
            ActiveBookPing p = GetActiveBookPingForDisplay();
            return p != null && !p.IsLocal;
        }

        public static void SetFollowPartnerPage(bool follow)
        {
            _followPartnerPage = follow;
            if (follow && PartnerBookOpen)
            {
                string target = GetPartnerFollowTargetPageId();
                if (!string.IsNullOrEmpty(target))
                {
                    QueueGoToPage(target, _partnerPageLabel, false, false);
                }
            }
            else if (!follow && !_pendingGoToFromCommand)
            {
                ClearPendingGoTo();
            }
        }

        public static string GetPartnerFollowTargetPageId()
        {
            if (!_partnerBookOpen)
            {
                return string.Empty;
            }
            if (!string.IsNullOrEmpty(_partnerNavPageId))
            {
                return _partnerNavPageId;
            }
            return _partnerPageId ?? string.Empty;
        }

        public static bool IsLocalOnPartnerPage()
        {
            if (!PartnerBookOpen || !IsBookOpen())
            {
                return false;
            }
            string localId = GetCurrentLocalPageId();
            if (string.IsNullOrEmpty(localId))
            {
                return false;
            }
            if (string.Equals(localId, _partnerPageId, StringComparison.Ordinal))
            {
                return true;
            }
            if (!string.IsNullOrEmpty(_partnerNavPageId) && string.Equals(localId, _partnerNavPageId, StringComparison.Ordinal))
            {
                return true;
            }
            return false;
        }

        public static bool CanFollowPartnerBookNow()
        {
            if (!IsSyncActive() || _inRevealNewPages || _revealBarrierActive)
            {
                return false;
            }
            if (!PartnerBookOpen && !HasActiveRemoteBookPing())
            {
                return false;
            }
            string scene = GetActiveSceneName();
            if (RemotePlayerPuppet.IsNonPlayScene(scene) && !string.Equals(scene, "Pause", StringComparison.Ordinal))
            {
                return false;
            }
            if (HasActiveRemoteBookPing())
            {
                return true;
            }
            return !string.IsNullOrEmpty(GetPartnerFollowTargetPageId());
        }

        public static bool JumpToActiveBookPing(bool fromPauseMenu)
        {
            if (!IsSyncActive())
            {
                return false;
            }
            if (_inRevealNewPages || _revealBarrierActive)
            {
                EmitToast("Wait for Logbook reveal to finish.");
                return false;
            }
            ActiveBookPing ping = GetActiveBookPingForDisplay();
            if (ping == null)
            {
                return false;
            }
            string pageId = !string.IsNullOrEmpty(ping.PageId) ? ping.PageId : GetPartnerFollowTargetPageId();
            if (ping.Kind == FocusKindFace && (string.IsNullOrEmpty(pageId) || pageId == "ChooseFace"))
            {
                pageId = "folio-sketch";
            }
            if (string.IsNullOrEmpty(pageId))
            {
                return false;
            }
            string label = !string.IsNullOrEmpty(ping.Label) ? ping.Label : "Logbook";
            return NavigateBookToTarget(
                fromPauseMenu,
                pageId,
                label,
                ping.FolioSource,
                ping.FolioContextId,
                ping.Kind,
                ping.TargetId,
                true,
                true);
        }

        /// <summary>
        /// Opens the local Logbook if closed and flips to the partner's current page on command.
        /// Supports both turnable pages and rollable folios (Ship Sketch, Roster, Deck Plan, Chart)
        /// without ever revealing or spoiling unrevealed pages.
        /// </summary>
        public static bool FollowPartnerBookNow(bool fromPauseMenu)
        {
            if (!IsSyncActive() || !PartnerBookOpen)
            {
                return false;
            }
            if (_inRevealNewPages || _revealBarrierActive)
            {
                EmitToast("Wait for Logbook reveal to finish.");
                return false;
            }

            string targetId = _partnerPageId;
            byte folioSource = FolioSourceNone;
            string folioCtx = string.Empty;
            byte focusKind = FocusKindNone;
            string focusTarget = string.Empty;

            if (IsSupportedRollablePageId(targetId))
            {
                if (_partnerFocus != null && string.Equals(_partnerFocus.PageId, targetId, StringComparison.Ordinal))
                {
                    folioSource = _partnerFocus.FolioSource;
                    folioCtx = _partnerFocus.FolioContextId ?? string.Empty;
                    focusKind = _partnerFocus.Kind;
                    focusTarget = _partnerFocus.TargetId ?? string.Empty;
                }
            }
            else
            {
                targetId = GetPartnerFollowTargetPageId();
                if (_partnerFocus != null && string.Equals(_partnerFocus.PageId, targetId, StringComparison.Ordinal))
                {
                    focusKind = _partnerFocus.Kind;
                    focusTarget = _partnerFocus.TargetId ?? string.Empty;
                }
            }

            if (string.IsNullOrEmpty(targetId))
            {
                return false;
            }
            string label = string.IsNullOrEmpty(_partnerPageLabel) ? "Logbook" : _partnerPageLabel;
            return NavigateBookToTarget(
                fromPauseMenu,
                targetId,
                label,
                folioSource,
                folioCtx,
                focusKind,
                focusTarget,
                true,
                false);
        }

        private static bool NavigateBookToTarget(
            bool fromPauseMenu,
            string targetId,
            string label,
            byte folioSource,
            string folioContextId,
            byte focusKind,
            string focusTargetId,
            bool showToast,
            bool recenterIfSamePage)
        {
            if (fromPauseMenu && Game.instance != null && string.Equals(GetActiveSceneName(), "Pause", StringComparison.Ordinal))
            {
                try
                {
                    Game.instance.DebugActivatePlayScene();
                }
                catch
                {
                }
            }

            string scene = GetActiveSceneName();
            if (RemotePlayerPuppet.IsNonPlayScene(scene) && !string.Equals(scene, "Pause", StringComparison.Ordinal))
            {
                return false;
            }

            if (!IsBookOpen())
            {
                if (Game.instance == null)
                {
                    return false;
                }
                bool hasBook = false;
                try { hasBook = SaveData.it != null && SaveData.it.HaveWatchAndBook(); } catch { hasBook = false; }
                if (!hasBook)
                {
                    EmitToast("You don't have the Logbook yet.");
                    return false;
                }
                try
                {
                    bool blackingOut = Monitor.blackingOut;
                    if (blackingOut)
                    {
                        return false;
                    }
                    if (Game.instance.dialog != null && Game.instance.dialog.isPlayingFullscreen)
                    {
                        return false;
                    }
                    Game.instance.ShowBook();
                }
                catch (Exception ex)
                {
                    Plugin.LogWarning("NavigateBookToTarget ShowBook error: " + ex.Message);
                    return false;
                }
                QueueGoToPage(targetId, label, true, showToast, folioSource, folioContextId, focusKind, focusTargetId);
                return true;
            }

            string curPage = GetCurrentLocalPageId();
            if (!recenterIfSamePage && string.Equals(curPage, targetId, StringComparison.Ordinal) && !IsSupportedRollablePageId(targetId))
            {
                EmitToast("Already on partner's page (" + label + ").");
                return true;
            }

            QueueGoToPage(targetId, label, true, showToast, folioSource, folioContextId, focusKind, focusTargetId);
            TryFlushPendingGoTo();
            return true;
        }

        // Memory-to-book reveal snap & sync barrier state.
        private static bool _inRevealNewPages;
        private static bool _revealBarrierActive;
        private static string _revealBarrierMomentId = string.Empty;
        private static bool _revealBarrierLocalReady;
        private static bool _revealBarrierRemoteReady;
        private static float _revealBarrierWaitStartTime;
        private static readonly HashSet<string> _guestSpeculativeLocks = new HashSet<string>(StringComparer.Ordinal);
        private static bool _revealBarrierToastShown;
        private static SaveData _lastTutorialSuppressSave;
        private const float RevealWaitToastGraceSeconds = 0.8f;
        private static string _remoteRevealReadyMomentId = string.Empty;
        private static float _remoteRevealReadyAt = -100f;
        private static string _pendingRevealPageMomentId = string.Empty;
        private static string _pendingRevealChartDisasterId = string.Empty;
        private static readonly HashSet<string> _completedRevealMoments = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<KeyValuePair<byte, string>> _deferredRemoteReveals = new List<KeyValuePair<byte, string>>();
        private static float _lastPartnerFateToastAt = -100f;
        private static ExitPortal _deferredOpenPortal;

        // Cached reflection members for Book / Bookmark / BookSpec force-close and live refresh.
        private static bool _bookReflectionResolved;
        private static readonly Dictionary<string, FaceSnapshotEntry> _shadowFaces =
            new Dictionary<string, FaceSnapshotEntry>(StringComparer.Ordinal);
        private static SaveData _shadowSaveInstance;
        private static FieldInfo _fiBookAnim;
        private static FieldInfo _fiAtomQueue;
        private static FieldInfo _fiBookContent;
        private static FieldInfo _fiSkipNextBagCloseSound;
        private static FieldInfo _fiPageSpec;
        private static FieldInfo _fiBookSpec;
        private static FieldInfo _fiBookmark;
        private static FieldInfo _fiFateEditor;
        private static FieldInfo _fiFaceChooser;
        private static FieldInfo _fiPopupStack;
        private static FieldInfo _fiFateEditorFaceData;
        private static FieldInfo _fiFaceChooserNameId;
        private static FieldInfo _fiFolioRemaps;
        private static MethodInfo _miCloseAllPopupsInstantly;
        private static MethodInfo _miCloseTopPopupInstantly;
        private static MethodInfo _miAtomQueueClear;
        private static MethodInfo _miQueueAnim;

        private sealed class FaceSnapshotEntry
        {
            public string Id;
            public string NameId;
            public string FateId;
            public bool MarkedCorrect;
        }

        private sealed class RevealPagesState
        {
            public string MomentId;
            public string DisasterId;
            public bool WasChartRevealed;
        }

        public static void Initialize()
        {
            if (_initialized)
            {
                return;
            }
            _initialized = true;

            ResolveBookReflection();
            Plugin.PatchModule(typeof(BookSync), "BookSync");

            SessionManager.OnMessageReceived += HandleMessage;
            SessionManager.OnSnapshotApplied += HandleSnapshotApplied;
            SessionManager.OnPeerConnected += HandlePeerConnected;
            SessionManager.OnPeerDisconnected += HandlePeerDisconnected;

            RegisterBridgeVerbs();
            Plugin.LogInfo("BookSync initialized.");
        }

        public static void Tick()
        {
            TickRevealBarrier();
            TickBookPageSync();
            TickBookFocusAndPing();
            if (ApplyGuard.IsActive)
            {
                return;
            }
            SaveData save = null;
            try { save = SaveData.it; } catch { }
            if (save != null && (save != _shadowSaveInstance || _shadowFaces.Count == 0))
            {
                SyncShadowFacesFromSave();
            }
            if (save != null && save != _lastTutorialSuppressSave && save.general != null)
            {
                _lastTutorialSuppressSave = save;
                CanonicalState.SuppressAutoTutorials(save.general);
            }
        }

        private static void SyncShadowFacesFromSave()
        {
            SaveData save = null;
            try { save = SaveData.it; } catch { }
            if (save == null || Manifest.it == null)
            {
                return;
            }
            _shadowSaveInstance = save;
            _shadowFaces.Clear();
            int count = Manifest.it.crewCount;
            for (int i = 0; i < count; i++)
            {
                string cid = Manifest.it.GetCrewId(i);
                if (string.IsNullOrEmpty(cid))
                {
                    continue;
                }
                SaveData.FaceDataRo f = save.faceRo[cid];
                FaceSnapshotEntry entry = new FaceSnapshotEntry();
                entry.Id = cid;
                entry.NameId = CanonicalState.NormalizeId(f != null ? f.nameId : null);
                entry.FateId = CanonicalState.NormalizeId(f != null ? f.fateId : null);
                entry.MarkedCorrect = f != null && f.markedCorrect;
                _shadowFaces[cid] = entry;
            }
        }

        public static void Shutdown()
        {
            if (!_initialized)
            {
                return;
            }
            _initialized = false;
            _shadowFaces.Clear();
            _shadowSaveInstance = null;
            _guestSpeculativeLocks.Clear();
            _lastTutorialSuppressSave = null;

            _completedRevealMoments.Clear();
            _deferredRemoteReveals.Clear();
            ClearPartnerPageState();
            ClearBookFocusAndPingState();
            _lastSentPageId = string.Empty;
            _lastNavPageId = string.Empty;
            _followPartnerPage = false;
            ClearPendingGoTo();
            BookFocusOverlay.Shutdown();
            SessionManager.OnMessageReceived -= HandleMessage;
            SessionManager.OnSnapshotApplied -= HandleSnapshotApplied;
            SessionManager.OnPeerConnected -= HandlePeerConnected;
            SessionManager.OnPeerDisconnected -= HandlePeerDisconnected;
            ResetRevealBarrier(true);
        }

        private static void HandlePeerConnected(string peerNick, byte peerId)
        {
            // Force immediate resend so partner learns if we already have the book open.
            _lastSentPageId = "__FORCE_RESEND__";
            _nextPagePollTime = 0f;
            _forceResendFocus = true;
            _nextFocusPollTime = 0f;
        }

        private static void HandlePeerDisconnected()
        {
            _completedRevealMoments.Clear();
            _guestSpeculativeLocks.Clear();
            ClearPartnerPageState();
            ClearBookFocusAndPingState();
            _lastSentPageId = string.Empty;
            _lastNavPageId = string.Empty;
            ClearPendingGoTo();
            ResetRevealBarrier(true);
        }

        private static void ClearBookFocusAndPingState()
        {
            _localFocus = new BookFocusState();
            _lastSentFocus = new BookFocusState();
            _partnerFocus = new BookFocusState();
            _activeBookPing = null;
            _forceResendFocus = false;
            _nextFocusPollTime = 0f;
            ClearPendingCenter();
        }

        private static void ClearPendingCenter()
        {
            _pendingCenterKind = FocusKindNone;
            _pendingCenterTargetId = string.Empty;
            _pendingCenterPageId = string.Empty;
            _pendingCenterDeadline = 0f;
        }

        private static void ClearPartnerPageState()
        {
            _partnerBookOpen = false;
            _partnerPageId = string.Empty;
            _partnerNavPageId = string.Empty;
            _partnerPageLabel = string.Empty;
            _partnerPageChangedAt = -100f;
            _partnerBookOpenedAt = -100f;
            _partnerFocus = new BookFocusState();
        }

        private static void ClearPendingGoTo()
        {
            _pendingGoToPageId = string.Empty;
            _pendingGoToDeadline = 0f;
            _pendingGoToFromCommand = false;
            _pendingGoToShowToast = false;
            _pendingGoToLabel = string.Empty;
            _pendingGoToFolioSource = FolioSourceNone;
            _pendingGoToFolioContextId = string.Empty;
            _pendingGoToFocusKind = FocusKindNone;
            _pendingGoToFocusTargetId = string.Empty;
        }

        private static void QueueGoToPage(string pageId, string label, bool fromCommand, bool showToast)
        {
            QueueGoToPage(pageId, label, fromCommand, showToast, FolioSourceNone, null, FocusKindNone, null);
        }

        private static void QueueGoToPage(
            string pageId,
            string label,
            bool fromCommand,
            bool showToast,
            byte folioSource,
            string folioContextId,
            byte focusKind,
            string focusTargetId)
        {
            if (string.IsNullOrEmpty(pageId))
            {
                return;
            }
            _pendingGoToPageId = pageId;
            _pendingGoToLabel = label ?? string.Empty;
            _pendingGoToFromCommand = fromCommand;
            _pendingGoToShowToast = showToast;
            _pendingGoToFolioSource = folioSource;
            _pendingGoToFolioContextId = folioContextId ?? string.Empty;
            _pendingGoToFocusKind = focusKind;
            _pendingGoToFocusTargetId = focusTargetId ?? string.Empty;
            _pendingGoToDeadline = Time.realtimeSinceStartup + 5.0f;
        }

        private static bool IsSupportedRollablePageId(string pageId)
        {
            return pageId == "folio-sketch"
                || pageId == "scrollable-manifest"
                || pageId == "folio-deck"
                || pageId == "folio-chart";
        }

        private static bool IsNavigableBookPage(BookSpec.PageSpec ps)
        {
            if (ps == null)
            {
                return false;
            }
            if (ps.isRollable)
            {
                return false;
            }
            if (ps.templateId == BookSpec.TemplateId.Desk || ps.templateId == BookSpec.TemplateId.Message || ps.templateId == BookSpec.TemplateId.Base)
            {
                return false;
            }
            return true;
        }

        private static string GetCurrentLocalPageId()
        {
            try
            {
                ResolveBookReflection();
                Book active = Book.active;
                if (active == null || !active.isActiveAndEnabled || _fiPageSpec == null)
                {
                    return string.Empty;
                }
                BookSpec.PageSpec ps = _fiPageSpec.GetValue(active) as BookSpec.PageSpec;
                return ps != null ? (ps.id ?? string.Empty) : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string FormatSpoilerFreePageLabel(BookSpec.PageSpec ps)
        {
            if (ps == null)
            {
                return string.Empty;
            }
            switch (ps.templateId)
            {
                case BookSpec.TemplateId.Maps:
                    return "Ship Map";
                case BookSpec.TemplateId.Crew:
                    return "Roster";
                case BookSpec.TemplateId.Glossary:
                    return "Glossary";
                case BookSpec.TemplateId.Cover:
                    return "Cover";
                case BookSpec.TemplateId.Title:
                    return "Title";
                case BookSpec.TemplateId.Preface:
                    return "Preface";
                case BookSpec.TemplateId.Toc:
                    return "Contents";
                case BookSpec.TemplateId.Last:
                    return "Back Pages";
                case BookSpec.TemplateId.FolioChart:
                    return "Chart";
                case BookSpec.TemplateId.FolioDeck:
                    return "Deck Plan";
                case BookSpec.TemplateId.FolioSketch:
                    return "Sketch";
                case BookSpec.TemplateId.ScrollableManifest:
                    return "Manifest";
                case BookSpec.TemplateId.Screenplay:
                    return "Dialogue";
            }
            if (ps.pageNumL > 0)
            {
                return "p. " + ps.pageNumL;
            }
            return "Logbook";
        }

        private static void TickBookPageSync()
        {
            if (!IsSyncActive())
            {
                ClearPendingGoTo();
                return;
            }

            // Always try to flush a pending follow jump promptly every frame.
            if (!string.IsNullOrEmpty(_pendingGoToPageId))
            {
                TryFlushPendingGoTo();
            }

            float now = Time.realtimeSinceStartup;
            if (now < _nextPagePollTime)
            {
                return;
            }
            _nextPagePollTime = now + 0.15f;

            ResolveBookReflection();
            Book active = null;
            try { active = Book.active; } catch { active = null; }
            if (active == null || !active.isActiveAndEnabled)
            {
                if (!string.IsNullOrEmpty(_lastSentPageId) && _lastSentPageId != "__FORCE_RESEND__")
                {
                    _lastSentPageId = string.Empty;
                    _lastNavPageId = string.Empty;
                    SendBookPageUpdate(string.Empty, string.Empty, string.Empty);
                }
                else if (_lastSentPageId == "__FORCE_RESEND__")
                {
                    _lastSentPageId = string.Empty;
                    _lastNavPageId = string.Empty;
                }
                return;
            }
            try
            {
                BookSpec.PageSpec ps = _fiPageSpec != null ? (_fiPageSpec.GetValue(active) as BookSpec.PageSpec) : null;
                if (ps == null || string.IsNullOrEmpty(ps.id))
                {
                    return;
                }
                if (IsNavigableBookPage(ps))
                {
                    _lastNavPageId = ps.id;
                }
                if (!string.Equals(ps.id, _lastSentPageId, StringComparison.Ordinal))
                {
                    // If the user navigated manually away while an auto-follow retry was pending, don't override them.
                    if (!string.IsNullOrEmpty(_pendingGoToPageId) && !_pendingGoToFromCommand &&
                        !string.Equals(ps.id, _pendingGoToPageId, StringComparison.Ordinal))
                    {
                        ClearPendingGoTo();
                    }
                    _lastSentPageId = ps.id;
                    string navToSend = !string.IsNullOrEmpty(_lastNavPageId) ? _lastNavPageId : (IsNavigableBookPage(ps) ? ps.id : string.Empty);
                    SendBookPageUpdate(ps.id, FormatSpoilerFreePageLabel(ps), navToSend);
                }
            }
            catch
            {
            }
        }

        private static void SendBookPageUpdate(string pageId, string label, string navPageId)
        {
            if (!IsSyncActive())
            {
                return;
            }
            byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(pageId ?? string.Empty);
                bw.Write(label ?? string.Empty);
                bw.Write(navPageId ?? string.Empty);
            });
            SessionManager.SendReliable(MsgType.BookPageUpdate, payload);
        }

        private static void HandleBookPageUpdate(BinaryReader br)
        {
            string pageId = br.ReadString();
            string label = br.ReadString();
            string navPageId = string.Empty;
            if (br.BaseStream.Position < br.BaseStream.Length)
            {
                navPageId = br.ReadString();
            }

            bool wasOpen = _partnerBookOpen && !string.IsNullOrEmpty(_partnerPageId);
            string prevPageId = _partnerPageId;

            if (string.IsNullOrEmpty(pageId))
            {
                ClearPartnerPageState();
                if (!_pendingGoToFromCommand)
                {
                    ClearPendingGoTo();
                }
                return;
            }

            float now = Time.realtimeSinceStartup;
            _partnerBookOpen = true;
            _partnerPageId = pageId;
            _partnerNavPageId = !string.IsNullOrEmpty(navPageId) ? navPageId : pageId;
            _partnerPageLabel = string.IsNullOrEmpty(label) ? "Logbook" : label;

            if (!wasOpen)
            {
                _partnerBookOpenedAt = now;
                _partnerPageChangedAt = now;
            }
            else if (!string.Equals(prevPageId, pageId, StringComparison.Ordinal))
            {
                _partnerPageChangedAt = now;
            }

            if (_followPartnerPage)
            {
                string target = GetPartnerFollowTargetPageId();
                if (!string.IsNullOrEmpty(target))
                {
                    QueueGoToPage(target, _partnerPageLabel, false, false);
                    TryFlushPendingGoTo();
                }
            }
        }

        private static void TryFlushPendingGoTo()
        {
            if (string.IsNullOrEmpty(_pendingGoToPageId))
            {
                return;
            }
            float now = Time.realtimeSinceStartup;
            if (now >= _pendingGoToDeadline)
            {
                ClearPendingGoTo();
                return;
            }
            if (_inRevealNewPages || _revealBarrierActive)
            {
                return;
            }

            try
            {
                ResolveBookReflection();
                Book active = Book.active;
                if (active == null || !active.isActiveAndEnabled || active.inAnim || active.inTutorial || _fiBookSpec == null)
                {
                    return;
                }
                BookSpec spec = _fiBookSpec.GetValue(active) as BookSpec;
                BookContent content = _fiBookContent != null ? (_fiBookContent.GetValue(active) as BookContent) : null;
                if (spec == null)
                {
                    return;
                }
                string targetId = _pendingGoToPageId;
                string label = _pendingGoToLabel;
                bool showToast = _pendingGoToShowToast;
                byte reqFolioSrc = _pendingGoToFolioSource;
                string reqFolioCtx = _pendingGoToFolioContextId;
                byte reqFocusKind = _pendingGoToFocusKind;
                string reqFocusTarget = _pendingGoToFocusTargetId;

                BookSpec.PageSpec ps = spec.FindPage(targetId);
                bool isSupportedRollable = ps != null && IsSupportedRollablePageId(ps.id);

                if (ps == null || (!IsNavigableBookPage(ps) && !isSupportedRollable))
                {
                    // Fallback to partner's last navigable page if target wasn't directly navigable.
                    if (!string.IsNullOrEmpty(_partnerNavPageId) && !string.Equals(_partnerNavPageId, targetId, StringComparison.Ordinal))
                    {
                        ps = spec.FindPage(_partnerNavPageId);
                        isSupportedRollable = ps != null && IsSupportedRollablePageId(ps.id);
                    }
                }
                if (ps == null || (!IsNavigableBookPage(ps) && !isSupportedRollable))
                {
                    ClearPendingGoTo();
                    return;
                }

                // Never jump into or spoil an unrevealed death/disappearance page.
                if ((ps.isDeath || ps.isDisappearance) && !ps.revealed)
                {
                    if (reqFocusKind == FocusKindFace && !string.IsNullOrEmpty(reqFocusTarget))
                    {
                        // Safe fallback: show the face in GlobalSketch (spoiler-free, blurred if clues unseen).
                        ps = spec.FindPage("folio-sketch");
                        isSupportedRollable = ps != null;
                        reqFolioSrc = (byte)BookSpec.FolioSource.GlobalSketch;
                        reqFolioCtx = reqFocusTarget;
                    }
                    else
                    {
                        ClearPendingGoTo();
                        if (showToast)
                        {
                            EmitToast("Partner is on an unrevealed page.");
                        }
                        return;
                    }
                }

                // Configure required folioRemap safely before opening a rollable folio page.
                if (isSupportedRollable && content != null)
                {
                    if (ps.id == "folio-sketch")
                    {
                        BookSpec.FolioSource src = BookSpec.FolioSource.GlobalSketch;
                        string ctx = ResolveSpoilerSafeFaceId(reqFocusKind, reqFocusTarget);
                        if (reqFolioSrc == (byte)BookSpec.FolioSource.DeathSketch && !string.IsNullOrEmpty(reqFolioCtx))
                        {
                            BookSpec.PageSpec deathPs = spec.FindPage(reqFolioCtx);
                            if (deathPs != null && deathPs.revealed)
                            {
                                src = BookSpec.FolioSource.DeathSketch;
                                ctx = reqFolioCtx;
                            }
                        }
                        if (string.IsNullOrEmpty(ctx))
                        {
                            ctx = reqFolioCtx ?? string.Empty;
                        }
                        content.SetFolioRemap("folio-sketch", new BookContent.FolioAddress(src, ctx));
                    }
                    else if (ps.id == "folio-deck")
                    {
                        BookSpec.FolioSource src = BookSpec.FolioSource.GlobalDeck;
                        string ctx = string.Empty;
                        if (reqFolioSrc == (byte)BookSpec.FolioSource.DeathDeck && !string.IsNullOrEmpty(reqFolioCtx)
                            && SaveData.it != null && SaveData.it.momentRo[reqFolioCtx] != null && SaveData.it.momentRo[reqFolioCtx].visited)
                        {
                            src = BookSpec.FolioSource.DeathDeck;
                            ctx = reqFolioCtx;
                        }
                        content.SetFolioRemap("folio-deck", new BookContent.FolioAddress(src, ctx));
                    }
                    else if (ps.id == "folio-chart")
                    {
                        BookSpec.FolioSource src = BookSpec.FolioSource.GlobalChart;
                        string ctx = string.Empty;
                        if (reqFolioSrc == (byte)BookSpec.FolioSource.ChapterChart && !string.IsNullOrEmpty(reqFolioCtx)
                            && IsChapterRevealed(reqFolioCtx))
                        {
                            src = BookSpec.FolioSource.ChapterChart;
                            ctx = reqFolioCtx;
                        }
                        content.SetFolioRemap("folio-chart", new BookContent.FolioAddress(src, ctx));
                    }
                }

                ClearPendingGoTo();
                BookSpec.PageSpec cur = _fiPageSpec != null ? (_fiPageSpec.GetValue(active) as BookSpec.PageSpec) : null;
                bool wantCenter = reqFocusKind != FocusKindNone && reqFocusKind != FocusKindPage && !string.IsNullOrEmpty(reqFocusTarget);

                if (cur != ps || isSupportedRollable)
                {
                    // Pre-update _lastSentPageId so mutual auto-follow does not echo back.
                    _lastSentPageId = ps.id;
                    if (IsNavigableBookPage(ps))
                    {
                        _lastNavPageId = ps.id;
                    }
                    active.GoToPage(ps, 0.25f, false, null);
                    if (wantCenter)
                    {
                        QueuePendingCenter(reqFocusKind, reqFocusTarget, ps.id);
                    }
                    if (showToast)
                    {
                        string displayLabel = !string.IsNullOrEmpty(label) ? label : FormatSpoilerFreePageLabel(ps);
                        EmitToast("Viewing: " + displayLabel);
                    }
                }
                else
                {
                    if (wantCenter)
                    {
                        QueuePendingCenter(reqFocusKind, reqFocusTarget, ps.id);
                    }
                    if (showToast)
                    {
                        string displayLabel = !string.IsNullOrEmpty(label) ? label : FormatSpoilerFreePageLabel(ps);
                        EmitToast("On partner's page (" + displayLabel + ").");
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.LogWarning("BookSync TryFlushPendingGoTo error: " + ex.Message);
                ClearPendingGoTo();
            }
        }

        private static void QueuePendingCenter(byte kind, string targetId, string pageId)
        {
            _pendingCenterKind = kind;
            _pendingCenterTargetId = targetId ?? string.Empty;
            _pendingCenterPageId = pageId ?? string.Empty;
            _pendingCenterDeadline = Time.realtimeSinceStartup + 2.5f;
        }

        private static bool IsChapterRevealed(string disasterId)
        {
            if (string.IsNullOrEmpty(disasterId) || SaveData.it == null)
            {
                return false;
            }
            if (SaveData.it.HaveVisitedDisaster(disasterId))
            {
                return true;
            }
            SaveData.DisasterDataRo dd = SaveData.it.disasterRo[disasterId];
            return dd != null && dd.revealedChartInBook;
        }

        public static BookSpec.PageSpec GetCurrentLocalPageSpec()
        {
            try
            {
                ResolveBookReflection();
                Book active = Book.active;
                if (active == null || !active.isActiveAndEnabled || _fiPageSpec == null)
                {
                    return null;
                }
                return _fiPageSpec.GetValue(active) as BookSpec.PageSpec;
            }
            catch
            {
                return null;
            }
        }

        public static string GetLocalEditingFaceId()
        {
            try
            {
                ResolveBookReflection();
                Book active = Book.active;
                if (active == null || _fiFateEditor == null || _fiFateEditorFaceData == null)
                {
                    return string.Empty;
                }
                FateEditor fe = _fiFateEditor.GetValue(active) as FateEditor;
                if (fe == null)
                {
                    return string.Empty;
                }
                SaveData.FaceData fd = _fiFateEditorFaceData.GetValue(fe) as SaveData.FaceData;
                return fd != null ? (fd.id ?? string.Empty) : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>
        /// Maps a target to a Face ID strictly without spoilers:
        /// - FocusKindFace returns its own faceId directly.
        /// - FocusKindManifestName ONLY maps if the players themselves have assigned that name to a face.
        /// </summary>
        public static string ResolveSpoilerSafeFaceId(byte kind, string targetId)
        {
            if (string.IsNullOrEmpty(targetId))
            {
                return string.Empty;
            }
            if (kind == FocusKindFace)
            {
                return targetId;
            }
            if (kind == FocusKindManifestName && SaveData.it != null)
            {
                try
                {
                    SaveData.FaceData assigned = SaveData.it.FindFaceDataForNameId(targetId);
                    if (assigned != null && !string.IsNullOrEmpty(assigned.id))
                    {
                        return assigned.id;
                    }
                }
                catch
                {
                }
            }
            return string.Empty;
        }

        /// <summary>
        /// Maps a target to a Crew Manifest row nameId strictly without spoilers:
        /// - FocusKindManifestName returns its own nameId directly.
        /// - FocusKindFace ONLY maps if the players themselves have entered a real crew name on that face.
        /// </summary>
        public static string ResolveSpoilerSafeManifestNameId(byte kind, string targetId)
        {
            if (string.IsNullOrEmpty(targetId))
            {
                return string.Empty;
            }
            if (kind == FocusKindManifestName)
            {
                return targetId;
            }
            if (kind == FocusKindFace && SaveData.it != null)
            {
                try
                {
                    SaveData.FaceDataRo f = SaveData.it.faceRo[targetId];
                    if (f != null && IsRealCrewId(f.nameId))
                    {
                        return f.nameId;
                    }
                }
                catch
                {
                }
            }
            return string.Empty;
        }

        public static PageItem FindManifestRowItem(PageTemplate pt, string nameId)
        {
            if (pt == null || string.IsNullOrEmpty(nameId))
            {
                return null;
            }
            string wantAction = "manifest-" + nameId;
            if (pt.pageItems != null)
            {
                for (int i = 0; i < pt.pageItems.Count; i++)
                {
                    PageItem pi = pt.pageItems[i];
                    if (pi != null && pi.buttonSettings != null && string.Equals(pi.buttonSettings.actionId, wantAction, StringComparison.Ordinal))
                    {
                        return pi;
                    }
                }
            }
            return pt.FindPageItem(nameId);
        }

        private static void TickBookFocusAndPing()
        {
            float now = Time.realtimeSinceStartup;

            if (_activeBookPing != null && (now - _activeBookPing.CreatedRealTime) >= BookPingLifetimeSeconds)
            {
                _activeBookPing = null;
            }

            if (!string.IsNullOrEmpty(_pendingCenterTargetId))
            {
                TryFlushPendingCenter(now);
            }

            if (!IsSyncActive())
            {
                return;
            }

            // In-Logbook portrait/entry ping: G on keyboard or L3 on controller.
            if (!CoopOverlayUI.IsCapturingInput && !CoopNativeMenu.IsOpen && IsBookOpen())
            {
                Book active = Book.active;
                if (active != null && !active.inAnim && !active.inTutorial && !_inRevealNewPages && !_revealBarrierActive
                    && FocusAndInput.ConsumePingPressed())
                {
                    TriggerLocalBookPing(FocusKindNone, null);
                }
            }

            if (!_forceResendFocus && now < _nextFocusPollTime)
            {
                return;
            }
            _nextFocusPollTime = now + FocusPollIntervalSeconds;

            BookFocusState cur = ReadLocalBookFocus();
            _localFocus = cur;

            bool changed = _forceResendFocus
                || cur.Kind != _lastSentFocus.Kind
                || !string.Equals(cur.TargetId, _lastSentFocus.TargetId, StringComparison.Ordinal)
                || !string.Equals(cur.PageId, _lastSentFocus.PageId, StringComparison.Ordinal)
                || cur.FolioSource != _lastSentFocus.FolioSource
                || !string.Equals(cur.FolioContextId, _lastSentFocus.FolioContextId, StringComparison.Ordinal)
                || cur.IsEditing != _lastSentFocus.IsEditing;

            if (changed)
            {
                _forceResendFocus = false;
                _lastSentFocus = CloneFocus(cur);
                SendBookFocusUpdate(cur);
            }
        }

        private static BookFocusState CloneFocus(BookFocusState src)
        {
            BookFocusState c = new BookFocusState();
            if (src != null)
            {
                c.Kind = src.Kind;
                c.TargetId = src.TargetId ?? string.Empty;
                c.PageId = src.PageId ?? string.Empty;
                c.FolioSource = src.FolioSource;
                c.FolioContextId = src.FolioContextId ?? string.Empty;
                c.IsEditing = src.IsEditing;
                c.UpdatedRealTime = src.UpdatedRealTime;
            }
            return c;
        }

        private static BookFocusState ReadLocalBookFocus()
        {
            BookFocusState st = new BookFocusState();
            st.UpdatedRealTime = Time.realtimeSinceStartup;

            try
            {
                ResolveBookReflection();
                Book active = Book.active;
                if (active == null || !active.isActiveAndEnabled || active.inAnim || active.inTutorial)
                {
                    return st;
                }
                BookSpec.PageSpec ps = _fiPageSpec != null ? (_fiPageSpec.GetValue(active) as BookSpec.PageSpec) : null;
                BookContent content = _fiBookContent != null ? (_fiBookContent.GetValue(active) as BookContent) : null;
                if (ps == null)
                {
                    return st;
                }

                st.PageId = ps.id ?? string.Empty;
                ReadFolioRemapForPage(content, st.PageId, out st.FolioSource, out st.FolioContextId);

                Popup topPopup = active.topPopup;
                if (topPopup != null)
                {
                    if (topPopup.name == "ChooseFace")
                    {
                        BookContent.Selection sel = content != null ? content.GetSelection() : null;
                        if (sel != null && !string.IsNullOrEmpty(sel.itemId) && Manifest.it != null && Manifest.it.GetCrew(sel.itemId) != null)
                        {
                            st.Kind = FocusKindFace;
                            st.TargetId = sel.itemId;
                            st.PageId = "folio-sketch";
                            st.FolioSource = (byte)BookSpec.FolioSource.GlobalSketch;
                            st.FolioContextId = sel.itemId;
                            st.IsEditing = true;
                            return st;
                        }
                        if (_fiFaceChooser != null && _fiFaceChooserNameId != null)
                        {
                            FaceChooser fc = _fiFaceChooser.GetValue(active) as FaceChooser;
                            string nameId = fc != null ? (_fiFaceChooserNameId.GetValue(fc) as string) : null;
                            if (!string.IsNullOrEmpty(nameId) && Manifest.it != null && Manifest.it.GetCrew(nameId) != null)
                            {
                                st.Kind = FocusKindManifestName;
                                st.TargetId = nameId;
                                st.PageId = "scrollable-manifest";
                                st.FolioSource = FolioSourceNone;
                                st.FolioContextId = string.Empty;
                                st.IsEditing = true;
                                return st;
                            }
                        }
                    }

                    if (IsPopupOpenInStack(active, "EditFate"))
                    {
                        string editFace = GetLocalEditingFaceId();
                        if (!string.IsNullOrEmpty(editFace))
                        {
                            st.Kind = FocusKindFace;
                            st.TargetId = editFace;
                            st.IsEditing = true;
                            return st;
                        }
                    }

                    return st;
                }

                // No popup active: inspect current folio selection or EventSystem button selection.
                if (ps.templateId == BookSpec.TemplateId.FolioSketch)
                {
                    BookContent.Selection sel = content != null ? content.GetSelection() : null;
                    if (sel != null && !string.IsNullOrEmpty(sel.itemId) && Manifest.it != null && Manifest.it.GetCrew(sel.itemId) != null)
                    {
                        st.Kind = FocusKindFace;
                        st.TargetId = sel.itemId;
                    }
                    return st;
                }

                if (ps.templateId == BookSpec.TemplateId.FolioDeck)
                {
                    BookContent.Selection sel = content != null ? content.GetSelection() : null;
                    if (sel != null && !string.IsNullOrEmpty(sel.itemId) && SaveData.it != null)
                    {
                        SaveData.MomentDataRo md = SaveData.it.momentRo[sel.itemId];
                        if (md != null && md.visited)
                        {
                            st.Kind = FocusKindMoment;
                            st.TargetId = sel.itemId;
                        }
                    }
                    return st;
                }

                if (ps.templateId == BookSpec.TemplateId.FolioChart)
                {
                    BookContent.Selection sel = content != null ? content.GetSelection() : null;
                    if (sel != null && !string.IsNullOrEmpty(sel.itemId) && IsChapterRevealed(sel.itemId))
                    {
                        st.Kind = FocusKindChapter;
                        st.TargetId = sel.itemId;
                    }
                    return st;
                }

                GameObject selGo = EventSystem.current != null ? EventSystem.current.currentSelectedGameObject : null;
                PageItem pi = selGo != null ? selGo.GetComponentInParent<PageItem>() : null;
                string actionId = (pi != null && pi.buttonSettings != null) ? (pi.buttonSettings.actionId ?? string.Empty) : string.Empty;
                if (string.IsNullOrEmpty(actionId))
                {
                    return st;
                }

                if (ps.templateId == BookSpec.TemplateId.ScrollableManifest)
                {
                    if (actionId.StartsWith("manifest-", StringComparison.Ordinal))
                    {
                        string nameId = actionId.Substring("manifest-".Length);
                        if (Manifest.it != null && Manifest.it.GetCrew(nameId) != null)
                        {
                            st.Kind = FocusKindManifestName;
                            st.TargetId = nameId;
                        }
                    }
                    return st;
                }

                if (ps.templateId == BookSpec.TemplateId.Death && ps.revealed && ps.deathSpec != null)
                {
                    if (actionId.EndsWith("edit-fate-death1", StringComparison.Ordinal) && !string.IsNullOrEmpty(ps.deathSpec.crewId1))
                    {
                        st.Kind = FocusKindFace;
                        st.TargetId = ps.deathSpec.crewId1;
                    }
                    else if (actionId.EndsWith("edit-fate-death", StringComparison.Ordinal) && !string.IsNullOrEmpty(ps.deathSpec.crewId0))
                    {
                        st.Kind = FocusKindFace;
                        st.TargetId = ps.deathSpec.crewId0;
                    }
                    return st;
                }

                if ((ps.templateId == BookSpec.TemplateId.Disappear || ps.templateId == BookSpec.TemplateId.Disappear2)
                    && ps.revealed && ps.chapterSpec != null && ps.chapterSpec.disappearCrewIds != null)
                {
                    if (actionId.StartsWith("disappear", StringComparison.Ordinal) && actionId.EndsWith("-edit", StringComparison.Ordinal) && actionId.Length >= 10)
                    {
                        int idx;
                        if (int.TryParse(actionId.Substring("disappear".Length, 1), out idx)
                            && idx >= 0 && idx < ps.chapterSpec.disappearCrewIds.Length)
                        {
                            string cid = ps.chapterSpec.disappearCrewIds[idx];
                            if (!string.IsNullOrEmpty(cid))
                            {
                                st.Kind = FocusKindFace;
                                st.TargetId = cid;
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            return st;
        }

        private static bool IsPopupOpenInStack(Book book, string popupName)
        {
            if (book == null || string.IsNullOrEmpty(popupName))
            {
                return false;
            }
            if (book.topPopup != null && string.Equals(book.topPopup.name, popupName, StringComparison.Ordinal))
            {
                return true;
            }
            if (_fiPopupStack != null)
            {
                Stack<Popup> stack = _fiPopupStack.GetValue(book) as Stack<Popup>;
                if (stack != null)
                {
                    foreach (Popup p in stack)
                    {
                        if (p != null && string.Equals(p.name, popupName, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        private static void ReadFolioRemapForPage(BookContent content, string pageId, out byte folioSource, out string folioContextId)
        {
            folioSource = FolioSourceNone;
            folioContextId = string.Empty;
            if (content == null || _fiFolioRemaps == null || string.IsNullOrEmpty(pageId))
            {
                return;
            }
            if (pageId != "folio-sketch" && pageId != "folio-deck" && pageId != "folio-chart")
            {
                return;
            }
            try
            {
                Dictionary<string, BookContent.FolioAddress> remaps = _fiFolioRemaps.GetValue(content) as Dictionary<string, BookContent.FolioAddress>;
                BookContent.FolioAddress addr;
                if (remaps != null && remaps.TryGetValue(pageId, out addr))
                {
                    folioSource = (byte)addr.source;
                    folioContextId = addr.pageId ?? string.Empty;
                }
            }
            catch
            {
            }
        }

        private static void TryFlushPendingCenter(float now)
        {
            if (now >= _pendingCenterDeadline)
            {
                ClearPendingCenter();
                return;
            }
            try
            {
                ResolveBookReflection();
                Book active = Book.active;
                if (active == null || !active.isActiveAndEnabled || active.inAnim || active.inTutorial)
                {
                    return;
                }
                BookSpec.PageSpec ps = GetCurrentLocalPageSpec();
                if (ps == null || !string.Equals(ps.id, _pendingCenterPageId, StringComparison.Ordinal))
                {
                    return;
                }
                PageTemplate pt = active.topActivePageTemplate;
                if (pt == null || !pt.isActiveAndEnabled)
                {
                    return;
                }

                byte kind = _pendingCenterKind;
                string targetId = _pendingCenterTargetId;
                ClearPendingCenter();

                if (pt.id == BookSpec.TemplateId.FolioSketch)
                {
                    string faceId = ResolveSpoilerSafeFaceId(kind, targetId);
                    PageItem pi = pt.FindPageItem("folio-sketch");
                    if (!string.IsNullOrEmpty(faceId) && pi != null && pi.folio != null)
                    {
                        pi.folio.SetFocusPin(faceId);
                    }
                }
                else if (pt.id == BookSpec.TemplateId.FolioDeck)
                {
                    PageItem pi = pt.FindPageItem("folio-deck");
                    if (kind == FocusKindMoment && !string.IsNullOrEmpty(targetId) && pi != null && pi.folio != null)
                    {
                        pi.folio.SetFocusPin(targetId);
                    }
                }
                else if (pt.id == BookSpec.TemplateId.FolioChart)
                {
                    PageItem pi = pt.FindPageItem("folio-chart");
                    if (kind == FocusKindChapter && !string.IsNullOrEmpty(targetId) && pi != null && pi.folio != null)
                    {
                        pi.folio.SetFocusPin(targetId);
                    }
                }
                else if (pt.id == BookSpec.TemplateId.ScrollableManifest)
                {
                    string nameId = ResolveSpoilerSafeManifestNameId(kind, targetId);
                    PageItem rowPi = FindManifestRowItem(pt, nameId);
                    if (rowPi != null)
                    {
                        CenterScrollableOnItem(pt, rowPi);
                        if (rowPi.selectable != null && rowPi.selectable.isActiveAndEnabled && rowPi.selectable.interactable)
                        {
                            SelectionHelper.SetCurrent(rowPi.selectable);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.LogWarning("BookSync TryFlushPendingCenter error: " + ex.Message);
                ClearPendingCenter();
            }
        }

        private static void CenterScrollableOnItem(PageTemplate pt, PageItem rowPi)
        {
            if (pt == null || rowPi == null || rowPi.rt == null)
            {
                return;
            }
            try
            {
                Scrollable sc = pt.GetComponentInChildren<Scrollable>(true);
                if (sc == null)
                {
                    return;
                }
                RectTransform scrollRt = sc.transform as RectTransform;
                if (scrollRt == null)
                {
                    return;
                }
                Vector3 localInScroll = scrollRt.InverseTransformPoint(rowPi.rt.position);
                // Scrollable anchoredPosition.y ranges from 0 (top) to sizeDelta.y - 360 (bottom).
                float distFromTop = -localInScroll.y;
                float maxScroll = Mathf.Max(0f, scrollRt.sizeDelta.y - 360f);
                float targetY = Mathf.Clamp(Mathf.Round(distFromTop - 180f), 0f, maxScroll);
                scrollRt.anchoredPosition = new Vector2(0f, targetY);
            }
            catch
            {
            }
        }

        private static string FormatSpoilerFreeFocusLabel(byte kind, string targetId, BookSpec.PageSpec ps)
        {
            try
            {
                if (kind == FocusKindFace && !string.IsNullOrEmpty(targetId))
                {
                    if (SaveData.it != null && Manifest.it != null)
                    {
                        SaveData.FaceDataRo f = SaveData.it.faceRo[targetId];
                        if (f != null && IsRealCrewId(f.nameId))
                        {
                            Manifest.Crew guessed = Manifest.it.GetCrew(f.nameId);
                            if (guessed != null && !string.IsNullOrEmpty(guessed.name))
                            {
                                return guessed.name;
                            }
                        }
                    }
                    if (ps != null && ps.templateId == BookSpec.TemplateId.FolioSketch)
                    {
                        return "Sketch Portrait";
                    }
                    return "Portrait";
                }
                if (kind == FocusKindManifestName && !string.IsNullOrEmpty(targetId) && Manifest.it != null)
                {
                    Manifest.Crew c = Manifest.it.GetCrew(targetId);
                    if (c != null)
                    {
                        string display = !string.IsNullOrEmpty(c.shortName) ? c.shortName : c.name;
                        return string.Format("Roster #{0} ({1})", c.index + 1, display);
                    }
                    return "Roster Entry";
                }
                if (kind == FocusKindMoment && !string.IsNullOrEmpty(targetId))
                {
                    Book active = Book.active;
                    BookSpec spec = (active != null && _fiBookSpec != null) ? (_fiBookSpec.GetValue(active) as BookSpec) : null;
                    BookSpec.PageSpec mps = spec != null ? spec.FindPage(targetId) : null;
                    if (mps != null && mps.revealed && mps.pageNumL > 0)
                    {
                        return "Deck Pin (p. " + mps.pageNumL + ")";
                    }
                    return "Deck Pin";
                }
                if (kind == FocusKindChapter && !string.IsNullOrEmpty(targetId))
                {
                    Book active = Book.active;
                    BookSpec spec = (active != null && _fiBookSpec != null) ? (_fiBookSpec.GetValue(active) as BookSpec) : null;
                    BookSpec.PageSpec cps = spec != null ? spec.FindPage(targetId) : null;
                    if (cps != null && cps.chapterSpec != null && !string.IsNullOrEmpty(cps.chapterSpec.numeral))
                    {
                        return "Chapter " + cps.chapterSpec.numeral;
                    }
                    return "Voyage Chart";
                }
            }
            catch
            {
            }
            string pageLbl = FormatSpoilerFreePageLabel(ps);
            return string.IsNullOrEmpty(pageLbl) ? "Logbook" : pageLbl;
        }

        public static ActiveBookPing TriggerLocalBookPing(byte explicitKind, string explicitTargetId)
        {
            ResolveBookReflection();
            Book active = null;
            try { active = Book.active; } catch { active = null; }
            if (active == null || !active.isActiveAndEnabled)
            {
                return null;
            }

            BookSpec.PageSpec ps = GetCurrentLocalPageSpec();
            BookFocusState cur = ReadLocalBookFocus();

            byte kind = explicitKind != FocusKindNone ? explicitKind : cur.Kind;
            string targetId = !string.IsNullOrEmpty(explicitTargetId) ? explicitTargetId : cur.TargetId;
            string pageId = cur.PageId;
            byte folioSource = cur.FolioSource;
            string folioCtx = cur.FolioContextId;

            // Smart fallback #1: on a revealed 1-victim Death page with nothing hovered, ping the victim portrait.
            if (kind == FocusKindNone && ps != null && ps.templateId == BookSpec.TemplateId.Death
                && ps.revealed && ps.deathSpec != null && !string.IsNullOrEmpty(ps.deathSpec.crewId0)
                && string.IsNullOrEmpty(ps.deathSpec.crewId1))
            {
                kind = FocusKindFace;
                targetId = ps.deathSpec.crewId0;
                pageId = ps.id;
            }

            // Smart fallback #2: page-level ping if nothing specific is hovered.
            if (kind == FocusKindNone && ps != null && !string.IsNullOrEmpty(ps.id))
            {
                kind = FocusKindPage;
                targetId = ps.id;
                pageId = ps.id;
            }

            if (kind == FocusKindNone)
            {
                return null;
            }

            string label = FormatSpoilerFreeFocusLabel(kind, targetId, ps);
            string sender = CoopConfig.Nick ?? "Inspector";
            uint pingId = ((uint)SessionManager.LocalPlayerId << 24) | (_nextBookPingSeq++ & 0x00FFFFFFu);

            ActiveBookPing ping = new ActiveBookPing();
            ping.PingId = pingId;
            ping.Kind = kind;
            ping.TargetId = targetId ?? string.Empty;
            ping.PageId = pageId ?? string.Empty;
            ping.FolioSource = folioSource;
            ping.FolioContextId = folioCtx ?? string.Empty;
            ping.Label = label;
            ping.SenderNick = sender;
            ping.IsLocal = true;
            ping.CreatedRealTime = Time.realtimeSinceStartup;
            _activeBookPing = ping;

            PlayBookPingSound(true);
            EmitToast("Pinged in Logbook: " + label);

            FlightRecorder.Record("book.ping.sent", new Dictionary<string, object>
            {
                { "pingId", (int)pingId },
                { "kind", (int)kind },
                { "targetId", ping.TargetId },
                { "pageId", ping.PageId },
                { "label", label }
            });

            if (IsSyncActive())
            {
                byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
                {
                    bw.Write(ping.PingId);
                    bw.Write(ping.Kind);
                    bw.Write(ping.TargetId);
                    bw.Write(ping.PageId);
                    bw.Write(ping.FolioSource);
                    bw.Write(ping.FolioContextId);
                    bw.Write(ping.Label);
                    bw.Write(ping.SenderNick);
                });
                SessionManager.SendReliable(MsgType.BookPing, payload);
            }

            return ping;
        }

        private static void SendBookFocusUpdate(BookFocusState st)
        {
            if (!IsSyncActive() || st == null)
            {
                return;
            }
            byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(st.Kind);
                bw.Write(st.TargetId ?? string.Empty);
                bw.Write(st.PageId ?? string.Empty);
                bw.Write(st.FolioSource);
                bw.Write(st.FolioContextId ?? string.Empty);
                bw.Write(st.IsEditing);
            });
            SessionManager.SendReliable(MsgType.BookFocusUpdate, payload);
        }

        private static void HandleBookFocusUpdate(BinaryReader br)
        {
            BookFocusState st = new BookFocusState();
            st.Kind = br.ReadByte();
            st.TargetId = br.ReadString();
            st.PageId = br.ReadString();
            st.FolioSource = br.ReadByte();
            st.FolioContextId = br.ReadString();
            st.IsEditing = br.ReadBoolean();
            st.UpdatedRealTime = Time.realtimeSinceStartup;
            _partnerFocus = st;
        }

        private static void HandleBookPing(BinaryReader br)
        {
            ActiveBookPing ping = new ActiveBookPing();
            ping.PingId = br.ReadUInt32();
            ping.Kind = br.ReadByte();
            ping.TargetId = br.ReadString();
            ping.PageId = br.ReadString();
            ping.FolioSource = br.ReadByte();
            ping.FolioContextId = br.ReadString();
            ping.Label = br.ReadString();
            ping.SenderNick = br.ReadString();
            ping.IsLocal = false;
            ping.CreatedRealTime = Time.realtimeSinceStartup;

            if (string.IsNullOrEmpty(ping.SenderNick))
            {
                ping.SenderNick = GetPartnerDisplayName();
            }
            if (string.IsNullOrEmpty(ping.Label))
            {
                ping.Label = "Logbook";
            }

            _activeBookPing = ping;

            FlightRecorder.Record("book.ping.received", new Dictionary<string, object>
            {
                { "pingId", (int)ping.PingId },
                { "kind", (int)ping.Kind },
                { "targetId", ping.TargetId },
                { "pageId", ping.PageId },
                { "label", ping.Label },
                { "sender", ping.SenderNick }
            });

            PlayBookPingSound(false);
        }

        private static void PlayBookPingSound(bool isLocal)
        {
            try
            {
                Book active = Book.active;
                if (active != null && active.isActiveAndEnabled && active.audioKit != null)
                {
                    active.audioKit.Play(isLocal ? "tap" : "selchange");
                    return;
                }
                if (_cachedBookPingClip == null && !_triedBookPingClip)
                {
                    AudioKit[] kits = Resources.FindObjectsOfTypeAll<AudioKit>();
                    if (kits != null)
                    {
                        for (int i = 0; i < kits.Length && _cachedBookPingClip == null; i++)
                        {
                            if (kits[i] == null) continue;
                            _cachedBookPingClip = kits[i].GetNextAudioClip("selchange")
                                ?? kits[i].GetNextAudioClip("tap")
                                ?? kits[i].GetNextAudioClip("popup-open");
                        }
                    }
                    if (_cachedBookPingClip != null)
                    {
                        _triedBookPingClip = true;
                    }
                }
                if (_cachedBookPingClip != null)
                {
                    AudioOneShot.Play(_cachedBookPingClip, false, 0.7f);
                }
            }
            catch
            {
            }
        }

        public static bool IsRevealBarrierHolding(string momentId)
        {
            if (!IsSyncActive() || !_revealBarrierActive || _revealBarrierRemoteReady)
            {
                return false;
            }
            if (string.IsNullOrEmpty(momentId) || string.IsNullOrEmpty(_revealBarrierMomentId))
            {
                return false;
            }
            return string.Equals(_revealBarrierMomentId, momentId, StringComparison.Ordinal);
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

        private static void BeginRevealBarrier(string momentId)
        {
            if (string.IsNullOrEmpty(momentId) || !IsSyncActive())
            {
                return;
            }
            float now = Time.realtimeSinceStartup;
            bool partnerAlreadyReady = string.Equals(_remoteRevealReadyMomentId, momentId, StringComparison.Ordinal)
                && (now - _remoteRevealReadyAt) < 30.0f;

            _revealBarrierActive = true;
            _revealBarrierMomentId = momentId;
            _revealBarrierLocalReady = false;
            _revealBarrierRemoteReady = partnerAlreadyReady;
            _revealBarrierWaitStartTime = now;
            _revealBarrierToastShown = false;
            _deferredOpenPortal = null;
            _completedRevealMoments.Add(momentId);

            if (partnerAlreadyReady)
            {
                _remoteRevealReadyMomentId = string.Empty;
            }

            FlightRecorder.Record("book.reveal.barrier_begin", new Dictionary<string, object>
            {
                { "momentId", momentId },
                { "partnerAlreadyReady", partnerAlreadyReady }
            });
        }

        private static void TickRevealBarrier()
        {
            string activeScene = GetActiveSceneName();

            // Flush any remote reveals deferred while waiting for our own RevealNewPages to start
            // if we have already exited that memory without running RevealNewPages.
            if (_deferredRemoteReveals.Count > 0 && !_revealBarrierActive && !string.IsNullOrEmpty(activeScene))
            {
                bool stillInSameMemory = false;
                for (int i = 0; i < _deferredRemoteReveals.Count; i++)
                {
                    string rid = _deferredRemoteReveals[i].Value;
                    byte rk = _deferredRemoteReveals[i].Key;
                    if (rk == RevealKindPage && string.Equals(rid, activeScene, StringComparison.Ordinal))
                    {
                        stillInSameMemory = true;
                        break;
                    }
                    if (rk == RevealKindChart && activeScene.StartsWith("d0", StringComparison.Ordinal) && Story.it != null)
                    {
                        try
                        {
                            Story.Moment sm = Story.it.GetMoment(activeScene);
                            if (sm != null && sm.disaster != null && string.Equals(sm.disaster.id, rid, StringComparison.Ordinal))
                            {
                                stillInSameMemory = true;
                                break;
                            }
                        }
                        catch { }
                    }
                }
                if (!stillInSameMemory)
                {
                    FlushDeferredRemoteReveals();
                }
            }

            if (!_revealBarrierActive)
            {
                return;
            }

            if (!IsSyncActive())
            {
                ReleaseRevealBarrier("disconnected");
                return;
            }

            if (!string.IsNullOrEmpty(activeScene) && !string.Equals(activeScene, _revealBarrierMomentId, StringComparison.Ordinal))
            {
                ResetRevealBarrier(false);
                return;
            }

            float now = Time.realtimeSinceStartup;
            if (!_revealBarrierLocalReady)
            {
                bool done = false;
                try
                {
                    done = (Book.active == null) || !Book.active.inAnim;
                }
                catch
                {
                    done = true;
                }
                if (done)
                {
                    _revealBarrierLocalReady = true;
                    _revealBarrierWaitStartTime = now;
                    FlushDeferredRemoteReveals();
                    FlushPendingRevealBroadcasts();
                    SendBookRevealReady(_revealBarrierMomentId);
                    FlightRecorder.Record("book.reveal.local_ready", new Dictionary<string, object>
                    {
                        { "momentId", _revealBarrierMomentId }
                    });
                    if (!_revealBarrierRemoteReady && !_revealBarrierToastShown && (now - _revealBarrierWaitStartTime) >= RevealWaitToastGraceSeconds)
                    {
                        _revealBarrierToastShown = true;
                        EmitToast("Waiting for " + GetPartnerDisplayName() + " to finish Logbook reveal...");
                    }
                }
            }

            if (_revealBarrierLocalReady)
            {
                if (_revealBarrierRemoteReady)
                {
                    ReleaseRevealBarrier("both_ready");
                }
                else if ((now - _revealBarrierWaitStartTime) >= RevealBarrierTimeoutSeconds)
                {
                    ReleaseRevealBarrier("timeout");
                }
                else if (!_revealBarrierToastShown && (now - _revealBarrierWaitStartTime) >= RevealWaitToastGraceSeconds)
                {
                    _revealBarrierToastShown = true;
                    EmitToast("Waiting for " + GetPartnerDisplayName() + " to finish Logbook reveal...");
                }
            }
        }

        private static void ReleaseRevealBarrier(string reason)
        {
            string mid = _revealBarrierMomentId;
            ExitPortal portal = _deferredOpenPortal;
            ResetRevealBarrier(false);

            FlightRecorder.Record("book.reveal.barrier_released", new Dictionary<string, object>
            {
                { "momentId", mid ?? string.Empty },
                { "reason", reason ?? string.Empty }
            });

            if (portal != null)
            {
                try
                {
                    if (portal.gameObject != null)
                    {
                        portal.mode = ExitPortal.Mode.Open;
                        portal.PlayOpenAudio();
                    }
                }
                catch (Exception ex)
                {
                    Plugin.LogWarning("ReleaseRevealBarrier portal open warning: " + ex.Message);
                }
            }
        }

        private static void FlushPendingRevealBroadcasts()
        {
            string pageMomentId = _pendingRevealPageMomentId;
            string chartDisasterId = _pendingRevealChartDisasterId;
            _pendingRevealPageMomentId = string.Empty;
            _pendingRevealChartDisasterId = string.Empty;

            if (!IsSyncActive())
            {
                return;
            }
            if (!string.IsNullOrEmpty(pageMomentId))
            {
                BroadcastBookReveal(RevealKindPage, pageMomentId);
            }
            if (!string.IsNullOrEmpty(chartDisasterId))
            {
                BroadcastBookReveal(RevealKindChart, chartDisasterId);
            }
        }

        private static void FlushDeferredRemoteReveals()
        {
            if (_deferredRemoteReveals.Count == 0 || SaveData.it == null)
            {
                return;
            }
            List<KeyValuePair<byte, string>> pending = new List<KeyValuePair<byte, string>>(_deferredRemoteReveals);
            _deferredRemoteReveals.Clear();
            using (ApplyGuard.Enter())
            {
                for (int i = 0; i < pending.Count; i++)
                {
                    ApplyBookRevealToSave(pending[i].Key, pending[i].Value);
                }
            }
        }

        private static void ApplyBookRevealToSave(byte kind, string id)
        {
            if (SaveData.it == null || string.IsNullOrEmpty(id))
            {
                return;
            }
            if (kind == RevealKindPage)
            {
                SaveData.MomentData md = SaveData.it.moment[id];
                if (md != null)
                {
                    md.revealedPageInBook = true;
                }
                if (Story.it != null)
                {
                    Story.Moment moment = Story.it.GetMoment(id);
                    if (moment != null && moment.disaster != null)
                    {
                        SaveData.DisasterData dd = SaveData.it.disaster[moment.disaster.id];
                        if (dd != null)
                        {
                            dd.revealedChartInBook = true;
                        }
                    }
                }
            }
            else if (kind == RevealKindChart)
            {
                SaveData.DisasterData dd = SaveData.it.disaster[id];
                if (dd != null)
                {
                    dd.revealedChartInBook = true;
                }
            }
            else if (kind == RevealKindChapter)
            {
                SaveData.DisasterData dd = SaveData.it.disaster[id];
                if (dd != null)
                {
                    dd.revealedChartInBook = true;
                    dd.revealedDisappearancesInBook = true;
                }
            }
        }

        private static void ResetRevealBarrier(bool openDeferredPortal)
        {
            FlushPendingRevealBroadcasts();
            FlushDeferredRemoteReveals();
            ExitPortal portal = _deferredOpenPortal;
            _deferredOpenPortal = null;
            _revealBarrierActive = false;
            _revealBarrierMomentId = string.Empty;
            _revealBarrierLocalReady = false;
            _revealBarrierRemoteReady = false;
            _revealBarrierWaitStartTime = 0f;
            _revealBarrierToastShown = false;
            _remoteRevealReadyMomentId = string.Empty;
            _remoteRevealReadyAt = -100f;
            _inRevealNewPages = false;

            if (openDeferredPortal && portal != null)
            {
                try
                {
                    if (portal.gameObject != null)
                    {
                        portal.mode = ExitPortal.Mode.Open;
                        portal.PlayOpenAudio();
                    }
                }
                catch
                {
                }
            }
        }

        private static void SendBookRevealReady(string momentId)
        {
            if (!IsSyncActive() || string.IsNullOrEmpty(momentId))
            {
                return;
            }
            byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(momentId);
            });
            SessionManager.SendReliable(MsgType.BookRevealReady, payload);
        }

        private static void HandleBookRevealReady(BinaryReader br)
        {
            string momentId = br.ReadString();
            if (string.IsNullOrEmpty(momentId))
            {
                return;
            }
            FlightRecorder.Record("book.reveal.remote_ready", new Dictionary<string, object>
            {
                { "momentId", momentId }
            });
            if (_revealBarrierActive && string.Equals(_revealBarrierMomentId, momentId, StringComparison.Ordinal))
            {
                _revealBarrierRemoteReady = true;
                if (_revealBarrierLocalReady)
                {
                    ReleaseRevealBarrier("both_ready");
                }
            }
            else
            {
                _remoteRevealReadyMomentId = momentId;
                _remoteRevealReadyAt = Time.realtimeSinceStartup;
            }
        }

        private static void EmitPartnerFateToast(int count)
        {
            if (count <= 0)
            {
                return;
            }
            float now = Time.realtimeSinceStartup;
            if ((now - _lastPartnerFateToastAt) < PartnerFateToastDebounceSeconds)
            {
                return;
            }
            _lastPartnerFateToastAt = now;
            EmitToast(count > 1
                ? ("Partner updated " + count + " logbook entries.")
                : "Partner updated a logbook entry.");
        }

        private static string GetPartnerDisplayName()
        {
            string nick = SessionManager.PeerNick;
            return string.IsNullOrEmpty(nick) ? "partner" : nick;
        }

        private static void EmitToast(string msg)
        {
            if (string.IsNullOrEmpty(msg))
            {
                return;
            }
            if (OnToast != null)
            {
                try
                {
                    OnToast(msg);
                }
                catch (Exception ex)
                {
                    Plugin.LogWarning("BookSync.OnToast listener error: " + ex.Message);
                }
            }
        }

        private static bool IsSyncActive()
        {
            return SessionManager.IsConnected && !CoopConfig.HasMutant("drop_book_sync");
        }

        private static void ResolveBookReflection()
        {
            if (_bookReflectionResolved)
            {
                return;
            }
            _bookReflectionResolved = true;

            BindingFlags instNonPub = BindingFlags.Instance | BindingFlags.NonPublic;
            Type bt = typeof(Book);

            _fiBookAnim = bt.GetField("bookAnim", instNonPub);
            _fiAtomQueue = bt.GetField("atomQueue", instNonPub);
            _fiBookContent = bt.GetField("bookContent", instNonPub);
            _fiSkipNextBagCloseSound = bt.GetField("skipNextBagCloseSound", instNonPub);
            _fiPageSpec = bt.GetField("pageSpec", instNonPub);
            _fiBookSpec = bt.GetField("bookSpec", instNonPub);
            _fiBookmark = bt.GetField("bookmark", instNonPub);
            _fiFateEditor = bt.GetField("fateEditor", instNonPub);
            _fiFaceChooser = bt.GetField("faceChooser", instNonPub);
            _fiPopupStack = bt.GetField("popupStack", instNonPub);
            _fiFateEditorFaceData = typeof(FateEditor).GetField("faceData", instNonPub);
            _fiFaceChooserNameId = typeof(FaceChooser).GetField("nameId", instNonPub);
            _fiFolioRemaps = typeof(BookContent).GetField("folioRemaps", instNonPub);
            _miCloseAllPopupsInstantly = bt.GetMethod("CloseAllPopupsInstantly", instNonPub, null, new Type[] { typeof(bool) }, null);
            _miCloseTopPopupInstantly = bt.GetMethod("CloseTopPopupInstantly", instNonPub, null, Type.EmptyTypes, null);
            _miQueueAnim = bt.GetMethod("QueueAnim", instNonPub, null, new Type[] { typeof(BookAnim.Atom) }, null);

            if (_fiAtomQueue != null && _fiAtomQueue.FieldType != null)
            {
                _miAtomQueueClear = _fiAtomQueue.FieldType.GetMethod("Clear", BindingFlags.Instance | BindingFlags.Public);
            }
        }

        /// <summary>
        /// Safely tears down an open/animating/tutorial Book before a forced scene transition.
        /// </summary>
        public static void ForceCloseBookForSceneChange()
        {
            ResolveBookReflection();
            Book active = null;
            try
            {
                active = Book.active;
            }
            catch
            {
                active = null;
            }
            if (active == null)
            {
                return;
            }

            try
            {
                BookAnim bookAnim = _fiBookAnim != null ? (_fiBookAnim.GetValue(active) as BookAnim) : null;
                if (bookAnim != null)
                {
                    try { bookAnim.DisableAllTransitions(); } catch (Exception ex) { Plugin.LogWarning("ForceCloseBook DisableAllTransitions: " + ex.Message); }
                }

                if (_fiAtomQueue != null)
                {
                    object queueObj = _fiAtomQueue.GetValue(active);
                    if (queueObj != null)
                    {
                        MethodInfo clearMi = _miAtomQueueClear ?? queueObj.GetType().GetMethod("Clear", BindingFlags.Instance | BindingFlags.Public);
                        if (clearMi != null)
                        {
                            try { clearMi.Invoke(queueObj, null); } catch (Exception ex) { Plugin.LogWarning("ForceCloseBook atomQueue.Clear: " + ex.Message); }
                        }
                    }
                }

                if (_fiBookContent != null)
                {
                    BookContent bookContent = _fiBookContent.GetValue(active) as BookContent;
                    if (bookContent != null && bookContent.mod != null)
                    {
                        try { bookContent.mod.Reset(); } catch (Exception ex) { Plugin.LogWarning("ForceCloseBook mod.Reset: " + ex.Message); }
                    }
                }

                if (bookAnim != null)
                {
                    try
                    {
                        if (bookAnim.isPlaying)
                        {
                            bookAnim.EndInstantly();
                        }
                    }
                    catch (Exception ex)
                    {
                        Plugin.LogWarning("ForceCloseBook EndInstantly: " + ex.Message);
                    }
                }

                if (Book.active != null && _fiSkipNextBagCloseSound != null)
                {
                    try { _fiSkipNextBagCloseSound.SetValue(active, true); } catch (Exception ex) { Plugin.LogWarning("ForceCloseBook skipNextBagCloseSound: " + ex.Message); }
                }

                if (_miCloseAllPopupsInstantly != null)
                {
                    try { _miCloseAllPopupsInstantly.Invoke(active, new object[] { false }); } catch (Exception ex) { Plugin.LogWarning("ForceCloseBook CloseAllPopupsInstantly: " + ex.Message); }
                }
            }
            catch (Exception ex)
            {
                Plugin.LogWarning("ForceCloseBookForSceneChange failed safely: " + ex.Message);
            }
        }

        /// <summary>
        /// Force-closes an open/animating Book and reactivates the play scene so Clock.play.running resumes immediately.
        /// </summary>
        public static void ForceCloseBookAndResumePlay()
        {
            Book active = null;
            try
            {
                active = Book.active;
            }
            catch
            {
                active = null;
            }
            ForceCloseBookForSceneChange();
            if (active != null && Game.instance != null)
            {
                try
                {
                    Game.instance.DebugActivatePlayScene();
                }
                catch (Exception ex)
                {
                    Plugin.LogWarning("ForceCloseBookAndResumePlay DebugActivatePlayScene: " + ex.Message);
                }
            }
        }

        public static bool IsBookOpen()
        {
            return Book.active != null && Book.active.isActiveAndEnabled;
        }

        private static void CloseStaleListPanel()
        {
            ResolveBookReflection();
            if (!IsBookOpen())
            {
                return;
            }
            try
            {
                Popup top = Book.active.topPopup;
                if (top != null && top.name == "ListPanel" && _miCloseTopPopupInstantly != null)
                {
                    _miCloseTopPopupInstantly.Invoke(Book.active, null);
                }
            }
            catch (Exception ex)
            {
                Plugin.LogWarning("CloseStaleListPanel error: " + ex.Message);
            }
        }

        private static void RefreshOpenBook(bool closeStaleListPanel)
        {
            if (!IsBookOpen())
            {
                return;
            }
            try
            {
                if (closeStaleListPanel)
                {
                    CloseStaleListPanel();
                }
                Book.active.RefreshAll();
            }
            catch (Exception ex)
            {
                Plugin.LogWarning("RefreshOpenBook error: " + ex.Message);
            }
        }

        private static void ApplyBookmarkToCache(string crewId)
        {
            ResolveBookReflection();
            string normalized = crewId ?? string.Empty;

            if (SaveData.it != null && SaveData.it.general != null)
            {
                SaveData.it.general.bookBookmarkedCrewId = normalized;
            }

            if (Book.active == null || _fiBookmark == null)
            {
                return;
            }

            try
            {
                Bookmark bm = _fiBookmark.GetValue(Book.active) as Bookmark;
                if (bm == null)
                {
                    return;
                }
                if (string.IsNullOrEmpty(normalized))
                {
                    bm.Clear();
                }
                else
                {
                    bm.MarkCrewMember(normalized);
                }
            }
            catch (Exception ex)
            {
                Plugin.LogWarning("ApplyBookmarkToCache error: " + ex.Message);
            }
        }

        private static bool IsRealCrewId(string id)
        {
            if (string.IsNullOrEmpty(id) || id == "unknown" || id.StartsWith("?", StringComparison.Ordinal))
            {
                return false;
            }
            return Manifest.it != null && Manifest.it.GetCrew(id) != null;
        }

        private static void ClearDuplicateNameOnOtherUnlockedFaces(
            string ownerFaceId,
            string assignedNameId,
            Dictionary<string, CanonicalSnapshot.FaceEntry> modifiedMap)
        {
            if (!IsRealCrewId(assignedNameId) || SaveData.it == null || Manifest.it == null)
            {
                return;
            }

            int count = Manifest.it.crewCount;
            for (int i = 0; i < count; i++)
            {
                string otherId = Manifest.it.GetCrewId(i);
                if (string.IsNullOrEmpty(otherId) || otherId == ownerFaceId)
                {
                    continue;
                }
                SaveData.FaceData other = SaveData.it.face[otherId];
                if (other == null || other.markedCorrect)
                {
                    continue;
                }
                string otherNorm = CanonicalState.NormalizeId(other.nameId);
                if (otherNorm == assignedNameId)
                {
                    other.nameId = "unknown";
                    if (modifiedMap != null)
                    {
                        CanonicalSnapshot.FaceEntry me = new CanonicalSnapshot.FaceEntry();
                        me.Id = otherId;
                        me.NameId = "unknown";
                        me.FateId = CanonicalState.NormalizeId(other.fateId);
                        me.MarkedCorrect = false;
                        modifiedMap[otherId] = me;
                    }
                }
            }
        }

        /// <summary>
        /// Pure headless fate validation replicating FateEditor.UpdateFateGuesses logic
        /// (including the 2-fate threshold when zoneUnsolvedCount is 4 or 2).
        /// Safe to run even when Book.active == null.
        /// </summary>
        private static List<string> ValidateAndLockFatesHeadless(
            string recentlyEditedFaceId,
            bool saveOnHost)
        {
            List<string> locked = new List<string>();
            if (SaveData.it == null || Manifest.it == null || Story.it == null)
            {
                return locked;
            }

            List<string> candidates = new List<string>();
            int crewCount = Manifest.it.crewCount;
            for (int i = 0; i < crewCount; i++)
            {
                string crewId = Manifest.it.GetCrewId(i);
                SaveData.FaceDataRo faceRo = SaveData.it.faceRo[crewId];
                if (faceRo != null && !faceRo.markedCorrect)
                {
                    if (faceRo.id == faceRo.nameId && Manifest.it.IsCorrectFate(faceRo.id, faceRo.fateId))
                    {
                        candidates.Add(faceRo.id);
                    }
                }
            }

            Story.Zone zone = (SaveData.it.general.era != 3) ? Story.Zone.Ship : Story.Zone.Office;
            int zoneUnsolvedCount = SaveData.it.GetZoneUnsolvedCount(zone);
            int threshold = 3;
            if (zoneUnsolvedCount == 4 || zoneUnsolvedCount == 2)
            {
                threshold = 2;
            }

            if (candidates.Count >= threshold)
            {
                candidates = candidates.GetRange(0, threshold);
            }

            if (candidates.Count == threshold)
            {
                candidates.Sort(delegate(string a, string b)
                {
                    if (a == recentlyEditedFaceId) return -1;
                    if (b == recentlyEditedFaceId) return 1;
                    return 0;
                });

                int correctBefore = SaveData.it.GetNumFatesCorrect();
                int disasterBitsBefore = SaveData.it.GetDisasterSolvedBits();

                for (int i = 0; i < candidates.Count; i++)
                {
                    string lockId = candidates[i];
                    SaveData.FaceData fd = SaveData.it.face[lockId];
                    if (fd != null)
                    {
                        fd.markedCorrect = true;
                        locked.Add(lockId);
                    }
                }

                int disasterBitsAfter = SaveData.it.GetDisasterSolvedBits();
                for (int j = 0; j < Story.it.disasterCount; j++)
                {
                    Story.Disaster disaster = Story.it.GetDisaster(j);
                    int bit = 1 << j;
                    if ((disasterBitsBefore & bit) == 0 && (disasterBitsAfter & bit) != 0)
                    {
                        try { Awards.Give(disaster.solvedAwardId); } catch { }
                    }
                }

                int correctAfter = SaveData.it.GetNumFatesCorrect();
                if (correctBefore < 6 && correctAfter >= 6) { try { Awards.Give(Awards.Id.Any6); } catch { } }
                if (correctBefore < 15 && correctAfter >= 15) { try { Awards.Give(Awards.Id.Any15); } catch { } }
                if (correctBefore < 30 && correctAfter >= 30) { try { Awards.Give(Awards.Id.Any30); } catch { } }
                if (correctBefore < 45 && correctAfter >= 45) { try { Awards.Give(Awards.Id.Any45); } catch { } }

                if (saveOnHost)
                {
                    try { Game.SaveActive(Game.SaveMilestone.CorrectFates); } catch { }
                }
            }
            else if (saveOnHost)
            {
                try { Game.SaveActive(Game.SaveMilestone.EditFate); } catch { }
            }

            return locked;
        }

        private static List<FaceSnapshotEntry> SnapshotAllFaces()
        {
            if (SaveData.it == null || Manifest.it == null)
            {
                return null;
            }
            int count = Manifest.it.crewCount;
            List<FaceSnapshotEntry> list = new List<FaceSnapshotEntry>(count);
            for (int i = 0; i < count; i++)
            {
                string crewId = Manifest.it.GetCrewId(i);
                SaveData.FaceDataRo f = SaveData.it.faceRo[crewId];
                FaceSnapshotEntry entry = new FaceSnapshotEntry();
                entry.Id = crewId;
                entry.NameId = CanonicalState.NormalizeId(f != null ? f.nameId : null);
                entry.FateId = CanonicalState.NormalizeId(f != null ? f.fateId : null);
                entry.MarkedCorrect = f != null && f.markedCorrect;
                list.Add(entry);
            }
            return list;
        }

        private static void WriteFaceEntry(BinaryWriter bw, CanonicalSnapshot.FaceEntry f)
        {
            bw.Write(f.Id ?? string.Empty);
            bw.Write(CanonicalState.NormalizeId(f.NameId));
            bw.Write(CanonicalState.NormalizeId(f.FateId));
            bw.Write(f.MarkedCorrect);
        }

        private static CanonicalSnapshot.FaceEntry ReadFaceEntry(BinaryReader br)
        {
            CanonicalSnapshot.FaceEntry f = new CanonicalSnapshot.FaceEntry();
            f.Id = br.ReadString();
            f.NameId = CanonicalState.NormalizeId(br.ReadString());
            f.FateId = CanonicalState.NormalizeId(br.ReadString());
            f.MarkedCorrect = br.ReadBoolean();
            return f;
        }

        private static void BroadcastFateState(
            uint revision,
            string recentlyEditedFaceId,
            List<CanonicalSnapshot.FaceEntry> changedFaces,
            List<string> newlyLockedIds,
            bool authorIsHost)
        {
            if (!IsSyncActive())
            {
                return;
            }

            byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(revision);
                bw.Write(recentlyEditedFaceId ?? string.Empty);
                bw.Write((ushort)(changedFaces != null ? changedFaces.Count : 0));
                if (changedFaces != null)
                {
                    for (int i = 0; i < changedFaces.Count; i++)
                    {
                        WriteFaceEntry(bw, changedFaces[i]);
                    }
                }
                bw.Write((ushort)(newlyLockedIds != null ? newlyLockedIds.Count : 0));
                if (newlyLockedIds != null)
                {
                    for (int i = 0; i < newlyLockedIds.Count; i++)
                    {
                        bw.Write(newlyLockedIds[i] ?? string.Empty);
                    }
                }
                bw.Write(authorIsHost);
            });

            SessionManager.SendReliable(MsgType.FateStateBroadcast, payload);

            Dictionary<string, object> info = new Dictionary<string, object>();
            info["revision"] = (int)revision;
            info["changed"] = changedFaces != null ? changedFaces.Count : 0;
            info["locked"] = newlyLockedIds != null ? newlyLockedIds.Count : 0;
            info["recent"] = recentlyEditedFaceId ?? string.Empty;
            FlightRecorder.Record("book.fate.broadcast", info);
        }

        private static void SendFateEditRequest(
            string recentlyEditedFaceId,
            List<CanonicalSnapshot.FaceEntry> changedFaces)
        {
            if (!IsSyncActive())
            {
                return;
            }

            byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(recentlyEditedFaceId ?? string.Empty);
                bw.Write((ushort)(changedFaces != null ? changedFaces.Count : 0));
                if (changedFaces != null)
                {
                    for (int i = 0; i < changedFaces.Count; i++)
                    {
                        WriteFaceEntry(bw, changedFaces[i]);
                    }
                }
            });

            SessionManager.SendReliable(MsgType.FateEditRequest, payload);

            Dictionary<string, object> info = new Dictionary<string, object>();
            info["changed"] = changedFaces != null ? changedFaces.Count : 0;
            info["recent"] = recentlyEditedFaceId ?? string.Empty;
            FlightRecorder.Record("book.fate.request", info);
        }

        private static void BroadcastBookmark(string crewId)
        {
            if (!IsSyncActive())
            {
                return;
            }
            string val = crewId ?? string.Empty;
            byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(val);
            });
            SessionManager.SendReliable(MsgType.BookmarkUpdate, payload);
            FlightRecorder.Record("book.bookmark.sent", new Dictionary<string, object> { { "crewId", val } });
        }

        private static void BroadcastBookReveal(byte kind, string id)
        {
            if (!IsSyncActive() || string.IsNullOrEmpty(id))
            {
                return;
            }
            byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(kind);
                bw.Write(id);
            });
            SessionManager.SendReliable(MsgType.BookRevealUpdate, payload);
            FlightRecorder.Record("book.reveal.sent", new Dictionary<string, object>
            {
                { "kind", (int)kind },
                { "id", id }
            });
        }

        private static void HandleMessage(MsgType msgType, BinaryReader br)
        {
            if (CoopConfig.HasMutant("drop_book_sync"))
            {
                return;
            }

            switch (msgType)
            {
                case MsgType.FateEditRequest:
                    HandleFateEditRequest(br);
                    break;
                case MsgType.FateStateBroadcast:
                    HandleFateStateBroadcast(br);
                    break;
                case MsgType.BookmarkUpdate:
                    HandleBookmarkUpdate(br);
                    break;
                case MsgType.BookRevealUpdate:
                    HandleBookRevealUpdate(br);
                    break;
                case MsgType.BookRevealReady:
                    HandleBookRevealReady(br);
                    break;
                case MsgType.BookPageUpdate:
                    HandleBookPageUpdate(br);
                    break;
                case MsgType.BookFocusUpdate:
                    HandleBookFocusUpdate(br);
                    break;
                case MsgType.BookPing:
                    HandleBookPing(br);
                    break;
            }
        }

        private static void HandleFateEditRequest(BinaryReader br)
        {
            if (!SessionManager.IsHost || SaveData.it == null)
            {
                return;
            }

            string recentlyEditedFaceId = br.ReadString();
            int count = br.ReadUInt16();
            List<CanonicalSnapshot.FaceEntry> incoming = new List<CanonicalSnapshot.FaceEntry>(count);
            for (int i = 0; i < count; i++)
            {
                incoming.Add(ReadFaceEntry(br));
            }

            Dictionary<string, CanonicalSnapshot.FaceEntry> modifiedMap =
                new Dictionary<string, CanonicalSnapshot.FaceEntry>(StringComparer.Ordinal);
            List<string> newlyLockedIds = new List<string>();

            using (ApplyGuard.Enter())
            {
                for (int i = 0; i < incoming.Count; i++)
                {
                    CanonicalSnapshot.FaceEntry fe = incoming[i];
                    if (string.IsNullOrEmpty(fe.Id))
                    {
                        continue;
                    }
                    SaveData.FaceData local = SaveData.it.face[fe.Id];
                    if (local == null || local.markedCorrect)
                    {
                        // Monotone lock invariant: never overwrite or un-lock a confirmed fate.
                        continue;
                    }

                    string oldName = CanonicalState.NormalizeId(local.nameId);
                    string oldFate = CanonicalState.NormalizeId(local.fateId);
                    string newName = CanonicalState.NormalizeId(fe.NameId);
                    string newFate = CanonicalState.NormalizeId(fe.FateId);

                    if (newName == oldName && newFate == oldFate)
                    {
                        continue;
                    }

                    if (newName != oldName && IsRealCrewId(newName))
                    {
                        ClearDuplicateNameOnOtherUnlockedFaces(fe.Id, newName, modifiedMap);
                    }

                    local.nameId = newName;
                    local.fateId = newFate;

                    CanonicalSnapshot.FaceEntry updated = new CanonicalSnapshot.FaceEntry();
                    updated.Id = fe.Id;
                    updated.NameId = newName;
                    updated.FateId = newFate;
                    updated.MarkedCorrect = local.markedCorrect;
                    modifiedMap[fe.Id] = updated;
                }

                if (modifiedMap.Count == 0)
                {
                    // Pure no-op or rejected overwrite on locked face — skip validation, save, refresh & broadcast.
                    return;
                }

                newlyLockedIds = ValidateAndLockFatesHeadless(recentlyEditedFaceId, true);
                for (int i = 0; i < newlyLockedIds.Count; i++)
                {
                    string lockId = newlyLockedIds[i];
                    SaveData.FaceData local = SaveData.it.face[lockId];
                    if (local != null)
                    {
                        ClearDuplicateNameOnOtherUnlockedFaces(lockId, lockId, modifiedMap);
                        CanonicalSnapshot.FaceEntry lockedEntry = new CanonicalSnapshot.FaceEntry();
                        lockedEntry.Id = lockId;
                        lockedEntry.NameId = CanonicalState.NormalizeId(local.nameId);
                        lockedEntry.FateId = CanonicalState.NormalizeId(local.fateId);
                        lockedEntry.MarkedCorrect = true;
                        modifiedMap[lockId] = lockedEntry;
                    }
                }

                RefreshOpenBook(newlyLockedIds.Count > 0);
                SyncShadowFacesFromSave();
            }

            List<CanonicalSnapshot.FaceEntry> outFaces = new List<CanonicalSnapshot.FaceEntry>(modifiedMap.Values);
            if (outFaces.Count == 0 && newlyLockedIds.Count == 0)
            {
                return;
            }
            SessionManager.FateRevision = SessionManager.FateRevision + 1;
            BroadcastFateState(SessionManager.FateRevision, recentlyEditedFaceId, outFaces, newlyLockedIds, false);

            if (newlyLockedIds.Count > 0)
            {
                string toast = "Confirmed " + newlyLockedIds.Count + " fate(s)!";
                EmitToast(toast);
                FlightRecorder.Record("book.fate.locked", new Dictionary<string, object>
                {
                    { "count", newlyLockedIds.Count },
                    { "revision", (int)SessionManager.FateRevision }
                });
            }
            else if (outFaces.Count > 0)
            {
                EmitPartnerFateToast(outFaces.Count);
            }
        }

        private static void HandleFateStateBroadcast(BinaryReader br)
        {
            if (SessionManager.IsHost || SaveData.it == null)
            {
                return;
            }

            uint revision = br.ReadUInt32();
            string recentlyEditedFaceId = br.ReadString();
            int faceCount = br.ReadUInt16();
            List<CanonicalSnapshot.FaceEntry> incoming = new List<CanonicalSnapshot.FaceEntry>(faceCount);
            for (int i = 0; i < faceCount; i++)
            {
                incoming.Add(ReadFaceEntry(br));
            }
            int lockCount = br.ReadUInt16();
            List<string> lockIds = new List<string>(lockCount);
            for (int i = 0; i < lockCount; i++)
            {
                lockIds.Add(br.ReadString());
            }
            bool authorIsHost = true;
            if (br.BaseStream.Position < br.BaseStream.Length)
            {
                authorIsHost = br.ReadBoolean();
            }

            if (revision < SessionManager.FateRevision)
            {
                Plugin.LogInfo("Ignoring stale FateStateBroadcast rev=" + revision + " < " + SessionManager.FateRevision);
                return;
            }
            SessionManager.FateRevision = revision;

            List<string> newlyLockedLocal = new List<string>();
            List<string> alreadySpeculativelyLocked = new List<string>();
            int actualChanged = 0;
            using (ApplyGuard.Enter())
            {
                for (int i = 0; i < incoming.Count; i++)
                {
                    CanonicalSnapshot.FaceEntry fe = incoming[i];
                    if (string.IsNullOrEmpty(fe.Id))
                    {
                        continue;
                    }
                    SaveData.FaceData local = SaveData.it.face[fe.Id];
                    if (local == null)
                    {
                        continue;
                    }
                    bool wasSpeculative = _guestSpeculativeLocks.Remove(fe.Id);
                    if (local.markedCorrect && !fe.MarkedCorrect)
                    {
                        if (wasSpeculative)
                        {
                            // Host disagreed with Guest's unconfirmed speculative lock — roll back cleanly.
                            local.markedCorrect = false;
                        }
                        else
                        {
                            // Monotone lock invariant for confirmed locks.
                            continue;
                        }
                    }

                    bool wasLocked = local.markedCorrect;
                    string oldName = CanonicalState.NormalizeId(local.nameId);
                    string oldFate = CanonicalState.NormalizeId(local.fateId);
                    string normName = CanonicalState.NormalizeId(fe.NameId);
                    string normFate = CanonicalState.NormalizeId(fe.FateId);

                    if (oldName != normName || oldFate != normFate || wasLocked != fe.MarkedCorrect)
                    {
                        actualChanged++;
                    }

                    if (!wasLocked && fe.MarkedCorrect)
                    {
                        ClearDuplicateNameOnOtherUnlockedFaces(fe.Id, fe.Id, null);
                    }
                    else if (!local.markedCorrect && IsRealCrewId(normName))
                    {
                        if (oldName != normName)
                        {
                            ClearDuplicateNameOnOtherUnlockedFaces(fe.Id, normName, null);
                        }
                    }

                    local.nameId = normName;
                    local.fateId = normFate;
                    if (fe.MarkedCorrect)
                    {
                        local.markedCorrect = true;
                        if (wasSpeculative)
                        {
                            alreadySpeculativelyLocked.Add(fe.Id);
                        }
                        else if (!wasLocked && !newlyLockedLocal.Contains(fe.Id))
                        {
                            newlyLockedLocal.Add(fe.Id);
                        }
                    }
                }

                for (int i = 0; i < lockIds.Count; i++)
                {
                    string lid = lockIds[i];
                    if (string.IsNullOrEmpty(lid)) continue;
                    bool wasSpeculative = _guestSpeculativeLocks.Remove(lid);
                    SaveData.FaceData local = SaveData.it.face[lid];
                    if (local != null)
                    {
                        bool wasLocked = local.markedCorrect;
                        local.markedCorrect = true;
                        ClearDuplicateNameOnOtherUnlockedFaces(lid, lid, null);
                        if (wasSpeculative)
                        {
                            if (!alreadySpeculativelyLocked.Contains(lid))
                            {
                                alreadySpeculativelyLocked.Add(lid);
                            }
                        }
                        else if (!wasLocked && !newlyLockedLocal.Contains(lid))
                        {
                            newlyLockedLocal.Add(lid);
                        }
                    }
                }

                RefreshOpenBook(newlyLockedLocal.Count > 0 || (lockIds.Count > 0 && alreadySpeculativelyLocked.Count < lockIds.Count));
                SyncShadowFacesFromSave();
            }

            FlightRecorder.Record("book.fate.applied", new Dictionary<string, object>
            {
                { "revision", (int)revision },
                { "changed", incoming.Count },
                { "newlyLocked", newlyLockedLocal.Count },
                { "recent", recentlyEditedFaceId ?? string.Empty }
            });

            if (newlyLockedLocal.Count > 0)
            {
                EmitToast("Confirmed " + newlyLockedLocal.Count + " fate(s)!");
            }
            else if (authorIsHost && actualChanged > 0 && alreadySpeculativelyLocked.Count == 0)
            {
                EmitPartnerFateToast(actualChanged);
            }
        }

        private static void HandleBookmarkUpdate(BinaryReader br)
        {
            string crewId = br.ReadString();
            using (ApplyGuard.Enter())
            {
                ApplyBookmarkToCache(crewId);
                RefreshOpenBook(false);
            }
            FlightRecorder.Record("book.bookmark.applied", new Dictionary<string, object> { { "crewId", crewId ?? string.Empty } });
        }

        private static void HandleBookRevealUpdate(BinaryReader br)
        {
            byte kind = br.ReadByte();
            string id = br.ReadString();
            if (SaveData.it == null || string.IsNullOrEmpty(id))
            {
                return;
            }

            // If partner finished >21s ahead while we are still inside the exact same memory
            // and have NOT started our own RevealNewPages yet, defer mutating SaveData until
            // our RevealNewPages finishes (or we leave the memory) so our reveal isn't skipped.
            string activeScene = GetActiveSceneName();
            if ((kind == RevealKindPage || kind == RevealKindChart)
                && !_revealBarrierActive
                && !string.IsNullOrEmpty(activeScene)
                && activeScene.StartsWith("d0", StringComparison.Ordinal)
                && !_completedRevealMoments.Contains(activeScene))
            {
                bool matchesActiveMemory = (kind == RevealKindPage && string.Equals(id, activeScene, StringComparison.Ordinal));
                if (!matchesActiveMemory && kind == RevealKindChart && Story.it != null)
                {
                    try
                    {
                        Story.Moment sm = Story.it.GetMoment(activeScene);
                        matchesActiveMemory = sm != null && sm.disaster != null && string.Equals(sm.disaster.id, id, StringComparison.Ordinal);
                    }
                    catch { }
                }
                if (matchesActiveMemory)
                {
                    _deferredRemoteReveals.Add(new KeyValuePair<byte, string>(kind, id));
                    FlightRecorder.Record("book.reveal.deferred", new Dictionary<string, object>
                    {
                        { "kind", (int)kind },
                        { "id", id }
                    });
                    return;
                }
            }

            using (ApplyGuard.Enter())
            {
                ApplyBookRevealToSave(kind, id);

                if (!(_revealBarrierActive && !_revealBarrierLocalReady))
                {
                    RefreshOpenBook(false);
                }
            }

            FlightRecorder.Record("book.reveal.applied", new Dictionary<string, object>
            {
                { "kind", (int)kind },
                { "id", id }
            });
        }

        private static void HandleSnapshotApplied(CanonicalSnapshot snap)
        {
            if (snap == null)
            {
                return;
            }
            using (ApplyGuard.Enter())
            {
                ApplyBookmarkToCache(snap.BookmarkCrewId);
                SyncShadowFacesFromSave();
                RefreshOpenBook(true);
            }
        }

        private static void RegisterBridgeVerbs()
        {
            CoopBridgeServer.Register("book.open", delegate(Dictionary<string, object> p)
            {
                if (Game.instance == null)
                {
                    throw new InvalidOperationException("No active Game instance");
                }
                Game.instance.ShowBook();
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["requested"] = true;
                d["open"] = IsBookOpen();
                return d;
            });

            CoopBridgeServer.Register("book.close", delegate(Dictionary<string, object> p)
            {
                bool force = global::ObraDinnCoop.Bridge.SimpleJson.GetBool(p, "force", false);
                bool closed = false;
                if (force)
                {
                    ForceCloseBookForSceneChange();
                    if (Game.instance != null)
                    {
                        Game.instance.DebugActivatePlayScene();
                        closed = true;
                    }
                }
                else if (Game.instance != null)
                {
                    closed = Game.instance.CloseBook();
                }

                Dictionary<string, object> d = new Dictionary<string, object>();
                d["closed"] = closed;
                d["forced"] = force;
                d["open"] = IsBookOpen();
                return d;
            });

            CoopBridgeServer.Register("book.getState", delegate(Dictionary<string, object> p)
            {
                bool full = global::ObraDinnCoop.Bridge.SimpleJson.GetBool(p, "full", false);
                bool open = IsBookOpen();
                string pageId = string.Empty;
                string templateId = string.Empty;
                bool inAnim = false;
                string topPopup = string.Empty;

                if (open)
                {
                    ResolveBookReflection();
                    inAnim = Book.active.inAnim;
                    if (Book.active.topPopup != null)
                    {
                        topPopup = Book.active.topPopup.name ?? string.Empty;
                    }
                    if (_fiPageSpec != null)
                    {
                        BookSpec.PageSpec ps = _fiPageSpec.GetValue(Book.active) as BookSpec.PageSpec;
                        if (ps != null)
                        {
                            pageId = ps.id ?? string.Empty;
                            templateId = ps.templateId.ToString();
                        }
                    }
                }

                string bookmark = string.Empty;
                int solvedCount = 0;
                int zoneUnsolvedCount = 0;
                List<object> nonUnknownFaces = new List<object>();
                List<object> allFaces = full ? new List<object>() : null;

                if (SaveData.it != null)
                {
                    if (SaveData.it.general != null)
                    {
                        bookmark = SaveData.it.general.bookBookmarkedCrewId ?? string.Empty;
                    }
                    Story.Zone zone = (SaveData.it.general != null && SaveData.it.general.era == 3)
                        ? Story.Zone.Office
                        : Story.Zone.Ship;
                    try
                    {
                        zoneUnsolvedCount = SaveData.it.GetZoneUnsolvedCount(zone);
                    }
                    catch
                    {
                    }

                    if (Manifest.it != null)
                    {
                        List<string> crewIds = new List<string>();
                        foreach (Manifest.Crew c in Manifest.it.IterateCrews())
                        {
                            if (c != null && !string.IsNullOrEmpty(c.id))
                            {
                                crewIds.Add(c.id);
                            }
                        }
                        crewIds.Sort(StringComparer.Ordinal);
                        for (int i = 0; i < crewIds.Count; i++)
                        {
                            string cid = crewIds[i];
                            SaveData.FaceDataRo f = SaveData.it.faceRo[cid];
                            string n = CanonicalState.NormalizeId(f != null ? f.nameId : null);
                            string fa = CanonicalState.NormalizeId(f != null ? f.fateId : null);
                            bool locked = f != null && f.markedCorrect;
                            if (locked) solvedCount++;

                            Dictionary<string, object> fd = new Dictionary<string, object>();
                            fd["id"] = cid;
                            fd["nameId"] = n;
                            fd["fateId"] = fa;
                            fd["markedCorrect"] = locked;

                            if (full)
                            {
                                allFaces.Add(fd);
                            }
                            if (n != "unknown" || fa != "unknown" || locked)
                            {
                                nonUnknownFaces.Add(fd);
                            }
                        }
                    }
                }

                Dictionary<string, object> res = new Dictionary<string, object>();
                res["open"] = open;
                res["pageId"] = pageId;
                res["templateId"] = templateId;
                res["inAnim"] = inAnim;
                res["topPopup"] = topPopup;
                res["bookmark"] = bookmark;
                res["partnerBookOpen"] = PartnerBookOpen;
                res["partnerPageId"] = _partnerPageId;
                res["partnerNavPageId"] = _partnerNavPageId;
                res["partnerPageLabel"] = _partnerPageLabel;
                res["followPartnerPage"] = _followPartnerPage;
                res["localFocus"] = FocusToDict(_localFocus);
                res["partnerFocus"] = FocusToDict(_partnerFocus);
                ActiveBookPing activePing = GetActiveBookPingForDisplay();
                if (activePing != null)
                {
                    Dictionary<string, object> pd = new Dictionary<string, object>();
                    pd["pingId"] = (int)activePing.PingId;
                    pd["kind"] = (int)activePing.Kind;
                    pd["targetId"] = activePing.TargetId;
                    pd["pageId"] = activePing.PageId;
                    pd["label"] = activePing.Label;
                    pd["sender"] = activePing.SenderNick;
                    pd["isLocal"] = activePing.IsLocal;
                    res["activeBookPing"] = pd;
                }
                res["focusOverlay"] = BookFocusOverlay.GetDebugState();
                bool haveBook = false;
                try { haveBook = SaveData.it != null && SaveData.it.HaveWatchAndBook(); } catch { }
                res["haveWatchAndBook"] = haveBook;
                res["bookVisitedLastPage"] = SaveData.it != null && SaveData.it.generalRo != null && SaveData.it.generalRo.bookVisitedLastPage;
                res["solvedCount"] = solvedCount;
                res["zoneUnsolvedCount"] = zoneUnsolvedCount;
                res["fateRevision"] = (int)SessionManager.FateRevision;
                res["nonUnknownFaces"] = nonUnknownFaces;
                if (full)
                {
                    res["faces"] = allFaces;
                }
                return res;
            });

            CoopBridgeServer.Register("book.setFate", delegate(Dictionary<string, object> p)
            {
                if (SaveData.it == null)
                {
                    throw new InvalidOperationException("SaveData not available");
                }
                string faceId = global::ObraDinnCoop.Bridge.SimpleJson.GetString(p, "faceId", string.Empty);
                if (string.IsNullOrEmpty(faceId))
                {
                    throw new ArgumentException("Missing faceId");
                }
                SaveData.FaceData local = SaveData.it.face[faceId];
                if (local == null)
                {
                    throw new ArgumentException("Unknown faceId: " + faceId);
                }

                bool hasName = p != null && p.ContainsKey("nameId") && p["nameId"] != null;
                bool hasFate = p != null && p.ContainsKey("fateId") && p["fateId"] != null;

                Dictionary<string, CanonicalSnapshot.FaceEntry> modifiedMap =
                    new Dictionary<string, CanonicalSnapshot.FaceEntry>(StringComparer.Ordinal);
                List<string> newlyLocked = new List<string>();

                if (!local.markedCorrect)
                {
                    bool anyChanged = false;
                    using (ApplyGuard.Enter())
                    {
                        string oldName = CanonicalState.NormalizeId(local.nameId);
                        string oldFate = CanonicalState.NormalizeId(local.fateId);
                        if (hasName)
                        {
                            string newName = CanonicalState.NormalizeId(global::ObraDinnCoop.Bridge.SimpleJson.GetString(p, "nameId", "unknown"));
                            if (newName != oldName)
                            {
                                anyChanged = true;
                                if (IsRealCrewId(newName))
                                {
                                    ClearDuplicateNameOnOtherUnlockedFaces(faceId, newName, modifiedMap);
                                }
                                local.nameId = newName;
                            }
                        }
                        if (hasFate)
                        {
                            string newFate = CanonicalState.NormalizeId(global::ObraDinnCoop.Bridge.SimpleJson.GetString(p, "fateId", "unknown"));
                            if (newFate != oldFate)
                            {
                                anyChanged = true;
                                local.fateId = newFate;
                            }
                        }

                        if (anyChanged || modifiedMap.Count > 0)
                        {
                            CanonicalSnapshot.FaceEntry edited = new CanonicalSnapshot.FaceEntry();
                            edited.Id = faceId;
                            edited.NameId = CanonicalState.NormalizeId(local.nameId);
                            edited.FateId = CanonicalState.NormalizeId(local.fateId);
                            edited.MarkedCorrect = local.markedCorrect;
                            modifiedMap[faceId] = edited;

                            bool runValidation = !SessionManager.IsConnected || SessionManager.IsHost || CoopConfig.HasMutant("drop_book_sync");
                            if (runValidation)
                            {
                                newlyLocked = ValidateAndLockFatesHeadless(faceId, SessionManager.IsHost || !SessionManager.IsConnected);
                                for (int i = 0; i < newlyLocked.Count; i++)
                                {
                                    string lid = newlyLocked[i];
                                    SaveData.FaceData lf = SaveData.it.face[lid];
                                    if (lf != null)
                                    {
                                        ClearDuplicateNameOnOtherUnlockedFaces(lid, lid, modifiedMap);
                                        CanonicalSnapshot.FaceEntry le = new CanonicalSnapshot.FaceEntry();
                                        le.Id = lid;
                                        le.NameId = CanonicalState.NormalizeId(lf.nameId);
                                        le.FateId = CanonicalState.NormalizeId(lf.fateId);
                                        le.MarkedCorrect = true;
                                        modifiedMap[lid] = le;
                                    }
                                }
                            }

                            RefreshOpenBook(newlyLocked.Count > 0);
                            SyncShadowFacesFromSave();
                        }
                    }

                    if (modifiedMap.Count > 0 && IsSyncActive())
                    {
                        List<CanonicalSnapshot.FaceEntry> outList = new List<CanonicalSnapshot.FaceEntry>(modifiedMap.Values);
                        if (SessionManager.IsHost)
                        {
                            SessionManager.FateRevision = SessionManager.FateRevision + 1;
                            BroadcastFateState(SessionManager.FateRevision, faceId, outList, newlyLocked, true);
                        }
                        else
                        {
                            SendFateEditRequest(faceId, outList);
                        }
                    }

                    if (newlyLocked.Count > 0)
                    {
                        EmitToast("Confirmed " + newlyLocked.Count + " fate(s)!");
                    }
                }

                Dictionary<string, object> res = new Dictionary<string, object>();
                res["faceId"] = faceId;
                res["nameId"] = CanonicalState.NormalizeId(local.nameId);
                res["fateId"] = CanonicalState.NormalizeId(local.fateId);
                res["markedCorrect"] = local.markedCorrect;
                res["newlyLockedIds"] = newlyLocked;
                res["fateRevision"] = (int)SessionManager.FateRevision;
                res["isHost"] = SessionManager.IsHost;
                return res;
            });

            CoopBridgeServer.Register("book.setBookmark", delegate(Dictionary<string, object> p)
            {
                string crewId = global::ObraDinnCoop.Bridge.SimpleJson.GetString(p, "crewId", string.Empty);
                using (ApplyGuard.Enter())
                {
                    ApplyBookmarkToCache(crewId);
                    RefreshOpenBook(false);
                }
                if (IsSyncActive())
                {
                    BroadcastBookmark(crewId);
                }
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["bookmark"] = crewId ?? string.Empty;
                return res;
            });

            CoopBridgeServer.Register("book.followPartner", delegate(Dictionary<string, object> p)
            {
                bool ok = FollowPartnerBookNow(false);
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["triggered"] = ok;
                res["partnerBookOpen"] = PartnerBookOpen;
                res["partnerPageId"] = _partnerPageId;
                res["partnerNavPageId"] = _partnerNavPageId;
                res["partnerPageLabel"] = _partnerPageLabel;
                res["pendingGoToPageId"] = _pendingGoToPageId;
                return res;
            });

            CoopBridgeServer.Register("book.setFollowMode", delegate(Dictionary<string, object> p)
            {
                bool enabled = global::ObraDinnCoop.Bridge.SimpleJson.GetBool(p, "enabled", false);
                SetFollowPartnerPage(enabled);
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["followPartnerPage"] = _followPartnerPage;
                return res;
            });

            CoopBridgeServer.Register("book.pingFocus", delegate(Dictionary<string, object> p)
            {
                byte kind = (byte)global::ObraDinnCoop.Bridge.SimpleJson.GetInt(p, "kind", FocusKindNone);
                string targetId = global::ObraDinnCoop.Bridge.SimpleJson.GetString(p, "targetId", null);
                ActiveBookPing ping = TriggerLocalBookPing(kind, targetId);
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["triggered"] = ping != null;
                if (ping != null)
                {
                    res["pingId"] = (int)ping.PingId;
                    res["kind"] = (int)ping.Kind;
                    res["targetId"] = ping.TargetId;
                    res["pageId"] = ping.PageId;
                    res["label"] = ping.Label;
                }
                return res;
            });

            CoopBridgeServer.Register("book.jumpToPing", delegate(Dictionary<string, object> p)
            {
                bool ok = JumpToActiveBookPing(false);
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["triggered"] = ok;
                return res;
            });

            CoopBridgeServer.Register("book.showInSketch", delegate(Dictionary<string, object> p)
            {
                if (!IsBookOpen())
                {
                    throw new InvalidOperationException("Book is not open");
                }
                string crewId = global::ObraDinnCoop.Bridge.SimpleJson.GetString(p, "crewId", string.Empty);
                if (string.IsNullOrEmpty(crewId))
                {
                    throw new ArgumentException("Missing crewId");
                }
                Book.active.ShowInSketch(crewId);
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["crewId"] = crewId;
                return res;
            });

            CoopBridgeServer.Register("book.goToPage", delegate(Dictionary<string, object> p)
            {
                ResolveBookReflection();
                if (!IsBookOpen())
                {
                    throw new InvalidOperationException("Book is not open");
                }
                string pageId = global::ObraDinnCoop.Bridge.SimpleJson.GetString(p, "pageId", string.Empty);
                BookSpec spec = _fiBookSpec != null ? (_fiBookSpec.GetValue(Book.active) as BookSpec) : null;
                BookSpec.PageSpec ps = spec != null ? spec.FindPage(pageId) : null;
                if (ps == null)
                {
                    throw new ArgumentException("Unknown pageId: " + pageId);
                }
                Book.active.GoToPage(ps, 0.1f, false, null);
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["pageId"] = ps.id;
                return res;
            });

            CoopBridgeServer.Register("book.openFateEditor", delegate(Dictionary<string, object> p)
            {
                ResolveBookReflection();
                if (!IsBookOpen())
                {
                    throw new InvalidOperationException("Book is not open");
                }
                string crewId = global::ObraDinnCoop.Bridge.SimpleJson.GetString(p, "crewId", string.Empty);
                FateEditor fe = _fiFateEditor != null ? (_fiFateEditor.GetValue(Book.active) as FateEditor) : null;
                if (fe == null || string.IsNullOrEmpty(crewId))
                {
                    throw new InvalidOperationException("FateEditor or crewId unavailable");
                }
                fe.OpenFromFace(crewId);
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["crewId"] = crewId;
                return res;
            });
        }

        private static Dictionary<string, object> FocusToDict(BookFocusState st)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["kind"] = st != null ? (int)st.Kind : 0;
            d["targetId"] = st != null ? (st.TargetId ?? string.Empty) : string.Empty;
            d["pageId"] = st != null ? (st.PageId ?? string.Empty) : string.Empty;
            d["folioSource"] = st != null ? (int)st.FolioSource : (int)FolioSourceNone;
            d["folioContextId"] = st != null ? (st.FolioContextId ?? string.Empty) : string.Empty;
            d["isEditing"] = st != null && st.IsEditing;
            return d;
        }

        // ---- Harmony Patches (discovered automatically by Plugin.PatchModule) ----

        [HarmonyPatch(typeof(FateEditor), "UpdateFateGuesses", new Type[] { typeof(Book), typeof(string) })]
        private static class Patch_UpdateFateGuesses
        {
            private static void Prefix(out List<FaceSnapshotEntry> __state)
            {
                __state = null;
                if (ApplyGuard.IsActive || !IsSyncActive())
                {
                    return;
                }
                try
                {
                    // Prefer the persistent _shadowFaces baseline because FateEditor mutates
                    // faceData.nameId / faceData.fateId BEFORE calling UpdateFateGuesses().
                    if (_shadowFaces.Count > 0 && _shadowSaveInstance == SaveData.it)
                    {
                        __state = new List<FaceSnapshotEntry>(_shadowFaces.Values);
                    }
                    else
                    {
                        __state = SnapshotAllFaces();
                    }
                }
                catch (Exception ex)
                {
                    Plugin.LogWarning("BookSync UpdateFateGuesses Prefix error: " + ex.Message);
                }
            }

            private static void Postfix(string recentlyEditedFaceId, List<FaceSnapshotEntry> __state)
            {
                if (__state == null || ApplyGuard.IsActive || !IsSyncActive() || SaveData.it == null)
                {
                    return;
                }
                try
                {
                    List<CanonicalSnapshot.FaceEntry> changed = new List<CanonicalSnapshot.FaceEntry>();
                    List<string> newlyLocked = new List<string>();

                    for (int i = 0; i < __state.Count; i++)
                    {
                        FaceSnapshotEntry before = __state[i];
                        SaveData.FaceDataRo after = SaveData.it.faceRo[before.Id];
                        if (after == null)
                        {
                            continue;
                        }
                        string afterName = CanonicalState.NormalizeId(after.nameId);
                        string afterFate = CanonicalState.NormalizeId(after.fateId);
                        bool afterLocked = after.markedCorrect;

                        if (afterName != before.NameId || afterFate != before.FateId || afterLocked != before.MarkedCorrect)
                        {
                            // Host is authoritative for locking fates: keep Guest's UI locked speculatively
                            // to eliminate the 100ms flicker, send MarkedCorrect=false to Host, and let
                            // HandleFateStateBroadcast confirm or roll back cleanly.
                            if (!SessionManager.IsHost && !before.MarkedCorrect && afterLocked)
                            {
                                _guestSpeculativeLocks.Add(before.Id);
                                afterLocked = false;
                            }

                            CanonicalSnapshot.FaceEntry fe = new CanonicalSnapshot.FaceEntry();
                            fe.Id = before.Id;
                            fe.NameId = afterName;
                            fe.FateId = afterFate;
                            fe.MarkedCorrect = afterLocked;
                            changed.Add(fe);

                            if (SessionManager.IsHost && !before.MarkedCorrect && afterLocked)
                            {
                                newlyLocked.Add(before.Id);
                            }
                        }
                    }

                    SyncShadowFacesFromSave();

                    if (changed.Count == 0 && newlyLocked.Count == 0)
                    {
                        return;
                    }

                    if (SessionManager.IsHost)
                    {
                        SessionManager.FateRevision = SessionManager.FateRevision + 1;
                        BroadcastFateState(SessionManager.FateRevision, recentlyEditedFaceId, changed, newlyLocked, true);
                        if (newlyLocked.Count > 0)
                        {
                            EmitToast("Confirmed " + newlyLocked.Count + " fate(s)!");
                        }
                    }
                    else
                    {
                        SendFateEditRequest(recentlyEditedFaceId, changed);
                    }
                }
                catch (Exception ex)
                {
                    Plugin.LogWarning("BookSync UpdateFateGuesses Postfix error: " + ex.Message);
                }
            }
        }

        [HarmonyPatch(typeof(Bookmark), "MarkCrewMember", new Type[] { typeof(string) })]
        private static class Patch_BookmarkMarkCrewMember
        {
            private static void Prefix(out string __state)
            {
                __state = null;
                if (ApplyGuard.IsActive || !IsSyncActive() || SaveData.it == null || SaveData.it.general == null)
                {
                    return;
                }
                __state = SaveData.it.general.bookBookmarkedCrewId ?? string.Empty;
            }

            private static void Postfix(string crewId_, string __state)
            {
                if (__state == null || ApplyGuard.IsActive || !IsSyncActive())
                {
                    return;
                }
                string next = crewId_ ?? string.Empty;
                if (next == __state)
                {
                    return;
                }
                BroadcastBookmark(next);
            }
        }

        [HarmonyPatch(typeof(Bookmark), "Clear")]
        private static class Patch_BookmarkClear
        {
            private static void Prefix(out string __state)
            {
                __state = null;
                if (ApplyGuard.IsActive || !IsSyncActive() || SaveData.it == null || SaveData.it.general == null)
                {
                    return;
                }
                __state = SaveData.it.general.bookBookmarkedCrewId ?? string.Empty;
            }

            private static void Postfix(string __state)
            {
                if (string.IsNullOrEmpty(__state) || ApplyGuard.IsActive || !IsSyncActive())
                {
                    return;
                }
                BroadcastBookmark(string.Empty);
            }
        }

        [HarmonyPatch(typeof(Book), "RevealNewPages", new Type[] { typeof(string) })]
        private static class Patch_BookRevealNewPages
        {
            private static void Prefix(Book __instance, string momentId, out RevealPagesState __state)
            {
                __state = null;
                if (ApplyGuard.IsActive || !IsSyncActive() || string.IsNullOrEmpty(momentId))
                {
                    return;
                }
                ResolveBookReflection();
                // Clear stale queued turns so both players start the reveal cleanly from the same point.
                if (__instance != null)
                {
                    try
                    {
                        if (_fiAtomQueue != null)
                        {
                            object q = _fiAtomQueue.GetValue(__instance);
                            if (q != null)
                            {
                                MethodInfo clearMi = _miAtomQueueClear ?? q.GetType().GetMethod("Clear", BindingFlags.Instance | BindingFlags.Public);
                                if (clearMi != null) clearMi.Invoke(q, null);
                            }
                        }
                        if (_fiBookAnim != null)
                        {
                            BookAnim ba = _fiBookAnim.GetValue(__instance) as BookAnim;
                            if (ba != null && ba.isPlaying)
                            {
                                ba.EndInstantly();
                            }
                        }
                    }
                    catch
                    {
                    }
                }
                _inRevealNewPages = true;
                BeginRevealBarrier(momentId);

                RevealPagesState st = new RevealPagesState();
                st.MomentId = momentId;
                try
                {
                    if (Story.it != null && SaveData.it != null)
                    {
                        Story.Moment moment = Story.it.GetMoment(momentId);
                        if (moment != null && moment.disaster != null)
                        {
                            st.DisasterId = moment.disaster.id;
                            SaveData.DisasterDataRo dd = SaveData.it.disasterRo[st.DisasterId];
                            st.WasChartRevealed = dd != null && dd.revealedChartInBook;
                        }
                    }
                }
                catch
                {
                }
                __state = st;
            }

            private static void Postfix(string momentId, RevealPagesState __state)
            {
                _inRevealNewPages = false;
                if (__state == null || ApplyGuard.IsActive || !IsSyncActive())
                {
                    return;
                }
                // Defer broadcasting RevealKindPage / RevealKindChart until local_ready so a
                // partner entering the same memory ~1-2s later does not receive
                // revealedChartInBook=true early and skip the chapter-chart reveal animation.
                string chartDisasterId = string.Empty;
                try
                {
                    if (!__state.WasChartRevealed && !string.IsNullOrEmpty(__state.DisasterId) && SaveData.it != null)
                    {
                        SaveData.DisasterDataRo dd = SaveData.it.disasterRo[__state.DisasterId];
                        if (dd != null && dd.revealedChartInBook)
                        {
                            chartDisasterId = __state.DisasterId;
                        }
                    }
                }
                catch
                {
                }
                if (_revealBarrierActive)
                {
                    _pendingRevealPageMomentId = momentId ?? string.Empty;
                    _pendingRevealChartDisasterId = chartDisasterId;
                }
                else
                {
                    BroadcastBookReveal(RevealKindPage, momentId);
                    if (!string.IsNullOrEmpty(chartDisasterId))
                    {
                        BroadcastBookReveal(RevealKindChart, chartDisasterId);
                    }
                }
            }

            private static Exception Finalizer(Exception __exception)
            {
                _inRevealNewPages = false;
                return __exception;
            }
        }

        [HarmonyPatch(typeof(Book), "QueueLeafing", new Type[] { typeof(BookSpec.PageSpec), typeof(BookSpec.PageSpec), typeof(int) })]
        private static class Patch_BookQueueLeafing
        {
            private static bool Prefix(Book __instance, BookSpec.PageSpec fromPageSpec, BookSpec.PageSpec toPageSpec, ref float __result)
            {
                if (!_inRevealNewPages || !IsSyncActive() || __instance == null)
                {
                    return true;
                }
                if (fromPageSpec == null || toPageSpec == null || fromPageSpec == toPageSpec)
                {
                    __result = 0f;
                    return false;
                }
                ResolveBookReflection();
                if (_miQueueAnim == null)
                {
                    return true;
                }
                try
                {
                    const float snapDuration = 0.15f;
                    _miQueueAnim.Invoke(__instance, new object[] { BookAnim.MakeChangePage(fromPageSpec, toPageSpec, snapDuration) });
                    __result = snapDuration;
                    return false;
                }
                catch
                {
                    return true;
                }
            }
        }

        [HarmonyPatch(typeof(ExitPortal), "set_mode", new Type[] { typeof(ExitPortal.Mode) })]
        private static class Patch_ExitPortalSetMode
        {
            private static bool Prefix(ExitPortal __instance, ExitPortal.Mode value)
            {
                if (value == ExitPortal.Mode.Open && __instance != null && IsRevealBarrierHolding(__instance.momentId))
                {
                    _deferredOpenPortal = __instance;
                    if (!_revealBarrierToastShown)
                    {
                        _revealBarrierToastShown = true;
                        EmitToast("Waiting for " + GetPartnerDisplayName() + " to finish Logbook reveal...");
                    }
                    return false;
                }
                return true;
            }
        }

        [HarmonyPatch(typeof(ExitPortal), "PlayOpenAudio")]
        private static class Patch_ExitPortalPlayOpenAudio
        {
            private static bool Prefix(ExitPortal __instance)
            {
                if (__instance != null && IsRevealBarrierHolding(__instance.momentId))
                {
                    return false;
                }
                return true;
            }
        }

        [HarmonyPatch(typeof(Book), "RevealCompleteChapter", new Type[] { typeof(string) })]
        private static class Patch_BookRevealCompleteChapter
        {
            private static void Postfix(string disasterId)
            {
                if (ApplyGuard.IsActive || !IsSyncActive() || string.IsNullOrEmpty(disasterId))
                {
                    return;
                }
                BroadcastBookReveal(RevealKindChapter, disasterId);
            }
        }

        [HarmonyPatch(typeof(BookAnim), "CaptureTransitionTexture", new Type[] { typeof(RenderTarget) })]
        private static class Patch_BookAnimCaptureTransitionTexture
        {
            private static void Prefix()
            {
                BookFocusOverlay.SetSuppressedForCapture(true);
            }

            private static void Postfix()
            {
                BookFocusOverlay.SetSuppressedForCapture(false);
            }
        }

        [HarmonyPatch(typeof(Book), "OnEnable")]
        private static class Patch_BookOnEnableSuppressTutorials
        {
            private static void Prefix()
            {
                try
                {
                    if (SaveData.it != null && SaveData.it.general != null)
                    {
                        CanonicalState.SuppressAutoTutorials(SaveData.it.general);
                    }
                }
                catch
                {
                }
            }
        }
    }
}
