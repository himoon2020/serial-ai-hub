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
    /// Zero-privilege HTTP/1.1 + Server-Sent Events (SSE) server built directly on TcpListener
    /// so it never requires Windows Administrator privileges or netsh URLACL reservations.
    /// </summary>
    public class HttpServer : IDisposable
    {
        private readonly HubManager _hub;
        private readonly string _host;
        private readonly int _port;
        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _running;

        public HttpServer(HubManager hub, string host, int port)
        {
            _hub = hub;
            _host = string.IsNullOrEmpty(host) ? "127.0.0.1" : host;
            _port = port > 0 ? port : 18080;
        }

        public void Start()
        {
            if (_running) return;
            IPAddress ip = IPAddress.Loopback;
            try { ip = IPAddress.Parse(_host); } catch { }
            _listener = new TcpListener(ip, _port);
            _listener.Start();
            _running = true;

            _acceptThread = new Thread(AcceptLoop);
            _acceptThread.IsBackground = true;
            _acceptThread.Name = "HttpAccept";
            _acceptThread.Start();
        }

        public void Stop()
        {
            _running = false;
            try { if (_listener != null) _listener.Stop(); } catch { }
        }

        public void Dispose()
        {
            Stop();
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    TcpClient client = _listener.AcceptTcpClient();
                    client.NoDelay = true;
                    ThreadPool.QueueUserWorkItem(HandleClient, client);
                }
                catch
                {
                    if (!_running) break;
                    Thread.Sleep(50);
                }
            }
        }

        private void HandleClient(object state)
        {
            TcpClient client = (TcpClient)state;
            try
            {
                using (client)
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    HttpReq req = ReadHttpRequest(stream);
                    if (req == null)
                    {
                        return;
                    }

                    if (req.Method == "OPTIONS")
                    {
                        WriteResponse(stream, 204, "No Content", "text/plain", new byte[0]);
                        return;
                    }

                    if (req.Method == "GET" && req.Path == "/api/events")
                    {
                        HandleSse(stream);
                        return;
                    }

                    RouteRequest(req, stream);
                }
            }
            catch
            {
                // Ignore client socket teardown errors
            }
        }

        private void RouteRequest(HttpReq req, NetworkStream stream)
        {
            try
            {
                string method = req.Method;
                string path = req.Path;

                if (method == "GET" && (path == "/" || path == "/index.html"))
                {
                    WriteResponse(stream, 200, "OK", "text/html; charset=utf-8", ByteUtil.EncodeUtf8(WebUiAssets.IndexHtml));
                    return;
                }

                if (method == "GET" && path == "/api/health")
                {
                    Dictionary<string, object> d = new Dictionary<string, object>();
                    d["ok"] = true;
                    d["service"] = "serial-ai-hub";
                    d["version"] = "1.0.0";
                    d["pid"] = System.Diagnostics.Process.GetCurrentProcess().Id;
                    d["estop"] = _hub.IsEstopActive;
                    WriteJson(stream, 200, d);
                    return;
                }

                if (method == "GET" && path == "/api/system-ports")
                {
                    Dictionary<string, object> d = new Dictionary<string, object>();
                    d["ok"] = true;
                    d["system_ports"] = _hub.GetSystemSerialPorts();
                    WriteJson(stream, 200, d);
                    return;
                }

                if (method == "GET" && path == "/api/ports")
                {
                    Dictionary<string, object> snap = _hub.GetStatusSnapshot();
                    snap["ok"] = true;
                    WriteJson(stream, 200, snap);
                    return;
                }

                if (method == "POST" && path == "/api/ports")
                {
                    Dictionary<string, object> body = JsonUtil.DeserializeDict(req.Body);
                    PortConfig pc = JsonUtil.ParsePortConfig(body);
                    if (string.IsNullOrEmpty(pc.Port))
                    {
                        WriteError(stream, 400, "INVALID_PORT", "port is required (e.g. COM13, SIM13)");
                        return;
                    }
                    PortSession s = _hub.AddOrReplacePort(pc);
                    Dictionary<string, object> resp = new Dictionary<string, object>();
                    resp["ok"] = true;
                    resp["port"] = s.GetStatusDict(_hub.Config.TelnetHost);
                    WriteJson(stream, 200, resp);
                    return;
                }

                if (method == "POST" && path == "/api/config/save")
                {
                    string savedPath;
                    string err;
                    bool ok = _hub.SaveConfig(out savedPath, out err);
                    Dictionary<string, object> resp = new Dictionary<string, object>();
                    resp["ok"] = ok;
                    resp["config_path"] = savedPath;
                    if (!ok) resp["error"] = err;
                    WriteJson(stream, ok ? 200 : 400, resp);
                    return;
                }

                if (method == "POST" && path == "/api/estop")
                {
                    Dictionary<string, object> body = JsonUtil.DeserializeDict(req.Body);
                    bool active = JsonUtil.GetBool(body, true, "active", "enabled", "estop");
                    string reason = JsonUtil.GetString(body, "", "reason");
                    _hub.SetEstop(active, reason);
                    Dictionary<string, object> resp = new Dictionary<string, object>();
                    resp["ok"] = true;
                    resp["estop"] = _hub.IsEstopActive;
                    resp["estop_reason"] = _hub.EstopReason;
                    WriteJson(stream, 200, resp);
                    return;
                }

                if (method == "GET" && path == "/api/logs")
                {
                    HandleGetLogs(req, stream);
                    return;
                }

                // Routes under /api/ports/{port}[/{action}]
                if (path.StartsWith("/api/ports/", StringComparison.OrdinalIgnoreCase))
                {
                    string rest = path.Substring("/api/ports/".Length).TrimEnd('/');
                    string[] parts = rest.Split('/');
                    string portKey = Uri.UnescapeDataString(parts[0]);
                    string action = parts.Length > 1 ? parts[1].ToLowerInvariant() : "";

                    if (method == "DELETE" && string.IsNullOrEmpty(action))
                    {
                        bool removed = _hub.RemovePort(portKey);
                        if (!removed)
                        {
                            WriteError(stream, 404, "PORT_NOT_FOUND", "Port not found: " + portKey);
                            return;
                        }
                        Dictionary<string, object> resp = new Dictionary<string, object>();
                        resp["ok"] = true;
                        resp["removed"] = portKey;
                        WriteJson(stream, 200, resp);
                        return;
                    }

                    PortSession session = _hub.ResolvePort(portKey);
                    if (session == null)
                    {
                        WriteError(stream, 404, "PORT_NOT_FOUND", "Managed port not found: " + portKey);
                        return;
                    }

                    if (method == "GET" && string.IsNullOrEmpty(action))
                    {
                        Dictionary<string, object> resp = new Dictionary<string, object>();
                        resp["ok"] = true;
                        resp["port"] = session.GetStatusDict(_hub.Config.TelnetHost);
                        WriteJson(stream, 200, resp);
                        return;
                    }

                    if (method == "POST" && action == "start")
                    {
                        PortSession started = _hub.StartPort(session.Port);
                        Dictionary<string, object> resp = new Dictionary<string, object>();
                        resp["ok"] = true;
                        resp["port"] = started.GetStatusDict(_hub.Config.TelnetHost);
                        WriteJson(stream, 200, resp);
                        return;
                    }

                    if (method == "POST" && action == "stop")
                    {
                        PortSession stopped = _hub.StopPort(session.Port);
                        Dictionary<string, object> resp = new Dictionary<string, object>();
                        resp["ok"] = true;
                        resp["port"] = stopped.GetStatusDict(_hub.Config.TelnetHost);
                        WriteJson(stream, 200, resp);
                        return;
                    }

                    if (method == "POST" && action == "restart")
                    {
                        PortSession restarted = _hub.RestartPort(session.Port);
                        Dictionary<string, object> resp = new Dictionary<string, object>();
                        resp["ok"] = true;
                        resp["port"] = restarted.GetStatusDict(_hub.Config.TelnetHost);
                        WriteJson(stream, 200, resp);
                        return;
                    }

                    if (method == "POST" && action == "mode")
                    {
                        Dictionary<string, object> body = JsonUtil.DeserializeDict(req.Body);
                        if (JsonUtil.HasKey(body, "mode"))
                        {
                            AccessMode m = AccessModeUtil.Parse(JsonUtil.GetString(body, "ai_readonly", "mode"));
                            string origin = JsonUtil.GetString(body, "web", "origin");
                            session.SetMode(m, origin);
                        }
                        bool? mirror = JsonUtil.HasKey(body, "mirror_ai_tx_to_telnet")
                            ? (bool?)JsonUtil.GetBool(body, false, "mirror_ai_tx_to_telnet")
                            : null;
                        int? pauseMs = JsonUtil.HasKey(body, "human_priority_pause_ms")
                            ? (int?)JsonUtil.GetInt(body, 1500, "human_priority_pause_ms")
                            : null;
                        string alias = JsonUtil.HasKey(body, "alias")
                            ? JsonUtil.GetString(body, "", "alias")
                            : null;
                        if (mirror.HasValue || pauseMs.HasValue || alias != null)
                        {
                            session.UpdateOptions(mirror, pauseMs, alias);
                        }
                        _hub.TryAutoSaveConfig();
                        Dictionary<string, object> resp = new Dictionary<string, object>();
                        resp["ok"] = true;
                        resp["port"] = session.GetStatusDict(_hub.Config.TelnetHost);
                        WriteJson(stream, 200, resp);
                        return;
                    }

                    if (method == "POST" && action == "reconnect")
                    {
                        string err;
                        bool ok = session.ReconnectNow(out err);
                        Dictionary<string, object> resp = new Dictionary<string, object>();
                        resp["ok"] = ok;
                        if (!ok) resp["error"] = err;
                        resp["port"] = session.GetStatusDict(_hub.Config.TelnetHost);
                        WriteJson(stream, ok ? 200 : 502, resp);
                        return;
                    }

                    if (method == "POST" && action == "send")
                    {
                        HandlePortSend(session, req, stream);
                        return;
                    }

                    if (method == "POST" && action == "expect")
                    {
                        HandlePortExpect(session, req, stream);
                        return;
                    }

                    if (method == "POST" && action == "control")
                    {
                        HandlePortControl(session, req, stream);
                        return;
                    }
                }

                WriteError(stream, 404, "NOT_FOUND", "Endpoint not found: " + method + " " + path);
            }
            catch (Exception ex)
            {
                WriteError(stream, 500, "INTERNAL_ERROR", ex.Message);
            }
        }

        private void HandleGetLogs(HttpReq req, NetworkStream stream)
        {
            string singlePort = req.QueryVal("port", "");
            string multiPorts = req.QueryVal("ports", "");
            long afterSeq = ParseLong(req.QueryVal("after_seq", "0"), 0);
            long afterGlobalSeq = ParseLong(req.QueryVal("after_global_seq", "0"), 0);
            int limit = (int)ParseLong(req.QueryVal("limit", "200"), 200);
            string format = req.QueryVal("format", "both");
            string sourcesRaw = req.QueryVal("sources", "");

            HashSet<string> sourceFilter = null;
            if (!string.IsNullOrEmpty(sourcesRaw))
            {
                sourceFilter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string[] parts = sourcesRaw.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    sourceFilter.Add(parts[i].Trim().ToLowerInvariant());
                }
            }

            List<SerialEvent> events;
            if (!string.IsNullOrEmpty(singlePort) && string.IsNullOrEmpty(multiPorts))
            {
                PortSession s = _hub.ResolvePort(singlePort);
                if (s == null)
                {
                    WriteError(stream, 404, "PORT_NOT_FOUND", "Managed port not found: " + singlePort);
                    return;
                }
                events = s.GetEventsAfter(afterSeq, limit, sourceFilter);
            }
            else
            {
                List<string> portList = new List<string>();
                if (!string.IsNullOrEmpty(multiPorts))
                {
                    string[] pParts = multiPorts.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < pParts.Length; i++)
                    {
                        portList.Add(pParts[i].Trim());
                    }
                }
                events = _hub.QueryGlobalLogs(portList, afterGlobalSeq, limit, sourceFilter);
            }

            List<Dictionary<string, object>> outEvents = new List<Dictionary<string, object>>(events.Count);
            long latestSeq = afterSeq;
            long latestGlobalSeq = afterGlobalSeq;
            for (int i = 0; i < events.Count; i++)
            {
                SerialEvent ev = events[i];
                if (ev.Seq > latestSeq) latestSeq = ev.Seq;
                if (ev.GlobalSeq > latestGlobalSeq) latestGlobalSeq = ev.GlobalSeq;
                outEvents.Add(ev.ToDict(format));
            }

            Dictionary<string, object> resp = new Dictionary<string, object>();
            resp["ok"] = true;
            resp["count"] = outEvents.Count;
            resp["latest_seq"] = latestSeq;
            resp["latest_global_seq"] = latestGlobalSeq;
            resp["events"] = outEvents;
            WriteJson(stream, 200, resp);
        }

        private void HandlePortSend(PortSession session, HttpReq req, NetworkStream stream)
        {
            Dictionary<string, object> body = JsonUtil.DeserializeDict(req.Body);
            string actor = JsonUtil.GetString(body, "human", "actor");
            string origin = JsonUtil.GetString(body, actor == "ai" ? "api:ai" : "web", "origin");
            bool ignoreHumanPause = JsonUtil.GetBool(body, false, "ignore_human_pause");

            byte[] payload;
            bool isBreak;
            string parseErr;
            if (!BuildPayload(body, out payload, out isBreak, out parseErr))
            {
                WriteError(stream, 400, "INVALID_PAYLOAD", parseErr);
                return;
            }

            SendResult res;
            if (isBreak)
            {
                int breakMs = JsonUtil.GetInt(body, 250, "break_ms");
                res = session.SendControlLines(null, null, true, breakMs, actor, origin);
            }
            else
            {
                res = session.SendBytes(payload, actor, origin, ignoreHumanPause);
            }

            int status = res.Ok ? 200 : (res.ErrorCode == "MODE_DENIED" || res.ErrorCode == "ESTOP_ACTIVE" ? 403 : (res.ErrorCode == "HUMAN_PRIORITY" ? 409 : 400));
            WriteJson(stream, status, res.ToDict());
        }

        private void HandlePortExpect(PortSession session, HttpReq req, NetworkStream stream)
        {
            Dictionary<string, object> body = JsonUtil.DeserializeDict(req.Body);
            string actor = JsonUtil.GetString(body, "ai", "actor");
            string origin = JsonUtil.GetString(body, actor == "ai" ? "api:ai" : "web", "origin");
            bool ignoreHumanPause = JsonUtil.GetBool(body, false, "ignore_human_pause");
            string expectText = JsonUtil.GetString(body, "", "expect_text", "expect");
            string expectRegex = JsonUtil.GetString(body, "", "expect_regex");
            string expectHex = JsonUtil.GetString(body, "", "expect_hex");
            int timeoutMs = JsonUtil.GetInt(body, 5000, "timeout_ms");

            byte[] payload = null;
            bool hasSend = JsonUtil.HasKey(body, "text") || JsonUtil.HasKey(body, "hex") || JsonUtil.HasKey(body, "control_key");
            if (hasSend)
            {
                bool isBreak;
                string parseErr;
                if (!BuildPayload(body, out payload, out isBreak, out parseErr))
                {
                    WriteError(stream, 400, "INVALID_PAYLOAD", parseErr);
                    return;
                }
                if (isBreak)
                {
                    SendResult brk = session.SendControlLines(null, null, true, 250, actor, origin);
                    if (!brk.Ok)
                    {
                        WriteJson(stream, 403, brk.ToDict());
                        return;
                    }
                    payload = null;
                }
            }

            ExpectResult res = session.SendAndExpect(payload, actor, origin, expectText, expectRegex, expectHex, timeoutMs, ignoreHumanPause);
            int status = res.Ok ? 200 : (res.ErrorCode == "MODE_DENIED" || res.ErrorCode == "ESTOP_ACTIVE" ? 403 : (res.ErrorCode == "HUMAN_PRIORITY" ? 409 : 400));
            WriteJson(stream, status, res.ToDict());
        }

        private void HandlePortControl(PortSession session, HttpReq req, NetworkStream stream)
        {
            Dictionary<string, object> body = JsonUtil.DeserializeDict(req.Body);
            string actor = JsonUtil.GetString(body, "human", "actor");
            string origin = JsonUtil.GetString(body, actor == "ai" ? "api:ai" : "web", "origin");
            bool? dtr = JsonUtil.HasKey(body, "dtr") ? (bool?)JsonUtil.GetBool(body, false, "dtr") : null;
            bool? rts = JsonUtil.HasKey(body, "rts") ? (bool?)JsonUtil.GetBool(body, false, "rts") : null;
            bool sendBreak = JsonUtil.GetBool(body, false, "break");
            int breakMs = JsonUtil.GetInt(body, 250, "break_ms");

            SendResult res = session.SendControlLines(dtr, rts, sendBreak, breakMs, actor, origin);
            int status = res.Ok ? 200 : (res.ErrorCode == "MODE_DENIED" || res.ErrorCode == "ESTOP_ACTIVE" ? 403 : 400);
            WriteJson(stream, status, res.ToDict());
        }

        private static bool BuildPayload(Dictionary<string, object> body, out byte[] payload, out bool isBreak, out string error)
        {
            payload = new byte[0];
            isBreak = false;
            error = "";

            string controlKey = JsonUtil.GetString(body, "", "control_key", "controlKey");
            if (!string.IsNullOrEmpty(controlKey))
            {
                if (!ByteUtil.ResolveControlKey(controlKey, out payload, out isBreak))
                {
                    error = "Unknown control_key: " + controlKey;
                    return false;
                }
                return true;
            }

            string hex = JsonUtil.GetString(body, "", "hex");
            if (!string.IsNullOrEmpty(hex))
            {
                return ByteUtil.ParseHexString(hex, out payload, out error);
            }

            if (JsonUtil.HasKey(body, "text"))
            {
                string text = JsonUtil.GetString(body, "", "text");
                string le = ByteUtil.ResolveLineEnding(JsonUtil.GetString(body, "", "line_ending", "lineEnding"));
                payload = ByteUtil.EncodeUtf8(text + le);
                if (payload.Length == 0)
                {
                    error = "Text payload is empty";
                    return false;
                }
                return true;
            }

            error = "One of 'text', 'hex', or 'control_key' is required";
            return false;
        }

        private void HandleSse(NetworkStream stream)
        {
            string headers =
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: text/event-stream; charset=utf-8\r\n" +
                "Cache-Control: no-cache, no-store\r\n" +
                "Connection: keep-alive\r\n" +
                "Access-Control-Allow-Origin: *\r\n" +
                "X-Accel-Buffering: no\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
            stream.Write(headerBytes, 0, headerBytes.Length);
            stream.Flush();

            Queue<string> queue = new Queue<string>();
            object qLock = new object();
            AutoResetEvent signal = new AutoResetEvent(false);

            Action<string, object> listener = delegate(string evType, object payload)
            {
                string frame = "event: " + evType + "\ndata: " + JsonUtil.Serialize(payload) + "\n\n";
                lock (qLock)
                {
                    if (queue.Count > 2000) queue.Dequeue();
                    queue.Enqueue(frame);
                }
                try { signal.Set(); } catch { }
            };

            // Initial snapshot immediately on connect
            listener("state", _hub.GetStatusSnapshot());
            _hub.SubscribeSse(listener);

            try
            {
                long lastWrite = ByteUtil.UtcNowMs();
                while (_running)
                {
                    string nextFrame = null;
                    lock (qLock)
                    {
                        if (queue.Count > 0)
                        {
                            nextFrame = queue.Dequeue();
                        }
                    }

                    if (nextFrame != null)
                    {
                        byte[] bytes = ByteUtil.EncodeUtf8(nextFrame);
                        stream.Write(bytes, 0, bytes.Length);
                        stream.Flush();
                        lastWrite = ByteUtil.UtcNowMs();
                        continue;
                    }

                    if (ByteUtil.UtcNowMs() - lastWrite >= 15000)
                    {
                        byte[] ping = Encoding.ASCII.GetBytes(": ping\n\n");
                        stream.Write(ping, 0, ping.Length);
                        stream.Flush();
                        lastWrite = ByteUtil.UtcNowMs();
                    }

                    signal.WaitOne(200);
                }
            }
            catch
            {
                // Client disconnected
            }
            finally
            {
                _hub.UnsubscribeSse(listener);
                try { signal.Dispose(); } catch { }
            }
        }

        private static HttpReq ReadHttpRequest(NetworkStream stream)
        {
            MemoryStream headerBuf = new MemoryStream();
            byte[] single = new byte[1];
            int match = 0;
            int totalHeaderBytes = 0;

            while (totalHeaderBytes < 65536)
            {
                int n = stream.Read(single, 0, 1);
                if (n <= 0)
                {
                    return null;
                }
                byte b = single[0];
                headerBuf.WriteByte(b);
                totalHeaderBytes++;

                if ((match == 0 && b == '\r') ||
                    (match == 1 && b == '\n') ||
                    (match == 2 && b == '\r') ||
                    (match == 3 && b == '\n'))
                {
                    match++;
                    if (match == 4) break;
                }
                else
                {
                    match = (b == '\r') ? 1 : 0;
                }
            }

            if (match != 4) return null;

            string headerText = Encoding.ASCII.GetString(headerBuf.ToArray());
            string[] lines = headerText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0 || string.IsNullOrEmpty(lines[0])) return null;

            string[] reqParts = lines[0].Split(' ');
            if (reqParts.Length < 2) return null;

            HttpReq req = new HttpReq();
            req.Method = reqParts[0].Trim().ToUpperInvariant();
            string rawTarget = reqParts[1].Trim();
            int qIdx = rawTarget.IndexOf('?');
            if (qIdx >= 0)
            {
                req.Path = rawTarget.Substring(0, qIdx);
                ParseQuery(rawTarget.Substring(qIdx + 1), req.Query);
            }
            else
            {
                req.Path = rawTarget;
            }

            int contentLength = 0;
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrEmpty(line)) break;
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                string k = line.Substring(0, colon).Trim().ToLowerInvariant();
                string v = line.Substring(colon + 1).Trim();
                req.Headers[k] = v;
                if (k == "content-length")
                {
                    int.TryParse(v, out contentLength);
                }
            }

            if (contentLength > 0 && contentLength <= 10 * 1024 * 1024)
            {
                byte[] bodyBytes = new byte[contentLength];
                int read = 0;
                while (read < contentLength)
                {
                    int n = stream.Read(bodyBytes, read, contentLength - read);
                    if (n <= 0) break;
                    read += n;
                }
                req.Body = ByteUtil.DecodeText(bodyBytes, 0, read);
            }

            return req;
        }

        private static void ParseQuery(string qs, Dictionary<string, string> target)
        {
            if (string.IsNullOrEmpty(qs)) return;
            string[] pairs = qs.Split('&');
            for (int i = 0; i < pairs.Length; i++)
            {
                string p = pairs[i];
                if (string.IsNullOrEmpty(p)) continue;
                int eq = p.IndexOf('=');
                string k = eq >= 0 ? p.Substring(0, eq) : p;
                string v = eq >= 0 ? p.Substring(eq + 1) : "";
                k = Uri.UnescapeDataString(k.Replace('+', ' '));
                v = Uri.UnescapeDataString(v.Replace('+', ' '));
                target[k] = v;
            }
        }

        private static long ParseLong(string s, long defVal)
        {
            long val;
            if (long.TryParse(s, out val)) return val;
            return defVal;
        }

        private static void WriteError(NetworkStream stream, int code, string errorCode, string message)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["ok"] = false;
            d["error_code"] = errorCode;
            d["error"] = message;
            WriteJson(stream, code, d);
        }

        private static void WriteJson(NetworkStream stream, int code, object payload)
        {
            string json = JsonUtil.Serialize(payload);
            WriteResponse(stream, code, StatusText(code), "application/json; charset=utf-8", ByteUtil.EncodeUtf8(json));
        }

        private static void WriteResponse(NetworkStream stream, int code, string reason, string contentType, byte[] body)
        {
            string header = string.Format(
                "HTTP/1.1 {0} {1}\r\n" +
                "Content-Type: {2}\r\n" +
                "Content-Length: {3}\r\n" +
                "Cache-Control: no-store\r\n" +
                "Access-Control-Allow-Origin: *\r\n" +
                "Access-Control-Allow-Methods: GET, POST, DELETE, OPTIONS\r\n" +
                "Access-Control-Allow-Headers: Content-Type\r\n" +
                "Connection: close\r\n\r\n",
                code, reason, contentType, body.Length);
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            stream.Write(headerBytes, 0, headerBytes.Length);
            if (body.Length > 0)
            {
                stream.Write(body, 0, body.Length);
            }
            stream.Flush();
        }

        private static string StatusText(int code)
        {
            switch (code)
            {
                case 200: return "OK";
                case 204: return "No Content";
                case 400: return "Bad Request";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 409: return "Conflict";
                case 502: return "Bad Gateway";
                default: return "Internal Server Error";
            }
        }

        private class HttpReq
        {
            public string Method { get; set; }
            public string Path { get; set; }
            public string Body { get; set; }
            public Dictionary<string, string> Headers { get; private set; }
            public Dictionary<string, string> Query { get; private set; }

            public HttpReq()
            {
                Method = "GET";
                Path = "/";
                Body = "";
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                Query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }

            public string QueryVal(string key, string defVal)
            {
                string val;
                if (Query.TryGetValue(key, out val))
                {
                    return val;
                }
                return defVal;
            }
        }
    }
}
