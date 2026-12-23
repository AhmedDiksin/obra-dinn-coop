using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ObraDinnCoop.Steam
{
    /// <summary>
    /// Runtime-loaded binding for the flat Steamworks C API (SDK 1.64, 32-bit).
    ///
    /// The game ships a 2018 SDK 1.42 steam_api.dll that has no ISteamNetworkingMessages, so the mod
    /// loads its own copy by full path. That copy must keep a unique file name: Windows and Mono
    /// resolve a bare "steam_api" by base name, and the game's own Steamworks.NET must never bind to ours.
    /// </summary>
    internal static class SteamNative
    {
        public const string DllFileName = "steam_api_coop.dll";

        public const int CbLobbyInvite = 503;
        public const int CbLobbyEnter = 504;
        public const int CbLobbyDataUpdate = 505;
        public const int CbLobbyChatUpdate = 506;
        public const int CbLobbyCreated = 513;
        public const int CbGameLobbyJoinRequested = 333;
        public const int CbGameRichPresenceJoinRequested = 337;
        public const int CbSteamAPICallCompleted = 703;
        public const int CbMessagesSessionRequest = 1251;
        public const int CbMessagesSessionFailed = 1252;

        public const int LobbyTypeFriendsOnly = 1;
        public const int FriendFlagImmediate = 4;

        public const int SendUnreliableNoNagle = 1;
        public const int SendAutoRestartBrokenSession = 32;

        // SteamNetworkingMessage_t, 32-bit: void* data, int size, uint conn, SteamNetworkingIdentity peer (packed).
        private const int MsgDataOffset = 0;
        private const int MsgSizeOffset = 4;
        private const int MsgIdentityOffset = 12;
        private const int IdentitySize = 136;

        private const uint LoadWithAlteredSearchPath = 0x00000008;

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string path, IntPtr reserved, uint flags);

        [DllImport("kernel32", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetEnvironmentVariableW(string name, string value);

        // C++ bool returns are one byte, so they are declared as byte instead of relying on bool marshalling.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte FnByte();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnInt();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FnVoid();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr FnPtr();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnInitFlat(byte[] errMsg1024);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FnPipe(int pipe);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte FnNextCallback(int pipe, out CallbackMsg msg);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte FnCallResult(int pipe, ulong call, byte[] buf, int size, int callback, out byte failed);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte FnSelfByte(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint FnSelfUInt(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ulong FnSelfULong(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr FnSelfPtr(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FnSelfVoid(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnSelfIntInt(IntPtr self, int arg);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ulong FnSelfULongIntInt(IntPtr self, int a, int b);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ulong FnSelfULongULong(IntPtr self, ulong a);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FnSelfVoidULong(IntPtr self, ulong a);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte FnSelfByteULong(IntPtr self, ulong a);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnSelfIntULong(IntPtr self, ulong a);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr FnSelfPtrULong(IntPtr self, ulong a);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte FnSelfByteULongULong(IntPtr self, ulong a, ulong b);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ulong FnSelfULongULongInt(IntPtr self, ulong a, int b);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte FnSetLobbyData(IntPtr self, ulong lobby, byte[] key, byte[] value);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr FnGetLobbyData(IntPtr self, ulong lobby, byte[] key);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte FnSetRichPresence(IntPtr self, byte[] key, byte[] value);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte FnGetFriendGame(IntPtr self, ulong friend, byte[] info);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FnIdentitySet(byte[] identity, ulong id);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ulong FnIdentityGet(IntPtr identity);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnSendMessage(IntPtr self, byte[] identity, byte[] data, uint size, int flags, int channel);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnReceiveMessages(IntPtr self, int channel, [Out] IntPtr[] messages, int max);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte FnIdentityByte(IntPtr self, byte[] identity);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FnRelease(IntPtr message);

        [StructLayout(LayoutKind.Sequential)]
        internal struct CallbackMsg
        {
            public int User;
            public int Callback;
            public IntPtr Param;
            public int ParamSize;
        }

        private static IntPtr _module;

        private static FnByte _isSteamRunning;
        private static FnInitFlat _initFlat;
        private static FnVoid _shutdown;
        private static FnInt _getPipe;
        private static FnVoid _dispatchInit;
        private static FnPipe _dispatchRunFrame;
        private static FnNextCallback _dispatchNext;
        private static FnPipe _dispatchFree;
        private static FnCallResult _dispatchCallResult;

        private static FnPtr _getUser, _getFriends, _getMatchmaking, _getUtils, _getMessages, _getNetUtils;
        private static IntPtr _user, _friends, _matchmaking, _utils, _messages, _netUtils;

        private static FnSelfUInt _utilsGetAppId;
        private static FnSelfByte _utilsOverlayEnabled;
        private static FnSelfByte _userLoggedOn;
        private static FnSelfULong _userGetSteamId;
        private static FnSelfPtr _friendsPersonaName;
        private static FnSelfIntInt _friendsCount;
        private static FnSelfULongIntInt _friendsByIndex;
        private static FnSelfPtrULong _friendsName;
        private static FnSelfIntULong _friendsState;
        private static FnGetFriendGame _friendsGame;
        private static FnSetRichPresence _friendsSetPresence;
        private static FnSelfVoid _friendsClearPresence;
        private static FnSelfVoidULong _friendsInviteDialog;
        private static FnSelfULongIntInt _mmCreate;
        private static FnSelfULongULong _mmJoin;
        private static FnSelfVoidULong _mmLeave;
        private static FnSelfByteULongULong _mmInvite;
        private static FnSelfIntULong _mmMemberCount;
        private static FnSelfULongULongInt _mmMemberByIndex;
        private static FnSelfULongULong _mmOwner;
        private static FnSetLobbyData _mmSetData;
        private static FnGetLobbyData _mmGetData;
        private static FnSelfByteULong _mmRequestData;
        private static FnSelfVoid _netInitRelay;
        private static FnSendMessage _msgSend;
        private static FnReceiveMessages _msgReceive;
        private static FnIdentityByte _msgAccept;
        private static FnRelease _msgRelease;
        private static FnIdentitySet _identitySet;
        private static FnIdentityGet _identityGet;

        /// <summary>Loads the DLL and binds every export. Throws with a readable reason on failure.</summary>
        public static void Load(string dllPath)
        {
            if (_module != IntPtr.Zero)
            {
                return;
            }
            if (IntPtr.Size != 4)
            {
                throw new NotSupportedException("Steam support is only built for the 32-bit game");
            }
            if (!File.Exists(dllPath))
            {
                throw new FileNotFoundException(DllFileName + " is missing from the plugin folder");
            }
            IntPtr module = LoadLibraryExW(dllPath, IntPtr.Zero, LoadWithAlteredSearchPath);
            if (module == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            Bind(module, "SteamAPI_IsSteamRunning", out _isSteamRunning);
            Bind(module, "SteamAPI_InitFlat", out _initFlat);
            Bind(module, "SteamAPI_Shutdown", out _shutdown);
            Bind(module, "SteamAPI_GetHSteamPipe", out _getPipe);
            Bind(module, "SteamAPI_ManualDispatch_Init", out _dispatchInit);
            Bind(module, "SteamAPI_ManualDispatch_RunFrame", out _dispatchRunFrame);
            Bind(module, "SteamAPI_ManualDispatch_GetNextCallback", out _dispatchNext);
            Bind(module, "SteamAPI_ManualDispatch_FreeLastCallback", out _dispatchFree);
            Bind(module, "SteamAPI_ManualDispatch_GetAPICallResult", out _dispatchCallResult);

            Bind(module, "SteamAPI_SteamUser_v023", out _getUser);
            Bind(module, "SteamAPI_SteamFriends_v018", out _getFriends);
            Bind(module, "SteamAPI_SteamMatchmaking_v009", out _getMatchmaking);
            Bind(module, "SteamAPI_SteamUtils_v010", out _getUtils);
            Bind(module, "SteamAPI_SteamNetworkingMessages_SteamAPI_v002", out _getMessages);
            Bind(module, "SteamAPI_SteamNetworkingUtils_SteamAPI_v004", out _getNetUtils);

            Bind(module, "SteamAPI_ISteamUtils_GetAppID", out _utilsGetAppId);
            Bind(module, "SteamAPI_ISteamUtils_IsOverlayEnabled", out _utilsOverlayEnabled);
            Bind(module, "SteamAPI_ISteamUser_BLoggedOn", out _userLoggedOn);
            Bind(module, "SteamAPI_ISteamUser_GetSteamID", out _userGetSteamId);

            Bind(module, "SteamAPI_ISteamFriends_GetPersonaName", out _friendsPersonaName);
            Bind(module, "SteamAPI_ISteamFriends_GetFriendCount", out _friendsCount);
            Bind(module, "SteamAPI_ISteamFriends_GetFriendByIndex", out _friendsByIndex);
            Bind(module, "SteamAPI_ISteamFriends_GetFriendPersonaName", out _friendsName);
            Bind(module, "SteamAPI_ISteamFriends_GetFriendPersonaState", out _friendsState);
            Bind(module, "SteamAPI_ISteamFriends_GetFriendGamePlayed", out _friendsGame);
            Bind(module, "SteamAPI_ISteamFriends_SetRichPresence", out _friendsSetPresence);
            Bind(module, "SteamAPI_ISteamFriends_ClearRichPresence", out _friendsClearPresence);
            Bind(module, "SteamAPI_ISteamFriends_ActivateGameOverlayInviteDialog", out _friendsInviteDialog);

            Bind(module, "SteamAPI_ISteamMatchmaking_CreateLobby", out _mmCreate);
            Bind(module, "SteamAPI_ISteamMatchmaking_JoinLobby", out _mmJoin);
            Bind(module, "SteamAPI_ISteamMatchmaking_LeaveLobby", out _mmLeave);
            Bind(module, "SteamAPI_ISteamMatchmaking_InviteUserToLobby", out _mmInvite);
            Bind(module, "SteamAPI_ISteamMatchmaking_GetNumLobbyMembers", out _mmMemberCount);
            Bind(module, "SteamAPI_ISteamMatchmaking_GetLobbyMemberByIndex", out _mmMemberByIndex);
            Bind(module, "SteamAPI_ISteamMatchmaking_GetLobbyOwner", out _mmOwner);
            Bind(module, "SteamAPI_ISteamMatchmaking_SetLobbyData", out _mmSetData);
            Bind(module, "SteamAPI_ISteamMatchmaking_GetLobbyData", out _mmGetData);
            Bind(module, "SteamAPI_ISteamMatchmaking_RequestLobbyData", out _mmRequestData);

            Bind(module, "SteamAPI_ISteamNetworkingUtils_InitRelayNetworkAccess", out _netInitRelay);
            Bind(module, "SteamAPI_ISteamNetworkingMessages_SendMessageToUser", out _msgSend);
            Bind(module, "SteamAPI_ISteamNetworkingMessages_ReceiveMessagesOnChannel", out _msgReceive);
            Bind(module, "SteamAPI_ISteamNetworkingMessages_AcceptSessionWithUser", out _msgAccept);
            Bind(module, "SteamAPI_SteamNetworkingMessage_t_Release", out _msgRelease);
            Bind(module, "SteamAPI_SteamNetworkingIdentity_SetSteamID64", out _identitySet);
            Bind(module, "SteamAPI_SteamNetworkingIdentity_GetSteamID64", out _identityGet);

            _module = module;
        }

        private static void Bind<T>(IntPtr module, string name, out T fn) where T : class
        {
            IntPtr p = GetProcAddress(module, name);
            if (p == IntPtr.Zero)
            {
                throw new MissingMethodException(DllFileName + " is the wrong version (no " + name + ")");
            }
            fn = Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        public static void SetEnv(string name, string value)
        {
            SetEnvironmentVariableW(name, value);
        }

        public static bool IsSteamRunning()
        {
            return _isSteamRunning() != 0;
        }

        /// <summary>Returns 0 on success; otherwise an ESteamAPIInitResult and Steam's own message.</summary>
        public static int Init(out string error)
        {
            byte[] buf = new byte[1024];
            int result = _initFlat(buf);
            int len = Array.IndexOf(buf, (byte)0);
            error = Encoding.UTF8.GetString(buf, 0, len < 0 ? buf.Length : len);
            return result;
        }

        /// <summary>Fetches the interface pointers and switches callbacks to manual dispatch.</summary>
        public static void AfterInit()
        {
            _dispatchInit();
            _user = Require(_getUser(), "ISteamUser");
            _friends = Require(_getFriends(), "ISteamFriends");
            _matchmaking = Require(_getMatchmaking(), "ISteamMatchmaking");
            _utils = Require(_getUtils(), "ISteamUtils");
            _messages = Require(_getMessages(), "ISteamNetworkingMessages");
            _netUtils = Require(_getNetUtils(), "ISteamNetworkingUtils");
            _netInitRelay(_netUtils);
        }

        private static IntPtr Require(IntPtr p, string name)
        {
            if (p == IntPtr.Zero)
            {
                throw new InvalidOperationException("Steam did not provide " + name);
            }
            return p;
        }

        public static void Shutdown()
        {
            _shutdown();
        }

        /// <summary>
        /// Runs one callback frame. Async call results are unwrapped, so the handler sees the same
        /// (callback id, struct bytes) pair whether Steam delivered it as a broadcast or a call result.
        /// </summary>
        public static void PumpCallbacks(Action<int, byte[]> handler)
        {
            int pipe = _getPipe();
            _dispatchRunFrame(pipe);
            CallbackMsg msg;
            while (_dispatchNext(pipe, out msg) != 0)
            {
                int id = msg.Callback;
                byte[] data = new byte[Math.Max(0, msg.ParamSize)];
                if (data.Length > 0 && msg.Param != IntPtr.Zero)
                {
                    Marshal.Copy(msg.Param, data, 0, data.Length);
                }

                if (id == CbSteamAPICallCompleted && data.Length >= 16)
                {
                    ulong call = BitConverter.ToUInt64(data, 0);
                    id = BitConverter.ToInt32(data, 8);
                    byte[] result = new byte[Math.Max(0, BitConverter.ToInt32(data, 12))];
                    byte failed;
                    bool ok = _dispatchCallResult(pipe, call, result, result.Length, id, out failed) != 0 && failed == 0;
                    data = ok ? result : null;
                }
                _dispatchFree(pipe);
                handler(id, data);
            }
        }

        // ---- Utils / user -------------------------------------------------------------------

        public static uint AppId { get { return _utilsGetAppId(_utils); } }
        public static bool OverlayEnabled { get { return _utilsOverlayEnabled(_utils) != 0; } }
        public static bool LoggedOn { get { return _userLoggedOn(_user) != 0; } }
        public static ulong LocalSteamId { get { return _userGetSteamId(_user); } }

        // ---- Friends ------------------------------------------------------------------------

        public static string PersonaName { get { return ReadUtf8(_friendsPersonaName(_friends)); } }

        public static List<ulong> GetFriendIds()
        {
            int n = _friendsCount(_friends, FriendFlagImmediate);
            List<ulong> ids = new List<ulong>(Math.Max(0, n));
            for (int i = 0; i < n; i++)
            {
                ids.Add(_friendsByIndex(_friends, i, FriendFlagImmediate));
            }
            return ids;
        }

        public static string GetFriendName(ulong id)
        {
            return ReadUtf8(_friendsName(_friends, id));
        }

        public static bool IsFriendOnline(ulong id)
        {
            return _friendsState(_friends, id) != 0;
        }

        /// <summary>AppID the friend is playing (0 if none) and the lobby they are in (0 if none or hidden).</summary>
        public static uint GetFriendGame(ulong id, out ulong lobby)
        {
            lobby = 0;
            byte[] info = new byte[32]; // FriendGameInfo_t is 24 bytes: gameId@0, ip@8, ports@12, lobby@16.
            if (_friendsGame(_friends, id, info) == 0)
            {
                return 0;
            }
            lobby = BitConverter.ToUInt64(info, 16);
            ulong gameId = BitConverter.ToUInt64(info, 0);
            // The top byte of the low half is the game type; non-Steam shortcuts are not an AppID.
            return (gameId & 0xFF000000UL) == 0 ? (uint)(gameId & 0xFFFFFF) : 0;
        }

        public static void SetRichPresence(string key, string value)
        {
            _friendsSetPresence(_friends, Utf8(key), Utf8(value));
        }

        public static void ClearRichPresence()
        {
            _friendsClearPresence(_friends);
        }

        public static void OpenInviteDialog(ulong lobby)
        {
            _friendsInviteDialog(_friends, lobby);
        }

        // ---- Lobbies ------------------------------------------------------------------------

        public static void CreateLobby(int type, int maxMembers) { _mmCreate(_matchmaking, type, maxMembers); }
        public static void JoinLobby(ulong lobby) { _mmJoin(_matchmaking, lobby); }
        public static void LeaveLobby(ulong lobby) { _mmLeave(_matchmaking, lobby); }
        public static bool InviteToLobby(ulong lobby, ulong friend) { return _mmInvite(_matchmaking, lobby, friend) != 0; }
        public static ulong GetLobbyOwner(ulong lobby) { return _mmOwner(_matchmaking, lobby); }
        public static bool RequestLobbyData(ulong lobby) { return _mmRequestData(_matchmaking, lobby) != 0; }
        public static void SetLobbyData(ulong lobby, string key, string value) { _mmSetData(_matchmaking, lobby, Utf8(key), Utf8(value)); }
        public static string GetLobbyData(ulong lobby, string key) { return ReadUtf8(_mmGetData(_matchmaking, lobby, Utf8(key))); }

        public static bool IsLobbyMember(ulong lobby, ulong user)
        {
            int n = _mmMemberCount(_matchmaking, lobby);
            for (int i = 0; i < n; i++)
            {
                if (_mmMemberByIndex(_matchmaking, lobby, i) == user)
                {
                    return true;
                }
            }
            return false;
        }

        // ---- Messages -----------------------------------------------------------------------

        public static int SendMessage(ulong user, byte[] data, int length, int channel)
        {
            return _msgSend(_messages, Identity(user), data, (uint)length, SendUnreliableNoNagle | SendAutoRestartBrokenSession, channel);
        }

        public static void AcceptSession(ulong user)
        {
            _msgAccept(_messages, Identity(user));
        }

        public static int ReceiveMessages(int channel, IntPtr[] buffer)
        {
            return _msgReceive(_messages, channel, buffer, buffer.Length);
        }

        /// <summary>Copies a received message out of Steam's memory and releases it.</summary>
        public static byte[] TakeMessage(IntPtr message, out ulong sender)
        {
            try
            {
                sender = _identityGet(new IntPtr(message.ToInt32() + MsgIdentityOffset));
                int size = Marshal.ReadInt32(message, MsgSizeOffset);
                byte[] data = new byte[Math.Max(0, size)];
                if (data.Length > 0)
                {
                    Marshal.Copy(Marshal.ReadIntPtr(message, MsgDataOffset), data, 0, data.Length);
                }
                return data;
            }
            finally
            {
                _msgRelease(message);
            }
        }

        /// <summary>Reads the SteamNetworkingIdentity that starts a session request/failed callback.</summary>
        public static ulong ReadCallbackIdentity(byte[] data)
        {
            if (data == null || data.Length < IdentitySize)
            {
                return 0;
            }
            GCHandle h = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                return _identityGet(h.AddrOfPinnedObject());
            }
            finally
            {
                h.Free();
            }
        }

        private static byte[] Identity(ulong user)
        {
            byte[] identity = new byte[IdentitySize];
            _identitySet(identity, user);
            return identity;
        }

        // ---- Strings ------------------------------------------------------------------------

        private static byte[] Utf8(string s)
        {
            return Encoding.UTF8.GetBytes((s ?? string.Empty) + "\0");
        }

        private static string ReadUtf8(IntPtr p)
        {
            if (p == IntPtr.Zero)
            {
                return string.Empty;
            }
            int len = 0;
            while (len < 8192 && Marshal.ReadByte(p, len) != 0)
            {
                len++;
            }
            byte[] buf = new byte[len];
            Marshal.Copy(p, buf, 0, len);
            return Encoding.UTF8.GetString(buf);
        }
    }
}
