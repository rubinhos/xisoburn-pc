using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using xISOBurn.Bluray;
using xISOBurn.Core;

namespace xISOBurn.Web
{
    /// <summary>
    /// The web page: the whole app in a browser on another machine of the local network. Adapted from
    /// the Xbox app's page (xisoburn/xbox-app), with the PC's drive list and destination folder.
    ///
    ///   GET  /                  main page (or the PIN page): drive, disc, progress, buttons, copies, keys, log
    ///   POST /login             pin=NNNN, sets the session cookie
    ///   POST /action            do=detect|copy|retry|scan|cancel|eject|refresh|drive (id=...)
    ///   GET  /files/PATH        download a copy's file (PATH = NAME.ext or FOLDER/NAME.ext for an audio CD)
    ///                           or a log; Range requests supported, so a browser can resume
    ///   POST /delete            name=NAME or FOLDER/NAME: deletes the image and its companion files
    ///   GET  /settings          the settings form; POST /settings saves it (same rules as the window)
    ///   PUT  /keys/NAME         uploads a Blu-ray key file (KEYDB.cfg, BD+ player files, or a .zip of them)
    ///   POST /keys-delete       deletes every key file
    ///
    /// Download while copying: if the image is being written by the running copy, the server waits before
    /// sending sectors that have not been read yet, and ends the download if the copy stops (the browser
    /// can resume it later). Plain HTTP for the local network; the PIN keeps others on the network out.
    /// One request per connection (Connection: close).
    /// </summary>
    internal sealed class WebServer : IDisposable
    {
        private const int MaxHeaderBytes = 16 * 1024;
        private const int MaxBodyBytes = 16 * 1024;
        private const int FileChunk = 1 << 20;
        private const int RequestTimeoutMs = 20000;
        private const long MaxKeyUpload = 512L * 1024 * 1024;
        private static readonly TimeSpan DownloadReportInterval = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan DownloadStallLimit = TimeSpan.FromSeconds(60);
        private const string SessionCookie = "xisoburn_session";
        private static readonly string[] Downloadable = { ".iso", ".bin", ".cue", ".map", ".sha256", ".hashes", ".log" };
        private static readonly string[] Companions = { ".iso", ".bin", ".cue", ".map", ".sha256", ".hashes", ".old.map", ".tmp.map", ".tmp.sha256", ".tmp.hashes", ".tmp.cue" };

        private readonly CopyService _app;
        private readonly string _folder;
        private readonly HashSet<string> _visitors = new HashSet<string>();
        private TcpListener _listener;
        private CancellationTokenSource _stop;
        private volatile WebConfig _web;

        public WebServer(CopyService app, WebConfig web)
        {
            _app = app;
            _folder = app.Folder;
            _web = web;
        }

        private void Log(string line) { _app.Log.Info("Web: " + line); }

        /// <summary>Starts listening. Throws (with the reason) if the port cannot be used.</summary>
        public void Start()
        {
            var cfg = _web;
            IPAddress address = IPAddress.IPv6Any;
            bool dual = true;
            if (cfg.Bind.Length > 0)
            {
                address = IPAddress.Parse(cfg.Bind);
                dual = false;
            }
            _listener = new TcpListener(address, cfg.Port);
            if (dual)
            {
                // Every interface, IPv4 and IPv6; fall back to IPv4 only where IPv6 is off.
                try { _listener.Server.DualMode = true; }
                catch (Exception) { _listener = new TcpListener(IPAddress.Any, cfg.Port); }
            }
            _listener.Start();
            _stop = new CancellationTokenSource();
            Task.Run(AcceptLoopAsync);
        }

        /// <summary>The addresses to type in a browser, for the startup message.</summary>
        public static List<string> Urls(WebConfig cfg)
        {
            var list = new List<string>();
            if (cfg.Bind.Length > 0 && cfg.Bind != "0.0.0.0" && cfg.Bind != "::")
            {
                list.Add("http://" + cfg.Bind + ":" + cfg.Port + "/");
                return list;
            }
            try
            {
                foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    foreach (var a in ni.GetIPProperties().UnicastAddresses)
                        if (a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
                            list.Add("http://" + a.Address + ":" + cfg.Port + "/");
                }
            }
            catch (Exception) { }
            string host = Dns.GetHostName();
            list.Add("http://" + host + ":" + cfg.Port + "/");
            return list;
        }

        public void Dispose()
        {
            if (_stop != null) _stop.Cancel();
            if (_listener != null) _listener.Stop();
        }

        // ------------------------------------------------------------ connections

        private sealed class Request
        {
            public string Method = "", Path = "/";
            public Dictionary<string, string> Query = new Dictionary<string, string>();
            public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> Form = new Dictionary<string, string>();
            public string Remote = "?";
            /// <summary>Body bytes already read with the headers (an upload is streamed by its route).</summary>
            public byte[] BodyStart = new byte[0];
            public long ContentLength = -1;

            public string Header(string name)
            {
                string v;
                return Headers.TryGetValue(name, out v) ? v : null;
            }

            public string F(string key)
            {
                string v;
                return Form.TryGetValue(key, out v) ? v ?? "" : "";
            }
        }

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch (OperationCanceledException) { return; }
                catch (ObjectDisposedException) { return; }
                catch (Exception ex)
                {
                    Log("accept failed: " + ex.Message);
                    await Task.Delay(500);
                    continue;
                }
                var ignored = Task.Run(() => HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            string remote = "?";
            try
            {
                var ep = client.Client.RemoteEndPoint as IPEndPoint;
                if (ep != null) remote = (ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address).ToString();
                client.NoDelay = true;
                using (client)
                using (var stream = client.GetStream())
                {
                    // Browsers open spare connections in advance and may never send anything on them.
                    var reading = ReadRequestAsync(stream);
                    if (await Task.WhenAny(reading, Task.Delay(RequestTimeoutMs)) != reading)
                    {
                        var observed = reading.ContinueWith(t => { var e = t.Exception; });
                        return;
                    }
                    var req = await reading;
                    if (req == null) return;
                    req.Remote = remote;
                    await RouteAsync(req, stream);
                }
            }
            catch (DownloadInterruptedException ex)
            {
                Log(ex.Message);
            }
            catch (Exception ex)
            {
                // Browsers often drop connections (cancelled downloads, page refresh): one line is enough.
                if (!(ex is IOException) && !(ex is SocketException)) Log("connection from " + remote + " ended: " + ex.Message);
            }
        }

