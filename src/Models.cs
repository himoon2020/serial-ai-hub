using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SerialAiHub
{
    public enum AccessMode
    {
        Manual = 0,
        AiReadOnly = 1,
        AiTakeover = 2
    }

    public static class AccessModeUtil
    {
        public static AccessMode Parse(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return AccessMode.AiReadOnly;
            }
            string norm = value.Trim().ToLowerInvariant();
            if (norm == "manual" || norm == "human" || norm == "human_only")
            {
                return AccessMode.Manual;
            }
            if (norm == "ai_takeover" || norm == "takeover" || norm == "shared" || norm == "rw" || norm == "collab")
            {
                return AccessMode.AiTakeover;
            }
            return AccessMode.AiReadOnly;
        }

        public static string ToWire(AccessMode mode)
        {
            switch (mode)
            {
                case AccessMode.Manual:
                    return "manual";
                case AccessMode.AiTakeover:
                    return "ai_takeover";
                default:
                    return "ai_readonly";
            }
        }
    }

    public class PortConfig
    {
        public string Port { get; set; }
        public string Alias { get; set; }
        public int BaudRate { get; set; }
        public int DataBits { get; set; }
        public string Parity { get; set; }
        public string StopBits { get; set; }
        public string Handshake { get; set; }
        public int TelnetPort { get; set; }
        public string Mode { get; set; }
        public bool MirrorAiTxToTelnet { get; set; }
        public int HumanPriorityPauseMs { get; set; }
        public bool AutoReconnect { get; set; }
        public string SimProfile { get; set; }
        public bool Enabled { get; set; }

        public PortConfig()
        {
            Port = "";
            Alias = "";
            BaudRate = 115200;
            DataBits = 8;
            Parity = "None";
            StopBits = "One";
            Handshake = "None";
            TelnetPort = 0;
            Mode = "ai_readonly";
            MirrorAiTxToTelnet = false;
            HumanPriorityPauseMs = 1500;
            AutoReconnect = true;
            SimProfile = "shell";
            Enabled = true;
        }

        public PortConfig Clone()
        {
            PortConfig copy = new PortConfig();
            copy.Port = Port;
            copy.Alias = Alias;
            copy.BaudRate = BaudRate;
            copy.DataBits = DataBits;
            copy.Parity = Parity;
            copy.StopBits = StopBits;
            copy.Handshake = Handshake;
            copy.TelnetPort = TelnetPort;
            copy.Mode = Mode;
            copy.MirrorAiTxToTelnet = MirrorAiTxToTelnet;
            copy.HumanPriorityPauseMs = HumanPriorityPauseMs;
            copy.AutoReconnect = AutoReconnect;
            copy.SimProfile = SimProfile;
            copy.Enabled = Enabled;
            return copy;
        }

        public Dictionary<string, object> ToDict()
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["port"] = Port;
            d["alias"] = Alias;
            d["baud_rate"] = BaudRate;
            d["data_bits"] = DataBits;
            d["parity"] = Parity;
            d["stop_bits"] = StopBits;
            d["handshake"] = Handshake;
            d["telnet_port"] = TelnetPort;
            d["mode"] = Mode;
            d["mirror_ai_tx_to_telnet"] = MirrorAiTxToTelnet;
            d["human_priority_pause_ms"] = HumanPriorityPauseMs;
            d["auto_reconnect"] = AutoReconnect;
            d["sim_profile"] = SimProfile;
            d["enabled"] = Enabled;
            return d;
        }
    }

    public class HubConfig
    {
        public string HttpHost { get; set; }
        public int HttpPort { get; set; }
        public string TelnetHost { get; set; }
        public string LogDir { get; set; }
        public int MaxRingEventsPerPort { get; set; }
        public int MaxGlobalRingEvents { get; set; }
        public List<PortConfig> Ports { get; set; }

        public HubConfig()
        {
            HttpHost = "127.0.0.1";
            HttpPort = 18080;
            TelnetHost = "127.0.0.1";
            LogDir = "logs";
            MaxRingEventsPerPort = 4000;
            MaxGlobalRingEvents = 8000;
            Ports = new List<PortConfig>();
        }
    }

    public class SerialEvent
    {
        public long GlobalSeq { get; set; }
        public long Seq { get; set; }
        public long TsMs { get; set; }
        public string TsIso { get; set; }
        public string Port { get; set; }
        public string Alias { get; set; }
        public string Source { get; set; }
        public string Origin { get; set; }
        public string Text { get; set; }
        public string Hex { get; set; }
        public int ByteCount { get; set; }

        public SerialEvent()
        {
            TsIso = "";
            Port = "";
            Alias = "";
            Source = "sys";
            Origin = "hub";
            Text = "";
            Hex = "";
        }

        public Dictionary<string, object> ToDict(string format)
        {
            string fmt = string.IsNullOrEmpty(format) ? "both" : format.ToLowerInvariant();
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["global_seq"] = GlobalSeq;
            d["seq"] = Seq;
            d["ts_ms"] = TsMs;
            d["ts_iso"] = TsIso;
            d["port"] = Port;
            d["alias"] = Alias;
            d["source"] = Source;
            d["origin"] = Origin;
            d["byte_count"] = ByteCount;
            if (fmt == "text")
            {
                d["text"] = Text;
            }
            else if (fmt == "hex")
            {
                d["hex"] = Hex;
            }
            else
            {
                d["text"] = Text;
                d["hex"] = Hex;
            }
            return d;
        }
    }

    public class SendResult
    {
        public bool Ok { get; set; }
        public string Error { get; set; }
        public string ErrorCode { get; set; }
        public int BytesSent { get; set; }
        public long Seq { get; set; }
        public long GlobalSeq { get; set; }
        public long WaitRemainingMs { get; set; }

        public SendResult()
        {
            Error = "";
            ErrorCode = "";
        }

        public Dictionary<string, object> ToDict()
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["ok"] = Ok;
            if (!string.IsNullOrEmpty(Error))
            {
                d["error"] = Error;
            }
            if (!string.IsNullOrEmpty(ErrorCode))
            {
                d["error_code"] = ErrorCode;
            }
            d["bytes_sent"] = BytesSent;
            d["seq"] = Seq;
            d["global_seq"] = GlobalSeq;
            if (WaitRemainingMs > 0)
            {
                d["wait_remaining_ms"] = WaitRemainingMs;
            }
            return d;
        }
    }

    public class ExpectResult
    {
        public bool Ok { get; set; }
        public bool Matched { get; set; }
        public string Error { get; set; }
        public string ErrorCode { get; set; }
        public string MatchedText { get; set; }
        public long ElapsedMs { get; set; }
        public long StartSeq { get; set; }
        public long EndSeq { get; set; }
        public string CollectedText { get; set; }
        public string CollectedHex { get; set; }
        public List<Dictionary<string, object>> Events { get; set; }

        public ExpectResult()
        {
            Error = "";
            ErrorCode = "";
            MatchedText = "";
            CollectedText = "";
            CollectedHex = "";
            Events = new List<Dictionary<string, object>>();
        }

        public Dictionary<string, object> ToDict()
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["ok"] = Ok;
            d["matched"] = Matched;
            if (!string.IsNullOrEmpty(Error))
            {
                d["error"] = Error;
            }
            if (!string.IsNullOrEmpty(ErrorCode))
            {
                d["error_code"] = ErrorCode;
            }
            d["matched_text"] = MatchedText;
            d["elapsed_ms"] = ElapsedMs;
            d["start_seq"] = StartSeq;
            d["end_seq"] = EndSeq;
            d["collected_text"] = CollectedText;
            d["collected_hex"] = CollectedHex;
            d["events"] = Events;
            return d;
        }
    }

    public static class ByteUtil
    {
        private static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly Encoding Utf8Safe = new UTF8Encoding(false, false);

        public static long UtcNowMs()
        {
            return (long)(DateTime.UtcNow - UnixEpoch).TotalMilliseconds;
        }

        public static string LocalIsoNow()
        {
            return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        }

        public static string BytesToHex(byte[] data, int offset, int count)
        {
            if (data == null || count <= 0)
            {
                return "";
            }
            StringBuilder sb = new StringBuilder(count * 3);
            for (int i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    sb.Append(' ');
                }
                sb.Append(data[offset + i].ToString("X2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        public static string BytesToHex(byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                return "";
            }
            return BytesToHex(data, 0, data.Length);
        }

        public static string DecodeText(byte[] data, int offset, int count)
        {
            if (data == null || count <= 0)
            {
                return "";
            }
            return Utf8Safe.GetString(data, offset, count);
        }

        public static string DecodeText(byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                return "";
            }
            return Utf8Safe.GetString(data);
        }

        public static byte[] EncodeUtf8(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return new byte[0];
            }
            return Utf8Safe.GetBytes(text);
        }

        public static bool ParseHexString(string input, out byte[] bytes, out string error)
        {
            bytes = new byte[0];
            error = "";
            if (string.IsNullOrEmpty(input))
            {
                error = "Hex string is empty";
                return false;
            }

            string cleaned = input.Replace("0x", " ").Replace("0X", " ")
                .Replace(",", " ").Replace(";", " ").Replace("-", " ")
                .Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");

            StringBuilder hexDigits = new StringBuilder();
            for (int i = 0; i < cleaned.Length; i++)
            {
                char c = cleaned[i];
                if (c == ' ')
                {
                    continue;
                }
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex)
                {
                    error = string.Format("Invalid hex character '{0}'", c);
                    return false;
                }
                hexDigits.Append(c);
            }

            string compact = hexDigits.ToString();
            if (compact.Length == 0)
            {
                error = "Hex string contains no bytes";
                return false;
            }
            if (compact.Length % 2 != 0)
            {
                error = "Hex string must have an even number of hex digits";
                return false;
            }

            byte[] result = new byte[compact.Length / 2];
            for (int i = 0; i < result.Length; i++)
            {
                string pair = compact.Substring(i * 2, 2);
                result[i] = byte.Parse(pair, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
            bytes = result;
            return true;
        }

        public static string ResolveLineEnding(string lineEnding)
        {
            if (string.IsNullOrEmpty(lineEnding))
            {
                return "";
            }
            string lower = lineEnding.Trim().ToLowerInvariant();
            if (lower == "crlf" || lower == "\\r\\n" || lower == "\r\n")
            {
                return "\r\n";
            }
            if (lower == "cr" || lower == "\\r" || lower == "\r")
            {
                return "\r";
            }
            if (lower == "lf" || lower == "\\n" || lower == "\n")
            {
                return "\n";
            }
            if (lower == "none")
            {
                return "";
            }
            return lineEnding;
        }

        public static bool ResolveControlKey(string key, out byte[] bytes, out bool isBreak)
        {
            bytes = new byte[0];
            isBreak = false;
            if (string.IsNullOrEmpty(key))
            {
                return false;
            }
            string k = key.Trim().ToLowerInvariant().Replace("-", "_");
            if (k == "ctrl_c" || k == "^c" || k == "etx")
            {
                bytes = new byte[] { 0x03 };
                return true;
            }
            if (k == "ctrl_d" || k == "^d" || k == "eot")
            {
                bytes = new byte[] { 0x04 };
                return true;
            }
            if (k == "ctrl_z" || k == "^z" || k == "sub")
            {
                bytes = new byte[] { 0x1A };
                return true;
            }
            if (k == "ctrl_a" || k == "^a")
            {
                bytes = new byte[] { 0x01 };
                return true;
            }
            if (k == "ctrl_l" || k == "^l")
            {
                bytes = new byte[] { 0x0C };
                return true;
            }
            if (k == "esc" || k == "escape")
            {
                bytes = new byte[] { 0x1B };
                return true;
            }
            if (k == "enter" || k == "cr")
            {
                bytes = new byte[] { 0x0D };
                return true;
            }
            if (k == "crlf")
            {
                bytes = new byte[] { 0x0D, 0x0A };
                return true;
            }
            if (k == "tab")
            {
                bytes = new byte[] { 0x09 };
                return true;
            }
            if (k == "break" || k == "brk")
            {
                isBreak = true;
                return true;
            }
            return false;
        }

        public static string NormalizeHexFilter(string hex)
        {
            byte[] b;
            string err;
            if (ParseHexString(hex, out b, out err))
            {
                return BytesToHex(b);
            }
            return (hex ?? "").Trim().ToUpperInvariant();
        }
    }
}
