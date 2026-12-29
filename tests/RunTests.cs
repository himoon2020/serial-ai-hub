using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using SerialAiHub;

namespace SerialAiHubTests
{
    public static class RunTests
    {
        private static int _passed = 0;

        public static int Main(string[] args)
        {
            string mainExe = args.Length > 0 ? args[0] : "";
            string tempDir = Path.Combine(Path.GetTempPath(), "serial_ai_hub_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            int httpPort = 18891;
            int sim13Telnet = 19013;
            int sim20Telnet = 19020;
            string baseUrl = "http://127.0.0.1:" + httpPort;
            string configPath = Path.Combine(tempDir, "config.json");

            HubConfig cfg = new HubConfig();
            cfg.HttpHost = "127.0.0.1";
            cfg.HttpPort = httpPort;
            cfg.TelnetHost = "127.0.0.1";
            cfg.LogDir = Path.Combine(tempDir, "logs");

            try
            {
                using (HubManager hub = new HubManager(cfg, configPath))
                using (HttpServer http = new HttpServer(hub, cfg.HttpHost, cfg.HttpPort))
                {
                    http.Start();

                    // 1. Health & Web UI served offline
                    Dictionary<string, object> health = HubHttpClient.Request(baseUrl, "GET", "/api/health", null, 5000);
                    Assert(JsonUtil.GetBool(health, false, "ok"), "Health endpoint ok");
                    string html = WebUiAssets.IndexHtml;
                    Assert(html.Contains("Serial AI Hub") && html.Contains("/api/events"), "Embedded Web UI HTML valid");
                    Pass("Health & embedded Web UI");

                    // 2. Dynamic COM routing add + config persistence + Stop / Start / Restart
                    PortConfig p13 = new PortConfig();
                    p13.Port = "SIM13";
                    p13.Alias = "MainLinux";
                    p13.TelnetPort = sim13Telnet;
                    p13.Mode = "ai_readonly";
                    p13.HumanPriorityPauseMs = 600;
                    p13.SimProfile = "shell";
                    p13.Enabled = true;

                    Dictionary<string, object> add13 = HubHttpClient.Request(baseUrl, "POST", "/api/ports", p13.ToDict(), 5000);
                    Assert(JsonUtil.GetBool(add13, false, "ok"), "Added SIM13");
                    Assert(File.Exists(configPath), "config.json persisted automatically");

                    // Stop SIM13 -> releases routing & blocks sends
                    Dictionary<string, object> stopRes = HubHttpClient.Request(baseUrl, "POST", "/api/ports/SIM13/stop", new Dictionary<string, object>(), 5000);
                    Assert(JsonUtil.GetBool(stopRes, false, "ok"), "Stopped SIM13");
                    Dictionary<string, object> stopPort = (Dictionary<string, object>)stopRes["port"];
                    Assert(!JsonUtil.GetBool(stopPort, true, "running"), "SIM13 marked not running");

                    Dictionary<string, object> sendStopped = HubHttpClient.Request(baseUrl, "POST", "/api/ports/SIM13/send",
                        new Dictionary<string, object> { { "actor", "human" }, { "text", "help" }, { "line_ending", "cr" } }, 5000);
                    Assert(!JsonUtil.GetBool(sendStopped, true, "ok") && JsonUtil.GetString(sendStopped, "", "error_code") == "ROUTING_STOPPED",
                        "Send rejected cleanly while routing stopped");

                    // Start & Restart SIM13
                    Dictionary<string, object> startRes = HubHttpClient.Request(baseUrl, "POST", "/api/ports/SIM13/start", new Dictionary<string, object>(), 5000);
                    Assert(JsonUtil.GetBool(startRes, false, "ok"), "Re-started SIM13");
                    Dictionary<string, object> restartRes = HubHttpClient.Request(baseUrl, "POST", "/api/ports/SIM13/restart", new Dictionary<string, object>(), 5000);
                    Assert(JsonUtil.GetBool(restartRes, false, "ok"), "Restarted SIM13");
                    Pass("Port config persistence & Start/Stop/Restart lifecycle");

                    // 3. Add SIM20 (Hex binary protocol device)
                    PortConfig p20 = new PortConfig();
                    p20.Port = "SIM20";
                    p20.Alias = "HexBoard";
                    p20.TelnetPort = sim20Telnet;
                    p20.Mode = "ai_takeover";
                    p20.HumanPriorityPauseMs = 0;
                    p20.SimProfile = "hex";
                    p20.Enabled = true;
                    Dictionary<string, object> add20 = HubHttpClient.Request(baseUrl, "POST", "/api/ports", p20.ToDict(), 5000);
                    Assert(JsonUtil.GetBool(add20, false, "ok"), "Added SIM20 (hex)");

                    // 4. Xshell Telnet RFC 854 handshake, IAC stripping, shared RX broadcast & AI readonly block
                    using (TcpClient xshell = new TcpClient("127.0.0.1", sim13Telnet))
                    {
                        xshell.ReceiveTimeout = 2000;
                        NetworkStream ns = xshell.GetStream();
                        byte[] initBuf = ReadAvailable(ns, 400);
                        // Verify initial IAC WILL ECHO (FF FB 01) and WILL BINARY (FF FB 00)
                        Assert(ContainsBytes(initBuf, new byte[] { 0xFF, 0xFB, 0x01 }), "Telnet sends IAC WILL ECHO");
                        Assert(ContainsBytes(initBuf, new byte[] { 0xFF, 0xFB, 0x00 }), "Telnet sends IAC WILL BINARY");

                        // Simulate Xshell sending IAC WILL NAWS + subnegotiation + command "status\r"
                        byte[] xshellPacket = new byte[]
                        {
                            0xFF, 0xFB, 0x1F,                   // IAC WILL NAWS
                            0xFF, 0xFA, 0x1F, 0x00, 0x50, 0x00, 0x18, 0xFF, 0xF0, // IAC SB NAWS 80x24 IAC SE
                            0xFF, 0xFB, 0x00,                   // IAC WILL BINARY
                            (byte)'s', (byte)'t', (byte)'a', (byte)'t', (byte)'u', (byte)'s', 0x0D
                        };
                        ns.Write(xshellPacket, 0, xshellPacket.Length);
                        ns.Flush();

                        byte[] rxFromXshell = ReadAvailable(ns, 500);
                        string xshellText = ByteUtil.DecodeText(rxFromXshell);
                        Assert(xshellText.Contains("STATE=OK"), "Xshell received clean command output without IAC corruption");

                        // AI reads SIM13 logs and sees the exact same RX output + human TX
                        Dictionary<string, object> aiLogs = HubHttpClient.Request(baseUrl, "GET", "/api/logs?port=SIM13&limit=50", null, 5000);
                        string logsJson = JsonUtil.Serialize(aiLogs);
                        Assert(logsJson.Contains("STATE=OK") && logsJson.Contains("tx_human"), "AI sees identical RX output and human TX");

                        // AI write blocked while in ai_readonly
                        Dictionary<string, object> blocked = HubHttpClient.Request(baseUrl, "POST", "/api/ports/SIM13/send",
                            new Dictionary<string, object> { { "actor", "ai" }, { "text", "uname" }, { "line_ending", "cr" } }, 5000);
                        Assert(!JsonUtil.GetBool(blocked, true, "ok") && JsonUtil.GetString(blocked, "", "error_code") == "MODE_DENIED",
                            "AI blocked in ai_readonly mode");

                        // Switch SIM13 to ai_takeover
                        HubHttpClient.Request(baseUrl, "POST", "/api/ports/SIM13/mode",
                            new Dictionary<string, object> { { "mode", "ai_takeover" }, { "human_priority_pause_ms", 500 } }, 5000);

                        // Trigger human typing right now -> verify HUMAN_PRIORITY protects human
                        ns.Write(new byte[] { (byte)'h', (byte)'e', (byte)'l', (byte)'p', 0x0D }, 0, 5);
                        ns.Flush();
                        Thread.Sleep(80);
                        Dictionary<string, object> hpBlocked = HubHttpClient.Request(baseUrl, "POST", "/api/ports/SIM13/send",
                            new Dictionary<string, object> { { "actor", "ai" }, { "text", "uname" }, { "line_ending", "cr" } }, 5000);
                        Assert(!JsonUtil.GetBool(hpBlocked, true, "ok") && JsonUtil.GetString(hpBlocked, "", "error_code") == "HUMAN_PRIORITY",
                            "Human priority window pauses AI briefly");

                        // Drain Xshell buffer and wait past pause window
                        ReadAvailable(ns, 650);

                        // Now AI executes send_and_expect; Xshell MUST simultaneously see the output!
                        Dictionary<string, object> expRes = HubHttpClient.Request(baseUrl, "POST", "/api/ports/SIM13/expect",
                            new Dictionary<string, object>
                            {
                                { "actor", "ai" },
                                { "text", "uname" },
                                { "line_ending", "cr" },
                                { "expect_text", "Linux sim-board" },
                                { "timeout_ms", 3000 }
                            }, 8000);
                        Assert(JsonUtil.GetBool(expRes, false, "matched"), "AI send_and_expect matched 'Linux sim-board'");

                        byte[] xshellSeesAi = ReadAvailable(ns, 400);
                        string xshellAiText = ByteUtil.DecodeText(xshellSeesAi);
                        Assert(xshellAiText.Contains("Linux sim-board"), "Xshell simultaneously received AI command echo and output");
                    }
                    Pass("Xshell Telnet IAC/binary, shared RX/TX, mode & human-priority arbitration");

                    // 5. Hex binary protocol + 0xFF Telnet escaping + Global E-Stop
                    using (TcpClient xshellHex = new TcpClient("127.0.0.1", sim20Telnet))
                    {
                        xshellHex.ReceiveTimeout = 2000;
                        NetworkStream ns = xshellHex.GetStream();
                        ReadAvailable(ns, 350); // drain negotiation + banner

                        // AI sends Hex frame containing 0xFF byte to SIM20
                        Dictionary<string, object> hexExp = HubHttpClient.Request(baseUrl, "POST", "/api/ports/SIM20/expect",
                            new Dictionary<string, object>
                            {
                                { "actor", "ai" },
                                { "hex", "AA 55 FF 01" },
                                { "expect_hex", "BB 66 04 AA 55 FF 01" },
                                { "timeout_ms", 3000 }
                            }, 8000);
                        Assert(JsonUtil.GetBool(hexExp, false, "matched"), "AI Hex frame send_and_expect matched");

                        // Verify Telnet stream properly escaped 0xFF as FF FF!
                        byte[] hexTelnetBytes = ReadAvailable(ns, 400);
                        Assert(ContainsBytes(hexTelnetBytes, new byte[] { 0xBB, 0x66, 0x04, 0xAA, 0x55, 0xFF, 0xFF, 0x01 }),
                            "Telnet properly escaped 0xFF -> 0xFF 0xFF in outbound Hex stream");
                    }

                    // Global E-Stop blocks AI across all ports
                    HubHttpClient.Request(baseUrl, "POST", "/api/estop", new Dictionary<string, object> { { "active", true }, { "reason", "test" } }, 5000);
                    Dictionary<string, object> estopBlocked = HubHttpClient.Request(baseUrl, "POST", "/api/ports/SIM20/send",
                        new Dictionary<string, object> { { "actor", "ai" }, { "hex", "AA 55" } }, 5000);
                    Assert(JsonUtil.GetString(estopBlocked, "", "error_code") == "ESTOP_ACTIVE", "Global estop blocks AI");
                    HubHttpClient.Request(baseUrl, "POST", "/api/estop", new Dictionary<string, object> { { "active", false } }, 5000);
                    Pass("Hex binary framing, 0xFF Telnet escaping & global E-Stop");

                    // 6. Cross-port unified timeline logs (SIM13 + SIM20)
                    Dictionary<string, object> multiLogs = HubHttpClient.Request(baseUrl, "GET", "/api/logs?ports=SIM13,SIM20&limit=500", null, 5000);
                    string multiJson = JsonUtil.Serialize(multiLogs);
                    Assert(multiJson.Contains("\"SIM13\"") && multiJson.Contains("\"SIM20\""), "Cross-port log query returns both SIM13 and SIM20");
                    Pass("Cross-port unified timeline query");

                    // 7. Live SSE stream test
                    using (TcpClient sseClient = new TcpClient("127.0.0.1", httpPort))
                    {
                        sseClient.ReceiveTimeout = 2000;
                        NetworkStream ns = sseClient.GetStream();
                        byte[] reqBytes = Encoding.ASCII.GetBytes("GET /api/events HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n");
                        ns.Write(reqBytes, 0, reqBytes.Length);
                        ns.Flush();

                        byte[] initial = ReadAvailable(ns, 350);
                        string sseText = ByteUtil.DecodeText(initial);
                        Assert(sseText.Contains("text/event-stream") && sseText.Contains("event: state"), "SSE stream sends initial state snapshot");

                        HubHttpClient.Request(baseUrl, "POST", "/api/ports/SIM13/send",
                            new Dictionary<string, object> { { "actor", "human" }, { "text", "temp" }, { "line_ending", "cr" } }, 5000);
                        byte[] push = ReadAvailable(ns, 400);
                        string pushText = ByteUtil.DecodeText(push);
                        Assert(pushText.Contains("event: event") && pushText.Contains("cpu_temp=43.2C"), "SSE pushes live serial RX event");
                    }
                    Pass("Live SSE event streaming");

                    // 8. Real MCP stdio process test against running Hub
                    if (!string.IsNullOrEmpty(mainExe) && File.Exists(mainExe))
                    {
                        RunMcpSubprocessTest(mainExe, baseUrl);
                        Pass("MCP JSON-RPC 2.0 stdio subprocess (initialize/tools/list/tools/call)");
                    }

                    Console.WriteLine(string.Format("\nALL {0} END-TO-END TESTS PASSED!", _passed));
                    return 0;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("TEST FAILED: " + ex);
                return 1;
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static void RunMcpSubprocessTest(string exePath, string baseUrl)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exePath, "mcp --url " + baseUrl);
            psi.UseShellExecute = false;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.CreateNoWindow = true;

            using (Process p = Process.Start(psi))
            {
                p.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2024-11-05\"}}");
                p.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
                p.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}");
                p.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"serial_list_ports\",\"arguments\":{}}}");
                p.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"serial_send_and_expect\",\"arguments\":{\"port\":\"SIM13\",\"text\":\"temp\",\"line_ending\":\"cr\",\"expect_text\":\"cpu_temp=43.2C\",\"ignore_human_pause\":true}}}");
                p.StandardInput.Flush();
                p.StandardInput.Close();

