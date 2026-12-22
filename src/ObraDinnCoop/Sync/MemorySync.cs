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

        private const byte GhostPhaseStart = 1;
        private const byte GhostPhaseComplete = 2;

        private const string ExploringToken = "__EXPLORING__";
        private const float LoadGuardSeconds = 0.75f;
        private const float TransitionToastDebounceSeconds = 2.5f;
        private const float TransitionRequestDebounceSeconds = 2.0f;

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
        }

        private static PendingTransition _pendingTransition;
        private static string _pendingPullCorpseMomentId = string.Empty;
        private static string _activeGhostRevealMomentId = string.Empty;
        private static string _pendingGuestOffsetScene = string.Empty;
        private static float _pendingGuestOffsetDeadline;
        private static bool _pendingGuestShipJoinSync;
        private static float _pendingGuestShipJoinDeadline;
        private static bool _didInitialShipJoinSync;

        // Cached reflection fields for private game internals.
        private static bool _reflectionResolved;
        private static FieldInfo _fiCorpseUnlocked;
        private static FieldInfo _fiCorpseVisited;
        private static FieldInfo _fiLanternOn;
        private static FieldInfo _fiMomentStater;
        private static FieldInfo _fiGhostMomentId;
        private static FieldInfo _fiGhostCorpses;
        private static FieldInfo _fiGhostStater;
        private static FieldInfo _fiInitResultTurnOn;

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

                if (!blackingOut && (now - _lastLoadIssuedAt >= LoadGuardSeconds))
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

            // One-shot Guest Ship spawn sync ONLY on initial rowboat join when Host is already aboard on deck.
            if (_pendingGuestShipJoinSync)
            {
                if (SessionManager.IsHost || !SessionManager.IsConnected || _didInitialShipJoinSync || now >= _pendingGuestShipJoinDeadline)
                {
                    _pendingGuestShipJoinSync = false;
                }
                else
                {
                    string activeShip = GetActiveSceneName();
                    if (string.Equals(activeShip, "Ship", StringComparison.Ordinal)
                        && Player.instance != null
                        && Player.instance.motor != null
                        && Player.instance.motor.physical != null
                        && Player.instance.motor.publishedToTransformAtLeastOnce
                        && RemotePlayerPuppet.HasPose
                        && string.Equals(RemotePlayerPuppet.CurrentScene, "Ship", StringComparison.Ordinal)
                        && (now - RemotePlayerPuppet.LastPoseRealTime) <= 2.0f)
                    {
                        Vector3 hostPos = RemotePlayerPuppet.CurrentPosition;
                        Vector3 localPos = Player.instance.footPos;
                        if (hostPos.y > -1.0f && localPos.y < -1.0f)
                        {
                            ApplyGuestShipJoinDeckSpawn(Player.instance, hostPos, RemotePlayerPuppet.CurrentYaw);
                        }
                        _pendingGuestShipJoinSync = false;
                        _didInitialShipJoinSync = true;
                    }
                }
            }

            // Poll at ~10 Hz on unscaled real time for corpse unlock and GhostReveal completion.
            if (now - _lastPollTime >= 0.1f)
            {
                _lastPollTime = now;
                PollUnlockAndGhostCompletion();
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
            _activeGhostRevealMomentId = string.Empty;
            _pendingGuestOffsetScene = string.Empty;
            _pendingGuestShipJoinSync = false;
            _pendingGuestShipJoinDeadline = 0f;
            _didInitialShipJoinSync = false;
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
            _activeGhostRevealMomentId = string.Empty;
            _pendingGuestOffsetScene = string.Empty;
            _pendingGuestShipJoinSync = false;
            _pendingGuestShipJoinDeadline = 0f;
            _didInitialShipJoinSync = false;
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
            _fiGhostMomentId = typeof(GhostReveal).GetField("revealingMomentId", instNonPub);
            _fiGhostCorpses = typeof(GhostReveal).GetField("corpses", instNonPub);
            _fiGhostStater = typeof(GhostReveal).GetField("stater", instNonPub);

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
                // Host handling a queued remote request broadcasts + shows "Partner requested".
                if (SessionManager.IsHost && !cmd.InitiatorIsHost)
                {
                    BroadcastSceneTransitionCommand(cmd.Target, cmd.Fast, false);
                    EmitTransitionToast("req:" + friendly, "Partner requested: " + friendly);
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
                    EmitTransitionToast("req:" + friendly, "Partner requested: " + friendly);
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
                        if (SessionManager.IsHost)
                        {
                            BroadcastGhostRevealSync(doneId, GhostPhaseComplete);
                        }
                        EmitToast("Pocket watch trail complete.");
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
                _pendingTransition = queued;
                return;
            }

            string friendly = FormatSceneToast(target);
            BroadcastSceneTransitionCommand(target, fast, false);
            EmitTransitionToast("req:" + friendly, "Partner requested: " + friendly);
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

            FlightRecorder.Record("memory.ghost.recv", new Dictionary<string, object>
            {
                { "momentId", momentId ?? string.Empty },
                { "phase", (int)phase }
            });

            if (phase == GhostPhaseStart)
            {
                _activeGhostRevealMomentId = momentId ?? string.Empty;
                EmitToast("Ghost trail active...");
            }
            else if (phase == GhostPhaseComplete)
            {
                CompleteGhostRevealLocally(momentId, false);
                EmitToast("Ghost trail revealed.");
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

            if (target == "Ship" && !_didInitialShipJoinSync)
            {
                _pendingGuestShipJoinSync = true;
                _pendingGuestShipJoinDeadline = Time.realtimeSinceStartup + 10f;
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
                if (ApplyGuard.IsActive || !IsSyncActive())
                {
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
                    _activeGhostRevealMomentId = momentId;
                    if (SessionManager.IsHost)
                    {
                        BroadcastGhostRevealSync(momentId, GhostPhaseStart);
                    }
                    EmitToast("Pocket watch trail active.");
                }
                catch (Exception ex)
                {
                    Plugin.LogWarning("GhostReveal.Init Postfix error: " + ex.Message);
                }
            }
        }
    }
}
