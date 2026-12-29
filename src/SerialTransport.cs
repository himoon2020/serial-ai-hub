using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Ports;
using System.Text;
using System.Threading;

namespace SerialAiHub
{
    public interface ISerialTransport : IDisposable
    {
        bool IsOpen { get; }
        string TransportKind { get; }
        string LastError { get; }
        bool DtrState { get; }
        bool RtsState { get; }
        event Action<byte[]> DataReceived;
        event Action<string> Disconnected;
        void Open();
        void Close();
        void Write(byte[] data);
        void SetDtr(bool enabled);
        void SetRts(bool enabled);
        void SendBreak(int durationMs);
    }

    public static class SerialTransportFactory
    {
        public static ISerialTransport Create(PortConfig config)
        {
            string port = (config.Port ?? "").Trim().ToUpperInvariant();
            if (port.StartsWith("SIM"))
            {
                return new SimSerialTransport(config);
            }
            return new RealSerialTransport(config);
        }
    }

    public class RealSerialTransport : ISerialTransport
    {
        private readonly PortConfig _config;
        private readonly object _sync = new object();
        private SerialPort _serial;
        private Thread _readThread;
        private volatile bool _running;
        private volatile bool _dtr;
        private volatile bool _rts;
        private string _lastError = "";

        public event Action<byte[]> DataReceived;
        public event Action<string> Disconnected;

        public RealSerialTransport(PortConfig config)
        {
            _config = config.Clone();
        }

        public bool IsOpen
        {
            get
            {
                lock (_sync)
                {
                    return _serial != null && _serial.IsOpen;
                }
            }
        }

        public string TransportKind { get { return "serial"; } }
        public string LastError { get { return _lastError; } }
        public bool DtrState { get { return _dtr; } }
        public bool RtsState { get { return _rts; } }

        public void Open()
        {
            lock (_sync)
            {
                if (_serial != null && _serial.IsOpen)
                {
                    return;
                }

                SerialPort sp = new SerialPort();
                sp.PortName = _config.Port;
                sp.BaudRate = _config.BaudRate > 0 ? _config.BaudRate : 115200;
                sp.DataBits = _config.DataBits >= 5 && _config.DataBits <= 8 ? _config.DataBits : 8;
                sp.Parity = ParseParity(_config.Parity);
                sp.StopBits = ParseStopBits(_config.StopBits);
                sp.Handshake = ParseHandshake(_config.Handshake);
                sp.ReadTimeout = 250;
                sp.WriteTimeout = 2000;
                sp.DtrEnable = _dtr;
                sp.RtsEnable = _rts;

                try
                {
                    sp.Open();
                    _serial = sp;
                    _lastError = "";
                    _running = true;
                    _readThread = new Thread(ReadLoop);
                    _readThread.IsBackground = true;
                    _readThread.Name = "SerialRead-" + _config.Port;
                    _readThread.Start(sp);
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    try { sp.Dispose(); } catch { }
                    throw;
                }
            }
        }

        private void ReadLoop(object state)
        {
            SerialPort sp = (SerialPort)state;
            byte[] buf = new byte[4096];
            while (_running)
            {
                try
                {
                    if (!sp.IsOpen)
                    {
                        break;
                    }
                    int n = sp.BaseStream.Read(buf, 0, buf.Length);
                    if (n > 0)
                    {
                        byte[] copy = new byte[n];
                        Buffer.BlockCopy(buf, 0, copy, 0, n);
                        Action<byte[]> handler = DataReceived;
                        if (handler != null)
                        {
                            handler(copy);
                        }
                    }
                }
                catch (TimeoutException)
                {
                    // Normal polling timeout so thread stays responsive to Close()
                }
                catch (Exception ex)
                {
                    if (!_running)
                    {
                        break;
                    }
                    _lastError = ex.Message;
                    SafeCloseInternal(sp);
                    Action<string> disc = Disconnected;
                    if (disc != null)
                    {
                        disc(ex.Message);
                    }
                    break;
                }
            }
        }

        private void SafeCloseInternal(SerialPort sp)
        {
            lock (_sync)
            {
                if (_serial == sp)
                {
                    _serial = null;
                }
            }
            try { if (sp.IsOpen) sp.Close(); } catch { }
            try { sp.Dispose(); } catch { }
        }

        public void Close()
        {
            _running = false;
            SerialPort sp;
            lock (_sync)
            {
                sp = _serial;
                _serial = null;
            }
            if (sp != null)
            {
                try { if (sp.IsOpen) sp.Close(); } catch { }
                try { sp.Dispose(); } catch { }
            }
        }

