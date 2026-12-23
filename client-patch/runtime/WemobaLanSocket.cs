using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using LitJson;

namespace WemobaLan
{
    public sealed class WemobaLanSocket
    {
        private static readonly MethodInfo InternalSocketConnectMethod = typeof(Socket).GetMethod(
            "Connect",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
            null,
            new Type[] { typeof(EndPoint), typeof(bool) },
            null
        );

        private static readonly byte[] EmptyPayload = new byte[0];

        private const int CONNECT_TIMEOUT_MS = 5000;
        private const int MAX_OUTBOX_FRAMES = 4096;
        private const int MAX_INBOX_PACKETS = 4096;
        private const long HEARTBEAT_INTERVAL_MS = 4500L;
        private const long HEARTBEAT_TIMEOUT_MS = 20000L;
        private const long RESUME_PROBE_TIMEOUT_MS = 3500L;

        private readonly object _sync = new object();
        private Socket _socket;
        private Thread _recvThread;
        private Thread _sendThread;
        private volatile bool _running;
        private volatile bool _connected;
        private volatile bool _connecting;
        private int _connectGen = 0;

        private readonly Queue<RawWirePacket> _inbox = new Queue<RawWirePacket>();
        private readonly Queue<byte[]> _outbox = new Queue<byte[]>();

        private string _host = "moba.920xingke.com";
        private int _port = 19100;
        private string _lastError = "";
        private volatile int _rttMs;
        private int _pingSeq;
        private long _lastPingSentMs;
        private long _lastRecvMs;
        private long _resumePongDeadlineMs;
        private bool _disconnectNotified;
        private volatile bool _pausedInBackground;

        public bool IsConnected { get { return _connected; } }
        public bool IsConnecting { get { return _connecting; } }
        public int RttMs { get { return _rttMs; } }
        public string Host { get { return _host; } }
        public int Port { get { return _port; } }

        public string GetLastError()
        {
            lock (_sync) { return _lastError; }
        }

        public void SetBackgroundPaused(bool paused)
        {
            _pausedInBackground = paused;
            if (paused)
            {
                lock (_sync)
                {
                    _resumePongDeadlineMs = 0;
                }
            }
        }

        public void OnResumeFromBackground()
        {
            _pausedInBackground = false;
            if (!_connected || !_running) return;

            long now = LanProtocol.NowUnixMs();
            int seqToSend = 0;
            lock (_sync)
            {
                if (!_connected || !_running || _socket == null) return;
                if (_resumePongDeadlineMs == 0)
                {
                    _resumePongDeadlineMs = now + RESUME_PROBE_TIMEOUT_MS;
                }
                _lastPingSentMs = now;
                _pingSeq++;
                seqToSend = _pingSeq;
            }
            JsonData ping = new JsonData();
            ping["client_ts"] = now;
            ping["seq"] = seqToSend;
            ping["last_rtt_ms"] = _rttMs;
            SendJson(MsgType.PING, ping);
        }

        public void ConnectAsync(string host, int port)
        {
            Disconnect();

            _host = string.IsNullOrEmpty(host) ? "moba.920xingke.com" : host.Trim();
            _port = (port > 0 && port <= 65535) ? port : 19100;

            int myGen = Interlocked.Increment(ref _connectGen);
            lock (_sync)
            {
                _lastError = "";
                _inbox.Clear();
                _outbox.Clear();
                _lastPingSentMs = 0;
                _lastRecvMs = 0;
                _resumePongDeadlineMs = 0;
                _disconnectNotified = false;
            }

            _running = true;
            _connecting = true;
            _connected = false;

            Thread connectThread = new Thread(ConnectWorker);
            connectThread.IsBackground = true;
            connectThread.Name = "WemobaLanConnect";
            connectThread.Start(myGen);
        }

