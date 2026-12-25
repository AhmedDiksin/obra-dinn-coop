using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using ObraDinnCoop.Bridge;
using ObraDinnCoop.Net;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace ObraDinnCoop.Sync
{
    public static class MemorySync
    {
        public static event Action<string> OnToast;

        private const byte GhostPhaseReady = 1;
        private const byte GhostPhaseComplete = 2;
        private const byte GhostPhaseLaunch = 3;
        private const byte GhostPhaseProgress = 4;

        private const byte MemStatePreRevealReady = 1;
        private const byte MemStateExitReady = 2;
        private const byte MemStateExitCancel = 3;
        private const byte MemStateCorpsePullStarted = 4;
        private const byte MemStateCorpseUnlocked = 5;

        private const string ExploringToken = "__EXPLORING__";
        private const float LoadGuardSeconds = 0.75f;
        private const float TransitionToastDebounceSeconds = 2.5f;
        private const float TransitionRequestDebounceSeconds = 2.0f;
        private const float PreRevealBarrierTimeoutSeconds = 45.0f;
        private const float ExitBarrierTimeoutSeconds = 30.0f;
        private const float WaitToastGraceSeconds = 0.8f;
        private const float BlackoutForceExecSeconds = 1.5f;
        private const float GhostProgressIntervalSeconds = 0.125f;
        private const float StaleReadyWindowSeconds = 60.0f;

        private static bool _initialized;
        private static uint _lastAppliedEpoch;
        private static float _lastLoadIssuedAt = -100f;
        private static float _lastPollTime = -100f;
        private static string _lastTransitionToastKey = string.Empty;
        private static float _lastTransitionToastAt = -100f;
        private static string _lastSentRequestTarget = string.Empty;
        private static float _lastSentRequestAt = -100f;
        private static string _lastLocalInitiatedTarget = string.Empty;
        private static float _lastLocalInitiatedAt = -100f;

        private sealed class PendingTransition
        {
            public uint Epoch;
            public string Target;
            public bool Fast;
            public bool InitiatorIsHost;
            public bool Silent;
            public CanonicalSnapshot PreSnapshot;
            public bool ApplySnapshot;
            public float QueuedAt;
        }

        private static PendingTransition _pendingTransition;
        private static string _pendingPullCorpseMomentId = string.Empty;
        private static string _activeGhostRevealMomentId = string.Empty;
        private static string _pendingGuestOffsetScene = string.Empty;
        private static float _pendingGuestOffsetDeadline;
        private static bool _pendingGuestShipJoinSync;
        private static float _pendingGuestShipJoinDeadline;
        private static bool _didInitialShipJoinSync;
        private static bool _hasGuestDeckHint;
        private static Vector3 _guestDeckHintPos;
        private static float _guestDeckHintYaw;

        // Pre-RevealNewPages barrier state (keeps both players' Logbooks filling together).
        private static string _preRevealMomentId = string.Empty;
        private static bool _preRevealLocalReady;
        private static bool _preRevealPartnerReady;
        private static float _preRevealWaitStart;
        private static bool _preRevealToastShown;
        private static string _preRevealRemoteReadyMomentId = string.Empty;
        private static float _preRevealRemoteReadyAt = -100f;
        private static bool _preRevealPartnerNoticeShown;

        // ExitPortal sync barrier state (waits at the door so nobody gets yanked out early).
        private static string _exitMomentId = string.Empty;
        private static bool _exitLocalReady;
        private static bool _exitPartnerReady;
        private static float _exitWaitStart;
        private static bool _exitToastShown;
        private static bool _exitPartnerNoticeShown;
        private static string _exitRemoteReadyMomentId = string.Empty;
        private static float _exitRemoteReadyAt = -100f;
        private static ExitPortal _exitLocalPortal;

        // Symmetric GhostReveal (death / vapor trail) sync state.
        private static bool _ghostLocalReady;
        private static bool _ghostPartnerReady;
        private static string _ghostRemoteReadyMomentId = string.Empty;
        private static float _ghostRemoteReadyAt = -100f;
        private static string _pendingRemoteGhostLaunchMomentId = string.Empty;
        private static float _pendingRemoteGhostLaunchAt = -100f;
        private static bool _ghostTrailInFlight;
        private static bool _ghostLocalLaunched;
        private static bool _suppressGhostLaunchBroadcast;
        private static bool _ghostCompletionToastShown;
        private static bool _ghostLaunchToastShown;
        private static bool _ghostPartnerCanSeeTrail;
        private static bool _lastLocalTrailCanSee;
        private static float _ghostRemoteFlightLoc;
        private static float _ghostLastProgressSentAt = -100f;
        private static bool _insideVaporTrailUpdate;
        private static VaporTrail _activeVaporTrail;
        private static string _lastActiveSceneForReset = string.Empty;

        // Cached reflection fields for private game internals.
        private static bool _reflectionResolved;
        private static FieldInfo _fiCorpseUnlocked;
        private static FieldInfo _fiCorpseVisited;
        private static FieldInfo _fiLanternOn;
        private static FieldInfo _fiMomentStater;
        private static FieldInfo _fiMomentMusicOneShot;
        private static FieldInfo _fiGhostMomentId;
        private static FieldInfo _fiGhostCorpses;
        private static FieldInfo _fiGhostStater;
        private static FieldInfo _fiInitResultTurnOn;
        private static FieldInfo _fiVaporFlightLoc;
        private static FieldInfo _fiVaporTotalLength;
        private static MethodInfo _miVaporGetLocWorldPos;

        public static void Initialize()
        {
            if (_initialized)
            {
                return;
            }
            _initialized = true;

            ResolveReflection();
            Plugin.PatchModule(typeof(MemorySync), "MemorySync");

            SessionManager.OnMessageReceived += HandleMessage;
            SessionManager.OnSnapshotApplied += HandleSnapshotApplied;
            SessionManager.OnPeerDisconnected += HandlePeerDisconnected;

            RegisterBridgeVerbs();
            Plugin.LogInfo("MemorySync initialized.");
        }

        public static void Tick()
        {
            float now = Time.realtimeSinceStartup;

            // Execute queued remote scene transition once blackout clears and load cooldown elapsed.
            if (_pendingTransition != null && !IsSyncBlockedByMutant())
            {
                bool blackingOut = false;
                try
                {
                    blackingOut = Monitor.blackingOut;
                }
                catch
                {
                    blackingOut = false;
                }

                bool forcePastBlackout = _pendingTransition.QueuedAt > 0f
                    && (now - _pendingTransition.QueuedAt) >= BlackoutForceExecSeconds;
                if ((!blackingOut || forcePastBlackout) && (now - _lastLoadIssuedAt >= LoadGuardSeconds))
                {
                    PendingTransition cmd = _pendingTransition;
                    _pendingTransition = null;
                    ExecutePendingTransition(cmd, now);
                }
            }

            // Apply safe lateral spawn offset for Guest after entering a memory scene so players don't overlap.
            if (!string.IsNullOrEmpty(_pendingGuestOffsetScene))
            {
                string active = GetActiveSceneName();
                if (active == _pendingGuestOffsetScene && Player.instance != null && Player.instance.motor != null && Player.instance.motor.physical != null && Player.instance.motor.publishedToTransformAtLeastOnce)
                {
                    _pendingGuestOffsetScene = string.Empty;
                    ApplySafeGuestMemoryOffset(Player.instance);
                }
                else if (now >= _pendingGuestOffsetDeadline)
                {
                    _pendingGuestOffsetScene = string.Empty;
                }
            }

            // Guest Ship deck spawn guard: prevents Guest from ending up in the initial rowboat
            // both on initial join AND when returning to Ship from a memory.
            if (_pendingGuestShipJoinSync)
            {
                if (SessionManager.IsHost || !SessionManager.IsConnected || now >= _pendingGuestShipJoinDeadline)
                {
                    _pendingGuestShipJoinSync = false;
                    _hasGuestDeckHint = false;
                }
                else
                {
                    string activeShip = GetActiveSceneName();
                    if (string.Equals(activeShip, "Ship", StringComparison.Ordinal)
                        && Player.instance != null
                        && Player.instance.motor != null
                        && Player.instance.motor.physical != null
                        && Player.instance.motor.publishedToTransformAtLeastOnce)
                    {
                        Vector3 localPos = Player.instance.footPos;
                        bool hasLiveHostPose = RemotePlayerPuppet.HasPose
                            && string.Equals(RemotePlayerPuppet.CurrentScene, "Ship", StringComparison.Ordinal)
                            && (now - RemotePlayerPuppet.LastPoseRealTime) <= 2.5f
                            && RemotePlayerPuppet.CurrentPosition.y > -1.0f;

                        if (localPos.y >= -1.0f)
                        {
                            // Already safely aboard on deck!
                            _pendingGuestShipJoinSync = false;
                            _hasGuestDeckHint = false;
                            _didInitialShipJoinSync = true;
                        }
                        else if (hasLiveHostPose)
                        {
                            ApplyGuestShipJoinDeckSpawn(Player.instance, RemotePlayerPuppet.CurrentPosition, RemotePlayerPuppet.CurrentYaw);
                            _pendingGuestShipJoinSync = false;
                            _hasGuestDeckHint = false;
                            _didInitialShipJoinSync = true;
                        }
                        else if (_hasGuestDeckHint && _guestDeckHintPos.y > -1.0f)
                        {
                            ApplyGuestShipJoinDeckSpawn(Player.instance, _guestDeckHintPos, _guestDeckHintYaw);
                            _pendingGuestShipJoinSync = false;
                            _hasGuestDeckHint = false;
                            _didInitialShipJoinSync = true;
                        }
                    }
                }
            }

            // Reset per-scene barriers cleanly whenever the active scene changes.
            if (RemotePlayerPuppet.IsPreloadingNativeRig)
            {
                return;
            }
            string curSceneNow = GetActiveSceneName();
            if (!string.Equals(curSceneNow, _lastActiveSceneForReset, StringComparison.Ordinal))
            {
                _lastActiveSceneForReset = curSceneNow;
                OnActiveSceneChanged(curSceneNow);
            }

            // Detect walking back inside away from an ExitPortal we were waiting at.
            PollExitPortalCancel(curSceneNow);

            // Poll at ~10 Hz on unscaled real time for corpse unlock and GhostReveal completion.
            if (now - _lastPollTime >= 0.1f)
            {
                _lastPollTime = now;
                PollUnlockAndGhostCompletion();
            }
        }

        private static void OnActiveSceneChanged(string newScene)
        {
            ResetPreRevealBarrier(false);
            ResetExitBarrier(false);
            if (!string.Equals(newScene, "Ship", StringComparison.Ordinal))
            {
                ResetGhostRevealState(false);
            }
            else if (SessionManager.IsGuest && SessionManager.IsConnected)
            {
                // Always verify Guest didn't fall back to the initial rowboat when returning to Ship.
                _pendingGuestShipJoinSync = true;
                _pendingGuestShipJoinDeadline = Time.realtimeSinceStartup + 10f;
            }
            if (!string.IsNullOrEmpty(_pendingPullCorpseMomentId) && !newScene.StartsWith("d0", StringComparison.Ordinal))
            {
                _pendingPullCorpseMomentId = string.Empty;
            }
        }

        private static void ResetPreRevealBarrier(bool clearRemoteCache)
        {
            _preRevealMomentId = string.Empty;
            _preRevealLocalReady = false;
            _preRevealPartnerReady = false;
            _preRevealWaitStart = 0f;
            _preRevealToastShown = false;
            _preRevealPartnerNoticeShown = false;
            if (clearRemoteCache)
            {
                _preRevealRemoteReadyMomentId = string.Empty;
                _preRevealRemoteReadyAt = -100f;
            }
        }

        private static void ResetExitBarrier(bool clearRemoteCache)
        {
            _exitMomentId = string.Empty;
            _exitLocalReady = false;
            _exitPartnerReady = false;
            _exitWaitStart = 0f;
            _exitToastShown = false;
            _exitPartnerNoticeShown = false;
            _exitLocalPortal = null;
            if (clearRemoteCache)
            {
                _exitRemoteReadyMomentId = string.Empty;
                _exitRemoteReadyAt = -100f;
            }
        }

        private static void ResetGhostRevealState(bool clearRemoteCache)
        {
            _activeGhostRevealMomentId = string.Empty;
            _ghostLocalReady = false;
            _ghostPartnerReady = false;
            _ghostTrailInFlight = false;
            _ghostLocalLaunched = false;
            _suppressGhostLaunchBroadcast = false;
            _ghostCompletionToastShown = false;
            _ghostLaunchToastShown = false;
            _ghostPartnerCanSeeTrail = false;
            _lastLocalTrailCanSee = false;
            _ghostRemoteFlightLoc = 0f;
            _ghostLastProgressSentAt = -100f;
            _insideVaporTrailUpdate = false;
            _activeVaporTrail = null;
            if (clearRemoteCache)
            {
                _ghostRemoteReadyMomentId = string.Empty;
                _ghostRemoteReadyAt = -100f;
                _pendingRemoteGhostLaunchMomentId = string.Empty;
                _pendingRemoteGhostLaunchAt = -100f;
            }
        }

        private static void PollExitPortalCancel(string activeScene)
        {
            if (!_exitLocalReady || _exitPartnerReady || _exitLocalPortal == null || Player.instance == null)
            {
                return;
            }
            if (!IsSyncActive() || !string.Equals(activeScene, _exitMomentId, StringComparison.Ordinal))
            {
                return;
            }
            try
            {
                float x = _exitLocalPortal.transform.worldToLocalMatrix.MultiplyPoint(Player.instance.eyePos).x;
                if (x > 0.25f)
                {
                    string mid = _exitMomentId;
                    _exitLocalReady = false;
                    _exitToastShown = false;
                    _exitWaitStart = 0f;
                    SendMemorySyncState(MemStateExitCancel, mid);
                }
            }
            catch
            {
            }
        }

        public static void Shutdown()
        {
            if (!_initialized)
            {
                return;
            }
            _initialized = false;

            _pendingTransition = null;
            _pendingPullCorpseMomentId = string.Empty;
            ResetPreRevealBarrier(true);
            ResetExitBarrier(true);
            ResetGhostRevealState(true);
            _lastActiveSceneForReset = string.Empty;
            _pendingGuestOffsetScene = string.Empty;
            _pendingGuestShipJoinSync = false;
            _pendingGuestShipJoinDeadline = 0f;
            _didInitialShipJoinSync = false;
            _hasGuestDeckHint = false;
            _lastTransitionToastKey = string.Empty;
            _lastTransitionToastAt = -100f;
            _lastSentRequestTarget = string.Empty;
            _lastSentRequestAt = -100f;
            _lastLocalInitiatedTarget = string.Empty;
            _lastLocalInitiatedAt = -100f;

            SessionManager.OnMessageReceived -= HandleMessage;
            SessionManager.OnSnapshotApplied -= HandleSnapshotApplied;
            SessionManager.OnPeerDisconnected -= HandlePeerDisconnected;
        }

        private static void HandlePeerDisconnected()
        {
            _lastAppliedEpoch = 0;
            _pendingTransition = null;
            _pendingPullCorpseMomentId = string.Empty;
            ResetPreRevealBarrier(true);
            ResetExitBarrier(true);
            ResetGhostRevealState(true);
            _lastActiveSceneForReset = string.Empty;
            _pendingGuestOffsetScene = string.Empty;
            _pendingGuestShipJoinSync = false;
            _pendingGuestShipJoinDeadline = 0f;
            _didInitialShipJoinSync = false;
            _hasGuestDeckHint = false;
            _lastTransitionToastKey = string.Empty;
            _lastTransitionToastAt = -100f;
            _lastSentRequestTarget = string.Empty;
            _lastSentRequestAt = -100f;
            _lastLocalInitiatedTarget = string.Empty;
            _lastLocalInitiatedAt = -100f;
        }

        private static bool IsSyncBlockedByMutant()
        {
            return CoopConfig.HasMutant("drop_memory_sync");
        }

        private static bool IsSyncActive()
        {
            return SessionManager.IsConnected && !IsSyncBlockedByMutant();
        }

        public static string GetActiveBarrierBannerText()
        {
            if (!IsSyncActive())
            {
                return string.Empty;
            }
            string activeScene = GetActiveSceneName();
            if (string.IsNullOrEmpty(activeScene) || !activeScene.StartsWith("d0", StringComparison.Ordinal))
            {
                return string.Empty;
            }
            float now = Time.realtimeSinceStartup;
            string peer = GetPartnerName();

            if (_exitLocalReady && !_exitPartnerReady && string.Equals(_exitMomentId, activeScene, StringComparison.Ordinal))
            {
                float elapsed = now - _exitWaitStart;
                if (elapsed >= WaitToastGraceSeconds)
                {
                    int rem = Mathf.Max(1, Mathf.CeilToInt(ExitBarrierTimeoutSeconds - elapsed));
                    return "Waiting for " + peer + " at exit door (" + rem + "s)...";
                }
            }
            if (!_exitLocalReady && string.Equals(_exitRemoteReadyMomentId, activeScene, StringComparison.Ordinal)
                && (now - _exitRemoteReadyAt) < StaleReadyWindowSeconds)
            {
                return peer + " is waiting at the exit door";
            }
            if (_preRevealLocalReady && !_preRevealPartnerReady && string.Equals(_preRevealMomentId, activeScene, StringComparison.Ordinal))
            {
                if ((now - _preRevealWaitStart) >= WaitToastGraceSeconds)
                {
                    return "Waiting for " + peer + " to reach Logbook reveal...";
                }
            }
            if (!_preRevealLocalReady && string.Equals(_preRevealRemoteReadyMomentId, activeScene, StringComparison.Ordinal)
                && (now - _preRevealRemoteReadyAt) < StaleReadyWindowSeconds)
            {
                return BookSync.IsBookOpen()
                    ? (peer + " reached Logbook reveal - close Book to watch together")
                    : (peer + " reached Logbook reveal - catching up...");
            }
            return string.Empty;
        }

        private static string GetPartnerName()
        {
            string nick = SessionManager.PeerNick;
            return string.IsNullOrEmpty(nick) ? "Partner" : nick;
        }

        private static string FormatPartnerTransitionToast(string target)
        {
            string friendly = FormatSceneToast(target);
            string peer = GetPartnerName();
            if (string.Equals(friendly, "Ship", StringComparison.Ordinal))
            {
                return peer + " returned to Ship.";
            }
            return peer + " entering " + friendly + "...";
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
                    Plugin.LogWarning("MemorySync.OnToast listener error: " + ex.Message);
                }
            }
        }

        private static string NormalizeTransitionTarget(string target)
        {
            if (string.IsNullOrEmpty(target) || target == ExploringToken || target == "Ship")
            {
                return "Ship";
            }
            return target;
        }

        private static bool TargetsMatch(string a, string b)
        {
            return string.Equals(NormalizeTransitionTarget(a), NormalizeTransitionTarget(b), StringComparison.Ordinal);
        }

        private static void EmitTransitionToast(string key, string msg)
        {
            float now = Time.realtimeSinceStartup;
            if (!string.IsNullOrEmpty(key)
                && string.Equals(_lastTransitionToastKey, key, StringComparison.Ordinal)
                && (now - _lastTransitionToastAt) < TransitionToastDebounceSeconds)
            {
                return;
            }
            _lastTransitionToastKey = key ?? string.Empty;
            _lastTransitionToastAt = now;
            EmitToast(msg);
        }

        private static void ResolveReflection()
        {
            if (_reflectionResolved)
            {
                return;
            }
            _reflectionResolved = true;

            BindingFlags instNonPub = BindingFlags.Instance | BindingFlags.NonPublic;

            _fiCorpseUnlocked = typeof(CorpseBox).GetField("alreadyUnlocked_", instNonPub);
            _fiCorpseVisited = typeof(CorpseBox).GetField("alreadyVisited_", instNonPub);
            _fiLanternOn = typeof(Lantern).GetField("on", instNonPub);
            _fiMomentStater = typeof(MomentLogic).GetField("stater", instNonPub);
            _fiMomentMusicOneShot = typeof(MomentLogic).GetField("musicAudioOneShot", instNonPub);
            _fiGhostMomentId = typeof(GhostReveal).GetField("revealingMomentId", instNonPub);
            _fiGhostCorpses = typeof(GhostReveal).GetField("corpses", instNonPub);
            _fiGhostStater = typeof(GhostReveal).GetField("stater", instNonPub);
            _fiVaporFlightLoc = typeof(VaporTrail).GetField("flightLoc", instNonPub);
            _fiVaporTotalLength = typeof(VaporTrail).GetField("totalLength", instNonPub);
            _miVaporGetLocWorldPos = typeof(VaporTrail).GetMethod("GetLocWorldPos", instNonPub, null, new Type[] { typeof(float) }, null);

            Type initResultType = typeof(GhostReveal).GetNestedType("InitResult", BindingFlags.NonPublic);
            if (initResultType != null)
            {
                _fiInitResultTurnOn = initResultType.GetField("turnOn", BindingFlags.Instance | BindingFlags.Public);
            }
        }

        private static bool IsValidTransitionTarget(string target)
        {
            if (string.IsNullOrEmpty(target))
            {
                return false;
            }
            if (target == ExploringToken || target == "Ship" || target == "Office")
            {
                return true;
            }
            try
            {
                return Game.IsValidScene(target);
            }
            catch
            {
                return false;
            }
        }

        private static string FormatSceneToast(string target)
        {
            if (string.IsNullOrEmpty(target) || target == ExploringToken || target == "Ship")
            {
                return "Ship";
            }
            if (target == "Office")
            {
                return "Office";
            }
            if (target.StartsWith("d0", StringComparison.Ordinal))
            {
                return "a memory";
            }
            return "scene";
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

        private static void ExecuteLocalSceneLoad(string target)
        {
            BookSync.ForceCloseBookForSceneChange();
            _lastLoadIssuedAt = Time.realtimeSinceStartup;

            using (ApplyGuard.Enter())
            {
                if (target == ExploringToken)
                {
                    Game.LoadExploringScene();
                }
                else if (target == "Ship")
                {
                    Game.LoadStartingShip();
                }
                else if (target == "Office")
                {
                    Monitor.BlackOut(3);
                    SceneManager.LoadScene("Office", LoadSceneMode.Single);
                }
                else
                {
                    Game.LoadMomentScene(target);
                }
            }
        }

        private static void ExecutePendingTransition(PendingTransition cmd, float now)
        {
            if (cmd == null || string.IsNullOrEmpty(cmd.Target))
            {
                return;
            }

            // Critical order from docs/03-re-memories-world.md:
            // 1. Force-close Book safely.
            // 2. Apply preSnapshot BEFORE loading scene (CorpseBox.Awake reads SaveData once).
            // 3. Load scene inside ApplyGuard.Enter().
            BookSync.ForceCloseBookForSceneChange();

            if (cmd.ApplySnapshot && cmd.PreSnapshot != null)
            {
                CanonicalState.ApplyToGame(cmd.PreSnapshot, false);
            }

            if (cmd.Epoch > _lastAppliedEpoch)
            {
                _lastAppliedEpoch = cmd.Epoch;
            }
            if (cmd.Epoch > SessionManager.TransitionEpoch)
            {
                SessionManager.TransitionEpoch = cmd.Epoch;
            }

            _lastLoadIssuedAt = now;
            string friendly = FormatSceneToast(cmd.Target);
            bool localInitiated = !cmd.InitiatorIsHost
                || (TargetsMatch(_lastLocalInitiatedTarget, cmd.Target) && (now - _lastLocalInitiatedAt) < 4.0f);
            if (!cmd.Silent)
            {
                // Host handling a queued remote request broadcasts + shows attributed partner toast.
                if (SessionManager.IsHost && !cmd.InitiatorIsHost)
                {
                    BroadcastSceneTransitionCommand(cmd.Target, cmd.Fast, false);
                    EmitTransitionToast("req:" + friendly, FormatPartnerTransitionToast(cmd.Target));
                }
                else if (localInitiated)
                {
                    // Guest already emitted "Entering ..." when sending SceneTransitionRequest.
                    if (SessionManager.IsHost || cmd.InitiatorIsHost)
                    {
                        EmitTransitionToast("enter:" + friendly, "Entering " + friendly + "...");
                    }
                }
                else
                {
                    EmitTransitionToast("req:" + friendly, FormatPartnerTransitionToast(cmd.Target));
                }
            }
            _lastLocalInitiatedTarget = string.Empty;
            _lastSentRequestTarget = string.Empty;

            FlightRecorder.Record("memory.transition.exec", new Dictionary<string, object>
            {
                { "epoch", (int)cmd.Epoch },
                { "target", cmd.Target },
                { "fast", cmd.Fast }
            });

            using (ApplyGuard.Enter())
            {
                if (cmd.Target == ExploringToken)
                {
                    Game.LoadExploringScene();
                }
                else if (cmd.Target == "Ship")
                {
                    Game.LoadStartingShip();
                }
                else if (cmd.Target == "Office")
                {
                    Monitor.BlackOut(3);
                    SceneManager.LoadScene("Office", LoadSceneMode.Single);
                }
                else
                {
                    if (SessionManager.IsGuest && cmd.Target.StartsWith("d0", StringComparison.Ordinal))
                    {
                        _pendingGuestOffsetScene = cmd.Target;
                        _pendingGuestOffsetDeadline = Time.realtimeSinceStartup + 15f;
                    }
                    if (!RemotePlayerPuppet.IsUsingNativeRig && RemotePlayerPuppet.TryStartNativeRigPreload(cmd.Target))
                    {
                        return;
                    }
                    Game.LoadMomentScene(cmd.Target);
                }
            }
        }

        private static void ApplySafeGuestMemoryOffset(Player pl)
        {
            if (pl == null || pl.motor == null || pl.motor.physical == null)
            {
                return;
            }
            try
            {
                WalkwayPhysical phys = pl.motor.physical;
                Walkway ww = phys.walkway;
                if (ww == null)
                {
                    return;
                }
                Vector3 foot = pl.footPos;
                Vector3 right = pl.transform.right;
                right.y = 0f;
                if (right.sqrMagnitude < 0.001f) right = Vector3.right;
                right.Normalize();
                Vector3 back = -pl.transform.forward;
                back.y = 0f;
                if (back.sqrMagnitude < 0.001f) back = Vector3.back;
                back.Normalize();

                Vector3[] candidates = new Vector3[]
                {
                    foot + right * 1.35f,
                    foot - right * 1.35f,
                    foot + back * 1.35f,
                    foot + (right * 0.95f + back * 0.95f),
                    foot + right * 1.15f,
                    foot - right * 1.15f,
                    foot + back * 1.15f,
                    foot + right * 0.85f
                };

                int lPlayer = LayerMask.NameToLayer("Player");
                int lCrew = LayerMask.NameToLayer("Crew");
                int ignoreMask = 0;
                if (lPlayer >= 0) ignoreMask |= (1 << lPlayer);
                if (lCrew >= 0) ignoreMask |= (1 << lCrew);
                int mask = ~ignoreMask;

                for (int i = 0; i < candidates.Length; i++)
                {
                    Vector3 cand = candidates[i];
                    Vector2 cand2D = new Vector2(cand.x, cand.z);
                    Walkway.Sample sample = ww.GetSample(cand2D);
                    if (!sample.valid || Mathf.Abs(sample.worldY - foot.y) > 0.4f)
                    {
                        continue;
                    }
                    Vector3 origin = foot + new Vector3(0f, 1.0f, 0f);
                    Vector3 dest = new Vector3(cand.x, sample.worldY + 1.0f, cand.z);
                    Vector3 delta = dest - origin;
                    float dist = delta.magnitude;
                    if (dist > 0.05f && Physics.Raycast(origin, delta / dist, dist, mask, QueryTriggerInteraction.Ignore))
                    {
                        continue;
                    }
                    Vector3 finalFoot = new Vector3(cand.x, sample.worldY, cand.z);
                    pl.footPos = finalFoot;
                    phys.latestFloorHit = sample.ToWalkwayFloorHit();
                    pl.transform.position = finalFoot + new Vector3(0f, 0.5f * pl.motor.height, 0f);
                    Strider strider = pl.GetComponent<Strider>();
                    if (strider != null) strider.SilenceForOneFrame();
                    FlightRecorder.Record("memory.guest_spawn_offset", new Dictionary<string, object>
                    {
                        { "dx", Math.Round(finalFoot.x - foot.x, 3) },
                        { "dy", Math.Round(finalFoot.y - foot.y, 3) },
                        { "dz", Math.Round(finalFoot.z - foot.z, 3) }
                    });
                    return;
                }
            }
            catch (Exception ex)
            {
                Plugin.LogWarning("ApplySafeGuestMemoryOffset warning: " + ex.Message);
            }
        }

        private static void ApplyGuestShipJoinDeckSpawn(Player pl, Vector3 hostPos, float hostYaw)
        {
            if (pl == null || pl.motor == null || pl.motor.physical == null)
            {
                return;
            }
            try
            {
                Vector3 beforeFoot = pl.footPos;
                Quaternion yawRot = Quaternion.Euler(0f, hostYaw, 0f);
                Vector3 right = yawRot * Vector3.right;
                right.y = 0f;
                if (right.sqrMagnitude < 0.001f) right = Vector3.right;
                right.Normalize();
                Vector3 forward = yawRot * Vector3.forward;
                forward.y = 0f;
                if (forward.sqrMagnitude < 0.001f) forward = Vector3.forward;
                forward.Normalize();

                Vector3[] offsets = new Vector3[]
                {
                    right * 1.35f,
                    -right * 1.35f,
                    -forward * 1.35f,
                    forward * 1.35f,
                    right * 1.15f,
                    -right * 1.15f,
                    right * 0.85f,
                    -right * 0.85f
                };
                string[] labels = new string[] { "right_1.35", "left_1.35", "back_1.35", "forward_1.35", "right_1.15", "left_1.15", "right_0.85", "left_0.85" };

                int lPlayer = LayerMask.NameToLayer("Player");
                int lCrew = LayerMask.NameToLayer("Crew");
                int ignoreMask = 0;
                if (lPlayer >= 0) ignoreMask |= (1 << lPlayer);
                if (lCrew >= 0) ignoreMask |= (1 << lCrew);
                int mask = ~ignoreMask;

                Vector3 chosenPos = hostPos;
                bool foundOffset = false;
                string chosenLabel = "host_fallback";
                Vector3 hostChest = hostPos + new Vector3(0f, 1.0f, 0f);

                for (int i = 0; i < offsets.Length; i++)
                {
                    Vector3 cand = hostPos + offsets[i];
                    Vector3 candChest = cand + new Vector3(0f, 1.0f, 0f);
                    Vector3 delta = candChest - hostChest;
                    float dist = delta.magnitude;
                    if (dist > 0.05f && Physics.Raycast(hostChest, delta / dist, dist, mask, QueryTriggerInteraction.Ignore))
                    {
                        continue;
                    }
                    RaycastHit floorHit;
                    if (!Physics.Raycast(cand + new Vector3(0f, 0.6f, 0f), Vector3.down, out floorHit, 1.2f, mask, QueryTriggerInteraction.Ignore))
                    {
                        continue;
                    }
                    if (Mathf.Abs(floorHit.point.y - hostPos.y) > 0.45f)
                    {
                        continue;
                    }
                    chosenPos = new Vector3(cand.x, floorHit.point.y, cand.z);
                    chosenLabel = labels[i];
                    foundOffset = true;
                    break;
                }

                // Use native DropToFloor (slightly above target height so downward raycast hits the deck cleanly).
                pl.DropToFloor(chosenPos + new Vector3(0f, 0.25f, 0f));

                WalkwayPhysical phys = pl.motor.physical;
                Vector2 pos2D = phys.pos;
                float targetY = chosenPos.y;
                bool landedNearTarget = (pos2D - new Vector2(chosenPos.x, chosenPos.z)).sqrMagnitude <= 0.25f;
                bool validDeckFloor = false;
                if (landedNearTarget && phys.walkway != null)
                {
                    Walkway.Sample sample = phys.walkway.GetSample(pos2D);
                    if (sample.valid && sample.worldY > -1.0f)
                    {
                        phys.latestFloorHit = sample.ToWalkwayFloorHit();
                        targetY = sample.worldY;
                        validDeckFloor = true;
                    }
                }

                if (!landedNearTarget || (!validDeckFloor && targetY <= -1.0f))
                {
                    pl.footPos = hostPos + new Vector3(0f, 0.2f, 0f);
                    pos2D = phys.pos;
                    targetY = hostPos.y;
                    if (phys.walkway != null)
                    {
                        Walkway.Sample sample = phys.walkway.GetSample(pos2D);
                        if (sample.valid)
                        {
                            phys.latestFloorHit = sample.ToWalkwayFloorHit();
                            targetY = sample.worldY;
                        }
                    }
                    chosenLabel = "host_direct_fallback";
                    foundOffset = false;
                }

                Vector3 afterFoot = new Vector3(pos2D.x, targetY, pos2D.y);
                pl.transform.position = new Vector3(afterFoot.x, afterFoot.y + 0.5f * pl.motor.height, afterFoot.z);
                pl.look = Quaternion.Euler(0f, hostYaw, 0f);

                Strider strider = pl.GetComponent<Strider>();
                if (strider != null) strider.SilenceForOneFrame();

                FlightRecorder.Record("ship.guest_join_deck_spawn", new Dictionary<string, object>
                {
                    { "offset", chosenLabel },
                    { "foundSafeOffset", foundOffset },
                    { "fromY", Math.Round(beforeFoot.y, 3) },
                    { "toX", Math.Round(afterFoot.x, 3) },
                    { "toY", Math.Round(afterFoot.y, 3) },
                    { "toZ", Math.Round(afterFoot.z, 3) },
                    { "hostX", Math.Round(hostPos.x, 3) },
                    { "hostY", Math.Round(hostPos.y, 3) },
                    { "hostZ", Math.Round(hostPos.z, 3) },
                    { "distToHost", Math.Round(Vector3.Distance(afterFoot, hostPos), 3) }
                });
            }
            catch (Exception ex)
            {
                Plugin.LogWarning("ApplyGuestShipJoinDeckSpawn warning: " + ex.Message);
            }
        }

        private static void BroadcastSceneTransitionCommand(string target, bool fast)
        {
            BroadcastSceneTransitionCommand(target, fast, true);
        }

        private static void BroadcastSceneTransitionCommand(string target, bool fast, bool initiatorIsHost)
        {
            if (!IsSyncActive() || !SessionManager.IsHost)
            {
                return;
            }

            uint epoch = SessionManager.TransitionEpoch + 1;
            SessionManager.TransitionEpoch = epoch;
            _lastAppliedEpoch = epoch;

            CanonicalSnapshot preSnap = CanonicalState.Capture();

            byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(epoch);
                bw.Write(target ?? string.Empty);
                bw.Write(fast);
                CanonicalState.WriteSnapshot(bw, preSnap);
                bw.Write(initiatorIsHost);
            });

            SessionManager.SendReliable(MsgType.SceneTransitionCommand, payload);

            FlightRecorder.Record("memory.transition.cmd", new Dictionary<string, object>
            {
                { "epoch", (int)epoch },
                { "target", target ?? string.Empty },
                { "fast", fast },
                { "initiatorIsHost", initiatorIsHost },
                { "stateHash", preSnap.StateHash }
            });
        }

        private static void SendSceneTransitionRequest(string target, bool fast, string reason)
        {
            if (!IsSyncActive())
            {
                return;
            }

            float now = Time.realtimeSinceStartup;
            string norm = NormalizeTransitionTarget(target);
            if (_pendingTransition != null && TargetsMatch(_pendingTransition.Target, norm))
            {
                return;
            }
            if (string.Equals(_lastSentRequestTarget, norm, StringComparison.Ordinal)
                && (now - _lastSentRequestAt) < TransitionRequestDebounceSeconds)
            {
                return;
            }

            _lastSentRequestTarget = norm;
            _lastSentRequestAt = now;
            _lastLocalInitiatedTarget = norm;
            _lastLocalInitiatedAt = now;

            string friendly = FormatSceneToast(target);
            EmitTransitionToast("enter:" + friendly, "Entering " + friendly + "...");

            byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(target ?? string.Empty);
                bw.Write(fast);
                bw.Write(reason ?? string.Empty);
            });

            SessionManager.SendReliable(MsgType.SceneTransitionRequest, payload);

            FlightRecorder.Record("memory.transition.req", new Dictionary<string, object>
            {
                { "target", target ?? string.Empty },
                { "fast", fast },
                { "reason", reason ?? string.Empty }
            });
        }

        private static void BroadcastMomentVisitUpdate(string momentId)
        {
            if (!IsSyncActive() || string.IsNullOrEmpty(momentId) || SaveData.it == null)
            {
                return;
            }

            SaveData.MomentDataRo m = SaveData.it.momentRo[momentId];
            if (m == null)
            {
                return;
            }

            byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(momentId);
                bw.Write(m.visitCount);
                bw.Write(m.unlocked);
                bw.Write(m.revealedGhosts);
                bw.Write(m.revealedPageInBook);
            });

            SessionManager.SendReliable(MsgType.MomentVisitUpdate, payload);

            FlightRecorder.Record("memory.moment.sent", new Dictionary<string, object>
            {
                { "momentId", momentId },
                { "visitCount", m.visitCount },
                { "unlocked", m.unlocked },
                { "revealedGhosts", m.revealedGhosts },
                { "revealedPageInBook", m.revealedPageInBook }
            });
        }

        private static void BroadcastGhostRevealSync(string momentId, byte phase)
        {
            if (!IsSyncActive() || string.IsNullOrEmpty(momentId))
            {
                return;
            }

            byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(momentId);
                bw.Write(phase);
            });

            SessionManager.SendReliable(MsgType.GhostRevealSync, payload);

            FlightRecorder.Record("memory.ghost.sent", new Dictionary<string, object>
            {
                { "momentId", momentId },
                { "phase", (int)phase }
            });
        }

        private static void SendGhostTrailProgress(string momentId, float flightLoc, bool canSee)
        {
            if (!IsSyncActive() || string.IsNullOrEmpty(momentId))
            {
                return;
            }
            byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(momentId);
                bw.Write(GhostPhaseProgress);
                bw.Write(flightLoc);
                bw.Write(canSee);
            });
            SessionManager.SendUnreliable(MsgType.GhostRevealSync, payload);
        }

        private static void SendMemorySyncState(byte kind, string momentId)
        {
            if (!IsSyncActive() || string.IsNullOrEmpty(momentId))
            {
                return;
            }
            byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(kind);
                bw.Write(momentId);
            });
            SessionManager.SendReliable(MsgType.MemorySyncState, payload);
            FlightRecorder.Record("memory.barrier.sent", new Dictionary<string, object>
            {
                { "kind", (int)kind },
                { "momentId", momentId }
            });
        }

        private static void PollUnlockAndGhostCompletion()
        {
            if (SaveData.it == null)
            {
                return;
            }

            if (!string.IsNullOrEmpty(_pendingPullCorpseMomentId))
            {
                try
                {
                    SaveData.MomentDataRo md = SaveData.it.momentRo[_pendingPullCorpseMomentId];
                    if (md != null && md.unlocked)
                    {
                        string unlockedId = _pendingPullCorpseMomentId;
                        _pendingPullCorpseMomentId = string.Empty;
                        BroadcastMomentVisitUpdate(unlockedId);
                        SendMemorySyncState(MemStateCorpseUnlocked, unlockedId);
                        EmitToast("Unlocked a new memory!");
                    }
                }
                catch
                {
                }
            }

            if (!string.IsNullOrEmpty(_activeGhostRevealMomentId))
            {
                try
                {
                    SaveData.MomentDataRo md = SaveData.it.momentRo[_activeGhostRevealMomentId];
                    if (md != null && md.revealedGhosts)
                    {
                        string doneId = _activeGhostRevealMomentId;
                        _activeGhostRevealMomentId = string.Empty;
                        _ghostTrailInFlight = false;
                        _activeVaporTrail = null;
                        // Symmetric: whichever player finishes first notifies partner so both finish together.
                        BroadcastGhostRevealSync(doneId, GhostPhaseComplete);
                        if (!_ghostCompletionToastShown)
                        {
                            _ghostCompletionToastShown = true;
                            EmitToast("Ghost trail complete.");
                        }
                    }
                }
                catch
                {
                }
            }
        }

        private static void RefreshSceneProgressionObjects()
        {
            ResolveReflection();

            // Refresh Phantoms (deck gates / progressive ship geometry).
            try
            {
                Phantom[] phantoms = UnityEngine.Object.FindObjectsOfType<Phantom>();
                for (int i = 0; i < phantoms.Length; i++)
                {
                    Phantom ph = phantoms[i];
                    if (ph == null) continue;
                    bool wantAfter = false;
                    if (ph.method == Phantom.Method.AfterMomentVisited)
                    {
                        if (!string.IsNullOrEmpty(ph.momentId))
                        {
                            wantAfter = SaveData.it.momentRo[ph.momentId].visited;
                        }
                        if (!string.IsNullOrEmpty(ph.orMomentId))
                        {
                            wantAfter = wantAfter || SaveData.it.momentRo[ph.orMomentId].visited;
                        }
                    }
                    else if (ph.method == Phantom.Method.AfterMomentUnlocked)
                    {
                        if (!string.IsNullOrEmpty(ph.momentId))
                        {
                            wantAfter = SaveData.it.momentRo[ph.momentId].unlocked;
                        }
                        if (!string.IsNullOrEmpty(ph.orMomentId))
                        {
                            wantAfter = wantAfter || SaveData.it.momentRo[ph.orMomentId].unlocked;
                        }
                    }
                    else if (!string.IsNullOrEmpty(ph.externalStatId))
                    {
                        wantAfter = SaveData.it.GetStat(ph.externalStatId, 0) > 0;
                    }
                    ph.Force(wantAfter);
                }
            }
            catch (Exception ex)
            {
                Plugin.LogWarning("Refresh Phantoms failed: " + ex.Message);
            }

            // Refresh VisHiderPartitions.
            try
            {
                VisHiderPartition[] parts = UnityEngine.Object.FindObjectsOfType<VisHiderPartition>();
                for (int i = 0; i < parts.Length; i++)
                {
                    if (parts[i] != null)
                    {
                        parts[i].CheckMomentVisited();
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.LogWarning("Refresh VisHiderPartitions failed: " + ex.Message);
            }

            // Refresh Lanterns driven by LanternPhantom.
            try
            {
                Lantern[] lanterns = UnityEngine.Object.FindObjectsOfType<Lantern>();
                for (int i = 0; i < lanterns.Length; i++)
                {
                    Lantern ln = lanterns[i];
                    if (ln == null) continue;
                    LanternPhantom lp = ln.GetComponentInParent<LanternPhantom>();
                    if (lp != null && lp.wantOn && _fiLanternOn != null)
                    {
                        _fiLanternOn.SetValue(ln, true);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.LogWarning("Refresh LanternPhantoms failed: " + ex.Message);
            }

            // Refresh CorpseBox cached unlocked/visited flags.
            try
            {
                List<CorpseBox> boxes = GetAllCorpseBoxes();
                for (int i = 0; i < boxes.Count; i++)
                {
                    CorpseBox cb = boxes[i];
                    if (cb == null || string.IsNullOrEmpty(cb.visitMomentId)) continue;
                    SaveData.MomentDataRo md = SaveData.it.momentRo[cb.visitMomentId];
                    if (md == null) continue;
                    if (_fiCorpseUnlocked != null)
                    {
                        _fiCorpseUnlocked.SetValue(cb, md.unlocked);
                    }
                    if (_fiCorpseVisited != null)
                    {
                        _fiCorpseVisited.SetValue(cb, md.visited);
                    }
                    if (cb.focusGo != null)
                    {
                        cb.focusGo.SetActive(cb.canVisit);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.LogWarning("Refresh CorpseBox cache failed: " + ex.Message);
            }
        }

        private static bool CompleteGhostRevealLocally(string momentId, bool broadcastIfHost)
        {
            ResolveReflection();
            GhostReveal gr = null;
            try
            {
                gr = UnityEngine.Object.FindObjectOfType<GhostReveal>();
            }
            catch
            {
                gr = null;
            }

            string targetMomentId = momentId;
            if (string.IsNullOrEmpty(targetMomentId) && gr != null && _fiGhostMomentId != null)
            {
                try
                {
                    targetMomentId = _fiGhostMomentId.GetValue(gr) as string;
                }
                catch
                {
                }
            }
            if (string.IsNullOrEmpty(targetMomentId) && SaveData.it != null && SaveData.it.general != null)
            {
                targetMomentId = SaveData.it.general.lastVisitedMomentId;
            }

            int activatedCorpses = 0;
            using (ApplyGuard.Enter())
            {
                if (SaveData.it != null && !string.IsNullOrEmpty(targetMomentId))
                {
                    SaveData.MomentData md = SaveData.it.moment[targetMomentId];
                    if (md != null)
                    {
                        md.revealedGhosts = true;
                    }
                }

                if (gr != null)
                {
                    try
                    {
                        if (gr.allCorpsesInLevel != null)
                        {
                            for (int i = 0; i < gr.allCorpsesInLevel.Count; i++)
                            {
                                Corpse c = gr.allCorpsesInLevel[i];
                                if (c != null && c.gameObject != null && !c.gameObject.activeSelf)
                                {
                                    c.gameObject.SetActive(true);
                                    activatedCorpses++;
                                }
                            }
                        }

                        if (_fiGhostCorpses != null)
                        {
                            List<Corpse> hidden = _fiGhostCorpses.GetValue(gr) as List<Corpse>;
                            if (hidden != null)
                            {
                                for (int i = 0; i < hidden.Count; i++)
                                {
                                    Corpse c = hidden[i];
                                    if (c != null && c.gameObject != null && !c.gameObject.activeSelf)
                                    {
                                        c.gameObject.SetActive(true);
                                        activatedCorpses++;
                                    }
                                }
                            }
                        }

                        if (gr.vaporEmit != null)
                        {
                            gr.vaporEmit.emitting = false;
                        }
                        if (gr.vaporTrail != null)
                        {
                            gr.vaporTrail.enabled = false;
                        }

                        // Move stater to Done if present, then disable GhostReveal cleanly.
                        if (_fiGhostStater != null)
                        {
                            object staterObj = _fiGhostStater.GetValue(gr);
                            if (staterObj != null)
                            {
                                Type stateEnum = typeof(GhostReveal).GetNestedType("State", BindingFlags.NonPublic);
                                if (stateEnum != null)
                                {
                                    object doneVal = Enum.Parse(stateEnum, "Done");
                                    MethodInfo goMi = staterObj.GetType().GetMethod("Go", new Type[] { stateEnum, typeof(bool) });
                                    if (goMi != null)
                                    {
                                        // Disable component first so trail step won't re-enter.
                                        gr.enabled = false;
                                        goMi.Invoke(staterObj, new object[] { doneVal, false });
                                    }
                                }
                            }
                        }

                        gr.enabled = false;
                    }
                    catch (Exception ex)
                    {
                        Plugin.LogWarning("CompleteGhostRevealLocally cleanup error: " + ex.Message);
                    }
                }

                if (Player.instance != null)
                {
                    try
                    {
                        Player.instance.SetGhostReveal(WatchHand.ExploringForce.None);
                    }
                    catch
                    {
                    }
                }

                _activeGhostRevealMomentId = string.Empty;
                _ghostTrailInFlight = false;
                _activeVaporTrail = null;
                _ghostPartnerCanSeeTrail = false;
            }

            if (broadcastIfHost && IsSyncActive() && !string.IsNullOrEmpty(targetMomentId))
            {
                BroadcastGhostRevealSync(targetMomentId, GhostPhaseComplete);
            }

            FlightRecorder.Record("memory.ghost.completed", new Dictionary<string, object>
            {
                { "momentId", targetMomentId ?? string.Empty },
                { "activatedCorpses", activatedCorpses }
            });

            return !string.IsNullOrEmpty(targetMomentId);
        }

        private static List<CorpseBox> GetAllCorpseBoxes()
        {
            List<CorpseBox> list = new List<CorpseBox>();
            if (Player.instance != null &&
                Player.instance.watchHand != null &&
                Player.instance.watchHand.corpseBoxFinder != null &&
                Player.instance.watchHand.corpseBoxFinder.allCorpseBoxesInLevel != null)
            {
                List<CorpseBox> src = Player.instance.watchHand.corpseBoxFinder.allCorpseBoxesInLevel;
                for (int i = 0; i < src.Count; i++)
                {
                    if (src[i] != null) list.Add(src[i]);
                }
                return list;
            }

            CorpseBox[] found = UnityEngine.Object.FindObjectsOfType<CorpseBox>();
            for (int i = 0; i < found.Length; i++)
            {
                if (found[i] != null) list.Add(found[i]);
            }
            return list;
        }

        private static string GetMomentStateName(MomentLogic ml)
        {
            ResolveReflection();
            if (ml == null || _fiMomentStater == null)
            {
                return string.Empty;
            }
            try
            {
                object staterObj = _fiMomentStater.GetValue(ml);
                if (staterObj == null) return string.Empty;
                PropertyInfo pi = staterObj.GetType().GetProperty("curStateId");
                if (pi == null) return string.Empty;
                object val = pi.GetValue(staterObj, null);
                return val != null ? val.ToString() : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void HandleMessage(MsgType msgType, BinaryReader br)
        {
            if (IsSyncBlockedByMutant())
            {
                return;
            }

            switch (msgType)
            {
                case MsgType.SceneTransitionRequest:
                    HandleSceneTransitionRequest(br);
                    break;
                case MsgType.SceneTransitionCommand:
                    HandleSceneTransitionCommand(br);
                    break;
                case MsgType.MomentVisitUpdate:
                    HandleMomentVisitUpdate(br);
                    break;
                case MsgType.GhostRevealSync:
                    HandleGhostRevealSync(br);
                    break;
                case MsgType.MemorySyncState:
                    HandleMemorySyncState(br);
                    break;
            }
        }

        private static void HandleSceneTransitionRequest(BinaryReader br)
        {
            if (!SessionManager.IsHost)
            {
                return;
            }

            string target = br.ReadString();
            bool fast = br.ReadBoolean();
            string reason = br.ReadString();

            if (!IsValidTransitionTarget(target))
            {
                Plugin.LogWarning("Rejected invalid SceneTransitionRequest target='" + target + "' reason='" + reason + "'");
                return;
            }

            FlightRecorder.Record("memory.transition.req_recv", new Dictionary<string, object>
            {
                { "target", target },
                { "fast", fast },
                { "reason", reason ?? string.Empty }
            });

            float now = Time.realtimeSinceStartup;
            if (TargetsMatch(_lastLocalInitiatedTarget, target) && (now - _lastLoadIssuedAt) < TransitionToastDebounceSeconds)
            {
                // Host already initiated this exact transition — ignore duplicate/late partner request.
                return;
            }

            bool blackingOut = false;
            try
            {
                blackingOut = Monitor.blackingOut;
            }
            catch
            {
                blackingOut = false;
            }
            if (blackingOut || (now - _lastLoadIssuedAt) < LoadGuardSeconds)
            {
                PendingTransition queued = new PendingTransition();
                queued.Epoch = SessionManager.TransitionEpoch;
                queued.Target = target;
                queued.Fast = fast;
                queued.InitiatorIsHost = false;
                queued.Silent = false;
                queued.ApplySnapshot = false;
                queued.QueuedAt = now;
                _pendingTransition = queued;
                return;
            }

            string friendly = FormatSceneToast(target);
            BroadcastSceneTransitionCommand(target, fast, false);
            EmitTransitionToast("req:" + friendly, FormatPartnerTransitionToast(target));
            ExecuteLocalSceneLoad(target);
        }

        private static void HandleSceneTransitionCommand(BinaryReader br)
        {
            if (SessionManager.IsHost)
            {
                return;
            }

            uint epoch = br.ReadUInt32();
            string target = br.ReadString();
            bool fast = br.ReadBoolean();
            CanonicalSnapshot preSnap = CanonicalState.ReadSnapshot(br);
            bool initiatorIsHost = true;
            if (br.BaseStream.Position < br.BaseStream.Length)
            {
                initiatorIsHost = br.ReadBoolean();
            }

            if (epoch <= _lastAppliedEpoch)
            {
                Plugin.LogInfo("Ignoring duplicate/stale SceneTransitionCommand epoch=" + epoch + " <= " + _lastAppliedEpoch);
                return;
            }

            if (!IsValidTransitionTarget(target))
            {
                Plugin.LogWarning("Ignoring invalid SceneTransitionCommand target='" + target + "'");
                return;
            }

            PendingTransition cmd = new PendingTransition();
            cmd.Epoch = epoch;
            cmd.Target = target;
            cmd.Fast = fast;
            cmd.InitiatorIsHost = initiatorIsHost;
            cmd.PreSnapshot = preSnap;
            cmd.ApplySnapshot = preSnap != null;
            cmd.QueuedAt = Time.realtimeSinceStartup;

            if (NormalizeTransitionTarget(target) == "Ship")
            {
                _pendingGuestShipJoinSync = true;
                _pendingGuestShipJoinDeadline = cmd.QueuedAt + 12f;
                if (preSnap != null && preSnap.ExploringSpotValid && preSnap.ExploringSpotFootPos.y > -1.0f)
                {
                    _hasGuestDeckHint = true;
                    _guestDeckHintPos = preSnap.ExploringSpotFootPos;
                    _guestDeckHintYaw = preSnap.ExploringSpotLook.eulerAngles.y;
                }
            }

            _pendingTransition = cmd;

            FlightRecorder.Record("memory.transition.cmd_recv", new Dictionary<string, object>
            {
                { "epoch", (int)epoch },
                { "target", target },
                { "fast", fast }
            });
        }

        private static void HandleMomentVisitUpdate(BinaryReader br)
        {
            string momentId = br.ReadString();
            int visitCount = br.ReadInt32();
            bool unlocked = br.ReadBoolean();
            bool revealedGhosts = br.ReadBoolean();
            bool revealedPageInBook = br.ReadBoolean();

            if (SaveData.it == null || string.IsNullOrEmpty(momentId))
            {
                return;
            }

            using (ApplyGuard.Enter())
            {
                SaveData.MomentData md = SaveData.it.moment[momentId];
                if (md != null)
                {
                    if (visitCount > md.visitCount) md.visitCount = visitCount;
                    if (unlocked) md.unlocked = true;
                    if (revealedGhosts) md.revealedGhosts = true;
                    if (revealedPageInBook) md.revealedPageInBook = true;
                }

                if (Story.it != null)
                {
                    Story.Moment sm = Story.it.GetMoment(momentId);
                    if (sm != null)
                    {
                        SaveData.it.UpdateZoneCompletion(sm.zone);
                    }
                }

                RefreshSceneProgressionObjects();
            }

            FlightRecorder.Record("memory.moment.applied", new Dictionary<string, object>
            {
                { "momentId", momentId },
                { "visitCount", visitCount },
                { "unlocked", unlocked },
                { "revealedGhosts", revealedGhosts },
                { "revealedPageInBook", revealedPageInBook }
            });
        }

        private static void HandleGhostRevealSync(BinaryReader br)
        {
            string momentId = br.ReadString();
            byte phase = br.ReadByte();

            if (phase == GhostPhaseProgress)
            {
                float remoteLoc = 0f;
                bool remoteCanSee = false;
                if (br.BaseStream.Position + 5 <= br.BaseStream.Length)
                {
                    remoteLoc = br.ReadSingle();
                    remoteCanSee = br.ReadBoolean();
                }
                if (_ghostTrailInFlight && string.Equals(_activeGhostRevealMomentId, momentId, StringComparison.Ordinal))
                {
                    if (remoteLoc > _ghostRemoteFlightLoc)
                    {
                        _ghostRemoteFlightLoc = remoteLoc;
                    }
                    _ghostPartnerCanSeeTrail = remoteCanSee;
                }
                return;
            }

            FlightRecorder.Record("memory.ghost.recv", new Dictionary<string, object>
            {
                { "momentId", momentId ?? string.Empty },
                { "phase", (int)phase }
            });

            float now = Time.realtimeSinceStartup;
            if (phase == GhostPhaseReady)
            {
                _ghostRemoteReadyMomentId = momentId ?? string.Empty;
                _ghostRemoteReadyAt = now;
                if (_ghostLocalReady && string.Equals(_activeGhostRevealMomentId, momentId, StringComparison.Ordinal) && !_ghostPartnerReady)
                {
                    _ghostPartnerReady = true;
                    EmitToast(GetPartnerName() + " is ready — raise watch together.");
                }
            }
            else if (phase == GhostPhaseLaunch)
            {
                if (_ghostLocalReady && string.Equals(_activeGhostRevealMomentId, momentId, StringComparison.Ordinal))
                {
                    LaunchGhostRevealLocally(momentId, true);
                }
                else
                {
                    _pendingRemoteGhostLaunchMomentId = momentId ?? string.Empty;
                    _pendingRemoteGhostLaunchAt = now;
                }
            }
            else if (phase == GhostPhaseComplete)
            {
                bool hadActive = !string.IsNullOrEmpty(_activeGhostRevealMomentId)
                    && string.Equals(_activeGhostRevealMomentId, momentId, StringComparison.Ordinal);
                CompleteGhostRevealLocally(momentId, false);
                if (!_ghostCompletionToastShown && (hadActive || !string.IsNullOrEmpty(momentId)))
                {
                    _ghostCompletionToastShown = true;
                    EmitToast(GetPartnerName() + " finished the ghost trail.");
                }
            }
        }

        private static void HandleMemorySyncState(BinaryReader br)
        {
            byte kind = br.ReadByte();
            string momentId = br.ReadString();
            if (string.IsNullOrEmpty(momentId))
            {
                return;
            }

            FlightRecorder.Record("memory.barrier.recv", new Dictionary<string, object>
            {
                { "kind", (int)kind },
                { "momentId", momentId }
            });

            float now = Time.realtimeSinceStartup;
            string activeScene = GetActiveSceneName();
            string peer = GetPartnerName();

            switch (kind)
            {
                case MemStatePreRevealReady:
                    _preRevealRemoteReadyMomentId = momentId;
                    _preRevealRemoteReadyAt = now;
                    if (string.Equals(_preRevealMomentId, momentId, StringComparison.Ordinal))
                    {
                        bool wasWaiting = _preRevealLocalReady && !_preRevealPartnerReady && _preRevealToastShown;
                        _preRevealPartnerReady = true;
                        if (wasWaiting)
                        {
                            EmitToast("Starting Logbook reveal!");
                        }
                    }
                    else if (string.Equals(activeScene, momentId, StringComparison.Ordinal) && !_preRevealLocalReady && !_preRevealPartnerNoticeShown)
                    {
                        // Persistent bottom-center banner (GetActiveBarrierBannerText) displays partner wait status without duplicate toast spam.
                        _preRevealPartnerNoticeShown = true;
                    }
                    break;

                case MemStateExitReady:
                    _exitRemoteReadyMomentId = momentId;
                    _exitRemoteReadyAt = now;
                    if (string.Equals(_exitMomentId, momentId, StringComparison.Ordinal))
                    {
                        bool wasWaiting = _exitLocalReady && !_exitPartnerReady && _exitToastShown;
                        _exitPartnerReady = true;
                        if (wasWaiting)
                        {
                            EmitToast("Both at exit door - returning to Ship...");
                        }
                    }
                    else if (string.Equals(activeScene, momentId, StringComparison.Ordinal) && !_exitLocalReady && !_exitPartnerNoticeShown)
                    {
                        // Persistent bottom-center banner shows "<Partner> is waiting at the exit door" cleanly.
                        _exitPartnerNoticeShown = true;
                    }
                    break;

                case MemStateExitCancel:
                    if (string.Equals(_exitRemoteReadyMomentId, momentId, StringComparison.Ordinal))
                    {
                        _exitRemoteReadyMomentId = string.Empty;
                        _exitRemoteReadyAt = -100f;
                    }
                    if (string.Equals(_exitMomentId, momentId, StringComparison.Ordinal))
                    {
                        _exitPartnerReady = false;
                        _exitPartnerNoticeShown = false;
                    }
                    break;

                case MemStateCorpsePullStarted:
                    EmitToast(peer + " is pulling a memory...");
                    break;

                case MemStateCorpseUnlocked:
                    EmitToast(peer + " unlocked a new memory!");
                    break;
            }
        }

        private static bool ShouldHoldPreRevealBarrier(MomentLogic ml)
        {
            if (ml == null || string.IsNullOrEmpty(ml.id))
            {
                return false;
            }
            if (!string.Equals(GetMomentStateName(ml), "PrepRevealingBookPages", StringComparison.Ordinal))
            {
                return false;
            }
            ResolveReflection();
            AudioOneShot music = null;
            try
            {
                if (_fiMomentMusicOneShot != null)
                {
                    music = _fiMomentMusicOneShot.GetValue(ml) as AudioOneShot;
                }
            }
            catch
            {
                music = null;
            }
            bool musicReady = (music == null) || music.done || (ml.musicAudioClip != null && music.time > ml.musicAudioClip.length - 2f);
            if (!musicReady)
            {
                return false;
            }

            float now = Time.realtimeSinceStartup;
            if (!string.Equals(_preRevealMomentId, ml.id, StringComparison.Ordinal))
            {
                _preRevealMomentId = ml.id;
                _preRevealLocalReady = false;
                _preRevealToastShown = false;
                _preRevealWaitStart = now;
                _preRevealPartnerReady = string.Equals(_preRevealRemoteReadyMomentId, ml.id, StringComparison.Ordinal)
                    && (now - _preRevealRemoteReadyAt) < StaleReadyWindowSeconds;
                if (_preRevealPartnerReady)
                {
                    _preRevealRemoteReadyMomentId = string.Empty;
                }
            }

            if (!_preRevealLocalReady)
            {
                _preRevealLocalReady = true;
                _preRevealWaitStart = now;
                SendMemorySyncState(MemStatePreRevealReady, ml.id);
            }

            if (_preRevealPartnerReady)
            {
                return false;
            }

            if ((now - _preRevealWaitStart) >= PreRevealBarrierTimeoutSeconds)
            {
                FlightRecorder.Record("memory.prereveal.timeout", new Dictionary<string, object> { { "momentId", ml.id } });
                if (_preRevealToastShown)
                {
                    EmitToast("Partner didn't reach reveal in time — continuing.");
                }
                return false;
            }

            try
            {
                Monitor.BlackOut(1);
                Game.BlockPauseMenuForOneFrame();
            }
            catch
            {
            }

            if (!_preRevealToastShown && (now - _preRevealWaitStart) >= WaitToastGraceSeconds)
            {
                // Shown via persistent bottom-center banner (GetActiveBarrierBannerText).
                _preRevealToastShown = true;
            }
            return true;
        }

        private static bool LaunchGhostRevealLocally(string momentId, bool fromRemote)
        {
            if (_ghostLocalLaunched)
            {
                return true;
            }
            ResolveReflection();
            GhostReveal gr = null;
            try
            {
                gr = UnityEngine.Object.FindObjectOfType<GhostReveal>();
            }
            catch
            {
                gr = null;
            }
            if (gr == null || !gr.enabled || gr.vaporTrail == null || gr.vaporEmit == null || gr.vaporEmit.source == null)
            {
                return false;
            }

            string curState = string.Empty;
            object staterObj = null;
            try
            {
                if (_fiGhostStater != null)
                {
                    staterObj = _fiGhostStater.GetValue(gr);
                    if (staterObj != null)
                    {
                        PropertyInfo pi = staterObj.GetType().GetProperty("curStateId");
                        if (pi != null)
                        {
                            object v = pi.GetValue(staterObj, null);
                            curState = v != null ? v.ToString() : string.Empty;
                        }
                    }
                }
            }
            catch
            {
                return false;
            }

            if (!string.Equals(curState, "WaitingToLaunchTrail", StringComparison.Ordinal))
            {
                return false;
            }

            try
            {
                _suppressGhostLaunchBroadcast = true;
                _ghostLocalLaunched = true;
                _ghostTrailInFlight = true;
                _activeVaporTrail = gr.vaporTrail;
                gr.vaporEmit.emitting = false;
                gr.vaporTrail.Launch(gr.vaporEmit.source.position);

                Type stateEnum = typeof(GhostReveal).GetNestedType("State", BindingFlags.NonPublic);
                if (stateEnum != null && staterObj != null)
                {
                    object flightVal = Enum.Parse(stateEnum, "TrailInFlight");
                    MethodInfo goMi = staterObj.GetType().GetMethod("Go", new Type[] { stateEnum, typeof(bool) });
                    if (goMi != null)
                    {
                        goMi.Invoke(staterObj, new object[] { flightVal, false });
                    }
                }

                if (!_ghostLaunchToastShown)
                {
                    _ghostLaunchToastShown = true;
                    EmitToast(fromRemote ? (GetPartnerName() + " launched the ghost trail.") : "Launched the ghost trail.");
                }
                return true;
            }
            catch (Exception ex)
            {
                Plugin.LogWarning("LaunchGhostRevealLocally error: " + ex.Message);
                return false;
            }
            finally
            {
                _suppressGhostLaunchBroadcast = false;
            }
        }

        private static void HandleSnapshotApplied(CanonicalSnapshot snap)
        {
            if (snap == null || SessionManager.IsHost || IsSyncBlockedByMutant())
            {
                return;
            }

            string target = snap.ActiveScene ?? string.Empty;
            bool isPlayScene = (target == "Ship" || target == "Office" || target.StartsWith("d0", StringComparison.Ordinal));
            if (!isPlayScene)
            {
                return;
            }

            if (target == "Ship")
            {
                _pendingGuestShipJoinSync = true;
                _pendingGuestShipJoinDeadline = Time.realtimeSinceStartup + 12f;
                if (snap.ExploringSpotValid && snap.ExploringSpotFootPos.y > -1.0f)
                {
                    _hasGuestDeckHint = true;
                    _guestDeckHintPos = snap.ExploringSpotFootPos;
                    _guestDeckHintYaw = snap.ExploringSpotLook.eulerAngles.y;
                }
            }

            string cur = GetActiveSceneName();
            if (cur == target)
            {
                return;
            }

            // CanonicalState.ApplyToGame already ran right before OnSnapshotApplied.
            PendingTransition cmd = new PendingTransition();
            cmd.Epoch = SessionManager.TransitionEpoch;
            cmd.Target = target;
            cmd.Fast = true;
            cmd.InitiatorIsHost = true;
            cmd.Silent = true;
            cmd.PreSnapshot = null;
            cmd.ApplySnapshot = false;
            cmd.QueuedAt = Time.realtimeSinceStartup;
            _pendingTransition = cmd;

            FlightRecorder.Record("memory.latejoin.queued", new Dictionary<string, object>
            {
                { "fromScene", cur },
                { "targetScene", target },
                { "epoch", (int)SessionManager.TransitionEpoch }
            });
        }

        private static void RegisterBridgeVerbs()
        {
            CoopBridgeServer.Register("watch.listCorpses", delegate(Dictionary<string, object> p)
            {
                List<CorpseBox> boxes = GetAllCorpseBoxes();
                Vector3 foot = Player.instance != null ? Player.instance.footPos : Vector3.zero;
                List<object> items = new List<object>(boxes.Count);

                for (int i = 0; i < boxes.Count; i++)
                {
                    CorpseBox cb = boxes[i];
                    if (cb == null) continue;
                    Vector3 c = cb.worldBounds.center;
                    Dictionary<string, object> center = new Dictionary<string, object>();
                    center["x"] = Math.Round(c.x, 3);
                    center["y"] = Math.Round(c.y, 3);
                    center["z"] = Math.Round(c.z, 3);

                    Dictionary<string, object> d = new Dictionary<string, object>();
                    d["visitMomentId"] = cb.visitMomentId ?? string.Empty;
                    d["center"] = center;
                    d["distance"] = Math.Round(Vector3.Distance(foot, c), 3);
                    d["alreadyUnlocked"] = cb.alreadyUnlocked;
                    d["alreadyVisited"] = cb.alreadyVisited;
                    d["canVisit"] = cb.canVisit;
                    d["inceptive"] = cb.inceptive;
                    d["activeInHierarchy"] = cb.gameObject.activeInHierarchy;
                    items.Add(d);
                }

                Dictionary<string, object> res = new Dictionary<string, object>();
                res["corpses"] = items;
                res["count"] = items.Count;
                return res;
            });

            CoopBridgeServer.Register("watch.useCorpse", delegate(Dictionary<string, object> p)
            {
                string momentId = global::ObraDinnCoop.Bridge.SimpleJson.GetString(p, "momentId", string.Empty);
                bool fast = global::ObraDinnCoop.Bridge.SimpleJson.GetBool(p, "fast", true);
                if (string.IsNullOrEmpty(momentId))
                {
                    throw new ArgumentException("Missing momentId");
                }

                // If Guest is connected and sync enabled, route through Host-authoritative request.
                if (SessionManager.IsGuest && IsSyncActive())
                {
                    SendSceneTransitionRequest(momentId, fast, "watch.useCorpse");
                    Dictionary<string, object> gd = new Dictionary<string, object>();
                    gd["requested"] = true;
                    gd["momentId"] = momentId;
                    gd["fast"] = fast;
                    gd["mode"] = "request";
                    return gd;
                }

                CorpseBox targetBox = null;
                List<CorpseBox> boxes = GetAllCorpseBoxes();
                for (int i = 0; i < boxes.Count; i++)
                {
                    if (boxes[i] != null && boxes[i].visitMomentId == momentId)
                    {
                        targetBox = boxes[i];
                        break;
                    }
                }

                WatchHost host = null;
                if (Player.instance != null && Player.instance.watchHand != null)
                {
                    host = Player.instance.watchHand.host;
                }
                MomentLogic ml = host as MomentLogic;
                if (ml == null)
                {
                    ml = UnityEngine.Object.FindObjectOfType<MomentLogic>();
                }
                if (host == null)
                {
                    host = ml;
                }
                if (host == null)
                {
                    throw new InvalidOperationException("No active WatchHost in scene");
                }

                BookSync.ForceCloseBookAndResumePlay();

                string mode = "enter";
                if (ml != null && !ml.isFinal && targetBox != null)
                {
                    if (!targetBox.alreadyUnlocked && !targetBox.alreadyVisited)
                    {
                        mode = "pull";
                        ml.StartPullCorpse(targetBox);
                    }
                    else if (targetBox.canVisit)
                    {
                        mode = "inception";
                        ml.StartInception(targetBox);
                    }
                    else
                    {
                        host.StartEnterMoment(momentId, fast);
                    }
                }
                else
                {
                    host.StartEnterMoment(momentId, fast);
                }

                Dictionary<string, object> res = new Dictionary<string, object>();
                res["started"] = true;
                res["momentId"] = momentId;
                res["fast"] = fast;
                res["mode"] = mode;
                return res;
            });

            CoopBridgeServer.Register("memory.getState", delegate(Dictionary<string, object> p)
            {
                MomentLogic ml = UnityEngine.Object.FindObjectOfType<MomentLogic>();
                GhostReveal gr = UnityEngine.Object.FindObjectOfType<GhostReveal>();

                string lastVisited = string.Empty;
                int visitedCount = 0;
                if (SaveData.it != null)
                {
                    if (SaveData.it.general != null)
                    {
                        lastVisited = SaveData.it.general.lastVisitedMomentId ?? string.Empty;
                    }
                    if (Story.it != null)
                    {
                        foreach (string mid in Story.it.IterateAllMomentIds(false))
                        {
                            if (!string.IsNullOrEmpty(mid) && SaveData.it.momentRo[mid].visited)
                            {
                                visitedCount++;
                            }
                        }
                    }
                }

                bool exitOpen = false;
                Dictionary<string, object> exitPortalPos = null;
                if (ml != null && ml.exitPortal != null)
                {
                    Transform openTr = ml.exitPortal.transform.FindDescendant("open", true);
                    exitOpen = openTr != null && openTr.gameObject.activeSelf;
                    Vector3 ep = ml.exitPortal.transform.position;
                    exitPortalPos = new Dictionary<string, object>
                    {
                        { "x", Math.Round(ep.x, 3) },
                        { "y", Math.Round(ep.y, 3) },
                        { "z", Math.Round(ep.z, 3) }
                    };
                }

                Dictionary<string, object> firstFacePos = null;
                try
                {
                    Face[] faces = UnityEngine.Object.FindObjectsOfType<Face>();
                    if (faces != null)
                    {
                        Player pl = Player.instance;
                        Vector3 plPos = pl != null ? pl.eyePos : Vector3.zero;
                        float bestD = float.MaxValue;
                        for (int i = 0; i < faces.Length; i++)
                        {
                            Face f = faces[i];
                            if (f == null || !f.gameObject.activeInHierarchy) continue;
                            float d2 = (f.worldOrigin - plPos).sqrMagnitude;
                            if (d2 < bestD)
                            {
                                bestD = d2;
                                Vector3 fo = f.worldOrigin;
                                firstFacePos = new Dictionary<string, object>
                                {
                                    { "x", Math.Round(fo.x, 3) },
                                    { "y", Math.Round(fo.y, 3) },
                                    { "z", Math.Round(fo.z, 3) }
                                };
                            }
                        }
                    }
                }
                catch
                {
                }

                Dictionary<string, object> d = new Dictionary<string, object>();
                d["activeScene"] = GetActiveSceneName();
                d["momentId"] = ml != null ? (ml.id ?? string.Empty) : string.Empty;
                d["isFinal"] = ml != null && ml.isFinal;
                d["stateName"] = GetMomentStateName(ml);
                d["exitPortalOpen"] = exitOpen;
                d["exitPortalPos"] = exitPortalPos;
                d["firstFacePos"] = firstFacePos;
                d["hasGhostReveal"] = gr != null && gr.enabled;
                d["preRevealWaiting"] = _preRevealLocalReady && !_preRevealPartnerReady;
                d["exitWaiting"] = _exitLocalReady && !_exitPartnerReady;
                d["ghostLocalReady"] = _ghostLocalReady;
                d["ghostPartnerReady"] = _ghostPartnerReady;
                d["ghostTrailInFlight"] = _ghostTrailInFlight;
                d["pullableCorpseId"] = (ml != null && ml.pullableCorpseBox != null)
                    ? (ml.pullableCorpseBox.visitMomentId ?? string.Empty)
                    : string.Empty;
                d["lastVisitedMomentId"] = lastVisited;
                d["visitedMomentCount"] = visitedCount;
                return d;
            });

            CoopBridgeServer.Register("memory.skipDialog", delegate(Dictionary<string, object> p)
            {
                bool skipped = false;
                string detail = string.Empty;

                Dialog dlg = null;
                MomentLogic ml = UnityEngine.Object.FindObjectOfType<MomentLogic>();
                if (ml != null && ml.dialog != null)
                {
                    dlg = ml.dialog;
                }
                else if (Game.instance != null)
                {
                    dlg = Game.instance.dialog;
                }

                if (dlg != null && dlg.isPlaying)
                {
                    if (ml != null && !ml.isFinal)
                    {
                        dlg.SwitchToAudioOnly();
                        detail = "SwitchToAudioOnly";
                    }
                    else
                    {
                        dlg.Stop(true);
                        detail = "Stop";
                    }
                    skipped = true;
                }

                Dictionary<string, object> res = new Dictionary<string, object>();
                res["skipped"] = skipped;
                res["action"] = detail;
                res["momentState"] = GetMomentStateName(ml);
                return res;
            });

            CoopBridgeServer.Register("memory.exit", delegate(Dictionary<string, object> p)
            {
                bool completeVisit = global::ObraDinnCoop.Bridge.SimpleJson.GetBool(p, "completeVisit", false);
                string completedId = string.Empty;
                if (completeVisit)
                {
                    MomentLogic ml = UnityEngine.Object.FindObjectOfType<MomentLogic>();
                    if (ml != null && !ml.isFinal && !string.IsNullOrEmpty(ml.id) && SaveData.it != null)
                    {
                        completedId = ml.id;
                        try
                        {
                            MethodInfo addVisitMi = typeof(MomentLogic).GetMethod("AddVisitCountToSaveData", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                            if (addVisitMi != null)
                            {
                                addVisitMi.Invoke(ml, null);
                            }
                        }
                        catch (Exception ex)
                        {
                            Plugin.LogWarning("memory.exit AddVisitCountToSaveData: " + ex.Message);
                        }
                        SaveData.MomentData md = SaveData.it.moment[ml.id];
                        if (md != null)
                        {
                            if (md.visitCount <= 0) md.visitCount = 1;
                            md.revealedPageInBook = true;
                        }
                        if (SaveData.it.general != null)
                        {
                            SaveData.it.general.lastVisitedMomentId = ml.id;
                        }
                        try
                        {
                            if (Story.it != null)
                            {
                                Story.Moment sm = Story.it.GetMoment(ml.id);
                                if (sm != null)
                                {
                                    SaveData.it.UpdateZoneCompletion(sm.zone);
                                }
                            }
                        }
                        catch
                        {
                        }
                        BroadcastMomentVisitUpdate(ml.id);
                    }
                }
                BookSync.ForceCloseBookForSceneChange();
                Game.LoadExploringScene();
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["requested"] = true;
                res["completedVisit"] = completeVisit;
                res["completedMomentId"] = completedId;
                res["isHost"] = SessionManager.IsHost;
                res["connected"] = SessionManager.IsConnected;
                return res;
            });

            CoopBridgeServer.Register("ghost.completeReveal", delegate(Dictionary<string, object> p)
            {
                string momentId = global::ObraDinnCoop.Bridge.SimpleJson.GetString(p, "momentId", string.Empty);
                bool ok = CompleteGhostRevealLocally(momentId, true);
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["completed"] = ok;
                res["momentId"] = momentId;
                return res;
            });
        }

        // ---- Harmony Patches (discovered automatically by Plugin.PatchModule) ----

        [HarmonyPatch(typeof(Game), "LoadMomentScene", new Type[] { typeof(string) })]
        private static class Patch_LoadMomentScene
        {
            private static bool Prefix(string momentId)
            {
                if (ApplyGuard.IsActive)
                {
                    return true;
                }
                if (!IsSyncActive())
                {
                    if (!RemotePlayerPuppet.IsUsingNativeRig && RemotePlayerPuppet.TryStartNativeRigPreload(momentId))
                    {
                        return false;
                    }
                    return true;
                }

                if (SessionManager.IsHost)
                {
                    float now = Time.realtimeSinceStartup;
                    _lastLocalInitiatedTarget = NormalizeTransitionTarget(momentId);
                    _lastLocalInitiatedAt = now;
                    _lastLoadIssuedAt = now;
                    string friendly = FormatSceneToast(momentId);
                    BroadcastSceneTransitionCommand(momentId, true, true);
                    EmitTransitionToast("enter:" + friendly, "Entering " + friendly + "...");
                    BookSync.ForceCloseBookForSceneChange();
                    if (!RemotePlayerPuppet.IsUsingNativeRig && RemotePlayerPuppet.TryStartNativeRigPreload(momentId))
                    {
                        return false;
                    }
                    return true;
                }

                SendSceneTransitionRequest(momentId, true, "LoadMomentScene");
                return false;
            }
        }

        [HarmonyPatch(typeof(Game), "LoadExploringScene")]
        private static class Patch_LoadExploringScene
        {
            private static bool Prefix()
            {
                if (ApplyGuard.IsActive || !IsSyncActive())
                {
                    return true;
                }

                if (SessionManager.IsHost)
                {
                    float now = Time.realtimeSinceStartup;
                    if (TargetsMatch(_lastLocalInitiatedTarget, ExploringToken) && (now - _lastLoadIssuedAt) < LoadGuardSeconds)
                    {
                        return false;
                    }
                    _lastLocalInitiatedTarget = "Ship";
                    _lastLocalInitiatedAt = now;
                    _lastLoadIssuedAt = now;
                    BroadcastSceneTransitionCommand(ExploringToken, true, true);
                    EmitTransitionToast("enter:Ship", "Entering Ship...");
                    BookSync.ForceCloseBookForSceneChange();
                    return true;
                }

                SendSceneTransitionRequest(ExploringToken, true, "LoadExploringScene");
                return false;
            }
        }

        [HarmonyPatch(typeof(Game), "LoadStartingShip")]
        private static class Patch_LoadStartingShip
        {
            private static bool Prefix()
            {
                if (ApplyGuard.IsActive || !IsSyncActive())
                {
                    return true;
                }

                if (SessionManager.IsHost)
                {
                    float now = Time.realtimeSinceStartup;
                    _lastLocalInitiatedTarget = "Ship";
                    _lastLocalInitiatedAt = now;
                    _lastLoadIssuedAt = now;
                    BroadcastSceneTransitionCommand("Ship", true, true);
                    EmitTransitionToast("enter:Ship", "Entering Ship...");
                    BookSync.ForceCloseBookForSceneChange();
                    return true;
                }

                return true;
            }
        }

        [HarmonyPatch(typeof(MomentLogic), "StartEnterMoment", new Type[] { typeof(string), typeof(bool) })]
        private static class Patch_StartEnterMoment
        {
            private static bool Prefix(string enterMomentId_, bool fast)
            {
                if (ApplyGuard.IsActive || !IsSyncActive())
                {
                    return true;
                }

                if (!SessionManager.IsHost)
                {
                    if (Game.IsValidScene(enterMomentId_))
                    {
                        SendSceneTransitionRequest(enterMomentId_, fast, "StartEnterMoment");
                    }
                    return false;
                }

                BookSync.ForceCloseBookAndResumePlay();
                return true;
            }
        }

        [HarmonyPatch(typeof(MomentLogic), "AddVisitCountToSaveData")]
        private static class Patch_AddVisitCountToSaveData
        {
            private static bool Prefix()
            {
                // Host-authoritative visitCount prevents double-incrementing (0 -> 1 -> 2)
                // when both peers exit the same co-op memory together.
                if (ApplyGuard.IsActive || !IsSyncActive())
                {
                    return true;
                }
                return SessionManager.IsHost;
            }

            private static void Postfix(MomentLogic __instance)
            {
                if (ApplyGuard.IsActive || !IsSyncActive() || !SessionManager.IsHost || __instance == null)
                {
                    return;
                }
                BroadcastMomentVisitUpdate(__instance.id);
            }
        }

        [HarmonyPatch(typeof(MomentLogic), "Update")]
        private static class Patch_MomentLogicUpdate
        {
            private static bool Prefix(MomentLogic __instance)
            {
                if (RemotePlayerPuppet.IsPreloadingNativeRig)
                {
                    return false;
                }
                if (ApplyGuard.IsActive || !IsSyncActive() || __instance == null || __instance.isFinal)
                {
                    return true;
                }
                return !ShouldHoldPreRevealBarrier(__instance);
            }
        }

        [HarmonyPatch(typeof(MomentLogic), "Start")]
        private static class Patch_MomentLogicStartPreloadGuard
        {
            private static bool Prefix()
            {
                return !RemotePlayerPuppet.IsPreloadingNativeRig;
            }
        }

        [HarmonyPatch(typeof(GhostReveal), "Start")]
        private static class Patch_GhostRevealStartPreloadGuard
        {
            private static bool Prefix()
            {
                return !RemotePlayerPuppet.IsPreloadingNativeRig;
            }
        }

        [HarmonyPatch(typeof(Player), "Start")]
        private static class Patch_PlayerStartPreloadGuard
        {
            private static bool Prefix()
            {
                return !RemotePlayerPuppet.IsPreloadingNativeRig;
            }
        }

        [HarmonyPatch(typeof(ExitPortal), "get_outsideT")]
        private static class Patch_ExitPortalGetOutsideT
        {
            private static void Postfix(ExitPortal __instance, ref float __result)
            {
                if (ApplyGuard.IsActive || !IsSyncActive() || __result <= 0f || __instance == null)
                {
                    return;
                }
                string mid = __instance.momentId;
                if (string.IsNullOrEmpty(mid) || !mid.StartsWith("d0", StringComparison.Ordinal))
                {
                    return;
                }

                float now = Time.realtimeSinceStartup;
                if (!string.Equals(_exitMomentId, mid, StringComparison.Ordinal))
                {
                    _exitMomentId = mid;
                    _exitLocalReady = false;
                    _exitToastShown = false;
                    _exitWaitStart = now;
                    _exitPartnerReady = string.Equals(_exitRemoteReadyMomentId, mid, StringComparison.Ordinal)
                        && (now - _exitRemoteReadyAt) < StaleReadyWindowSeconds;
                    if (_exitPartnerReady)
                    {
                        _exitRemoteReadyMomentId = string.Empty;
                    }
                }

                _exitLocalPortal = __instance;
                if (!_exitLocalReady)
                {
                    _exitLocalReady = true;
                    _exitWaitStart = now;
                    SendMemorySyncState(MemStateExitReady, mid);
                }

                if (_exitPartnerReady)
                {
                    return;
                }

                if ((now - _exitWaitStart) >= ExitBarrierTimeoutSeconds)
                {
                    FlightRecorder.Record("memory.exit.timeout", new Dictionary<string, object> { { "momentId", mid } });
                    if (_exitToastShown)
                    {
                        EmitToast("Auto-exiting memory...");
                    }
                    return;
                }

                if (!_exitToastShown && (now - _exitWaitStart) >= WaitToastGraceSeconds)
                {
                    // Shown via persistent bottom-center countdown banner (GetActiveBarrierBannerText).
                    _exitToastShown = true;
                }
                __result = 0f;
            }
        }

        [HarmonyPatch(typeof(MomentLogic), "StartPullCorpse", new Type[] { typeof(CorpseBox) })]
        private static class Patch_StartPullCorpse
        {
            private static void Postfix(CorpseBox corpseBox)
            {
                if (ApplyGuard.IsActive || corpseBox == null)
                {
                    return;
                }
                string id = corpseBox.visitMomentId ?? string.Empty;
                _pendingPullCorpseMomentId = id;
                SendMemorySyncState(MemStateCorpsePullStarted, id);
                EmitToast("Activating pocket watch...");
                FlightRecorder.Record("memory.pull.started", new Dictionary<string, object> { { "momentId", id } });
            }
        }

        [HarmonyPatch(typeof(MomentLogic), "StartInception", new Type[] { typeof(CorpseBox) })]
        private static class Patch_StartInception
        {
            private static void Postfix(CorpseBox corpseBox)
            {
                if (ApplyGuard.IsActive || corpseBox == null)
                {
                    return;
                }
                string id = corpseBox.visitMomentId ?? string.Empty;
                EmitTransitionToast("inception:" + id, "Entering linked memory...");
                FlightRecorder.Record("memory.inception.started", new Dictionary<string, object> { { "momentId", id } });
            }
        }

        [HarmonyPatch(typeof(GhostReveal), "Init")]
        private static class Patch_GhostRevealInit
        {
            private static void Prefix(GhostReveal __instance)
            {
                if (__instance == null || ApplyGuard.IsActive || SaveData.it == null || SaveData.it.general == null)
                {
                    return;
                }
                try
                {
                    string lastVisited = SaveData.it.general.lastVisitedMomentId;
                    if (string.IsNullOrEmpty(lastVisited) || __instance.pathsRoot == null || __instance.allCorpsesInLevel == null)
                    {
                        return;
                    }
                    SaveData.MomentDataRo md = SaveData.it.momentRo[lastVisited];
                    if (md != null && md.revealedGhosts)
                    {
                        return;
                    }
                    Transform pathTr = __instance.pathsRoot.transform.Find(lastVisited);
                    if (pathTr == null)
                    {
                        return;
                    }
                    VaporTrailPath path = pathTr.GetComponent<VaporTrailPath>();
                    if (path == null || path.stops == null || path.stops.Count == 0)
                    {
                        return;
                    }
                    // Ensure scene Phantoms/VisHiders reflect current SaveData before GhostReveal looks up corpses.
                    RefreshSceneProgressionObjects();
                    for (int i = 0; i < path.stops.Count; i++)
                    {
                        string targetName = "body_" + path.stops[i].crewId;
                        bool anyActive = false;
                        Corpse inactiveMatch = null;
                        for (int j = 0; j < __instance.allCorpsesInLevel.Count; j++)
                        {
                            Corpse c = __instance.allCorpsesInLevel[j];
                            if (c == null || c.name != targetName) continue;
                            if (c.isActiveAndEnabled)
                            {
                                anyActive = true;
                                break;
                            }
                            inactiveMatch = c;
                        }
                        if (!anyActive && inactiveMatch != null && inactiveMatch.gameObject != null)
                        {
                            inactiveMatch.gameObject.SetActive(true);
                            Plugin.LogInfo("GhostReveal pre-activated corpse for trail init: " + targetName);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Plugin.LogWarning("GhostReveal.Init Prefix warning: " + ex.Message);
                }
            }

            private static void Postfix(GhostReveal __instance, object __result)
            {
                if (__instance == null || __result == null || ApplyGuard.IsActive || !IsSyncActive())
                {
                    return;
                }
                ResolveReflection();
                if (_fiInitResultTurnOn == null || _fiGhostMomentId == null)
                {
                    return;
                }

                try
                {
                    bool turnOn = (bool)_fiInitResultTurnOn.GetValue(__result);
                    if (!turnOn)
                    {
                        return;
                    }
                    string momentId = _fiGhostMomentId.GetValue(__instance) as string;
                    if (string.IsNullOrEmpty(momentId))
                    {
                        return;
                    }
                    float now = Time.realtimeSinceStartup;
                    _activeGhostRevealMomentId = momentId;
                    _ghostLocalReady = true;
                    _ghostLocalLaunched = false;
                    _ghostTrailInFlight = false;
                    _ghostCompletionToastShown = false;
                    _ghostLaunchToastShown = false;
                    _ghostRemoteFlightLoc = 0f;
                    _ghostPartnerCanSeeTrail = false;
                    _ghostPartnerReady = string.Equals(_ghostRemoteReadyMomentId, momentId, StringComparison.Ordinal)
                        && (now - _ghostRemoteReadyAt) < StaleReadyWindowSeconds;
                    if (_ghostPartnerReady)
                    {
                        _ghostRemoteReadyMomentId = string.Empty;
                    }

                    // Symmetric: both peers report Ready (no duplicate "Ghost trail active" toast!).
                    BroadcastGhostRevealSync(momentId, GhostPhaseReady);

                    // If partner already launched the trail while we were still loading Ship, join immediately.
                    if (string.Equals(_pendingRemoteGhostLaunchMomentId, momentId, StringComparison.Ordinal)
                        && (now - _pendingRemoteGhostLaunchAt) < StaleReadyWindowSeconds)
                    {
                        _pendingRemoteGhostLaunchMomentId = string.Empty;
                        if (LaunchGhostRevealLocally(momentId, true))
                        {
                            return;
                        }
                    }

                    EmitToast(_ghostPartnerReady
                        ? "Ghost trail ready — raise watch together."
                        : ("Ghost trail ready — waiting for " + GetPartnerName() + "..."));
                }
                catch (Exception ex)
                {
                    Plugin.LogWarning("GhostReveal.Init Postfix error: " + ex.Message);
                }
            }
        }

        [HarmonyPatch(typeof(VaporTrail), "Launch", new Type[] { typeof(Vector3) })]
        private static class Patch_VaporTrailLaunch
        {
            private static void Postfix(VaporTrail __instance)
            {
                if (ApplyGuard.IsActive || !IsSyncActive() || __instance == null || string.IsNullOrEmpty(_activeGhostRevealMomentId))
                {
                    return;
                }
                _activeVaporTrail = __instance;
                _ghostTrailInFlight = true;
                _ghostLocalLaunched = true;
                if (!_suppressGhostLaunchBroadcast)
                {
                    BroadcastGhostRevealSync(_activeGhostRevealMomentId, GhostPhaseLaunch);
                    if (!_ghostLaunchToastShown)
                    {
                        _ghostLaunchToastShown = true;
                        EmitToast("Launched the ghost trail.");
                    }
                }
            }
        }

        [HarmonyPatch(typeof(VaporTrail), "Update")]
        private static class Patch_VaporTrailUpdate
        {
            private static void Prefix(VaporTrail __instance)
            {
                _insideVaporTrailUpdate = false;
                if (ApplyGuard.IsActive || !IsSyncActive() || !_ghostTrailInFlight || __instance == null || __instance != _activeVaporTrail || !__instance.inFlight)
                {
                    return;
                }
                ResolveReflection();
                try
                {
                    float localLoc = _fiVaporFlightLoc != null ? (float)_fiVaporFlightLoc.GetValue(__instance) : 0f;
                    float totalLen = _fiVaporTotalLength != null ? (float)_fiVaporTotalLength.GetValue(__instance) : 0f;
                    if (_ghostRemoteFlightLoc > localLoc + 0.2f && _fiVaporFlightLoc != null)
                    {
                        float cap = totalLen > 0f ? (totalLen + __instance.spread) : _ghostRemoteFlightLoc;
                        float target = Mathf.Min(_ghostRemoteFlightLoc, cap);
                        float nextLoc = Mathf.Lerp(localLoc, target, 0.35f);
                        _fiVaporFlightLoc.SetValue(__instance, nextLoc);
                        localLoc = nextLoc;
                    }
                    float now = Time.realtimeSinceStartup;
                    if ((now - _ghostLastProgressSentAt) >= GhostProgressIntervalSeconds)
                    {
                        _ghostLastProgressSentAt = now;
                        bool canSee = _lastLocalTrailCanSee;
                        if (_miVaporGetLocWorldPos != null)
                        {
                            Vector3 wp = (Vector3)_miVaporGetLocWorldPos.Invoke(__instance, new object[] { localLoc });
                            canSee = Player.CanSee(wp);
                        }
                        SendGhostTrailProgress(_activeGhostRevealMomentId, localLoc, canSee);
                    }
                }
                catch
                {
                }
                _insideVaporTrailUpdate = true;
            }

            private static Exception Finalizer(Exception __exception)
            {
                _insideVaporTrailUpdate = false;
                return __exception;
            }
        }

        [HarmonyPatch(typeof(Player), "CanSee", new Type[] { typeof(Vector3) })]
        private static class Patch_PlayerCanSeeForTrail
        {
            private static void Postfix(ref bool __result)
            {
                if (!_insideVaporTrailUpdate)
                {
                    return;
                }
                _lastLocalTrailCanSee = __result;
                if (!__result && _ghostPartnerCanSeeTrail)
                {
                    __result = true;
                }
            }
        }
    }
}
