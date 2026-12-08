using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Windows.Forms;
using Autodesk.Navisworks.Api.Plugins;

namespace NavisworksMcp
{
    /// <summary>
    /// Add-ins tab button: toggles the bridge and shows its status.
    /// Developer ID "MCPB" must be exactly 4 characters (Navisworks rule).
    /// </summary>
    [Plugin("NavisworksMcp.Bridge", "MCPB",
        DisplayName = "MCP Bridge",
        ToolTip = "Start / stop the local MCP bridge that lets Claude, ChatGPT/Codex or Gemini inspect and control this Navisworks session (127.0.0.1 only).")]
    [AddInPlugin(AddInLocation.AddIn)]
    public class BridgeAddIn : AddInPlugin
    {
        public override int Execute(params string[] parameters)
        {
            try
            {
                BridgeHost.EnsureUi();
                if (BridgeHost.IsRunning)
                {
                    var answer = MessageBox.Show(
                        BridgeHost.StatusText() + "\n\nStop the bridge?",
                        "Navisworks MCP Bridge", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                    if (answer == DialogResult.Yes) BridgeHost.Stop();
                }
                else
                {
                    BridgeHost.Start();
                    MessageBox.Show(BridgeHost.StatusText(), "Navisworks MCP Bridge",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                Log.Write("Toggle failed: " + ex);
                MessageBox.Show("The MCP bridge could not start:\n\n" + ex.Message + "\n\nLog: " + Log.FilePath,
                    "Navisworks MCP Bridge", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return 0;
        }
    }

    /// <summary>Loaded at Navisworks start-up; auto-starts the bridge when config.json "autoStart" is true.</summary>
    [Plugin("NavisworksMcp.AutoStart", "MCPB", DisplayName = "MCP Bridge Auto-Start")]
    public class BridgeAutoStart : EventWatcherPlugin
    {
        public override void OnLoaded()
        {
            try
            {
                BridgeHost.EnsureUi();
                if (BridgeHost.Config.AutoStart) BridgeHost.Start();
            }
            catch (Exception ex)
            {
                // Never show UI during start-up; the Add-ins button reports the error on demand.
                Log.Write("Auto-start failed: " + ex.Message);
            }
        }

        public override void OnUnloading()
        {
            try { BridgeHost.Stop(); } catch { }
            try { IdGeneration.Unhook(); } catch { }
        }
    }

    /// <summary>Process-wide bridge state.</summary>
    internal static class BridgeHost
    {
        private static readonly object Gate = new object();
        private static BridgeConfig _config;
        private static BridgeServer _server;

        public static string PluginVersion
        {
            get { return Assembly.GetExecutingAssembly().GetName().Version.ToString(); }
        }

        public static BridgeConfig Config
        {
            get
            {
                lock (Gate)
                {
                    if (_config == null) _config = BridgeConfig.LoadOrCreate();
                    return _config;
                }
            }
        }

        public static bool IsRunning
        {
            get { lock (Gate) return _server != null && _server.IsRunning; }
        }

        public static void EnsureUi()
        {
            UiDispatcher.InitializeOnUiThread();
        }

        public static void Start()
        {
            lock (Gate)
            {
                if (_server != null && _server.IsRunning) return;
                _config = BridgeConfig.LoadOrCreate(); // pick up edits to config.json on every start
                var server = new BridgeServer(_config, new RpcRouter(_config));
                server.Start();
                _server = server;
            }
        }

        public static void Stop()
        {
            lock (Gate)
            {
                if (_server == null) return;
                _server.Dispose();
                _server = null;
            }
        }

        public static string StatusText()
        {
            lock (Gate)
            {
                if (_server == null || !_server.IsRunning)
                    return "Bridge: STOPPED\nConfig: " + BridgeConfig.FilePath;
                var up = DateTime.UtcNow - _server.StartedUtc;
                return "Bridge: RUNNING on http://127.0.0.1:" + _server.Port + "\n" +
                       "Uptime: " + (int)up.TotalHours + "h " + up.Minutes + "m   Requests: " + _server.RequestCount + "\n" +
                       "Plugin version: " + PluginVersion + "\n" +
                       "Config: " + BridgeConfig.FilePath + "\n" +
                       "Log: " + Log.FilePath;
            }
        }

        /// <summary>Called from socket threads: must not touch the Navisworks API.</summary>
        public static Dictionary<string, object> HealthInfo()
        {
            int pid;
            string exeVersion = null;
            using (var p = Process.GetCurrentProcess())
            {
                pid = p.Id;
                try { exeVersion = p.MainModule.FileVersionInfo.ProductVersion; } catch { }
            }
            lock (Gate)
            {
                return new Dictionary<string, object>
                {
                    { "bridge", _server != null && _server.IsRunning ? "running" : "stopped" },
                    { "plugin_version", PluginVersion },
                    { "navisworks_product_version", exeVersion },
                    { "process_id", pid },
                    { "port", _server != null ? _server.Port : Config.Port },
                    { "ui_dispatcher_ready", UiDispatcher.IsReady },
                    { "modal_dialog_open", UiDispatcher.IsModalDialogOpen() },
                    { "uptime_s", _server != null ? (int)(DateTime.UtcNow - _server.StartedUtc).TotalSeconds : 0 },
                    { "request_count", _server != null ? _server.RequestCount : 0 }
                };
            }
        }
    }
}
