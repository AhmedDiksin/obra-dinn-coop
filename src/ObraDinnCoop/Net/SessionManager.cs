using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using ObraDinnCoop.Steam;
using ObraDinnCoop.Sync;
using UnityEngine;

namespace ObraDinnCoop.Net
{
    public enum SessionState
    {
        Disconnected,
        Hosting,
        Connecting,
        Connected
    }

    public sealed class ChatEntry
    {
        public string SenderNick = string.Empty;
        public string Text = string.Empty;
        public double Timestamp;
    }

    public static class SessionManager
    {
        public delegate void MessageHandler(MsgType msgType, BinaryReader reader);
        public delegate void PeerEventHandler(string peerNick, byte peerId);

        public static event MessageHandler OnMessageReceived;
        public static event PeerEventHandler OnPeerConnected;
        public static event Action OnPeerDisconnected;
        public static event Action<CanonicalSnapshot> OnSnapshotApplied;
        public static event Action<string, string> OnChatReceived;

        private static ICoopTransport _transport;
        private static SessionState _state = SessionState.Disconnected;
        private static uint _sessionClientId;
        private static byte _localPlayerId = 1;
        private static byte _peerPlayerId;
        private static string _peerNick = string.Empty;
        private static IPEndPoint _activePeerEndPoint;
        private static uint _transitionEpoch;
        private static uint _fateRevision;
        private static double _lastHelloSentAt;
        private static string _lastError = string.Empty;

        private static readonly List<ChatEntry> _chatRing = new List<ChatEntry>();
        private const int MaxChatEntries = 100;

        public static SessionState State { get { return _state; } }
        public static bool IsConnected { get { return _state == SessionState.Connected; } }
        public static bool IsHost { get { return _transport != null && _transport.IsHost; } }
        public static bool IsGuest { get { return _transport != null && !_transport.IsHost && _state != SessionState.Disconnected; } }
        public static byte LocalPlayerId { get { return _localPlayerId; } }
        public static byte PeerPlayerId { get { return _peerPlayerId; } }
        public static string PeerNick { get { return _peerNick; } }
        public static string LastError { get { return _lastError; } }
        public static int LocalPort { get { return _transport != null ? _transport.LocalPort : 0; } }
        public static string TransportKind { get { return _transport != null ? _transport.Kind : string.Empty; } }
        public static double RttMs { get { return _transport != null ? _transport.RttMs : 0.0; } }
        public static uint TransitionEpoch { get { return _transitionEpoch; } set { _transitionEpoch = value; } }
        public static uint FateRevision { get { return _fateRevision; } set { _fateRevision = value; } }
        public static uint SessionClientId { get { return _sessionClientId; } }

        public static void Initialize()
        {
            byte[] idBytes = new byte[4];
            new System.Random().NextBytes(idBytes);
            _sessionClientId = BitConverter.ToUInt32(idBytes, 0);
            if (_sessionClientId == 0) _sessionClientId = 1;

            SteamService.OnReady += HandleSteamReady;
            SteamService.OnLobbyJoined += HandleSteamLobbyJoined;
            SteamService.OnLobbyFailed += HandleSteamLobbyFailed;
            SteamService.OnMemberLeft += HandleSteamMemberLeft;
            SteamService.OnJoinRequested += JoinSteam;

            if (CoopConfig.AutoHostPort > 0)
            {
                Host(CoopConfig.AutoHostPort);
            }
            else if (!string.IsNullOrEmpty(CoopConfig.AutoJoinHost) && CoopConfig.AutoJoinPort > 0)
            {
                Join(CoopConfig.AutoJoinHost, CoopConfig.AutoJoinPort);
            }
        }

        public static void Host(int port)
        {
            Disconnect();
            _lastError = string.Empty;
            try
            {
                UdpTransport udp = new UdpTransport();
                udp.StartHost(port);
                _transport = udp;
                BeginHosting();
                FlightRecorder.Record("coop.host", new Dictionary<string, object> { { "port", udp.LocalPort } });
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                _state = SessionState.Disconnected;
                Plugin.LogError("SessionManager.Host failed: " + ex);
            }
        }

