using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using ObraDinnCoop.Net;
using ObraDinnCoop.Steam;
using ObraDinnCoop.Sync;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace ObraDinnCoop.Bridge
{
    public static class CoopBridgeServer
    {
        private const int ServerTimeoutMs = 15000;

        private sealed class PendingRequest
        {
            public object Id;
            public string Method;
            public Dictionary<string, object> Params;
            public ManualResetEvent Done = new ManualResetEvent(false);
            public bool Ok;
            public object Result;
            public string Error;
            public bool AsyncDeferred;
        }

        private static readonly object _handlerLock = new object();
        private static readonly Dictionary<string, Func<Dictionary<string, object>, object>> _handlers =
            new Dictionary<string, Func<Dictionary<string, object>, object>>(StringComparer.OrdinalIgnoreCase);

        private static readonly object _queueLock = new object();
        private static readonly Queue<PendingRequest> _queue = new Queue<PendingRequest>();

        private static TcpListener _listener;
        private static Thread _acceptThread;
        private static volatile bool _running;
        private static int _port;

        private static readonly Stopwatch _frameClock = Stopwatch.StartNew();
        private static long _lastFrameTicks;
        private static volatile string _cachedScene = string.Empty;
        private static volatile string _cachedMode = string.Empty;
        private static Texture2D _captureTex;
        private static int _captureTexW;
        private static int _captureTexH;

        public static bool IsRunning
        {
            get { return _running; }
        }

        public static int Port
        {
            get { return _port; }
        }

        public static void Register(string method, Func<Dictionary<string, object>, object> handler)
        {
            if (string.IsNullOrEmpty(method) || handler == null)
            {
                return;
            }
            lock (_handlerLock)
            {
                _handlers[method] = handler;
            }
        }

        public static void Start(int port)
        {
            if (port <= 0)
            {
                return;
            }
            Stop();
            RegisterBuiltins();

            _port = port;
            _lastFrameTicks = _frameClock.ElapsedTicks;

            try
            {
                _listener = new TcpListener(IPAddress.Loopback, port);
                _listener.Start(8);
                _running = true;
                _acceptThread = new Thread(AcceptLoop);
                _acceptThread.IsBackground = true;
                _acceptThread.Name = "ObraDinnCoop-BridgeAccept";
                _acceptThread.Start();
                Plugin.LogInfo("CoopBridgeServer listening on 127.0.0.1:" + port);
            }
            catch (Exception ex)
            {
                _running = false;
                Plugin.LogError("CoopBridgeServer failed to start on port " + port + ": " + ex);
            }
        }

        public static void Stop()
        {
            _running = false;
            TcpListener listener = _listener;
            _listener = null;
            if (listener != null)
            {
                try
                {
                    listener.Stop();
                }
                catch
                {
                }
            }

            lock (_queueLock)
            {
                while (_queue.Count > 0)
                {
                    PendingRequest req = _queue.Dequeue();
                    req.Ok = false;
                    req.Error = "Bridge shutting down";
                    req.Done.Set();
                }
            }

            Thread t = _acceptThread;
            _acceptThread = null;
            if (t != null && t.IsAlive && Thread.CurrentThread != t)
            {
                try
                {
                    t.Join(250);
                }
                catch
                {
                }
            }

            if (_captureTex != null)
            {
                try { UnityEngine.Object.Destroy(_captureTex); } catch { }
                _captureTex = null;
                _captureTexW = 0;
                _captureTexH = 0;
            }
        }

        public static void PumpMainThread(int maxPerFrame)
        {
            _lastFrameTicks = _frameClock.ElapsedTicks;
            try
            {
                Scene active = SceneManager.GetActiveScene();
                _cachedScene = active.IsValid() ? (active.name ?? string.Empty) : string.Empty;
            }
            catch
            {
            }
            try
            {
                _cachedMode = Game.instance != null ? Game.instance.mode.ToString() : "Title";
            }
            catch
            {
                _cachedMode = "Unknown";
            }

            int processed = 0;
            while (processed < maxPerFrame)
            {
                PendingRequest req = null;
                lock (_queueLock)
                {
                    if (_queue.Count > 0)
                    {
                        req = _queue.Dequeue();
                    }
                }
                if (req == null)
                {
                    break;
                }
                processed++;
                ExecuteOnMainThread(req);
            }
        }

        private static void ExecuteOnMainThread(PendingRequest req)
        {
            try
            {
                if (string.Equals(req.Method, "screenshot", StringComparison.OrdinalIgnoreCase))
                {
                    if (Plugin.Runner != null)
                    {
                        req.AsyncDeferred = true;
                        Plugin.Runner.StartCoroutine(CaptureScreenshotCoroutine(req));
                        return;
                    }
                    throw new InvalidOperationException("CoopRunner not initialized");
                }

                Func<Dictionary<string, object>, object> handler;
                lock (_handlerLock)
                {
                    _handlers.TryGetValue(req.Method, out handler);
                }
                if (handler == null)
                {
                    req.Ok = false;
                    req.Error = "Unknown method: " + req.Method;
                }
                else
                {
                    req.Result = handler(req.Params ?? new Dictionary<string, object>());
                    req.Ok = true;
                }
            }
            catch (Exception ex)
            {
                req.Ok = false;
                req.Error = ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                if (!req.AsyncDeferred)
                {
                    req.Done.Set();
                }
            }
        }

        private static IEnumerator CaptureScreenshotCoroutine(PendingRequest req)
        {
            string formatParam = SimpleJson.GetString(req.Params, "format", string.Empty);
            string outPath = SimpleJson.GetString(req.Params, "path", string.Empty);
            bool useJpg = string.Equals(formatParam, "jpg", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(formatParam, "jpeg", StringComparison.OrdinalIgnoreCase);

            if (string.IsNullOrEmpty(outPath))
            {
                outPath = Path.Combine(Path.GetTempPath(), useJpg ? "obradinn_shot.jpg" : "obradinn_shot.png");
            }
            else
            {
                try { outPath = Path.GetFullPath(outPath); } catch { }
                if (!useJpg && (outPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                outPath.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)))
                {
                    useJpg = true;
                }
            }

            int quality = SimpleJson.GetInt(req.Params, "quality", 85);
            if (quality < 1) quality = 1;
            if (quality > 100) quality = 100;

            try
            {
                string dir = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
            }
            catch (Exception ex)
            {
                req.Ok = false;
                req.Error = "Failed to create screenshot directory: " + ex.Message;
                req.Done.Set();
                yield break;
            }

            Stopwatch sw = Stopwatch.StartNew();
            yield return new WaitForEndOfFrame();

            bool captured = false;
            int width = 0;
            int height = 0;
            string readErr = string.Empty;

            try
            {
                width = Screen.width;
                height = Screen.height;
                if (width > 0 && height > 0)
                {
                    if (_captureTex == null || _captureTexW != width || _captureTexH != height)
                    {
                        if (_captureTex != null)
                        {
                            UnityEngine.Object.Destroy(_captureTex);
                        }
                        _captureTex = new Texture2D(width, height, TextureFormat.RGB24, false);
                        _captureTex.hideFlags = HideFlags.HideAndDontSave;
                        _captureTexW = width;
                        _captureTexH = height;
                    }
                    _captureTex.ReadPixels(new Rect(0f, 0f, width, height), 0, 0, false);
                    _captureTex.Apply(false, false);
                    byte[] encoded = useJpg ? _captureTex.EncodeToJPG(quality) : _captureTex.EncodeToPNG();
                    if (encoded != null && encoded.Length > 100)
                    {
                        File.WriteAllBytes(outPath, encoded);
                        captured = true;
                    }
                }
            }
            catch (Exception ex)
            {
                readErr = ex.Message;
            }

            if (!captured)
            {
                bool fallbackStarted = false;
                try
                {
                    if (File.Exists(outPath))
                    {
                        File.Delete(outPath);
                    }
                    ScreenCapture.CaptureScreenshot(outPath);
                    fallbackStarted = true;
                }
                catch (Exception ex)
                {
                    readErr = readErr + " | ScreenCapture: " + ex.Message;
                }

                if (fallbackStarted)
                {
                    float deadline = Time.realtimeSinceStartup + 3.0f;
                    while (Time.realtimeSinceStartup < deadline)
                    {
                        try
                        {
                            if (File.Exists(outPath))
                            {
                                FileInfo fi = new FileInfo(outPath);
                                if (fi.Length > 100)
                                {
                                    captured = true;
                                    break;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            readErr = readErr + " | ScreenCapturePoll: " + ex.Message;
                            break;
                        }
                        yield return null;
                    }
                }
            }

            sw.Stop();
            if (captured && File.Exists(outPath))
            {
                FileInfo fi = new FileInfo(outPath);
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["path"] = outPath;
                res["bytes"] = fi.Length;
                res["width"] = width;
                res["height"] = height;
                res["format"] = useJpg ? "jpg" : "png";
                res["elapsedMs"] = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
                req.Result = res;
                req.Ok = true;
            }
            else
            {
                req.Ok = false;
                req.Error = "Screenshot capture failed: " + readErr;
            }

            req.Done.Set();
        }

        private static void AcceptLoop()
        {
            while (_running)
            {
                TcpListener listener = _listener;
                if (listener == null)
                {
                    break;
                }
                try
                {
                    TcpClient client = listener.AcceptTcpClient();
                    Thread worker = new Thread(ClientLoop);
                    worker.IsBackground = true;
                    worker.Name = "ObraDinnCoop-BridgeClient";
                    worker.Start(client);
                }
                catch (SocketException)
                {
                    if (!_running) break;
                    Thread.Sleep(10);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    if (!_running) break;
                    Thread.Sleep(10);
                }
            }
        }

        private static void ClientLoop(object state)
        {
            TcpClient client = (TcpClient)state;
            try
            {
                client.NoDelay = true;
                using (NetworkStream stream = client.GetStream())
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false)))
                {
                    writer.AutoFlush = true;
                    string line;
                    while (_running && (line = reader.ReadLine()) != null)
                    {
                        if (string.IsNullOrEmpty(line.Trim()))
                        {
                            continue;
                        }
                        string response = HandleRawLine(line);
                        writer.WriteLine(response);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                try { client.Close(); } catch { }
            }
        }

        private static string HandleRawLine(string line)
        {
            object id = null;
            string method = null;
            Dictionary<string, object> p = null;

            try
            {
                object parsed = SimpleJson.Parse(line);
                Dictionary<string, object> root = parsed as Dictionary<string, object>;
                if (root == null)
                {
                    return MakeError(null, "Request must be a JSON object");
                }
                root.TryGetValue("id", out id);
                method = SimpleJson.GetString(root, "method", string.Empty);
                object paramsObj;
                if (root.TryGetValue("params", out paramsObj))
                {
                    p = paramsObj as Dictionary<string, object>;
                }
            }
            catch (Exception ex)
            {
                return MakeError(id, "Invalid JSON: " + ex.Message);
            }

            if (string.IsNullOrEmpty(method))
            {
                return MakeError(id, "Missing method");
            }

            // Answer ping directly on transport thread so we can detect main-thread stalls.
            if (string.Equals(method, "ping", StringComparison.OrdinalIgnoreCase))
            {
                double msSinceLastFrame = (double)(_frameClock.ElapsedTicks - _lastFrameTicks) * 1000.0 / Stopwatch.Frequency;
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["pong"] = true;
                res["msSinceLastFrame"] = Math.Round(msSinceLastFrame, 2);
                res["mainThreadAlive"] = msSinceLastFrame < 5000.0;
                res["scene"] = _cachedScene;
                res["mode"] = _cachedMode;
                return MakeOk(id, res);
            }

            PendingRequest req = new PendingRequest
            {
                Id = id,
                Method = method,
                Params = p
            };

            lock (_queueLock)
            {
                _queue.Enqueue(req);
            }

            if (!req.Done.WaitOne(ServerTimeoutMs))
            {
                return MakeError(id, "Timeout waiting for main thread executing '" + method + "'");
            }

            if (req.Ok)
            {
                return MakeOk(id, req.Result);
            }
            return MakeError(id, req.Error ?? "Unknown error");
        }

        private static string MakeOk(object id, object result)
        {
            Dictionary<string, object> resp = new Dictionary<string, object>();
            resp["id"] = id;
            resp["ok"] = true;
            resp["result"] = result;
            return SimpleJson.Serialize(resp);
        }

        private static string MakeError(object id, string error)
        {
            Dictionary<string, object> resp = new Dictionary<string, object>();
            resp["id"] = id;
            resp["ok"] = false;
            resp["error"] = error;
            return SimpleJson.Serialize(resp);
        }

        private static void RegisterBuiltins()
        {
            Register("version", delegate(Dictionary<string, object> p)
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["pluginGuid"] = CoopConfig.PluginGuid;
                d["pluginVersion"] = CoopConfig.PluginVersion;
                d["protocolVersion"] = (int)CoopConfig.ProtocolVersion;
                d["unityVersion"] = Application.unityVersion;
                d["gameVersion"] = CoopConfig.ExpectedGameVersion;
                d["nick"] = CoopConfig.Nick;
                d["bridgePort"] = _port;
                d["saveDir"] = CoopConfig.SaveDir;
                d["mutants"] = CoopConfig.GetMutants();
                return d;
            });

            Register("state", delegate(Dictionary<string, object> p)
            {
                CanonicalSnapshot snap = CanonicalState.Capture();
                Dictionary<string, object> d = snap.ToDictionary();
                d["coop"] = SessionManager.GetStatusDictionary();
                d["mode"] = _cachedMode;
                d["screenW"] = Screen.width;
                d["screenH"] = Screen.height;
                d["timeScale"] = Time.timeScale;
                d["bookOpen"] = BookSync.IsBookOpen();
                try
                {
                    d["bookVisitedLastPage"] = SaveData.it != null && SaveData.it.generalRo != null && SaveData.it.generalRo.bookVisitedLastPage;
                }
                catch
                {
                    d["bookVisitedLastPage"] = false;
                }
                bool examinerActive = false;
                string examiningFaceId = string.Empty;
                try
                {
                    if (Game.instance != null && Game.instance.playSceneRoot != null &&
                        Game.instance.playSceneRoot.oneBit != null &&
                        Game.instance.playSceneRoot.oneBit.linedSettings != null)
                    {
                        examinerActive = Game.instance.playSceneRoot.oneBit.linedSettings.examine;
                    }
                    if (Book.bootRequest != null && !string.IsNullOrEmpty(Book.bootRequest.examiningFaceId))
                    {
                        examiningFaceId = Book.bootRequest.examiningFaceId;
                    }
                }
                catch
                {
                }
                d["examinerActive"] = examinerActive;
                d["examiningFaceId"] = examiningFaceId;
                if (Player.instance != null)
                {
                    Vector3 fp = Player.instance.footPos;
                    Vector3 euler = Player.instance.look.eulerAngles;
                    Dictionary<string, object> pd = new Dictionary<string, object>();
                    pd["x"] = Math.Round(fp.x, 4);
                    pd["y"] = Math.Round(fp.y, 4);
                    pd["z"] = Math.Round(fp.z, 4);
                    pd["yaw"] = Math.Round(euler.y, 3);
                    pd["pitch"] = Math.Round(euler.x, 3);
                    d["player"] = pd;
                    bool zoomActive = false;
                    float fovT = 1f;
                    try
                    {
                        if (Player.instance.mainCamera != null)
                        {
                            fovT = Player.cameraFovT;
                            zoomActive = fovT < 0.85f;
                        }
                    }
                    catch
                    {
                    }
                    d["zoomActive"] = zoomActive;
                    d["cameraFovT"] = Math.Round(fovT, 3);
                }
                else
                {
                    d["player"] = null;
                    d["zoomActive"] = false;
                    d["cameraFovT"] = 1.0;
                }
                return d;
            });

            Register("events", delegate(Dictionary<string, object> p)
            {
                int sinceSeq = SimpleJson.GetInt(p, "sinceSeq", 0);
                int limit = SimpleJson.GetInt(p, "limit", 100);
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["events"] = FlightRecorder.GetEvents(sinceSeq, limit);
                d["chat"] = SessionManager.GetChatHistory();
                return d;
            });

            Register("coop.host", delegate(Dictionary<string, object> p)
            {
                int port = SimpleJson.GetInt(p, "port", 27777);
                string nick = SimpleJson.GetString(p, "nick", null);
                if (!string.IsNullOrEmpty(nick)) CoopConfig.SetNick(nick);
                SessionManager.Host(port);
                return SessionManager.GetStatusDictionary();
            });

            Register("coop.join", delegate(Dictionary<string, object> p)
            {
                string host = SimpleJson.GetString(p, "host", "127.0.0.1");
                int port = SimpleJson.GetInt(p, "port", 27777);
                string nick = SimpleJson.GetString(p, "nick", null);
                if (!string.IsNullOrEmpty(nick)) CoopConfig.SetNick(nick);
                SessionManager.Join(host, port);
                return SessionManager.GetStatusDictionary();
            });

            Register("coop.steamStatus", delegate(Dictionary<string, object> p)
            {
                return SteamService.GetStatusDictionary();
            });

            Register("coop.steamHost", delegate(Dictionary<string, object> p)
            {
                SessionManager.HostSteam();
                return SessionManager.GetStatusDictionary();
            });

            Register("coop.steamJoin", delegate(Dictionary<string, object> p)
            {
                ulong lobby;
                if (!SteamService.TryParseLobbyId(SimpleJson.GetString(p, "lobby", string.Empty), out lobby))
                {
                    throw new ArgumentException("lobby must be a Steam lobby id string");
                }
                SessionManager.JoinSteam(lobby);
                return SessionManager.GetStatusDictionary();
            });

            Register("coop.steamInvite", delegate(Dictionary<string, object> p)
            {
                SteamService.InviteFriend(ulong.Parse(SimpleJson.GetString(p, "friend", "0")));
                return SteamService.GetStatusDictionary();
            });

            Register("coop.steamAcceptInvite", delegate(Dictionary<string, object> p)
            {
                SteamService.AcceptInvite();
                return SessionManager.GetStatusDictionary();
            });

            Register("coop.disconnect", delegate(Dictionary<string, object> p)
            {
                SessionManager.Disconnect();
                return SessionManager.GetStatusDictionary();
            });

            Register("coop.status", delegate(Dictionary<string, object> p)
            {
                return SessionManager.GetStatusDictionary();
            });

            Register("coop.chat", delegate(Dictionary<string, object> p)
            {
                string text = SimpleJson.GetString(p, "text", string.Empty);
                SessionManager.SendChat(text);
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["sent"] = !string.IsNullOrEmpty(text);
                d["text"] = text;
                return d;
            });

            Register("coop.requestResync", delegate(Dictionary<string, object> p)
            {
                SessionManager.RequestResync();
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["requested"] = true;
                return d;
            });

            Register("menu.startNewGame", delegate(Dictionary<string, object> p)
            {
                bool skipIntro = SimpleJson.GetBool(p, "skipIntro", true);
                string slot = SimpleJson.GetString(p, "slot", "P1");
                Settings.activeSaveId = slot;
                SaveData.it.Reset();
                if (skipIntro)
                {
                    Game.LoadStartingShip();
                }
                else
                {
                    Game.LoadIntro();
                }
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["slot"] = slot;
                d["skipIntro"] = skipIntro;
                return d;
            });

            Register("menu.continue", delegate(Dictionary<string, object> p)
            {
                string slot = SimpleJson.GetString(p, "slot", "P1");
                Settings.activeSaveId = slot;
                bool canLoad = SaveData.CanLoad(slot);
                if (canLoad)
                {
                    Game.LoadSave(slot);
                }
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["slot"] = slot;
                d["loaded"] = canLoad;
                return d;
            });

            Register("player.listInteractables", delegate(Dictionary<string, object> p)
            {
                bool includeInactive = SimpleJson.GetBool(p, "includeInactive", false);
                List<object> props = new List<object>();
                List<object> corpses = new List<object>();
                List<object> pickups = new List<object>();
                List<object> watchBoxes = new List<object>();
                Player pl = Player.instance;
                if (pl != null)
                {
                    Vector3 foot = pl.footPos;
                    if (pl.hand != null && pl.hand.allPropsInLevel != null)
                    {
                        for (int i = 0; i < pl.hand.allPropsInLevel.Count; i++)
                        {
                            Prop prop = pl.hand.allPropsInLevel[i];
                            if (prop == null) continue;
                            if (!includeInactive && !prop.isActiveAndEnabled) continue;
                            Vector3 pos = prop.grip != null ? prop.grip.position : prop.transform.position;
                            Dictionary<string, object> item = new Dictionary<string, object>();
                            item["name"] = prop.name;
                            item["path"] = Util.GetObjectPath(prop.gameObject);
                            item["canUse"] = prop.canUse;
                            item["active"] = prop.isActiveAndEnabled;
                            item["distance"] = Math.Round(Vector3.Distance(foot, pos), 3);
                            item["x"] = Math.Round(pos.x, 3);
                            item["y"] = Math.Round(pos.y, 3);
                            item["z"] = Math.Round(pos.z, 3);
                            props.Add(item);
                        }
                    }

                    if (includeInactive)
                    {
                        PropPickup[] foundPickups = Resources.FindObjectsOfTypeAll<PropPickup>();
                        if (foundPickups != null)
                        {
                            for (int i = 0; i < foundPickups.Length; i++)
                            {
                                PropPickup pp = foundPickups[i];
                                if (pp == null || pp.gameObject == null || !pp.gameObject.scene.IsValid()) continue;
                                Vector3 pos = pp.transform.position;
                                Dictionary<string, object> item = new Dictionary<string, object>();
                                item["inventoryId"] = pp.inventoryId ?? string.Empty;
                                item["takenAnimState"] = pp.takenAnimState ?? string.Empty;
                                item["path"] = Util.GetObjectPath(pp.gameObject);
                                item["active"] = pp.gameObject.activeInHierarchy;
                                item["x"] = Math.Round(pos.x, 3);
                                item["y"] = Math.Round(pos.y, 3);
                                item["z"] = Math.Round(pos.z, 3);
                                pickups.Add(item);
                            }
                        }

                        WatchBox[] foundBoxes = Resources.FindObjectsOfTypeAll<WatchBox>();
                        if (foundBoxes != null)
                        {
                            for (int i = 0; i < foundBoxes.Length; i++)
                            {
                                WatchBox wb = foundBoxes[i];
                                if (wb == null || wb.gameObject == null || !wb.gameObject.scene.IsValid()) continue;
                                Vector3 pos = wb.transform.position;
                                Dictionary<string, object> item = new Dictionary<string, object>();
                                item["name"] = wb.name;
                                item["path"] = Util.GetObjectPath(wb.gameObject);
                                item["active"] = wb.gameObject.activeInHierarchy;
                                item["x"] = Math.Round(pos.x, 3);
                                item["y"] = Math.Round(pos.y, 3);
                                item["z"] = Math.Round(pos.z, 3);
                                watchBoxes.Add(item);
                            }
                        }
                    }

                    if (pl.watchHand != null && pl.watchHand.corpseBoxFinder != null && pl.watchHand.corpseBoxFinder.allCorpseBoxesInLevel != null)
                    {
                        List<CorpseBox> boxes = pl.watchHand.corpseBoxFinder.allCorpseBoxesInLevel;
                        for (int i = 0; i < boxes.Count; i++)
                        {
                            CorpseBox cb = boxes[i];
                            if (cb == null || (!includeInactive && !cb.gameObject.activeInHierarchy)) continue;
                            Vector3 c = cb.worldBounds.center;
                            Dictionary<string, object> item = new Dictionary<string, object>();
                            item["visitMomentId"] = cb.visitMomentId;
                            item["canVisit"] = cb.canVisit;
                            item["alreadyUnlocked"] = cb.alreadyUnlocked;
                            item["alreadyVisited"] = cb.alreadyVisited;
                            item["inceptive"] = cb.inceptive;
                            item["active"] = cb.gameObject.activeInHierarchy;
                            item["distance"] = Math.Round(Vector3.Distance(foot, c), 3);
                            item["x"] = Math.Round(c.x, 3);
                            item["y"] = Math.Round(c.y, 3);
                            item["z"] = Math.Round(c.z, 3);
                            corpses.Add(item);
                        }
                    }
                }

                Dictionary<string, object> res = new Dictionary<string, object>();
                res["props"] = props;
                res["corpses"] = corpses;
                if (includeInactive)
                {
                    res["pickups"] = pickups;
                    res["watchBoxes"] = watchBoxes;
                }
                return res;
            });

            Register("player.warpTo", delegate(Dictionary<string, object> p)
            {
                Player pl = Player.instance;
                if (pl == null) throw new InvalidOperationException("No active Player");
                float x = SimpleJson.GetFloat(p, "x", pl.footPos.x);
                float y = SimpleJson.GetFloat(p, "y", pl.footPos.y);
                float z = SimpleJson.GetFloat(p, "z", pl.footPos.z);
                pl.footPos = new Vector3(x, y, z);
                // WalkwayPhysical.WarpTo only updates rigid/pos until LateUpdate; refresh slaveTransform immediately.
                if (pl.motor != null && pl.motor.physical != null)
                {
                    WalkwayPhysical phys = pl.motor.physical;
                    float targetY = y;
                    if (phys.walkway != null)
                    {
                        Walkway.Sample sample = phys.walkway.GetSample(phys.pos);
                        if (sample.valid)
                        {
                            phys.latestFloorHit = sample.ToWalkwayFloorHit();
                            targetY = sample.worldY;
                        }
                    }
                    pl.transform.position = new Vector3(x, targetY + 0.5f * pl.motor.height, z);
                }
                Strider strider = pl.GetComponent<Strider>();
                if (strider != null) strider.SilenceForOneFrame();
                Vector3 fp = pl.footPos;
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["x"] = Math.Round(fp.x, 4);
                d["y"] = Math.Round(fp.y, 4);
                d["z"] = Math.Round(fp.z, 4);
                return d;
            });

            Register("player.moveTo", delegate(Dictionary<string, object> p)
            {
                Player pl = Player.instance;
                if (pl == null) throw new InvalidOperationException("No active Player");
                float x = SimpleJson.GetFloat(p, "x", pl.footPos.x);
                float y = SimpleJson.GetFloat(p, "y", pl.footPos.y);
                float z = SimpleJson.GetFloat(p, "z", pl.footPos.z);
                pl.MoveToFootPos(new Vector3(x, y, z));
                Vector3 fp = pl.footPos;
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["x"] = Math.Round(fp.x, 4);
                d["y"] = Math.Round(fp.y, 4);
                d["z"] = Math.Round(fp.z, 4);
                return d;
            });

            Register("player.lookAt", delegate(Dictionary<string, object> p)
            {
                Player pl = Player.instance;
                if (pl == null) throw new InvalidOperationException("No active Player");
                float x = SimpleJson.GetFloat(p, "x", 0f);
                float y = SimpleJson.GetFloat(p, "y", 0f);
                float z = SimpleJson.GetFloat(p, "z", 0f);
                Vector3 dir = new Vector3(x, y, z) - pl.eyePos;
                if (dir.sqrMagnitude > 0.0001f)
                {
                    pl.look = Quaternion.LookRotation(dir);
                }
                Vector3 euler = pl.look.eulerAngles;
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["yaw"] = Math.Round(euler.y, 3);
                d["pitch"] = Math.Round(euler.x, 3);
                return d;
            });

            Register("input.press", delegate(Dictionary<string, object> p)
            {
                int actionId = SimpleJson.GetInt(p, "actionId", -1);
                if (actionId < 0) throw new ArgumentException("Missing or invalid actionId");
                FocusAndInput.QueuePulse(actionId);
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["queued"] = actionId;
                return d;
            });

            Register("input.human", delegate(Dictionary<string, object> p)
            {
                if (CoopConfig.BridgePort <= 0)
                {
                    throw new InvalidOperationException("input.human requires CoopConfig.BridgePort > 0");
                }

                List<string> keys = null;
                object keysObj;
                if (p.TryGetValue("keys", out keysObj) && keysObj != null)
                {
                    List<object> rawList = keysObj as List<object>;
                    if (rawList != null)
                    {
                        keys = new List<string>(rawList.Count);
                        for (int i = 0; i < rawList.Count; i++)
                        {
                            if (rawList[i] != null)
                            {
                                keys.Add(rawList[i].ToString());
                            }
                        }
                    }
                }

                bool hasLook = p.ContainsKey("mouseDx") || p.ContainsKey("mouseDy");
                float mouseDx = SimpleJson.GetFloat(p, "mouseDx", 0f);
                float mouseDy = SimpleJson.GetFloat(p, "mouseDy", 0f);

                bool hasMove = p.ContainsKey("moveX") && p.ContainsKey("moveY");
                float moveX = SimpleJson.GetFloat(p, "moveX", 0f);
                float moveY = SimpleJson.GetFloat(p, "moveY", 0f);

                bool hasClick = p.ContainsKey("clickX") && p.ContainsKey("clickY");
                float clickX = SimpleJson.GetFloat(p, "clickX", 0f);
                float clickY = SimpleJson.GetFloat(p, "clickY", 0f);
                string button = SimpleJson.GetString(p, "button", "left");

                string typeText = SimpleJson.GetString(p, "typeText", null);
                int durationMs = SimpleJson.GetInt(p, "durationMs", 200);

                return FocusAndInput.QueueHumanInput(
                    keys,
                    hasLook, mouseDx, mouseDy,
                    hasMove, moveX, moveY,
                    hasClick, clickX, clickY, button,
                    typeText,
                    durationMs);
            });

            Register("input.clear", delegate(Dictionary<string, object> p)
            {
                FocusAndInput.ClearSyntheticInputs();
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["cleared"] = true;
                return d;
            });

            Register("save.flush", delegate(Dictionary<string, object> p)
            {
                if (SaveData.it == null) throw new InvalidOperationException("SaveData not initialized");
                string slot = SimpleJson.GetString(p, "slot", string.Empty);
                if (!string.IsNullOrEmpty(slot))
                {
                    Settings.activeSaveId = slot;
                }
                else if (string.IsNullOrEmpty(Settings.activeSaveId))
                {
                    Settings.activeSaveId = "P1";
                }
                if (Player.instance != null)
                {
                    Player.Spot spot = new Player.Spot();
                    Player.instance.FillSpot(spot);
                    if (!string.IsNullOrEmpty(_cachedScene) && _cachedScene.StartsWith("d0", StringComparison.OrdinalIgnoreCase))
                    {
                        SaveData.it.SetPlayerMomentSpot(_cachedScene, spot);
                    }
                    else if (string.Equals(_cachedScene, "Ship", StringComparison.OrdinalIgnoreCase))
                    {
                        SaveData.it.SetPlayerExploringSpot(spot);
                    }
                }
                Game.SaveActive(Game.SaveMilestone.Normal);
                string savePath = Path.Combine(CoopConfig.SaveDir, "ObraDinnSave-" + Settings.activeSaveId + ".txt");
                long bytes = File.Exists(savePath) ? new FileInfo(savePath).Length : 0L;
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["slot"] = Settings.activeSaveId;
                d["scene"] = _cachedScene;
                d["path"] = savePath;
                d["exists"] = bytes > 0L;
                d["bytes"] = bytes;
                return d;
            });

            Register("time.setScale", delegate(Dictionary<string, object> p)
            {
                float scale = SimpleJson.GetFloat(p, "scale", 1f);
                if (scale < 0f) scale = 0f;
                if (scale > 10f) scale = 10f;
                Time.timeScale = scale;
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["timeScale"] = Time.timeScale;
                return d;
            });
        }
    }
}