        public void Write(byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                return;
            }
            SerialPort sp;
            lock (_sync)
            {
                sp = _serial;
                if (sp == null || !sp.IsOpen)
                {
                    throw new IOException("Serial port " + _config.Port + " is not open");
                }
            }
            try
            {
                sp.BaseStream.Write(data, 0, data.Length);
                sp.BaseStream.Flush();
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                SafeCloseInternal(sp);
                Action<string> disc = Disconnected;
                if (disc != null)
                {
                    disc("Write failed: " + ex.Message);
                }
                throw;
            }
        }

        public void SetDtr(bool enabled)
        {
            _dtr = enabled;
            lock (_sync)
            {
                if (_serial != null && _serial.IsOpen)
                {
                    _serial.DtrEnable = enabled;
                }
            }
        }

        public void SetRts(bool enabled)
        {
            _rts = enabled;
            lock (_sync)
            {
                if (_serial != null && _serial.IsOpen)
                {
                    _serial.RtsEnable = enabled;
                }
            }
        }

        public void SendBreak(int durationMs)
        {
            int ms = durationMs > 0 ? Math.Min(durationMs, 2000) : 250;
            SerialPort sp;
            lock (_sync)
            {
                sp = _serial;
                if (sp == null || !sp.IsOpen)
                {
                    throw new IOException("Serial port " + _config.Port + " is not open");
                }
            }
            sp.BreakState = true;
            Thread.Sleep(ms);
            sp.BreakState = false;
        }

        public void Dispose()
        {
            Close();
        }

        private static Parity ParseParity(string value)
        {
            Parity p;
            if (!string.IsNullOrEmpty(value) && Enum.TryParse<Parity>(value, true, out p))
            {
                return p;
            }
            return Parity.None;
        }

        private static StopBits ParseStopBits(string value)
        {
            if (string.IsNullOrEmpty(value)) return StopBits.One;
            string v = value.Trim().ToLowerInvariant();
            if (v == "1" || v == "one") return StopBits.One;
            if (v == "1.5" || v == "onepointfive") return StopBits.OnePointFive;
            if (v == "2" || v == "two") return StopBits.Two;
            StopBits sb;
            if (Enum.TryParse<StopBits>(value, true, out sb))
            {
                return sb;
            }
            return StopBits.One;
        }

