using System;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;

namespace WemobaLan
{
    internal static partial class WemobaVoiceClient
    {
        static readonly MethodInfo Connect = typeof(Socket).GetMethod("Connect",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null,
            new Type[] { typeof(EndPoint), typeof(bool) }, null);

        static IPAddress Resolve(string host, bool refresh)
        {
            IPAddress tcp = WemobaLanSession.Socket.LastConnectedIpv4;
            if (tcp != null && !refresh) return tcp;
            IPAddress ip;
            if (IPAddress.TryParse(host, out ip)) return ip.AddressFamily == AddressFamily.InterNetwork ? ip : null;
            // Unity's stripped System.dll omits Dns.GetHostAddresses.
            IPAddress[] list = Dns.GetHostEntry(host).AddressList;
            IPAddress first = null;
            for (int i = 0; i < list.Length; ++i)
            {
                if (list[i].Equals(tcp)) return tcp;
                if (first == null && list[i].AddressFamily == AddressFamily.InterNetwork) first = list[i];
            }
            return first;
        }

        static void Network(object state)
        {
            Session s = (Session)state;
            byte[] rx = new byte[256];
            bool refresh = false;
            while (s.Running)
            {
                if (!s.Play && !s.Capture) { Thread.Sleep(100); continue; }
                Socket socket = null;
                try
                {
                    bool retryDns = refresh;
                    refresh = false;
                    IPAddress ip = Resolve(s.Host, retryDns);
                    if (ip == null) { Thread.Sleep(1000); continue; }
                    if (!s.Running) return;
                    socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReceiveTimeout, 400);
                    socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.SendTimeout, 400);
                    // Only the two-argument internal overload survives stripping, as in WemobaLanSocket.
                    Connect.Invoke(socket, new object[] { new IPEndPoint(ip, s.Port), false });
                    s.LastAck = Environment.TickCount;
                    int last = unchecked(s.LastAck - 3000);
                    lock (s.SendLock) s.Transport = socket;
                    while (s.Running && (s.Capture || s.Play))
                    {
                        int now = Environment.TickCount;
                        if (unchecked(now - s.LastAck) > 12000) { refresh = true; break; }
                        if (unchecked(now - last) >= 3000)
                        {
                            s.Heartbeat[3] = 0;
                            s.Heartbeat[14] = (byte)s.Slot;
                            lock (s.SendLock) socket.Send(s.Heartbeat, 0, 16, SocketFlags.None);
                            last = now;
                        }
                        if (socket.Poll(400000, SelectMode.SelectRead))
                            Receive(s, rx, socket.Receive(rx, 0, rx.Length, SocketFlags.None));
                    }
                }
                catch (SocketException) { s.Acked = false; }
                catch (TargetInvocationException e)
                {
                    if (!(e.InnerException is SocketException)) throw;
                    s.Acked = false;
                }
                finally
                {
                    lock (s.SendLock)
                    {
                        s.Transport = null;
                        s.Acked = false;
                        if (socket != null) socket.Close();
                    }
                }
                if (s.Running && (s.Play || s.Capture)) Thread.Sleep(1000);
            }
        }

        static void Receive(Session s, byte[] p, int length)
        {
            if (length < 16 || p[0] != 0x57 || p[1] != 0x56 || p[3] != 0 || p[14] >= 10) return;
            for (int i = 4; i < 12; ++i) if (p[i] != 0) return;
            if (p[2] == 3 && length == 16)
            {
                s.LastAck = Environment.TickCount;
                s.Acked = true;
            }
            else if (s.Play && p[2] == 2 && length == 180 && (p[15] & 0x8f) == 0x81)
            {
                lock (s.Mixer)
                {
                    if (p[14] != s.Slot && (s.TeamMask & (1 << p[14])) != 0)
                        s.Mixer.Receive(p[14], p);
                }
            }
        }

        internal static void SendAudio(Session s, WemobaVoiceAndroidAudio.Device recorder, short[] pcm)
        {
            Socket socket = s.Transport;
            if (!s.Capture || socket == null) return;
            byte[] p = s.Audio;
            WemobaVoiceCodec.Encode(pcm, p);
            p[3] = 0;
            p[12] = (byte)s.Sequence;
            p[13] = (byte)(s.Sequence++ >> 8);
            p[14] = (byte)s.Slot;
            lock (s.SendLock)
            {
                if (!s.Capture || !s.Running || recorder != s.Recorder || socket != s.Transport) return;
                try
                {
                    if (socket.Send(p, 0, 180, SocketFlags.None) == 180) s.LastLocal = Environment.TickCount;
                }
                catch (SocketException) { s.Acked = false; }
            }
        }
    }
}
