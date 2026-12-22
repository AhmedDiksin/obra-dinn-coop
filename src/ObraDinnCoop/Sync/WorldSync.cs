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
        }

        public static void Tick()
        {
            if (!_initialized)
            {
                return;
            }

            string scene = GetActiveSceneName();
            if (!string.Equals(scene, _lastActiveScene, StringComparison.Ordinal))
            {
                _lastActiveScene = scene;
                if (SessionManager.IsConnected && !CoopConfig.HasMutant("drop_world_sync"))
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
                            ApplyPropStateInCurrentScene(pe.ObjectPath, pe.BoolParam, pe.BoolValue, pe.Used);
                        }
                        _pendingSnapshotProps = null;
                    }
                    EnsureWatchHandSynced();
                    RefreshSceneWorldObjects();
                }
            }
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
                if (snap.Props != null && snap.Props.Count > 0)
                {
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
            string objectPath = Util.GetObjectPath(prop.gameObject) ?? string.Empty;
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

            bool applied = false;
            using (ApplyGuard.Enter())
            {
                applied = ApplyPropStateInCurrentScene(objectPath, boolParam, boolValue, used);
            }

            if (applied)
            {
                string shortName = objectPath;
                int slash = shortName.LastIndexOf('/');
                if (slash >= 0 && slash < shortName.Length - 1)
                {
                    shortName = shortName.Substring(slash + 1);
                }
                EmitToast("Partner used: " + shortName);
            }
        }

        private static bool ApplyPropStateInCurrentScene(string objectPath, string boolParam, bool boolValue, bool used)
        {
            Player pl = Player.instance;
            if (pl == null || pl.hand == null || pl.hand.allPropsInLevel == null || string.IsNullOrEmpty(objectPath))
            {
                return false;
            }

            for (int i = 0; i < pl.hand.allPropsInLevel.Count; i++)
            {
                Prop prop = pl.hand.allPropsInLevel[i];
                if (prop == null || prop.gameObject == null) continue;
                string path = Util.GetObjectPath(prop.gameObject);
                if (!string.Equals(path, objectPath, StringComparison.Ordinal)) continue;

                if (prop.animator != null && !string.IsNullOrEmpty(boolParam))
                {
                    if (HasAnimatorBoolParameter(prop.animator, boolParam))
                    {
                        try
                        {
                            prop.animator.SetBool(boolParam, boolValue);
                        }
                        catch
                        {
                        }
                    }
                }
                SetPropUsed(prop, used);
                return true;
            }
            return false;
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
                EmitToast("Partner acquired the pocket watch!");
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
                if (string.Equals(p, query, StringComparison.Ordinal))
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

        [HarmonyPatch(typeof(Propmaster), "StartSequence", new Type[] { typeof(Prop) })]
        private static class PatchPropmasterStartSequence
        {
            private static void Postfix(Prop prop_)
            {
                if (IsDropped || !SessionManager.IsConnected || ApplyGuard.IsActive || prop_ == null)
                {
                    return;
                }
                BroadcastPropUpdate(prop_, true, true);
            }
        }

        [HarmonyPatch(typeof(PropPickup), "ApplyTaken")]
        private static class PatchPropPickupApplyTaken
        {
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
