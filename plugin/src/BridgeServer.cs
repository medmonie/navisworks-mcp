using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace NavisworksMcp
{
    /// <summary>
    /// Minimal HTTP/1.1 JSON server on 127.0.0.1 built on TcpListener.
    /// Deliberately NOT HttpListener: HttpListener goes through HTTP.sys and needs a URL ACL (admin) for
    /// 127.0.0.1 prefixes. A loopback TcpListener needs no admin rights and can never bind externally.
    ///
    /// Endpoints:
    ///   GET  /health  - liveness, no token, no document access, never touches the UI thread
    ///   POST /rpc     - { "id":..., "method":"...", "params":{...} }, requires X-Navisworks-Mcp-Token
    ///
    /// Hardening: loopback only, shared-secret token, requests carrying an Origin header are refused
    /// (blocks browser CSRF), Host header must be loopback (blocks DNS rebinding), body size capped.
    /// </summary>
    internal sealed class BridgeServer : IDisposable
    {
        private const string TokenHeader = "x-navisworks-mcp-token";

        private readonly BridgeConfig _cfg;
        private readonly RpcRouter _router;
        private readonly SemaphoreSlim _concurrency = new SemaphoreSlim(8, 8);
        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _running;
        private long _requestCount;

        public DateTime StartedUtc { get; private set; }
        public bool IsRunning { get { return _running; } }
        public int Port { get { return _cfg.Port; } }

        private const int MaxOpenConnections = 32;
        private int _open;
        public long RequestCount { get { return Interlocked.Read(ref _requestCount); } }

        public BridgeServer(BridgeConfig cfg, RpcRouter router)
        {
            _cfg = cfg;
            _router = router;
        }

        public void Start()
        {
            if (_running) return;
            var listener = new TcpListener(IPAddress.Loopback, _cfg.Port);
            try
            {
                listener.Start(32);
            }
            catch (SocketException ex)
            {
                throw new InvalidOperationException(
                    "Cannot listen on 127.0.0.1:" + _cfg.Port + " (" + ex.Message + "). " +
                    "Another Navisworks instance probably runs the bridge already; change 'port' in " + BridgeConfig.FilePath + " if needed.", ex);
            }
            _listener = listener;
            _running = true;
            StartedUtc = DateTime.UtcNow;
            _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "NavisworksMcp.Accept" };
            _acceptThread.Start();
            Log.Write("Bridge listening on 127.0.0.1:" + _cfg.Port);
        }

        public void Stop()
        {
            if (!_running) return;
            _running = false;
            try { _listener.Stop(); } catch { }
            try { if (_acceptThread != null) _acceptThread.Join(2000); } catch { }
            _listener = null;
            _acceptThread = null;
            Log.Write("Bridge stopped.");
        }

        public void Dispose()
        {
            Stop();
        }

        private void AcceptLoop()
        {
            int failures = 0;
            while (_running)
            {
                TcpClient client;
                try
                {
                    client = _listener.AcceptTcpClient();
                    failures = 0;
                }
                catch (Exception ex)
                {
                    if (!_running) break;
                    // Log and back off (50 ms doubling to 5 s) instead of spinning silently (audit L10).
                    failures++;
                    if (failures <= 3 || failures % 50 == 0) Log.Write("Bridge accept failed (" + failures + "): " + ex.Message);
                    Thread.Sleep(Math.Min(5000, 50 << Math.Min(failures, 7)));
                    continue;
                }
                // Cap connections that have not finished (before the token check, a local process could open many).
                if (Interlocked.Increment(ref _open) > MaxOpenConnections)
                {
                    Interlocked.Decrement(ref _open);
                    try { client.Close(); } catch { }
                    continue;
                }
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { Handle(client); }
                    finally { Interlocked.Decrement(ref _open); }
                });
            }
        }

        private void Handle(TcpClient client)
        {
            using (client)
            {
                NetworkStream stream = null;
                try
                {
                    client.ReceiveTimeout = 15000;
                    client.SendTimeout = 15000;
                    client.NoDelay = true;
                    stream = client.GetStream();

                    HttpRequest req;
                    try
                    {
                        req = HttpRequest.Read(stream, _cfg.MaxRequestBytes);
                    }
                    catch (RpcException ex)
                    {
                        Respond(stream, ex.Code == "PAYLOAD_TOO_LARGE" ? 413 : 400, Error(ex.Code, ex.Message, ex.Hint));
                        return;
                    }
                    if (req == null) return;

                    Interlocked.Increment(ref _requestCount);
                    Route(stream, req);
                }
                catch (IOException)
                {
                    // client went away
                }
                catch (Exception ex)
                {
                    Log.Write("Unhandled connection error: " + ex);
                    try { if (stream != null) Respond(stream, 500, Error("INTERNAL_ERROR", ex.Message, null)); } catch { }
                }
            }
        }

        private void Route(NetworkStream stream, HttpRequest req)
        {
            if (req.Headers.ContainsKey("origin"))
            {
                Respond(stream, 403, Error("FORBIDDEN", "Browser-originated requests are not accepted.", null));
                return;
            }
            if (!IsLoopbackHost(req.Header("host")))
            {
                Respond(stream, 403, Error("FORBIDDEN", "Host header must be 127.0.0.1 or localhost.", null));
                return;
            }

            if (req.Method == "GET" && req.Path == "/health")
            {
                Respond(stream, 200, Json.Serialize(new Dictionary<string, object>
                {
                    { "ok", true },
                    { "result", BridgeHost.HealthInfo() }
                }));
                return;
            }

            if (req.Path != "/rpc")
            {
                Respond(stream, 404, Error("NOT_FOUND", "Unknown endpoint " + req.Path, "Use POST /rpc or GET /health."));
                return;
            }
            if (req.Method != "POST")
            {
                Respond(stream, 405, Error("METHOD_NOT_ALLOWED", "Use POST for /rpc.", null));
                return;
            }
            if (!TokenMatches(req.Header(TokenHeader)))
            {
                Respond(stream, 401, Error("UNAUTHORIZED", "Missing or wrong bridge token.",
                    "The MCP server must send the token stored in " + BridgeConfig.FilePath + "."));
                return;
            }

            if (!_concurrency.Wait(0))
            {
                Respond(stream, 503, Error("BUSY", "Too many concurrent requests.", "Retry shortly."));
                return;
            }
            try
            {
                var body = Encoding.UTF8.GetString(req.Body ?? new byte[0]);
                var response = _router.Dispatch(body);
                Respond(stream, 200, Json.Serialize(response));
            }
            finally
            {
                _concurrency.Release();
            }
        }

        private bool TokenMatches(string supplied)
        {
            var expected = _cfg.Token ?? "";
            if (supplied == null || supplied.Length != expected.Length) return false;
            int diff = 0;
            for (int i = 0; i < expected.Length; i++) diff |= supplied[i] ^ expected[i];
            return diff == 0;
        }

        private static bool IsLoopbackHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return true; // HTTP/1.0 style clients
            var h = host.Trim().ToLowerInvariant();
            int colon = h.LastIndexOf(':');
            if (colon > 0 && !h.EndsWith("]")) h = h.Substring(0, colon);
            return h == "127.0.0.1" || h == "localhost" || h == "[::1]";
        }

        private static string Error(string code, string message, string hint)
        {
            return Json.Serialize(new Dictionary<string, object>
            {
                { "ok", false }, { "code", code }, { "error", message }, { "hint", hint }
            });
        }

        private static void Respond(Stream stream, int status, string json)
        {
            var body = Encoding.UTF8.GetBytes(json);
            var head = "HTTP/1.1 " + status + " " + Reason(status) + "\r\n" +
                       "Content-Type: application/json; charset=utf-8\r\n" +
                       "Content-Length: " + body.Length + "\r\n" +
                       "Cache-Control: no-store\r\n" +
                       "Connection: close\r\n\r\n";
            var headBytes = Encoding.ASCII.GetBytes(head);
            stream.Write(headBytes, 0, headBytes.Length);
            stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        private static string Reason(int status)
        {
            switch (status)
            {
                case 200: return "OK";
                case 400: return "Bad Request";
                case 401: return "Unauthorized";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 405: return "Method Not Allowed";
                case 413: return "Payload Too Large";
                case 503: return "Service Unavailable";
                default: return "Internal Server Error";
            }
        }
    }

    internal sealed class HttpRequest
    {
        public string Method;
        public string Path;
        public readonly Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public byte[] Body;

        public string Header(string name)
        {
            string v;
            return Headers.TryGetValue(name, out v) ? v : null;
        }

        /// <summary>Reads one request. Returns null if the client closed the connection before sending anything.</summary>
        public static HttpRequest Read(Stream stream, int maxBodyBytes)
        {
            var buffer = new byte[8192];
            var head = new MemoryStream();
            int headerEnd = -1;

            while (headerEnd < 0)
            {
                int n = stream.Read(buffer, 0, buffer.Length);
                if (n <= 0)
                {
                    if (head.Length == 0) return null;
                    throw new RpcException("BAD_REQUEST", "Connection closed before the HTTP headers were complete.");
                }
                head.Write(buffer, 0, n);
                headerEnd = IndexOfHeaderEnd(head.GetBuffer(), (int)head.Length);
                // also when the end of the headers arrives in the same read that takes them over the limit
                if (headerEnd > MaxHeader || (headerEnd < 0 && head.Length > MaxHeader))
                    throw new RpcException("BAD_REQUEST", "HTTP headers too large.");
            }

            var all = head.GetBuffer();
            int total = (int)head.Length;
            var headerText = Encoding.ASCII.GetString(all, 0, headerEnd);
            var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            var first = lines[0].Split(' ');
            if (first.Length < 2) throw new RpcException("BAD_REQUEST", "Malformed HTTP request line.");

            var req = new HttpRequest { Method = first[0].ToUpperInvariant() };
            var path = first[1];
            int q = path.IndexOf('?');
            req.Path = (q >= 0 ? path.Substring(0, q) : path).TrimEnd('/');
            if (req.Path.Length == 0) req.Path = "/";

            for (int i = 1; i < lines.Length; i++)
            {
                int c = lines[i].IndexOf(':');
                if (c <= 0) continue;
                var key = lines[i].Substring(0, c).Trim();
                // Two Host or Content-Length headers have no single meaning (the last one used to win): refuse.
                if ((string.Equals(key, "host", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(key, "content-length", StringComparison.OrdinalIgnoreCase)) && req.Headers.ContainsKey(key))
                    throw new RpcException("BAD_REQUEST", "Duplicate '" + key + "' header.");
                req.Headers[key] = lines[i].Substring(c + 1).Trim();
            }

            // A chunked body has no Content-Length and would be read as an empty body.
            if (req.Headers.ContainsKey("transfer-encoding"))
                throw new RpcException("BAD_REQUEST", "Transfer-Encoding is not supported; send Content-Length.");

            int contentLength = 0;
            string cl;
            if (req.Headers.TryGetValue("content-length", out cl))
            {
                if (!int.TryParse(cl, out contentLength) || contentLength < 0)
                    throw new RpcException("BAD_REQUEST", "Invalid Content-Length.");
            }
            if (contentLength > maxBodyBytes)
                throw new RpcException("PAYLOAD_TOO_LARGE", "Request body exceeds " + maxBodyBytes + " bytes.",
                    "Send less per call, or raise maxRequestBytes in " + BridgeConfig.FilePath + " and restart the bridge.");

            var body = new byte[contentLength];
            int bodyStart = headerEnd + 4;
            int already = Math.Min(total - bodyStart, contentLength);
            if (already > 0) Buffer.BlockCopy(all, bodyStart, body, 0, already);
            int read = already;
            while (read < contentLength)
            {
                int n = stream.Read(body, read, contentLength - read);
                if (n <= 0) throw new RpcException("BAD_REQUEST", "Connection closed before the body was complete.");
                read += n;
            }
            req.Body = body;
            return req;
        }

        private const int MaxHeader = 32 * 1024;

        private static int IndexOfHeaderEnd(byte[] data, int length)
        {
            for (int i = 3; i < length; i++)
            {
                if (data[i - 3] == '\r' && data[i - 2] == '\n' && data[i - 1] == '\r' && data[i] == '\n')
                    return i - 3;
            }
            return -1;
        }
    }
}
