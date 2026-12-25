using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using ObraDinnCoop.Net;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace ObraDinnCoop.Sync
{
    public sealed class CanonicalSnapshot
    {
        public string ActiveScene = string.Empty;
        public int Era;
        public bool OfficePawReady;
        public bool OfficePackageReady;
        public bool OfficeHaveRevealedBook;
        public bool OfficeEndedOnce;
        public string BookmarkCrewId = string.Empty;

        // Non-hashed navigation context for Ship return spawn & GhostReveal consistency.
        public string LastVisitedMomentId = string.Empty;
        public bool ExploringSpotValid;
        public Vector3 ExploringSpotFootPos;
        public Quaternion ExploringSpotLook = Quaternion.identity;

        public List<string> Inventory = new List<string>();
        public List<StatEntry> Stats = new List<StatEntry>();
        public List<MomentEntry> Moments = new List<MomentEntry>();
        public List<DisasterEntry> Disasters = new List<DisasterEntry>();
        public List<FaceEntry> Faces = new List<FaceEntry>();
        public List<PropEntry> Props = new List<PropEntry>();

        public string WorldHash = string.Empty;
        public string BookHash = string.Empty;
        public string FatesHash = string.Empty;
        public string MemoriesHash = string.Empty;
        public string PropsHash = string.Empty;
        public string StateHash = string.Empty;

        public sealed class StatEntry
        {
            public string Id = string.Empty;
            public int Value;
        }

        public sealed class MomentEntry
        {
            public string Id = string.Empty;
            public int VisitCount;
            public bool Unlocked;
            public bool RevealedGhosts;
            public bool RevealedPageInBook;
        }

        public sealed class DisasterEntry
        {
            public string Id = string.Empty;
            public bool RevealedChartInBook;
            public bool RevealedDisappearancesInBook;
        }

        public sealed class FaceEntry
        {
            public string Id = string.Empty;
            public string NameId = "unknown";
            public string FateId = "unknown";
            public bool MarkedCorrect;
        }

        public sealed class PropEntry
        {
            public string ObjectPath = string.Empty;
            public string BoolParam = string.Empty;
            public bool BoolValue;
            public bool Used;
        }

        public void ComputeHashes()
        {
            WorldHash = CanonicalState.ComputeSha256(CanonicalState.SerializeWorldJson(this));
            FatesHash = CanonicalState.ComputeSha256(CanonicalState.SerializeFatesJson(this));
            MemoriesHash = CanonicalState.ComputeSha256(CanonicalState.SerializeMemoriesJson(this));
            BookHash = CanonicalState.ComputeSha256(CanonicalState.SerializeBookJson(this));
            PropsHash = CanonicalState.ComputeSha256(CanonicalState.SerializePropsJson(this));

            StringBuilder sb = new StringBuilder();
            sb.Append("scene=").Append(ActiveScene ?? string.Empty).Append('|');
            sb.Append("world=").Append(WorldHash).Append('|');
            sb.Append("book=").Append(BookHash).Append('|');
            sb.Append("memories=").Append(MemoriesHash).Append('|');
            sb.Append("props=").Append(PropsHash);
            StateHash = CanonicalState.ComputeSha256(sb.ToString());
        }

        public Dictionary<string, object> ToDictionary()
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["activeScene"] = ActiveScene ?? string.Empty;
            d["era"] = Era;
            d["officePawReady"] = OfficePawReady;
            d["officePackageReady"] = OfficePackageReady;
            d["officeHaveRevealedBook"] = OfficeHaveRevealedBook;
            d["officeEndedOnce"] = OfficeEndedOnce;
            d["bookmarkCrewId"] = BookmarkCrewId ?? string.Empty;
            d["stateHash"] = StateHash;
            d["worldHash"] = WorldHash;
            d["bookHash"] = BookHash;
            d["fatesHash"] = FatesHash;
            d["memoriesHash"] = MemoriesHash;
            d["propsHash"] = PropsHash;

            List<object> invList = new List<object>(Inventory.Count);
            for (int i = 0; i < Inventory.Count; i++) invList.Add(Inventory[i]);
            d["inventory"] = invList;

            List<object> statList = new List<object>(Stats.Count);
            for (int i = 0; i < Stats.Count; i++)
            {
                Dictionary<string, object> se = new Dictionary<string, object>();
                se["id"] = Stats[i].Id;
                se["val"] = Stats[i].Value;
                statList.Add(se);
            }
            d["stats"] = statList;

            d["momentCount"] = Moments.Count;
            d["disasterCount"] = Disasters.Count;
            d["faceCount"] = Faces.Count;
            d["propCount"] = Props.Count;

            int solvedCount = 0;
            for (int i = 0; i < Faces.Count; i++)
            {
                if (Faces[i].MarkedCorrect) solvedCount++;
            }
            d["solvedCount"] = solvedCount;

            int visitedCount = 0;
            for (int i = 0; i < Moments.Count; i++)
            {
                if (Moments[i].VisitCount > 0) visitedCount++;
            }
            d["visitedMomentCount"] = visitedCount;

            return d;
        }
    }

    public static class CanonicalState
    {
        private static FieldInfo _saveDataField;
        private static FieldInfo _propUsedField;
        private static bool _saveDataFieldResolved;
        private static bool _propUsedFieldResolved;

        public static string NormalizeId(string id)
        {
            if (string.IsNullOrEmpty(id))
            {
                return "unknown";
            }
            return id;
        }

        public static string GetPropKey(Prop prop)
        {
            if (prop == null || prop.gameObject == null)
            {
                return string.Empty;
            }
            string path = Util.GetObjectPath(prop.gameObject) ?? string.Empty;
            Prop[] comps = prop.gameObject.GetComponents<Prop>();
            if (comps == null || comps.Length <= 1)
            {
                return path;
            }
            int idx = -1;
            for (int i = 0; i < comps.Length; i++)
            {
                if (ReferenceEquals(comps[i], prop))
                {
                    idx = i;
                    break;
                }
            }
            return path + "#p" + idx + ":" + (prop.rootInScene ?? string.Empty) + ":" + (prop.prefixInScene ?? string.Empty);
        }

        public static CanonicalSnapshot Capture()
        {
            CanonicalSnapshot snap = new CanonicalSnapshot();

            try
            {
                Scene active = SceneManager.GetActiveScene();
                if (active.IsValid())
                {
                    snap.ActiveScene = active.name ?? string.Empty;
                }
            }
            catch
            {
                snap.ActiveScene = string.Empty;
            }

            SaveData save = null;
            try
            {
                save = SaveData.it;
            }
            catch
            {
                save = null;
            }

            if (save != null)
            {
                try
                {
                    SaveData.GeneralData gen = save.general;
                    if (gen != null)
                    {
                        snap.Era = gen.era;
                        snap.OfficePawReady = gen.officePawReady;
                        snap.OfficePackageReady = gen.officePackageReady;
                        snap.OfficeHaveRevealedBook = gen.officeHaveRevealedBook;
                        snap.OfficeEndedOnce = gen.officeEndedOnce;
                        snap.BookmarkCrewId = gen.bookBookmarkedCrewId ?? string.Empty;
                        snap.LastVisitedMomentId = gen.lastVisitedMomentId ?? string.Empty;
                        snap.ExploringSpotValid = gen.exploringPlayerSpotValid;
                        snap.ExploringSpotFootPos = gen.exploringPlayerSpotFootPos;
                        snap.ExploringSpotLook = gen.exploringPlayerSpotLook;
                    }
                }
                catch
                {
                }

                // Read raw inventory & stats via cached reflection on private SaveData.data.
                try
                {
                    SaveData.Data rawData = GetRawSaveData(save);
                    if (rawData != null)
                    {
                        if (rawData.inventory != null)
                        {
                            HashSet<string> distinct = new HashSet<string>(StringComparer.Ordinal);
                            for (int i = 0; i < rawData.inventory.Count; i++)
                            {
                                string item = rawData.inventory[i];
                                if (!string.IsNullOrEmpty(item))
                                {
                                    distinct.Add(item);
                                }
                            }
                            foreach (string item in distinct)
                            {
                                snap.Inventory.Add(item);
                            }
                            snap.Inventory.Sort(StringComparer.Ordinal);
                        }

                        if (rawData.stats != null)
                        {
                            Dictionary<string, int> statMap = new Dictionary<string, int>(StringComparer.Ordinal);
                            for (int i = 0; i < rawData.stats.Count; i++)
                            {
                                SaveData.StatData sd = rawData.stats[i];
                                if (sd == null || string.IsNullOrEmpty(sd.id))
                                {
                                    continue;
                                }
                                if (sd.id.StartsWith("#dia-", StringComparison.Ordinal))
                                {
                                    continue;
                                }
                                statMap[sd.id] = sd.val;
                            }
                            List<string> keys = new List<string>(statMap.Keys);
                            keys.Sort(StringComparer.Ordinal);
                            for (int i = 0; i < keys.Count; i++)
                            {
                                CanonicalSnapshot.StatEntry se = new CanonicalSnapshot.StatEntry();
                                se.Id = keys[i];
                                se.Value = statMap[keys[i]];
                                snap.Stats.Add(se);
                            }
                        }
                    }
                }
                catch
                {
                }

                // Canonical crew/face enumeration.
                try
                {
                    Manifest manifest = Manifest.it;
                    if (manifest != null)
                    {
                        List<string> crewIds = new List<string>();
                        foreach (Manifest.Crew crew in manifest.IterateCrews())
                        {
                            if (crew != null && !string.IsNullOrEmpty(crew.id))
                            {
                                crewIds.Add(crew.id);
                            }
                        }
                        crewIds.Sort(StringComparer.Ordinal);
                        for (int i = 0; i < crewIds.Count; i++)
                        {
                            string cid = crewIds[i];
                            SaveData.FaceDataRo f = save.faceRo[cid];
                            CanonicalSnapshot.FaceEntry fe = new CanonicalSnapshot.FaceEntry();
                            fe.Id = cid;
                            fe.NameId = NormalizeId(f != null ? f.nameId : null);
                            fe.FateId = NormalizeId(f != null ? f.fateId : null);
                            fe.MarkedCorrect = f != null && f.markedCorrect;
                            snap.Faces.Add(fe);
                        }
                    }
                }
                catch
                {
                }

                // Canonical moments & disasters enumeration.
                try
                {
                    Story story = Story.it;
                    if (story != null)
                    {
                        List<string> momentIds = new List<string>();
                        foreach (string mid in story.IterateAllMomentIds(false))
                        {
                            if (!string.IsNullOrEmpty(mid))
                            {
                                momentIds.Add(mid);
                            }
                        }
                        momentIds.Sort(StringComparer.Ordinal);
                        for (int i = 0; i < momentIds.Count; i++)
                        {
                            string mid = momentIds[i];
                            SaveData.MomentDataRo m = save.momentRo[mid];
                            CanonicalSnapshot.MomentEntry me = new CanonicalSnapshot.MomentEntry();
                            me.Id = mid;
                            me.VisitCount = m != null ? m.visitCount : 0;
                            me.Unlocked = m != null && m.unlocked;
                            me.RevealedGhosts = m != null && m.revealedGhosts;
                            me.RevealedPageInBook = m != null && m.revealedPageInBook;
                            snap.Moments.Add(me);
                        }

                        List<string> disasterIds = new List<string>();
                        int dCount = story.disasterCount;
                        for (int i = 0; i < dCount; i++)
                        {
                            Story.Disaster d = story.GetDisaster(i);
                            if (d != null && !string.IsNullOrEmpty(d.id))
                            {
                                disasterIds.Add(d.id);
                            }
                        }
                        disasterIds.Sort(StringComparer.Ordinal);
                        for (int i = 0; i < disasterIds.Count; i++)
                        {
                            string did = disasterIds[i];
                            SaveData.DisasterDataRo dd = save.disasterRo[did];
                            CanonicalSnapshot.DisasterEntry de = new CanonicalSnapshot.DisasterEntry();
                            de.Id = did;
                            de.RevealedChartInBook = dd != null && dd.revealedChartInBook;
                            de.RevealedDisappearancesInBook = dd != null && dd.revealedDisappearancesInBook;
                            snap.Disasters.Add(de);
                        }
                    }
                }
                catch
                {
                }
            }

            // Tracked props on Ship scene.
            if (snap.ActiveScene == "Ship")
            {
                try
                {
                    Player p = Player.instance;
                    if (p != null && p.hand != null && p.hand.allPropsInLevel != null)
                    {
                        List<CanonicalSnapshot.PropEntry> props = new List<CanonicalSnapshot.PropEntry>();
                        for (int i = 0; i < p.hand.allPropsInLevel.Count; i++)
                        {
                            Prop prop = p.hand.allPropsInLevel[i];
                            if (prop == null || prop.gameObject == null)
                            {
                                continue;
                            }
                            string key = GetPropKey(prop);
                            string boolParam = (prop.useInfo != null && prop.useInfo.boolParameterName != null)
                                ? prop.useInfo.boolParameterName
                                : string.Empty;
                            Animator anim = prop.animator != null ? prop.animator : prop.GetComponentInChildren<Animator>(true);
                            bool boolVal = false;
                            bool activeAndReady = prop.gameObject.activeInHierarchy && anim != null && anim.isActiveAndEnabled;
                            if (activeAndReady && !string.IsNullOrEmpty(boolParam))
                            {
                                try
                                {
                                    boolVal = anim.GetBool(boolParam);
                                }
                                catch
                                {
                                }
                            }
                            bool usedVal = GetPropUsed(prop);
                            if (!activeAndReady)
                            {
                                bool syncedBool;
                                bool syncedUsed;
                                if (WorldSync.TryGetSyncedPropState(key, out syncedBool, out syncedUsed))
                                {
                                    boolVal = syncedBool;
                                    usedVal = syncedUsed;
                                }
                            }
                            CanonicalSnapshot.PropEntry pe = new CanonicalSnapshot.PropEntry();
                            pe.ObjectPath = key;
                            pe.BoolParam = boolParam;
                            pe.BoolValue = boolVal;
                            pe.Used = usedVal;
                            props.Add(pe);
                        }
                        props.Sort(delegate(CanonicalSnapshot.PropEntry a, CanonicalSnapshot.PropEntry b)
                        {
                            int cmp = string.Compare(a.ObjectPath, b.ObjectPath, StringComparison.Ordinal);
                            if (cmp != 0) return cmp;
                            cmp = string.Compare(a.BoolParam, b.BoolParam, StringComparison.Ordinal);
                            if (cmp != 0) return cmp;
                            cmp = a.BoolValue.CompareTo(b.BoolValue);
                            if (cmp != 0) return cmp;
                            return a.Used.CompareTo(b.Used);
                        });
                        snap.Props = props;
                    }
                }
                catch
                {
                }
            }

            snap.ComputeHashes();
            return snap;
        }

        public static void ApplyToGame(CanonicalSnapshot snap, bool protectLockedFates)
        {
            if (snap == null)
            {
                return;
            }

            using (ApplyGuard.Enter())
            {
                SaveData save = SaveData.it;
                if (save == null)
                {
                    return;
                }

                SaveData.GeneralData gen = save.general;
                if (gen != null)
                {
                    gen.era = snap.Era;
                    gen.officePawReady = snap.OfficePawReady;
                    gen.officePackageReady = snap.OfficePackageReady;
                    gen.officeHaveRevealedBook = snap.OfficeHaveRevealedBook;
                    gen.officeEndedOnce = snap.OfficeEndedOnce;
                    gen.bookBookmarkedCrewId = snap.BookmarkCrewId ?? string.Empty;

                    // Keep lastVisitedMomentId aligned so GhostReveal & watch dial agree across peers.
                    if (!string.IsNullOrEmpty(snap.LastVisitedMomentId))
                    {
                        gen.lastVisitedMomentId = snap.LastVisitedMomentId;
                    }

                    // Suppress automatic Logbook tutorials (players can still click '?' anytime).
                    SuppressAutoTutorials(gen);

                    // If Host is aboard the Ship (not in the rowboat) and Guest lacks a valid on-deck
                    // spot (e.g. fresh save or joined inside a memory), seed Guest's exploring spot so
                    // returning to Ship lands on deck right away instead of the initial rowboat.
                    if (!SessionManager.IsHost
                        && string.Equals(snap.ActiveScene, "Ship", StringComparison.Ordinal)
                        && snap.ExploringSpotValid
                        && snap.ExploringSpotFootPos.y > -1.0f
                        && (!gen.exploringPlayerSpotValid || gen.exploringPlayerSpotFootPos.y < -1.0f))
                    {
                        gen.exploringPlayerSpotValid = true;
                        gen.exploringPlayerSpotFootPos = snap.ExploringSpotFootPos;
                        gen.exploringPlayerSpotLook = snap.ExploringSpotLook;
                    }
                }

                // Apply inventory in place.
                SaveData.Data rawData = GetRawSaveData(save);
                if (rawData != null && rawData.inventory != null)
                {
                    rawData.inventory.Clear();
                    for (int i = 0; i < snap.Inventory.Count; i++)
                    {
                        string item = snap.Inventory[i];
                        if (!string.IsNullOrEmpty(item) && !rawData.inventory.Contains(item))
                        {
                            rawData.inventory.Add(item);
                        }
                    }
                }

                if (gen != null && snap.Inventory != null && snap.Inventory.Contains("watch"))
                {
                    gen.bookVisitedLastPage = true;
                }

                // Apply stats (excluding local #dia-*).
                for (int i = 0; i < snap.Stats.Count; i++)
                {
                    CanonicalSnapshot.StatEntry se = snap.Stats[i];
                    if (!string.IsNullOrEmpty(se.Id) && !se.Id.StartsWith("#dia-", StringComparison.Ordinal))
                    {
                        save.SetStat(se.Id, se.Value);
                    }
                }

                // Apply moments in place.
                for (int i = 0; i < snap.Moments.Count; i++)
                {
                    CanonicalSnapshot.MomentEntry me = snap.Moments[i];
                    if (string.IsNullOrEmpty(me.Id)) continue;
                    SaveData.MomentData m = save.moment[me.Id];
                    if (m != null)
                    {
                        m.visitCount = me.VisitCount;
                        m.unlocked = me.Unlocked;
                        m.revealedGhosts = me.RevealedGhosts;
                        m.revealedPageInBook = me.RevealedPageInBook;
                    }
                }

                // Apply disasters in place.
                for (int i = 0; i < snap.Disasters.Count; i++)
                {
                    CanonicalSnapshot.DisasterEntry de = snap.Disasters[i];
                    if (string.IsNullOrEmpty(de.Id)) continue;
                    SaveData.DisasterData d = save.disaster[de.Id];
                    if (d != null)
                    {
                        d.revealedChartInBook = de.RevealedChartInBook;
                        d.revealedDisappearancesInBook = de.RevealedDisappearancesInBook;
                    }
                }

                // Apply faces in place (preserving FateEditor.faceData references).
                for (int i = 0; i < snap.Faces.Count; i++)
                {
                    CanonicalSnapshot.FaceEntry fe = snap.Faces[i];
                    if (string.IsNullOrEmpty(fe.Id)) continue;
                    SaveData.FaceData local = save.face[fe.Id];
                    if (local == null) continue;
                    if (protectLockedFates && local.markedCorrect && !fe.MarkedCorrect)
                    {
                        continue;
                    }
                    local.nameId = NormalizeId(fe.NameId);
                    local.fateId = NormalizeId(fe.FateId);
                    local.markedCorrect = fe.MarkedCorrect;
                }

                try
                {
                    save.UpdateZoneCompletion(Story.Zone.Ship);
                    save.UpdateZoneCompletion(Story.Zone.Office);
                }
                catch
                {
                }
            }
        }

        public static byte[] WriteSnapshotBytes(CanonicalSnapshot snap)
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter bw = new BinaryWriter(ms, Encoding.UTF8))
            {
                WriteSnapshot(bw, snap);
                bw.Flush();
                return ms.ToArray();
            }
        }

        public static CanonicalSnapshot ReadSnapshotBytes(byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                return null;
            }
            using (MemoryStream ms = new MemoryStream(data))
            using (BinaryReader br = new BinaryReader(ms, Encoding.UTF8))
            {
                return ReadSnapshot(br);
            }
        }

        public static void WriteSnapshot(BinaryWriter bw, CanonicalSnapshot snap)
        {
            if (snap == null)
            {
                bw.Write(false);
                return;
            }
            bw.Write(true);
            bw.Write(snap.ActiveScene ?? string.Empty);
            bw.Write(snap.Era);
            byte officeFlags = 0;
            if (snap.OfficePawReady) officeFlags |= 1;
            if (snap.OfficePackageReady) officeFlags |= 2;
            if (snap.OfficeHaveRevealedBook) officeFlags |= 4;
            if (snap.OfficeEndedOnce) officeFlags |= 8;
            bw.Write(officeFlags);
            bw.Write(snap.BookmarkCrewId ?? string.Empty);

            bw.Write((ushort)snap.Inventory.Count);
            for (int i = 0; i < snap.Inventory.Count; i++) bw.Write(snap.Inventory[i] ?? string.Empty);

            bw.Write((ushort)snap.Stats.Count);
            for (int i = 0; i < snap.Stats.Count; i++)
            {
                bw.Write(snap.Stats[i].Id ?? string.Empty);
                bw.Write(snap.Stats[i].Value);
            }

            bw.Write((ushort)snap.Moments.Count);
            for (int i = 0; i < snap.Moments.Count; i++)
            {
                CanonicalSnapshot.MomentEntry m = snap.Moments[i];
                bw.Write(m.Id ?? string.Empty);
                bw.Write(m.VisitCount);
                byte bits = 0;
                if (m.Unlocked) bits |= 1;
                if (m.RevealedGhosts) bits |= 2;
                if (m.RevealedPageInBook) bits |= 4;
                bw.Write(bits);
            }

            bw.Write((ushort)snap.Disasters.Count);
            for (int i = 0; i < snap.Disasters.Count; i++)
            {
                CanonicalSnapshot.DisasterEntry d = snap.Disasters[i];
                bw.Write(d.Id ?? string.Empty);
                byte bits = 0;
                if (d.RevealedChartInBook) bits |= 1;
                if (d.RevealedDisappearancesInBook) bits |= 2;
                bw.Write(bits);
            }

            bw.Write((ushort)snap.Faces.Count);
            for (int i = 0; i < snap.Faces.Count; i++)
            {
                CanonicalSnapshot.FaceEntry f = snap.Faces[i];
                bw.Write(f.Id ?? string.Empty);
                bw.Write(NormalizeId(f.NameId));
                bw.Write(NormalizeId(f.FateId));
                bw.Write(f.MarkedCorrect);
            }

            bw.Write((ushort)snap.Props.Count);
            for (int i = 0; i < snap.Props.Count; i++)
            {
                CanonicalSnapshot.PropEntry p = snap.Props[i];
                bw.Write(p.ObjectPath ?? string.Empty);
                bw.Write(p.BoolParam ?? string.Empty);
                byte bits = 0;
                if (p.BoolValue) bits |= 1;
                if (p.Used) bits |= 2;
                bw.Write(bits);
            }

            // Optional trailing navigation context (non-hashed; tolerated if absent on older peers).
            bw.Write(snap.LastVisitedMomentId ?? string.Empty);
            bw.Write(snap.ExploringSpotValid);
            if (snap.ExploringSpotValid)
            {
                bw.Write(snap.ExploringSpotFootPos.x);
                bw.Write(snap.ExploringSpotFootPos.y);
                bw.Write(snap.ExploringSpotFootPos.z);
                bw.Write(snap.ExploringSpotLook.x);
                bw.Write(snap.ExploringSpotLook.y);
                bw.Write(snap.ExploringSpotLook.z);
                bw.Write(snap.ExploringSpotLook.w);
            }
        }

        public static CanonicalSnapshot ReadSnapshot(BinaryReader br)
        {
            if (!br.ReadBoolean())
            {
                return null;
            }
            CanonicalSnapshot snap = new CanonicalSnapshot();
            snap.ActiveScene = br.ReadString();
            snap.Era = br.ReadInt32();
            byte officeFlags = br.ReadByte();
            snap.OfficePawReady = (officeFlags & 1) != 0;
            snap.OfficePackageReady = (officeFlags & 2) != 0;
            snap.OfficeHaveRevealedBook = (officeFlags & 4) != 0;
            snap.OfficeEndedOnce = (officeFlags & 8) != 0;
            snap.BookmarkCrewId = br.ReadString();

            int invCount = br.ReadUInt16();
            for (int i = 0; i < invCount; i++) snap.Inventory.Add(br.ReadString());

            int statCount = br.ReadUInt16();
            for (int i = 0; i < statCount; i++)
            {
                CanonicalSnapshot.StatEntry se = new CanonicalSnapshot.StatEntry();
                se.Id = br.ReadString();
                se.Value = br.ReadInt32();
                snap.Stats.Add(se);
            }

            int momCount = br.ReadUInt16();
            for (int i = 0; i < momCount; i++)
            {
                CanonicalSnapshot.MomentEntry m = new CanonicalSnapshot.MomentEntry();
                m.Id = br.ReadString();
                m.VisitCount = br.ReadInt32();
                byte bits = br.ReadByte();
                m.Unlocked = (bits & 1) != 0;
                m.RevealedGhosts = (bits & 2) != 0;
                m.RevealedPageInBook = (bits & 4) != 0;
                snap.Moments.Add(m);
            }

            int disCount = br.ReadUInt16();
            for (int i = 0; i < disCount; i++)
            {
                CanonicalSnapshot.DisasterEntry d = new CanonicalSnapshot.DisasterEntry();
                d.Id = br.ReadString();
                byte bits = br.ReadByte();
                d.RevealedChartInBook = (bits & 1) != 0;
                d.RevealedDisappearancesInBook = (bits & 2) != 0;
                snap.Disasters.Add(d);
            }

            int faceCount = br.ReadUInt16();
            for (int i = 0; i < faceCount; i++)
            {
                CanonicalSnapshot.FaceEntry f = new CanonicalSnapshot.FaceEntry();
                f.Id = br.ReadString();
                f.NameId = NormalizeId(br.ReadString());
                f.FateId = NormalizeId(br.ReadString());
                f.MarkedCorrect = br.ReadBoolean();
                snap.Faces.Add(f);
            }

            int propCount = br.ReadUInt16();
            for (int i = 0; i < propCount; i++)
            {
                CanonicalSnapshot.PropEntry p = new CanonicalSnapshot.PropEntry();
                p.ObjectPath = br.ReadString();
                p.BoolParam = br.ReadString();
                byte bits = br.ReadByte();
                p.BoolValue = (bits & 1) != 0;
                p.Used = (bits & 2) != 0;
                snap.Props.Add(p);
            }

            if (br.BaseStream.Position < br.BaseStream.Length)
            {
                snap.LastVisitedMomentId = br.ReadString();
            }
            if (br.BaseStream.Position < br.BaseStream.Length)
            {
                snap.ExploringSpotValid = br.ReadBoolean();
                if (snap.ExploringSpotValid && (br.BaseStream.Length - br.BaseStream.Position) >= 28)
                {
                    snap.ExploringSpotFootPos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    snap.ExploringSpotLook = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                }
                else
                {
                    snap.ExploringSpotValid = false;
                }
            }

            snap.ComputeHashes();
            return snap;
        }

        public static void SuppressAutoTutorials(SaveData.GeneralData gen)
        {
            if (gen == null)
            {
                return;
            }
            gen.helpedBookUsage = true;
            gen.helpedBookFaceBlur = true;
            gen.helpedBookFaceClear = true;
            gen.helpedBookFatesCheck = true;
            gen.helpedBookDifficulty = true;
            gen.helpedBookBookmarks = true;
            gen.helpedZoomBook = true;
            gen.helpedWatchBook = true;
        }

        internal static string SerializeWorldJson(CanonicalSnapshot s)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{\"era\":").Append(s.Era);
            sb.Append(",\"officePaw\":").Append(s.OfficePawReady ? "true" : "false");
            sb.Append(",\"officePkg\":").Append(s.OfficePackageReady ? "true" : "false");
            sb.Append(",\"officeBook\":").Append(s.OfficeHaveRevealedBook ? "true" : "false");
            sb.Append(",\"officeEnd\":").Append(s.OfficeEndedOnce ? "true" : "false");
            sb.Append(",\"inv\":[");
            for (int i = 0; i < s.Inventory.Count; i++)
            {
                if (i > 0) sb.Append(',');
                AppendJsonString(sb, s.Inventory[i]);
            }
            sb.Append("],\"stats\":[");
            for (int i = 0; i < s.Stats.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('[');
                AppendJsonString(sb, s.Stats[i].Id);
                sb.Append(',').Append(s.Stats[i].Value).Append(']');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        internal static string SerializeFatesJson(CanonicalSnapshot s)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append('[');
            for (int i = 0; i < s.Faces.Count; i++)
            {
                if (i > 0) sb.Append(',');
                CanonicalSnapshot.FaceEntry f = s.Faces[i];
                sb.Append('[');
                AppendJsonString(sb, f.Id);
                sb.Append(',');
                AppendJsonString(sb, NormalizeId(f.NameId));
                sb.Append(',');
                AppendJsonString(sb, NormalizeId(f.FateId));
                sb.Append(',').Append(f.MarkedCorrect ? "1" : "0").Append(']');
            }
            sb.Append(']');
            return sb.ToString();
        }

        internal static string SerializeMemoriesJson(CanonicalSnapshot s)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{\"moments\":[");
            for (int i = 0; i < s.Moments.Count; i++)
            {
                if (i > 0) sb.Append(',');
                CanonicalSnapshot.MomentEntry m = s.Moments[i];
                sb.Append('[');
                AppendJsonString(sb, m.Id);
                sb.Append(',').Append(m.VisitCount);
                sb.Append(',').Append(m.Unlocked ? "1" : "0");
                sb.Append(',').Append(m.RevealedGhosts ? "1" : "0");
                sb.Append(',').Append(m.RevealedPageInBook ? "1" : "0").Append(']');
            }
            sb.Append("],\"disasters\":[");
            for (int i = 0; i < s.Disasters.Count; i++)
            {
                if (i > 0) sb.Append(',');
                CanonicalSnapshot.DisasterEntry d = s.Disasters[i];
                sb.Append('[');
                AppendJsonString(sb, d.Id);
                sb.Append(',').Append(d.RevealedChartInBook ? "1" : "0");
                sb.Append(',').Append(d.RevealedDisappearancesInBook ? "1" : "0").Append(']');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        internal static string SerializeBookJson(CanonicalSnapshot s)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{\"fates\":");
            sb.Append(SerializeFatesJson(s));
            sb.Append(",\"disasters\":[");
            for (int i = 0; i < s.Disasters.Count; i++)
            {
                if (i > 0) sb.Append(',');
                CanonicalSnapshot.DisasterEntry d = s.Disasters[i];
                sb.Append('[');
                AppendJsonString(sb, d.Id);
                sb.Append(',').Append(d.RevealedChartInBook ? "1" : "0");
                sb.Append(',').Append(d.RevealedDisappearancesInBook ? "1" : "0").Append(']');
            }
            sb.Append("],\"pages\":[");
            for (int i = 0; i < s.Moments.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(s.Moments[i].RevealedPageInBook ? "1" : "0");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        internal static string SerializePropsJson(CanonicalSnapshot s)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append('[');
            for (int i = 0; i < s.Props.Count; i++)
            {
                if (i > 0) sb.Append(',');
                CanonicalSnapshot.PropEntry p = s.Props[i];
                sb.Append('[');
                AppendJsonString(sb, p.ObjectPath);
                sb.Append(',');
                AppendJsonString(sb, p.BoolParam);
                sb.Append(',').Append(p.BoolValue ? "1" : "0");
                sb.Append(',').Append(p.Used ? "1" : "0").Append(']');
            }
            sb.Append(']');
            return sb.ToString();
        }

        private static void AppendJsonString(StringBuilder sb, string s)
        {
            sb.Append('"');
            if (!string.IsNullOrEmpty(s))
            {
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    if (c == '\\') sb.Append("\\\\");
                    else if (c == '"') sb.Append("\\\"");
                    else if (c == '\n') sb.Append("\\n");
                    else if (c == '\r') sb.Append("\\r");
                    else if (c == '\t') sb.Append("\\t");
                    else sb.Append(c);
                }
            }
            sb.Append('"');
        }

        public static string ComputeSha256(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text ?? string.Empty);
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    sb.Append(hash[i].ToString("x2"));
                }
                return sb.ToString();
            }
        }

        private static SaveData.Data GetRawSaveData(SaveData save)
        {
            if (!_saveDataFieldResolved)
            {
                _saveDataField = typeof(SaveData).GetField("data", BindingFlags.Instance | BindingFlags.NonPublic);
                _saveDataFieldResolved = true;
            }
            if (_saveDataField == null)
            {
                return null;
            }
            return _saveDataField.GetValue(save) as SaveData.Data;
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
            object val = _propUsedField.GetValue(prop);
            return val is bool && (bool)val;
        }
    }
}
