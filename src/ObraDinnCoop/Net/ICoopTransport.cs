using System;
using System.Net;

namespace ObraDinnCoop.Net
{
    public struct TransportPacket
    {
        public IPEndPoint RemoteEndPoint;
        public MsgType MsgType;
        public byte[] Payload;
        public bool Reliable;
    }

    public interface ICoopTransport : IDisposable
    {
        bool IsOpen { get; }
        bool IsHost { get; }
        double RttMs { get; }
        int LocalPort { get; }
        IPEndPoint PeerEndPoint { get; }

        /// <summary>"udp" or "steam".</summary>
        string Kind { get; }
        string DescribePeer(IPEndPoint peer);

        void Stop();

        void Send(MsgType msgType, byte[] payload, bool reliable);
        void SendTo(IPEndPoint target, MsgType msgType, byte[] payload, bool reliable);
        void SendDisconnect();

        void Tick(double realTimeNow);
        bool TryDequeue(out TransportPacket packet);
        bool TryDequeueTimeout(out IPEndPoint timedOutEndPoint);
    }
}
