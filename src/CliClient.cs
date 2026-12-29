using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;

namespace SerialAiHub
{
    public static class HubHttpClient
    {
        public static Dictionary<string, object> Request(string baseUrl, string method, string path, object bodyObj, int timeoutMs)
        {
            string url = baseUrl.TrimEnd('/') + path;
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = method;
            req.Timeout = timeoutMs > 0 ? timeoutMs : 15000;
            req.ReadWriteTimeout = req.Timeout;
            req.Proxy = null;

            if (bodyObj != null)
            {
                string json = JsonUtil.Serialize(bodyObj);
                byte[] bytes = ByteUtil.EncodeUtf8(json);
                req.ContentType = "application/json; charset=utf-8";
                req.ContentLength = bytes.Length;
                using (Stream s = req.GetRequestStream())
                {
                    s.Write(bytes, 0, bytes.Length);
                }
            }

            try
            {
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream rs = resp.GetResponseStream())
                using (StreamReader sr = new StreamReader(rs, Encoding.UTF8))
                {
                    string text = sr.ReadToEnd();
                    return JsonUtil.DeserializeDict(text);
                }
            }
            catch (WebException wex)
            {
                if (wex.Response != null)
                {
                    using (HttpWebResponse errResp = (HttpWebResponse)wex.Response)
                    using (Stream rs = errResp.GetResponseStream())
                    using (StreamReader sr = new StreamReader(rs, Encoding.UTF8))
                    {
                        string text = sr.ReadToEnd();
                        try
                        {
                            return JsonUtil.DeserializeDict(text);
                        }
                        catch
                        {
                            Dictionary<string, object> err = new Dictionary<string, object>();
                            err["ok"] = false;
                            err["error_code"] = "HTTP_" + (int)errResp.StatusCode;
                            err["error"] = text;
                            return err;
                        }
                    }
                }
                Dictionary<string, object> connErr = new Dictionary<string, object>();
                connErr["ok"] = false;
                connErr["error_code"] = "HUB_UNREACHABLE";
                connErr["error"] = "Cannot connect to Serial AI Hub at " + baseUrl + " (" + wex.Message + "). Is 'serial-ai-hub.exe serve' running?";
                return connErr;
            }
        }
    }

    public static class CliClient
    {
        public static int Run(string[] args)
        {
            string baseUrl = Environment.GetEnvironmentVariable("SERIAL_AI_HUB_URL");
            if (string.IsNullOrEmpty(baseUrl)) baseUrl = "http://127.0.0.1:18080";

            List<string> positional = new List<string>();
            Dictionary<string, string> flags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a.StartsWith("--"))
                {
                    string key = a.Substring(2);
                    int eq = key.IndexOf('=');
                    if (eq > 0)
                    {
                        flags[key.Substring(0, eq)] = key.Substring(eq + 1);
                    }
                    else if (i + 1 < args.Length && !args[i + 1].StartsWith("--"))
                    {
                        flags[key] = args[++i];
                    }
                    else
                    {
                        flags[key] = "true";
                    }
                }
                else
                {
                    positional.Add(a);
                }
            }

            if (flags.ContainsKey("url"))
            {
                baseUrl = flags["url"];
            }

            if (positional.Count == 0 || positional[0] == "help" || flags.ContainsKey("help"))
            {
                PrintHelp();
                return 0;
            }

            string cmd = positional[0].ToLowerInvariant();
            Dictionary<string, object> result = null;

            if (cmd == "list" || cmd == "status")
            {
                if (positional.Count >= 2)
                {
                    result = HubHttpClient.Request(baseUrl, "GET", "/api/ports/" + Uri.EscapeDataString(positional[1]), null, 10000);
                }
                else
                {
                    result = HubHttpClient.Request(baseUrl, "GET", "/api/ports", null, 10000);
                }
            }
            else if (cmd == "scan")
            {
                result = HubHttpClient.Request(baseUrl, "GET", "/api/system-ports", null, 10000);
            }
            else if (cmd == "add" || cmd == "open")
            {
                if (positional.Count < 2)
                {
                    Console.Error.WriteLine("Usage: serial-ai-hub cli add <PORT> [--baud 115200] [--alias NAME] [--telnet-port 10013] [--mode ai_readonly] [--sim-profile shell|hex]");
                    return 2;
                }
                Dictionary<string, object> body = new Dictionary<string, object>();
                body["port"] = positional[1];
                if (flags.ContainsKey("baud")) body["baud_rate"] = int.Parse(flags["baud"]);
                if (flags.ContainsKey("alias")) body["alias"] = flags["alias"];
                if (flags.ContainsKey("telnet-port")) body["telnet_port"] = int.Parse(flags["telnet-port"]);
                if (flags.ContainsKey("mode")) body["mode"] = flags["mode"];
                if (flags.ContainsKey("sim-profile")) body["sim_profile"] = flags["sim-profile"];
                if (flags.ContainsKey("disabled")) body["enabled"] = false;
                result = HubHttpClient.Request(baseUrl, "POST", "/api/ports", body, 10000);
            }
            else if (cmd == "start" || cmd == "stop" || cmd == "restart" || cmd == "reconnect")
            {
                if (positional.Count < 2)
                {
                    Console.Error.WriteLine("Usage: serial-ai-hub cli " + cmd + " <PORT>");
                    return 2;
                }
                result = HubHttpClient.Request(baseUrl, "POST", "/api/ports/" + Uri.EscapeDataString(positional[1]) + "/" + cmd, new Dictionary<string, object>(), 10000);
            }
            else if (cmd == "remove" || cmd == "delete")
            {
                if (positional.Count < 2)
                {
                    Console.Error.WriteLine("Usage: serial-ai-hub cli remove <PORT>");
                    return 2;
                }
                result = HubHttpClient.Request(baseUrl, "DELETE", "/api/ports/" + Uri.EscapeDataString(positional[1]), null, 10000);
            }
            else if (cmd == "mode")
            {
                if (positional.Count < 3)
                {
                    Console.Error.WriteLine("Usage: serial-ai-hub cli mode <PORT> <manual|ai_readonly|ai_takeover>");
                    return 2;
                }
                Dictionary<string, object> body = new Dictionary<string, object>();
                body["mode"] = positional[2];
                body["origin"] = "cli";
                if (flags.ContainsKey("mirror-ai")) body["mirror_ai_tx_to_telnet"] = flags["mirror-ai"] == "true";
                result = HubHttpClient.Request(baseUrl, "POST", "/api/ports/" + Uri.EscapeDataString(positional[1]) + "/mode", body, 10000);
            }
            else if (cmd == "estop")
            {
                bool active = positional.Count < 2 || positional[1].ToLowerInvariant() != "off";
                Dictionary<string, object> body = new Dictionary<string, object>();
                body["active"] = active;
                if (flags.ContainsKey("reason")) body["reason"] = flags["reason"];
                result = HubHttpClient.Request(baseUrl, "POST", "/api/estop", body, 10000);
            }
            else if (cmd == "read" || cmd == "logs")
            {
                List<string> q = new List<string>();
                if (positional.Count >= 2)
                {
                    string target = positional[1];
                    if (target.Contains(","))
                    {
                        q.Add("ports=" + Uri.EscapeDataString(target));
                    }
                    else
                    {
                        q.Add("port=" + Uri.EscapeDataString(target));
                    }
                }
                if (flags.ContainsKey("ports")) q.Add("ports=" + Uri.EscapeDataString(flags["ports"]));
                if (flags.ContainsKey("after-seq")) q.Add("after_seq=" + Uri.EscapeDataString(flags["after-seq"]));
                if (flags.ContainsKey("after-global-seq")) q.Add("after_global_seq=" + Uri.EscapeDataString(flags["after-global-seq"]));
                if (flags.ContainsKey("limit")) q.Add("limit=" + Uri.EscapeDataString(flags["limit"]));
                if (flags.ContainsKey("sources")) q.Add("sources=" + Uri.EscapeDataString(flags["sources"]));
                if (flags.ContainsKey("format")) q.Add("format=" + Uri.EscapeDataString(flags["format"]));
                string qs = q.Count > 0 ? ("?" + string.Join("&", q.ToArray())) : "";
                result = HubHttpClient.Request(baseUrl, "GET", "/api/logs" + qs, null, 15000);
            }
            else if (cmd == "send")
            {
                if (positional.Count < 2)
                {
                    Console.Error.WriteLine("Usage: serial-ai-hub cli send <PORT> [--text CMD] [--hex \"AA 55\"] [--control ctrl_c] [--line-ending crlf] [--actor ai|human]");
                    return 2;
                }
                Dictionary<string, object> body = new Dictionary<string, object>();
                body["actor"] = flags.ContainsKey("actor") ? flags["actor"] : "ai";
                body["origin"] = "cli";
                if (flags.ContainsKey("text")) body["text"] = flags["text"];
                else if (positional.Count >= 3 && !flags.ContainsKey("hex") && !flags.ContainsKey("control")) body["text"] = positional[2];
                if (flags.ContainsKey("hex")) body["hex"] = flags["hex"];
                if (flags.ContainsKey("control")) body["control_key"] = flags["control"];
                if (flags.ContainsKey("line-ending")) body["line_ending"] = flags["line-ending"];
                if (flags.ContainsKey("ignore-human-pause")) body["ignore_human_pause"] = true;
                result = HubHttpClient.Request(baseUrl, "POST", "/api/ports/" + Uri.EscapeDataString(positional[1]) + "/send", body, 15000);
            }
            else if (cmd == "expect")
            {
                if (positional.Count < 2)
                {
                    Console.Error.WriteLine("Usage: serial-ai-hub cli expect <PORT> [--text CMD] [--hex \"AA 55\"] [--expect STR] [--expect-regex REGEX] [--expect-hex HEX] [--timeout-ms 5000]");
                    return 2;
                }
                Dictionary<string, object> body = new Dictionary<string, object>();
                body["actor"] = flags.ContainsKey("actor") ? flags["actor"] : "ai";
                body["origin"] = "cli";
                if (flags.ContainsKey("text")) body["text"] = flags["text"];
                if (flags.ContainsKey("hex")) body["hex"] = flags["hex"];
                if (flags.ContainsKey("control")) body["control_key"] = flags["control"];
                if (flags.ContainsKey("line-ending")) body["line_ending"] = flags["line-ending"];
                if (flags.ContainsKey("expect")) body["expect_text"] = flags["expect"];
                if (flags.ContainsKey("expect-regex")) body["expect_regex"] = flags["expect-regex"];
                if (flags.ContainsKey("expect-hex")) body["expect_hex"] = flags["expect-hex"];
                int timeoutMs = flags.ContainsKey("timeout-ms") ? int.Parse(flags["timeout-ms"]) : 5000;
                body["timeout_ms"] = timeoutMs;
                if (flags.ContainsKey("ignore-human-pause")) body["ignore_human_pause"] = true;
                result = HubHttpClient.Request(baseUrl, "POST", "/api/ports/" + Uri.EscapeDataString(positional[1]) + "/expect", body, timeoutMs + 5000);
            }
            else
            {
                Console.Error.WriteLine("Unknown CLI command: " + cmd);
                PrintHelp();
                return 2;
            }

            Console.WriteLine(JsonUtil.SerializePretty(result));
            bool ok = JsonUtil.GetBool(result, false, "ok");
            return ok ? 0 : 1;
        }

        private static void PrintHelp()
        {
            Console.WriteLine("Serial AI Hub CLI");
            Console.WriteLine("  serial-ai-hub cli list                       List all managed ports & system COM ports");
            Console.WriteLine("  serial-ai-hub cli scan                       Scan physical Windows COM ports");
            Console.WriteLine("  serial-ai-hub cli add COM13 --baud 115200    Add & start routing a COM port");
            Console.WriteLine("  serial-ai-hub cli start|stop|restart COM13   Start, stop (release COM), or restart routing");
            Console.WriteLine("  serial-ai-hub cli remove COM13               Stop & remove a port from configuration");
            Console.WriteLine("  serial-ai-hub cli mode COM13 ai_takeover     Switch mode (manual|ai_readonly|ai_takeover)");
            Console.WriteLine("  serial-ai-hub cli estop on|off               Toggle global AI emergency stop");
            Console.WriteLine("  serial-ai-hub cli read [COM13|COM13,COM20]   Read logs (omit port for all ports)");
            Console.WriteLine("  serial-ai-hub cli send COM13 --text status --line-ending crlf");
            Console.WriteLine("  serial-ai-hub cli send COM20 --hex \"AA 55 01 02\"");
            Console.WriteLine("  serial-ai-hub cli expect COM13 --text status --line-ending crlf --expect STATE=OK");
        }
    }
}