        public static void Join(string host, int port)
        {
            Disconnect();
            _lastError = string.Empty;
            try
            {
                UdpTransport udp = new UdpTransport();
                udp.StartClient(host, port);
                _transport = udp;
                BeginConnecting();
                FlightRecorder.Record("coop.join", new Dictionary<string, object> { { "host", host }, { "port", port } });
                SendHello(Time.realtimeSinceStartup);
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                _state = SessionState.Disconnected;
                SaveIsolation.IsGuestConnected = false;
                Plugin.LogError("SessionManager.Join failed: " + ex);
            }
        }

        /// <summary>Opens a friends-only Steam lobby and accepts whoever joins it.</summary>
        public static void HostSteam()
        {
            if (!CheckSteamReady())
            {
                return;
            }
            Disconnect();
            _lastError = string.Empty;
            SteamTransport steam = new SteamTransport();
            steam.StartHost();
            _transport = steam;
            BeginHosting();
            FlightRecorder.Record("coop.host", new Dictionary<string, object> { { "transport", "steam" } });
            SteamService.HostLobby();
        }

        /// <summary>Joins a Steam lobby. The transport starts once Steam confirms the lobby and names its host.</summary>
        public static void JoinSteam(ulong lobby)
        {
            if (!CheckSteamReady())
            {
                return;
            }
            Disconnect();
            _lastError = string.Empty;
            BeginConnecting();
            FlightRecorder.Record("coop.join", new Dictionary<string, object> { { "transport", "steam" } });
            SteamService.JoinLobby(lobby);
        }

        private static bool CheckSteamReady()
        {
            if (SteamService.IsReady)
            {
                return true;
            }
            _lastError = string.IsNullOrEmpty(SteamService.Error) ? "Steam is not ready yet" : SteamService.Error;
            return false;
        }

        private static void BeginHosting()
        {
            _state = SessionState.Hosting;
            _localPlayerId = 1;
            _peerPlayerId = 0;
            _peerNick = string.Empty;
            SaveIsolation.IsGuestConnected = false;
            FlightRecorder.SetRole("host");
        }

        private static void BeginConnecting()
        {
            _state = SessionState.Connecting;
            _localPlayerId = 0;
            _peerPlayerId = 1;
            _peerNick = string.Empty;
            _lastHelloSentAt = -100.0;
            SaveIsolation.IsGuestConnected = true;
            FlightRecorder.SetRole("client");
        }

        private static void HandleSteamReady()
        {
            // Use the Steam name unless the player picked one.
            string persona = SteamService.PersonaName;
            if (CoopConfig.Nick == CoopConfig.DefaultNick && !string.IsNullOrEmpty(persona))
            {
                CoopConfig.SetNick(persona.Length > 24 ? persona.Substring(0, 24) : persona);
            }
        }

        private static void HandleSteamLobbyJoined(ulong hostId)
        {
            SteamTransport steam = new SteamTransport();
            steam.StartClient(hostId);
            _transport = steam;
            SendHello(Time.realtimeSinceStartup);
        }

        private static void HandleSteamLobbyFailed(string reason)
        {
            Disconnect();
            _lastError = reason;
        }

        private static void HandleSteamMemberLeft(ulong user)
        {
            // Steam reports this at once, including when the partner's game crashed, so there is no 10 s wait.
            if (IsHost)
            {
                if (_activePeerEndPoint != null && SteamTransport.ToSteamId(_activePeerEndPoint) == user)
                {
                    HandleDisconnect(_activePeerEndPoint);
                }
            }
            else
            {
                _lastError = "The host left";
                HandleDisconnect(null);
            }
        }

        public static void Disconnect()
        {
            bool wasActive = _transport != null;
            if (_transport != null)
            {
                try
                {
                    if (_state == SessionState.Connected || _state == SessionState.Connecting)
                    {
                        _transport.SendDisconnect();
                    }
                    _transport.Tick(Time.realtimeSinceStartup);
                }
                catch
                {
                }
                try
                {
                    _transport.Dispose();
                }
                catch
                {
                }
                _transport = null;
            }
            SteamService.LeaveLobby();

            bool wasConnected = _state == SessionState.Connected;
            _state = SessionState.Disconnected;
            _peerNick = string.Empty;
            _peerPlayerId = 0;
            _activePeerEndPoint = null;
            SaveIsolation.IsGuestConnected = false;
            FlightRecorder.SetRole("solo");

            if (wasActive)
            {
                FlightRecorder.Record("coop.disconnect", null);
            }
            if (wasConnected && OnPeerDisconnected != null)
            {
                try { OnPeerDisconnected(); } catch (Exception ex) { Plugin.LogError("OnPeerDisconnected error: " + ex); }
            }
        }

