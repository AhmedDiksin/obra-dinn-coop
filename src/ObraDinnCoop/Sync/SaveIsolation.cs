using System;
using System.IO;
using HarmonyLib;
using UnityEngine;

namespace ObraDinnCoop.Sync
{
    public static class SaveIsolation
    {
        public static bool IsGuestConnected;

        public static void Initialize()
        {
            if (CoopConfig.HasSaveIsolation)
            {
                try
                {
                    if (!Directory.Exists(CoopConfig.SaveDir))
                    {
                        Directory.CreateDirectory(CoopConfig.SaveDir);
                    }
                    Plugin.LogInfo("SaveIsolation redirecting saves to: " + CoopConfig.SaveDir);
                }
                catch (Exception ex)
                {
                    Plugin.LogWarning("SaveIsolation failed to create save dir: " + ex.Message);
                }
            }
        }

        public static string GetEffectiveSaveRoot()
        {
            if (CoopConfig.HasSaveIsolation)
            {
                return CoopConfig.SaveDir;
            }
            if (IsGuestConnected)
            {
                return Path.Combine(Application.persistentDataPath, "CoopSession");
            }
            return null;
        }

        [HarmonyPatch(typeof(SaveData), "GetFilepath", new Type[] { typeof(string), typeof(string) })]
        private static class PatchSaveDataGetFilepath
        {
            private static bool Prefix(string id, string subDir, ref string __result)
            {
                string root = GetEffectiveSaveRoot();
                if (string.IsNullOrEmpty(root))
                {
                    return true;
                }

                string dir = root;
                if (!string.IsNullOrEmpty(subDir))
                {
                    dir = Path.Combine(dir, subDir);
                }

                try
                {
                    if (!Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                }
                catch (Exception ex)
                {
                    Plugin.LogWarning("SaveIsolation Directory.CreateDirectory failed: " + ex.Message);
                }

                __result = Path.Combine(dir, "ObraDinnSave-" + id + ".txt");
                return false;
            }
        }

        [HarmonyPatch(typeof(Settings), "Save")]
        private static class PatchSettingsSave
        {
            private static bool Prefix()
            {
                if (CoopConfig.HasSaveIsolation)
                {
                    return false;
                }
                return true;
            }
        }

        [HarmonyPatch(typeof(Settings), "Load")]
        private static class PatchSettingsLoad
        {
            private static bool Prefix()
            {
                if (CoopConfig.HasSaveIsolation)
                {
                    if (string.IsNullOrEmpty(Settings.activeSaveId))
                    {
                        Settings.activeSaveId = "P1";
                    }
                    return false;
                }
                return true;
            }
        }

        [HarmonyPatch(typeof(Game), "SaveActive", new Type[] { typeof(Game.SaveMilestone) })]
        private static class PatchGameSaveActive
        {
            private static bool Prefix(Game.SaveMilestone milestone)
            {
                if (IsGuestConnected)
                {
                    return false;
                }
                return true;
            }
        }

        [HarmonyPatch(typeof(Awards), "Give", new Type[] { typeof(Awards.Id) })]
        private static class PatchAwardsGive
        {
            private static bool Prefix(Awards.Id id)
            {
                if (CoopConfig.HasSaveIsolation)
                {
                    return false;
                }
                return true;
            }
        }
    }
}
