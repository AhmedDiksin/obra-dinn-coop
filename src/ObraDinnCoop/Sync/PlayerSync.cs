using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using ObraDinnCoop.Bridge;
using ObraDinnCoop.Net;
using ObraDinnCoop.UI;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace ObraDinnCoop.Sync
{
    public static class PlayerSync
    {
        public const float PoseSendIntervalSeconds = 0.05f; // 20 Hz
        public const float PingLifetimeSeconds = 6.0f;
        public const float PingRaycastMaxDistance = 35f;

        public const byte HeldFree = 0;
        public const byte HeldBookOpen = 1;
        public const byte HeldWatchRaised = 2;
        public const byte HeldWatchCharging = 3;
        public const byte HeldInHunt = 4;
        public const byte HeldUsingProp = 5;

        public static event Action<string> OnToast;

        public sealed class ActiveCluePing
        {
            public uint PingId;
            public string Scene = string.Empty;
            public Vector3 Position;
            public string Label = string.Empty;
            public string SenderNick = string.Empty;
            public float CreatedRealTime;
            public GameObject MarkerRoot;
            public Transform DiamondTransform;
            public Transform BeamTransform;
            public Material MarkerMaterial;
            public bool UsingFallbackMaterial;
        }

        private static bool _initialized;
        private static float _lastTickRealTime;
        private static float _lastPoseSentRealTime;
        private static uint _nextPingSeq = 1;

        private static bool _hasHeldOverride;
        private static byte _heldOverrideValue;

        private static readonly List<ActiveCluePing> _activePings = new List<ActiveCluePing>();
        private static int _pingRaycastMask;
        private static bool _weEnabledSparkle;

        private static FieldInfo _headCrouchField;
        private static bool _headCrouchResolved;
        private static FieldInfo _watchStaterField;
        private static bool _watchStaterResolved;
        private static PropertyInfo _oneBitDefaultStyleProp;
        private static bool _oneBitDefaultStyleResolved;

        public static void Initialize()
        {
            if (_initialized)
            {
                return;
            }
            _initialized = true;
            _lastTickRealTime = Time.realtimeSinceStartup;
            _lastPoseSentRealTime = -10f;

            Plugin.PatchModule(typeof(PlayerSync), "PlayerSync");

            RemotePlayerPuppet.Initialize();

            SessionManager.OnMessageReceived += HandleMessage;
            SessionManager.OnPeerDisconnected += HandlePeerDisconnected;

            RegisterBridgeVerbs();
        }

        public static void Shutdown()
        {
            if (!_initialized)
            {
                return;
            }
            _initialized = false;

            SessionManager.OnMessageReceived -= HandleMessage;
            SessionManager.OnPeerDisconnected -= HandlePeerDisconnected;

            ClearAllPings();
            RemotePlayerPuppet.Shutdown();
        }

        public static void BroadcastLocalHeldStateOverride(byte heldState, bool active)
        {
            _hasHeldOverride = active;
            _heldOverrideValue = heldState;
        }

        public static string GetHeldStateLabel(byte heldState)
        {
            switch (heldState)
            {
                case HeldBookOpen: return "Book";
                case HeldWatchRaised: return "Watch";
                case HeldWatchCharging: return "Charging Watch";
                case HeldInHunt: return "In Hunt";
                case HeldUsingProp: return "Using Prop";
                default: return "Free";
            }
        }

        public static void Tick()
        {
            if (!_initialized)
            {
                return;
            }

            float now = Time.realtimeSinceStartup;
            float unscaledDt = now - _lastTickRealTime;
            if (unscaledDt < 0f) unscaledDt = 0f;
            _lastTickRealTime = now;

            // Update remote player puppet smoothing strictly on unscaled real time.
            RemotePlayerPuppet.Tick(unscaledDt);

            // Send local pose at 20 Hz when connected (skip during invisible Ship native-rig preload).
            if (SessionManager.IsConnected && !RemotePlayerPuppet.IsPreloadingNativeRig && Player.instance != null && (now - _lastPoseSentRealTime >= PoseSendIntervalSeconds))
            {
                _lastPoseSentRealTime = now;
                SendLocalPose();
            }

            // Local clue ping: G key on keyboard, or L3 stick click on controller (R3 is reserved for Follow Partner's Book).
            // Check IsGameplayActive() BEFORE ConsumePingPressed() so BookSync receives G/L3 while the Logbook is open.
            if (!CoopOverlayUI.IsCapturingInput && !CoopNativeMenu.IsOpen && IsGameplayActive() && FocusAndInput.ConsumePingPressed())
            {
                TriggerLocalCluePing(false, Vector3.zero, null, null);
            }

            // Animate and expire active clue pings on unscaled real time.
            TickCluePings(now);
        }

        public static List<ActiveCluePing> GetActivePingsForUI()
        {
            string activeScene = GetActiveSceneName();
            float now = Time.realtimeSinceStartup;
            List<ActiveCluePing> result = new List<ActiveCluePing>();
            for (int i = 0; i < _activePings.Count; i++)
            {
                ActiveCluePing p = _activePings[i];
                if (p == null) continue;
                if (now - p.CreatedRealTime >= PingLifetimeSeconds) continue;
                if (string.Equals(p.Scene, activeScene, StringComparison.Ordinal))
                {
                    result.Add(p);
                }
            }
            return result;
        }

        private static void RegisterBridgeVerbs()
        {
            CoopBridgeServer.Register("coop.pingClue", delegate(Dictionary<string, object> p)
            {
                bool hasCoords = p != null && p.ContainsKey("x") && p.ContainsKey("y") && p.ContainsKey("z");
                Vector3 pos = Vector3.zero;
                if (hasCoords)
                {
                    pos = new Vector3(
                        global::ObraDinnCoop.Bridge.SimpleJson.GetFloat(p, "x", 0f),
                        global::ObraDinnCoop.Bridge.SimpleJson.GetFloat(p, "y", 0f),
                        global::ObraDinnCoop.Bridge.SimpleJson.GetFloat(p, "z", 0f));
                }
                string label = global::ObraDinnCoop.Bridge.SimpleJson.GetString(p, "label", null);
                string scene = global::ObraDinnCoop.Bridge.SimpleJson.GetString(p, "scene", null);

                ActiveCluePing ping = TriggerLocalCluePing(hasCoords, pos, label, scene);
                if (ping == null)
                {
                    throw new InvalidOperationException("No active player camera or raycast hit for clue ping");
                }
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["pingId"] = ping.PingId;
                d["scene"] = ping.Scene;
                d["label"] = ping.Label;
                d["x"] = Math.Round(ping.Position.x, 3);
                d["y"] = Math.Round(ping.Position.y, 3);
                d["z"] = Math.Round(ping.Position.z, 3);
                return d;
            });

            CoopBridgeServer.Register("coop.getPartner", delegate(Dictionary<string, object> p)
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                bool hasPose = RemotePlayerPuppet.HasPose;
                d["hasPose"] = hasPose;
                d["scene"] = RemotePlayerPuppet.CurrentScene;
                Vector3 rp = RemotePlayerPuppet.CurrentPosition;
                Dictionary<string, object> pos = new Dictionary<string, object>();
                pos["x"] = Math.Round(rp.x, 4);
                pos["y"] = Math.Round(rp.y, 4);
                pos["z"] = Math.Round(rp.z, 4);
                d["pos"] = pos;
                d["yaw"] = Math.Round(RemotePlayerPuppet.CurrentYaw, 3);
                d["pitch"] = Math.Round(RemotePlayerPuppet.CurrentPitch, 3);
                d["heldState"] = (int)RemotePlayerPuppet.CurrentHeldState;
                d["heldLabel"] = GetHeldStateLabel(RemotePlayerPuppet.CurrentHeldState);
                d["puppetVisible"] = RemotePlayerPuppet.IsVisible;
                d["puppetNativeRig"] = RemotePlayerPuppet.IsUsingNativeRig;

                float dist = -1f;
                if (hasPose && Player.instance != null && string.Equals(RemotePlayerPuppet.CurrentScene, GetActiveSceneName(), StringComparison.Ordinal))
                {
                    dist = Vector3.Distance(Player.instance.footPos, rp);
                }
                d["distanceToLocal"] = dist >= 0f ? Math.Round(dist, 3) : -1.0;

                float ageMs = hasPose ? (Time.realtimeSinceStartup - RemotePlayerPuppet.LastPoseRealTime) * 1000f : -1f;
                d["lastPoseAgeMs"] = ageMs >= 0f ? Math.Round(ageMs, 1) : -1.0;
                return d;
            });

            CoopBridgeServer.Register("coop.getPings", delegate(Dictionary<string, object> p)
            {
                float now = Time.realtimeSinceStartup;
                List<object> list = new List<object>();
                for (int i = 0; i < _activePings.Count; i++)
                {
                    ActiveCluePing ping = _activePings[i];
                    if (ping == null) continue;
                    float age = now - ping.CreatedRealTime;
                    if (age >= PingLifetimeSeconds) continue;
                    Dictionary<string, object> item = new Dictionary<string, object>();
                    item["pingId"] = ping.PingId;
                    item["scene"] = ping.Scene;
                    Dictionary<string, object> pos = new Dictionary<string, object>();
                    pos["x"] = Math.Round(ping.Position.x, 3);
                    pos["y"] = Math.Round(ping.Position.y, 3);
                    pos["z"] = Math.Round(ping.Position.z, 3);
                    item["pos"] = pos;
                    item["label"] = ping.Label;
                    item["sender"] = ping.SenderNick;
                    item["ageMs"] = Math.Round(age * 1000f, 1);
                    list.Add(item);
                }
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["pings"] = list;
                return res;
            });

            CoopBridgeServer.Register("coop.setHeldOverride", delegate(Dictionary<string, object> p)
            {
                bool active = global::ObraDinnCoop.Bridge.SimpleJson.GetBool(p, "active", false);
                byte heldState = (byte)global::ObraDinnCoop.Bridge.SimpleJson.GetInt(p, "heldState", 0);
                BroadcastLocalHeldStateOverride(heldState, active);
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["active"] = active;
                res["heldState"] = (int)heldState;
                return res;
            });
        }

        private static void SendLocalPose()
        {
            Player pl = Player.instance;
            if (pl == null)
            {
                return;
            }

            string sceneName = GetActiveSceneName();
            Vector3 footPos = pl.footPos;
            float yaw = pl.transform.rotation.eulerAngles.y;
            float pitch = 0f;
            if (pl.mainCamera != null)
            {
                pitch = WrapAngle180(pl.mainCamera.transform.localRotation.eulerAngles.x);
            }
            float crouchT = ReadLocalCrouchT();
            byte heldState = ReadLocalHeldState(pl);
            byte localId = SessionManager.LocalPlayerId;

            byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(sceneName);
                bw.Write(footPos.x);
                bw.Write(footPos.y);
                bw.Write(footPos.z);
                bw.Write(yaw);
                bw.Write(pitch);
                bw.Write(crouchT);
                bw.Write(heldState);
                bw.Write(localId);
            });

            SessionManager.SendUnreliable(MsgType.PlayerPose, payload);
        }

        private static void HandleMessage(MsgType msgType, BinaryReader br)
        {
            if (msgType == MsgType.PlayerPose)
            {
                string scene = br.ReadString();
                float x = br.ReadSingle();
                float y = br.ReadSingle();
                float z = br.ReadSingle();
                float yaw = br.ReadSingle();
                float pitch = br.ReadSingle();
                float crouchT = br.ReadSingle();
                byte heldState = br.ReadByte();
                byte playerId = br.ReadByte();

                if (playerId == SessionManager.LocalPlayerId && SessionManager.LocalPlayerId != 0)
                {
                    return;
                }

                RemotePlayerPuppet.UpdateTarget(scene, new Vector3(x, y, z), yaw, pitch, crouchT, heldState);
            }
            else if (msgType == MsgType.CluePing)
            {
                string scene = br.ReadString();
                float x = br.ReadSingle();
                float y = br.ReadSingle();
                float z = br.ReadSingle();
                string label = br.ReadString();
                string senderNick = br.ReadString();
                uint pingId = br.ReadUInt32();

                AddCluePing(pingId, scene, new Vector3(x, y, z), label, senderNick, false);
            }
        }

        private static void HandlePeerDisconnected()
        {
            RemotePlayerPuppet.ResetState();
        }

        private static ActiveCluePing TriggerLocalCluePing(bool hasCoords, Vector3 explicitPos, string explicitLabel, string explicitScene)
        {
            string scene = !string.IsNullOrEmpty(explicitScene) ? explicitScene : GetActiveSceneName();
            Vector3 hitPos = explicitPos;
            string label = explicitLabel;

            if (!hasCoords)
            {
                Player pl = Player.instance;
                if (pl == null || pl.mainCamera == null)
                {
                    return null;
                }
                Camera cam = pl.mainCamera;
                Ray ray = new Ray(cam.transform.position, cam.transform.forward);
                RaycastHit hit;
                int mask = GetPingRaycastMask();
                if (Physics.Raycast(ray, out hit, PingRaycastMaxDistance, mask, QueryTriggerInteraction.Ignore))
                {
                    hitPos = hit.point;
                    if (string.IsNullOrEmpty(label))
                    {
                        label = DescribePingHit(hit);
                    }
                }
                else
                {
                    hitPos = cam.transform.position + cam.transform.forward * 10f;
                    if (string.IsNullOrEmpty(label))
                    {
                        label = "Point";
                    }
                }
            }
            else if (string.IsNullOrEmpty(label))
            {
                label = "Clue";
            }

            string sender = CoopConfig.Nick ?? "Inspector";
            uint pingId = ((uint)SessionManager.LocalPlayerId << 24) | (_nextPingSeq++ & 0x00FFFFFFu);

            ActiveCluePing localPing = AddCluePing(pingId, scene, hitPos, label, sender, true);

            if (SessionManager.IsConnected)
            {
                byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
                {
                    bw.Write(scene);
                    bw.Write(hitPos.x);
                    bw.Write(hitPos.y);
                    bw.Write(hitPos.z);
                    bw.Write(label);
                    bw.Write(sender);
                    bw.Write(pingId);
                });
                SessionManager.SendReliable(MsgType.CluePing, payload);
            }

            return localPing;
        }

        private static ActiveCluePing AddCluePing(uint pingId, string scene, Vector3 pos, string label, string senderNick, bool isLocal)
        {
            string safeScene = scene ?? string.Empty;
            string safeLabel = string.IsNullOrEmpty(label) ? "Clue" : label;
            string safeSender = string.IsNullOrEmpty(senderNick) ? "Partner" : senderNick;

            ActiveCluePing ping = new ActiveCluePing();
            ping.PingId = pingId;
            ping.Scene = safeScene;
            ping.Position = pos;
            ping.Label = safeLabel;
            ping.SenderNick = safeSender;
            ping.CreatedRealTime = Time.realtimeSinceStartup;

            CreatePingMarker(ping);
            _activePings.Add(ping);

            // Cap active ping count to avoid runaway marker objects.
            while (_activePings.Count > 8)
            {
                ActiveCluePing oldest = _activePings[0];
                _activePings.RemoveAt(0);
                DestroyPingMarker(oldest);
            }

            Dictionary<string, object> evt = new Dictionary<string, object>();
            evt["pingId"] = pingId;
            evt["scene"] = safeScene;
            evt["label"] = safeLabel;
            evt["sender"] = safeSender;
            evt["local"] = isLocal;
            evt["x"] = Math.Round(pos.x, 3);
            evt["y"] = Math.Round(pos.y, 3);
            evt["z"] = Math.Round(pos.z, 3);
            FlightRecorder.Record("coop.pingClue", evt);

            string toastMsg = isLocal
                ? ("Pinged: " + safeLabel)
                : (safeSender + " pinged: " + safeLabel);
            EmitToast(toastMsg);
            PlayPingChime(ping);

            return ping;
        }

        private static AudioClip _cachedPingClip;
        private static bool _triedPingClip;

        private static void PlayPingChime(ActiveCluePing ping)
        {
            if (ping == null || ping.MarkerRoot == null || !ping.MarkerRoot.activeSelf)
            {
                return;
            }
            try
            {
                if (_cachedPingClip == null && !_triedPingClip)
                {
                    AudioKit[] kits = Resources.FindObjectsOfTypeAll<AudioKit>();
                    if (kits != null)
                    {
                        for (int i = 0; i < kits.Length && _cachedPingClip == null; i++)
                        {
                            if (kits[i] == null) continue;
                            _cachedPingClip = kits[i].GetNextAudioClip("tap")
                                ?? kits[i].GetNextAudioClip("selchange")
                                ?? kits[i].GetNextAudioClip("popup-open");
                        }
                    }
                    if (_cachedPingClip != null)
                    {
                        _triedPingClip = true;
                    }
                }
                if (_cachedPingClip != null)
                {
                    AudioOneShot.Play3D(ping.MarkerRoot, _cachedPingClip, false, 2f, 28f);
                }
            }
            catch
            {
            }
        }

        private static void CreatePingMarker(ActiveCluePing ping)
        {
            try
            {
                string activeScene = GetActiveSceneName();
                bool fallback;
                Material mat = RemotePlayerPuppet.AcquireClonedNativeMaterial(activeScene, out fallback);
                if (mat.HasProperty("_Color"))
                {
                    mat.color = Color.white;
                }
                ping.MarkerMaterial = mat;
                ping.UsingFallbackMaterial = fallback;

                GameObject root = new GameObject("ObraDinnCoop_CluePing_" + ping.PingId);
                root.layer = RemotePlayerPuppet.GetCrewLayer();
                UnityEngine.Object.DontDestroyOnLoad(root);
                root.transform.position = ping.Position;

                GameObject diamond = GameObject.CreatePrimitive(PrimitiveType.Cube);
                diamond.name = "Diamond";
                diamond.transform.SetParent(root.transform, false);
                diamond.transform.localPosition = new Vector3(0f, 0.30f, 0f);
                diamond.transform.localEulerAngles = new Vector3(45f, 0f, 45f);
                diamond.transform.localScale = new Vector3(0.22f, 0.22f, 0.22f);
                RemotePlayerPuppet.PrepareSectionedPrimitive(diamond, mat);

                GameObject beam = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                beam.name = "Beam";
                beam.transform.SetParent(root.transform, false);
                beam.transform.localPosition = new Vector3(0f, 1.0f, 0f);
                beam.transform.localScale = new Vector3(0.04f, 1.0f, 0.04f);
                RemotePlayerPuppet.PrepareSectionedPrimitive(beam, mat);

                ping.MarkerRoot = root;
                ping.DiamondTransform = diamond.transform;
                ping.BeamTransform = beam.transform;

                bool showNow = string.Equals(ping.Scene, activeScene, StringComparison.Ordinal) && !RemotePlayerPuppet.IsNonPlayScene(activeScene);
                root.SetActive(showNow);
            }
            catch (Exception ex)
            {
                Plugin.LogWarning("Failed to create ping marker: " + ex.Message);
            }
        }

        private static void DestroyPingMarker(ActiveCluePing ping)
        {
            if (ping == null)
            {
                return;
            }
            if (ping.MarkerRoot != null)
            {
                UnityEngine.Object.Destroy(ping.MarkerRoot);
                ping.MarkerRoot = null;
            }
            if (ping.MarkerMaterial != null)
            {
                UnityEngine.Object.Destroy(ping.MarkerMaterial);
                ping.MarkerMaterial = null;
            }
            ping.DiamondTransform = null;
            ping.BeamTransform = null;
        }

        private static void ClearAllPings()
        {
            for (int i = 0; i < _activePings.Count; i++)
            {
                DestroyPingMarker(_activePings[i]);
            }
            _activePings.Clear();
        }

        private static void TickCluePings(float now)
        {
            string activeScene = GetActiveSceneName();
            bool playScene = !RemotePlayerPuppet.IsNonPlayScene(activeScene);

            for (int i = _activePings.Count - 1; i >= 0; i--)
            {
                ActiveCluePing ping = _activePings[i];
                if (ping == null || (now - ping.CreatedRealTime >= PingLifetimeSeconds))
                {
                    DestroyPingMarker(ping);
                    _activePings.RemoveAt(i);
                    continue;
                }

                bool visible = playScene && string.Equals(ping.Scene, activeScene, StringComparison.Ordinal);
                if (ping.MarkerRoot != null)
                {
                    if (ping.MarkerRoot.activeSelf != visible)
                    {
                        ping.MarkerRoot.SetActive(visible);
                    }
                    if (visible)
                    {
                        float age = now - ping.CreatedRealTime;
                        float fade = age > (PingLifetimeSeconds - 1.0f)
                            ? Mathf.Clamp01(PingLifetimeSeconds - age)
                            : 1.0f;
                        float pulse = 0.85f + 0.30f * Mathf.Sin(now * 6.5f);

                        if (ping.DiamondTransform != null)
                        {
                            ping.DiamondTransform.localPosition = new Vector3(0f, 0.34f + 0.08f * Mathf.Sin(now * 4.0f), 0f);
                            ping.DiamondTransform.localEulerAngles = new Vector3(45f, now * 110f, 45f);
                            float ds = 0.22f * pulse * fade;
                            ping.DiamondTransform.localScale = new Vector3(ds, ds, ds);
                        }
                        if (ping.BeamTransform != null)
                        {
                            float bh = 1.0f * (0.80f + 0.25f * Mathf.Sin(now * 5.0f)) * fade;
                            ping.BeamTransform.localPosition = new Vector3(0f, bh, 0f);
                            float bw = 0.04f * fade;
                            ping.BeamTransform.localScale = new Vector3(bw, bh, bw);
                        }
                    }
                }
            }
        }

        private static string DescribePingHit(RaycastHit hit)
        {
            Collider col = hit.collider;
            Vector3 pt = hit.point;

            // 1. Check nearby CorpseBox
            try
            {
                Player pl = Player.instance;
                if (pl != null && pl.watchHand != null && pl.watchHand.corpseBoxFinder != null && pl.watchHand.corpseBoxFinder.allCorpseBoxesInLevel != null)
                {
                    List<CorpseBox> boxes = pl.watchHand.corpseBoxFinder.allCorpseBoxesInLevel;
                    for (int i = 0; i < boxes.Count; i++)
                    {
                        CorpseBox cb = boxes[i];
                        if (cb == null || !cb.gameObject.activeInHierarchy) continue;
                        Bounds b = cb.worldBounds;
                        b.Expand(0.8f);
                        if (b.Contains(pt) || (col != null && (col.transform == cb.transform || col.transform.IsChildOf(cb.transform))))
                        {
                            return "Corpse";
                        }
                    }
                }
            }
            catch
            {
            }

            // 2. Check Prop component
            if (col != null)
            {
                try
                {
                    Prop prop = col.GetComponentInParent<Prop>();
                    if (prop == null) prop = col.GetComponentInChildren<Prop>();
                    if (prop != null && !string.IsNullOrEmpty(prop.name))
                    {
                        return FormatFriendlyPingPropName(prop.name);
                    }
                }
                catch
                {
                }
            }

            // 3. Check Face component on collider or nearby
            try
            {
                if (col != null)
                {
                    Face face = col.GetComponentInParent<Face>();
                    if (face == null) face = col.GetComponentInChildren<Face>();
                    if (face != null && !string.IsNullOrEmpty(face.crewId))
                    {
                        return "Person";
                    }
                }
                Face[] faces = UnityEngine.Object.FindObjectsOfType<Face>();
                if (faces != null)
                {
                    float bestDistSq = 0.64f; // 0.8 m
                    string bestCrew = null;
                    for (int i = 0; i < faces.Length; i++)
                    {
                        Face f = faces[i];
                        if (f == null || string.IsNullOrEmpty(f.crewId)) continue;
                        float dSq = (f.worldOrigin - pt).sqrMagnitude;
                        if (dSq < bestDistSq)
                        {
                            bestDistSq = dSq;
                            bestCrew = f.crewId;
                        }
                    }
                    if (!string.IsNullOrEmpty(bestCrew))
                    {
                        return "Person";
                    }
                }
            }
            catch
            {
            }

            // 4. Fallback without leaking internal GameObject names
            return "Clue";
        }

        private static string FormatFriendlyPingPropName(string rawName)
        {
            if (string.IsNullOrEmpty(rawName))
            {
                return "Object";
            }
            string lower = rawName.ToLowerInvariant();
            if (lower.Contains("watchbox")) return "Watch Box";
            if (lower.Contains("door")) return "Door";
            if (lower.Contains("gate")) return "Gate";
            if (lower.Contains("grate")) return "Grate";
            if (lower.Contains("hatch")) return "Hatch";
            if (lower.Contains("drawer")) return "Drawer";
            if (lower.Contains("lantern")) return "Lantern";
            if (lower.Contains("chest") || lower.Contains("trunk")) return "Trunk";
            return "Object";
        }

        private static int GetPingRaycastMask()
        {
            if (_pingRaycastMask == 0)
            {
                int ignore = 0;
                int lPlayer = LayerMask.NameToLayer("Player");
                int lCrew = LayerMask.NameToLayer("Crew");
                int lGlass = LayerMask.NameToLayer("Glass");
                int lIgnoreRaycast = LayerMask.NameToLayer("Ignore Raycast");
                if (lPlayer >= 0) ignore |= (1 << lPlayer);
                if (lCrew >= 0) ignore |= (1 << lCrew);
                if (lGlass >= 0) ignore |= (1 << lGlass);
                if (lIgnoreRaycast >= 0) ignore |= (1 << lIgnoreRaycast);
                _pingRaycastMask = ~ignore;
            }
            return _pingRaycastMask;
        }

        private static float ReadLocalCrouchT()
        {
            try
            {
                HeadMotion hm = HeadMotion.instance;
                if (hm == null) return 0f;
                if (!_headCrouchResolved)
                {
                    _headCrouchField = typeof(HeadMotion).GetField("crouchT", BindingFlags.Instance | BindingFlags.NonPublic);
                    _headCrouchResolved = true;
                }
                if (_headCrouchField != null)
                {
                    object val = _headCrouchField.GetValue(hm);
                    if (val is float) return (float)val;
                }
            }
            catch
            {
            }
            return 0f;
        }

        private static byte ReadLocalHeldState(Player pl)
        {
            if (_hasHeldOverride)
            {
                return _heldOverrideValue;
            }
            try
            {
                if (Book.active != null)
                {
                    return HeldBookOpen;
                }
            }
            catch
            {
            }

            try
            {
                if (pl.watchHand != null)
                {
                    if (pl.watchHand.inHunt)
                    {
                        return HeldInHunt;
                    }
                    string stateName = GetWatchStateName(pl.watchHand);
                    if (stateName == "InHunt" || stateName == "InHuntPulling")
                    {
                        return HeldInHunt;
                    }
                    if (stateName == "ExploringChargingFast" || stateName == "ExploringChargingSlow" || stateName == "InMomentIncepting")
                    {
                        return HeldWatchCharging;
                    }
                    Animator anim = pl.watchHand.GetComponentInChildren<Animator>();
                    if (anim != null && anim.GetBool("Raised"))
                    {
                        return HeldWatchRaised;
                    }
                }
            }
            catch
            {
            }

            try
            {
                if (pl.hand != null && pl.hand.isUsing)
                {
                    return HeldUsingProp;
                }
            }
            catch
            {
            }

            return HeldFree;
        }

        public static string GetWatchStateName(WatchHand wh)
        {
            if (wh == null)
            {
                return "None";
            }
            try
            {
                if (!_watchStaterResolved)
                {
                    _watchStaterField = typeof(WatchHand).GetField("stater", BindingFlags.Instance | BindingFlags.NonPublic);
                    _watchStaterResolved = true;
                }
                if (_watchStaterField != null)
                {
                    object stater = _watchStaterField.GetValue(wh);
                    if (stater != null)
                    {
                        PropertyInfo prop = stater.GetType().GetProperty("curStateId", BindingFlags.Instance | BindingFlags.Public);
                        if (prop != null)
                        {
                            object stateId = prop.GetValue(stater, null);
                            if (stateId != null)
                            {
                                return stateId.ToString();
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            return "Unknown";
        }

        private static bool IsGameplayActive()
        {
            if (Player.instance == null)
            {
                return false;
            }
            if (RemotePlayerPuppet.IsNonPlayScene(GetActiveSceneName()))
            {
                return false;
            }
            try
            {
                if (Book.active != null)
                {
                    return false;
                }
            }
            catch
            {
            }
            return RInput.mode == RInput.Mode.Play;
        }

        private static void EmitToast(string message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return;
            }
            if (OnToast != null)
            {
                try
                {
                    OnToast(message);
                }
                catch
                {
                }
            }
        }

        private static float WrapAngle180(float angle)
        {
            while (angle > 180f) angle -= 360f;
            while (angle < -180f) angle += 360f;
            return angle;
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

        private static bool IsDefaultOneBitStyle(OneBit oneBit, OneBit.StyleId styleId)
        {
            if (oneBit == null)
            {
                return false;
            }
            if (!_oneBitDefaultStyleResolved)
            {
                _oneBitDefaultStyleProp = typeof(OneBit).GetProperty("defaultStyleId", BindingFlags.Instance | BindingFlags.NonPublic);
                _oneBitDefaultStyleResolved = true;
            }
            if (_oneBitDefaultStyleProp == null)
            {
                return styleId == OneBit.StyleId.Default || styleId == OneBit.StyleId.Upscale;
            }
            try
            {
                object val = _oneBitDefaultStyleProp.GetValue(oneBit, null);
                if (val is OneBit.StyleId)
                {
                    return ((OneBit.StyleId)val) == styleId;
                }
            }
            catch
            {
            }
            return false;
        }

        [HarmonyPatch(typeof(OneBit), "Render", new Type[] { typeof(RenderTexture), typeof(OneBit.StyleId) })]
        private static class PatchOneBitRender
        {
            private static void Prefix(OneBit __instance, OneBit.StyleId styleId)
            {
                if (__instance == null || __instance.mode != OneBit.Mode.Lined || __instance.linedSettings == null)
                {
                    return;
                }

                // Strictly guard to the active play OneBit and defaultStyleId so MomentPhotographer thumbnails stay clean.
                if (Game.instance == null || Game.instance.playSceneRoot == null || __instance != Game.instance.playSceneRoot.oneBit)
                {
                    return;
                }
                if (!IsDefaultOneBitStyle(__instance, styleId))
                {
                    return;
                }
                if (__instance.linedSettings.nether || __instance.linedSettings.soloLayerBits != 0)
                {
                    return;
                }

                if (_activePings.Count == 0 || Player.instance == null || Player.instance.mainCamera == null)
                {
                    if (_weEnabledSparkle)
                    {
                        __instance.linedSettings.sparkle = false;
                        _weEnabledSparkle = false;
                    }
                    return;
                }

                Camera cam = Player.instance.mainCamera;
                string activeScene = GetActiveSceneName();
                float now = Time.realtimeSinceStartup;

                ActiveCluePing bestPing = null;
                Vector3 bestVp = Vector3.zero;
                float bestCreated = -1f;

                for (int i = 0; i < _activePings.Count; i++)
                {
                    ActiveCluePing ping = _activePings[i];
                    if (ping == null) continue;
                    if (now - ping.CreatedRealTime >= PingLifetimeSeconds) continue;
                    if (!string.Equals(ping.Scene, activeScene, StringComparison.Ordinal)) continue;

                    Vector3 vp = cam.WorldToViewportPoint(ping.Position + new Vector3(0f, 0.35f, 0f));
                    if (vp.z > 0.05f && vp.x >= -0.1f && vp.y >= -0.1f && vp.x <= 1.1f && vp.y <= 1.1f)
                    {
                        if (ping.CreatedRealTime >= bestCreated)
                        {
                            bestCreated = ping.CreatedRealTime;
                            bestPing = ping;
                            bestVp = vp;
                        }
                    }
                }

                if (bestPing != null)
                {
                    float age = now - bestPing.CreatedRealTime;
                    float fade = age > (PingLifetimeSeconds - 1.0f)
                        ? Mathf.Clamp01(PingLifetimeSeconds - age)
                        : 1.0f;
                    float pulse = Util.LerpScale(Mathf.Cos(now * 6.0f), -1f, 1f, 0.75f, 1.15f);
                    float baseRadius = Mathf.Lerp(1.6f, 1.0f, Player.cameraFovT) * fade * pulse;

                    __instance.linedSettings.sparkleScreenPos = new Vector2(bestVp.x, bestVp.y);
                    __instance.linedSettings.sparkleScreenRadius = baseRadius / Mathf.Max(1f, bestVp.z);
                    __instance.linedSettings.sparkleSpinTime = 20f + now * 0.45f;
                    __instance.linedSettings.sparkleBeamCount = 8;
                    __instance.linedSettings.sparkleHoleCount = 4;
                    __instance.linedSettings.sparkleDepth01 = Util.LerpScale(bestVp.z, cam.nearClipPlane, 50f, 0f, 1f);
                    __instance.linedSettings.sparkleTestDepth = true;
                    __instance.linedSettings.sparkle = true;
                    _weEnabledSparkle = true;
                }
                else if (_weEnabledSparkle)
                {
                    __instance.linedSettings.sparkle = false;
                    _weEnabledSparkle = false;
                }
            }
        }
    }
}
