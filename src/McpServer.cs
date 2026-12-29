using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SerialAiHub
{
    /// <summary>
    /// Standard Model Context Protocol (MCP) JSON-RPC 2.0 server over stdio (newline-delimited JSON).
    /// Connects to a running local Serial AI Hub HTTP daemon so AI agents (Antigravity, Claude Code,
    /// Cursor, etc.) can read logs and interact with COM13/COM20 alongside Xshell.
    /// </summary>
    public static class McpServer
    {
        public static int Run(string[] args)
        {
            string baseUrl = Environment.GetEnvironmentVariable("SERIAL_AI_HUB_URL");
            if (string.IsNullOrEmpty(baseUrl)) baseUrl = "http://127.0.0.1:18080";

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--url" && i + 1 < args.Length)
                {
                    baseUrl = args[++i];
                }
            }

            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);

            string line;
            while ((line = Console.In.ReadLine()) != null)
            {
                string trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;

                Dictionary<string, object> req;
                try
                {
                    req = JsonUtil.DeserializeDict(trimmed);
                }
                catch (Exception ex)
                {
                    WriteErrorResponse(null, -32700, "Parse error: " + ex.Message);
                    continue;
                }

                object id = req.ContainsKey("id") ? req["id"] : null;
                string method = JsonUtil.GetString(req, "", "method");
                Dictionary<string, object> prms = req.ContainsKey("params") ? (req["params"] as Dictionary<string, object>) : null;
                if (prms == null) prms = new Dictionary<string, object>();

                // Notifications have no id -> do not send a response
                if (id == null && method.StartsWith("notifications/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    if (method == "initialize")
                    {
                        Dictionary<string, object> res = new Dictionary<string, object>();
                        res["protocolVersion"] = JsonUtil.GetString(prms, "2024-11-05", "protocolVersion");
                        Dictionary<string, object> caps = new Dictionary<string, object>();
                        caps["tools"] = new Dictionary<string, object>();
                        res["capabilities"] = caps;
                        Dictionary<string, object> info = new Dictionary<string, object>();
                        info["name"] = "serial-ai-hub";
                        info["version"] = "1.0.0";
                        res["serverInfo"] = info;
                        WriteResultResponse(id, res);
                    }
                    else if (method == "ping")
                    {
                        WriteResultResponse(id, new Dictionary<string, object>());
                    }
                    else if (method == "tools/list")
                    {
                        Dictionary<string, object> res = new Dictionary<string, object>();
                        res["tools"] = BuildToolDefinitions();
                        WriteResultResponse(id, res);
                    }
                    else if (method == "tools/call")
                    {
                        string toolName = JsonUtil.GetString(prms, "", "name");
                        Dictionary<string, object> toolArgs = prms.ContainsKey("arguments")
                            ? (prms["arguments"] as Dictionary<string, object>)
                            : new Dictionary<string, object>();
                        if (toolArgs == null) toolArgs = new Dictionary<string, object>();

                        Dictionary<string, object> toolResult = ExecuteTool(baseUrl, toolName, toolArgs);
                        bool isError = !JsonUtil.GetBool(toolResult, true, "ok");

                        Dictionary<string, object> contentItem = new Dictionary<string, object>();
                        contentItem["type"] = "text";
                        contentItem["text"] = JsonUtil.SerializePretty(toolResult);

                        Dictionary<string, object> callResp = new Dictionary<string, object>();
                        callResp["content"] = new object[] { contentItem };
                        callResp["isError"] = isError;
                        WriteResultResponse(id, callResp);
                    }
                    else
                    {
                        WriteErrorResponse(id, -32601, "Method not found: " + method);
                    }
                }
                catch (Exception ex)
                {
                    WriteErrorResponse(id, -32603, "Internal error: " + ex.Message);
                }
            }
            return 0;
        }

        private static Dictionary<string, object> ExecuteTool(string baseUrl, string name, Dictionary<string, object> a)
        {
            if (name == "serial_list_ports")
            {
                return HubHttpClient.Request(baseUrl, "GET", "/api/ports", null, 10000);
            }

            if (name == "serial_get_status")
            {
                string port = JsonUtil.GetString(a, "", "port");
                if (!string.IsNullOrEmpty(port))
                {
                    return HubHttpClient.Request(baseUrl, "GET", "/api/ports/" + Uri.EscapeDataString(port), null, 10000);
                }
                return HubHttpClient.Request(baseUrl, "GET", "/api/ports", null, 10000);
            }

            if (name == "serial_read_logs")
            {
                List<string> q = new List<string>();
                string port = JsonUtil.GetString(a, "", "port");
                List<string> ports = JsonUtil.GetStringList(a, "ports");
                if (!string.IsNullOrEmpty(port) && ports.Count == 0)
                {
                    q.Add("port=" + Uri.EscapeDataString(port));
                }
                else if (ports.Count > 0)
                {
                    q.Add("ports=" + Uri.EscapeDataString(string.Join(",", ports.ToArray())));
                }

                long afterSeq = JsonUtil.GetLong(a, 0, "after_seq");
                long afterGlobal = JsonUtil.GetLong(a, 0, "after_global_seq");
                int limit = JsonUtil.GetInt(a, 200, "limit");
                string format = JsonUtil.GetString(a, "both", "format");
                List<string> sources = JsonUtil.GetStringList(a, "sources");

                if (afterSeq > 0) q.Add("after_seq=" + afterSeq);
                if (afterGlobal > 0) q.Add("after_global_seq=" + afterGlobal);
                q.Add("limit=" + limit);
                q.Add("format=" + Uri.EscapeDataString(format));
                if (sources.Count > 0) q.Add("sources=" + Uri.EscapeDataString(string.Join(",", sources.ToArray())));

                return HubHttpClient.Request(baseUrl, "GET", "/api/logs?" + string.Join("&", q.ToArray()), null, 15000);
            }

            if (name == "serial_send")
            {
                string port = JsonUtil.GetString(a, "", "port");
                if (string.IsNullOrEmpty(port))
                {
                    return MakeError("INVALID_ARGUMENT", "port is required");
                }
                Dictionary<string, object> body = new Dictionary<string, object>();
                body["actor"] = "ai";
                body["origin"] = "mcp";
                if (JsonUtil.HasKey(a, "text")) body["text"] = JsonUtil.GetString(a, "", "text");
                if (JsonUtil.HasKey(a, "hex")) body["hex"] = JsonUtil.GetString(a, "", "hex");
                if (JsonUtil.HasKey(a, "control_key")) body["control_key"] = JsonUtil.GetString(a, "", "control_key");
                if (JsonUtil.HasKey(a, "line_ending")) body["line_ending"] = JsonUtil.GetString(a, "", "line_ending");
                if (JsonUtil.HasKey(a, "ignore_human_pause")) body["ignore_human_pause"] = JsonUtil.GetBool(a, false, "ignore_human_pause");
                return HubHttpClient.Request(baseUrl, "POST", "/api/ports/" + Uri.EscapeDataString(port) + "/send", body, 15000);
            }

            if (name == "serial_send_and_expect")
            {
                string port = JsonUtil.GetString(a, "", "port");
                if (string.IsNullOrEmpty(port))
                {
                    return MakeError("INVALID_ARGUMENT", "port is required");
                }
                int timeoutMs = JsonUtil.GetInt(a, 5000, "timeout_ms");
                Dictionary<string, object> body = new Dictionary<string, object>();
                body["actor"] = "ai";
                body["origin"] = "mcp";
                if (JsonUtil.HasKey(a, "text")) body["text"] = JsonUtil.GetString(a, "", "text");
                if (JsonUtil.HasKey(a, "hex")) body["hex"] = JsonUtil.GetString(a, "", "hex");
                if (JsonUtil.HasKey(a, "control_key")) body["control_key"] = JsonUtil.GetString(a, "", "control_key");
                if (JsonUtil.HasKey(a, "line_ending")) body["line_ending"] = JsonUtil.GetString(a, "", "line_ending");
                if (JsonUtil.HasKey(a, "expect_text")) body["expect_text"] = JsonUtil.GetString(a, "", "expect_text");
                if (JsonUtil.HasKey(a, "expect_regex")) body["expect_regex"] = JsonUtil.GetString(a, "", "expect_regex");
                if (JsonUtil.HasKey(a, "expect_hex")) body["expect_hex"] = JsonUtil.GetString(a, "", "expect_hex");
                body["timeout_ms"] = timeoutMs;
                if (JsonUtil.HasKey(a, "ignore_human_pause")) body["ignore_human_pause"] = JsonUtil.GetBool(a, false, "ignore_human_pause");
                return HubHttpClient.Request(baseUrl, "POST", "/api/ports/" + Uri.EscapeDataString(port) + "/expect", body, timeoutMs + 5000);
            }

            if (name == "serial_set_control_lines")
            {
                string port = JsonUtil.GetString(a, "", "port");
                if (string.IsNullOrEmpty(port))
                {
                    return MakeError("INVALID_ARGUMENT", "port is required");
                }
                Dictionary<string, object> body = new Dictionary<string, object>();
                body["actor"] = "ai";
                body["origin"] = "mcp";
                if (JsonUtil.HasKey(a, "dtr")) body["dtr"] = JsonUtil.GetBool(a, false, "dtr");
                if (JsonUtil.HasKey(a, "rts")) body["rts"] = JsonUtil.GetBool(a, false, "rts");
                if (JsonUtil.HasKey(a, "break")) body["break"] = JsonUtil.GetBool(a, false, "break");
                if (JsonUtil.HasKey(a, "break_ms")) body["break_ms"] = JsonUtil.GetInt(a, 250, "break_ms");
                return HubHttpClient.Request(baseUrl, "POST", "/api/ports/" + Uri.EscapeDataString(port) + "/control", body, 15000);
            }

            if (name == "serial_manage_port")
            {
                string action = JsonUtil.GetString(a, "", "action").Trim().ToLowerInvariant();
                string port = JsonUtil.GetString(a, "", "port");
                if (string.IsNullOrEmpty(port))
                {
                    return MakeError("INVALID_ARGUMENT", "port is required");
                }
                if (action == "start" || action == "stop" || action == "restart" || action == "reconnect")
                {
                    return HubHttpClient.Request(baseUrl, "POST", "/api/ports/" + Uri.EscapeDataString(port) + "/" + action, new Dictionary<string, object>(), 15000);
                }
                if (action == "add" || action == "update")
                {
                    Dictionary<string, object> body = new Dictionary<string, object>(a);
                    if (!JsonUtil.HasKey(body, "mode")) body["mode"] = "ai_readonly";
                    return HubHttpClient.Request(baseUrl, "POST", "/api/ports", body, 15000);
                }
                return MakeError("INVALID_ACTION", "action must be one of: add, update, start, stop, restart, reconnect");
            }

            return MakeError("UNKNOWN_TOOL", "Unknown MCP tool: " + name);
        }

        private static Dictionary<string, object> MakeError(string code, string msg)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["ok"] = false;
            d["error_code"] = code;
            d["error"] = msg;
            return d;
        }

        private static List<Dictionary<string, object>> BuildToolDefinitions()
        {
            List<Dictionary<string, object>> tools = new List<Dictionary<string, object>>();

            tools.Add(ToolDef(
                "serial_list_ports",
                "List all managed serial ports (e.g. COM13, COM20), their routing state, baud rate, AI mode, Xshell Telnet endpoints, and available Windows physical COM ports.",
                Schema(new Dictionary<string, object>(), new string[0])));

            tools.Add(ToolDef(
                "serial_get_status",
                "Get detailed status for a single managed serial port (by COM name or alias) or all ports.",
                Schema(new Dictionary<string, object>
                {
                    { "port", Prop("string", "Optional port name or alias (e.g. COM13, COM20). Omit for all ports.") }
                }, new string[0])));

            tools.Add(ToolDef(
                "serial_read_logs",
                "Read recent or incremental serial logs from one port or across multiple ports in unified timestamp order. Clearly distinguishes device RX, human TX, AI TX, and system events, in text and/or hex.",
                Schema(new Dictionary<string, object>
                {
                    { "port", Prop("string", "Single port name or alias (e.g. COM13).") },
                    { "ports", Prop("string", "Comma-separated port names for cross-port timeline (e.g. COM13,COM20). Omit both port and ports to read all managed ports.") },
                    { "after_seq", Prop("integer", "Only return events with seq > after_seq (single-port incremental polling).") },
                    { "after_global_seq", Prop("integer", "Only return events with global_seq > after_global_seq (multi-port incremental polling).") },
                    { "limit", Prop("integer", "Maximum events to return (default 200, max 2000).") },
                    { "sources", Prop("string", "Optional comma-separated filter: rx,tx_human,tx_ai,sys.") },
                    { "format", Prop("string", "Output format: both (default), text, or hex.") }
                }, new string[0])));

            tools.Add(ToolDef(
                "serial_send",
                "Send text, raw hex bytes, or a control key (ctrl_c, ctrl_d, enter, break) to a managed serial port. Requires port mode to be ai_takeover and global estop inactive.",
                Schema(new Dictionary<string, object>
                {
                    { "port", Prop("string", "Target port name or alias (e.g. COM13).") },
                    { "text", Prop("string", "Text command to send.") },
                    { "line_ending", Prop("string", "Optional line ending for text: crlf, cr, lf, or none.") },
                    { "hex", Prop("string", "Hex bytes to send (e.g. 'AA 55 01 02').") },
                    { "control_key", Prop("string", "Control key: ctrl_c, ctrl_d, ctrl_z, enter, tab, esc, break.") },
                    { "ignore_human_pause", Prop("boolean", "Bypass recent human-typing pause window if explicitly intended.") }
                }, new string[] { "port" })));

            tools.Add(ToolDef(
                "serial_send_and_expect",
                "Optionally send text/hex/control_key to a serial port, then wait for subsequent device RX output matching expect_text, expect_regex, or expect_hex until matched or timeout_ms expires.",
                Schema(new Dictionary<string, object>
                {
                    { "port", Prop("string", "Target port name or alias (e.g. COM13).") },
                    { "text", Prop("string", "Optional text command to send before waiting.") },
                    { "line_ending", Prop("string", "Optional line ending for text: crlf, cr, lf, or none.") },
                    { "hex", Prop("string", "Optional hex frame to send before waiting.") },
                    { "control_key", Prop("string", "Optional control key to send before waiting.") },
                    { "expect_text", Prop("string", "Substring to wait for in device RX output.") },
                    { "expect_regex", Prop("string", "Regex pattern to wait for in device RX output.") },
                    { "expect_hex", Prop("string", "Hex byte sequence to wait for in device RX output (e.g. 'BB 66').") },
                    { "timeout_ms", Prop("integer", "Wait timeout in milliseconds (default 5000, max 120000).") }
                }, new string[] { "port" })));

            tools.Add(ToolDef(
                "serial_set_control_lines",
                "Control DTR, RTS, or send UART Break on a port (requires ai_takeover mode).",
                Schema(new Dictionary<string, object>
                {
                    { "port", Prop("string", "Target port name or alias.") },
                    { "dtr", Prop("boolean", "Set DTR state.") },
                    { "rts", Prop("boolean", "Set RTS state.") },
                    { "break", Prop("boolean", "Send UART break signal.") },
                    { "break_ms", Prop("integer", "Break duration in ms (default 250).") }
                }, new string[] { "port" })));

            tools.Add(ToolDef(
                "serial_manage_port",
                "Add, update, start, stop (release COM port), or restart routing for a serial port. Newly added ports default to safe ai_readonly mode.",
                Schema(new Dictionary<string, object>
                {
                    { "action", Prop("string", "One of: add, update, start, stop, restart, reconnect.") },
                    { "port", Prop("string", "Port name (e.g. COM13, COM20, SIM13).") },
                    { "alias", Prop("string", "Optional human-friendly alias.") },
                    { "baud_rate", Prop("integer", "Baud rate (default 115200).") },
                    { "telnet_port", Prop("integer", "Local Telnet port for Xshell (0 = auto, e.g. COM13 -> 10013).") },
                    { "sim_profile", Prop("string", "For SIMxx test ports: shell or hex.") }
                }, new string[] { "action", "port" })));

            return tools;
        }

        private static Dictionary<string, object> ToolDef(string name, string desc, Dictionary<string, object> inputSchema)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["name"] = name;
            d["description"] = desc;
            d["inputSchema"] = inputSchema;
            return d;
        }

        private static Dictionary<string, object> Schema(Dictionary<string, object> props, string[] required)
        {
            Dictionary<string, object> s = new Dictionary<string, object>();
            s["type"] = "object";
            s["properties"] = props;
            if (required != null && required.Length > 0)
            {
                s["required"] = required;
            }
            return s;
        }

        private static Dictionary<string, object> Prop(string type, string desc)
        {
            Dictionary<string, object> p = new Dictionary<string, object>();
            p["type"] = type;
            p["description"] = desc;
            return p;
        }

        private static void WriteResultResponse(object id, object result)
        {
            Dictionary<string, object> resp = new Dictionary<string, object>();
            resp["jsonrpc"] = "2.0";
            resp["id"] = id;
            resp["result"] = result;
            Console.Out.WriteLine(JsonUtil.Serialize(resp));
            Console.Out.Flush();
        }

        private static void WriteErrorResponse(object id, int code, string message)
        {
            Dictionary<string, object> err = new Dictionary<string, object>();
            err["code"] = code;
            err["message"] = message;
            Dictionary<string, object> resp = new Dictionary<string, object>();
            resp["jsonrpc"] = "2.0";
            resp["id"] = id;
            resp["error"] = err;
            Console.Out.WriteLine(JsonUtil.Serialize(resp));
            Console.Out.Flush();
        }
    }
}
