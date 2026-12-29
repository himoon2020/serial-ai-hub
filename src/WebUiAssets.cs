using System;
using System.IO;
using System.Reflection;
using System.Text;

namespace SerialAiHub
{
    public static class WebUiAssets
    {
        private static string _cachedHtml;

        public static string IndexHtml
        {
            get
            {
                // Prefer local webui/index.html if present next to exe or parent dir (easy customization),
                // otherwise load embedded resource so serial-ai-hub.exe stays 100% self-contained.
                string[] candidates = new string[]
                {
                    Path.Combine(Directory.GetCurrentDirectory(), "webui", "index.html"),
                    Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "webui", "index.html"),
                    Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "webui", "index.html"))
                };
                for (int i = 0; i < candidates.Length; i++)
                {
                    try
                    {
                        if (File.Exists(candidates[i]))
                        {
                            return File.ReadAllText(candidates[i], Encoding.UTF8);
                        }
                    }
                    catch { }
                }

                if (_cachedHtml != null)
                {
                    return _cachedHtml;
                }

                try
                {
                    Assembly asm = Assembly.GetExecutingAssembly();
                    using (Stream s = asm.GetManifestResourceStream("SerialAiHub.index.html"))
                    {
                        if (s != null)
                        {
                            using (StreamReader sr = new StreamReader(s, Encoding.UTF8))
                            {
                                _cachedHtml = sr.ReadToEnd();
                                return _cachedHtml;
                            }
                        }
                    }
                }
                catch { }

                return "<!doctype html><html><body><h2>Serial AI Hub UI resource missing.</h2></body></html>";
            }
        }
    }
}
