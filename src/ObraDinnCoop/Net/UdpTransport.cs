using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace ObraDinnCoop.Net
{
    /// <summary>Direct IP link over a UDP socket.</summary>
    public sealed class UdpTransport : ReliableTransport
    {
        private const int SIO_UDP_CONNRESET = unchecked((int)0x9800000C);

        private struct RawDatagram
        {
            public IPEndPoint Remote;
            public byte[] Data;
        }

        private readonly object _queueLock = new object();
        private readonly Queue<RawDatagram> _rawIn = new Queue<RawDatagram>();

        private UdpClient _udp;
        private Thread _recvThread;
        private volatile bool _running;
        private int _localPort;

        public override bool IsOpen
        {
            get { return _running && _udp != null; }
        }

        public override string Kind
        {
            get { return "udp"; }
        }

        public override int LocalPort
        {
            get { return _localPort; }
        }

        public void StartHost(int port)
        {
            Stop();
            Open(null);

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
            IPEndPoint remote = new IPEndPoint(ResolveHost(host), port);
            Open(remote);

            UdpClient udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            ConfigureSocket(udp);
            _udp = udp;
            _localPort = ((IPEndPoint)udp.Client.LocalEndPoint).Port;

            StartReceiveLoop();
            Plugin.LogInfo("UdpTransport client bound to UDP " + _localPort + " -> " + remote);
        }

        public override void Stop()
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
            }
            Close();
            _localPort = 0;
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

        protected override void SendRaw(IPEndPoint target, byte[] raw)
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

        protected override void ReceiveAll()
        {
            RawDatagram[] batch;
            lock (_queueLock)
            {
                if (_rawIn.Count == 0)
                {
                    return;
                }
                batch = _rawIn.ToArray();
                _rawIn.Clear();
            }
            for (int i = 0; i < batch.Length; i++)
            {
                HandleDatagram(batch[i].Remote, batch[i].Data);
            }
        }
    }
}