                string r1 = p.StandardOutput.ReadLine();
                string r2 = p.StandardOutput.ReadLine();
                string r3 = p.StandardOutput.ReadLine();
                string r4 = p.StandardOutput.ReadLine();
                p.WaitForExit(5000);

                Assert(r1 != null && r1.Contains("\"serial-ai-hub\""), "MCP initialize response valid");
                Assert(r2 != null && r2.Contains("serial_read_logs") && r2.Contains("serial_manage_port"), "MCP tools/list exposes all tools");
                Assert(r3 != null && r3.Contains("SIM13") && r3.Contains("SIM20"), "MCP serial_list_ports sees SIM13 & SIM20");
                Assert(r4 != null && r4.Contains("cpu_temp=43.2C") && r4.Contains("\\\"matched\\\": true"), "MCP serial_send_and_expect succeeded");
            }
        }

        private static byte[] ReadAvailable(NetworkStream ns, int windowMs)
        {
            MemoryStream ms = new MemoryStream();
            byte[] buf = new byte[4096];
            long deadline = ByteUtil.UtcNowMs() + windowMs;
            while (ByteUtil.UtcNowMs() < deadline)
            {
                if (ns.DataAvailable)
                {
                    int n = ns.Read(buf, 0, buf.Length);
                    if (n > 0) ms.Write(buf, 0, n);
                }
                else
                {
                    Thread.Sleep(25);
                }
            }
            return ms.ToArray();
        }

        private static bool ContainsBytes(byte[] haystack, byte[] needle)
        {
            if (haystack == null || needle == null || needle.Length == 0 || haystack.Length < needle.Length) return false;
            for (int i = 0; i <= haystack.Length - needle.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j])
                    {
                        match = false;
                        break;
                    }
                }
                if (match) return true;
            }
            return false;
        }

        private static void Assert(bool cond, string msg)
        {
            if (!cond)
            {
                throw new Exception("Assertion failed: " + msg);
            }
        }

        private static void Pass(string name)
        {
            _passed++;
            Console.WriteLine("[PASS] " + name);
        }
    }
}
