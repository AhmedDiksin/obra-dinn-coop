using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using UnityEngine;

namespace ObraDinnCoop.Steam
{
    public enum SteamState
    {
        Off,
        Starting,
        Ready,
        Failed
    }

    public sealed class SteamFriend
    {
        public ulong Id;
        public string Name;
        public bool InSpacewar;
        /// <summary>Lobby to join, or 0 when this friend is not hosting Obra Dinn co-op.</summary>
        public ulong Lobby;
    }

    /// <summary>
    /// Owns the Steam session (as AppID 480 "Spacewar"), the co-op lobby, invites and the friends list.
    /// Knows nothing about the game protocol: SessionManager listens to the events below.
    /// Everything except the initial SteamAPI_InitFlat call runs on the Unity main thread.
    /// </summary>
    public static class SteamService
    {
        public const uint SpacewarAppId = 480;

        // AppID 480 is shared by every Spacewar-based mod, so our lobbies are tagged.
        private const string LobbyKey = "obradinncoop";
        private const string LobbyVersionKey = "protocol";
        private const int MaxLobbyMembers = 2;

        private const float StartDelaySeconds = 2f;
        private const float InitTimeoutSeconds = 20f;
        private const float LobbyTimeoutSeconds = 30f;
        private const float FriendRefreshSeconds = 3f;

        public static event Action OnLobbyHosted;
        /// <summary>Joined a lobby; the argument is the host's SteamID.</summary>
        public static event Action<ulong> OnLobbyJoined;
        public static event Action<string> OnLobbyFailed;
        public static event Action<ulong> OnMemberLeft;
        /// <summary>The user accepted an invite or clicked Join Game in Steam; the argument is the lobby.</summary>
        public static event Action<ulong> OnJoinRequested;
        public static event Action<string> OnInviteReceived;
        public static event Action OnReady;

        private enum LobbyPhase
        {
            None,
            Creating,
            Hosting,
            Joining,
            Joined
        }

        private static SteamState _state = SteamState.Off;
        private static string _error = string.Empty;
        private static float _startAt;

        private static Thread _initThread;
        private static volatile bool _initDone;
        private static int _initResult;
        private static string _initError;
        private static float _initStartedAt;

        private static LobbyPhase _phase = LobbyPhase.None;
        private static ulong _lobby;
        private static ulong _hostId;
        private static float _phaseStartedAt;
        private static readonly List<ulong> _queuedInvites = new List<ulong>();
        private static readonly List<ulong> _sessionRequests = new List<ulong>();

        private static ulong _inviteLobby;
        private static string _inviteFrom = string.Empty;

        // Lobbies whose tag has been fetched: true = ours, false = another Spacewar game's.
        private static readonly Dictionary<ulong, bool> _knownLobbies = new Dictionary<ulong, bool>();
        private static List<SteamFriend> _friends = new List<SteamFriend>();
        private static float _friendsRefreshedAt = -100f;

        public static SteamState State { get { return _state; } }
        public static bool IsReady { get { return _state == SteamState.Ready; } }
        public static string Error { get { return _error; } }
        public static ulong LocalSteamId { get; private set; }
        public static string PersonaName { get; private set; }
        public static ulong LobbyId { get { return IsInLobby ? _lobby : 0; } }
        public static bool IsHostingLobby { get { return _phase == LobbyPhase.Hosting; } }
        public static bool IsInLobby { get { return _phase == LobbyPhase.Hosting || _phase == LobbyPhase.Joined; } }
        public static bool IsBusy { get { return _phase == LobbyPhase.Creating || _phase == LobbyPhase.Joining; } }
        public static bool HasInvite { get { return _inviteLobby != 0; } }
        public static string InviteFrom { get { return _inviteFrom; } }

        public static void Initialize(bool enabled)
        {
            PersonaName = string.Empty;
            if (enabled)
            {
                _state = SteamState.Starting;
                _startAt = Time.realtimeSinceStartup + StartDelaySeconds;
            }
        }

        /// <summary>Tries again after a failed start, e.g. once the user has opened Steam.</summary>
        public static void Retry()
        {
            // A hung init thread cannot be restarted safely; that case needs a game restart.
            if (_state == SteamState.Failed && _initThread == null)
            {
                _error = string.Empty;
                _state = SteamState.Starting;
                _startAt = Time.realtimeSinceStartup;
            }
        }

