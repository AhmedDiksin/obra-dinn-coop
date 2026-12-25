using System;
using System.IO;
using System.Text;

namespace ObraDinnCoop.Net
{
    public enum MsgType : byte
    {
        Hello = 0x01,
        Welcome = 0x02,
        Ping = 0x03,
        Pong = 0x04,
        Disconnect = 0x05,

        PlayerPose = 0x10,
        CluePing = 0x11,
        ChatMessage = 0x12,

        FullSnapshot = 0x20,
        RequestResync = 0x21,

        FateEditRequest = 0x30,
        FateStateBroadcast = 0x31,
        BookmarkUpdate = 0x32,
        BookRevealUpdate = 0x33,
        BookRevealReady = 0x34,
        BookPageUpdate = 0x35,
        BookFocusUpdate = 0x36,
        BookPing = 0x37,

        SceneTransitionRequest = 0x40,
        SceneTransitionCommand = 0x41,
        MomentVisitUpdate = 0x42,
        GhostRevealSync = 0x43,
        MemorySyncState = 0x44,

        WorldPropUpdate = 0x50,
        InventoryAndStatUpdate = 0x51
    }

    [Flags]
    public enum PacketFlags : byte
    {
        None = 0,
        Reliable = 1,
        AckOnly = 2,
        Fragment = 4
    }

    public static class Protocol
    {
        public const ushort Magic = 0x4F44; // "OD"
        public const byte Version = 1;
        public const int HeaderSize = 13;
        public const int FragmentHeaderSize = 8; // uint msgId + ushort fragIdx + ushort fragCount
        public const int MaxFragmentPayload = 1000;

        public const double ReliableResendSeconds = 0.120;
        public const double PingIntervalSeconds = 1.0;
        public const double TimeoutSeconds = 10.0;

        public static bool IsSeqNewer(ushort a, ushort b)
        {
            return (a != b) && (((ushort)(a - b)) < 32768);
        }

        public static int SeqDistance(ushort newer, ushort older)
        {
            return (int)(ushort)(newer - older);
        }

        public static byte[] BuildPacket(
            PacketFlags flags,
            ushort seq,
            ushort ack,
            uint ackBits,
            MsgType msgType,
            byte[] payload,
            int payloadOffset,
            int payloadCount)
        {
            int total = HeaderSize + payloadCount;
            byte[] buf = new byte[total];
            buf[0] = (byte)(Magic & 0xFF);
            buf[1] = (byte)((Magic >> 8) & 0xFF);
            buf[2] = Version;
            buf[3] = (byte)flags;
            buf[4] = (byte)(seq & 0xFF);
            buf[5] = (byte)((seq >> 8) & 0xFF);
            buf[6] = (byte)(ack & 0xFF);
            buf[7] = (byte)((ack >> 8) & 0xFF);
            buf[8] = (byte)(ackBits & 0xFF);
            buf[9] = (byte)((ackBits >> 8) & 0xFF);
            buf[10] = (byte)((ackBits >> 16) & 0xFF);
            buf[11] = (byte)((ackBits >> 24) & 0xFF);
            buf[12] = (byte)msgType;
            if (payload != null && payloadCount > 0)
            {
                Buffer.BlockCopy(payload, payloadOffset, buf, HeaderSize, payloadCount);
            }
            return buf;
        }

        public static byte[] BuildFragmentPacket(
            PacketFlags flags,
            ushort seq,
            ushort ack,
            uint ackBits,
            MsgType msgType,
            uint msgId,
            ushort fragIdx,
            ushort fragCount,
            byte[] payload,
            int payloadOffset,
            int payloadCount)
        {
            int total = HeaderSize + FragmentHeaderSize + payloadCount;
            byte[] buf = new byte[total];
            buf[0] = (byte)(Magic & 0xFF);
            buf[1] = (byte)((Magic >> 8) & 0xFF);
            buf[2] = Version;
            buf[3] = (byte)(flags | PacketFlags.Fragment);
            buf[4] = (byte)(seq & 0xFF);
            buf[5] = (byte)((seq >> 8) & 0xFF);
            buf[6] = (byte)(ack & 0xFF);
            buf[7] = (byte)((ack >> 8) & 0xFF);
            buf[8] = (byte)(ackBits & 0xFF);
            buf[9] = (byte)((ackBits >> 8) & 0xFF);
            buf[10] = (byte)((ackBits >> 16) & 0xFF);
            buf[11] = (byte)((ackBits >> 24) & 0xFF);
            buf[12] = (byte)msgType;

            int o = HeaderSize;
            buf[o + 0] = (byte)(msgId & 0xFF);
            buf[o + 1] = (byte)((msgId >> 8) & 0xFF);
            buf[o + 2] = (byte)((msgId >> 16) & 0xFF);
            buf[o + 3] = (byte)((msgId >> 24) & 0xFF);
            buf[o + 4] = (byte)(fragIdx & 0xFF);
            buf[o + 5] = (byte)((fragIdx >> 8) & 0xFF);
            buf[o + 6] = (byte)(fragCount & 0xFF);
            buf[o + 7] = (byte)((fragCount >> 8) & 0xFF);

            if (payload != null && payloadCount > 0)
            {
                Buffer.BlockCopy(payload, payloadOffset, buf, HeaderSize + FragmentHeaderSize, payloadCount);
            }
            return buf;
        }

        public static bool TryParseHeader(
            byte[] buf,
            int length,
            out byte version,
            out PacketFlags flags,
            out ushort seq,
            out ushort ack,
            out uint ackBits,
            out MsgType msgType)
        {
            version = 0;
            flags = PacketFlags.None;
            seq = 0;
            ack = 0;
            ackBits = 0;
            msgType = 0;

            if (buf == null || length < HeaderSize)
            {
                return false;
            }
            ushort magic = (ushort)(buf[0] | (buf[1] << 8));
            if (magic != Magic)
            {
                return false;
            }
            version = buf[2];
            if (version != Version)
            {
                return false;
            }
            flags = (PacketFlags)buf[3];
            seq = (ushort)(buf[4] | (buf[5] << 8));
            ack = (ushort)(buf[6] | (buf[7] << 8));
            ackBits = (uint)(buf[8] | (buf[9] << 8) | (buf[10] << 16) | (buf[11] << 24));
            msgType = (MsgType)buf[12];
            return true;
        }

        public static byte[] EncodePayload(Action<BinaryWriter> writer)
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter bw = new BinaryWriter(ms, Encoding.UTF8))
            {
                writer(bw);
                bw.Flush();
                return ms.ToArray();
            }
        }
    }
}
