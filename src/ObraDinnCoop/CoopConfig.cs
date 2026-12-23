using System;
using System.Collections.Generic;
using System.IO;

namespace ObraDinnCoop
{
    public static class CoopConfig
    {
        public const string PluginGuid = "com.obra-dinn-coop.mod";
        public const string PluginName = "Obra Dinn Co-op";
        public const string PluginVersion = "0.2.0";
        public const string ExpectedGameVersion = "1.2.122";
        public const byte ProtocolVersion = 1;
        public const string DefaultNick = "Inspector";

        public static int BridgePort { get; private set; }
        public static string SaveDir { get; private set; }
        public static int AutoHostPort { get; private set; }
        public static string AutoJoinHost { get; private set; }
        public static int AutoJoinPort { get; private set; }
        public static string Nick { get; private set; }
        /// <summary>--coop-steam=0|1; null when not given.</summary>
        public static bool? SteamOverride { get; private set; }
        public static bool UncapFrameRate = true;
        public static int DefaultWidth = 2560;
        public static int DefaultHeight = 1440;
        public static int ResWidth { get; private set; }
        public static int ResHeight { get; private set; }

        private static readonly HashSet<string> _mutants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static bool HasResOverride
        {
            get { return ResWidth > 0 && ResHeight > 0; }
        }

        public static bool HasSaveIsolation
        {
            get { return !string.IsNullOrEmpty(SaveDir); }
        }

        public static bool IsTestMode
        {
            get { return HasSaveIsolation || BridgePort > 0; }
        }

        public static void LoadFromCommandLine()
        {
            Reset();
            string[] args;
            try
            {
                args = Environment.GetCommandLineArgs();
            }
            catch
            {
                args = new string[0];
            }

            if (args == null)
            {
                return;
            }

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.IsNullOrEmpty(arg))
                {
                    continue;
                }

                string val;
                if (TryGetArgValue(arg, "--coop-bridge-port=", out val))
                {
                    int p;
                    if (int.TryParse(val, out p) && p > 0 && p <= 65535)
                    {
                        BridgePort = p;
                    }
                }
                else if (TryGetArgValue(arg, "--coop-save-dir=", out val))
                {
                    if (!string.IsNullOrEmpty(val))
                    {
                        try
                        {
                            SaveDir = Path.GetFullPath(val);
                        }
                        catch
                        {
                            SaveDir = val;
                        }
                    }
                }
                else if (TryGetArgValue(arg, "--coop-autohost=", out val))
                {
                    int p;
                    if (int.TryParse(val, out p) && p > 0 && p <= 65535)
                    {
                        AutoHostPort = p;
                    }
                }
                else if (TryGetArgValue(arg, "--coop-autojoin=", out val))
                {
                    string h;
                    int p;
                    if (TryParseHostPort(val, out h, out p))
                    {
                        AutoJoinHost = h;
                        AutoJoinPort = p;
                    }
                }
                else if (TryGetArgValue(arg, "--coop-nick=", out val))
                {
                    if (!string.IsNullOrEmpty(val))
                    {
                        Nick = val.Trim();
                    }
                }
                else if (TryGetArgValue(arg, "--coop-steam=", out val))
                {
                    SteamOverride = val == "1";
                }
                else if (TryGetArgValue(arg, "--coop-res=", out val))
                {
                    int w, h;
                    if (TryParseResolution(val, out w, out h))
                    {
                        ResWidth = w;
                        ResHeight = h;
                    }
                }
                else if (TryGetArgValue(arg, "--coop-mutant=", out val))
                {
                    if (!string.IsNullOrEmpty(val))
                    {
                        string[] parts = val.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                        for (int j = 0; j < parts.Length; j++)
                        {
                            _mutants.Add(parts[j].Trim());
                        }
                    }
                }
            }

            if (string.IsNullOrEmpty(Nick))
            {
                Nick = DefaultNick;
            }
        }

        public static void Reset()
        {
            BridgePort = 0;
            SaveDir = string.Empty;
            AutoHostPort = 0;
            AutoJoinHost = string.Empty;
            AutoJoinPort = 0;
            Nick = DefaultNick;
            SteamOverride = null;
            ResWidth = 0;
            ResHeight = 0;
            _mutants.Clear();
        }

        public static bool HasMutant(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }
            return _mutants.Contains(name);
        }

        public static string[] GetMutants()
        {
            string[] arr = new string[_mutants.Count];
            _mutants.CopyTo(arr);
            Array.Sort(arr, StringComparer.OrdinalIgnoreCase);
            return arr;
        }

        public static void SetNick(string nick)
        {
            if (!string.IsNullOrEmpty(nick))
            {
                Nick = nick.Trim();
            }
        }

        private static bool TryGetArgValue(string arg, string prefix, out string value)
        {
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                value = arg.Substring(prefix.Length).Trim();
                if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
                {
                    value = value.Substring(1, value.Length - 2);
                }
                return true;
            }
            value = null;
            return false;
        }

        public static bool TryParseHostPort(string input, out string host, out int port)
        {
            host = null;
            port = 0;
            if (string.IsNullOrEmpty(input))
            {
                return false;
            }

            int idx = input.LastIndexOf(':');
            if (idx <= 0 || idx >= input.Length - 1)
            {
                return false;
            }

            string h = input.Substring(0, idx).Trim();
            string pStr = input.Substring(idx + 1).Trim();
            int p;
            if (!int.TryParse(pStr, out p) || p <= 0 || p > 65535)
            {
                return false;
            }

            host = h;
            port = p;
            return true;
        }

        private static bool TryParseResolution(string input, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (string.IsNullOrEmpty(input))
            {
                return false;
            }

            int idx = input.IndexOf('x');
            if (idx < 0)
            {
                idx = input.IndexOf('X');
            }
            if (idx <= 0 || idx >= input.Length - 1)
            {
                return false;
            }

            int w, h;
            if (!int.TryParse(input.Substring(0, idx), out w) || !int.TryParse(input.Substring(idx + 1), out h))
            {
                return false;
            }
            if (w < 320 || h < 200 || w > 7680 || h > 4320)
            {
                return false;
            }

            width = w;
            height = h;
            return true;
        }
    }
}