        private async Task RouteAsync(Request req, Stream s)
        {
            bool head = req.Method == "HEAD";
            bool get = req.Method == "GET" || head;
            var web = _web;

            if (get && (req.Path == "/favicon.ico" || req.Path == "/favicon.svg"))
            {
                await RespondAsync(s, 200, "OK", "image/svg+xml", Encoding.UTF8.GetBytes(FaviconSvg), head, "Cache-Control: max-age=86400\r\n");
                return;
            }
            // A form or upload sent by another site (the browser says so in Origin) is refused: without the
            // PIN, nothing else would stop a page on the internet from pressing these buttons.
            if (!get && !SameOrigin(req))
            {
                Log(req.Remote + ": refused a " + req.Method + " sent by " + req.Header("Origin") + ".");
                await RespondAsync(s, 403, "Forbidden", "text/plain", Encoding.UTF8.GetBytes("Cross-site request refused."), false);
                return;
            }
            if (req.Method == "POST" && req.Path == "/login")
            {
                string pin = req.F("pin").Trim();
                if (!web.PinRequired || FixedEquals(pin, web.Pin))
                {
                    Log(req.Remote + " entered the PIN.");
                    await RedirectAsync(s, "/", "Set-Cookie: " + SessionCookie + "=" + web.SessionToken() + "; Path=/; HttpOnly; SameSite=Strict; Max-Age=31536000\r\n");
                }
                else
                {
                    Log(req.Remote + " typed a wrong PIN.");
                    await Task.Delay(1000); // slows down guessing
                    await HtmlAsync(s, LoginPage("Wrong PIN."), false);
                }
                return;
            }
            if (!Authorized(req, web))
            {
                if (req.Path.StartsWith("/files/", StringComparison.Ordinal) || req.Method == "PUT")
                    await RespondAsync(s, 403, "Forbidden", "text/plain", Encoding.UTF8.GetBytes("PIN required: open the main page first."), head);
                else
                    await HtmlAsync(s, LoginPage(null), head);
                return;
            }

            if (get && (req.Path == "/" || req.Path == "/index.html"))
            {
                bool first;
                lock (_visitors) first = _visitors.Add(req.Remote);
                if (first) Log(req.Remote + " opened the page.");
                await HtmlAsync(s, MainPage(), head);
            }
            else if (get && req.Path.StartsWith("/files/", StringComparison.Ordinal))
            {
                await ServeFileAsync(req, s, Uri.UnescapeDataString(req.Path.Substring("/files/".Length)), head);
            }
            else if (req.Method == "POST" && req.Path == "/action")
            {
                // A copy of a BD+ disc with MakeMKV's library on this machine: ask first (the answer comes
                // back as mmbd=yes|no with the same action).
                string act = req.F("do");
                if ((act == "copy" || act == "retry") && req.F("mmbd").Length == 0 && !_app.Busy)
                {
                    var lib = _app.MmbdOffer();
                    if (lib != null)
                    {
                        await HtmlAsync(s, MmbdQuestionPage(act, lib), false);
                        return;
                    }
                }
                var reply = await ActionAsync(req);
                if (reply.Ok) await RedirectAsync(s, "/", "");
                else await HtmlAsync(s, Shell("<p class=\"err\">" + Enc(reply.Message) + "</p><p><a href=\"/\">Back</a></p>", false), false);
            }
            else if (get && req.Path == "/settings")
            {
                await HtmlAsync(s, SettingsPage(_app.LoadConfig(), _web, null, null), head);
            }
            else if (req.Method == "POST" && req.Path == "/settings")
            {
                string error = SaveSettings(req);
                if (error == null)
                    await HtmlAsync(s, Shell("<p class=\"ok\">Settings saved. They apply from the next run.</p><p><a href=\"/\">Back</a></p>", false), false);
                else
                    await HtmlAsync(s, SettingsPage(_app.LoadConfig(), _web, error, req.Form), false);
            }
            else if (req.Method == "PUT" && req.Path.StartsWith("/keys/", StringComparison.Ordinal))
            {
                string message = await ReceiveKeyFileAsync(req, s, Uri.UnescapeDataString(req.Path.Substring("/keys/".Length)));
                await RespondAsync(s, 200, "OK", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(message), false);
            }
            else if (req.Method == "POST" && req.Path == "/keys-delete")
            {
                KeyStore.DeleteAll(BluRaySession.KeysFolder(_folder));
                Log(req.Remote + " deleted the Blu-ray keys.");
                await RedirectAsync(s, "/", "");
            }
            else if (req.Method == "POST" && req.Path == "/delete")
            {
                string message = Delete(req.F("name"), req.Remote);
                if (message == null) await RedirectAsync(s, "/", "");
                else await HtmlAsync(s, Shell("<p class=\"err\">" + Enc(message) + "</p><p><a href=\"/\">Back</a></p>", false), false);
            }
            else
            {
                await RespondAsync(s, 404, "Not Found", "text/plain", Encoding.UTF8.GetBytes("not found"), head);
            }
        }

        private static bool Authorized(Request req, WebConfig web)
        {
            if (!web.PinRequired) return true;
            string cookie = req.Header("Cookie");
            if (cookie == null) return false;
            string want = web.SessionToken();
            foreach (var part in cookie.Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq > 0 && part.Substring(0, eq).Trim() == SessionCookie && FixedEquals(part.Substring(eq + 1).Trim(), want)) return true;
            }
            return false;
        }

