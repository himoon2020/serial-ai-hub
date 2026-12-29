using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Text;
using System.Threading;

namespace SerialAiHub
{
    public static class Program
    {
        public static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);

            if (args.Length == 0)
            {
                // Double-click friendly: run serve + open Web UI
                return RunServe(new string[] { "--open" });
            }

            string cmd = args[0].Trim().ToLowerInvariant();
            string[] rest = new string[args.Length - 1];
            Array.Copy(args, 1, rest, 0, rest.Length);

            if (cmd == "serve" || cmd == "run" || cmd == "start")
            {
                return RunServe(rest);
            }
            if (cmd == "mcp")
            {
                return McpServer.Run(rest);
            }
            if (cmd == "cli")
            {
                return CliClient.Run(rest);
            }
            if (cmd == "list-ports" || cmd == "scan")
            {
                string[] ports = SerialPort.GetPortNames();
                Array.Sort(ports, StringComparer.OrdinalIgnoreCase);
                Console.WriteLine(JsonUtil.SerializePretty(new Dictionary<string, object>
                {
                    { "ok", true },
                    { "system_ports", ports }
                }));
                return 0;
            }
            if (cmd == "--help" || cmd == "-h" || cmd == "help")
            {
                PrintUsage();
                return 0;
            }

            Console.Error.WriteLine("Unknown command: " + cmd);
            PrintUsage();
            return 2;
        }

        private static int RunServe(string[] args)
        {
            string configPath = "";
            int overrideHttpPort = 0;
            string overrideLogDir = "";
            bool openBrowser = false;
            List<string> cliPorts = new List<string>();

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if ((a == "--config" || a == "-c") && i + 1 < args.Length)
                {
                    configPath = args[++i];
                }
                else if (a == "--http-port" && i + 1 < args.Length)
                {
                    int.TryParse(args[++i], out overrideHttpPort);
                }
                else if (a == "--log-dir" && i + 1 < args.Length)
                {
                    overrideLogDir = args[++i];
                }
                else if ((a == "--port" || a == "-p") && i + 1 < args.Length)
                {
                    cliPorts.Add(args[++i]);
                }
                else if (a == "--open")
                {
                    openBrowser = true;
                }
            }

            if (string.IsNullOrEmpty(configPath))
            {
                string cwdConfig = Path.Combine(Directory.GetCurrentDirectory(), "config.json");
                string exeDir = AppDomain.CurrentDomain.BaseDirectory;
                string parentConfig = Path.GetFullPath(Path.Combine(exeDir, "..", "config.json"));
                string exeConfig = Path.Combine(exeDir, "config.json");
                if (File.Exists(cwdConfig)) configPath = cwdConfig;
                else if (File.Exists(parentConfig)) configPath = parentConfig;
                else if (File.Exists(exeConfig)) configPath = exeConfig;
                else configPath = cwdConfig;
            }

            HubConfig cfg = File.Exists(configPath) ? JsonUtil.LoadHubConfig(configPath) : new HubConfig();
            if (overrideHttpPort > 0) cfg.HttpPort = overrideHttpPort;
            if (!string.IsNullOrEmpty(overrideLogDir)) cfg.LogDir = overrideLogDir;

            for (int i = 0; i < cliPorts.Count; i++)
            {
                PortConfig pc = ParseInlinePortSpec(cliPorts[i]);
                if (pc != null)
                {
                    cfg.Ports.Add(pc);
                }
            }

            // Ensure relative log dir sits next to config file
            if (!string.IsNullOrEmpty(cfg.LogDir) && !Path.IsPathRooted(cfg.LogDir))
            {
                string baseDir = Path.GetDirectoryName(Path.GetFullPath(configPath));
                if (!string.IsNullOrEmpty(baseDir))
                {
                    cfg.LogDir = Path.Combine(baseDir, cfg.LogDir);
                }
            }

            ManualResetEvent exitSignal = new ManualResetEvent(false);
            Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                exitSignal.Set();
            };

            using (HubManager hub = new HubManager(cfg, Path.GetFullPath(configPath)))
            using (HttpServer http = new HttpServer(hub, cfg.HttpHost, cfg.HttpPort))
            {
                hub.StartConfiguredPorts();
                http.Start();

                string url = string.Format("http://{0}:{1}/", cfg.HttpHost, cfg.HttpPort);
                Console.WriteLine("============================================================");
                Console.WriteLine("  Serial AI Hub v1.0.0 running");
                Console.WriteLine("  Web Console : " + url);
                Console.WriteLine("  Config File : " + Path.GetFullPath(configPath));
                Console.WriteLine("  Log Dir     : " + cfg.LogDir);
                Console.WriteLine("============================================================");

                List<PortSession> sessions = hub.GetAllSessions();
                if (sessions.Count == 0)
                {
                    Console.WriteLine("  No ports configured yet. Open Web Console to scan & add COM ports.");
                }
                else
                {
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        PortSession s = sessions[i];
                        Console.WriteLine(string.Format("  [{0}] alias='{1}' baud={2} state={3} mode={4} -> Xshell TELNET {5}:{6}",
                            s.Port,
                            s.Alias,
                            s.Config.BaudRate,
                            s.IsRoutingEnabled ? (s.IsConnected ? "ONLINE" : "RECONNECTING") : "STOPPED",
                            AccessModeUtil.ToWire(s.Mode),
                            cfg.TelnetHost,
                            s.TelnetPort));
                    }
                }
                Console.WriteLine("  Press Ctrl+C to stop.");

                if (openBrowser)
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                    }
                    catch { }
                }

                exitSignal.WaitOne();
                Console.WriteLine("\nShutting down Serial AI Hub...");
            }

            return 0;
        }

        /// <summary>
        /// Parses inline port spec: PORT[:BAUD[:TELNET_PORT[:MODE]]]
        /// Example: COM13:115200:10013:ai_readonly or SIM13:115200
        /// </summary>
        private static PortConfig ParseInlinePortSpec(string spec)
        {
            if (string.IsNullOrEmpty(spec)) return null;
            string[] parts = spec.Split(':');
            PortConfig pc = new PortConfig();
            pc.Port = parts[0].Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(pc.Port)) return null;
            if (parts.Length >= 2)
            {
                int baud;
                if (int.TryParse(parts[1], out baud) && baud > 0) pc.BaudRate = baud;
            }
            if (parts.Length >= 3)
            {
                int tp;
                if (int.TryParse(parts[2], out tp) && tp > 0) pc.TelnetPort = tp;
            }
            if (parts.Length >= 4)
            {
                pc.Mode = AccessModeUtil.ToWire(AccessModeUtil.Parse(parts[3]));
            }
            return pc;
        }

        private static void PrintUsage()
        {
            Console.WriteLine("Serial AI Hub — Shared Multi-Serial Proxy for Xshell + AI (MCP/CLI/Web)");
            Console.WriteLine("");
            Console.WriteLine("Usage:");
            Console.WriteLine("  serial-ai-hub.exe serve [--config config.json] [--http-port 18080] [--port COM13:115200:10013] [--open]");
            Console.WriteLine("  serial-ai-hub.exe mcp [--url http://127.0.0.1:18080]");
            Console.WriteLine("  serial-ai-hub.exe cli [--url http://127.0.0.1:18080] <command> ...");
            Console.WriteLine("  serial-ai-hub.exe list-ports");
            Console.WriteLine("");
            Console.WriteLine("Running with no arguments starts the server and opens the Web Management UI.");
        }
    }
}
