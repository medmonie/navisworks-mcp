using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace NavisworksMcp
{
    /// <summary>
    /// %LOCALAPPDATA%\NavisworksMcp\config.json - shared by the plugin and the Python MCP server.
    /// Created on first load with a random token; the Python side reads port + token from the same file.
    /// </summary>
    internal sealed class BridgeConfig
    {
        public const int DefaultPort = 48027;

        public int Port = DefaultPort;
        public bool AutoStart = true;
        public int UiTimeoutMs = 30000;
        public int LongOperationTimeoutMs = 900000;
        public int MaxRequestBytes = 1048576;
        public string Token;
        private Dictionary<string, object> _extra;

        public static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NavisworksMcp"); }
        }

        public static string FilePath
        {
            get { return Path.Combine(Dir, "config.json"); }
        }

        public static BridgeConfig LoadOrCreate()
        {
            var cfg = new BridgeConfig();
            Directory.CreateDirectory(Dir);
            bool dirty = false;

            if (File.Exists(FilePath))
            {
                try
                {
                    var raw = Json.ParseObject(File.ReadAllText(FilePath, Encoding.UTF8));
                    // kept for Save(): keys this class does not manage, such as "allowedFolders" (read by the MCP server)
                    cfg._extra = new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach (var kv in raw) cfg._extra[kv.Key] = kv.Value;
                    var p = new Params(raw);
                    cfg.Port = p.Int("port", cfg.Port, 1024, 65535);
                    cfg.AutoStart = p.Bool("autoStart", cfg.AutoStart);
                    cfg.UiTimeoutMs = p.Int("uiTimeoutMs", cfg.UiTimeoutMs, 1000, 600000);
                    cfg.LongOperationTimeoutMs = p.Int("longOperationTimeoutMs", cfg.LongOperationTimeoutMs, 10000, 7200000);
                    cfg.MaxRequestBytes = p.Int("maxRequestBytes", cfg.MaxRequestBytes, 4096, 16777216);
                    cfg.Token = p.Str("token");
                }
                catch (Exception ex)
                {
                    Log.Write("config.json unreadable (" + ex.Message + "); backing it up and rewriting defaults.");
                    try { File.Copy(FilePath, FilePath + ".bad", true); } catch { }
                    dirty = true;
                }
            }
            else
            {
                dirty = true;
            }

            if (string.IsNullOrEmpty(cfg.Token) || cfg.Token.Length < 16)
            {
                cfg.Token = NewToken();
                dirty = true;
            }

            if (dirty) cfg.Save();
            return cfg;
        }

        public void Save()
        {
            // Preserve user-configured keys (e.g. "allowedFolders") while updating the 6 bridge settings.
            var d = new Dictionary<string, object>(StringComparer.Ordinal);
            if (_extra != null)
            {
                var managed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "port", "autoStart", "uiTimeoutMs", "longOperationTimeoutMs", "maxRequestBytes", "token"
                };
                foreach (var kv in _extra)
                    if (!managed.Contains(kv.Key)) d[kv.Key] = kv.Value;
            }
            d["port"] = Port;
            d["autoStart"] = AutoStart;
            d["uiTimeoutMs"] = UiTimeoutMs;
            d["longOperationTimeoutMs"] = LongOperationTimeoutMs;
            d["maxRequestBytes"] = MaxRequestBytes;
            d["token"] = Token;

            Directory.CreateDirectory(Dir);
            var tmp = FilePath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            try
            {
                File.WriteAllText(tmp, Json.Serialize(d), new UTF8Encoding(false));
                // Replace in one step: the MCP server re-reads this file on every call and must never find it missing.
                if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
                else File.Move(tmp, FilePath);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }

        private static string NewToken()
        {
            var bytes = new byte[24];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            var sb = new StringBuilder(48);
            foreach (var b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }

    internal static class Log
    {
        private static readonly object Gate = new object();

        public static string FilePath
        {
            get { return Path.Combine(BridgeConfig.Dir, "bridge.log"); }
        }

        public static void Write(string message)
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(BridgeConfig.Dir);
                    var fi = new FileInfo(FilePath);
                    if (fi.Exists && fi.Length > 2 * 1024 * 1024)
                    {
                        var old = FilePath + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(FilePath, old);
                    }
                    File.AppendAllText(FilePath,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message + Environment.NewLine,
                        Encoding.UTF8);
                }
            }
            catch
            {
                // Logging must never break Navisworks.
            }
        }
    }
}