        /// <summary>No Origin (an old browser, curl), or an Origin whose host:port is the one the request was sent to.</summary>
        private static bool SameOrigin(Request req)
        {
            string origin = req.Header("Origin");
            if (string.IsNullOrEmpty(origin)) return true;
            Uri u;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out u)) return false;
            string host = req.Header("Host") ?? "";
            return string.Equals(u.Authority, host, StringComparison.OrdinalIgnoreCase);
        }

        private static bool FixedEquals(string a, string b)
        {
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a ?? ""), Encoding.UTF8.GetBytes(b ?? ""));
        }

        private static bool? MmbdAnswer(Request req)
        {
            string a = req.F("mmbd");
            return a == "yes" ? true : a == "no" ? false : (bool?)null;
        }

        /// <summary>"Use MakeMKV's library for BD+?" before a copy or a retry pass.</summary>
        private static string MmbdQuestionPage(string action, MmbdLibrary lib)
        {
            string what = action == "retry" ? "Retry failed" : "Copy / resume";
            Func<string, string, string, string> button = (value, label, wait) =>
                "<form method=\"post\" action=\"/action\" style=\"display:inline\"><input type=\"hidden\" name=\"do\" value=\"" + action + "\">" +
                "<input type=\"hidden\" name=\"mmbd\" value=\"" + value + "\"><button data-wait=\"" + Enc(wait) + "\">" + Enc(label) + "</button></form> ";
            return Shell("<h2>BD+ with MakeMKV</h2>" +
                         "<p>This Blu-ray uses BD+, and MakeMKV's library is installed on the server:<br><code>" + Enc(lib.Path) + "</code></p>" +
                         "<p>Use it during this " + (action == "retry" ? "retry pass" : "copy") + " to apply BD+? MakeMKV reads the disc's BD+ " +
                         "first (a few minutes), then the copy runs with the fixups. MakeMKV must be registered (or have a current beta " +
                         "key), and its terms apply.</p>" +
                         "<p class=\"dim\">Without it, xISOBurn's built-in BD+ is used, which needs a conversion table or player files for this disc " +
                         "(see Blu-ray keys on the main page).</p>" +
                         "<p>" + button("yes", what + " with MakeMKV", "Starting: MakeMKV reads the disc's BD+...") +
                         button("no", what + " with the built-in BD+", "Starting...") + " <a href=\"/\">Cancel</a></p>", false);
        }

        private async Task<Reply> ActionAsync(Request req)
        {
            string action = req.F("do");
            Reply reply;
            switch (action)
            {
                case "detect": reply = _app.Detect(); break;
                case "copy": reply = _app.Copy(MmbdAnswer(req)); break;
                case "retry": reply = _app.Retry(MmbdAnswer(req)); break;
                case "scan": reply = _app.Scan(); break;
                case "cancel": reply = _app.Cancel(); break;
                case "eject": reply = _app.Eject(); break;
                case "drive": reply = _app.Select(req.F("id")); break;
                case "refresh":
                    if (_app.Busy) return Reply.Refused("xISOBurn is busy with the drive.");
                    await _app.RefreshDrivesAsync(false);
                    reply = Reply.Done("");
                    break;
                default: return Reply.Refused("Unknown action.");
            }
            if (reply.Ok && action != "refresh") Log(req.Remote + ": " + action + (action == "drive" ? " " + req.F("id") : "") + ".");
            // Give a quick action a moment, so the page that follows already shows it under way.
            if (reply.Ok) await Task.Delay(300);
            return reply;
        }

        // ------------------------------------------------------------ settings

        private string SaveSettings(Request req)
        {
            if (_app.Busy) return "xISOBurn is busy with the drive. Save the settings when it is done.";
            var current = _app.LoadConfig();
            string error;
            var cfg = CopyConfig.FromForm(current, req.Form, out error);
            if (cfg == null) return error;

            var web = _web;
            int port;
            if (!int.TryParse(req.F("WebPort").Trim(), out port) || port < 1024 || port > 65535) return "The web page port must be a number from 1024 to 65535.";
            bool pinRequired = req.F("WebPinRequired") == "true";
            string pin = req.F("WebPin").Trim();
            if (pinRequired && !WebConfig.ValidPin(pin)) return "The PIN must be 4 to 8 digits.";

            _app.SaveSettings(cfg);
            var next = new WebConfig { Port = port, Bind = web.Bind, PinRequired = pinRequired, Pin = WebConfig.ValidPin(pin) ? pin : web.Pin, Secret = web.Secret };
            next.Save(_folder);
            _web = next; // a new PIN applies at once (the page then asks for it); a new port after a restart
            Log(req.Remote + " saved the settings" + (port != web.Port ? " (the web page port " + port + " applies after a restart)" : "") + ".");
            return null;
        }

        // ------------------------------------------------------------ copies: listing, download, delete

        private string Destination { get { return CopyStore.Resolve(_app.LoadConfig().OutputFolder); } }

        private sealed class Image
        {
            public string Rel;      // "NAME.iso" or "FOLDER/NAME.bin"
            public string Dir;      // full folder
            public string Name;     // file name without extension
            public string File;     // file name
            public long Size;
        }

        /// <summary>Images in the destination and, for audio CDs, in its subfolders (one level).</summary>
        private List<Image> Images(string root)
        {
            var list = new List<Image>();
            Action<string, string> scan = (dir, prefix) =>
            {
                foreach (var ext in new[] { "*.iso", "*.bin" })
                    foreach (var f in Directory.EnumerateFiles(dir, ext))
                    {
                        string file = Path.GetFileName(f);
                        list.Add(new Image { Rel = prefix + file, Dir = dir, Name = Path.GetFileNameWithoutExtension(file), File = file, Size = new FileInfo(f).Length });
                    }
            };
            if (!Directory.Exists(root)) return list;
            scan(root, "");
            foreach (var sub in Directory.EnumerateDirectories(root))
            {
                try { scan(sub, Path.GetFileName(sub) + "/"); } catch (Exception) { }
            }
            list.Sort((a, b) => string.Compare(a.Rel, b.Rel, StringComparison.OrdinalIgnoreCase));
            return list;
        }

        /// <summary>
        /// The full path of "NAME.ext" or "FOLDER/NAME.ext" inside 'root', or null if the name tries to
        /// leave it (absolute, "..", more than one folder level).
        /// </summary>
        private static string Inside(string root, string rel)
        {
            if (string.IsNullOrEmpty(rel)) return null;
            var parts = rel.Split('/');
            if (parts.Length > 2) return null;
            foreach (var p in parts)
                if (p.Length == 0 || p == "." || p == ".." || p != Path.GetFileName(p) || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
            string full = Path.GetFullPath(Path.Combine(root, Path.Combine(parts)));
            string rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return full.StartsWith(rootFull, cmp) ? full : null;
        }

        private sealed class DownloadInterruptedException : Exception
        {
            public DownloadInterruptedException(string message) : base(message) { }
        }

        private async Task ServeFileAsync(Request req, Stream output, string rel, bool head)
        {
            string ext = Path.GetExtension(rel).ToLowerInvariant();
            string path = Array.IndexOf(Downloadable, ext) < 0 ? null
                        : ext == ".log" ? Inside(_folder, rel) // logs stay in the data folder
                        : Inside(Destination, rel);
            if (path == null || !File.Exists(path))
            {
                await RespondAsync(output, 404, "Not Found", "text/plain", Encoding.UTF8.GetBytes("not found"), head);
                return;
            }
            string name = Path.GetFileName(path);
            bool image = ext == ".iso" || ext == ".bin";
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
            {
                long length = fs.Length;
                // The image keeps its full size from the start of a copy and retries only fill sectors in,
                // so the length identifies it well enough for the browser's resume (If-Range).
                string etag = "\"xisoburn-" + length + "\"";
                long start = 0, end = length - 1;
                bool partial = false;
                string range = req.Header("Range");
                string ifRange = req.Header("If-Range");
                if (range != null && (ifRange == null || ifRange == etag) && length > 0)
                {
                    if (!ParseRange(range, length, out start, out end))
                    {
                        await RespondAsync(output, 416, "Range Not Satisfiable", "text/plain", new byte[0], head, "Content-Range: bytes */" + length + "\r\n");
                        return;
                    }
                    partial = true;
                }

                long count = length == 0 ? 0 : end - start + 1;
                string type = image ? "application/octet-stream" : "text/plain; charset=utf-8";
                string token;
                string dlCookie = req.Query.TryGetValue("dl", out token) && IsToken(token) ? "Set-Cookie: xbdl=" + token + "; Path=/; SameSite=Strict\r\n" : "";
                string headers = "HTTP/1.1 " + (partial ? "206 Partial Content" : "200 OK") + "\r\n" +
                                 dlCookie +
                                 "Content-Type: " + type + "\r\n" +
                                 "Content-Length: " + count + "\r\n" +
                                 (partial ? "Content-Range: bytes " + start + "-" + end + "/" + length + "\r\n" : "") +
                                 "Accept-Ranges: bytes\r\n" +
                                 "ETag: " + etag + "\r\n" +
                                 "Content-Disposition: " + (image ? "attachment" : "inline") + "; filename*=UTF-8''" + Uri.EscapeDataString(name) + "\r\n" +
                                 "Cache-Control: no-store\r\n" +
                                 "Connection: close\r\n\r\n";
                var h = Encoding.ASCII.GetBytes(headers);
                await output.WriteAsync(h, 0, h.Length);
                if (head || count == 0) { await output.FlushAsync(); return; }

                SectorStateMap live = image ? LiveImages.Get(name) : null;
                if (image)
                    Log(req.Remote + " is downloading " + rel + (start > 0 ? " from " + (start * 100 / length) + "%" : "") +
                        (live != null ? " (following the copy in progress)" : "") + ".");
                var sw = Stopwatch.StartNew();
                var buffer = new byte[FileChunk];
                long pos = start;
                TimeSpan lastReport = TimeSpan.Zero;
                while (pos <= end)
                {
                    int n = (int)Math.Min(buffer.Length, end - pos + 1);
                    if (live != null && !await WaitForSectorsAsync(name, live, pos, n))
                        throw new DownloadInterruptedException("download of " + rel + " by " + req.Remote + " stopped at " + (pos * 100 / length) +
                                                               "% because the copy stopped; resume it in the browser after resuming the copy.");
                    fs.Position = pos;
                    int read = 0;
                    while (read < n)
                    {
                        int r = await fs.ReadAsync(buffer, read, n - read);
                        if (r <= 0) throw new IOException("file shorter than expected");
                        read += r;
                    }
                    await WithStallLimitAsync(output.WriteAsync(buffer, 0, n), rel, req.Remote, pos, length);
                    pos += n;
                    if (image && sw.Elapsed - lastReport >= DownloadReportInterval)
                    {
                        lastReport = sw.Elapsed;
                        double mib = (pos - start) / 1048576.0;
                        Log(rel + " to " + req.Remote + ": " + (pos * 100 / length) + "% (" + mib.ToString("0") + " MiB, " +
                            (mib / Math.Max(0.001, sw.Elapsed.TotalSeconds)).ToString("0.0") + " MiB/s).");
                    }
                }
                await WithStallLimitAsync(output.FlushAsync(), rel, req.Remote, pos, length);
                if (image)
                {
                    double secs = Math.Max(0.001, sw.Elapsed.TotalSeconds);
                    Log(rel + " sent to " + req.Remote + ": " + (count / 1048576.0).ToString("0") + " MiB in " + RescueJob.FormatTime(sw.Elapsed) +
                        " (" + (count / 1048576.0 / secs).ToString("0.0") + " MiB/s).");
                }
            }
        }

        /// <summary>A write to the browser that takes no data for a minute is dropped, so the browser can resume.</summary>
        private static async Task WithStallLimitAsync(Task write, string name, string remote, long pos, long length)
        {
            if (await Task.WhenAny(write, Task.Delay(DownloadStallLimit)) == write)
            {
                await write;
                return;
            }
            var observed = write.ContinueWith(t => { var e = t.Exception; });
            throw new DownloadInterruptedException("download of " + name + " by " + remote + " stalled at " + (pos * 100 / Math.Max(1, length)) +
                                                   "%: no data taken for " + (int)DownloadStallLimit.TotalSeconds + " s. Connection closed; resume it in the browser.");
        }

        /// <summary>Waits until the running copy has tried every sector in [pos, pos+n). False if the copy stops first.</summary>
        private static async Task<bool> WaitForSectorsAsync(string name, SectorStateMap map, long pos, int n)
        {
            int sectorBytes = LiveImages.SectorBytes(name);
            long first = pos / sectorBytes, last = Math.Min(map.TotalSectors - 1, (pos + n - 1) / sectorBytes);
            for (long sector = first; sector <= last; sector++)
            {
                Func<long, bool> hold;
                while (map.Get(sector) == SectorState.Untried || ((hold = map.Hold) != null && hold(sector)))
                {
                    if (LiveImages.Get(name) != map) return false;
                    await Task.Delay(500);
                }
            }
            return true;
        }

        private static bool ParseRange(string header, long length, out long start, out long end)
        {
            start = 0;
            end = length - 1;
            header = header.Trim();
            if (!header.StartsWith("bytes=", StringComparison.Ordinal) || header.IndexOf(',') >= 0) return false;
            string spec = header.Substring(6);
            int dash = spec.IndexOf('-');
            if (dash < 0) return false;
            string a = spec.Substring(0, dash).Trim(), b = spec.Substring(dash + 1).Trim();
            long v;
            if (a.Length == 0)
            {
                if (!long.TryParse(b, out v) || v <= 0) return false;
                start = Math.Max(0, length - v);
                return true;
            }
            if (!long.TryParse(a, out start) || start >= length) return false;
            if (b.Length > 0)
            {
                if (!long.TryParse(b, out v) || v < start) return false;
                end = Math.Min(v, length - 1);
            }
            return true;
        }

        /// <summary>Deletes NAME (or FOLDER/NAME) and its companion files. Null when done, or why not.</summary>
        private string Delete(string rel, string remote)
        {
            string root = Destination;
            string probe = Inside(root, rel + ".x");
            if (probe == null) return "Invalid name.";
            string dir = Path.GetDirectoryName(probe);
            string name = Path.GetFileName(rel);
            if (LiveImages.Get(name + ".iso") != null || LiveImages.Get(name + ".bin") != null)
                return name + " is being copied right now. Pause the copy first (Pause / cancel).";
            int deleted = 0;
            foreach (var ext in Companions)
            {
                string f = Path.Combine(dir, name + ext);
                if (File.Exists(f)) { File.Delete(f); deleted++; }
            }
            // An audio CD's own folder goes too once it is empty.
            if (!string.Equals(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar)) &&
                Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                try { Directory.Delete(dir); } catch (Exception) { }
            }
            Log(remote + " deleted " + rel + " (" + deleted + " file(s)) from " + root + ".");
            return null;
        }

        // ------------------------------------------------------------ Blu-ray keys

        private async Task<string> ReceiveKeyFileAsync(Request req, Stream input, string name)
        {
            name = Path.GetFileName(name ?? "");
            if (name.Length == 0) return "No file name.";
            if (req.ContentLength < 0) return name + ": the browser did not send the file size.";
            if (req.ContentLength > MaxKeyUpload) return name + ": too large.";
            string folder = BluRaySession.KeysFolder(_folder);
            Directory.CreateDirectory(folder);
            string temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".upload");
            try
            {
                long have;
                using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write))
                {
                    int first = (int)Math.Min(req.BodyStart.Length, req.ContentLength);
                    await fs.WriteAsync(req.BodyStart, 0, first);
                    have = first;
                    var buf = new byte[1 << 16];
                    while (have < req.ContentLength)
                    {
                        int r = await input.ReadAsync(buf, 0, (int)Math.Min(buf.Length, req.ContentLength - have));
                        if (r <= 0) break;
                        await fs.WriteAsync(buf, 0, r);
                        have += r;
                    }
                }
                if (have != req.ContentLength) return name + ": upload interrupted (" + have + " of " + req.ContentLength + " bytes).";
                string msg = KeyStore.Install(folder, name, temp);
                Log(req.Remote + ": " + msg);
                return msg;
            }
            catch (Exception ex)
            {
                return name + ": " + ex.Message;
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { }
            }
        }

        // ------------------------------------------------------------ pages

        private string MainPage()
        {
            var b = new StringBuilder();
            var cfg = _app.LoadConfig();
            bool busy = _app.Busy, running = _app.Running;
            var drives = _app.Drives;
            bool haveDrive = drives.Count > 0;

            // Drive
            b.Append("<form method=\"post\" action=\"/action\" class=\"row\"><input type=\"hidden\" name=\"do\" value=\"drive\">");
            b.Append("<label>Drive <select name=\"id\" onchange=\"this.form.requestSubmit()\"").Append(busy ? " disabled" : "").Append('>');
            if (!haveDrive) b.Append("<option>(no optical drive found)</option>");
            foreach (var d in drives)
                b.Append("<option value=\"").Append(Enc(d.Id)).Append('"')
                 .Append(string.Equals(d.Id, _app.SelectedId, StringComparison.OrdinalIgnoreCase) ? " selected" : "")
                 .Append('>').Append(Enc(d.ToString())).Append("</option>");
            b.Append("</select></label></form>");
            b.Append("<form method=\"post\" action=\"/action\" class=\"row\"><button name=\"do\" value=\"refresh\"").Append(busy ? " disabled" : "")
             .Append(" data-wait=\"Looking for drives...\">Refresh</button></form>");
            b.Append("<div class=\"dim\">Copies go to <b>").Append(Enc(CopyStore.Resolve(cfg.OutputFolder))).Append("</b> &middot; <a href=\"/settings\">change</a></div>");

            // Buttons
            Func<string, string, bool, string> button = (action, label, enabled) =>
                "<button name=\"do\" value=\"" + action + "\"" + (enabled ? "" : " disabled") + " data-wait=\"" + Enc(label) + "...\">" + Enc(label) + "</button>";
            b.Append("<form method=\"post\" action=\"/action\" class=\"controls\">");
            b.Append(button("detect", "Detect disc", !busy && haveDrive));
            b.Append(button("copy", "Copy / resume", !busy && haveDrive));
            b.Append(button("cancel", "Pause / cancel", running));
            b.Append(button("retry", "Retry failed", !busy && haveDrive && Interlocked.Read(ref _app.FailedSectors) > 0));
            b.Append(button("scan", "Scan disc", !busy && haveDrive));
            b.Append(button("eject", "Eject", !busy && haveDrive));
            b.Append("<a class=\"btn\" href=\"/settings\">Settings</a>");
            b.Append("</form>");

            // Disc, progress, status
            string disc = _app.DiscText;
            b.Append("<h2>Disc</h2><div class=\"box\">").Append(disc.Length > 0 ? Enc(disc) : "<span class=\"dim\">Choose <b>Detect disc</b>.</span>").Append("</div>");
            double fraction = _app.Fraction;
            string progress = _app.ProgressText;
            if (fraction >= 0 || progress.Length > 0)
            {
                b.Append("<h2>Progress</h2>");
                if (fraction >= 0)
                    b.Append("<progress max=\"1000\" value=\"").Append((int)(fraction * 1000)).Append("\"></progress> <b>")
                     .Append((fraction * 100).ToString("0.0")).Append("%</b>");
                if (progress.Length > 0) b.Append("<div class=\"box\">").Append(Enc(progress)).Append("</div>");
            }
            b.Append("<p class=\"").Append(busy ? "busy" : "status").Append("\">").Append(Enc(_app.Status)).Append("</p>");

            // Copies
            string root = CopyStore.Resolve(cfg.OutputFolder);
            b.Append("<h2>Copies in ").Append(Enc(root)).Append("</h2>");
            List<Image> images;
            try { images = Images(root); }
            catch (Exception ex) { images = new List<Image>(); b.Append("<p class=\"err\">").Append(Enc(ex.Message)).Append("</p>"); }
            if (images.Count == 0)
            {
                b.Append("<p class=\"dim\">None yet. Insert a disc and choose <b>Copy / resume</b>.</p>");
            }
            else
            {
                b.Append("<table><tr><th>Disc</th><th>Size</th><th>State</th><th>Download</th><th></th></tr>");
                foreach (var img in images) b.Append(ImageRow(img));
                b.Append("</table>");
                b.Append("<p class=\"dim\">Downloads can be resumed in the browser if the network drops. The link of a copy in progress " +
                         "follows the copy: the download waits for the sectors still being read. Unreadable sectors are zeros in the image and " +
                         "listed in the map.</p>");
            }

            b.Append(KeysSection());

            // Log
            var lines = _app.LogTail();
            b.Append("<details id=\"log\"><summary>Log (last ").Append(lines.Count).Append(" lines)</summary><pre id=\"logpre\">");
            foreach (var l in lines) b.Append(Enc(l)).Append('\n');
            b.Append("</pre></details>");
            var logs = new List<string>(Directory.GetFiles(_folder, "*.log"));
            logs.Sort(StringComparer.OrdinalIgnoreCase);
            logs.Reverse();
            if (logs.Count > 0)
            {
                b.Append("<details id=\"logfiles\"><summary>Log files (").Append(logs.Count).Append(")</summary><ul>");
                for (int i = 0; i < logs.Count && i < 30; i++)
                {
                    string n = Path.GetFileName(logs[i]);
                    b.Append("<li><a href=\"/files/").Append(Uri.EscapeDataString(n)).Append("\">").Append(Enc(n)).Append("</a></li>");
                }
                b.Append("</ul></details>");
            }
            b.Append("<p class=\"dim\">").Append(Enc(cfg.Describe())).Append("</p>");
            return Shell(b.ToString(), true);
        }

        private string ImageRow(Image img)
        {
            var live = LiveImages.Get(img.File);
            string sha = ReadSha(Path.Combine(img.Dir, img.Name + ".sha256"));
            string state;
            if (live != null)
            {
                long failed = live.Count(SectorState.Bad) + live.Count(SectorState.Pending);
                state = "<b class=\"busy\">Copying now</b> - " + live.Percent(live.Count(SectorState.Ok)) + " read" +
                        (failed > 0 ? ", " + failed.ToString("N0") + " failed" : "");
            }
            else
            {
                string summary = ReadMapSummary(Path.Combine(img.Dir, img.Name + ".map"));
                state = sha != null ? "<b class=\"ok\">Complete</b>" : "<b>Incomplete</b> (resume the copy)";
                if (summary != null) state += "<br><span class=\"dim\">" + Enc(summary) + "</span>";
            }
            if (sha != null) state += "<br><span class=\"dim\">SHA-256 " + Enc(sha) + "</span>";

            string prefix = img.Rel.Substring(0, img.Rel.Length - img.File.Length); // "" or "FOLDER/"
            Func<string, string> href = file => "/files/" + string.Join("/", (prefix + file).Split('/').Select(Uri.EscapeDataString));
            bool rawCd = img.File.EndsWith(".bin", StringComparison.OrdinalIgnoreCase);
            var links = new StringBuilder();
            links.Append("<a data-dl=\"1\" href=\"").Append(href(img.File)).Append("\">").Append(rawCd ? "BIN" : "ISO").Append("</a>");
            Action<string, string> link = (ext, label) =>
            {
                if (File.Exists(Path.Combine(img.Dir, img.Name + ext)))
                    links.Append(" &middot; <a href=\"").Append(href(img.Name + ext)).Append("\">").Append(label).Append("</a>");
            };
            link(".cue", "cue");
            link(".map", "map");
            link(".sha256", "sha256");
            link(ImageHashes.Extension, "hashes");

            string relName = prefix + img.Name;
            string delete = live != null ? "" :
                "<form method=\"post\" action=\"/delete\" data-wait=\"Deleting...\" onsubmit=\"return confirm(this.dataset.q)\" data-q=\"" +
                Enc("Delete " + relName + " from the server? Download it first.") + "\"><input type=\"hidden\" name=\"name\" value=\"" + Enc(relName) +
                "\"><button>Delete</button></form>";

            return "<tr><td><b>" + Enc(relName) + "</b></td><td>" + (img.Size / 1073741824.0).ToString("0.00") + " GiB</td><td>" + state +
                   "</td><td>" + links + "</td><td>" + delete + "</td></tr>";
        }

        private static string ReadSha(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                string text = File.ReadAllText(path).Trim();
                int sp = text.IndexOf(' ');
                return sp > 0 ? text.Substring(0, sp) : text;
            }
            catch (Exception) { return null; }
        }

        /// <summary>The "# summary:" header line of a map, without parsing the whole map.</summary>
        private static string ReadMapSummary(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using (var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
                {
                    for (int i = 0; i < 15; i++)
                    {
                        string line = reader.ReadLine();
                        if (line == null) break;
                        if (line.StartsWith("# summary:", StringComparison.Ordinal)) return line.Substring(10).Trim();
                    }
                }
            }
            catch (Exception) { }
            return null;
        }

        private string KeysSection()
        {
            string folder = BluRaySession.KeysFolder(_folder);
            var files = KeyStore.List(folder);
            var sb = new StringBuilder();
            sb.Append("<details id=\"keys\"><summary>Blu-ray keys (").Append(files.Count).Append(" file(s))</summary>");
            sb.Append("<p class=\"dim\">Blu-ray discs are decrypted while copying with keys you provide: <b>KEYDB.cfg</b> " +
                      "(and/or ProcessingDeviceKeysSimple.txt, HostKeyCertificate.txt) for AACS, and for BD+ the player files of " +
                      "libbdplus (the <b>vm0</b> folder) or cached conversion tables (convtab/*.bin). A .zip is unpacked keeping vm0/ and convtab/. " +
                      "xISOBurn ships no keys. Folder on the server: ").Append(Enc(folder)).Append("</p>");
            if (files.Count > 0)
            {
                sb.Append("<table><tr><th>File</th><th>Size</th></tr>");
                foreach (var f in files)
                    sb.Append("<tr><td>").Append(Enc(f.Key)).Append("</td><td>").Append(f.Value.ToString("N0")).Append(" bytes</td></tr>");
                sb.Append("</table>");
            }
            sb.Append("<p><input type=\"file\" id=\"keyfiles\" multiple onchange=\"window.xbBusy=true\"> <button type=\"button\" onclick=\"uploadKeys()\">Upload</button> " +
                      "<span id=\"keymsg\"></span></p>");
            if (files.Count > 0)
                sb.Append("<form method=\"post\" action=\"/keys-delete\" onsubmit=\"return confirm('Delete every Blu-ray key file from the server?')\">" +
                          "<button type=\"submit\">Delete all keys</button></form>");
            sb.Append("<script>async function uploadKeys(){window.xbBusy=true;var fs=document.getElementById('keyfiles').files;" +
                      "var m=document.getElementById('keymsg');var out=[];for(var i=0;i<fs.length;i++){m.textContent='Uploading '+fs[i].name+'...';" +
                      "try{var r=await fetch('/keys/'+encodeURIComponent(fs[i].name),{method:'PUT',body:fs[i]});out.push(await r.text());}" +
                      "catch(e){out.push(fs[i].name+': '+e);}}alert(out.join('\\n'));location.reload();}</script>");
            sb.Append("</details>");
            return sb.ToString();
        }

        private static string LoginPage(string error)
        {
            return Shell("<h2>PIN</h2><p>Type the PIN of this xISOBurn server. It is printed when the server starts " +
                         "(<code>journalctl -u xisoburn-web</code> for the service) and kept in <code>web.json</code> in its data folder.</p>" +
                         (error != null ? "<p class=\"err\">" + Enc(error) + "</p>" : "") +
                         "<form method=\"post\" action=\"/login\" data-wait=\"Checking the PIN...\"><input name=\"pin\" type=\"password\" inputmode=\"numeric\" " +
                         "autocomplete=\"off\" autofocus size=\"8\"> <button>Enter</button></form>", false);
        }

        /// <summary>The settings form. 'typed' (after a rejected save) refills the fields with what was sent.</summary>
        private static string SettingsPage(CopyConfig cfg, WebConfig web, string error, IDictionary<string, string> typed)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            Func<string, string, string> val = (key, saved) =>
            {
                string v;
                return typed != null ? (typed.TryGetValue(key, out v) ? v : "") : saved;
            };
            Func<string, bool, string> check = (key, saved) =>
            {
                bool on = typed != null ? val(key, "") == "true" : saved;
                return "<label><input type=\"checkbox\" name=\"" + key + "\" value=\"true\"" + (on ? " checked" : "") + "> ";
            };
            Func<string, string, string[][], string> select = (key, current, options) =>
            {
                var s = new StringBuilder("<select name=\"" + key + "\">");
                bool found = false;
                foreach (var o in options)
                {
                    bool sel = o[0] == current;
                    found |= sel;
                    s.Append("<option value=\"").Append(o[0]).Append('"').Append(sel ? " selected" : "").Append('>').Append(Enc(o[1])).Append("</option>");
                }
                if (!found) s.Append("<option value=\"").Append(Enc(current)).Append("\" selected>").Append(Enc(current)).Append(" (from config.json)</option>");
                return s.Append("</select>").ToString();
            };
            Func<string, string, string, string> text = (key, saved, attrs) =>
                "<input name=\"" + key + "\" value=\"" + Enc(val(key, saved)) + "\" " + attrs + ">";

            var b = new StringBuilder();
            b.Append("<h2>Settings</h2>");
            if (error != null) b.Append("<p class=\"err\">").Append(Enc(error)).Append("</p>");
            b.Append("<form method=\"post\" action=\"/settings\" class=\"settings\" data-wait=\"Saving the settings...\">");

            b.Append("<h3>Copy</h3>");
            b.Append("<p>Destination folder on the server (empty = ").Append(Enc(CopyStore.DefaultFolder)).Append(")<br>")
             .Append(text("OutputFolder", cfg.OutputFolder, "size=\"50\" placeholder=\"" + Enc(OperatingSystem.IsWindows() ? "D:\\ISOs" : "/srv/isos") + "\"")).Append("</p>");
            b.Append("<p>File name (empty = the disc's volume label, or Artist - Album for an audio CD)<br>").Append(text("OutputName", cfg.OutputName, "size=\"30\"")).Append("</p>");
            b.Append("<p>").Append(check("WriteImage", cfg.WriteImage)).Append("Write the image (off = only test the drive and build the map)</label></p>");
            b.Append("<p>").Append(check("DecryptCss", cfg.DecryptCss)).Append("Decrypt CSS (DVD-Video) and CPPM (DVD-Audio) while copying</label></p>");
            b.Append("<p>").Append(check("DecryptBluray", cfg.DecryptBluray)).Append("Decrypt Blu-ray (AACS, BD+) while copying, with the key files</label></p>");
            b.Append("<p>").Append(check("MarkBlurayDecrypted", cfg.MarkBlurayDecrypted)).Append("Blu-ray: mark the image as decrypted (VLC and Kodi open it without keys)</label></p>");
            b.Append("<p>").Append(check("CdLookupOnline", cfg.CdLookupOnline)).Append("Audio CDs: look up the album and track names on MusicBrainz (internet) when the disc has no CD-TEXT</label></p>");
            b.Append("<p>").Append(check("EjectWhenDone", cfg.EjectWhenDone)).Append("Eject the disc when the copy is complete (not when sectors are left unreadable)</label></p>");
            // NotifyWhenDone is the window's notification: keep its value as it is.
            b.Append("<input type=\"hidden\" name=\"NotifyWhenDone\" value=\"").Append(cfg.NotifyWhenDone ? "true" : "false").Append("\">");

            b.Append("<h3>Reading</h3>");
            b.Append("<p>Sectors per read<br>").Append(select("SectorsPerRead", val("SectorsPerRead", cfg.SectorsPerRead.ToString(inv)), new[]
            {
                new[] { "16", "16 (32 KiB)" }, new[] { "32", "32 (64 KiB, default)" }, new[] { "48", "48 (96 KiB)" }, new[] { "64", "64 (128 KiB)" },
            })).Append("</p>");
            b.Append("<p>Timeout per command (seconds, 5-120)<br>")
             .Append(text("TimeoutSeconds", cfg.TimeoutSeconds.ToString(inv), "type=\"number\" min=\"5\" max=\"120\"")).Append("</p>");
            b.Append("<p>").Append(check("SkipOnErrors", cfg.SkipOnErrors)).Append("Skip ahead over areas with many errors (filled in later)</label></p>");
            b.Append("<p>Retry passes over bad sectors (0-100)<br>")
             .Append(text("RetryPasses", cfg.RetryPasses.ToString(inv), "type=\"number\" min=\"0\" max=\"100\"")).Append("</p>");
            b.Append("<p>Drive speed for retries<br>").Append(select("RetryReadSpeedKBps", val("RetryReadSpeedKBps", cfg.RetryReadSpeedKBps.ToString(inv)), new[]
            {
                new[] { "0", "Do not change" }, new[] { "1385", "DVD 1x (1385 kB/s, default)" }, new[] { "2770", "DVD 2x (2770 kB/s)" },
                new[] { "5540", "DVD 4x (5540 kB/s)" }, new[] { "4495", "BD 1x (4495 kB/s)" }, new[] { "8990", "BD 2x (8990 kB/s)" },
            })).Append("</p>");
            b.Append("<p>Drive's own retries per failing read (experimental)<br>").Append(select("DriveReadRetryCount", val("DriveReadRetryCount", cfg.DriveReadRetryCount.ToString(inv)), new[]
            {
                new[] { "-1", "Do not change (default)" }, new[] { "0", "0 (fastest failures)" }, new[] { "1", "1" }, new[] { "4", "4" }, new[] { "8", "8" },
            })).Append("</p>");

            b.Append("<h3>Range (for tests)</h3>");
            b.Append("<p>First sector<br>").Append(text("StartSector", cfg.StartSector.ToString(inv), "type=\"number\" min=\"0\"")).Append("</p>");
            b.Append("<p>Sectors (0 = to the end)<br>").Append(text("SectorLimit", cfg.SectorLimit.ToString(inv), "type=\"number\" min=\"0\"")).Append("</p>");

            b.Append("<h3>Web page</h3>");
            b.Append("<p>Port (1024-65535; a new port applies after the server restarts)<br>")
             .Append(text("WebPort", web.Port.ToString(inv), "type=\"number\" min=\"1024\" max=\"65535\"")).Append("</p>");
            b.Append("<p>").Append(check("WebPinRequired", web.PinRequired)).Append("Ask for the PIN</label></p>");
            b.Append("<p>PIN (4 to 8 digits)<br>").Append(text("WebPin", web.Pin, "inputmode=\"numeric\" size=\"8\" autocomplete=\"off\"")).Append("</p>");

            b.Append("<p><button>Save</button> &nbsp; <a href=\"/\">Cancel</a></p>");
            b.Append("<p class=\"dim\">Changes apply from the next run. If you change the PIN, the page asks for the new one.</p>");
            b.Append("</form>");
            return Shell(b.ToString(), false);
        }

        // The page reloads every 5 s. Across reloads it keeps which <details> are open, the scroll position
        // and the log's scroll (sessionStorage), and it skips a reload while text is selected or a form,
        // an upload or a download is on its way.
        private const string RefreshScript =
            "<script>(function(){" +
            "var S=window.sessionStorage;" +
            "document.querySelectorAll('details[id]').forEach(function(d){" +
            "if(S.getItem('open_'+d.id)==='1')d.open=true;" +
            "d.addEventListener('toggle',function(){S.setItem('open_'+d.id,d.open?'1':'0')});});" +
            "var y=S.getItem('scrollY');if(y!==null)window.scrollTo(0,parseInt(y,10));" +
            "var lp=document.getElementById('logpre');if(lp){var ly=S.getItem('logY');lp.scrollTop=ly===null||S.getItem('logEnd')==='1'?lp.scrollHeight:parseInt(ly,10);}" +
            "function tick(){" +
            "if(window.xbBusy){setTimeout(tick,5000);return;}" +
            "var sel=window.getSelection?String(window.getSelection()):'';" +
            "if(sel.length>0){setTimeout(tick,5000);return;}" +
            "if(lp){S.setItem('logY',String(lp.scrollTop));S.setItem('logEnd',lp.scrollTop+lp.clientHeight>=lp.scrollHeight-4?'1':'0');}" +
            "S.setItem('scrollY',String(window.scrollY));location.reload();}" +
            "setTimeout(tick,5000);})();</script>";

        // A full-screen "working" overlay while a form is sent, and the ISO link handling: a download does
        // not replace the page, so the reload is paused until the server says (cookie xbdl) it started.
        private const string BusyOverlay =
            "<div id=\"busy\" role=\"status\" aria-live=\"polite\"><div class=\"spin\"></div><div id=\"busytext\"></div></div>" +
            "<script>(function(){" +
            "var o=document.getElementById('busy'),t=document.getElementById('busytext'),n=0;" +
            "function hide(){n++;o.className='';o.onclick=null;window.xbBusy=false;}" +
            "function show(text,wait){var my=++n;t.textContent=text;o.className='on';window.xbBusy=true;" +
            "setTimeout(function(){if(my!==n)return;" +
            "t.textContent='No answer from the server. Is xisoburn-web still running? Click to close.';" +
            "o.onclick=hide;},wait);return my;}" +
            "document.addEventListener('submit',function(e){" +
            "if(e.defaultPrevented)return;" +
            "var b=e.submitter||e.target.querySelector('button');" +
            "show((b&&b.getAttribute('data-wait'))||e.target.getAttribute('data-wait')||'Sending...',30000);});" +
            "document.addEventListener('click',function(e){" +
            "var a=e.target.closest?e.target.closest('a[data-dl]'):null;" +
            "if(!a||e.button!==0||e.ctrlKey||e.metaKey||e.shiftKey||e.altKey)return;" +
            "e.preventDefault();" +
            "var k=Date.now().toString(36)+Math.random().toString(36).slice(2,8);" +
            "var my=show('Starting the download...',60000),iv=setInterval(function(){" +
            "if(my!==n){clearInterval(iv);return;}" +
            "if(document.cookie.indexOf('xbdl='+k)>=0){clearInterval(iv);hide();}},250);" +
            "location.href=a.href+(a.href.indexOf('?')<0?'?':'&')+'dl='+k;});" +
            "window.addEventListener('pageshow',hide);" +
            "})();</script>";

        private const string FaviconSvg =
            "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 32 32\"><circle cx=\"16\" cy=\"16\" r=\"15\" fill=\"#2e7d32\"/>" +
            "<circle cx=\"16\" cy=\"16\" r=\"10\" fill=\"#4cc417\"/><circle cx=\"16\" cy=\"16\" r=\"3\" fill=\"#0b0b0b\"/></svg>";

        private static string Shell(string body, bool autoRefresh)
        {
            string host = Enc(Dns.GetHostName());
            return "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
                   "<title>xISOBurn - " + host + "</title><link rel=\"icon\" type=\"image/svg+xml\" href=\"/favicon.svg\"><style>" +
                   "body{background:#0b0b0b;color:#e8e8e8;font:15px Segoe UI,system-ui,sans-serif;margin:24px;max-width:1100px}" +
                   "@media(max-width:600px){body{margin:12px}}" +
                   "h1{color:#4cc417;margin:0}h2{font-size:17px;color:#9fe07a;margin:22px 0 8px}h3{font-size:15px;color:#9fe07a;margin:16px 0 4px}" +
                   "a{color:#4cc417}.box{background:#161616;border:1px solid #2e7d32;padding:10px;white-space:pre-wrap;margin-bottom:6px;overflow-wrap:anywhere}" +
                   "pre{background:#161616;border:1px solid #333;padding:10px;white-space:pre-wrap;font:12px Consolas,monospace;max-height:420px;overflow:auto}" +
                   "table{border-collapse:collapse;width:100%}td,th{border-bottom:1px solid #2a2a2a;padding:8px;text-align:left;vertical-align:top;overflow-wrap:anywhere}" +
                   "th{color:#9fe07a;font-weight:600}.dim{color:#9a9a9a;font-size:13px}.ok{color:#4cc417}.busy{color:#f0c040}.err{color:#ff6b6b}" +
                   "button,.btn{background:#2e7d32;color:#fff;border:0;padding:6px 12px;border-radius:3px;cursor:pointer;font-size:15px;text-decoration:none;display:inline-block}" +
                   "button[disabled]{background:#333;color:#777;cursor:default}.controls{margin:12px 0}.controls button,.controls .btn{margin:0 6px 6px 0}" +
                   ".row{display:inline-block;margin:0 8px 8px 0}select{padding:6px;font-size:15px;max-width:100%}input{padding:6px;font-size:16px;max-width:100%}" +
                   "progress{width:70%;height:18px;vertical-align:middle}.status{margin:10px 0}p.busy{margin:10px 0}details{margin-top:18px}.settings p{margin:6px 0}" +
                   "#busy{position:fixed;top:0;left:0;right:0;bottom:0;background:rgba(0,0,0,.65);display:none;z-index:10;" +
                   "flex-direction:column;align-items:center;justify-content:center;font-size:17px;color:#e8e8e8;cursor:wait}" +
                   "#busy.on{display:flex}.spin{width:48px;height:48px;margin-bottom:16px;border:5px solid #2e7d32;" +
                   "border-top-color:#4cc417;border-radius:50%;animation:spin .8s linear infinite}" +
                   "@keyframes spin{to{transform:rotate(360deg)}}" +
                   "</style></head><body><h1>xISOBurn</h1><div class=\"dim\">Served by " + host +
                   (autoRefresh ? " &middot; updates every 5 s" : "") + "</div>" + body +
                   BusyOverlay +
                   (autoRefresh ? RefreshScript : "") +
                   "</body></html>";
        }

        private static bool IsToken(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length > 32) return false;
            foreach (char c in s)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))) return false;
            return true;
        }

        private static string Enc(string s) { return WebUtility.HtmlEncode(s ?? ""); }

        // ------------------------------------------------------------ HTTP plumbing

        private static async Task<Request> ReadRequestAsync(Stream input)
        {
            var buf = new byte[MaxHeaderBytes];
            int n = 0, headEnd = -1;
            while (n < buf.Length)
            {
                int r = await input.ReadAsync(buf, n, buf.Length - n);
                if (r <= 0) break;
                n += r;
                headEnd = IndexOf(buf, n, "\r\n\r\n");
                if (headEnd >= 0) break;
            }
            if (headEnd < 0) return null;

            var req = new Request();
            string[] lines = Encoding.ASCII.GetString(buf, 0, headEnd).Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] first = lines[0].Split(' ');
            if (first.Length < 2) return null;
            req.Method = first[0].ToUpperInvariant();
            string target = first[1];
            int q = target.IndexOf('?');
            req.Path = q >= 0 ? target.Substring(0, q) : target;
            if (q >= 0) ParseForm(target.Substring(q + 1), req.Query);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0) req.Headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
            }

            string cl = req.Header("Content-Length");
            long longLength;
            if (cl != null && long.TryParse(cl, out longLength)) req.ContentLength = longLength;
            if (req.Method == "PUT")
            {
                req.BodyStart = new byte[n - (headEnd + 4)];
                Buffer.BlockCopy(buf, headEnd + 4, req.BodyStart, 0, req.BodyStart.Length);
                return req;
            }
            if (req.ContentLength > 0 && req.ContentLength <= MaxBodyBytes)
            {
                int length = (int)req.ContentLength;
                var body = new byte[length];
                int have = Math.Min(length, n - (headEnd + 4));
                Buffer.BlockCopy(buf, headEnd + 4, body, 0, have);
                while (have < length)
                {
                    int r = await input.ReadAsync(body, have, length - have);
                    if (r <= 0) break;
                    have += r;
                }
                ParseForm(Encoding.UTF8.GetString(body, 0, have), req.Form);
            }
            return req;
        }

        private static void ParseForm(string text, Dictionary<string, string> into)
        {
            foreach (var pair in text.Split('&'))
            {
                if (pair.Length == 0) continue;
                int eq = pair.IndexOf('=');
                string k = eq >= 0 ? pair.Substring(0, eq) : pair;
                string v = eq >= 0 ? pair.Substring(eq + 1) : "";
                try { into[Uri.UnescapeDataString(k.Replace('+', ' '))] = Uri.UnescapeDataString(v.Replace('+', ' ')); }
                catch (Exception) { }
            }
        }

        private static int IndexOf(byte[] b, int length, string ascii)
        {
            for (int i = 0; i + ascii.Length <= length; i++)
            {
                bool match = true;
                for (int j = 0; j < ascii.Length && match; j++) match = b[i + j] == ascii[j];
                if (match) return i;
            }
            return -1;
        }

        private static Task HtmlAsync(Stream output, string html, bool headOnly)
        {
            return RespondAsync(output, 200, "OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html), headOnly);
        }

        private static Task RedirectAsync(Stream output, string location, string extraHeaders)
        {
            return RespondAsync(output, 303, "See Other", "text/plain", new byte[0], false, "Location: " + location + "\r\n" + extraHeaders);
        }

        private static async Task RespondAsync(Stream output, int status, string reason, string contentType, byte[] body, bool headOnly, string extraHeaders = "")
        {
            string head = "HTTP/1.1 " + status + " " + reason + "\r\n" +
                          "Content-Type: " + contentType + "\r\n" +
                          "Content-Length: " + body.Length + "\r\n" +
                          extraHeaders +
                          (extraHeaders.Contains("Cache-Control") ? "" : "Cache-Control: no-store\r\n") +
                          "X-Content-Type-Options: nosniff\r\n" +
                          "Connection: close\r\n\r\n";
            var h = Encoding.ASCII.GetBytes(head);
            await output.WriteAsync(h, 0, h.Length);
            if (!headOnly && body.Length > 0) await output.WriteAsync(body, 0, body.Length);
            await output.FlushAsync();
        }
    }
}
