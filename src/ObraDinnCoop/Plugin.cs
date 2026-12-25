using System;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using ObraDinnCoop.Bridge;
using ObraDinnCoop.Net;
using ObraDinnCoop.Steam;
using ObraDinnCoop.Sync;
using ObraDinnCoop.UI;
using UnityEngine;

namespace ObraDinnCoop
{
    [BepInPlugin(CoopConfig.PluginGuid, CoopConfig.PluginName, CoopConfig.PluginVersion)]
    public class Plugin : BaseUnityPlugin
    {
        public static Plugin Instance { get; private set; }
        public static ManualLogSource Log { get; private set; }
        public static Harmony HarmonyInstance { get; private set; }
        public static CoopRunner Runner { get; private set; }

        public static event Action OnLateInitialize;
        public static event Action OnUpdateTick;
        public static event Action OnShutdown;

        private bool _shutDown;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            Application.runInBackground = true;
            CoopConfig.LoadFromCommandLine();

            LogInfo(string.Format(
                "Initializing {0} v{1} (nick={2}, bridgePort={3}, saveDir={4}, res={5}x{6}, mutants={7})",
                CoopConfig.PluginName,
                CoopConfig.PluginVersion,
                CoopConfig.Nick,
                CoopConfig.BridgePort,
                CoopConfig.HasSaveIsolation ? CoopConfig.SaveDir : "<none>",
                CoopConfig.ResWidth,
                CoopConfig.ResHeight,
                CoopConfig.GetMutants().Length > 0 ? string.Join(",", CoopConfig.GetMutants()) : "<none>"));

            HarmonyInstance = new Harmony(CoopConfig.PluginGuid);
            PatchModule(typeof(SaveIsolation), "SaveIsolation");
            PatchModule(typeof(FocusAndInput), "FocusAndInput");

            SaveIsolation.Initialize();
            CoopConfig.UncapFrameRate = Config.Bind("Graphics", "UncapFrameRate", true,
                "Uncap frame rate (overrides the game's default 60 FPS cap for high-refresh monitors). Explicit -30fps/-60fps/-syncfps/-freefps launch flags still take priority.").Value;
            CoopConfig.DefaultWidth = Config.Bind("Graphics", "DefaultWidth", 2560,
                "Default output width in pixels (clamped to monitor max resolution if smaller). Set to 0 to use the game's default.").Value;
            CoopConfig.DefaultHeight = Config.Bind("Graphics", "DefaultHeight", 1440,
                "Default output height in pixels (clamped to monitor max resolution if smaller). Set to 0 to use the game's default.").Value;
            FocusAndInput.Initialize();
            FlightRecorder.Initialize(CoopConfig.AutoHostPort > 0 ? "host" : (CoopConfig.AutoJoinPort > 0 ? "client" : "solo"));
            SessionManager.Initialize();
            // Test instances stay off Steam unless asked, so automated runs never touch the real account.
            bool steamEnabled = Config.Bind("Steam", "Enabled", true,
                "Connect to Steam (as AppID 480 \"Spacewar\") for lobbies, invites and relayed play. Set to false to use direct IP only.").Value;
            SteamService.Initialize(CoopConfig.SteamOverride ?? (steamEnabled && !CoopConfig.IsTestMode));

            if (CoopConfig.BridgePort > 0)
            {
                CoopBridgeServer.Start(CoopConfig.BridgePort);
            }

            PlayerSync.Initialize();
            WorldSync.Initialize();
            BookSync.Initialize();
            MemorySync.Initialize();
            CoopNativeMenu.Initialize();
            CoopOverlayUI.Initialize();

            GameObject runnerGo = new GameObject("ObraDinnCoopRunner");
            UnityEngine.Object.DontDestroyOnLoad(runnerGo);
            Runner = runnerGo.AddComponent<CoopRunner>();

            if (OnLateInitialize != null)
            {
                try
                {
                    OnLateInitialize();
                }
                catch (Exception ex)
                {
                    LogError("OnLateInitialize failed: " + ex);
                }
            }

            LogInfo("Initialization complete.");
        }

