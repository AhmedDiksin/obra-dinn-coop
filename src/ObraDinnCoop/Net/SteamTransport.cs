using System;
using System.Net;
using ObraDinnCoop.Steam;

namespace ObraDinnCoop.Net
{
    /// <summary>
    /// Datagram link through Valve's relay (ISteamNetworkingMessages): no IP addresses, no port forwarding.
    ///
    /// Remotes are represented as IPEndPoints so the shared reliability and session code need no special cases:
    /// the address is the 32-bit Steam account id, and the port is a random id the guest picks per connection.
    /// Without that id, a guest who rejoins under the same SteamID would look like the old connection, and
    /// their restarted sequence numbers would be dropped as duplicates.
    /// </summary>
    public sealed class SteamTransport : ReliableTransport
    {
        private const int Channel = 0;
        private const int ConnectionIdSize = 2;
        private const ulong IndividualAccountBase = 0x0110000100000000UL; // public universe, individual, desktop

        private readonly IntPtr[] _inbox = new IntPtr[64];
        private bool _open;

        public override bool IsOpen
        {
            get { return _open && SteamService.IsReady; }
        }

        public override string Kind
        {
            get { return "steam"; }
        }

        public override int LocalPort
        {
            get { return 0; }
        }

        public void StartHost()
        {
            Open(null);
            _open = true;
            Plugin.LogInfo("SteamTransport hosting.");
        }

        public void StartClient(ulong hostSteamId)
        {
            Open(ToEndPoint(hostSteamId, (ushort)new Random().Next(1, 65536)));
            _open = true;
            Plugin.LogInfo("SteamTransport connecting to the lobby host.");
        }

        public override void Stop()
        {
            // The P2P session is left to idle out: closing it here would discard the goodbye still in flight.
            _open = false;
            Close();
        }

        public override string DescribePeer(IPEndPoint peer)
        {
            return "Steam user " + ToSteamId(peer);
        }

        public static ulong ToSteamId(IPEndPoint peer)
        {
            byte[] b = peer.Address.GetAddressBytes();
            return IndividualAccountBase | (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        }

        private static IPEndPoint ToEndPoint(ulong steamId, ushort connectionId)
        {
            uint account = (uint)steamId;
            byte[] b = new byte[] { (byte)(account >> 24), (byte)(account >> 16), (byte)(account >> 8), (byte)account };
            return new IPEndPoint(new IPAddress(b), connectionId);
        }

        protected override void SendRaw(IPEndPoint target, byte[] raw)
        {
            if (!IsOpen)
            {
                return;
            }
            byte[] framed = new byte[raw.Length + ConnectionIdSize];
            framed[0] = (byte)target.Port;
            framed[1] = (byte)(target.Port >> 8);
            Buffer.BlockCopy(raw, 0, framed, ConnectionIdSize, raw.Length);
            SteamNative.SendMessage(ToSteamId(target), framed, framed.Length, Channel);
        }

        protected override void ReceiveAll()
        {
            if (!IsOpen)
            {
                return;
            }
            int count;
            do
            {
                count = SteamNative.ReceiveMessages(Channel, _inbox);
                for (int i = 0; i < count; i++)
                {
                    ulong sender;
                    byte[] framed = SteamNative.TakeMessage(_inbox[i], out sender);
                    if (framed.Length <= ConnectionIdSize || !SteamService.IsAllowedPeer(sender))
                    {
                        continue;
                    }
                    IPEndPoint remote = ToEndPoint(sender, (ushort)(framed[0] | framed[1] << 8));
                    if (!IsHost && !remote.Equals(PeerEndPoint))
                    {
                        continue; // Leftovers from an earlier connection to the same host.
                    }
                    byte[] raw = new byte[framed.Length - ConnectionIdSize];
                    Buffer.BlockCopy(framed, ConnectionIdSize, raw, 0, raw.Length);
                    HandleDatagram(remote, raw);
                }
            }
            while (count == _inbox.Length);
        }
    }
}
