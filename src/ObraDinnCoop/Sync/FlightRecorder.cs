using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ObraDinnCoop.Bridge;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace ObraDinnCoop.Sync
{
    public static class FlightRecorder
    {
        private static readonly object _lock = new object();
        private static readonly List<Dictionary<string, object>> _ring = new List<Dictionary<string, object>>();
        private const int MaxRingSize = 500;
        private static string _logPath;
        private static string _role = "solo";
        private static int _seq;

        public static string LogPath
        {
            get { return _logPath; }
        }

        public static void Initialize(string role)
        {
            lock (_lock)
            {
                _role = string.IsNullOrEmpty(role) ? "solo" : role;
                string dir;
                if (CoopConfig.HasSaveIsolation)
                {
                    try
                    {
                        DirectoryInfo parent = Directory.GetParent(CoopConfig.SaveDir);
                        dir = parent != null ? Path.Combine(parent.FullName, "logs") : Path.Combine(CoopConfig.SaveDir, "logs");
                    }
                    catch
                    {
                        dir = Path.Combine(CoopConfig.SaveDir, "logs");
                    }
                }
                else
                {
                    try
                    {
                        dir = Path.Combine(BepInEx.Paths.BepInExRootPath, "logs");
                    }
                    catch
                    {
                        dir = Path.Combine(Application.persistentDataPath, "CoopLogs");
                    }
                }

                try
                {
                    if (!Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                    _logPath = Path.Combine(dir, "flight.jsonl");
                }
                catch
                {
                    _logPath = null;
                }
            }

            Record("plugin.init", null);
        }

        public static void SetRole(string role)
        {
            lock (_lock)
            {
                if (!string.IsNullOrEmpty(role))
                {
                    _role = role;
                }
            }
        }

        public static void Record(string evt, object data)
        {
            string sceneName = string.Empty;
            try
            {
                Scene active = SceneManager.GetActiveScene();
                if (active.IsValid())
                {
                    sceneName = active.name;
                }
            }
            catch
            {
            }

            Dictionary<string, object> entry = new Dictionary<string, object>();
            string line;
            lock (_lock)
            {
                _seq++;
                entry["seq"] = _seq;
                entry["ts"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                entry["role"] = _role;
                entry["scene"] = sceneName;
                entry["event"] = evt ?? string.Empty;
                entry["data"] = data;

                _ring.Add(entry);
                if (_ring.Count > MaxRingSize)
                {
                    _ring.RemoveAt(0);
                }

                line = global::ObraDinnCoop.Bridge.SimpleJson.Serialize(entry);
                if (!string.IsNullOrEmpty(_logPath))
                {
                    try
                    {
                        File.AppendAllText(_logPath, line + "\n", Encoding.UTF8);
                    }
                    catch
                    {
                    }
                }
            }
        }

        public static List<object> GetEvents(int sinceSeq, int limit)
        {
            List<object> result = new List<object>();
            lock (_lock)
            {
                int count = _ring.Count;
                int start = 0;
                if (sinceSeq <= 0 && limit > 0 && count > limit)
                {
                    start = count - limit;
                }

                for (int i = start; i < count; i++)
                {
                    Dictionary<string, object> e = _ring[i];
                    object seqObj;
                    int seq = 0;
                    if (e.TryGetValue("seq", out seqObj) && seqObj is int)
                    {
                        seq = (int)seqObj;
                    }
                    if (seq > sinceSeq)
                    {
                        result.Add(e);
                        if (limit > 0 && result.Count >= limit)
                        {
                            break;
                        }
                    }
                }
            }
            return result;
        }
    }
}