        public static void Tick()
        {
            if (_state == SteamState.Starting || _initThread != null)
            {
                TickStart();
            }
            if (_state != SteamState.Ready)
            {
                return;
            }

            SteamNative.PumpCallbacks(HandleCallback);
            AcceptPendingSessions();

            if (IsBusy && Time.realtimeSinceStartup - _phaseStartedAt > LobbyTimeoutSeconds)
            {
                FailLobby(_phase == LobbyPhase.Creating ? "Steam did not create a lobby in time" : "Steam did not answer the join request");
            }
        }

        public static void Shutdown()
        {
            if (_state == SteamState.Ready)
            {
                LeaveLobby();
                SteamNative.Shutdown();
            }
            _state = SteamState.Off;
        }

        // ---- Startup --------------------------------------------------------------------------

        private static void TickStart()
        {
            float now = Time.realtimeSinceStartup;
            if (_initThread == null)
            {
                if (now < _startAt)
                {
                    return;
                }
                try
                {
                    SteamNative.Load(Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), SteamNative.DllFileName));
                    if (!SteamNative.IsSteamRunning())
                    {
                        FailStart("Steam is not running");
                        return;
                    }
                }
                catch (Exception ex)
                {
                    FailStart(ex.Message);
                    return;
                }

                // InitFlat blocks when the Steam client is wedged, so it must not run on the main thread.
                string oldAppId = Environment.GetEnvironmentVariable("SteamAppId");
                string oldGameId = Environment.GetEnvironmentVariable("SteamGameId");
                _initDone = false;
                _initStartedAt = now;
                _initThread = new Thread(delegate()
                {
                    // Scope the Spacewar id to our own init: the game's Steam code starts later and must see its own.
                    try
                    {
                        string id = SpacewarAppId.ToString();
                        SteamNative.SetEnv("SteamAppId", id);
                        SteamNative.SetEnv("SteamGameId", id);
                        _initResult = SteamNative.Init(out _initError);
                    }
                    catch (Exception ex)
                    {
                        _initResult = -1;
                        _initError = ex.Message;
                    }
                    finally
                    {
                        SteamNative.SetEnv("SteamAppId", oldAppId);
                        SteamNative.SetEnv("SteamGameId", oldGameId);
                        _initDone = true;
                    }
                });
                _initThread.IsBackground = true;
                _initThread.Name = "ObraDinnCoop-SteamInit";
                _initThread.Start();
                return;
            }

            if (!_initDone)
            {
                if (_state == SteamState.Starting && now - _initStartedAt > InitTimeoutSeconds)
                {
                    FailStart("Steam is not responding");
                }
                return;
            }