        public static void Tick()
        {
            ICoopTransport transport = _transport;
            if (transport == null)
            {
                return;
            }

            double now = Time.realtimeSinceStartup;
            transport.Tick(now);

            // Retry Hello periodically while connecting.
            if (_state == SessionState.Connecting && (now - _lastHelloSentAt >= 1.0))
            {
                SendHello(now);
            }

            // Handle decoded messages on the Unity main thread.
            TransportPacket pkt;
            while (transport.TryDequeue(out pkt))
            {
                HandlePacket(pkt);
            }

            // Handle timeouts.
            IPEndPoint timedOut;
            while (transport.TryDequeueTimeout(out timedOut))
            {
                if (IsHost && _activePeerEndPoint != null && timedOut != null && !timedOut.Equals(_activePeerEndPoint))
                {
                    Plugin.LogInfo("Ignoring stale timeout from previous peer endpoint: " + transport.DescribePeer(timedOut));
                    continue;
                }
                string peer = transport.DescribePeer(timedOut);
                Plugin.LogWarning("Peer timed out: " + peer);
                FlightRecorder.Record("coop.timeout", new Dictionary<string, object> { { "peer", peer } });
                if (_state == SessionState.Connected)
                {
                    string oldNick = _peerNick;
                    _peerNick = string.Empty;
                    _peerPlayerId = 0;
                    _activePeerEndPoint = null;
                    _state = IsHost ? SessionState.Hosting : SessionState.Disconnected;
                    if (!IsHost)
                    {
                        SaveIsolation.IsGuestConnected = false;
                        SteamService.LeaveLobby();
                    }
                    if (OnPeerDisconnected != null)
                    {
                        try { OnPeerDisconnected(); } catch (Exception ex) { Plugin.LogError("OnPeerDisconnected error: " + ex); }
                    }
                    Plugin.LogInfo("Disconnected after timeout from " + oldNick);
                }
            }
        }