        private static Handshake ParseHandshake(string value)
        {
            Handshake h;
            if (!string.IsNullOrEmpty(value) && Enum.TryParse<Handshake>(value, true, out h))
            {
                return h;
            }
            return Handshake.None;
        }
    }

    /// <summary>
    /// Built-in loopback / virtual device transport (SIM13, SIM20, ...) for zero-hardware testing
    /// and Xshell dry runs. Supports "shell" (Linux/RTOS interactive CLI with echo & ANSI colors)
    /// and "hex" (non-echoing binary protocol responder).
    /// </summary>
    public class SimSerialTransport : ISerialTransport
    {
        private readonly PortConfig _config;
        private readonly object _sync = new object();
        private readonly StringBuilder _lineBuf = new StringBuilder();
        private volatile bool _isOpen;
        private volatile bool _dtr;
        private volatile bool _rts;
        private string _lastError = "";

        public event Action<byte[]> DataReceived;
        public event Action<string> Disconnected;

        public void SimulateDisconnect(string reason)
        {
            _isOpen = false;
            Action<string> disc = Disconnected;
            if (disc != null)
            {
                disc(reason ?? "Simulated disconnect");
            }
        }

        public SimSerialTransport(PortConfig config)
        {
            _config = config.Clone();
        }

        public bool IsOpen { get { return _isOpen; } }
        public string TransportKind { get { return "sim:" + (_config.SimProfile ?? "shell"); } }
        public string LastError { get { return _lastError; } }
        public bool DtrState { get { return _dtr; } }
        public bool RtsState { get { return _rts; } }

        public void Open()
        {
            _isOpen = true;
            _lastError = "";
            if ((_config.SimProfile ?? "shell") == "shell")
            {
                string prompt = BuildPrompt();
                EmitText(string.Format("\r\n[SIM] {0} ready ({1} 8N1). Type 'help' for commands.\r\n{2}",
                    _config.Port, _config.BaudRate, prompt));
            }
        }

        public void Close()
        {
            _isOpen = false;
        }

        public void Write(byte[] data)
        {
            if (!_isOpen)
            {
                throw new IOException("Simulated port " + _config.Port + " is not open");
            }
            if (data == null || data.Length == 0)
            {
                return;
            }

            if ((_config.SimProfile ?? "shell") == "hex")
            {
                HandleHexInput(data);
                return;
            }

            HandleShellInput(data);
        }

        private void HandleHexInput(byte[] data)
        {
            // Non-echoing binary responder: replies with BB 66 <len> <payload...> <xor>
            byte[] reply = new byte[data.Length + 4];
            reply[0] = 0xBB;
            reply[1] = 0x66;
            reply[2] = (byte)(data.Length & 0xFF);
            byte xor = (byte)(reply[0] ^ reply[1] ^ reply[2]);
            for (int i = 0; i < data.Length; i++)
            {
                reply[3 + i] = data[i];
                xor ^= data[i];
            }
            reply[reply.Length - 1] = xor;
            EmitBytes(reply);
        }

        private void HandleShellInput(byte[] data)
        {
            lock (_sync)
            {
                for (int i = 0; i < data.Length; i++)
                {
                    byte b = data[i];
                    if (b == 0x03) // Ctrl+C
                    {
                        _lineBuf.Length = 0;
                        EmitText("^C\r\n" + BuildPrompt());
                        continue;
                    }
                    if (b == 0x04) // Ctrl+D
                    {
                        _lineBuf.Length = 0;
                        EmitText("^D\r\n" + BuildPrompt());
                        continue;
                    }
                    if (b == 0x08 || b == 0x7F) // Backspace / DEL
                    {
                        if (_lineBuf.Length > 0)
                        {
                            _lineBuf.Length = _lineBuf.Length - 1;
                            EmitText("\b \b");
                        }
                        continue;
                    }
                    if (b == 0x0A) // LF
                    {
                        // Ignore LF right after CR; otherwise treat as Enter
                        if (i > 0 && data[i - 1] == 0x0D)
                        {
                            continue;
                        }
                        ExecuteShellCommand();
                        continue;
                    }
                    if (b == 0x0D) // CR
                    {
                        ExecuteShellCommand();
                        continue;
                    }
                    if (b >= 0x20 && b <= 0x7E)
                    {
                        char ch = (char)b;
                        _lineBuf.Append(ch);
                        EmitBytes(new byte[] { b });
                    }
                }
            }
        }

        private void ExecuteShellCommand()
        {
            string cmd = _lineBuf.ToString().Trim();
            _lineBuf.Length = 0;
            StringBuilder resp = new StringBuilder();
            resp.Append("\r\n");

            if (cmd.Length == 0)
            {
                resp.Append(BuildPrompt());
                EmitText(resp.ToString());
                return;
            }

            string lower = cmd.ToLowerInvariant();
            if (lower == "help")
            {
                resp.Append("Available SIM commands: help, status, uname, ifconfig, temp, reboot, echo <msg>\r\n");
            }
            else if (lower == "status")
            {
                resp.Append(string.Format("PORT={0} ALIAS={1} STATE=OK UPTIME=42s DTR={2} RTS={3}\r\n",
                    _config.Port, _config.Alias, _dtr ? 1 : 0, _rts ? 1 : 0));
            }
            else if (lower == "uname" || lower == "uname -a")
            {
                resp.Append("Linux sim-board 6.6.12-arm64 #1 SMP PREEMPT aarch64 GNU/Linux\r\n");
            }
            else if (lower == "ifconfig")
            {
                resp.Append("eth0: flags=4163<UP,BROADCAST,RUNNING> inet 192.168.10.42 netmask 255.255.255.0\r\n");
            }
            else if (lower == "temp")
            {
                resp.Append("cpu_temp=43.2C board_vbus=5.01V\r\n");
            }
            else if (lower == "reboot")
            {
                resp.Append("Rebooting system...\r\n[0.000] BootROM OK\r\n[0.120] Kernel ready\r\n");
            }
            else if (lower.StartsWith("echo "))
            {
                resp.Append(cmd.Substring(5)).Append("\r\n");
            }
            else
            {
                resp.Append("OK: ").Append(cmd).Append("\r\n");
            }

            resp.Append(BuildPrompt());
            EmitText(resp.ToString());
        }

        private string BuildPrompt()
        {
            string name = string.IsNullOrEmpty(_config.Port) ? "sim" : _config.Port.ToLowerInvariant();
            return "\x1b[32mroot@" + name + "\x1b[0m:~# ";
        }

        private void EmitText(string text)
        {
            EmitBytes(ByteUtil.EncodeUtf8(text));
        }

        private void EmitBytes(byte[] bytes)
        {
            Action<byte[]> handler = DataReceived;
            if (handler != null)
            {
                handler(bytes);
            }
        }

        public void SetDtr(bool enabled)
        {
            _dtr = enabled;
        }

        public void SetRts(bool enabled)
        {
            _rts = enabled;
        }

        public void SendBreak(int durationMs)
        {
            if (_isOpen && (_config.SimProfile ?? "shell") == "shell")
            {
                EmitText("\r\n[SIM] <BREAK received>\r\n" + BuildPrompt());
            }
        }

        public void Dispose()
        {
            Close();
        }
    }
}
