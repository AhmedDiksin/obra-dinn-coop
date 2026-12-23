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
    public static class WorldSync
    {
        public static event Action<string> OnToast;

        private static bool _initialized;
        private static string _lastActiveScene = string.Empty;
        private static bool _pendingSceneRefresh;
        private static List<CanonicalSnapshot.PropEntry> _pendingSnapshotProps;

        private static FieldInfo _saveDataField;
        private static bool _saveDataFieldResolved;
        private static FieldInfo _propUsedField;
        private static bool _propUsedFieldResolved;
        private static FieldInfo _watchStaterField;
        private static bool _watchStaterResolved;
        private static FieldInfo _watchAnimatorField;
        private static bool _watchAnimatorResolved;
        private static MethodInfo _phantomInitMethod;
        private static bool _phantomInitResolved;
        private static FieldInfo _lanternOnField;
        private static bool _lanternOnResolved;
        private static FieldInfo _propmasterPropField;
        private static bool _propmasterPropResolved;
        private static FieldInfo _pickupTakenField;
        private static bool _pickupTakenResolved;
        private static FieldInfo _pickupAnimatorField;
        private static bool _pickupAnimatorResolved;
        private sealed class SyncedPropState
        {
            public string ObjectPath;
            public string BoolParam;
            public bool BoolValue;
            public bool Used;
        }

        private static readonly Dictionary<string, SyncedPropState> _syncedProps = new Dictionary<string, SyncedPropState>(StringComparer.Ordinal);
        private static readonly Dictionary<string, bool> _syncedAnimatorBools = new Dictionary<string, bool>(StringComparer.Ordinal);
        private static float _nextPropReapplyTime;
        private static bool _pendingWatchPickupSync;
        private static bool _wasConnected;
        private static string _remoteWatchBoxPath;
        private static string _lastPropToastKey = string.Empty;
        private static float _lastPropToastAt = -100f;

        public static void Initialize()
        {
            if (_initialized)
            {
                return;
            }
            _initialized = true;

            Plugin.PatchModule(typeof(WorldSync), "WorldSync");

            SessionManager.OnMessageReceived += HandleMessage;
            SessionManager.OnSnapshotApplied += HandleSnapshotApplied;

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
            SessionManager.OnSnapshotApplied -= HandleSnapshotApplied;
            _syncedProps.Clear();
            _syncedAnimatorBools.Clear();
            _pendingWatchPickupSync = false;
            _remoteWatchBoxPath = null;
            _wasConnected = false;
        }

        public static void Tick()
        {
            if (!_initialized)
            {
                return;
            }

            bool connected = SessionManager.IsConnected;
            if (!connected && _wasConnected)
            {
                _syncedProps.Clear();
                _syncedAnimatorBools.Clear();
                _pendingWatchPickupSync = false;
                _remoteWatchBoxPath = null;
            }
            else if (!connected)
            {
                _remoteWatchBoxPath = null;
            }
            _wasConnected = connected;

            string scene = GetActiveSceneName();
            if (!string.Equals(scene, _lastActiveScene, StringComparison.Ordinal))
            {
                _lastActiveScene = scene;
                _syncedProps.Clear();
                _syncedAnimatorBools.Clear();
                _pendingWatchPickupSync = false;
                _remoteWatchBoxPath = null;
                if (connected && !CoopConfig.HasMutant("drop_world_sync"))
                {
                    _pendingSceneRefresh = true;
                }
            }

            if (_pendingSceneRefresh && Player.instance != null)
            {
                _pendingSceneRefresh = false;
                using (ApplyGuard.Enter())
                {
                    if (_pendingSnapshotProps != null && string.Equals(GetActiveSceneName(), "Ship", StringComparison.Ordinal))
                    {
                        for (int i = 0; i < _pendingSnapshotProps.Count; i++)
                        {
                            CanonicalSnapshot.PropEntry pe = _pendingSnapshotProps[i];
                            if (pe == null || string.IsNullOrEmpty(pe.ObjectPath)) continue;
                            if (pe.BoolValue || pe.Used)
                            {
                                RecordSyncedPropState(pe.ObjectPath, pe.BoolParam, pe.BoolValue, pe.Used);
                            }
                            ApplyPropStateInCurrentScene(pe.ObjectPath, pe.BoolParam, pe.BoolValue, pe.Used);
                        }
                        _pendingSnapshotProps = null;
                    }
                    EnsureWatchHandSynced();
                    RefreshSceneWorldObjects();
                }
            }

            if (connected && !IsDropped && Player.instance != null &&
                string.Equals(scene, "Ship", StringComparison.Ordinal) &&
                Time.unscaledTime >= _nextPropReapplyTime)
            {
                _nextPropReapplyTime = Time.unscaledTime + 0.2f;
                if (_syncedProps.Count > 0 && Player.instance.hand != null && Player.instance.hand.allPropsInLevel != null)
                {
                    List<Prop> allProps = Player.instance.hand.allPropsInLevel;
                    foreach (SyncedPropState st in _syncedProps.Values)
                    {
                        if (st == null || string.IsNullOrEmpty(st.ObjectPath)) continue;
                        Prop prop = null;
                        for (int i = 0; i < allProps.Count; i++)
                        {
                            Prop cand = allProps[i];
                            if (cand == null || cand.gameObject == null) continue;
                            if (string.Equals(CanonicalState.GetPropKey(cand), st.ObjectPath, StringComparison.Ordinal))
                            {
                                prop = cand;
                                break;
                            }
                        }
                        if (prop == null || !prop.gameObject.activeInHierarchy) continue;

                        Animator anim = prop.animator != null ? prop.animator : prop.GetComponentInChildren<Animator>(true);
                        bool desiredBool = st.BoolValue;
                        if (!string.IsNullOrEmpty(st.BoolParam))
                        {
                            bool sharedBool;
                            if (_syncedAnimatorBools.TryGetValue(StripPropKeySuffix(st.ObjectPath) + "|" + st.BoolParam, out sharedBool))
                            {
                                desiredBool = sharedBool;
                            }
                        }
                        bool animMismatch = false;
                        if (anim != null && anim.isActiveAndEnabled &&
                            !string.IsNullOrEmpty(st.BoolParam) &&
                            HasAnimatorBoolParameter(anim, st.BoolParam))
                        {
                            try { animMismatch = anim.GetBool(st.BoolParam) != desiredBool; } catch { }
                        }
                        bool usedMismatch = GetPropUsed(prop) != st.Used;
                        if (animMismatch || usedMismatch)
                        {
                            using (ApplyGuard.Enter())
                            {
                                ApplyPropStateInCurrentScene(st.ObjectPath, st.BoolParam, desiredBool, st.Used);
                            }
                        }
                    }
                }
                if (_pendingWatchPickupSync && SaveData.it != null && SaveData.it.HaveInventory("watch"))
                {
                    using (ApplyGuard.Enter())
                    {
                        if (SyncTakenPropPickupsInScene())
                        {
                            _pendingWatchPickupSync = false;
                        }
                    }
                }
            }
        }

        private static void RecordSyncedPropState(string objectPath, string boolParam, bool boolValue, bool used)
        {
            if (IsDropped || string.IsNullOrEmpty(objectPath))
            {
                return;
            }
            SyncedPropState st;
            if (!_syncedProps.TryGetValue(objectPath, out st))
            {
                st = new SyncedPropState();
                st.ObjectPath = objectPath;
                _syncedProps[objectPath] = st;
            }
            if (!string.IsNullOrEmpty(boolParam) || st.BoolParam == null)
            {
                st.BoolParam = boolParam ?? string.Empty;
            }
            st.BoolValue = boolValue;
            st.Used = used;
            if (!string.IsNullOrEmpty(boolParam))
            {
                _syncedAnimatorBools[StripPropKeySuffix(objectPath) + "|" + boolParam] = boolValue;
            }
        }

        public static bool TryGetSyncedPropState(string objectPath, out bool boolValue, out bool used)
        {
            boolValue = false;
            used = false;
            if (IsDropped || string.IsNullOrEmpty(objectPath))
            {
                return false;
            }
            SyncedPropState st;
            if (!_syncedProps.TryGetValue(objectPath, out st))
            {
                return false;
            }
            boolValue = st.BoolValue;
            if (!string.IsNullOrEmpty(st.BoolParam))
            {
                bool sharedBool;
                if (_syncedAnimatorBools.TryGetValue(StripPropKeySuffix(objectPath) + "|" + st.BoolParam, out sharedBool))
                {
                    boolValue = sharedBool;
                }
            }
            used = st.Used;
            return true;
        }

        private static bool IsDropped
        {
            get { return CoopConfig.HasMutant("drop_world_sync"); }
        }

        private static void RegisterBridgeVerbs()
        {
            CoopBridgeServer.Register("world.getState", delegate(Dictionary<string, object> p)
            {
                CanonicalSnapshot snap = CanonicalState.Capture();
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["scene"] = snap.ActiveScene;
                d["era"] = snap.Era;

                List<object> inv = new List<object>(snap.Inventory.Count);
                for (int i = 0; i < snap.Inventory.Count; i++)
                {
                    inv.Add(snap.Inventory[i]);
                }
                d["inventory"] = inv;

                List<object> stats = new List<object>(snap.Stats.Count);
                for (int i = 0; i < snap.Stats.Count; i++)
                {
                    Dictionary<string, object> se = new Dictionary<string, object>();
                    se["id"] = snap.Stats[i].Id;
                    se["val"] = snap.Stats[i].Value;
                    stats.Add(se);
                }
                d["stats"] = stats;
                d["propCount"] = snap.Props.Count;

                string watchState = "None";
                if (Player.instance != null && Player.instance.watchHand != null)
                {
                    watchState = PlayerSync.GetWatchStateName(Player.instance.watchHand);
                }
                d["watchState"] = watchState;
                return d;
            });

            CoopBridgeServer.Register("world.listProps", delegate(Dictionary<string, object> p)
            {
                bool includeInactive = global::ObraDinnCoop.Bridge.SimpleJson.GetBool(p, "includeInactive", false);
                Player pl = Player.instance;
                List<object> props = new List<object>();
                if (pl != null && pl.hand != null && pl.hand.allPropsInLevel != null)
                {
                    Vector3 foot = pl.footPos;
                    for (int i = 0; i < pl.hand.allPropsInLevel.Count; i++)
                    {
                        Prop prop = pl.hand.allPropsInLevel[i];
                        if (prop == null || prop.gameObject == null) continue;
                        if (!includeInactive && !prop.isActiveAndEnabled) continue;
                        Vector3 pos = prop.grip != null ? prop.grip.position : prop.transform.position;
                        Dictionary<string, object> item = new Dictionary<string, object>();
                        item["name"] = prop.name ?? string.Empty;
                        item["path"] = Util.GetObjectPath(prop.gameObject) ?? string.Empty;
                        item["canUse"] = prop.canUse;
                        item["active"] = prop.isActiveAndEnabled;
                        item["distance"] = Math.Round(Vector3.Distance(foot, pos), 3);
                        item["x"] = Math.Round(pos.x, 3);
                        item["y"] = Math.Round(pos.y, 3);
                        item["z"] = Math.Round(pos.z, 3);
                        props.Add(item);
                    }
                }
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["props"] = props;
                res["count"] = props.Count;
                return res;
            });

            CoopBridgeServer.Register("world.interactProp", delegate(Dictionary<string, object> p)
            {
                Player pl = Player.instance;
                if (pl == null || pl.hand == null || pl.hand.allPropsInLevel == null)
                {
                    throw new InvalidOperationException("No active Player or prop list");
                }
                Propmaster pm = pl.GetComponent<Propmaster>();
                if (pm == null)
                {
                    throw new InvalidOperationException("Player has no Propmaster component");
                }

                string target = global::ObraDinnCoop.Bridge.SimpleJson.GetString(p, "target", string.Empty);
                string path = global::ObraDinnCoop.Bridge.SimpleJson.GetString(p, "path", string.Empty);
                string query = !string.IsNullOrEmpty(path) ? path : target;
                if (string.IsNullOrEmpty(query))
                {
                    throw new ArgumentException("Missing 'target' or 'path' parameter");
                }
                bool warp = global::ObraDinnCoop.Bridge.SimpleJson.GetBool(p, "warp", false);

                Prop found = FindPropByPathOrQuery(pl.hand.allPropsInLevel, query);
                if (found == null)
                {
                    throw new InvalidOperationException("Prop not found: " + query);
                }
                if (!found.isActiveAndEnabled)
                {
                    throw new InvalidOperationException("Prop is inactive: " + Util.GetObjectPath(found.gameObject));
                }

                if (warp)
                {
                    Vector3 warpPos = found.standHere != null
                        ? found.standHere.position
                        : (found.grip != null ? found.grip.position : found.transform.position);
                    pl.footPos = warpPos + new Vector3(0f, 0.2f, 0f);
                    Strider strider = pl.GetComponent<Strider>();
                    if (strider != null) strider.SilenceForOneFrame();
                    if (found.grip != null)
                    {
                        Vector3 dir = found.grip.position - pl.eyePos;
                        if (dir.sqrMagnitude > 0.0001f)
                        {
                            pl.look = Quaternion.LookRotation(dir);
                        }
                    }
                }

                pm.StartSequence(found);

                string foundPath = Util.GetObjectPath(found.gameObject);
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["ok"] = true;
                res["name"] = found.name;
                res["path"] = foundPath;
                res["warped"] = warp;
                return res;
            });

            CoopBridgeServer.Register("world.inspectWatchBox", delegate(Dictionary<string, object> p)
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                WatchBox wb = UnityEngine.Object.FindObjectOfType<WatchBox>();
                d["foundWatchBox"] = wb != null;
                if (wb != null)
                {
                    d["path"] = Util.GetObjectPath(wb.gameObject);
                    d["active"] = wb.gameObject.activeInHierarchy;
                    Prop pr = wb.GetComponent<Prop>();
                    if (pr != null)
                    {
                        d["hasCannedAnim"] = pr.cannedAnim != null;
                        d["cannedPlaying"] = pr.cannedAnim != null && pr.cannedAnim.isPlaying;
                        d["boolParam"] = pr.useInfo != null ? (pr.useInfo.boolParameterName ?? string.Empty) : string.Empty;
                        d["moveInto"] = pr.useInfo != null && pr.useInfo.moveIntoPosition;
                        if (pr.animator != null)
                        {
                            AnimatorStateInfo st = pr.animator.GetCurrentAnimatorStateInfo(0);
                            d["animTime"] = Math.Round(st.normalizedTime, 3);
                            d["animLen"] = Math.Round(st.length, 3);
                            d["isOpenState"] = st.IsName("Open");
                            d["isIdleState"] = st.IsName("Idle");
                            if (pr.useInfo != null && !string.IsNullOrEmpty(pr.useInfo.boolParameterName))
                            {
                                d["animBool"] = pr.animator.GetBool(pr.useInfo.boolParameterName);
                            }
                        }
                    }
                    PropPickup pp = wb.GetComponent<PropPickup>();
                    if (pp != null)
                    {
                        d["pickupInvId"] = pp.inventoryId ?? string.Empty;
                        d["pickupTakenState"] = pp.takenAnimState ?? string.Empty;
                        FieldInfo takenFi = typeof(PropPickup).GetField("taken", BindingFlags.Instance | BindingFlags.NonPublic);
                        if (takenFi != null) d["pickupTaken"] = takenFi.GetValue(pp);
                    }
                }
                Player pl = Player.instance;
                if (pl != null)
                {
                    Propmaster pm = pl.GetComponent<Propmaster>();
                    if (pm != null)
                    {
                        FieldInfo stFi = typeof(Propmaster).GetField("state", BindingFlags.Instance | BindingFlags.NonPublic);
                        if (stFi != null) d["pmState"] = stFi.GetValue(pm).ToString();
                        FieldInfo propFi = typeof(Propmaster).GetField("prop", BindingFlags.Instance | BindingFlags.NonPublic);
                        if (propFi != null)
                        {
                            Prop curP = propFi.GetValue(pm) as Prop;
                            d["pmProp"] = curP != null ? curP.name : string.Empty;
                        }
                    }
                }
                return d;
            });

            CoopBridgeServer.Register("world.inspectQuest", delegate(Dictionary<string, object> p)
            {
                string qid = global::ObraDinnCoop.Bridge.SimpleJson.GetString(p, "id", string.Empty);
                Quest[] quests = UnityEngine.Object.FindObjectsOfType<Quest>();
                List<object> list = new List<object>();
                if (quests != null)
                {
                    for (int i = 0; i < quests.Length; i++)
                    {
                        Quest q = quests[i];
                        if (q == null) continue;
                        if (!string.IsNullOrEmpty(qid) && !string.Equals(q.id, qid, StringComparison.OrdinalIgnoreCase)) continue;
                        Dictionary<string, object> qd = new Dictionary<string, object>();
                        qd["id"] = q.id ?? string.Empty;
                        List<object> atoms = new List<object>();
                        if (q.atoms != null)
                        {
                            for (int j = 0; j < q.atoms.Count; j++)
                            {
                                QuestAtom a = q.atoms[j];
                                if (a == null) continue;
                                Dictionary<string, object> ad = new Dictionary<string, object>();
                                ad["id"] = a.id ?? string.Empty;
                                ad["running"] = a.running;
                                List<object> conds = new List<object>();
                                if (a.conditions != null)
                                {
                                    for (int k = 0; k < a.conditions.Count; k++)
                                    {
                                        QuestAtom.Condition c = a.conditions[k];
                                        if (c == null) continue;
                                        Dictionary<string, object> cd = new Dictionary<string, object>();
                                        cd["kind"] = c.kind.ToString();
                                        cd["name"] = c.name ?? string.Empty;
                                        cd["time"] = Math.Round(c.time, 2);
                                        cd["statValue"] = c.statValue;
                                        if (c.trigger != null)
                                        {
                                            Vector3 tp = c.trigger.transform.position;
                                            cd["triggerPos"] = Math.Round(tp.x, 2) + "," + Math.Round(tp.y, 2) + "," + Math.Round(tp.z, 2);
                                        }
                                        if (c.lookAt != null)
                                        {
                                            Vector3 lp = c.lookAt.transform.position;
                                            cd["lookAtPos"] = Math.Round(lp.x, 2) + "," + Math.Round(lp.y, 2) + "," + Math.Round(lp.z, 2);
                                        }
                                        conds.Add(cd);
                                    }
                                }
                                ad["conditions"] = conds;
                                List<object> acts = new List<object>();
                                if (a.actions != null)
                                {
                                    for (int k = 0; k < a.actions.Count; k++)
                                    {
                                        QuestAtom.Action act = a.actions[k];
                                        if (act == null) continue;
                                        Dictionary<string, object> acd = new Dictionary<string, object>();
                                        acd["kind"] = act.kind.ToString();
                                        acd["name"] = act.name ?? string.Empty;
                                        if (act.otherGo != null)
                                        {
                                            acd["otherGo"] = Util.GetObjectPath(act.otherGo);
                                        }
                                        acts.Add(acd);
                                    }
                                }
                                ad["actions"] = acts;
                                atoms.Add(ad);
                            }
                        }
                        qd["atoms"] = atoms;
                        list.Add(qd);
                    }
                }
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["quests"] = list;
                return res;
            });
        }

        private static void HandleMessage(MsgType msgType, BinaryReader br)
        {
            if (IsDropped)
            {
                return;
            }

            if (msgType == MsgType.WorldPropUpdate)
            {
                string scene = br.ReadString();
                string objectPath = br.ReadString();
                string boolParam = br.ReadString();
                bool boolValue = br.ReadBoolean();
                bool used = br.ReadBoolean();

                ApplyRemotePropUpdate(scene, objectPath, boolParam, boolValue, used);
            }
            else if (msgType == MsgType.InventoryAndStatUpdate)
            {
                int era = br.ReadInt32();
                byte officeFlags = br.ReadByte();
                int invCount = br.ReadUInt16();
                List<string> inventory = new List<string>(invCount);
                for (int i = 0; i < invCount; i++)
                {
                    inventory.Add(br.ReadString());
                }
                int statCount = br.ReadUInt16();
                List<KeyValuePair<string, int>> stats = new List<KeyValuePair<string, int>>(statCount);
                for (int i = 0; i < statCount; i++)
                {
                    string sid = br.ReadString();
                    int sval = br.ReadInt32();
                    stats.Add(new KeyValuePair<string, int>(sid, sval));
                }

                ApplyRemoteInventoryAndStats(era, officeFlags, inventory, stats);
            }
        }

        private static void HandleSnapshotApplied(CanonicalSnapshot snap)
        {
            if (IsDropped || snap == null)
            {
                return;
            }

            using (ApplyGuard.Enter())
            {
                _syncedProps.Clear();
                _syncedAnimatorBools.Clear();
                if (snap.Props != null && snap.Props.Count > 0)
                {
                    for (int i = 0; i < snap.Props.Count; i++)
                    {
                        CanonicalSnapshot.PropEntry pe = snap.Props[i];
                        if (pe == null || string.IsNullOrEmpty(pe.ObjectPath)) continue;
                        if (pe.BoolValue || pe.Used)
                        {
                            RecordSyncedPropState(pe.ObjectPath, pe.BoolParam, pe.BoolValue, pe.Used);
                        }
                    }

                    if (string.Equals(GetActiveSceneName(), "Ship", StringComparison.Ordinal) && Player.instance != null)
                    {
                        for (int i = 0; i < snap.Props.Count; i++)
                        {
                            CanonicalSnapshot.PropEntry pe = snap.Props[i];
                            if (pe == null || string.IsNullOrEmpty(pe.ObjectPath)) continue;
                            ApplyPropStateInCurrentScene(pe.ObjectPath, pe.BoolParam, pe.BoolValue, pe.Used);
                        }
                        _pendingSnapshotProps = null;
                    }
                    else
                    {
                        _pendingSnapshotProps = new List<CanonicalSnapshot.PropEntry>(snap.Props);
                        _pendingSceneRefresh = true;
                    }
                }
                EnsureWatchHandSynced();
                RefreshSceneWorldObjects();
            }
        }

        private static void BroadcastPropUpdate(Prop prop, bool boolValue, bool used)
        {
            if (IsDropped || !SessionManager.IsConnected || ApplyGuard.IsActive || prop == null || prop.gameObject == null)
            {
                return;
            }

            string scene = GetActiveSceneName();
            string objectPath = CanonicalState.GetPropKey(prop);
            string boolParam = (prop.useInfo != null && prop.useInfo.boolParameterName != null)
                ? prop.useInfo.boolParameterName
                : string.Empty;

            byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(scene);
                bw.Write(objectPath);
                bw.Write(boolParam);
                bw.Write(boolValue);
                bw.Write(used);
            });

            SessionManager.SendReliable(MsgType.WorldPropUpdate, payload);
            RecordSyncedPropState(objectPath, boolParam, boolValue, used);

            Dictionary<string, object> evt = new Dictionary<string, object>();
            evt["scene"] = scene;
            evt["path"] = objectPath;
            evt["boolParam"] = boolParam;
            evt["boolValue"] = boolValue;
            evt["used"] = used;
            FlightRecorder.Record("world.prop.sent", evt);
        }

        private static void BroadcastInventoryAndStats(string extraStatId, int extraStatVal, bool hasExtraStat)
        {
            if (IsDropped || !SessionManager.IsConnected || ApplyGuard.IsActive)
            {
                return;
            }

            SaveData save = null;
            try { save = SaveData.it; } catch { }
            if (save == null)
            {
                return;
            }

            int era = 0;
            byte officeFlags = 0;
            if (save.general != null)
            {
                era = save.general.era;
                if (save.general.officePawReady) officeFlags |= 1;
                if (save.general.officePackageReady) officeFlags |= 2;
                if (save.general.officeHaveRevealedBook) officeFlags |= 4;
                if (save.general.officeEndedOnce) officeFlags |= 8;
                if (save.general.bookVisitedLastPage) officeFlags |= 16;
            }

            List<string> inventory = new List<string>();
            Dictionary<string, int> statMap = new Dictionary<string, int>(StringComparer.Ordinal);

            SaveData.Data raw = GetRawSaveData(save);
            if (raw != null)
            {
                if (raw.inventory != null)
                {
                    HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
                    for (int i = 0; i < raw.inventory.Count; i++)
                    {
                        string item = raw.inventory[i];
                        if (!string.IsNullOrEmpty(item) && seen.Add(item))
                        {
                            inventory.Add(item);
                        }
                    }
                    inventory.Sort(StringComparer.Ordinal);
                }

                if (raw.stats != null)
                {
                    for (int i = 0; i < raw.stats.Count; i++)
                    {
                        SaveData.StatData sd = raw.stats[i];
                        if (sd == null || string.IsNullOrEmpty(sd.id)) continue;
                        if (IsLocalOnlyStat(sd.id)) continue;
                        statMap[sd.id] = sd.val;
                    }
                }
            }

            if (hasExtraStat && !string.IsNullOrEmpty(extraStatId) && !IsLocalOnlyStat(extraStatId))
            {
                statMap[extraStatId] = extraStatVal;
            }

            List<string> statKeys = new List<string>(statMap.Keys);
            statKeys.Sort(StringComparer.Ordinal);

            byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(era);
                bw.Write(officeFlags);
                bw.Write((ushort)inventory.Count);
                for (int i = 0; i < inventory.Count; i++)
                {
                    bw.Write(inventory[i]);
                }
                bw.Write((ushort)statKeys.Count);
                for (int i = 0; i < statKeys.Count; i++)
                {
                    string k = statKeys[i];
                    bw.Write(k);
                    bw.Write(statMap[k]);
                }
            });

            SessionManager.SendReliable(MsgType.InventoryAndStatUpdate, payload);

            Dictionary<string, object> evt = new Dictionary<string, object>();
            evt["era"] = era;
            evt["inventoryCount"] = inventory.Count;
            evt["statCount"] = statKeys.Count;
            if (hasExtraStat)
            {
                evt["statId"] = extraStatId;
                evt["statVal"] = extraStatVal;
            }
            FlightRecorder.Record("world.inv_stats.sent", evt);
        }

        private static void ApplyRemotePropUpdate(string scene, string objectPath, string boolParam, bool boolValue, bool used)
        {
            Dictionary<string, object> evt = new Dictionary<string, object>();
            evt["scene"] = scene;
            evt["path"] = objectPath;
            evt["boolParam"] = boolParam;
            evt["boolValue"] = boolValue;
            evt["used"] = used;
            FlightRecorder.Record("world.prop.received", evt);

            if (!string.Equals(GetActiveSceneName(), scene, StringComparison.Ordinal))
            {
                return;
            }

            // Anti-clobber guard: ignore stale (false, false) updates for a prop whose shared bool is already open or whose own used flag is already true.
            if (!boolValue && !used)
            {
                bool sharedBool = false;
                bool hasSharedBool = !string.IsNullOrEmpty(boolParam) &&
                    _syncedAnimatorBools.TryGetValue(StripPropKeySuffix(objectPath) + "|" + boolParam, out sharedBool);
                bool syncedBool;
                bool syncedUsed;
                bool hasSyncedProp = TryGetSyncedPropState(objectPath, out syncedBool, out syncedUsed);
                bool staleByShared = hasSharedBool ? sharedBool : (hasSyncedProp && syncedBool);
                if (staleByShared || (hasSyncedProp && syncedUsed))
                {
                    FlightRecorder.Record("world.prop.ignored_stale", evt);
                    return;
                }
                Player pl = Player.instance;
                if (pl != null && pl.hand != null && pl.hand.allPropsInLevel != null && !string.IsNullOrEmpty(objectPath))
                {
                    for (int i = 0; i < pl.hand.allPropsInLevel.Count; i++)
                    {
                        Prop localProp = pl.hand.allPropsInLevel[i];
                        if (localProp == null || localProp.gameObject == null) continue;
                        if (!string.Equals(CanonicalState.GetPropKey(localProp), objectPath, StringComparison.Ordinal)) continue;

                        bool localBoolVal = false;
                        string localParam = !string.IsNullOrEmpty(boolParam)
                            ? boolParam
                            : ((localProp.useInfo != null && localProp.useInfo.boolParameterName != null) ? localProp.useInfo.boolParameterName : string.Empty);
                        if (localProp.animator != null && !string.IsNullOrEmpty(localParam) && HasAnimatorBoolParameter(localProp.animator, localParam))
                        {
                            try { localBoolVal = localProp.animator.GetBool(localParam); } catch { }
                        }
                        if (localBoolVal || GetPropUsed(localProp))
                        {
                            FlightRecorder.Record("world.prop.ignored_stale", evt);
                            return;
                        }
                        break;
                    }
                }
            }

            RecordSyncedPropState(objectPath, boolParam, boolValue, used);

            bool applied = false;
            using (ApplyGuard.Enter())
            {
                applied = ApplyPropStateInCurrentScene(objectPath, boolParam, boolValue, used);
            }

            if (applied && (boolValue || string.IsNullOrEmpty(boolParam)))
            {
                string friendly = FormatFriendlyPropName(objectPath);
                string toastKey = StripPropKeySuffix(objectPath) + "|" + boolParam;
                float now = Time.realtimeSinceStartup;
                if (!string.Equals(_lastPropToastKey, toastKey, StringComparison.Ordinal) || (now - _lastPropToastAt) >= 1.2f)
                {
                    _lastPropToastKey = toastKey;
                    _lastPropToastAt = now;
                    EmitToast("Partner interacted with " + friendly);
                }
            }
        }

        private static string StripPropKeySuffix(string propKey)
        {
            if (string.IsNullOrEmpty(propKey))
            {
                return string.Empty;
            }
            int hash = propKey.IndexOf('#');
            return hash >= 0 ? propKey.Substring(0, hash) : propKey;
        }

        private static string FormatFriendlyPropName(string objectPath)
        {
            if (string.IsNullOrEmpty(objectPath))
            {
                return "an object";
            }
            string raw = StripPropKeySuffix(objectPath);
            int pipe = raw.LastIndexOf('|');
            if (pipe >= 0 && pipe < raw.Length - 1)
            {
                raw = raw.Substring(pipe + 1);
            }
            int slash = raw.LastIndexOf('/');
            if (slash >= 0 && slash < raw.Length - 1)
            {
                raw = raw.Substring(slash + 1);
            }
            string lower = raw.ToLowerInvariant();
            if (lower.Contains("watchbox")) return "Watch Box";
            if (lower.Contains("door")) return "a door";
            if (lower.Contains("gate")) return "a gate";
            if (lower.Contains("grate")) return "a grate";
            if (lower.Contains("hatch")) return "a hatch";
            if (lower.Contains("drawer")) return "a drawer";
            if (lower.Contains("lantern")) return "a lantern";
            if (lower.Contains("chest") || lower.Contains("trunk")) return "a trunk";
            return "an object";
        }

        private static bool ApplyPropStateInCurrentScene(string objectPath, string boolParam, bool boolValue, bool used)
        {
            Player pl = Player.instance;
            if (pl == null || pl.hand == null || pl.hand.allPropsInLevel == null || string.IsNullOrEmpty(objectPath))
            {
                return false;
            }

            bool hasSuffix = objectPath.IndexOf('#') >= 0;
            bool anyApplied = false;
            for (int i = 0; i < pl.hand.allPropsInLevel.Count; i++)
            {
                Prop prop = pl.hand.allPropsInLevel[i];
                if (prop == null || prop.gameObject == null) continue;
                string basePath = Util.GetObjectPath(prop.gameObject) ?? string.Empty;
                string key = hasSuffix ? CanonicalState.GetPropKey(prop) : basePath;
                if (!string.Equals(key, objectPath, StringComparison.Ordinal)) continue;

                if (prop.GetComponent<WatchBox>() != null)
                {
                    if (boolValue && !used)
                    {
                        if (!IsLocalPropmasterUsing(prop))
                        {
                            _remoteWatchBoxPath = basePath;
                        }
                    }
                    else if (!boolValue && used)
                    {
                        if (string.Equals(_remoteWatchBoxPath, basePath, StringComparison.Ordinal))
                        {
                            _remoteWatchBoxPath = null;
                        }
                    }
                }

                Animator anim = prop.animator != null ? prop.animator : prop.GetComponentInChildren<Animator>(true);
                bool activeInHierarchy = prop.gameObject.activeInHierarchy;
                bool hasAnim = anim != null;
                bool animEnabled = anim != null && anim.isActiveAndEnabled;
                bool boolBefore = false;
                bool boolAfter = false;
                if (hasAnim && !string.IsNullOrEmpty(boolParam) && animEnabled && HasAnimatorBoolParameter(anim, boolParam))
                {
                    try
                    {
                        boolBefore = anim.GetBool(boolParam);
                    }
                    catch
                    {
                    }
                    try
                    {
                        anim.SetBool(boolParam, boolValue);
                    }
                    catch
                    {
                    }
                    try
                    {
                        boolAfter = anim.GetBool(boolParam);
                    }
                    catch
                    {
                    }
                }
                SetPropUsed(prop, used);

                Dictionary<string, object> appliedEvt = new Dictionary<string, object>();
                appliedEvt["path"] = key;
                appliedEvt["activeInHierarchy"] = activeInHierarchy;
                appliedEvt["hasAnim"] = hasAnim;
                appliedEvt["animEnabled"] = animEnabled;
                appliedEvt["boolBefore"] = boolBefore;
                appliedEvt["boolAfter"] = boolAfter;
                appliedEvt["used"] = used;
                FlightRecorder.Record("world.prop.applied", appliedEvt);
                anyApplied = true;
                if (hasSuffix)
                {
                    return true;
                }
            }
            return anyApplied;
        }

        private static void ApplyRemoteInventoryAndStats(int era, byte officeFlags, List<string> inventory, List<KeyValuePair<string, int>> stats)
        {
            bool gainedWatch = false;
            bool gainedManifest = false;

            using (ApplyGuard.Enter())
            {
                SaveData save = null;
                try { save = SaveData.it; } catch { }
                if (save == null)
                {
                    return;
                }

                if (save.general != null)
                {
                    if (!SessionManager.IsHost || era > save.general.era)
                    {
                        save.general.era = era;
                    }
                    if (!SessionManager.IsHost)
                    {
                        save.general.officePawReady = (officeFlags & 1) != 0;
                        save.general.officePackageReady = (officeFlags & 2) != 0;
                        save.general.officeHaveRevealedBook = (officeFlags & 4) != 0;
                        save.general.officeEndedOnce = (officeFlags & 8) != 0;
                    }
                    else if (era == save.general.era)
                    {
                        // Monotone OR on Host within the same era (e.g., Office era 3) so Guest
                        // progress is never dropped, without clobbering a Host Rewind() back to era 1.
                        if ((officeFlags & 1) != 0) save.general.officePawReady = true;
                        if ((officeFlags & 2) != 0) save.general.officePackageReady = true;
                        if ((officeFlags & 4) != 0) save.general.officeHaveRevealedBook = true;
                        if ((officeFlags & 8) != 0) save.general.officeEndedOnce = true;
                    }
                }

                // Add distinct inventory items IN PLACE (never call SetData!).
                SaveData.Data raw = GetRawSaveData(save);
                if (raw != null && raw.inventory != null && inventory != null)
                {
                    for (int i = 0; i < inventory.Count; i++)
                    {
                        string item = inventory[i];
                        if (string.IsNullOrEmpty(item)) continue;
                        if (!raw.inventory.Contains(item))
                        {
                            raw.inventory.Add(item);
                            if (string.Equals(item, "watch", StringComparison.Ordinal))
                            {
                                gainedWatch = true;
                            }
                            else if (string.Equals(item, "manifest", StringComparison.Ordinal))
                            {
                                gainedManifest = true;
                            }
                        }
                    }
                }

                // Set stats in place (skipping local #dia-* counters).
                if (stats != null)
                {
                    for (int i = 0; i < stats.Count; i++)
                    {
                        string sid = stats[i].Key;
                        if (string.IsNullOrEmpty(sid) || IsLocalOnlyStat(sid)) continue;
                        save.SetStat(sid, stats[i].Value);
                    }
                }

                if (save.general != null)
                {
                    if ((officeFlags & 16) != 0 || gainedWatch || (raw != null && raw.inventory != null && raw.inventory.Contains("watch")))
                    {
                        save.general.bookVisitedLastPage = true;
                    }
                }

                if (gainedWatch)
                {
                    _remoteWatchBoxPath = null;
                    _pendingWatchPickupSync = true;
                    if (SyncTakenPropPickupsInScene())
                    {
                        _pendingWatchPickupSync = false;
                    }
                }

                EnsureWatchHandSynced();
                RefreshSceneWorldObjects();
            }

            Dictionary<string, object> evt = new Dictionary<string, object>();
            evt["era"] = era;
            evt["gainedWatch"] = gainedWatch;
            evt["gainedManifest"] = gainedManifest;
            evt["invCount"] = inventory != null ? inventory.Count : 0;
            evt["statCount"] = stats != null ? stats.Count : 0;
            FlightRecorder.Record("world.inv_stats.applied", evt);

            if (gainedWatch)
            {
                EmitToast("Pocket Watch & Logbook unlocked! (Shared with partner)");
            }
            if (gainedManifest)
            {
                EmitToast("Partner acquired the ship's manifest!");
            }
        }

        private static void EnsureWatchHandSynced()
        {
            try
            {
                SaveData save = SaveData.it;
                if (save == null || !save.HaveWatchAndBook())
                {
                    return;
                }
                Player pl = Player.instance;
                if (pl == null || pl.watchHand == null)
                {
                    return;
                }
                WatchHand wh = pl.watchHand;
                if (wh.mode != WatchHand.Mode.Exploring)
                {
                    return;
                }

                string stateName = PlayerSync.GetWatchStateName(wh);
                if (stateName != "DontHave")
                {
                    return;
                }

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
                        Type stateEnumType = typeof(WatchHand).GetNestedType("State", BindingFlags.NonPublic);
                        if (stateEnumType != null)
                        {
                            object exploringVal = Enum.Parse(stateEnumType, "Exploring");
                            MethodInfo goMethod = stater.GetType().GetMethod("Go", new Type[] { stateEnumType, typeof(bool) });
                            if (goMethod != null)
                            {
                                goMethod.Invoke(stater, new object[] { exploringVal, false });
                            }
                        }
                    }
                }

                if (!_watchAnimatorResolved)
                {
                    _watchAnimatorField = typeof(WatchHand).GetField("animator", BindingFlags.Instance | BindingFlags.NonPublic);
                    _watchAnimatorResolved = true;
                }
                Animator anim = _watchAnimatorField != null ? (_watchAnimatorField.GetValue(wh) as Animator) : wh.GetComponentInChildren<Animator>();
                if (anim != null)
                {
                    anim.SetBool("Raised", false);
                    anim.SetBool("Open", false);
                    anim.SetBool("Shaking", false);
                    anim.Play("ClosedLowered");
                }
            }
            catch (Exception ex)
            {
                Plugin.LogWarning("EnsureWatchHandSynced warning: " + ex.Message);
            }
        }

        public static void RefreshSceneWorldObjects()
        {
            // 1. Refresh all Phantom objects
            try
            {
                if (!_phantomInitResolved)
                {
                    _phantomInitMethod = typeof(Phantom).GetMethod("Init", BindingFlags.Instance | BindingFlags.NonPublic);
                    _phantomInitResolved = true;
                }
                Phantom[] phantoms = UnityEngine.Object.FindObjectsOfType<Phantom>();
                if (phantoms != null && _phantomInitMethod != null)
                {
                    for (int i = 0; i < phantoms.Length; i++)
                    {
                        Phantom ph = phantoms[i];
                        if (ph == null) continue;
                        try
                        {
                            _phantomInitMethod.Invoke(ph, null);
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch
            {
            }

            // 2. Refresh all VisHiderPartition objects
            try
            {
                VisHiderPartition[] parts = UnityEngine.Object.FindObjectsOfType<VisHiderPartition>();
                if (parts != null)
                {
                    for (int i = 0; i < parts.Length; i++)
                    {
                        if (parts[i] != null)
                        {
                            parts[i].CheckMomentVisited();
                        }
                    }
                }
            }
            catch
            {
            }

            // 3. Refresh all Lantern objects driven by LanternPhantom
            try
            {
                if (Game.isExploring)
                {
                    if (!_lanternOnResolved)
                    {
                        _lanternOnField = typeof(Lantern).GetField("on", BindingFlags.Instance | BindingFlags.NonPublic);
                        _lanternOnResolved = true;
                    }
                    if (_lanternOnField != null)
                    {
                        Lantern[] lanterns = UnityEngine.Object.FindObjectsOfType<Lantern>();
                        if (lanterns != null)
                        {
                            for (int i = 0; i < lanterns.Length; i++)
                            {
                                Lantern l = lanterns[i];
                                if (l == null) continue;
                                LanternPhantom lp = l.GetComponentInParent<LanternPhantom>();
                                if (lp != null)
                                {
                                    _lanternOnField.SetValue(l, lp.wantOn);
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private static Prop FindPropByPathOrQuery(List<Prop> props, string query)
        {
            if (props == null || string.IsNullOrEmpty(query))
            {
                return null;
            }
            Prop substringMatch = null;
            for (int i = 0; i < props.Count; i++)
            {
                Prop pr = props[i];
                if (pr == null || pr.gameObject == null) continue;
                string p = Util.GetObjectPath(pr.gameObject) ?? string.Empty;
                string key = CanonicalState.GetPropKey(pr);
                if (string.Equals(key, query, StringComparison.Ordinal) || string.Equals(p, query, StringComparison.Ordinal))
                {
                    return pr;
                }
                if (substringMatch == null)
                {
                    if (p.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                        || (pr.name != null && pr.name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        substringMatch = pr;
                    }
                }
            }
            return substringMatch;
        }

        private static bool HasAnimatorBoolParameter(Animator animator, string paramName)
        {
            if (animator == null || string.IsNullOrEmpty(paramName))
            {
                return false;
            }
            try
            {
                AnimatorControllerParameter[] parameters = animator.parameters;
                if (parameters == null) return false;
                for (int i = 0; i < parameters.Length; i++)
                {
                    AnimatorControllerParameter prm = parameters[i];
                    if (prm != null && prm.type == AnimatorControllerParameterType.Bool &&
                        string.Equals(prm.name, paramName, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private static bool IsLocalOnlyStat(string id)
        {
            if (string.IsNullOrEmpty(id)) return true;
            return id.StartsWith("#dia-", StringComparison.Ordinal)
                || id.StartsWith("#mom-", StringComparison.Ordinal)
                || id.StartsWith("#inv-", StringComparison.Ordinal);
        }

        private static SaveData.Data GetRawSaveData(SaveData save)
        {
            if (!_saveDataFieldResolved)
            {
                _saveDataField = typeof(SaveData).GetField("data", BindingFlags.Instance | BindingFlags.NonPublic);
                _saveDataFieldResolved = true;
            }
            if (_saveDataField == null || save == null)
            {
                return null;
            }
            return _saveDataField.GetValue(save) as SaveData.Data;
        }

        private static void SetPropUsed(Prop prop, bool used)
        {
            if (!_propUsedFieldResolved)
            {
                _propUsedField = typeof(Prop).GetField("used", BindingFlags.Instance | BindingFlags.NonPublic);
                _propUsedFieldResolved = true;
            }
            if (_propUsedField != null && prop != null)
            {
                _propUsedField.SetValue(prop, used);
            }
        }

        private static bool GetPropUsed(Prop prop)
        {
            if (!_propUsedFieldResolved)
            {
                _propUsedField = typeof(Prop).GetField("used", BindingFlags.Instance | BindingFlags.NonPublic);
                _propUsedFieldResolved = true;
            }
            if (_propUsedField == null || prop == null)
            {
                return false;
            }
            try
            {
                object val = _propUsedField.GetValue(prop);
                return val is bool && (bool)val;
            }
            catch
            {
                return false;
            }
        }

        private static Prop GetPropmasterProp(Propmaster pm)
        {
            if (!_propmasterPropResolved)
            {
                _propmasterPropField = typeof(Propmaster).GetField("prop", BindingFlags.Instance | BindingFlags.NonPublic);
                _propmasterPropResolved = true;
            }
            if (_propmasterPropField == null || pm == null)
            {
                return null;
            }
            try
            {
                return _propmasterPropField.GetValue(pm) as Prop;
            }
            catch
            {
                return null;
            }
        }

        private static bool IsLocalPropmasterUsing(Prop prop)
        {
            if (prop == null || Player.instance == null)
            {
                return false;
            }
            Propmaster pm = Player.instance.GetComponent<Propmaster>();
            if (pm == null)
            {
                return false;
            }
            return GetPropmasterProp(pm) == prop;
        }

        private static bool SyncTakenPropPickupsInScene()
        {
            SaveData save = null;
            try { save = SaveData.it; } catch { }
            if (save == null)
            {
                return false;
            }

            if (!_pickupTakenResolved)
            {
                _pickupTakenField = typeof(PropPickup).GetField("taken", BindingFlags.Instance | BindingFlags.NonPublic);
                _pickupTakenResolved = true;
            }
            if (!_pickupAnimatorResolved)
            {
                _pickupAnimatorField = typeof(PropPickup).GetField("modelAnimator", BindingFlags.Instance | BindingFlags.NonPublic);
                _pickupAnimatorResolved = true;
            }

            bool watchBoxHandled = false;
            try
            {
                PropPickup[] pickups = UnityEngine.Object.FindObjectsOfType<PropPickup>();
                if (pickups == null) return false;
                for (int i = 0; i < pickups.Length; i++)
                {
                    PropPickup pp = pickups[i];
                    if (pp == null || string.IsNullOrEmpty(pp.inventoryId)) continue;
                    if (!save.HaveInventory(pp.inventoryId)) continue;

                    bool isWatchBox = pp.GetComponent<WatchBox>() != null;

                    bool alreadyTaken = false;
                    if (_pickupTakenField != null)
                    {
                        try
                        {
                            object tval = _pickupTakenField.GetValue(pp);
                            alreadyTaken = tval is bool && (bool)tval;
                        }
                        catch { }
                    }
                    if (alreadyTaken)
                    {
                        if (isWatchBox) watchBoxHandled = true;
                        continue;
                    }

                    if (_pickupTakenField != null)
                    {
                        try { _pickupTakenField.SetValue(pp, true); } catch { }
                    }

                    if (!string.IsNullOrEmpty(pp.postTakenAnimState))
                    {
                        Animator anim = null;
                        if (_pickupAnimatorField != null)
                        {
                            try { anim = _pickupAnimatorField.GetValue(pp) as Animator; } catch { }
                        }
                        if (anim == null)
                        {
                            anim = pp.GetComponentInChildren<Animator>();
                        }
                        if (anim != null)
                        {
                            try { anim.Play(pp.postTakenAnimState); } catch { }
                        }
                    }

                    if (isWatchBox) watchBoxHandled = true;
                }
            }
            catch
            {
            }
            return watchBoxHandled;
        }

        private static void EmitToast(string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            if (OnToast != null)
            {
                try { OnToast(message); } catch { }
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

        private sealed class PropBoolState
        {
            public Prop Prop;
            public string BoolParam;
            public bool BoolBefore;
        }

        [HarmonyPatch(typeof(Propmaster), "StartSequence", new Type[] { typeof(Prop) })]
        private static class PatchPropmasterStartSequence
        {
            private static void Prefix(Prop prop_, out bool __state)
            {
                __state = false;
                if (IsDropped || !SessionManager.IsConnected || ApplyGuard.IsActive || prop_ == null || prop_.animator == null)
                {
                    return;
                }
                string boolParam = (prop_.useInfo != null && prop_.useInfo.boolParameterName != null)
                    ? prop_.useInfo.boolParameterName
                    : string.Empty;
                if (string.IsNullOrEmpty(boolParam) || !HasAnimatorBoolParameter(prop_.animator, boolParam))
                {
                    return;
                }
                try { __state = prop_.animator.GetBool(boolParam); } catch { }
            }

            private static void Postfix(Prop prop_, bool __state)
            {
                if (IsDropped || !SessionManager.IsConnected || ApplyGuard.IsActive || prop_ == null || prop_.animator == null)
                {
                    return;
                }
                string boolParam = (prop_.useInfo != null && prop_.useInfo.boolParameterName != null)
                    ? prop_.useInfo.boolParameterName
                    : string.Empty;
                if (string.IsNullOrEmpty(boolParam) || !HasAnimatorBoolParameter(prop_.animator, boolParam))
                {
                    return;
                }
                bool after = false;
                try { after = prop_.animator.GetBool(boolParam); } catch { return; }
                if (after != __state)
                {
                    BroadcastPropUpdate(prop_, after, GetPropUsed(prop_));
                }
            }
        }

        [HarmonyPatch(typeof(Propmaster), "Update")]
        private static class PatchPropmasterUpdate
        {
            private static void Prefix(Propmaster __instance, out PropBoolState __state)
            {
                __state = null;
                if (IsDropped || !SessionManager.IsConnected || ApplyGuard.IsActive || __instance == null)
                {
                    return;
                }
                Prop prop = GetPropmasterProp(__instance);
                if (prop == null || prop.animator == null)
                {
                    return;
                }
                string boolParam = (prop.useInfo != null && prop.useInfo.boolParameterName != null)
                    ? prop.useInfo.boolParameterName
                    : string.Empty;
                if (string.IsNullOrEmpty(boolParam) || !HasAnimatorBoolParameter(prop.animator, boolParam))
                {
                    return;
                }
                bool before = false;
                try { before = prop.animator.GetBool(boolParam); } catch { return; }
                PropBoolState st = new PropBoolState();
                st.Prop = prop;
                st.BoolParam = boolParam;
                st.BoolBefore = before;
                __state = st;
            }

            private static void Postfix(Propmaster __instance, PropBoolState __state)
            {
                if (__state == null || IsDropped || !SessionManager.IsConnected || ApplyGuard.IsActive || __state.Prop == null || __state.Prop.animator == null)
                {
                    return;
                }
                bool after = false;
                try { after = __state.Prop.animator.GetBool(__state.BoolParam); } catch { return; }
                if (after != __state.BoolBefore)
                {
                    BroadcastPropUpdate(__state.Prop, after, GetPropUsed(__state.Prop));
                }
            }
        }

        [HarmonyPatch(typeof(WatchBox), "OnAnimEvent", new Type[] { typeof(string) })]
        private static class PatchWatchBoxOnAnimEvent
        {
            private static bool Prefix(WatchBox __instance, string id)
            {
                if (__instance != null && !string.IsNullOrEmpty(_remoteWatchBoxPath) &&
                    string.Equals(Util.GetObjectPath(__instance.gameObject), _remoteWatchBoxPath, StringComparison.Ordinal))
                {
                    if (id == "tookbook" || id == "nearend")
                    {
                        return false;
                    }
                }
                return true;
            }
        }

        [HarmonyPatch(typeof(Prop), "SetUsed")]
        private static class PatchPropSetUsed
        {
            private static void Postfix(Prop __instance)
            {
                if (IsDropped || !SessionManager.IsConnected || ApplyGuard.IsActive || __instance == null)
                {
                    return;
                }
                bool boolVal = false;
                string boolParam = (__instance.useInfo != null && __instance.useInfo.boolParameterName != null)
                    ? __instance.useInfo.boolParameterName
                    : string.Empty;
                if (__instance.animator != null && !string.IsNullOrEmpty(boolParam) && HasAnimatorBoolParameter(__instance.animator, boolParam))
                {
                    try { boolVal = __instance.animator.GetBool(boolParam); } catch { }
                }
                BroadcastPropUpdate(__instance, boolVal, true);
            }
        }

        [HarmonyPatch(typeof(PropPickup), "ApplyTaken")]
        private static class PatchPropPickupApplyTaken
        {
            private static bool Prefix(PropPickup __instance)
            {
                if (__instance != null && !ApplyGuard.IsActive &&
                    __instance.GetComponent<WatchBox>() != null &&
                    !string.IsNullOrEmpty(_remoteWatchBoxPath) &&
                    string.Equals(Util.GetObjectPath(__instance.gameObject), _remoteWatchBoxPath, StringComparison.Ordinal) &&
                    SaveData.it != null && !SaveData.it.HaveInventory(__instance.inventoryId))
                {
                    return false;
                }
                return true;
            }

            private static void Postfix(PropPickup __instance)
            {
                if (IsDropped || !SessionManager.IsConnected || ApplyGuard.IsActive)
                {
                    return;
                }
                BroadcastInventoryAndStats(null, 0, false);
            }
        }

        [HarmonyPatch(typeof(SaveData), "GiveInventory", new Type[] { typeof(string) })]
        private static class PatchSaveDataGiveInventory
        {
            private static void Postfix(string inventoryId)
            {
                if (IsDropped || !SessionManager.IsConnected || ApplyGuard.IsActive)
                {
                    return;
                }
                BroadcastInventoryAndStats(null, 0, false);
            }
        }

        [HarmonyPatch(typeof(SaveData), "SetStat", new Type[] { typeof(string), typeof(int) })]
        private static class PatchSaveDataSetStat
        {
            private static void Postfix(string id, int val)
            {
                if (IsDropped || !SessionManager.IsConnected || ApplyGuard.IsActive)
                {
                    return;
                }
                if (IsLocalOnlyStat(id))
                {
                    return;
                }
                BroadcastInventoryAndStats(id, val, true);
            }
        }

        [HarmonyPatch(typeof(Phantom), "Force", new Type[] { typeof(bool) })]
        private static class PatchPhantomForce
        {
            private static void Postfix(Phantom __instance, bool wantAfter)
            {
                if (IsDropped || !SessionManager.IsConnected || ApplyGuard.IsActive || __instance == null)
                {
                    return;
                }
                if (!string.IsNullOrEmpty(__instance.externalStatId))
                {
                    BroadcastInventoryAndStats(__instance.externalStatId, wantAfter ? 1 : 0, true);
                }
            }
        }
    }
}