        private static void SendHello(double now)
        {
            _lastHelloSentAt = now;
            byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(CoopConfig.ProtocolVersion);
                bw.Write(CoopConfig.ExpectedGameVersion);
                bw.Write(CoopConfig.Nick ?? "Guest");
                bw.Write(_sessionClientId);
            });
            SendReliable(MsgType.Hello, payload);
        }

        public static void SendReliable(MsgType msgType, byte[] payload)
        {
            if (_transport != null)
            {
                _transport.Send(msgType, payload, true);
            }
        }

        public static void SendUnreliable(MsgType msgType, byte[] payload)
        {
            if (_transport != null)
            {
                _transport.Send(msgType, payload, false);
            }
        }

        public static void SendChat(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }
            string sender = CoopConfig.Nick ?? "Inspector";
            double ts = Time.realtimeSinceStartup;
            RecordChat(sender, text, ts, "chat.sent");

            if (_transport != null && _state == SessionState.Connected)
            {
                byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
                {
                    bw.Write(sender);
                    bw.Write(text);
                    bw.Write(ts);
                });
                SendReliable(MsgType.ChatMessage, payload);
            }
        }

        public static void RequestResync()
        {
            if (_transport != null && _state == SessionState.Connected && !IsHost)
            {
                SendReliable(MsgType.RequestResync, new byte[0]);
                FlightRecorder.Record("coop.resync.request", null);
            }
        }

        public static void SendFullSnapshot()
        {
            if (_transport == null || _state != SessionState.Connected || !IsHost)
            {
                return;
            }
            CanonicalSnapshot snap = CanonicalState.Capture();
            byte[] payload = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(_fateRevision);
                bw.Write(_transitionEpoch);
                CanonicalState.WriteSnapshot(bw, snap);
            });
            SendReliable(MsgType.FullSnapshot, payload);
            FlightRecorder.Record("coop.snapshot.sent", new Dictionary<string, object>
            {
                { "stateHash", snap.StateHash },
                { "bytes", payload.Length }
            });
        }

        private static void HandlePacket(TransportPacket pkt)
        {
            try
            {
                using (MemoryStream ms = new MemoryStream(pkt.Payload))
                using (BinaryReader br = new BinaryReader(ms, Encoding.UTF8))
                {
                    switch (pkt.MsgType)
                    {
                        case MsgType.Hello:
                            HandleHello(pkt.RemoteEndPoint, br);
                            return;
                        case MsgType.Welcome:
                            HandleWelcome(br);
                            return;
                        case MsgType.Disconnect:
                            HandleDisconnect(pkt.RemoteEndPoint);
                            return;
                        case MsgType.ChatMessage:
                            HandleChat(br);
                            return;
                        case MsgType.RequestResync:
                            if (IsHost)
                            {
                                SendFullSnapshot();
                            }
                            return;
                        case MsgType.FullSnapshot:
                            HandleFullSnapshot(br);
                            return;
                    }

                    if (OnMessageReceived != null)
                    {
                        Delegate[] handlers = OnMessageReceived.GetInvocationList();
                        for (int i = 0; i < handlers.Length; i++)
                        {
                            try
                            {
                                ms.Position = 0;
                                ((MessageHandler)handlers[i])(pkt.MsgType, br);
                            }
                            catch (Exception handlerEx)
                            {
                                Plugin.LogError("OnMessageReceived handler error for " + pkt.MsgType + ": " + handlerEx);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.LogError("Error handling message " + pkt.MsgType + ": " + ex);
            }
        }

        private static void HandleHello(IPEndPoint remote, BinaryReader br)
        {
            if (!IsHost || _transport == null)
            {
                return;
            }

            byte protoVer = br.ReadByte();
            string gameVer = br.ReadString();
            string clientNick = br.ReadString();
            uint clientId = br.ReadUInt32();

            bool accepted = (protoVer == CoopConfig.ProtocolVersion);
            byte assignedId = 2;
            byte[] reply = Protocol.EncodePayload(delegate(BinaryWriter bw)
            {
                bw.Write(accepted);
                bw.Write(assignedId);
                bw.Write(CoopConfig.Nick ?? "Host");
                bw.Write(_transitionEpoch);
                bw.Write(_fateRevision);
                bw.Write(accepted ? string.Empty : "Protocol version mismatch");
            });

            _transport.SendTo(remote, MsgType.Welcome, reply, true);

            if (accepted)
            {
                _peerPlayerId = assignedId;
                _peerNick = string.IsNullOrEmpty(clientNick) ? "Guest" : clientNick;
                _activePeerEndPoint = remote;
                _state = SessionState.Connected;

                Dictionary<string, object> info = new Dictionary<string, object>();
                info["peerNick"] = _peerNick;
                info["peerId"] = (int)_peerPlayerId;
                info["clientId"] = clientId.ToString();
                info["gameVersion"] = gameVer;
                FlightRecorder.Record("coop.connected", info);
                Plugin.LogInfo("Peer connected to host: " + _peerNick + " (id=" + _peerPlayerId + ")");

                if (OnPeerConnected != null)
                {
                    try { OnPeerConnected(_peerNick, _peerPlayerId); } catch (Exception ex) { Plugin.LogError("OnPeerConnected error: " + ex); }
                }

                // Always push an initial canonical snapshot to the newly connected/reconnected client.
                SendFullSnapshot();
            }
        }

        private static void HandleWelcome(BinaryReader br)
        {
            bool accepted = br.ReadBoolean();
            byte assignedId = br.ReadByte();
            string hostNick = br.ReadString();
            uint epoch = br.ReadUInt32();
            uint rev = br.ReadUInt32();
            string reason = br.ReadString();

            if (!accepted)
            {
                _lastError = string.IsNullOrEmpty(reason) ? "Connection rejected" : reason;
                Plugin.LogWarning("Connection rejected by host: " + _lastError);
                Disconnect();
                return;
            }

            _localPlayerId = assignedId;
            _peerPlayerId = 1;
            _peerNick = string.IsNullOrEmpty(hostNick) ? "Host" : hostNick;
            _transitionEpoch = epoch;
            _fateRevision = rev;
            _state = SessionState.Connected;
            SaveIsolation.IsGuestConnected = true;

            Dictionary<string, object> info = new Dictionary<string, object>();
            info["peerNick"] = _peerNick;
            info["localPlayerId"] = (int)_localPlayerId;
            info["epoch"] = (int)_transitionEpoch;
            info["revision"] = (int)_fateRevision;
            FlightRecorder.Record("coop.connected", info);
            Plugin.LogInfo("Connected to host: " + _peerNick + " (localId=" + _localPlayerId + ")");

            if (OnPeerConnected != null)
            {
                try { OnPeerConnected(_peerNick, _peerPlayerId); } catch (Exception ex) { Plugin.LogError("OnPeerConnected error: " + ex); }
            }
        }

        private static void HandleDisconnect(IPEndPoint remote)
        {
            if (IsHost && _activePeerEndPoint != null && remote != null && !remote.Equals(_activePeerEndPoint))
            {
                Plugin.LogInfo("Ignoring stale disconnect from previous peer endpoint: " + _transport.DescribePeer(remote));
                return;
            }
            string oldPeer = _peerNick;
            _peerNick = string.Empty;
            _peerPlayerId = 0;
            _activePeerEndPoint = null;
            bool wasHost = IsHost;
            if (wasHost)
            {
                _state = SessionState.Hosting;
            }
            else
            {
                _state = SessionState.Disconnected;
                SaveIsolation.IsGuestConnected = false;
                if (_transport != null)
                {
                    _transport.Dispose();
                    _transport = null;
                }
                SteamService.LeaveLobby();
            }
            FlightRecorder.Record("coop.peer_disconnected", new Dictionary<string, object> { { "peerNick", oldPeer } });
            if (OnPeerDisconnected != null)
            {
                try { OnPeerDisconnected(); } catch (Exception ex) { Plugin.LogError("OnPeerDisconnected error: " + ex); }
            }
        }

        private static void HandleChat(BinaryReader br)
        {
            string sender = br.ReadString();
            string text = br.ReadString();
            double ts = br.ReadDouble();
            RecordChat(sender, text, ts, "chat.received");
        }

        private static void HandleFullSnapshot(BinaryReader br)
        {
            if (IsHost)
            {
                return;
            }
            uint rev = br.ReadUInt32();
            uint epoch = br.ReadUInt32();
            CanonicalSnapshot snap = CanonicalState.ReadSnapshot(br);
            if (snap != null)
            {
                _fateRevision = rev;
                _transitionEpoch = epoch;
                CanonicalState.ApplyToGame(snap, false);
                FlightRecorder.Record("coop.snapshot.applied", new Dictionary<string, object>
                {
                    { "stateHash", snap.StateHash },
                    { "revision", (int)rev },
                    { "epoch", (int)epoch }
                });
                if (OnSnapshotApplied != null)
                {
                    try { OnSnapshotApplied(snap); } catch (Exception ex) { Plugin.LogError("OnSnapshotApplied error: " + ex); }
                }
            }
        }

        private static void RecordChat(string sender, string text, double ts, string evt)
        {
            _chatRing.Add(new ChatEntry { SenderNick = sender, Text = text, Timestamp = ts });
            if (_chatRing.Count > MaxChatEntries)
            {
                _chatRing.RemoveAt(0);
            }
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["sender"] = sender;
            d["text"] = text;
            d["ts"] = ts;
            FlightRecorder.Record(evt, d);
            if (OnChatReceived != null)
            {
                try { OnChatReceived(sender, text); } catch (Exception ex) { Plugin.LogError("OnChatReceived error: " + ex); }
            }
        }

        public static List<object> GetChatHistory()
        {
            List<object> list = new List<object>(_chatRing.Count);
            for (int i = 0; i < _chatRing.Count; i++)
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["sender"] = _chatRing[i].SenderNick;
                d["text"] = _chatRing[i].Text;
                d["ts"] = _chatRing[i].Timestamp;
                list.Add(d);
            }
            return list;
        }

        public static Dictionary<string, object> GetStatusDictionary()
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["state"] = _state.ToString();
            d["connected"] = IsConnected;
            d["isHost"] = IsHost;
            d["isGuest"] = IsGuest;
            d["nick"] = CoopConfig.Nick;
            d["peerNick"] = _peerNick;
            d["localPlayerId"] = (int)_localPlayerId;
            d["peerPlayerId"] = (int)_peerPlayerId;
            d["transport"] = TransportKind;
            d["localPort"] = LocalPort;
            d["rttMs"] = Math.Round(RttMs, 2);
            d["transitionEpoch"] = (int)_transitionEpoch;
            d["fateRevision"] = (int)_fateRevision;
            d["lastError"] = _lastError;
            return d;
        }
    }
}