            _initThread = null;
            if (_initResult != 0)
            {
                FailStart(string.IsNullOrEmpty(_initError) ? "SteamAPI_Init failed (" + _initResult + ")" : _initError);
                return;
            }
            try
            {
                SteamNative.AfterInit();
                LocalSteamId = SteamNative.LocalSteamId;
                PersonaName = SteamNative.PersonaName;
            }
            catch (Exception ex)
            {
                FailStart(ex.Message);
                return;
            }
            _error = string.Empty;
            _state = SteamState.Ready;
            Plugin.LogInfo(string.Format("Steam ready (AppID {0}, logged on: {1}, overlay: {2}).",
                SteamNative.AppId, SteamNative.LoggedOn, SteamNative.OverlayEnabled));
            Raise(OnReady);
        }

        private static void FailStart(string reason)
        {
            _state = SteamState.Failed;
            _error = reason;
            Plugin.LogWarning("Steam unavailable: " + reason + ". Direct IP play still works.");
        }

        // ---- Lobby ----------------------------------------------------------------------------

        public static void HostLobby()
        {
            LeaveLobby();
            SetPhase(LobbyPhase.Creating);
            SteamNative.CreateLobby(SteamNative.LobbyTypeFriendsOnly, MaxLobbyMembers);
        }

        public static void JoinLobby(ulong lobby)
        {
            LeaveLobby();
            ClearInvite();
            _lobby = lobby;
            SetPhase(LobbyPhase.Joining);
            SteamNative.JoinLobby(lobby);
        }

        public static void LeaveLobby()
        {
            if (_phase == LobbyPhase.None)
            {
                return;
            }
            if (_lobby != 0)
            {
                SteamNative.LeaveLobby(_lobby);
            }
            if (_phase == LobbyPhase.Hosting)
            {
                SteamNative.ClearRichPresence();
            }
            _lobby = 0;
            _hostId = 0;
            _queuedInvites.Clear();
            _sessionRequests.Clear();
            SetPhase(LobbyPhase.None);
        }

        private static void SetPhase(LobbyPhase phase)
        {
            _phase = phase;
            _phaseStartedAt = Time.realtimeSinceStartup;
        }

        private static void FailLobby(string reason)
        {
            LeaveLobby();
            Plugin.LogWarning("Steam lobby failed: " + reason);
            Raise(OnLobbyFailed, reason);
        }

        /// <summary>Only the other lobby member (or, for a guest, only the host) may send us game traffic.</summary>
        public static bool IsAllowedPeer(ulong user)
        {
            if (user == 0 || user == LocalSteamId)
            {
                return false;
            }
            if (_phase == LobbyPhase.Joined)
            {
                return user == _hostId;
            }
            return _phase == LobbyPhase.Hosting && SteamNative.IsLobbyMember(_lobby, user);
        }

        // ---- Invites and friends ----------------------------------------------------------------

        /// <summary>Sends a normal Steam invite. While the lobby is still being created, the invite is queued.</summary>
        public static void InviteFriend(ulong friend)
        {
            if (_phase == LobbyPhase.Creating)
            {
                _queuedInvites.Add(friend);
            }
            else if (IsInLobby && !SteamNative.InviteToLobby(_lobby, friend))
            {
                Plugin.LogWarning("Steam refused to send the invite.");
            }
        }

        public static bool CanUseOverlay
        {
            get { return IsHostingLobby && SteamNative.OverlayEnabled; }
        }

        public static void OpenInviteOverlay()
        {
            if (IsHostingLobby)
            {
                SteamNative.OpenInviteDialog(_lobby);
            }
        }

        public static void AcceptInvite()
        {
            if (_inviteLobby != 0)
            {
                ulong lobby = _inviteLobby;
                ClearInvite();
                Raise(OnJoinRequested, lobby);
            }
        }

        public static void ClearInvite()
        {
            _inviteLobby = 0;
            _inviteFrom = string.Empty;
        }

        /// <summary>Online friends, co-op hosts first. Cached for a few seconds, so it is cheap to call from OnGUI.</summary>
        public static List<SteamFriend> GetOnlineFriends()
        {
            float now = Time.realtimeSinceStartup;
            if (!IsReady || now - _friendsRefreshedAt < FriendRefreshSeconds)
            {
                return _friends;
            }
            _friendsRefreshedAt = now;

            List<SteamFriend> list = new List<SteamFriend>();
            foreach (ulong id in SteamNative.GetFriendIds())
            {
                if (!SteamNative.IsFriendOnline(id))
                {
                    continue;
                }
                SteamFriend f = new SteamFriend();
                f.Id = id;
                f.Name = SteamNative.GetFriendName(id);
                ulong lobby;
                f.InSpacewar = SteamNative.GetFriendGame(id, out lobby) == SpacewarAppId;
                if (f.InSpacewar && lobby != 0)
                {
                    bool ours;
                    if (_knownLobbies.TryGetValue(lobby, out ours) && ours)
                    {
                        f.Lobby = lobby;
                    }
                    else
                    {
                        // Answered by LobbyDataUpdate and shown on a later refresh. A "no" is asked again,
                        // because the host tags the lobby a moment after creating it.
                        SteamNative.RequestLobbyData(lobby);
                    }
                }
                list.Add(f);
            }
            list.Sort(delegate(SteamFriend a, SteamFriend b)
            {
                int ra = a.Lobby != 0 ? 0 : (a.InSpacewar ? 1 : 2);
                int rb = b.Lobby != 0 ? 0 : (b.InSpacewar ? 1 : 2);
                return ra != rb ? ra.CompareTo(rb) : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            _friends = list;
            return _friends;
        }

        // ---- Callbacks --------------------------------------------------------------------------

        private static void HandleCallback(int id, byte[] data)
        {
            switch (id)
            {
                case SteamNative.CbLobbyCreated:
                    HandleLobbyCreated(data);
                    break;
                case SteamNative.CbLobbyEnter:
                    HandleLobbyEnter(data);
                    break;
                case SteamNative.CbLobbyDataUpdate: // uint64 lobby, uint64 member, bool success
                    if (Has(data, 17) && data[16] != 0)
                    {
                        ulong lobby = BitConverter.ToUInt64(data, 0);
                        bool ours = SteamNative.GetLobbyData(lobby, LobbyKey) == "1";
                        bool known;
                        if (ours && !(_knownLobbies.TryGetValue(lobby, out known) && known))
                        {
                            _friendsRefreshedAt = -100f; // show the JOIN button now, not on the next refresh
                        }
                        _knownLobbies[lobby] = ours;
                        if (!ours && lobby == _inviteLobby)
                        {
                            ClearInvite();
                        }
                    }
                    break;
                case SteamNative.CbLobbyChatUpdate: // uint64 lobby, uint64 changed, uint64 by, uint32 flags
                    // Left 0x2, kicked 0x8, banned 0x10. Disconnected (0x4) is only that user's link to Steam's
                    // servers: the P2P session may still be fine, so the transport timeout decides that case.
                    if (Has(data, 28) && IsInLobby && BitConverter.ToUInt64(data, 0) == _lobby &&
                        (BitConverter.ToUInt32(data, 24) & 0x1A) != 0)
                    {
                        Raise(OnMemberLeft, BitConverter.ToUInt64(data, 8));
                    }
                    break;
                case SteamNative.CbLobbyInvite: // uint64 friend, uint64 lobby, uint64 gameId
                    if (Has(data, 16))
                    {
                        HandleInvite(BitConverter.ToUInt64(data, 0), BitConverter.ToUInt64(data, 8));
                    }
                    break;
                case SteamNative.CbGameLobbyJoinRequested: // uint64 lobby, uint64 friend
                    if (Has(data, 8))
                    {
                        RequestJoin(BitConverter.ToUInt64(data, 0));
                    }
                    break;
                case SteamNative.CbGameRichPresenceJoinRequested: // uint64 friend, char connect[256]
                    if (Has(data, 9))
                    {
                        int end = Array.IndexOf(data, (byte)0, 8);
                        string connect = System.Text.Encoding.UTF8.GetString(data, 8, (end < 0 ? data.Length : end) - 8);
                        ulong target;
                        if (connect.StartsWith(ConnectPrefix, StringComparison.Ordinal) && TryParseLobbyId(connect.Substring(ConnectPrefix.Length), out target))
                        {
                            RequestJoin(target);
                        }
                    }
                    break;
                case SteamNative.CbMessagesSessionRequest:
                    ulong requester = SteamNative.ReadCallbackIdentity(data);
                    if (requester != 0 && !_sessionRequests.Contains(requester))
                    {
                        _sessionRequests.Add(requester);
                    }
                    break;
                case SteamNative.CbMessagesSessionFailed:
                    // SteamNetConnectionInfo_t: end reason is at 180, after the identity, addresses and state.
                    Plugin.LogWarning("Steam P2P session failed (reason " + (Has(data, 184) ? BitConverter.ToInt32(data, 180) : 0) + ").");
                    break;
            }
        }

        private const string ConnectPrefix = "+connect_lobby ";

        private static bool Has(byte[] data, int size)
        {
            return data != null && data.Length >= size;
        }

        private static void HandleLobbyCreated(byte[] data)
        {
            int result = Has(data, 16) ? BitConverter.ToInt32(data, 0) : 0;
            if (_phase != LobbyPhase.Creating)
            {
                // Either the second delivery (Steam sends a call result and a broadcast) or a cancelled request.
                if (result == 1)
                {
                    LeaveIfStale(BitConverter.ToUInt64(data, 8));
                }
                return;
            }
            if (result != 1)
            {
                FailLobby("Steam could not create a lobby (result " + result + ")");
                return;
            }

            _lobby = BitConverter.ToUInt64(data, 8);
            _hostId = LocalSteamId;
            SteamNative.SetLobbyData(_lobby, LobbyKey, "1");
            SteamNative.SetLobbyData(_lobby, LobbyVersionKey, CoopConfig.ProtocolVersion.ToString());
            SteamNative.SetRichPresence("connect", ConnectPrefix + _lobby);
            SetPhase(LobbyPhase.Hosting);
            Plugin.LogInfo("Steam lobby created.");

            foreach (ulong friend in _queuedInvites)
            {
                InviteFriend(friend);
            }
            _queuedInvites.Clear();
            Raise(OnLobbyHosted);
        }

        private static void HandleLobbyEnter(byte[] data)
        {
            if (_phase != LobbyPhase.Joining)
            {
                // The host entering its own lobby, or a join that was cancelled before Steam answered.
                if (_phase != LobbyPhase.Creating && Has(data, 8))
                {
                    LeaveIfStale(BitConverter.ToUInt64(data, 0));
                }
                return;
            }
            if (!Has(data, 20))
            {
                FailLobby("Could not reach that lobby");
                return;
            }
            ulong lobby = BitConverter.ToUInt64(data, 0);
            if (lobby != _lobby)
            {
                LeaveIfStale(lobby);
                return;
            }
            uint response = BitConverter.ToUInt32(data, 16);
            if (response != 1)
            {
                FailLobby(DescribeEnterFailure(response));
                return;
            }
            if (SteamNative.GetLobbyData(lobby, LobbyKey) != "1")
            {
                FailLobby("That is not an Obra Dinn co-op lobby");
                return;
            }
            if (SteamNative.GetLobbyData(lobby, LobbyVersionKey) != CoopConfig.ProtocolVersion.ToString())
            {
                FailLobby("The host has a different version of the mod");
                return;
            }
            ulong owner = SteamNative.GetLobbyOwner(lobby);
            if (owner == 0 || owner == LocalSteamId)
            {
                FailLobby("The host has already left");
                return;
            }

            _hostId = owner;
            SetPhase(LobbyPhase.Joined);
            Plugin.LogInfo("Joined Steam lobby.");
            Raise(OnLobbyJoined, owner);
        }

        private static void LeaveIfStale(ulong lobby)
        {
            if (lobby != 0 && lobby != _lobby)
            {
                SteamNative.LeaveLobby(lobby);
            }
        }

        private static string DescribeEnterFailure(uint response)
        {
            switch (response)
            {
                case 2: return "That game no longer exists";
                case 4: return "That game is full";
                default: return "Steam refused the join (code " + response + ")";
            }
        }

        private static void HandleInvite(ulong friend, ulong lobby)
        {
            if (lobby == 0 || lobby == _lobby)
            {
                return;
            }
            bool ours;
            if (_knownLobbies.TryGetValue(lobby, out ours) && !ours)
            {
                return;
            }
            _inviteLobby = lobby;
            _inviteFrom = SteamNative.GetFriendName(friend);
            // If this turns out to be another Spacewar game's lobby, LobbyDataUpdate withdraws the invite.
            SteamNative.RequestLobbyData(lobby);
            Raise(OnInviteReceived, _inviteFrom);
        }

        private static void RequestJoin(ulong lobby)
        {
            if (lobby != 0 && lobby != _lobby)
            {
                Raise(OnJoinRequested, lobby);
            }
        }

        private static void AcceptPendingSessions()
        {
            // The guest's first packet can arrive before the lobby lists them as a member, so requests wait here.
            for (int i = _sessionRequests.Count - 1; i >= 0; i--)
            {
                if (IsAllowedPeer(_sessionRequests[i]))
                {
                    SteamNative.AcceptSession(_sessionRequests[i]);
                    _sessionRequests.RemoveAt(i);
                }
            }
        }

        /// <summary>Accepts a pasted lobby code. Lobby SteamIDs have account type 8 (chat) in the public universe.</summary>
        public static bool TryParseLobbyId(string text, out ulong lobby)
        {
            return ulong.TryParse((text ?? string.Empty).Trim(), out lobby) && (lobby >> 52) == 0x018;
        }

        public static Dictionary<string, object> GetStatusDictionary()
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["state"] = _state.ToString();
            d["error"] = _error;
            d["appId"] = IsReady ? (int)SteamNative.AppId : 0;
            d["loggedOn"] = IsReady && SteamNative.LoggedOn;
            d["overlay"] = IsReady && SteamNative.OverlayEnabled;
            d["lobbyPhase"] = _phase.ToString();
            d["lobbyId"] = LobbyId.ToString(); // string: a 64-bit id does not survive a JSON double
            d["inviteFrom"] = _inviteFrom;
            List<object> hosting = new List<object>();
            foreach (SteamFriend f in GetOnlineFriends())
            {
                if (f.Lobby != 0) hosting.Add(f.Name);
            }
            d["onlineFriends"] = _friends.Count;
            d["friendsHosting"] = hosting;
            return d;
        }

        private static void Raise(Action e)
        {
            if (e != null) e();
        }

        private static void Raise<T>(Action<T> e, T arg)
        {
            if (e != null) e(arg);
        }
    }
}