        private void ConnectWorker(object state)
        {
            int myGen = (int)state;
            try
            {
                IPAddress[] addrs = ResolveCandidateAddresses(_host);
                if (addrs == null || addrs.Length == 0)
                {
                    throw new InvalidOperationException("无法解析联机服务器地址");
                }

                if (InternalSocketConnectMethod == null)
                {
                    throw new InvalidOperationException("网络组件初始化失败");
                }

                Socket connectedSock = null;
                Exception lastEx = null;

                for (int i = 0; i < addrs.Length; i++)
                {
                    if (!_running || myGen != _connectGen)
                    {
                        return;
                    }

                    IPAddress ipAddr = addrs[i];
                    Socket sock = null;
                    Timer timeoutTimer = null;
                    bool timedOut = false;

                    try
                    {
                        sock = new Socket(ipAddr.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                        sock.NoDelay = true;
                        IPEndPoint ep = new IPEndPoint(ipAddr, _port);

                        Socket localSock = sock;
                        timeoutTimer = new Timer(delegate(object _)
                        {
                            timedOut = true;
                            try { localSock.Close(); } catch { }
                        }, null, CONNECT_TIMEOUT_MS, -1);

                        try
                        {
                            InternalSocketConnectMethod.Invoke(sock, new object[] { ep, false });
                        }
                        catch (TargetInvocationException tie)
                        {
                            if (tie.InnerException != null) throw tie.InnerException;
                            throw;
                        }
                        finally
                        {
                            if (timeoutTimer != null)
                            {
                                timeoutTimer.Dispose();
                                timeoutTimer = null;
                            }
                        }

                        if (timedOut)
                        {
                            throw new SocketException((int)SocketError.TimedOut);
                        }

                        sock.NoDelay = true;
                        connectedSock = sock;
                        break;
                    }
                    catch (Exception ex)
                    {
                        lastEx = ex;
                        if (timeoutTimer != null)
                        {
                            try { timeoutTimer.Dispose(); } catch { }
                        }
                        if (sock != null)
                        {
                            try { sock.Close(); } catch { }
                        }
                    }
                }

                if (connectedSock == null)
                {
                    throw (lastEx != null) ? lastEx : new SocketException((int)SocketError.HostNotFound);
                }

                if (!_running || myGen != _connectGen)
                {
                    try { connectedSock.Close(); } catch { }
                    return;
                }

                lock (_sync)
                {
                    if (!_running || myGen != _connectGen)
                    {
                        try { connectedSock.Close(); } catch { }
                        return;
                    }
                    _socket = connectedSock;
                    _connected = true;
                    _connecting = false;
                    _lastPingSentMs = 0;
                    _lastRecvMs = LanProtocol.NowUnixMs();
                    _resumePongDeadlineMs = 0;
                }

                _recvThread = new Thread(ReceiveLoop);
                _recvThread.IsBackground = true;
                _recvThread.Name = "WemobaLanRecv";
                _recvThread.Start(connectedSock);

                _sendThread = new Thread(SendLoop);
                _sendThread.IsBackground = true;
                _sendThread.Name = "WemobaLanSend";
                _sendThread.Start(connectedSock);
            }
            catch (Exception ex)
            {
                lock (_sync)
                {
                    if (myGen == _connectGen)
                    {
                        _lastError = SanitizeError(ex.Message);
                        _connected = false;
                        _connecting = false;
                        _running = false;
                    }
                }
            }
        }

        private static IPAddress[] ResolveCandidateAddresses(string host)
        {
            IPAddress parsed;
            if (IPAddress.TryParse(host, out parsed))
            {
                return new IPAddress[] { parsed };
            }

            IPHostEntry entry = Dns.GetHostEntry(host);
            if (entry == null || entry.AddressList == null || entry.AddressList.Length == 0)
            {
                return new IPAddress[0];
            }

            List<IPAddress> ordered = new List<IPAddress>(entry.AddressList.Length);
            for (int i = 0; i < entry.AddressList.Length; i++)
            {
                if (entry.AddressList[i].AddressFamily == AddressFamily.InterNetwork)
                {
                    ordered.Add(entry.AddressList[i]);
                }
            }
            for (int i = 0; i < entry.AddressList.Length; i++)
            {
                if (entry.AddressList[i].AddressFamily == AddressFamily.InterNetworkV6)
                {
                    ordered.Add(entry.AddressList[i]);
                }
            }
            return ordered.ToArray();
        }

        private static string SanitizeError(string msg)
        {
            if (string.IsNullOrEmpty(msg)) return "网络连接失败";
            string s = msg.Replace("42.194.211.103", "***").Replace("moba.920xingke.com", "***");
            if (!string.IsNullOrEmpty(WemobaLanSession.ServerHost)) s = s.Replace(WemobaLanSession.ServerHost, "***");
            if (!string.IsNullOrEmpty(WemobaLanSession.CreateRoomSecret)) s = s.Replace(WemobaLanSession.CreateRoomSecret, "***");
            return s;
        }

        public void Disconnect()
        {
            Interlocked.Increment(ref _connectGen);
            _running = false;
            _connecting = false;
            _connected = false;

            Socket sock = null;
            lock (_sync)
            {
                sock = _socket;
                _socket = null;
                _outbox.Clear();
                _lastRecvMs = 0;
                _resumePongDeadlineMs = 0;
                _disconnectNotified = false;
                Monitor.Pulse(_sync);
            }

            if (sock != null)
            {
                try { sock.Close(); } catch { }
            }
        }

        public void SendRawFrame(byte[] wireFrame)
        {
            if (wireFrame == null || wireFrame.Length == 0)
            {
                return;
            }
            Socket faultSock = null;
            lock (_sync)
            {
                if (!_connected || !_running || _socket == null)
                {
                    return;
                }
                if (_outbox.Count >= MAX_OUTBOX_FRAMES)
                {
                    faultSock = _socket;
                }
                else
                {
                    _outbox.Enqueue(wireFrame);
                    Monitor.Pulse(_sync);
                }
            }
            if (faultSock != null)
            {
                OnSocketFault(faultSock, "发送队列溢出，正在重连");
            }
        }

        public void SendJson(byte msgType, JsonData data)
        {
            byte[] frame = LanProtocol.EncodeJsonWireFrame(msgType, data);
            SendRawFrame(frame);
        }

        public void TickHeartbeat()
        {
            if (!_connected || !_running) return;
            long now = LanProtocol.NowUnixMs();
            int seqToSend = 0;
            Socket timeoutSock = null;
            string timeoutReason = null;
            lock (_sync)
            {
                if (!_connected || !_running || _socket == null) return;
                if (!_pausedInBackground)
                {
                    if (_resumePongDeadlineMs > 0 && now > _resumePongDeadlineMs)
                    {
                        timeoutSock = _socket;
                        timeoutReason = "后台恢复连接超时，正在重连";
                    }
                    else if (_lastRecvMs > 0 && now - _lastRecvMs > HEARTBEAT_TIMEOUT_MS)
                    {
                        timeoutSock = _socket;
                        timeoutReason = "服务器心跳响应超时，正在重连";
                    }
                }
                if (timeoutSock == null)
                {
                    if (now - _lastPingSentMs < HEARTBEAT_INTERVAL_MS)
                    {
                        return;
                    }
                    _lastPingSentMs = now;
                    _pingSeq++;
                    seqToSend = _pingSeq;
                }
            }
            if (timeoutSock != null)
            {
                OnSocketFault(timeoutSock, timeoutReason);
                return;
            }
            JsonData ping = new JsonData();
            ping["client_ts"] = now;
            ping["seq"] = seqToSend;
            ping["last_rtt_ms"] = _rttMs;
            SendJson(MsgType.PING, ping);
        }

        public void RecordPong(long clientTs)
        {
            long now = LanProtocol.NowUnixMs();
            lock (_sync)
            {
                _lastRecvMs = now;
                _resumePongDeadlineMs = 0;
            }
            if (clientTs > 0)
            {
                long rtt = now - clientTs;
                if (rtt < 0) rtt = 0;
                if (rtt > 9999) rtt = 9999;
                _rttMs = (int)rtt;
            }
        }

        public int DrainPackets(List<RawWirePacket> dest, int maxCount)
        {
            int count = 0;
            lock (_sync)
            {
                while (_inbox.Count > 0 && count < maxCount)
                {
                    dest.Add(_inbox.Dequeue());
                    count++;
                }
            }
            return count;
        }

        public bool ConsumeUnexpectedDisconnectFlag()
        {
            lock (_sync)
            {
                if (_disconnectNotified)
                {
                    _disconnectNotified = false;
                    return true;
                }
                return false;
            }
        }

        private void SendLoop(object state)
        {
            Socket sock = (Socket)state;
            try
            {
                while (_running && _connected)
                {
                    byte[] next = null;
                    lock (_sync)
                    {
                        if (_outbox.Count == 0 && _running && _connected)
                        {
                            Monitor.Wait(_sync, 100);
                        }
                        if (_outbox.Count > 0)
                        {
                            next = _outbox.Dequeue();
                        }
                    }

                    if (next == null)
                    {
                        TickHeartbeat();
                        continue;
                    }

                    int sentTotal = 0;
                    while (sentTotal < next.Length)
                    {
                        int n = sock.Send(next, sentTotal, next.Length - sentTotal, SocketFlags.None);
                        if (n <= 0)
                        {
                            throw new SocketException();
                        }
                        sentTotal += n;
                    }
                }
            }
            catch (Exception ex)
            {
                OnSocketFault(sock, ex.Message);
            }
        }

        private void ReceiveLoop(object state)
        {
            Socket sock = (Socket)state;
            byte[] headerBuf = new byte[4];
            byte[] msgTypeBuf = new byte[1];
            try
            {
                while (_running && _connected)
                {
                    if (!ReadExact(sock, headerBuf, 0, 4))
                    {
                        OnSocketFault(sock, "服务器连接已断开");
                        return;
                    }

                    uint bodyLen = LanProtocol.ReadUInt32BE(headerBuf, 0);
                    if (bodyLen < 1 || bodyLen > LanProtocol.MAX_PACKET_LENGTH)
                    {
                        OnSocketFault(sock, "非法分帧长度");
                        return;
                    }

                    // Single-allocation direct read: read 1-byte msgType, then read payloadLen directly into payload
                    if (!ReadExact(sock, msgTypeBuf, 0, 1))
                    {
                        OnSocketFault(sock, "读取消息类型时连接中断");
                        return;
                    }

                    byte msgType = msgTypeBuf[0];
                    int payloadLen = (int)bodyLen - 1;
                    byte[] payload;
                    if (payloadLen > 0)
                    {
                        payload = new byte[payloadLen];
                        if (!ReadExact(sock, payload, 0, payloadLen))
                        {
                            OnSocketFault(sock, "读取消息体时连接中断");
                            return;
                        }
                    }
                    else
                    {
                        payload = EmptyPayload;
                    }

                    bool overflow = false;
                    long recvNow = LanProtocol.NowUnixMs();
                    lock (_sync)
                    {
                        _lastRecvMs = recvNow;
                        _resumePongDeadlineMs = 0;
                        if (_inbox.Count >= MAX_INBOX_PACKETS)
                        {
                            if (_pausedInBackground && msgType == MsgType.FRAME_BROADCAST)
                            {
                                continue;
                            }
                            overflow = true;
                        }
                        else
                        {
                            _inbox.Enqueue(new RawWirePacket(msgType, payload));
                        }
                    }
                    if (overflow)
                    {
                        OnSocketFault(sock, "接收缓冲溢出，正在重连");
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                OnSocketFault(sock, ex.Message);
            }
        }

        private static bool ReadExact(Socket sock, byte[] buf, int offset, int count)
        {
            int readTotal = 0;
            while (readTotal < count)
            {
                int n = sock.Receive(buf, offset + readTotal, count - readTotal, SocketFlags.None);
                if (n <= 0)
                {
                    return false;
                }
                readTotal += n;
            }
            return true;
        }

        private void OnSocketFault(Socket faultSock, string reason)
        {
            bool notify = false;
            lock (_sync)
            {
                if (_socket == faultSock && _running)
                {
                    _lastError = SanitizeError(reason ?? "连接中断");
                    _connected = false;
                    _connecting = false;
                    _running = false;
                    _socket = null;
                    _lastRecvMs = 0;
                    _resumePongDeadlineMs = 0;
                    _disconnectNotified = true;
                    Monitor.Pulse(_sync);
                    notify = true;
                }
            }
            if (notify)
            {
                try { faultSock.Close(); } catch { }
            }
        }
    }
}
