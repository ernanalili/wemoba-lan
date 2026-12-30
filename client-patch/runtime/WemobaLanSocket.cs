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
        private sealed class ConnectAttemptState
        {
            public int Gen;
            public string Host;
            public int Port;
        }

        private static readonly MethodInfo InternalSocketConnectMethod = typeof(Socket).GetMethod(
            "Connect",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
            null,
            new Type[] { typeof(EndPoint), typeof(bool) },
            null
        );

        private static readonly byte[] EmptyPayload = new byte[0];

        private sealed class DnsInFlightLookup
        {
            public readonly object Sync = new object();
            public string Host;
            public IPHostEntry Entry;
            public Exception Error;
            public bool Completed;
            public int WaiterCount;
        }

        private static readonly object _dnsCacheSync = new object();
        private static string _lastResolvedHost = "";
        private static IPAddress[] _lastResolvedAddrs = null;
        private static long _lastResolvedAtMs = 0L;
        private static int _cachedConnectFailures = 0;
        private static DnsInFlightLookup _inFlightDns = null;

        private const int CONNECT_TIMEOUT_MS = 5000;
        private const int SEND_TIMEOUT_MS = 10000;
        private const long DNS_CACHE_TTL_MS = 300000L;
        private const int MAX_OUTBOX_FRAMES = 4096;
        private const int MAX_INBOX_PACKETS = 4096;
        private const int INBOX_CONTROL_RESERVE = 64;
        private const long HEARTBEAT_INTERVAL_MS = 4500L;
        private const long HEARTBEAT_TIMEOUT_MS = 20000L;
        private const long RESUME_PROBE_TIMEOUT_MS = 3500L;
        private const long FAST_BATTLE_PING_PROBE_MS = 2500L;
        private const long FAST_BATTLE_BLACKHOLE_TIMEOUT_MS = 6500L;
        private const long FAST_BATTLE_PING_COOLDOWN_MS = 1200L;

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
        private bool _resumeProbePingSent;
        private bool _disconnectNotified;
        private volatile bool _pausedInBackground;
        private volatile bool _fastBattleWatchdog;
        private long _resumeProbeSentAtMs;

        public bool IsConnected { get { return _connected; } }
        private volatile IPAddress _lastConnectedIpv4;
        internal IPAddress LastConnectedIpv4 { get { return _lastConnectedIpv4; } }
        public bool IsConnecting { get { return _connecting; } }
        public int RttMs { get { return _rttMs; } }
        public string Host { get { return _host; } }
        public int Port { get { return _port; } }
        public int InboxCount
        {
            get { lock (_sync) { return _inbox.Count; } }
        }

        public void SetFastBattleWatchdog(bool inActiveBattle)
        {
            _fastBattleWatchdog = inActiveBattle;
        }

        public string GetLastError()
        {
            lock (_sync) { return _lastError; }
        }

        public void SetBackgroundPaused(bool paused)
        {
            lock (_sync)
            {
                bool wasPaused = _pausedInBackground;
                _pausedInBackground = paused;
                if (paused)
                {
                    _resumePongDeadlineMs = 0;
                    _resumeProbePingSent = false;
                    _resumeProbeSentAtMs = 0;
                }
                else if (wasPaused && _connected && _running && _socket != null)
                {
                    if (_resumePongDeadlineMs == 0)
                    {
                        long now = LanProtocol.NowUnixMs();
                        _resumePongDeadlineMs = now + RESUME_PROBE_TIMEOUT_MS;
                        _resumeProbeSentAtMs = now;
                        _resumeProbePingSent = false;
                    }
                }
            }
        }

        public void OnResumeFromBackground()
        {
            long now = LanProtocol.NowUnixMs();
            int seqToSend = 0;
            lock (_sync)
            {
                _pausedInBackground = false;
                if (!_connected || !_running || _socket == null) return;
                if (_resumePongDeadlineMs == 0)
                {
                    _resumePongDeadlineMs = now + RESUME_PROBE_TIMEOUT_MS;
                }
                _resumeProbeSentAtMs = now;
                _resumeProbePingSent = true;
                _lastPingSentMs = now;
                _pingSeq++;
                seqToSend = _pingSeq;
            }
            SendHeartbeat(now, seqToSend);
        }

        public void ConnectAsync(string host, int port)
        {
            Disconnect();

            string resolvedHost = string.IsNullOrEmpty(host) ? "moba.920xingke.com" : host.Trim();
            int resolvedPort = (port > 0 && port <= 65535) ? port : 19100;

            int myGen = Interlocked.Increment(ref _connectGen);
            lock (_sync)
            {
                _host = resolvedHost;
                _port = resolvedPort;
                _lastError = "";
                _inbox.Clear();
                _outbox.Clear();
                _pausedInBackground = false;
                _lastPingSentMs = 0;
                _lastRecvMs = 0;
                _resumePongDeadlineMs = 0;
                _resumeProbeSentAtMs = 0;
                _resumeProbePingSent = false;
                _disconnectNotified = false;
                _running = true;
                _connecting = true;
                _connected = false;
            }

            ConnectAttemptState attempt = new ConnectAttemptState();
            attempt.Gen = myGen;
            attempt.Host = resolvedHost;
            attempt.Port = resolvedPort;

            Thread connectThread = new Thread(ConnectWorker);
            connectThread.IsBackground = true;
            connectThread.Name = "WemobaLanConnect";
            connectThread.Start(attempt);
        }

        private void ConnectWorker(object state)
        {
            ConnectAttemptState attempt = (ConnectAttemptState)state;
            int myGen = attempt.Gen;
            string targetHost = attempt.Host;
            int targetPort = attempt.Port;
            try
            {
                IPAddress[] addrs = ResolveCandidateAddresses(targetHost);
                if (addrs == null || addrs.Length == 0)
                {
                    throw new InvalidOperationException("无法解析联机服务器地址");
                }

                if (InternalSocketConnectMethod == null)
                {
                    throw new InvalidOperationException("网络组件初始化失败");
                }

                Socket connectedSock = null;
                IPAddress connectedIpv4 = null;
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
                    object attemptLock = new object();
                    bool attemptDone = false;
                    bool timedOut = false;

                    try
                    {
                        sock = new Socket(ipAddr.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                        sock.NoDelay = true;
                        try { sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.SendTimeout, SEND_TIMEOUT_MS); } catch { }
                        IPEndPoint ep = new IPEndPoint(ipAddr, targetPort);

                        Socket localSock = sock;
                        timeoutTimer = new Timer(delegate(object _)
                        {
                            bool shouldClose = false;
                            lock (attemptLock)
                            {
                                if (!attemptDone)
                                {
                                    attemptDone = true;
                                    timedOut = true;
                                    shouldClose = true;
                                }
                            }
                            if (shouldClose)
                            {
                                try { localSock.Close(); } catch { }
                            }
                        }, null, CONNECT_TIMEOUT_MS, -1);

                        try
                        {
                            InternalSocketConnectMethod.Invoke(sock, new object[] { ep, false });
                            lock (attemptLock)
                            {
                                attemptDone = true;
                            }
                        }
                        catch (TargetInvocationException tie)
                        {
                            lock (attemptLock)
                            {
                                attemptDone = true;
                            }
                            if (tie.InnerException != null) throw tie.InnerException;
                            throw;
                        }
                        catch
                        {
                            lock (attemptLock)
                            {
                                attemptDone = true;
                            }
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
                        try { sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.SendTimeout, SEND_TIMEOUT_MS); } catch { }
                        connectedSock = sock;
                        if (ipAddr.AddressFamily == AddressFamily.InterNetwork) connectedIpv4 = ipAddr;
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
                    RecordCachedConnectResult(targetHost, false);
                    throw (lastEx != null) ? lastEx : new SocketException((int)SocketError.HostNotFound);
                }
                RecordCachedConnectResult(targetHost, true);

                if (!_running || myGen != _connectGen)
                {
                    try { connectedSock.Close(); } catch { }
                    return;
                }

                Thread recvThread;
                Thread sendThread;
                lock (_sync)
                {
                    if (!_running || myGen != _connectGen)
                    {
                        try { connectedSock.Close(); } catch { }
                        return;
                    }
                    _socket = connectedSock;
                    _lastConnectedIpv4 = connectedIpv4;
                    _pingSeq = 0;
                    _connected = true;
                    _connecting = false;
                    _lastPingSentMs = 0;
                    _lastRecvMs = LanProtocol.NowUnixMs();
                    _resumePongDeadlineMs = 0;
                    _resumeProbePingSent = false;

                    _recvThread = new Thread(ReceiveLoop);
                    _recvThread.IsBackground = true;
                    _recvThread.Name = "WemobaLanRecv";
                    recvThread = _recvThread;

                    _sendThread = new Thread(SendLoop);
                    _sendThread.IsBackground = true;
                    _sendThread.Name = "WemobaLanSend";
                    sendThread = _sendThread;
                }

                recvThread.Start(connectedSock);
                sendThread.Start(connectedSock);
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

        private static IPAddress[] CloneAddressArray(IPAddress[] src)
        {
            if (src == null || src.Length == 0) return new IPAddress[0];
            IPAddress[] copy = new IPAddress[src.Length];
            Array.Copy(src, 0, copy, 0, src.Length);
            return copy;
        }

        private static void RecordCachedConnectResult(string host, bool succeeded)
        {
            lock (_dnsCacheSync)
            {
                if (!string.Equals(_lastResolvedHost, host, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                if (succeeded)
                {
                    _cachedConnectFailures = 0;
                    if (_lastResolvedAtMs <= 0L)
                    {
                        _lastResolvedAtMs = LanProtocol.NowUnixMs();
                    }
                }
                else
                {
                    _cachedConnectFailures++;
                }
            }
        }

        private static IPAddress[] OrderResolvedAddresses(IPHostEntry entry)
        {
            if (entry == null || entry.AddressList == null || entry.AddressList.Length == 0)
            {
                return null;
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
            return ordered.Count > 0 ? ordered.ToArray() : null;
        }

        private static IPAddress[] TryGetCachedAddresses(string host, bool requireFresh)
        {
            long now = LanProtocol.NowUnixMs();
            lock (_dnsCacheSync)
            {
                if (_lastResolvedAddrs != null &&
                    _lastResolvedAddrs.Length > 0 &&
                    string.Equals(_lastResolvedHost, host, StringComparison.OrdinalIgnoreCase))
                {
                    if (requireFresh)
                    {
                        if (_lastResolvedAtMs > 0L && now < _lastResolvedAtMs)
                        {
                            _lastResolvedAtMs = now;
                        }
                        bool withinTtl = _lastResolvedAtMs > 0L && (now - _lastResolvedAtMs) <= DNS_CACHE_TTL_MS;
                        bool forceProbeAfterFailures = (_cachedConnectFailures >= 1);
                        if (!withinTtl || forceProbeAfterFailures)
                        {
                            return null;
                        }
                    }
                    return CloneAddressArray(_lastResolvedAddrs);
                }
            }
            return null;
        }

        private static IPAddress[] ResolveCandidateAddresses(string host)
        {
            IPAddress parsed;
            if (IPAddress.TryParse(host, out parsed))
            {
                return new IPAddress[] { parsed };
            }

            IPAddress[] freshCached = TryGetCachedAddresses(host, true);
            if (freshCached != null && freshCached.Length > 0)
            {
                return freshCached;
            }

            IPHostEntry entry = null;
            Exception dnsError = null;

            try
            {
                DnsInFlightLookup lookup = null;
                bool startNewThread = false;
                lock (_dnsCacheSync)
                {
                    if (_inFlightDns != null &&
                        !_inFlightDns.Completed &&
                        string.Equals(_inFlightDns.Host, host, StringComparison.OrdinalIgnoreCase))
                    {
                        lookup = _inFlightDns;
                    }
                    else
                    {
                        lookup = new DnsInFlightLookup();
                        lookup.Host = host;
                        _inFlightDns = lookup;
                        startNewThread = true;
                    }
                }

                if (startNewThread)
                {
                    DnsInFlightLookup activeLookup = lookup;
                    Thread dnsThread = new Thread(delegate()
                    {
                        IPHostEntry resolvedEntry = null;
                        Exception err = null;
                        try
                        {
                            resolvedEntry = Dns.GetHostEntry(activeLookup.Host);
                        }
                        catch (Exception ex)
                        {
                            err = ex;
                        }

                        IPAddress[] bgOrdered = OrderResolvedAddresses(resolvedEntry);
                        lock (_dnsCacheSync)
                        {
                            if (bgOrdered != null && bgOrdered.Length > 0)
                            {
                                _lastResolvedHost = activeLookup.Host;
                                _lastResolvedAddrs = CloneAddressArray(bgOrdered);
                                _lastResolvedAtMs = LanProtocol.NowUnixMs();
                                _cachedConnectFailures = 0;
                            }
                            if (object.ReferenceEquals(_inFlightDns, activeLookup))
                            {
                                _inFlightDns = null;
                            }
                        }
                        lock (activeLookup.Sync)
                        {
                            activeLookup.Entry = resolvedEntry;
                            activeLookup.Error = err;
                            activeLookup.Completed = true;
                            int pulses = activeLookup.WaiterCount + 2;
                            for (int w = 0; w < pulses; w++)
                            {
                                Monitor.Pulse(activeLookup.Sync);
                            }
                        }
                    });
                    dnsThread.IsBackground = true;
                    dnsThread.Name = "WemobaLanDns";
                    dnsThread.Start();
                }

                lock (lookup.Sync)
                {
                    if (!lookup.Completed)
                    {
                        lookup.WaiterCount++;
                        try
                        {
                            Monitor.Wait(lookup.Sync, CONNECT_TIMEOUT_MS);
                        }
                        finally
                        {
                            if (lookup.WaiterCount > 0)
                            {
                                lookup.WaiterCount--;
                            }
                        }
                    }
                    if (lookup.Completed)
                    {
                        entry = lookup.Entry;
                        dnsError = lookup.Error;
                    }
                    else
                    {
                        entry = null;
                        dnsError = new SocketException((int)SocketError.TimedOut);
                    }
                }
            }
            catch (Exception ex)
            {
                dnsError = ex;
            }

            IPAddress[] resolved = OrderResolvedAddresses(entry);
            if (resolved != null && resolved.Length > 0)
            {
                lock (_dnsCacheSync)
                {
                    _lastResolvedHost = host;
                    _lastResolvedAddrs = CloneAddressArray(resolved);
                    _lastResolvedAtMs = LanProtocol.NowUnixMs();
                    _cachedConnectFailures = 0;
                }
                return resolved;
            }

            bool allowCachedFallback;
            lock (_dnsCacheSync)
            {
                allowCachedFallback = (_cachedConnectFailures == 0);
            }
            if (allowCachedFallback)
            {
                IPAddress[] cachedFallback = TryGetCachedAddresses(host, false);
                if (cachedFallback != null && cachedFallback.Length > 0)
                {
                    return cachedFallback;
                }
            }

            if (dnsError != null)
            {
                throw dnsError;
            }
            return new IPAddress[0];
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
                _inbox.Clear();
                _outbox.Clear();
                _pausedInBackground = false;
                _lastRecvMs = 0;
                _resumePongDeadlineMs = 0;
                _resumeProbeSentAtMs = 0;
                _resumeProbePingSent = false;
                _disconnectNotified = false;
                Monitor.Pulse(_sync);
                Monitor.Pulse(_sync);
            }

            if (sock != null)
            {
                try { sock.Close(); } catch { }
            }
        }

        public void SendRawFrame(byte[] wireFrame)
        {
            TrySendRawFrame(wireFrame);
        }

        internal bool TrySendRawFrame(byte[] wireFrame)
        {
            if (wireFrame == null || wireFrame.Length == 0)
            {
                return false;
            }
            Socket faultSock = null;
            lock (_sync)
            {
                if (!_connected || !_running || _socket == null)
                {
                    return false;
                }
                if (_outbox.Count >= MAX_OUTBOX_FRAMES)
                {
                    faultSock = _socket;
                }
                else
                {
                    _outbox.Enqueue(wireFrame);
                    Monitor.Pulse(_sync);
                    Monitor.Pulse(_sync);
                }
            }
            if (faultSock != null)
            {
                OnSocketFault(faultSock, "发送队列溢出，正在重连");
                return false;
            }
            return true;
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
                if (_pausedInBackground)
                {
                    return;
                }
                if (_lastPingSentMs > 0L && now < _lastPingSentMs)
                {
                    _lastPingSentMs = now - HEARTBEAT_INTERVAL_MS;
                }
                if (_lastRecvMs > 0L && now < _lastRecvMs)
                {
                    _lastRecvMs = now;
                }
                if (_resumePongDeadlineMs > 0L && _resumeProbeSentAtMs > 0L && now < _resumeProbeSentAtMs)
                {
                    _resumeProbeSentAtMs = now;
                    _resumePongDeadlineMs = now + RESUME_PROBE_TIMEOUT_MS;
                }

                if (_resumePongDeadlineMs > 0L)
                {
                    if (now > _resumePongDeadlineMs)
                    {
                        timeoutSock = _socket;
                        timeoutReason = "后台恢复连接超时，正在重连";
                    }
                }
                else if (_lastRecvMs > 0L)
                {
                    long effectiveTimeoutMs = _fastBattleWatchdog
                        ? FAST_BATTLE_BLACKHOLE_TIMEOUT_MS
                        : HEARTBEAT_TIMEOUT_MS;
                    if (now - _lastRecvMs > effectiveTimeoutMs)
                    {
                        timeoutSock = _socket;
                        timeoutReason = _fastBattleWatchdog
                            ? "局内连接中断，正在快速重连"
                            : "服务器心跳响应超时，正在重连";
                    }
                }
                if (timeoutSock == null)
                {
                    bool needImmediateResumeProbe =
                        _resumePongDeadlineMs > 0L &&
                        (!_resumeProbePingSent || _lastPingSentMs < (_resumePongDeadlineMs - RESUME_PROBE_TIMEOUT_MS));
                    bool needFastBattleProbe =
                        _fastBattleWatchdog &&
                        _lastRecvMs > 0L &&
                        (now - _lastRecvMs > FAST_BATTLE_PING_PROBE_MS) &&
                        (now - _lastPingSentMs >= FAST_BATTLE_PING_COOLDOWN_MS);
                    if (!needImmediateResumeProbe && !needFastBattleProbe && (now - _lastPingSentMs < HEARTBEAT_INTERVAL_MS))
                    {
                        return;
                    }
                    if (_resumePongDeadlineMs > 0L)
                    {
                        _resumeProbePingSent = true;
                        if (_resumeProbeSentAtMs <= 0L)
                        {
                            _resumeProbeSentAtMs = now;
                        }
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
            SendHeartbeat(now, seqToSend);
        }

        private void SendHeartbeat(long now, int seqToSend)
        {
            JsonData ping = new JsonData();
            ping["client_ts"] = now;
            ping["seq"] = seqToSend;
            ping["last_rtt_ms"] = _rttMs;
            if (seqToSend == 1) ping["hotfix_version"] = WemobaLanSession.CLIENT_HOTFIX_VERSION;
            SendJson(seqToSend == 1 ? MsgType.HELLO_REQ : MsgType.PING, ping);
        }

        public void RecordPong(long clientTs)
        {
            long now = LanProtocol.NowUnixMs();
            lock (_sync)
            {
                _lastRecvMs = now;
                if (_resumePongDeadlineMs > 0 && clientTs > 0 && clientTs >= _resumeProbeSentAtMs)
                {
                    _resumePongDeadlineMs = 0;
                    _resumeProbeSentAtMs = 0;
                    _resumeProbePingSent = false;
                }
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
                while (_running && _connected && _socket == sock)
                {
                    byte[] next = null;
                    lock (_sync)
                    {
                        if (!_running || !_connected || _socket != sock)
                        {
                            return;
                        }
                        if (_outbox.Count == 0)
                        {
                            Monitor.Wait(_sync, 100);
                        }
                        if (!_running || !_connected || _socket != sock)
                        {
                            return;
                        }
                        if (_outbox.Count > 0)
                        {
                            next = _outbox.Dequeue();
                        }
                    }

                    if (next == null)
                    {
                        if (_running && _connected && _socket == sock)
                        {
                            TickHeartbeat();
                        }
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
            byte[] recvRing = new byte[4096];
            int ringOff = 0;
            int ringLen = 0;
            try
            {
                while (_running && _connected && _socket == sock)
                {
                    if (!ReadExactBuffered(sock, recvRing, ref ringOff, ref ringLen, headerBuf, 0, 4))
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

                    // Buffered user-space read eliminates 3x kernel recv syscalls per 15Hz packet
                    if (!ReadExactBuffered(sock, recvRing, ref ringOff, ref ringLen, msgTypeBuf, 0, 1))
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
                        if (!ReadExactBuffered(sock, recvRing, ref ringOff, ref ringLen, payload, 0, payloadLen))
                        {
                            OnSocketFault(sock, "读取消息体时连接中断");
                            return;
                        }
                    }
                    else
                    {
                        payload = EmptyPayload;
                    }

                    long recvNow = LanProtocol.NowUnixMs();
                    if (msgType == MsgType.PONG)
                    {
                        long pongClientTs = 0L;
                        if (payloadLen > 0)
                        {
                            try
                            {
                                JsonData pongJd = LanProtocol.ParseJson(payload);
                                pongClientTs = LanProtocol.GetLong(pongJd, "client_ts", 0L);
                            }
                            catch
                            {
                                pongClientTs = 0L;
                            }
                        }
                        RecordPong(pongClientTs);
                        lock (_sync)
                        {
                            if (!_running || _socket != sock)
                            {
                                return;
                            }
                            _lastRecvMs = recvNow;
                        }
                        continue;
                    }

                    bool overflow = false;
                    lock (_sync)
                    {
                        if (!_running || _socket != sock)
                        {
                            return;
                        }
                        _lastRecvMs = recvNow;
                        if (_pausedInBackground &&
                            msgType == MsgType.FRAME_BROADCAST &&
                            _inbox.Count >= MAX_INBOX_PACKETS - INBOX_CONTROL_RESERVE)
                        {
                            continue;
                        }
                        if (_inbox.Count >= MAX_INBOX_PACKETS)
                        {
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

        private static bool ReadExactBuffered(
            Socket sock,
            byte[] ring,
            ref int ringOff,
            ref int ringLen,
            byte[] dst,
            int dstOffset,
            int count)
        {
            int remaining = count;
            int writePos = dstOffset;
            while (remaining > 0)
            {
                if (ringLen == 0)
                {
                    ringOff = 0;
                    int n = sock.Receive(ring, 0, ring.Length, SocketFlags.None);
                    if (n <= 0)
                    {
                        return false;
                    }
                    ringLen = n;
                }
                int take = (ringLen < remaining) ? ringLen : remaining;
                Buffer.BlockCopy(ring, ringOff, dst, writePos, take);
                ringOff += take;
                ringLen -= take;
                writePos += take;
                remaining -= take;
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
                    _resumeProbePingSent = false;
                    _disconnectNotified = true;
                    Monitor.Pulse(_sync);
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
