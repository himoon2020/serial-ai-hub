using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace SerialAiHub
{
    public class PortSession : IDisposable
    {
        private readonly PortConfig _config;
        private readonly string _telnetHost;
        private readonly Func<long> _nextGlobalSeq;
        private readonly Func<bool> _isGlobalEstop;
        private readonly Action<SerialEvent> _onGlobalEvent;
        private readonly Action<string> _onStateChanged;
        private readonly string _logDir;
        private readonly int _maxRingEvents;

        private readonly object _lifecycleLock = new object();
        private readonly object _stateLock = new object();
        private readonly object _writeLock = new object();
        private readonly object _ringLock = new object();
        private readonly object _diskLock = new object();

        private readonly LinkedList<SerialEvent> _ring = new LinkedList<SerialEvent>();
        private readonly List<Action<byte[]>> _rawRxListeners = new List<Action<byte[]>>();
        private readonly List<AutoResetEvent> _rxWaiters = new List<AutoResetEvent>();

        private ISerialTransport _transport;
        private TelnetServer _telnetServer;
        private int _runGen;
        private volatile bool _stopped = true;
        private volatile bool _routingEnabled;
        private volatile bool _connected;
        private AccessMode _mode;
        private long _localSeq;
        private long _lastHumanTxUtcMs;
        private long _lastActivityUtcMs;
        private long _rxBytes;
        private long _txHumanBytes;
        private long _txAiBytes;
        private int _reconnectAttempts;
        private string _lastError = "";

        public PortSession(
            PortConfig config,
            string telnetHost,
            string logDir,
            int maxRingEvents,
            Func<long> nextGlobalSeq,
            Func<bool> isGlobalEstop,
            Action<SerialEvent> onGlobalEvent,
            Action<string> onStateChanged)
        {
            _config = config.Clone();
            _telnetHost = string.IsNullOrEmpty(telnetHost) ? "127.0.0.1" : telnetHost;
            _mode = AccessModeUtil.Parse(_config.Mode);
            _logDir = logDir;
            _maxRingEvents = maxRingEvents > 100 ? maxRingEvents : 4000;
            _nextGlobalSeq = nextGlobalSeq;
            _isGlobalEstop = isGlobalEstop;
            _onGlobalEvent = onGlobalEvent;
            _onStateChanged = onStateChanged;

            _transport = SerialTransportFactory.Create(_config);
            _transport.DataReceived += HandleTransportData;
            _transport.Disconnected += HandleTransportDisconnected;
        }

        public PortConfig Config { get { return _config; } }
        public string Port { get { return _config.Port; } }
        public string Alias { get { return _config.Alias; } }
        public bool IsRoutingEnabled { get { return _routingEnabled; } }
        public bool IsConnected { get { return _connected; } }
        public int TelnetPort { get { return _config.TelnetPort; } }

        public AccessMode Mode
        {
            get
            {
                lock (_stateLock)
                {
                    return _mode;
                }
            }
        }

        public void Start()
        {
            lock (_lifecycleLock)
            {
                if (_routingEnabled)
                {
                    return;
                }

                if (!string.IsNullOrEmpty(_logDir))
                {
                    try { Directory.CreateDirectory(_logDir); } catch { }
                }

                int gen = Interlocked.Increment(ref _runGen);
                _stopped = false;
                _routingEnabled = true;
                _config.Enabled = true;

                if (_config.TelnetPort > 0)
                {
                    _telnetServer = new TelnetServer(this, _telnetHost, _config.TelnetPort);
                    try
                    {
                        _telnetServer.Start();
                    }
                    catch (Exception ex)
                    {
                        _lastError = "Telnet port " + _config.TelnetPort + " failed: " + ex.Message;
                        RecordSystemEvent(_lastError);
                        try { _telnetServer.Stop(); } catch { }
                        _telnetServer = null;
                    }
                }

                TryOpenTransport();

                if (_config.AutoReconnect)
                {
                    Thread t = new Thread(ReconnectLoop);
                    t.IsBackground = true;
                    t.Name = "Reconnect-" + _config.Port;
                    t.Start(gen);
                }

                NotifyStateChanged();
            }
        }

        public void Stop()
        {
            lock (_lifecycleLock)
            {
                bool wasRunning = _routingEnabled;
                Interlocked.Increment(ref _runGen);
                _stopped = true;
                _routingEnabled = false;
                _config.Enabled = false;

                if (_telnetServer != null)
                {
                    try { _telnetServer.Stop(); } catch { }
                    _telnetServer = null;
                }
                if (_transport != null)
                {
                    try { _transport.Close(); } catch { }
                }
                _connected = false;
                WakeRxWaiters();
                if (wasRunning)
                {
                    RecordSystemEvent(string.Format("Routing stopped for {0} (physical COM port released)", _config.Port));
                }
                NotifyStateChanged();
            }
        }

        public void Restart()
        {
            lock (_lifecycleLock)
            {
                Stop();
                Thread.Sleep(150);
                Start();
            }
        }

        public void Dispose()
        {
            Stop();
            if (_transport != null)
            {
                try { _transport.Dispose(); } catch { }
            }
        }

        public bool ReconnectNow(out string error)
        {
            error = "";
            if (!_routingEnabled)
            {
                Start();
                if (!_connected)
                {
                    error = _lastError;
                    return false;
                }
                return true;
            }
            try
            {
                _transport.Close();
            }
            catch { }
            _connected = false;
            Thread.Sleep(100);
            bool ok = TryOpenTransport();
            if (!ok)
            {
                error = _lastError;
            }
            return ok;
        }

        private bool TryOpenTransport()
        {
            try
            {
                _transport.Open();
                _connected = true;
                _lastError = "";
                _reconnectAttempts = 0;
                RecordSystemEvent(string.Format("Connected to {0} ({1}, {2}bps, mode={3}, telnet={4})",
                    _config.Port, _transport.TransportKind, _config.BaudRate, AccessModeUtil.ToWire(Mode), _config.TelnetPort));
                NotifyStateChanged();
                return true;
            }
            catch (Exception ex)
            {
                _connected = false;
                _lastError = ex.Message;
                _reconnectAttempts++;
                RecordSystemEvent(string.Format("Failed to open {0}: {1}", _config.Port, ex.Message));
                NotifyStateChanged();
                return false;
            }
        }

        private void ReconnectLoop(object state)
        {
            int myGen = (int)state;
            while (!_stopped && _routingEnabled && _runGen == myGen)
            {
                Thread.Sleep(2000);
                if (_stopped || !_routingEnabled || _runGen != myGen) break;
                if (!_connected && _config.AutoReconnect)
                {
                    TryOpenTransport();
                }
            }
        }

        private void HandleTransportDisconnected(string reason)
        {
            if (!_routingEnabled) return;
            _connected = false;
            _lastError = reason ?? "Disconnected";
            RecordSystemEvent(string.Format("Port {0} disconnected: {1}", _config.Port, _lastError));
            NotifyStateChanged();
        }

        private void HandleTransportData(byte[] data)
        {
            if (data == null || data.Length == 0 || !_routingEnabled)
            {
                return;
            }
            Interlocked.Add(ref _rxBytes, data.Length);
            _lastActivityUtcMs = ByteUtil.UtcNowMs();

            BroadcastRawRx(data);
            AppendRawRxDisk(data);
            RecordDataEvent("rx", "device", data);
            WakeRxWaiters();
        }

        public void AddRawRxListener(Action<byte[]> listener)
        {
            lock (_rawRxListeners)
            {
                _rawRxListeners.Add(listener);
            }
        }

        public void RemoveRawRxListener(Action<byte[]> listener)
        {
            lock (_rawRxListeners)
            {
                _rawRxListeners.Remove(listener);
            }
        }

        private void BroadcastRawRx(byte[] data)
        {
            Action<byte[]>[] snapshot;
            lock (_rawRxListeners)
            {
                snapshot = _rawRxListeners.ToArray();
            }
            for (int i = 0; i < snapshot.Length; i++)
            {
                try
                {
                    snapshot[i](data);
                }
                catch { }
            }
        }

        public void SetMode(AccessMode mode, string origin)
        {
            lock (_stateLock)
            {
                _mode = mode;
                _config.Mode = AccessModeUtil.ToWire(mode);
            }
            RecordSystemEvent(string.Format("Mode changed to {0} by {1}", _config.Mode, origin ?? "user"));
            NotifyStateChanged();
        }

        public void UpdateOptions(bool? mirrorAiTx, int? humanPriorityPauseMs, string alias)
        {
            lock (_stateLock)
            {
                if (mirrorAiTx.HasValue)
                {
                    _config.MirrorAiTxToTelnet = mirrorAiTx.Value;
                }
                if (humanPriorityPauseMs.HasValue && humanPriorityPauseMs.Value >= 0)
                {
                    _config.HumanPriorityPauseMs = humanPriorityPauseMs.Value;
                }
                if (alias != null)
                {
                    _config.Alias = alias.Trim();
                }
            }
            RecordSystemEvent(string.Format("Options updated (alias='{0}', mirror_ai_tx={1}, human_pause_ms={2})",
                _config.Alias, _config.MirrorAiTxToTelnet, _config.HumanPriorityPauseMs));
            NotifyStateChanged();
        }

        public SendResult SendBytes(byte[] data, string actor, string origin, bool ignoreHumanPause)
        {
            SendResult res = new SendResult();
            bool isAi = string.Equals(actor, "ai", StringComparison.OrdinalIgnoreCase);

            if (data == null || data.Length == 0)
            {
                res.Ok = false;
                res.ErrorCode = "EMPTY_PAYLOAD";
                res.Error = "Payload is empty";
                return res;
            }

            if (isAi)
            {
                if (_isGlobalEstop != null && _isGlobalEstop())
                {
                    res.Ok = false;
                    res.ErrorCode = "ESTOP_ACTIVE";
                    res.Error = "Global Emergency Stop is active; AI write blocked";
                    return res;
                }

                AccessMode currentMode = Mode;
                if (currentMode != AccessMode.AiTakeover)
                {
                    res.Ok = false;
                    res.ErrorCode = "MODE_DENIED";
                    res.Error = string.Format("Port {0} is in '{1}' mode; switch to 'ai_takeover' to allow AI writes",
                        _config.Port, AccessModeUtil.ToWire(currentMode));
                    return res;
                }

                int pauseMs = _config.HumanPriorityPauseMs;
                if (!ignoreHumanPause && pauseMs > 0)
                {
                    long sinceHuman = ByteUtil.UtcNowMs() - Interlocked.Read(ref _lastHumanTxUtcMs);
                    if (sinceHuman >= 0 && sinceHuman < pauseMs)
                    {
                        res.Ok = false;
                        res.ErrorCode = "HUMAN_PRIORITY";
                        res.WaitRemainingMs = pauseMs - sinceHuman;
                        res.Error = string.Format("Human recently sent input on {0}; AI paused for {1} ms",
                            _config.Port, res.WaitRemainingMs);
                        return res;
                    }
                }
            }

            if (!_routingEnabled)
            {
                res.Ok = false;
                res.ErrorCode = "ROUTING_STOPPED";
                res.Error = string.Format("Routing for {0} is currently stopped; start routing first", _config.Port);
                return res;
            }

            if (!_connected || !_transport.IsOpen)
            {
                res.Ok = false;
                res.ErrorCode = "PORT_DISCONNECTED";
                res.Error = string.Format("Port {0} is not connected ({1})", _config.Port, _lastError);
                return res;
            }

            SerialEvent ev;
            lock (_writeLock)
            {
                try
                {
                    _transport.Write(data);
                }
                catch (Exception ex)
                {
                    res.Ok = false;
                    res.ErrorCode = "WRITE_FAILED";
                    res.Error = ex.Message;
                    return res;
                }

                long now = ByteUtil.UtcNowMs();
                _lastActivityUtcMs = now;
                if (isAi)
                {
                    Interlocked.Add(ref _txAiBytes, data.Length);
                }
                else
                {
                    Interlocked.Exchange(ref _lastHumanTxUtcMs, now);
                    Interlocked.Add(ref _txHumanBytes, data.Length);
                }

                ev = RecordDataEvent(isAi ? "tx_ai" : "tx_human", origin ?? (isAi ? "ai" : "human"), data);

                if (isAi && _config.MirrorAiTxToTelnet && _telnetServer != null)
                {
                    string display = ByteUtil.DecodeText(data).Replace("\r", "\\r").Replace("\n", "\\n");
                    string notice = string.Format("\r\n\x1b[33m[AI TX] {0}\x1b[0m\r\n", display);
                    _telnetServer.SendNotice(ByteUtil.EncodeUtf8(notice));
                }
            }

            res.Ok = true;
            res.BytesSent = data.Length;
            res.Seq = ev.Seq;
            res.GlobalSeq = ev.GlobalSeq;
            return res;
        }

        public SendResult SendControlLines(bool? dtr, bool? rts, bool sendBreak, int breakMs, string actor, string origin)
        {
            SendResult res = new SendResult();
            bool isAi = string.Equals(actor, "ai", StringComparison.OrdinalIgnoreCase);
            if (isAi)
            {
                if (_isGlobalEstop != null && _isGlobalEstop())
                {
                    res.Ok = false;
                    res.ErrorCode = "ESTOP_ACTIVE";
                    res.Error = "Global Emergency Stop is active; AI control blocked";
                    return res;
                }
                if (Mode != AccessMode.AiTakeover)
                {
                    res.Ok = false;
                    res.ErrorCode = "MODE_DENIED";
                    res.Error = string.Format("Port {0} is in '{1}' mode; AI control line changes blocked",
                        _config.Port, AccessModeUtil.ToWire(Mode));
                    return res;
                }
            }

            if (!_routingEnabled || !_connected || !_transport.IsOpen)
            {
                res.Ok = false;
                res.ErrorCode = "PORT_DISCONNECTED";
                res.Error = "Port " + _config.Port + " is not connected";
                return res;
            }

            lock (_writeLock)
            {
                try
                {
                    if (dtr.HasValue) _transport.SetDtr(dtr.Value);
                    if (rts.HasValue) _transport.SetRts(rts.Value);
                    if (sendBreak) _transport.SendBreak(breakMs);
                }
                catch (Exception ex)
                {
                    res.Ok = false;
                    res.ErrorCode = "CONTROL_FAILED";
                    res.Error = ex.Message;
                    return res;
                }
            }

            RecordSystemEvent(string.Format("Control action by {0} ({1}): dtr={2}, rts={3}, break={4}",
                actor, origin ?? "", dtr.HasValue ? dtr.Value.ToString() : "-", rts.HasValue ? rts.Value.ToString() : "-", sendBreak));
            NotifyStateChanged();
            res.Ok = true;
            return res;
        }

        public ExpectResult SendAndExpect(
            byte[] payload,
            string actor,
            string origin,
            string expectText,
            string expectRegex,
            string expectHex,
            int timeoutMs,
            bool ignoreHumanPause)
        {
            ExpectResult result = new ExpectResult();
            int effectiveTimeout = timeoutMs > 0 ? Math.Min(timeoutMs, 120000) : 5000;
            long startSeq = Interlocked.Read(ref _localSeq);
            result.StartSeq = startSeq;

            if (payload != null && payload.Length > 0)
            {
                SendResult sendRes = SendBytes(payload, actor, origin, ignoreHumanPause);
                if (!sendRes.Ok)
                {
                    result.Ok = false;
                    result.Error = sendRes.Error;
                    result.ErrorCode = sendRes.ErrorCode;
                    return result;
                }
            }

            Regex regex = null;
            if (!string.IsNullOrEmpty(expectRegex))
            {
                try
                {
                    regex = new Regex(expectRegex, RegexOptions.Multiline | RegexOptions.Singleline);
                }
                catch (Exception ex)
                {
                    result.Ok = false;
                    result.ErrorCode = "INVALID_REGEX";
                    result.Error = "Invalid expect_regex: " + ex.Message;
                    return result;
                }
            }

            string normalizedHexTarget = !string.IsNullOrEmpty(expectHex)
                ? ByteUtil.NormalizeHexFilter(expectHex)
                : "";

            AutoResetEvent waiter = new AutoResetEvent(false);
            lock (_rxWaiters)
            {
                _rxWaiters.Add(waiter);
            }

            long startTime = ByteUtil.UtcNowMs();
            long cursor = startSeq;
            StringBuilder collectedText = new StringBuilder();
            StringBuilder collectedHex = new StringBuilder();
            List<SerialEvent> collectedEvents = new List<SerialEvent>();

            try
            {
                while (!_stopped)
                {
                    List<SerialEvent> newEvents = GetEventsAfter(cursor, 500, new HashSet<string>(new string[] { "rx" }));
                    for (int i = 0; i < newEvents.Count; i++)
                    {
                        SerialEvent ev = newEvents[i];
                        cursor = ev.Seq;
                        collectedEvents.Add(ev);
                        if (!string.IsNullOrEmpty(ev.Text))
                        {
                            collectedText.Append(ev.Text);
                        }
                        if (!string.IsNullOrEmpty(ev.Hex))
                        {
                            if (collectedHex.Length > 0) collectedHex.Append(' ');
                            collectedHex.Append(ev.Hex);
                        }
                    }

                    string textSoFar = collectedText.ToString();
                    string hexSoFar = collectedHex.ToString();

                    bool matched = false;
                    string matchedStr = "";

                    if (!string.IsNullOrEmpty(expectText) && textSoFar.IndexOf(expectText, StringComparison.Ordinal) >= 0)
                    {
                        matched = true;
                        matchedStr = expectText;
                    }
                    else if (regex != null)
                    {
                        Match m = regex.Match(textSoFar);
                        if (m.Success)
                        {
                            matched = true;
                            matchedStr = m.Value;
                        }
                    }
                    else if (!string.IsNullOrEmpty(normalizedHexTarget) &&
                        hexSoFar.IndexOf(normalizedHexTarget, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        matched = true;
                        matchedStr = normalizedHexTarget;
                    }

                    long elapsed = ByteUtil.UtcNowMs() - startTime;
                    if (matched)
                    {
                        result.Ok = true;
                        result.Matched = true;
                        result.MatchedText = matchedStr;
                        result.ElapsedMs = elapsed;
                        break;
                    }

                    long remaining = effectiveTimeout - elapsed;
                    if (remaining <= 0)
                    {
                        result.Ok = true;
                        result.Matched = false;
                        result.ElapsedMs = elapsed;
                        break;
                    }

                    waiter.WaitOne((int)Math.Min(remaining, 150));
                }
            }
            finally
            {
                lock (_rxWaiters)
                {
                    _rxWaiters.Remove(waiter);
                }
                waiter.Dispose();
            }

            result.EndSeq = cursor;
            result.CollectedText = collectedText.ToString();
            result.CollectedHex = collectedHex.ToString();
            for (int i = 0; i < collectedEvents.Count; i++)
            {
                result.Events.Add(collectedEvents[i].ToDict("both"));
            }
            return result;
        }

        private void WakeRxWaiters()
        {
            lock (_rxWaiters)
            {
                for (int i = 0; i < _rxWaiters.Count; i++)
                {
                    try { _rxWaiters[i].Set(); } catch { }
                }
            }
        }

        public SerialEvent RecordSystemEvent(string message)
        {
            SerialEvent ev = new SerialEvent();
            ev.GlobalSeq = _nextGlobalSeq();
            ev.Seq = Interlocked.Increment(ref _localSeq);
            ev.TsMs = ByteUtil.UtcNowMs();
            ev.TsIso = ByteUtil.LocalIsoNow();
            ev.Port = _config.Port;
            ev.Alias = _config.Alias;
            ev.Source = "sys";
            ev.Origin = "hub";
            ev.Text = message ?? "";
            ev.Hex = "";
            ev.ByteCount = 0;
            StoreAndEmitEvent(ev);
            return ev;
        }

        private SerialEvent RecordDataEvent(string source, string origin, byte[] data)
        {
            SerialEvent ev = new SerialEvent();
            ev.GlobalSeq = _nextGlobalSeq();
            ev.Seq = Interlocked.Increment(ref _localSeq);
            ev.TsMs = ByteUtil.UtcNowMs();
            ev.TsIso = ByteUtil.LocalIsoNow();
            ev.Port = _config.Port;
            ev.Alias = _config.Alias;
            ev.Source = source;
            ev.Origin = origin;
            ev.Text = ByteUtil.DecodeText(data);
            ev.Hex = ByteUtil.BytesToHex(data);
            ev.ByteCount = data.Length;
            StoreAndEmitEvent(ev);
            return ev;
        }

        private void StoreAndEmitEvent(SerialEvent ev)
        {
            lock (_ringLock)
            {
                _ring.AddLast(ev);
                while (_ring.Count > _maxRingEvents)
                {
                    _ring.RemoveFirst();
                }
            }

            AppendJsonlDisk(ev);

            Action<SerialEvent> cb = _onGlobalEvent;
            if (cb != null)
            {
                try { cb(ev); } catch { }
            }
        }

        private void AppendJsonlDisk(SerialEvent ev)
        {
            if (string.IsNullOrEmpty(_logDir)) return;
            try
            {
                string fileName = string.Format("{0}_{1}.jsonl", SanitizeFileName(_config.Port), DateTime.Now.ToString("yyyyMMdd"));
                string path = Path.Combine(_logDir, fileName);
                string line = JsonUtil.Serialize(ev.ToDict("both")) + "\n";
                lock (_diskLock)
                {
                    File.AppendAllText(path, line, Encoding.UTF8);
                }
            }
            catch { }
        }

        private void AppendRawRxDisk(byte[] data)
        {
            if (string.IsNullOrEmpty(_logDir) || data == null || data.Length == 0) return;
            try
            {
                string fileName = string.Format("{0}_{1}.raw.log", SanitizeFileName(_config.Port), DateTime.Now.ToString("yyyyMMdd"));
                string path = Path.Combine(_logDir, fileName);
                lock (_diskLock)
                {
                    using (FileStream fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                    {
                        fs.Write(data, 0, data.Length);
                    }
                }
            }
            catch { }
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "PORT";
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (char.IsLetterOrDigit(c) || c == '_' || c == '-')
                {
                    sb.Append(c);
                }
                else
                {
                    sb.Append('_');
                }
            }
            return sb.ToString();
        }

        public List<SerialEvent> GetEventsAfter(long afterSeq, int limit, HashSet<string> sourceFilter)
        {
            int max = limit > 0 ? Math.Min(limit, 2000) : 200;
            List<SerialEvent> matches = new List<SerialEvent>();
            lock (_ringLock)
            {
                for (LinkedListNode<SerialEvent> node = _ring.First; node != null; node = node.Next)
                {
                    SerialEvent ev = node.Value;
                    if (ev.Seq <= afterSeq) continue;
                    if (sourceFilter != null && sourceFilter.Count > 0 && !sourceFilter.Contains(ev.Source))
                    {
                        continue;
                    }
                    matches.Add(ev);
                }
            }

            if (afterSeq <= 0 && matches.Count > max)
            {
                return matches.GetRange(matches.Count - max, max);
            }
            if (matches.Count > max)
            {
                return matches.GetRange(0, max);
            }
            return matches;
        }

        public void NotifyTelnetClientsChanged()
        {
            NotifyStateChanged();
        }

        private void NotifyStateChanged()
        {
            Action<string> cb = _onStateChanged;
            if (cb != null)
            {
                try { cb(_config.Port); } catch { }
            }
        }

        public Dictionary<string, object> GetStatusDict(string telnetHost)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["port"] = _config.Port;
            d["alias"] = _config.Alias;
            d["transport"] = _transport != null ? _transport.TransportKind : "unknown";
            d["sim_profile"] = _config.SimProfile;
            d["enabled"] = _routingEnabled;
            d["running"] = _routingEnabled;
            d["connected"] = _connected;
            d["state"] = !_routingEnabled ? "stopped" : (_connected ? "running" : "reconnecting");
            d["baud_rate"] = _config.BaudRate;
            d["data_bits"] = _config.DataBits;
            d["parity"] = _config.Parity;
            d["stop_bits"] = _config.StopBits;
            d["handshake"] = _config.Handshake;
            d["mode"] = AccessModeUtil.ToWire(Mode);
            d["mirror_ai_tx_to_telnet"] = _config.MirrorAiTxToTelnet;
            d["human_priority_pause_ms"] = _config.HumanPriorityPauseMs;
            d["auto_reconnect"] = _config.AutoReconnect;
            d["telnet_host"] = telnetHost;
            d["telnet_port"] = _config.TelnetPort;
            d["telnet_clients"] = _telnetServer != null ? _telnetServer.ClientCount : 0;
            d["xshell_hint"] = _config.TelnetPort > 0
                ? string.Format("TELNET {0}:{1}", telnetHost, _config.TelnetPort)
                : "";
            d["dtr"] = _transport != null && _transport.DtrState;
            d["rts"] = _transport != null && _transport.RtsState;
            d["rx_bytes"] = Interlocked.Read(ref _rxBytes);
            d["tx_human_bytes"] = Interlocked.Read(ref _txHumanBytes);
            d["tx_ai_bytes"] = Interlocked.Read(ref _txAiBytes);
            d["latest_seq"] = Interlocked.Read(ref _localSeq);
            d["last_activity_ms"] = _lastActivityUtcMs;
            d["reconnect_attempts"] = _reconnectAttempts;
            d["last_error"] = _lastError;
            return d;
        }
    }
}
