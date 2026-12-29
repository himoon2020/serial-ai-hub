using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Ports;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace SerialAiHub
{
    public class HubManager : IDisposable
    {
        private readonly HubConfig _config;
        private readonly string _configPath;
        private readonly object _portsLock = new object();
        private readonly object _globalRingLock = new object();
        private readonly object _subLock = new object();
        private readonly object _saveLock = new object();

        private readonly Dictionary<string, PortSession> _sessions = new Dictionary<string, PortSession>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _portOrder = new List<string>();
        private readonly LinkedList<SerialEvent> _globalRing = new LinkedList<SerialEvent>();
        private readonly List<Action<string, object>> _sseListeners = new List<Action<string, object>>();

        private long _globalSeq;
        private volatile bool _estop;
        private string _estopReason = "";

        public HubManager(HubConfig config, string configPath)
        {
            _config = config ?? new HubConfig();
            _configPath = configPath ?? "";
        }

        public HubManager(HubConfig config) : this(config, "") { }

        public HubConfig Config { get { return _config; } }
        public string ConfigPath { get { return _configPath; } }
        public bool IsEstopActive { get { return _estop; } }
        public string EstopReason { get { return _estopReason; } }

        public void StartConfiguredPorts()
        {
            if (!string.IsNullOrEmpty(_config.LogDir))
            {
                try { Directory.CreateDirectory(_config.LogDir); } catch { }
            }

            if (_config.Ports != null)
            {
                List<PortConfig> initial = new List<PortConfig>(_config.Ports);
                for (int i = 0; i < initial.Count; i++)
                {
                    PortConfig pc = initial[i];
                    if (pc != null && !string.IsNullOrEmpty(pc.Port))
                    {
                        AddOrReplacePortInternal(pc, false);
                    }
                }
            }
        }

        public PortSession AddOrReplacePort(PortConfig rawConfig)
        {
            return AddOrReplacePortInternal(rawConfig, true);
        }

        private PortSession AddOrReplacePortInternal(PortConfig rawConfig, bool persist)
        {
            if (rawConfig == null || string.IsNullOrEmpty(rawConfig.Port))
            {
                throw new ArgumentException("Port name is required (e.g. COM13, COM20, SIM13)");
            }

            PortConfig cfg = rawConfig.Clone();
            cfg.Port = cfg.Port.Trim().ToUpperInvariant();

            PortSession existing = null;
            lock (_portsLock)
            {
                if (_sessions.TryGetValue(cfg.Port, out existing))
                {
                    _sessions.Remove(cfg.Port);
                }

                if (cfg.TelnetPort <= 0)
                {
                    cfg.TelnetPort = PickDefaultTelnetPort(cfg.Port);
                }
            }

            if (existing != null)
            {
                existing.Dispose();
            }

            PortSession session = new PortSession(
                cfg,
                _config.TelnetHost,
                _config.LogDir,
                _config.MaxRingEventsPerPort,
                NextGlobalSeq,
                delegate() { return _estop; },
                HandleGlobalEvent,
                HandlePortStateChanged);

            lock (_portsLock)
            {
                _sessions[cfg.Port] = session;
                if (!_portOrder.Contains(cfg.Port))
                {
                    _portOrder.Add(cfg.Port);
                }
            }

            if (cfg.Enabled)
            {
                session.Start();
            }
            else
            {
                session.RecordSystemEvent(string.Format("Configured {0} in stopped state (click Start to route)", cfg.Port));
            }

            if (persist)
            {
                TryAutoSaveConfig();
            }
            EmitSse("state", GetStatusSnapshot());
            return session;
        }

        public PortSession StartPort(string portOrAlias)
        {
            PortSession session = ResolvePort(portOrAlias);
            if (session == null) return null;
            session.Start();
            TryAutoSaveConfig();
            EmitSse("state", GetStatusSnapshot());
            return session;
        }

        public PortSession StopPort(string portOrAlias)
        {
            PortSession session = ResolvePort(portOrAlias);
            if (session == null) return null;
            session.Stop();
            TryAutoSaveConfig();
            EmitSse("state", GetStatusSnapshot());
            return session;
        }

        public PortSession RestartPort(string portOrAlias)
        {
            PortSession session = ResolvePort(portOrAlias);
            if (session == null) return null;
            session.Restart();
            TryAutoSaveConfig();
            EmitSse("state", GetStatusSnapshot());
            return session;
        }

        public bool RemovePort(string portOrAlias)
        {
            PortSession session = ResolvePort(portOrAlias);
            if (session == null)
            {
                return false;
            }
            lock (_portsLock)
            {
                _sessions.Remove(session.Port);
                _portOrder.Remove(session.Port);
            }
            session.Dispose();
            TryAutoSaveConfig();
            EmitSse("state", GetStatusSnapshot());
            return true;
        }

        public bool SaveConfig(out string savedPath, out string error)
        {
            savedPath = _configPath;
            error = "";
            if (string.IsNullOrEmpty(_configPath))
            {
                error = "No config file path bound";
                return false;
            }

            try
            {
                Dictionary<string, object> root = new Dictionary<string, object>();
                root["http_host"] = _config.HttpHost;
                root["http_port"] = _config.HttpPort;
                root["telnet_host"] = _config.TelnetHost;
                root["log_dir"] = _config.LogDir;
                root["max_ring_events_per_port"] = _config.MaxRingEventsPerPort;
                root["max_global_ring_events"] = _config.MaxGlobalRingEvents;

                List<Dictionary<string, object>> ports = new List<Dictionary<string, object>>();
                List<PortSession> sessions = GetAllSessions();
                for (int i = 0; i < sessions.Count; i++)
                {
                    ports.Add(sessions[i].Config.ToDict());
                }
                root["ports"] = ports;

                string json = JsonUtil.SerializePretty(root);
                lock (_saveLock)
                {
                    string dir = Path.GetDirectoryName(_configPath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                    File.WriteAllText(_configPath, json, new UTF8Encoding(false));
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public void TryAutoSaveConfig()
        {
            if (string.IsNullOrEmpty(_configPath)) return;
            string p;
            string e;
            SaveConfig(out p, out e);
        }

        public PortSession ResolvePort(string portOrAlias)
        {
            if (string.IsNullOrEmpty(portOrAlias))
            {
                return null;
            }
            string key = portOrAlias.Trim();
            lock (_portsLock)
            {
                PortSession direct;
                if (_sessions.TryGetValue(key, out direct))
                {
                    return direct;
                }
                foreach (PortSession s in _sessions.Values)
                {
                    if (!string.IsNullOrEmpty(s.Alias) &&
                        string.Equals(s.Alias, key, StringComparison.OrdinalIgnoreCase))
                    {
                        return s;
                    }
                }
            }
            return null;
        }

        public List<PortSession> GetAllSessions()
        {
            List<PortSession> list = new List<PortSession>();
            lock (_portsLock)
            {
                for (int i = 0; i < _portOrder.Count; i++)
                {
                    PortSession s;
                    if (_sessions.TryGetValue(_portOrder[i], out s))
                    {
                        list.Add(s);
                    }
                }
            }
            return list;
        }

        public void SetEstop(bool active, string reason)
        {
            _estop = active;
            _estopReason = active ? (reason ?? "Emergency Stop triggered by user") : "";
            List<PortSession> sessions = GetAllSessions();
            for (int i = 0; i < sessions.Count; i++)
            {
                sessions[i].RecordSystemEvent(active
                    ? ("GLOBAL ESTOP ENABLED: " + _estopReason)
                    : "GLOBAL ESTOP CLEARED");
            }
            EmitSse("state", GetStatusSnapshot());
        }

        public List<string> GetSystemSerialPorts()
        {
            List<string> ports = new List<string>();
            try
            {
                string[] raw = SerialPort.GetPortNames();
                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < raw.Length; i++)
                {
                    string p = (raw[i] ?? "").Trim().ToUpperInvariant();
                    if (!string.IsNullOrEmpty(p) && seen.Add(p))
                    {
                        ports.Add(p);
                    }
                }
                ports.Sort(ComparePortNames);
            }
            catch { }
            return ports;
        }

        private static int ComparePortNames(string a, string b)
        {
            int na = ExtractTrailingNumber(a);
            int nb = ExtractTrailingNumber(b);
            if (na >= 0 && nb >= 0)
            {
                string pa = Regex.Replace(a, "\\d+$", "");
                string pb = Regex.Replace(b, "\\d+$", "");
                int prefixCmp = string.Compare(pa, pb, StringComparison.OrdinalIgnoreCase);
                if (prefixCmp != 0) return prefixCmp;
                return na.CompareTo(nb);
            }
            return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static int ExtractTrailingNumber(string s)
        {
            if (string.IsNullOrEmpty(s)) return -1;
            Match m = Regex.Match(s, "(\\d+)$");
            if (m.Success)
            {
                int val;
                if (int.TryParse(m.Groups[1].Value, out val))
                {
                    return val;
                }
            }
            return -1;
        }

        private int PickDefaultTelnetPort(string portName)
        {
            HashSet<int> used = new HashSet<int>();
            foreach (PortSession s in _sessions.Values)
            {
                if (s.TelnetPort > 0) used.Add(s.TelnetPort);
            }
            int num = ExtractTrailingNumber(portName);
            if (num >= 0 && num < 5000)
            {
                int candidate = 10000 + num;
                if (!used.Contains(candidate))
                {
                    return candidate;
                }
            }
            int fallback = 10100;
            while (used.Contains(fallback))
            {
                fallback++;
            }
            return fallback;
        }

        private long NextGlobalSeq()
        {
            return Interlocked.Increment(ref _globalSeq);
        }

        private void HandleGlobalEvent(SerialEvent ev)
        {
            lock (_globalRingLock)
            {
                _globalRing.AddLast(ev);
                int limit = _config.MaxGlobalRingEvents > 200 ? _config.MaxGlobalRingEvents : 8000;
                while (_globalRing.Count > limit)
                {
                    _globalRing.RemoveFirst();
                }
            }
            EmitSse("event", ev.ToDict("both"));
        }

        private void HandlePortStateChanged(string portName)
        {
            EmitSse("state", GetStatusSnapshot());
        }

        public List<SerialEvent> QueryGlobalLogs(List<string> ports, long afterGlobalSeq, int limit, HashSet<string> sources)
        {
            HashSet<string> portFilter = null;
            if (ports != null && ports.Count > 0)
            {
                portFilter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < ports.Count; i++)
                {
                    PortSession resolved = ResolvePort(ports[i]);
                    if (resolved != null)
                    {
                        portFilter.Add(resolved.Port);
                    }
                    else
                    {
                        portFilter.Add(ports[i].Trim().ToUpperInvariant());
                    }
                }
            }

            int max = limit > 0 ? Math.Min(limit, 2000) : 200;
            List<SerialEvent> matches = new List<SerialEvent>();
            lock (_globalRingLock)
            {
                for (LinkedListNode<SerialEvent> node = _globalRing.First; node != null; node = node.Next)
                {
                    SerialEvent ev = node.Value;
                    if (ev.GlobalSeq <= afterGlobalSeq) continue;
                    if (portFilter != null && !portFilter.Contains(ev.Port)) continue;
                    if (sources != null && sources.Count > 0 && !sources.Contains(ev.Source)) continue;
                    matches.Add(ev);
                }
            }

            if (afterGlobalSeq <= 0 && matches.Count > max)
            {
                return matches.GetRange(matches.Count - max, max);
            }
            if (matches.Count > max)
            {
                return matches.GetRange(0, max);
            }
            return matches;
        }

        public Dictionary<string, object> GetStatusSnapshot()
        {
            List<Dictionary<string, object>> portList = new List<Dictionary<string, object>>();
            List<PortSession> sessions = GetAllSessions();
            for (int i = 0; i < sessions.Count; i++)
            {
                portList.Add(sessions[i].GetStatusDict(_config.TelnetHost));
            }
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["estop"] = _estop;
            d["estop_reason"] = _estopReason;
            d["global_seq"] = Interlocked.Read(ref _globalSeq);
            d["http_url"] = string.Format("http://{0}:{1}", _config.HttpHost, _config.HttpPort);
            d["config_path"] = _configPath;
            d["ports"] = portList;
            d["system_ports"] = GetSystemSerialPorts();
            return d;
        }

        public void SubscribeSse(Action<string, object> listener)
        {
            lock (_subLock)
            {
                _sseListeners.Add(listener);
            }
        }

        public void UnsubscribeSse(Action<string, object> listener)
        {
            lock (_subLock)
            {
                _sseListeners.Remove(listener);
            }
        }

        private void EmitSse(string eventType, object payload)
        {
            Action<string, object>[] snapshot;
            lock (_subLock)
            {
                snapshot = _sseListeners.ToArray();
            }
            for (int i = 0; i < snapshot.Length; i++)
            {
                try
                {
                    snapshot[i](eventType, payload);
                }
                catch { }
            }
        }

        public void Dispose()
        {
            List<PortSession> sessions = GetAllSessions();
            lock (_portsLock)
            {
                _sessions.Clear();
                _portOrder.Clear();
            }
            for (int i = 0; i < sessions.Count; i++)
            {
                try { sessions[i].Dispose(); } catch { }
            }
        }
    }
}