        public static void PatchModule(Type moduleType, string label)
        {
            if (HarmonyInstance == null || moduleType == null)
            {
                return;
            }
            try
            {
                Type[] nested = moduleType.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic);
                int patched = 0;
                for (int i = 0; i < nested.Length; i++)
                {
                    Type t = nested[i];
                    object[] attrs = t.GetCustomAttributes(typeof(HarmonyPatch), false);
                    if (attrs != null && attrs.Length > 0)
                    {
                        try
                        {
                            HarmonyInstance.CreateClassProcessor(t).Patch();
                            patched++;
                        }
                        catch (Exception ex)
                        {
                            LogError("Harmony patch failed for " + label + "." + t.Name + ": " + ex);
                        }
                    }
                }
                LogInfo("Harmony module '" + label + "' applied " + patched + " patch class(es).");
            }
            catch (Exception ex)
            {
                LogError("Harmony module '" + label + "' failed: " + ex);
            }
        }

        internal static void PumpFrame()
        {
            try
            {
                SteamService.Tick();
            }
            catch (Exception ex)
            {
                LogError("SteamService.Tick failed: " + ex);
            }

            try
            {
                SessionManager.Tick();
            }
            catch (Exception ex)
            {
                LogError("SessionManager.Tick failed: " + ex);
            }

            try
            {
                CoopBridgeServer.PumpMainThread(4);
            }
            catch (Exception ex)
            {
                LogError("CoopBridgeServer.PumpMainThread failed: " + ex);
            }

            try
            {
                FocusAndInput.Tick();
            }
            catch (Exception ex)
            {
                LogError("FocusAndInput.Tick failed: " + ex);
            }

            try
            {
                PlayerSync.Tick();
            }
            catch (Exception ex)
            {
                LogError("PlayerSync.Tick failed: " + ex);
            }

            try
            {
                WorldSync.Tick();
            }
            catch (Exception ex)
            {
                LogError("WorldSync.Tick failed: " + ex);
            }

            try
            {
                BookSync.Tick();
            }
            catch (Exception ex)
            {
                LogError("BookSync.Tick failed: " + ex);
            }

            try
            {
                MemorySync.Tick();
            }
            catch (Exception ex)
            {
                LogError("MemorySync.Tick failed: " + ex);
            }

            try
            {
                CoopNativeMenu.Tick();
            }
            catch (Exception ex)
            {
                LogError("CoopNativeMenu.Tick failed: " + ex);
            }

            try
            {
                CoopOverlayUI.Tick();
            }
            catch (Exception ex)
            {
                LogError("CoopOverlayUI.Tick failed: " + ex);
            }

            if (OnUpdateTick != null)
            {
                try
                {
                    OnUpdateTick();
                }
                catch (Exception ex)
                {
                    LogError("OnUpdateTick failed: " + ex);
                }
            }
        }

        internal static void ShutdownAll()
        {
            if (Instance != null)
            {
                if (Instance._shutDown) return;
                Instance._shutDown = true;
            }

            if (OnShutdown != null)
            {
                try
                {
                    OnShutdown();
                }
                catch (Exception ex)
                {
                    LogError("OnShutdown failed: " + ex);
                }
            }

            try
            {
                BookFocusOverlay.Shutdown();
            }
            catch
            {
            }

            try
            {
                CoopOverlayUI.Shutdown();
            }
            catch
            {
            }

            try
            {
                CoopNativeMenu.Shutdown();
            }
            catch
            {
            }

            try
            {
                MemorySync.Shutdown();
            }
            catch
            {
            }

            try
            {
                BookSync.Shutdown();
            }
            catch
            {
            }

            try
            {
                WorldSync.Shutdown();
            }
            catch
            {
            }

            try
            {
                PlayerSync.Shutdown();
            }
            catch
            {
            }

            try
            {
                CoopBridgeServer.Stop();
            }
            catch
            {
            }

            try
            {
                SessionManager.Disconnect();
            }
            catch
            {
            }

            try
            {
                SteamService.Shutdown();
            }
            catch
            {
            }
        }

        public static void LogInfo(string msg)
        {
            if (Log != null) Log.LogInfo(msg);
        }

        public static void LogWarning(string msg)
        {
            if (Log != null) Log.LogWarning(msg);
        }

        public static void LogError(string msg)
        {
            if (Log != null) Log.LogError(msg);
        }

        private void OnDestroy()
        {
            ShutdownAll();
        }

        private void OnApplicationQuit()
        {
            ShutdownAll();
        }
    }

    public sealed class CoopRunner : MonoBehaviour
    {
        private float _lastRealtime;

        private void Awake()
        {
            _lastRealtime = Time.realtimeSinceStartup;
        }

        private void Update()
        {
            // Driven strictly on unscaled real time (Time.realtimeSinceStartup), never Time.deltaTime.
            float now = Time.realtimeSinceStartup;
            if (now >= _lastRealtime)
            {
                _lastRealtime = now;
            }
            Plugin.PumpFrame();
        }

        private void LateUpdate()
        {
            try
            {
                BookFocusOverlay.LateTick();
            }
            catch (Exception ex)
            {
                Plugin.LogError("BookFocusOverlay.LateTick failed: " + ex);
            }
        }

        private void OnGUI()
        {
            try
            {
                CoopOverlayUI.OnGUI();
            }
            catch (Exception ex)
            {
                Plugin.LogError("CoopOverlayUI.OnGUI failed: " + ex);
            }
        }

        private void OnDestroy()
        {
            Plugin.ShutdownAll();
        }

        private void OnApplicationQuit()
        {
            Plugin.ShutdownAll();
        }
    }
}
