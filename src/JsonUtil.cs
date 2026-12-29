using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace SerialAiHub
{
    public static class JsonUtil
    {
        private static JavaScriptSerializer CreateSerializer()
        {
            JavaScriptSerializer s = new JavaScriptSerializer();
            s.MaxJsonLength = int.MaxValue;
            s.RecursionLimit = 64;
            return s;
        }

        public static string Serialize(object obj)
        {
            return CreateSerializer().Serialize(obj);
        }

        public static string SerializePretty(object obj)
        {
            return PrettyFormatJson(Serialize(obj));
        }

        public static Dictionary<string, object> DeserializeDict(string json)
        {
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(json.Trim()))
            {
                return new Dictionary<string, object>();
            }
            object parsed = CreateSerializer().DeserializeObject(json);
            Dictionary<string, object> dict = parsed as Dictionary<string, object>;
            if (dict == null)
            {
                throw new InvalidOperationException("JSON root must be an object");
            }
            return dict;
        }

        public static object DeserializeAny(string json)
        {
            return CreateSerializer().DeserializeObject(json);
        }

        public static bool HasKey(Dictionary<string, object> dict, string key)
        {
            return dict != null && dict.ContainsKey(key) && dict[key] != null;
        }

        public static object GetRaw(Dictionary<string, object> dict, params string[] keys)
        {
            if (dict == null)
            {
                return null;
            }
            for (int i = 0; i < keys.Length; i++)
            {
                object v;
                if (dict.TryGetValue(keys[i], out v) && v != null)
                {
                    return v;
                }
            }
            return null;
        }

        public static string GetString(Dictionary<string, object> dict, string defaultValue, params string[] keys)
        {
            object v = GetRaw(dict, keys);
            if (v == null)
            {
                return defaultValue;
            }
            return Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
        }

        public static int GetInt(Dictionary<string, object> dict, int defaultValue, params string[] keys)
        {
            object v = GetRaw(dict, keys);
            if (v == null)
            {
                return defaultValue;
            }
            int parsed;
            if (int.TryParse(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture), out parsed))
            {
                return parsed;
            }
            return defaultValue;
        }

        public static long GetLong(Dictionary<string, object> dict, long defaultValue, params string[] keys)
        {
            object v = GetRaw(dict, keys);
            if (v == null)
            {
                return defaultValue;
            }
            long parsed;
            if (long.TryParse(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture), out parsed))
            {
                return parsed;
            }
            return defaultValue;
        }

        public static bool GetBool(Dictionary<string, object> dict, bool defaultValue, params string[] keys)
        {
            object v = GetRaw(dict, keys);
            if (v == null)
            {
                return defaultValue;
            }
            if (v is bool)
            {
                return (bool)v;
            }
            string s = Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture).Trim().ToLowerInvariant();
            if (s == "true" || s == "1" || s == "yes" || s == "on")
            {
                return true;
            }
            if (s == "false" || s == "0" || s == "no" || s == "off")
            {
                return false;
            }
            return defaultValue;
        }

        public static List<string> GetStringList(Dictionary<string, object> dict, params string[] keys)
        {
            List<string> result = new List<string>();
            object v = GetRaw(dict, keys);
            if (v == null)
            {
                return result;
            }
            string single = v as string;
            if (single != null)
            {
                string[] parts = single.Split(new char[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    result.Add(parts[i].Trim());
                }
                return result;
            }
            IEnumerable enumerable = v as IEnumerable;
            if (enumerable != null)
            {
                foreach (object item in enumerable)
                {
                    if (item != null)
                    {
                        string text = Convert.ToString(item, System.Globalization.CultureInfo.InvariantCulture).Trim();
                        if (!string.IsNullOrEmpty(text))
                        {
                            result.Add(text);
                        }
                    }
                }
            }
            return result;
        }

        public static PortConfig ParsePortConfig(Dictionary<string, object> d)
        {
            PortConfig cfg = new PortConfig();
            cfg.Port = GetString(d, "", "port", "Port").Trim().ToUpperInvariant();
            cfg.Alias = GetString(d, "", "alias", "Alias").Trim();
            cfg.BaudRate = GetInt(d, 115200, "baud_rate", "baudRate", "baud");
            cfg.DataBits = GetInt(d, 8, "data_bits", "dataBits");
            cfg.Parity = GetString(d, "None", "parity", "Parity");
            cfg.StopBits = GetString(d, "One", "stop_bits", "stopBits");
            cfg.Handshake = GetString(d, "None", "handshake", "Handshake");
            cfg.TelnetPort = GetInt(d, 0, "telnet_port", "telnetPort");
            cfg.Mode = AccessModeUtil.ToWire(AccessModeUtil.Parse(GetString(d, "ai_readonly", "mode", "Mode")));
            cfg.MirrorAiTxToTelnet = GetBool(d, false, "mirror_ai_tx_to_telnet", "mirrorAiTxToTelnet");
            cfg.HumanPriorityPauseMs = GetInt(d, 1500, "human_priority_pause_ms", "humanPriorityPauseMs");
            cfg.AutoReconnect = GetBool(d, true, "auto_reconnect", "autoReconnect");
            cfg.SimProfile = GetString(d, "shell", "sim_profile", "simProfile").Trim().ToLowerInvariant();
            cfg.Enabled = GetBool(d, true, "enabled", "Enabled");
            return cfg;
        }

        public static HubConfig LoadHubConfig(string path)
        {
            HubConfig cfg = new HubConfig();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return cfg;
            }
            string raw = File.ReadAllText(path, Encoding.UTF8);
            Dictionary<string, object> d = DeserializeDict(raw);
            cfg.HttpHost = GetString(d, "127.0.0.1", "http_host", "httpHost");
            cfg.HttpPort = GetInt(d, 18080, "http_port", "httpPort");
            cfg.TelnetHost = GetString(d, "127.0.0.1", "telnet_host", "telnetHost");
            cfg.LogDir = GetString(d, "logs", "log_dir", "logDir");
            cfg.MaxRingEventsPerPort = GetInt(d, 4000, "max_ring_events_per_port", "maxRingEventsPerPort");
            cfg.MaxGlobalRingEvents = GetInt(d, 8000, "max_global_ring_events", "maxGlobalRingEvents");

            object portsObj = GetRaw(d, "ports", "Ports");
            IEnumerable arr = portsObj as IEnumerable;
            if (arr != null)
            {
                foreach (object item in arr)
                {
                    Dictionary<string, object> pd = item as Dictionary<string, object>;
                    if (pd != null)
                    {
                        PortConfig pc = ParsePortConfig(pd);
                        if (!string.IsNullOrEmpty(pc.Port))
                        {
                            cfg.Ports.Add(pc);
                        }
                    }
                }
            }
            return cfg;
        }

        public static string PrettyFormatJson(string json)
        {
            if (string.IsNullOrEmpty(json))
            {
                return "";
            }
            StringBuilder sb = new StringBuilder(json.Length * 2);
            int indent = 0;
            bool inString = false;
            bool escaped = false;
            for (int i = 0; i < json.Length; i++)
            {
                char ch = json[i];
                if (inString)
                {
                    sb.Append(ch);
                    if (escaped)
                    {
                        escaped = false;
                    }
                    else if (ch == '\\')
                    {
                        escaped = true;
                    }
                    else if (ch == '"')
                    {
                        inString = false;
                    }
                    continue;
                }

                if (ch == '"')
                {
                    inString = true;
                    sb.Append(ch);
                }
                else if (ch == '{' || ch == '[')
                {
                    sb.Append(ch);
                    sb.Append("\r\n");
                    indent++;
                    AppendIndent(sb, indent);
                }
                else if (ch == '}' || ch == ']')
                {
                    sb.Append("\r\n");
                    indent = Math.Max(0, indent - 1);
                    AppendIndent(sb, indent);
                    sb.Append(ch);
                }
                else if (ch == ',')
                {
                    sb.Append(ch);
                    sb.Append("\r\n");
                    AppendIndent(sb, indent);
                }
                else if (ch == ':')
                {
                    sb.Append(": ");
                }
                else if (!char.IsWhiteSpace(ch))
                {
                    sb.Append(ch);
                }
            }
            return sb.ToString();
        }

        private static void AppendIndent(StringBuilder sb, int indent)
        {
            for (int i = 0; i < indent; i++)
            {
                sb.Append("  ");
            }
        }
    }
}
