using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace ObraDinnCoop.Net
{
    public sealed class UdpTransport : ICoopTransport
    {
        private const int SIO_UDP_CONNRESET = unchecked((int)0x9800000C);
        private const int MaxReorderWindow = 128;

        private sealed class PendingReliable
        {
            public ushort Seq;
            public IPEndPoint Target;
            public byte[] RawPacket;
            public double LastSentAt;
            public int SendCount;
        }

        private sealed class FragmentBucket
        {
            public uint MsgId;
            public MsgType MsgType;
            public ushort FragCount;
            public byte[][] Parts;
            public int Received;
            public double CreatedAt;
        }

        private sealed class PeerState
        {
            public IPEndPoint EndPoint;
            public ushort NextSendSeq = 1;
            public ushort LastRecvSeq;
            public uint RecvAckBits;
            public bool HasRecvSeq;

            public ushort NextOrderedSeq = 1;
            public readonly Dictionary<ushort, byte[]> OutOfOrder = new Dictionary<ushort, byte[]>();
            public readonly Dictionary<uint, FragmentBucket> Fragments = new Dictionary<uint, FragmentBucket>();

            public double LastHeardAt;
            public double LastPingSentAt;
            public double RttMs;
            public bool TimeoutFired;
        }

        private struct RawDatagram
        {
            public IPEndPoint Remote;
            public byte[] Data;
        }

        private readonly object _queueLock = new object();
        private readonly Queue<RawDatagram> _rawIn = new Queue<RawDatagram>();
        private readonly Queue<TransportPacket> _decodedIn = new Queue<TransportPacket>();
        private readonly Queue<IPEndPoint> _timeouts = new Queue<IPEndPoint>();

        private readonly Dictionary<string, PeerState> _peers = new Dictionary<string, PeerState>(StringComparer.Ordinal);
        private readonly List<PendingReliable> _pending = new List<PendingReliable>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private UdpClient _udp;
        private Thread _recvThread;
        private volatile bool _running;
        private bool _isHost;
        private int _localPort;
        private IPEndPoint _primaryPeer;
        private uint _nextFragMsgId = 1;

        public bool IsOpen
        {
            get { return _running && _udp != null; }
        }

        public bool IsHost
        {
            get { return _isHost; }
        }

        public int LocalPort
        {
            get { return _localPort; }
        }

        public IPEndPoint PeerEndPoint
        {
            get { return _primaryPeer; }
        }

        public double RttMs
        {
            get
            {
                if (_primaryPeer == null) return 0.0;
                PeerState ps;
                if (_peers.TryGetValue(EpKey(_primaryPeer), out ps))
                {
                    return ps.RttMs;
                }
                return 0.0;
            }
        }

        private double NowSeconds
        {
            get { return _clock.Elapsed.TotalSeconds; }
        }

        public void StartHost(int port)
        {
            Stop();
            _isHost = true;
            _primaryPeer = null;

            UdpClient udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
            ConfigureSocket(udp);
            _udp = udp;
            _localPort = ((IPEndPoint)udp.Client.LocalEndPoint).Port;
            StartReceiveLoop();
            Plugin.LogInfo("UdpTransport hosting on UDP port " + _localPort);
        }

        public void StartClient(string host, int port)
        {
            Stop();
            _isHost = false;

            IPAddress addr = ResolveHost(host);
            IPEndPoint remote = new IPEndPoint(addr, port);
            _primaryPeer = remote;

            UdpClient udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            ConfigureSocket(udp);
            _udp = udp;
            _localPort = ((IPEndPoint)udp.Client.LocalEndPoint).Port;

            PeerState ps = GetOrCreatePeer(remote);
            ps.LastHeardAt = NowSeconds;
            ps.LastPingSentAt = NowSeconds;

            StartReceiveLoop();
            Plugin.LogInfo("UdpTransport client bound to UDP " + _localPort + " -> " + remote);
        }

        public void Stop()
        {
            _running = false;
            UdpClient udp = _udp;
            _udp = null;
            if (udp != null)
            {
                try
                {
                    udp.Close();
                }
                catch
                {
                }
            }

            Thread t = _recvThread;
            _recvThread = null;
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

            lock (_queueLock)
            {
                _rawIn.Clear();
                _decodedIn.Clear();
                _timeouts.Clear();
            }
            _peers.Clear();
            _pending.Clear();
            _primaryPeer = null;
            _localPort = 0;
        }

        public void Dispose()
        {
            Stop();
        }

        private static IPAddress ResolveHost(string host)
        {
            IPAddress ip;
            if (IPAddress.TryParse(host, out ip))
            {
                return ip;
            }
            IPAddress[] addrs = Dns.GetHostAddresses(host);
            for (int i = 0; i < addrs.Length; i++)
            {
                if (addrs[i].AddressFamily == AddressFamily.InterNetwork)
                {
                    return addrs[i];
                }
            }
            if (addrs.Length > 0)
            {
                return addrs[0];
            }
            throw new SocketException((int)SocketError.HostNotFound);
        }

        private static void ConfigureSocket(UdpClient udp)
        {
            try
            {
                udp.Client.ReceiveBufferSize = 1024 * 1024;
                udp.Client.SendBufferSize = 1024 * 1024;
            }
            catch
            {
            }
            // Disable SIO_UDP_CONNRESET on Windows so ICMP Port Unreachable doesn't kill Receive().
            try
            {
                byte[] inVal = new byte[] { 0, 0, 0, 0 };
                byte[] outVal = new byte[4];
                udp.Client.IOControl(SIO_UDP_CONNRESET, inVal, outVal);
            }
            catch
            {
            }
        }

        private void StartReceiveLoop()
        {
            _running = true;
            _recvThread = new Thread(ReceiveLoop);
            _recvThread.IsBackground = true;
            _recvThread.Name = "ObraDinnCoop-UdpRecv";
            _recvThread.Start();
        }

        private void ReceiveLoop()
        {
            while (_running)
            {
                UdpClient udp = _udp;
                if (udp == null)
                {
                    break;
                }
                try
                {
                    IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    byte[] data = udp.Receive(ref remote);
                    if (data != null && data.Length > 0)
                    {
                        lock (_queueLock)
                        {
                            _rawIn.Enqueue(new RawDatagram { Remote = remote, Data = data });
                        }
                    }
                }
                catch (SocketException sex)
                {
                    if (sex.ErrorCode == 10054 || sex.ErrorCode == 10052)
                    {
                        // Connection reset by ICMP unreachable; ignore safely.
                        continue;
                    }
                    if (!_running)
                    {
                        break;
                    }
                    Thread.Sleep(5);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    if (!_running)
                    {
                        break;
                    }
                    Thread.Sleep(5);
                }
            }
        }

        public void Send(MsgType msgType, byte[] payload, bool reliable)
        {
            if (_primaryPeer != null)
            {
                SendTo(_primaryPeer, msgType, payload, reliable);
            }
        }

        public void SendDisconnect()
        {
            if (!_running || _udp == null)
            {
                return;
            }
            byte[] payload = new byte[0];
            if (_isHost)
            {
                foreach (KeyValuePair<string, PeerState> kv in _peers)
                {
                    SendTo(kv.Value.EndPoint, MsgType.Disconnect, payload, true);
                }
            }
            else if (_primaryPeer != null)
            {
                SendTo(_primaryPeer, MsgType.Disconnect, payload, true);
            }
        }

        public void SendTo(IPEndPoint target, MsgType msgType, byte[] payload, bool reliable)
        {
            if (!_running || _udp == null || target == null)
            {
                return;
            }
            if (payload == null)
            {
                payload = new byte[0];
            }

            PeerState ps = GetOrCreatePeer(target);
            double now = NowSeconds;

            if (payload.Length > Protocol.MaxFragmentPayload)
            {
                uint msgId = _nextFragMsgId++;
                int fragCountInt = (payload.Length + Protocol.MaxFragmentPayload - 1) / Protocol.MaxFragmentPayload;
                ushort fragCount = (ushort)fragCountInt;

                for (ushort i = 0; i < fragCount; i++)
                {
                    int offset = i * Protocol.MaxFragmentPayload;
                    int count = Math.Min(Protocol.MaxFragmentPayload, payload.Length - offset);
                    ushort seq = reliable ? NextSeq(ps) : (ushort)0;
                    PacketFlags flags = PacketFlags.Fragment | (reliable ? PacketFlags.Reliable : PacketFlags.None);
                    byte[] raw = Protocol.BuildFragmentPacket(
                        flags,
                        seq,
                        ps.LastRecvSeq,
                        ps.RecvAckBits,
                        msgType,
                        msgId,
                        i,
                        fragCount,
                        payload,
                        offset,
                        count);
                    SendRaw(target, raw);
                    if (reliable)
                    {
                        _pending.Add(new PendingReliable
                        {
                            Seq = seq,
                            Target = target,
                            RawPacket = raw,
                            LastSentAt = now,
                            SendCount = 1
                        });
                    }
                }
            }
            else
            {
                ushort seq = reliable ? NextSeq(ps) : (ushort)0;
                PacketFlags flags = reliable ? PacketFlags.Reliable : PacketFlags.None;
                byte[] raw = Protocol.BuildPacket(
                    flags,
                    seq,
                    ps.LastRecvSeq,
                    ps.RecvAckBits,
                    msgType,
                    payload,
                    0,
                    payload.Length);
                SendRaw(target, raw);
                if (reliable)
                {
                    _pending.Add(new PendingReliable
                    {
                        Seq = seq,
                        Target = target,
                        RawPacket = raw,
                        LastSentAt = now,
                        SendCount = 1
                    });
                }
            }
        }

        private void SendAckOnly(PeerState ps)
        {
            if (!_running || _udp == null || ps == null)
            {
                return;
            }
            byte[] raw = Protocol.BuildPacket(
                PacketFlags.AckOnly,
                0,
                ps.LastRecvSeq,
                ps.RecvAckBits,
                MsgType.Pong,
                null,
                0,
                0);
            SendRaw(ps.EndPoint, raw);
        }

        private void SendRaw(IPEndPoint target, byte[] raw)
        {
            UdpClient udp = _udp;
            if (udp == null || target == null || raw == null)
            {
                return;
            }
            try
            {
                udp.Send(raw, raw.Length, target);
            }
            catch
            {
            }
        }

        public void Tick(double realTimeNow)
        {
            double now = NowSeconds;

            // 1. Drain incoming raw datagrams.
            List<RawDatagram> batch = null;
            lock (_queueLock)
            {
                if (_rawIn.Count > 0)
                {
                    batch = new List<RawDatagram>(_rawIn.Count);
                    while (_rawIn.Count > 0)
                    {
                        batch.Add(_rawIn.Dequeue());
                    }
                }
            }
            if (batch != null)
            {
                for (int i = 0; i < batch.Count; i++)
                {
                    HandleIncoming(batch[i].Remote, batch[i].Data, now);
                }
            }

            // 2. Resend unacknowledged reliable packets every 120ms.
            for (int i = 0; i < _pending.Count; i++)
            {
                PendingReliable pr = _pending[i];
                if (now - pr.LastSentAt >= Protocol.ReliableResendSeconds)
                {
                    pr.LastSentAt = now;
                    pr.SendCount++;
                    SendRaw(pr.Target, pr.RawPacket);
                }
            }

            // 3. Send Ping every 1.0s & check 10.0s timeouts.
            List<string> toDrop = null;
            foreach (KeyValuePair<string, PeerState> kv in _peers)
            {
                PeerState ps = kv.Value;
                if (now - ps.LastPingSentAt >= Protocol.PingIntervalSeconds)
                {
                    ps.LastPingSentAt = now;
                    double stamp = now;
                    byte[] pingPayload = Protocol.EncodePayload(delegate(BinaryWriter bw)
                    {
                        bw.Write(stamp);
                    });
                    SendTo(ps.EndPoint, MsgType.Ping, pingPayload, false);
                }

                if (!ps.TimeoutFired && ps.LastHeardAt > 0 && (now - ps.LastHeardAt >= Protocol.TimeoutSeconds))
                {
                    ps.TimeoutFired = true;
                    lock (_queueLock)
                    {
                        _timeouts.Enqueue(ps.EndPoint);
                    }
                    if (toDrop == null) toDrop = new List<string>();
                    toDrop.Add(kv.Key);
                }
            }

            if (toDrop != null)
            {
                for (int i = 0; i < toDrop.Count; i++)
                {
                    string key = toDrop[i];
                    if (_isHost && _primaryPeer != null && EpKey(_primaryPeer) == key)
                    {
                        _primaryPeer = null;
                    }
                    _peers.Remove(key);
                    RemovePendingForKey(key);
                }
            }
        }

        private void RemovePendingForKey(string key)
        {
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                if (EpKey(_pending[i].Target) == key)
                {
                    _pending.RemoveAt(i);
                }
            }
        }

        private void HandleIncoming(IPEndPoint remote, byte[] data, double now)
        {
            byte version;
            PacketFlags flags;
            ushort seq;
            ushort ack;
            uint ackBits;
            MsgType msgType;
            if (!Protocol.TryParseHeader(data, data.Length, out version, out flags, out seq, out ack, out ackBits, out msgType))
            {
                return;
            }

            PeerState ps = GetOrCreatePeer(remote);
            ps.LastHeardAt = now;
            ps.TimeoutFired = false;

            if (_isHost && (_primaryPeer == null || msgType == MsgType.Hello))
            {
                _primaryPeer = remote;
            }

            // Process ACKs from peer.
            if (ack != 0)
            {
                ProcessAcks(remote, ack, ackBits);
            }

            if ((flags & PacketFlags.AckOnly) != 0)
            {
                return;
            }

            bool reliable = (flags & PacketFlags.Reliable) != 0;
            bool isFragment = (flags & PacketFlags.Fragment) != 0;

            if (reliable)
            {
                RecordReceivedSeq(ps, seq);
                SendAckOnly(ps);

                if (Protocol.IsSeqNewer(ps.NextOrderedSeq, seq))
                {
                    // Duplicate already delivered.
                    return;
                }

                if (!ps.OutOfOrder.ContainsKey(seq))
                {
                    byte[] copy = new byte[data.Length];
                    Buffer.BlockCopy(data, 0, copy, 0, data.Length);
                    ps.OutOfOrder[seq] = copy;
                }

                // Drain contiguous ordered reliable packets.
                int guard = 0;
                while (ps.OutOfOrder.ContainsKey(ps.NextOrderedSeq) && guard < MaxReorderWindow)
                {
                    byte[] orderedPacket = ps.OutOfOrder[ps.NextOrderedSeq];
                    ps.OutOfOrder.Remove(ps.NextOrderedSeq);
                    ps.NextOrderedSeq = (ushort)(ps.NextOrderedSeq + 1);
                    if (ps.NextOrderedSeq == 0) ps.NextOrderedSeq = 1;
                    guard++;

                    byte ov;
                    PacketFlags oflags;
                    ushort oseq, oack;
                    uint oackBits;
                    MsgType otype;
                    if (Protocol.TryParseHeader(orderedPacket, orderedPacket.Length, out ov, out oflags, out oseq, out oack, out oackBits, out otype))
                    {
                        DeliverPacket(ps, otype, (oflags & PacketFlags.Fragment) != 0, true, orderedPacket, now);
                    }
                }
            }
            else
            {
                DeliverPacket(ps, msgType, isFragment, false, data, now);
            }
        }

        private void DeliverPacket(PeerState ps, MsgType msgType, bool isFragment, bool reliable, byte[] data, double now)
        {
            byte[] payload;
            if (isFragment)
            {
                if (data.Length < Protocol.HeaderSize + Protocol.FragmentHeaderSize)
                {
                    return;
                }
                int o = Protocol.HeaderSize;
                uint msgId = (uint)(data[o + 0] | (data[o + 1] << 8) | (data[o + 2] << 16) | (data[o + 3] << 24));
                ushort fragIdx = (ushort)(data[o + 4] | (data[o + 5] << 8));
                ushort fragCount = (ushort)(data[o + 6] | (data[o + 7] << 8));
                if (fragCount == 0 || fragIdx >= fragCount)
                {
                    return;
                }
                int chunkOffset = Protocol.HeaderSize + Protocol.FragmentHeaderSize;
                int chunkLen = data.Length - chunkOffset;

                FragmentBucket bucket;
                if (!ps.Fragments.TryGetValue(msgId, out bucket))
                {
                    bucket = new FragmentBucket
                    {
                        MsgId = msgId,
                        MsgType = msgType,
                        FragCount = fragCount,
                        Parts = new byte[fragCount][],
                        Received = 0,
                        CreatedAt = now
                    };
                    ps.Fragments[msgId] = bucket;
                }
                if (bucket.Parts[fragIdx] == null)
                {
                    byte[] chunk = new byte[chunkLen];
                    Buffer.BlockCopy(data, chunkOffset, chunk, 0, chunkLen);
                    bucket.Parts[fragIdx] = chunk;
                    bucket.Received++;
                }
                if (bucket.Received < bucket.FragCount)
                {
                    return;
                }

                // Reassemble full payload.
                ps.Fragments.Remove(msgId);
                int totalLen = 0;
                for (int i = 0; i < bucket.FragCount; i++) totalLen += bucket.Parts[i].Length;
                payload = new byte[totalLen];
                int pos = 0;
                for (int i = 0; i < bucket.FragCount; i++)
                {
                    Buffer.BlockCopy(bucket.Parts[i], 0, payload, pos, bucket.Parts[i].Length);
                    pos += bucket.Parts[i].Length;
                }
            }
            else
            {
                int pLen = data.Length - Protocol.HeaderSize;
                payload = new byte[pLen];
                if (pLen > 0)
                {
                    Buffer.BlockCopy(data, Protocol.HeaderSize, payload, 0, pLen);
                }
            }

            // Handle internal Ping/Pong directly for exact RTT.
            if (msgType == MsgType.Ping && payload.Length >= 8)
            {
                SendTo(ps.EndPoint, MsgType.Pong, payload, false);
                return;
            }
            if (msgType == MsgType.Pong && payload.Length >= 8)
            {
                double sentAt = BitConverter.ToDouble(payload, 0);
                double rtt = (now - sentAt) * 1000.0;
                if (rtt >= 0.0 && rtt < 60000.0)
                {
                    ps.RttMs = ps.RttMs <= 0.0 ? rtt : (ps.RttMs * 0.7 + rtt * 0.3);
                }
                return;
            }

            lock (_queueLock)
            {
                _decodedIn.Enqueue(new TransportPacket
                {
                    RemoteEndPoint = ps.EndPoint,
                    MsgType = msgType,
                    Payload = payload,
                    Reliable = reliable
                });
            }
        }

        private void ProcessAcks(IPEndPoint remote, ushort ack, uint ackBits)
        {
            string key = EpKey(remote);
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                PendingReliable pr = _pending[i];
                if (EpKey(pr.Target) != key)
                {
                    continue;
                }
                if (pr.Seq == ack)
                {
                    _pending.RemoveAt(i);
                    continue;
                }
                if (Protocol.IsSeqNewer(ack, pr.Seq))
                {
                    int dist = Protocol.SeqDistance(ack, pr.Seq);
                    if (dist >= 1 && dist <= 32)
                    {
                        uint mask = 1u << (dist - 1);
                        if ((ackBits & mask) != 0)
                        {
                            _pending.RemoveAt(i);
                        }
                    }
                }
            }
        }

        private static void RecordReceivedSeq(PeerState ps, ushort seq)
        {
            if (!ps.HasRecvSeq)
            {
                ps.HasRecvSeq = true;
                ps.LastRecvSeq = seq;
                ps.RecvAckBits = 0;
                return;
            }
            if (seq == ps.LastRecvSeq)
            {
                return;
            }
            if (Protocol.IsSeqNewer(seq, ps.LastRecvSeq))
            {
                int diff = Protocol.SeqDistance(seq, ps.LastRecvSeq);
                if (diff <= 32)
                {
                    ps.RecvAckBits = (ps.RecvAckBits << diff) | (1u << (diff - 1));
                }
                else
                {
                    ps.RecvAckBits = 0;
                }
                ps.LastRecvSeq = seq;
            }
            else
            {
                int diff = Protocol.SeqDistance(ps.LastRecvSeq, seq);
                if (diff >= 1 && diff <= 32)
                {
                    ps.RecvAckBits |= (1u << (diff - 1));
                }
            }
        }

        private static ushort NextSeq(PeerState ps)
        {
            ushort seq = ps.NextSendSeq;
            ps.NextSendSeq = (ushort)(seq + 1);
            if (ps.NextSendSeq == 0) ps.NextSendSeq = 1;
            return seq;
        }

        private PeerState GetOrCreatePeer(IPEndPoint ep)
        {
            string key = EpKey(ep);
            PeerState ps;
            if (!_peers.TryGetValue(key, out ps))
            {
                ps = new PeerState
                {
                    EndPoint = ep,
                    LastHeardAt = NowSeconds,
                    LastPingSentAt = NowSeconds
                };
                _peers[key] = ps;
            }
            return ps;
        }

        private static string EpKey(IPEndPoint ep)
        {
            return ep.Address.ToString() + ":" + ep.Port;
        }

        public bool TryDequeue(out TransportPacket packet)
        {
            lock (_queueLock)
            {
                if (_decodedIn.Count > 0)
                {
                    packet = _decodedIn.Dequeue();
                    return true;
                }
            }
            packet = default(TransportPacket);
            return false;
        }

        public bool TryDequeueTimeout(out IPEndPoint timedOutEndPoint)
        {
            lock (_queueLock)
            {
                if (_timeouts.Count > 0)
                {
                    timedOutEndPoint = _timeouts.Dequeue();
                    return true;
                }
            }
            timedOutEndPoint = null;
            return false;
        }
    }
}
