using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace SerialAiHub
{
    /// <summary>
    /// RFC 854 Telnet server tailored for Xshell 7 (and PuTTY/SecureCRT/MobaXterm).
    /// Immediately negotiates character-at-a-time + binary mode (WILL ECHO, WILL SGA,
    /// DO SGA, WILL BINARY, DO BINARY), strips all inbound IAC sequences so zero junk
    /// ever reaches the physical UART, and escapes 0xFF outbound transparently.
    /// </summary>
    public class TelnetServer
    {
        private const byte IAC = 255;
        private const byte DONT = 254;
        private const byte DO = 253;
        private const byte WONT = 252;
        private const byte WILL = 251;
        private const byte SB = 250;
        private const byte GA = 249;
        private const byte AYT = 246;
        private const byte BRK = 243;
        private const byte NOP = 241;
        private const byte SE = 240;

        private const byte OPT_BINARY = 0;
        private const byte OPT_ECHO = 1;
        private const byte OPT_SGA = 3;

        private readonly PortSession _session;
        private readonly string _host;
        private readonly int _port;
        private readonly object _clientsLock = new object();
        private readonly List<TelnetClientConn> _clients = new List<TelnetClientConn>();

        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _running;

        public TelnetServer(PortSession session, string host, int port)
        {
            _session = session;
            _host = string.IsNullOrEmpty(host) ? "127.0.0.1" : host;
            _port = port;
        }

        public int ClientCount
        {
            get
            {
                lock (_clientsLock)
                {
                    return _clients.Count;
                }
            }
        }

        public void Start()
        {
            if (_running) return;
            IPAddress ip = IPAddress.Loopback;
            try
            {
                ip = IPAddress.Parse(_host);
            }
            catch { }

            _listener = new TcpListener(ip, _port);
            _listener.Start();
            _running = true;

            _session.AddRawRxListener(OnSerialRx);

            _acceptThread = new Thread(AcceptLoop);
            _acceptThread.IsBackground = true;
            _acceptThread.Name = "TelnetAccept-" + _session.Port;
            _acceptThread.Start();
        }

        public void Stop()
        {
            _running = false;
            _session.RemoveRawRxListener(OnSerialRx);
            try
            {
                if (_listener != null) _listener.Stop();
            }
            catch { }

            TelnetClientConn[] snapshot;
            lock (_clientsLock)
            {
                snapshot = _clients.ToArray();
                _clients.Clear();
            }
            for (int i = 0; i < snapshot.Length; i++)
            {
                snapshot[i].Close();
            }
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    TcpClient tcp = _listener.AcceptTcpClient();
                    tcp.NoDelay = true;
                    TelnetClientConn conn = new TelnetClientConn(this, _session, tcp);
                    lock (_clientsLock)
                    {
                        _clients.Add(conn);
                    }
                    _session.NotifyTelnetClientsChanged();
                    conn.Start();
                }
                catch
                {
                    if (!_running) break;
                    Thread.Sleep(50);
                }
            }
        }

        internal void RemoveClient(TelnetClientConn conn)
        {
            bool removed;
            lock (_clientsLock)
            {
                removed = _clients.Remove(conn);
            }
            if (removed)
            {
                _session.NotifyTelnetClientsChanged();
            }
        }

        private void OnSerialRx(byte[] rawData)
        {
            if (rawData == null || rawData.Length == 0) return;
            byte[] escaped = EscapeTelnetBytes(rawData);
            BroadcastEncoded(escaped);
        }

        public void SendNotice(byte[] noticeBytes)
        {
            if (noticeBytes == null || noticeBytes.Length == 0) return;
            byte[] escaped = EscapeTelnetBytes(noticeBytes);
            BroadcastEncoded(escaped);
        }

        private void BroadcastEncoded(byte[] encoded)
        {
            TelnetClientConn[] snapshot;
            lock (_clientsLock)
            {
                if (_clients.Count == 0) return;
                snapshot = _clients.ToArray();
            }
            for (int i = 0; i < snapshot.Length; i++)
            {
                snapshot[i].EnqueueSend(encoded);
            }
        }

        public static byte[] EscapeTelnetBytes(byte[] raw)
        {
            int ffCount = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] == IAC) ffCount++;
            }
            if (ffCount == 0)
            {
                return raw;
            }
            byte[] result = new byte[raw.Length + ffCount];
            int idx = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                byte b = raw[i];
                result[idx++] = b;
                if (b == IAC)
                {
                    result[idx++] = IAC;
                }
            }
            return result;
        }

        internal class TelnetClientConn
        {
            private enum ParseState
            {
                Data,
                Iac,
                IacOption,
                SubNeg,
                SubNegIac
            }

            private readonly TelnetServer _owner;
            private readonly PortSession _session;
            private readonly TcpClient _tcp;
            private readonly NetworkStream _stream;
            private readonly string _origin;
            private readonly object _queueLock = new object();
            private readonly Queue<byte[]> _sendQueue = new Queue<byte[]>();
            private readonly AutoResetEvent _sendSignal = new AutoResetEvent(false);
            private readonly HashSet<int> _repliedOptions = new HashSet<int>();

            private volatile bool _closed;
            private ParseState _state = ParseState.Data;
            private byte _iacCmd;
            private bool _clientBinary;
            private bool _prevWasCr;

            public TelnetClientConn(TelnetServer owner, PortSession session, TcpClient tcp)
            {
                _owner = owner;
                _session = session;
                _tcp = tcp;
                _stream = tcp.GetStream();
                string ep = "client";
                try
                {
                    ep = tcp.Client.RemoteEndPoint.ToString();
                }
                catch { }
                _origin = "telnet:" + ep;
            }

            public void Start()
            {
                // Initial RFC 854 negotiation for immediate character-at-a-time + 8-bit binary transparency
                byte[] initNegotiation = new byte[]
                {
                    IAC, WILL, OPT_ECHO,
                    IAC, WILL, OPT_SGA,
                    IAC, DO,   OPT_SGA,
                    IAC, WILL, OPT_BINARY,
                    IAC, DO,   OPT_BINARY
                };
                EnqueueSend(initNegotiation);

                string banner = string.Format(
                    "\x1b[90m[SerialAIHub] Attached to {0} ({1} 8N1, mode={2}, connected={3})\x1b[0m\r\n",
                    _session.Port,
                    _session.Config.BaudRate,
                    AccessModeUtil.ToWire(_session.Mode),
                    _session.IsConnected ? "yes" : "reconnecting");
                EnqueueSend(EscapeTelnetBytes(ByteUtil.EncodeUtf8(banner)));

                _session.RecordSystemEvent("Telnet client connected: " + _origin);

                Thread writeThread = new Thread(WriteLoop);
                writeThread.IsBackground = true;
                writeThread.Name = "TelnetWrite-" + _session.Port;
                writeThread.Start();

                Thread readThread = new Thread(ReadLoop);
                readThread.IsBackground = true;
                readThread.Name = "TelnetRead-" + _session.Port;
                readThread.Start();
            }

            public void EnqueueSend(byte[] data)
            {
                if (_closed || data == null || data.Length == 0) return;
                lock (_queueLock)
                {
                    // Prevent slow client from growing unbounded memory
                    if (_sendQueue.Count > 2048)
                    {
                        _sendQueue.Dequeue();
                    }
                    _sendQueue.Enqueue(data);
                }
                try { _sendSignal.Set(); } catch { }
            }

            private void WriteLoop()
            {
                try
                {
                    while (!_closed)
                    {
                        byte[] chunk = null;
                        lock (_queueLock)
                        {
                            if (_sendQueue.Count > 0)
                            {
                                chunk = _sendQueue.Dequeue();
                            }
                        }
                        if (chunk == null)
                        {
                            _sendSignal.WaitOne(200);
                            continue;
                        }
                        _stream.Write(chunk, 0, chunk.Length);
                        _stream.Flush();
                    }
                }
                catch
                {
                    Close();
                }
            }

            private void ReadLoop()
            {
                byte[] buf = new byte[2048];
                List<byte> outData = new List<byte>(256);
                try
                {
                    while (!_closed)
                    {
                        int n = _stream.Read(buf, 0, buf.Length);
                        if (n <= 0)
                        {
                            break;
                        }
                        outData.Clear();
                        ProcessIncoming(buf, n, outData);
                        if (outData.Count > 0)
                        {
                            _session.SendBytes(outData.ToArray(), "human", _origin, true);
                        }
                    }
                }
                catch
                {
                    // Client disconnected
                }
                finally
                {
                    Close();
                }
            }

            private void ProcessIncoming(byte[] buf, int count, List<byte> outData)
            {
                for (int i = 0; i < count; i++)
                {
                    byte b = buf[i];
                    switch (_state)
                    {
                        case ParseState.Data:
                            if (b == IAC)
                            {
                                _state = ParseState.Iac;
                            }
                            else
                            {
                                // In non-binary NVT mode, Telnet sends CR NUL for bare CR; strip the NUL padding.
                                if (!_clientBinary && _prevWasCr && b == 0x00)
                                {
                                    _prevWasCr = false;
                                }
                                else
                                {
                                    _prevWasCr = (b == 0x0D);
                                    outData.Add(b);
                                }
                            }
                            break;

                        case ParseState.Iac:
                            if (b == IAC)
                            {
                                outData.Add(IAC);
                                _prevWasCr = false;
                                _state = ParseState.Data;
                            }
                            else if (b == WILL || b == WONT || b == DO || b == DONT)
                            {
                                _iacCmd = b;
                                _state = ParseState.IacOption;
                            }
                            else if (b == SB)
                            {
                                _state = ParseState.SubNeg;
                            }
                            else if (b == BRK)
                            {
                                _session.SendControlLines(null, null, true, 250, "human", _origin);
                                _state = ParseState.Data;
                            }
                            else if (b == AYT)
                            {
                                EnqueueSend(ByteUtil.EncodeUtf8("\r\n[SerialAIHub alive]\r\n"));
                                _state = ParseState.Data;
                            }
                            else
                            {
                                // NOP, GA, etc.
                                _state = ParseState.Data;
                            }
                            break;

                        case ParseState.IacOption:
                            HandleOptionNegotiation(_iacCmd, b);
                            _state = ParseState.Data;
                            break;

                        case ParseState.SubNeg:
                            if (b == IAC)
                            {
                                _state = ParseState.SubNegIac;
                            }
                            break;

                        case ParseState.SubNegIac:
                            if (b == SE)
                            {
                                _state = ParseState.Data;
                            }
                            else if (b == IAC)
                            {
                                _state = ParseState.SubNeg;
                            }
                            else
                            {
                                _state = ParseState.SubNeg;
                            }
                            break;
                    }
                }
            }

            private void HandleOptionNegotiation(byte cmd, byte opt)
            {
                if (cmd == WILL && opt == OPT_BINARY)
                {
                    _clientBinary = true;
                    return;
                }
                if (cmd == WONT && opt == OPT_BINARY)
                {
                    _clientBinary = false;
                    return;
                }

                // Refuse unsupported options cleanly once to avoid negotiation loops
                int key = ((int)cmd << 8) | opt;
                if (!_repliedOptions.Add(key))
                {
                    return;
                }

                if (cmd == WILL && opt != OPT_SGA && opt != OPT_BINARY)
                {
                    EnqueueSend(new byte[] { IAC, DONT, opt });
                }
                else if (cmd == DO && opt != OPT_ECHO && opt != OPT_SGA && opt != OPT_BINARY)
                {
                    EnqueueSend(new byte[] { IAC, WONT, opt });
                }
            }

            public void Close()
            {
                if (_closed) return;
                _closed = true;
                try { _sendSignal.Set(); } catch { }
                try { _stream.Close(); } catch { }
                try { _tcp.Close(); } catch { }
                _owner.RemoveClient(this);
                _session.RecordSystemEvent("Telnet client disconnected: " + _origin);
                try { _sendSignal.Dispose(); } catch { }
            }
        }
    }
}
