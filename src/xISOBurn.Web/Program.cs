using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace xISOBurn.Web
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            string version = ver != null ? ver.ToString(3) : "";
            string folder = Core.AppPaths.DataFolder;
            int? port = null;
            string bind = null, pin = null;
            bool noPin = false;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                Func<string> next = () => i + 1 < args.Length ? args[++i] : null;
                switch (a)
                {
                    case "--version": case "-v":
                        // The runtime is inside the executable: show which one, for security updates.
                        Console.WriteLine("xISOBurn " + version + " (web), " + RuntimeInformation.FrameworkDescription);
                        return 0;
                    case "--help": case "-h":
                        Usage(version, folder);
                        return 0;
                    case "--port":
                        int p;
                        if (!int.TryParse(next(), out p) || p < 1024 || p > 65535) { Console.Error.WriteLine("--port takes a number from 1024 to 65535."); return 2; }
                        port = p;
                        break;
                    case "--bind":
                        bind = next();
                        System.Net.IPAddress ignored;
                        if (bind == null || (bind.Length > 0 && !System.Net.IPAddress.TryParse(bind, out ignored))) { Console.Error.WriteLine("--bind takes an IP address (127.0.0.1 = this machine only)."); return 2; }
                        break;
                    case "--pin":
                        pin = next();
                        if (!WebConfig.ValidPin(pin)) { Console.Error.WriteLine("--pin takes 4 to 8 digits."); return 2; }
                        break;
                    case "--no-pin":
                        noPin = true;
                        break;
                    case "--data":
                        folder = next();
                        if (string.IsNullOrEmpty(folder)) { Console.Error.WriteLine("--data takes a folder."); return 2; }
                        folder = Path.GetFullPath(folder);
                        break;
                    default:
                        Console.Error.WriteLine("Unknown option " + a + ". See --help.");
                        return 2;
                }
            }

            Directory.CreateDirectory(folder);
            string webMsg;
            var web = WebConfig.Load(folder, out webMsg);
            // Options given on the command line are kept in web.json for the next start.
            if (port.HasValue) web.Port = port.Value;
            if (bind != null) web.Bind = bind;
            if (pin != null) { web.Pin = pin; web.PinRequired = true; }
            if (noPin) web.PinRequired = false;
            if (port.HasValue || bind != null || pin != null || noPin) web.Save(folder);

            using (var app = new CopyService(folder))
            {
                app.Log.Info("xISOBurn " + version + " web server (" + (OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : "this OS") +
                             ", " + RuntimeInformation.FrameworkDescription + ") started. Data folder: " + folder);
                if (webMsg != null) app.Log.Info(webMsg);
                string cfgMsg;
                app.Log.Info(Core.CopyConfig.Load(folder, out cfgMsg).Describe());

                var server = new WebServer(app, web);
                try
                {
                    server.Start();
                }
                catch (Exception ex)
                {
                    app.Log.Info("Could not listen on port " + web.Port + ": " + ex.Message +
                                 " (another program on that port? choose another one with --port).");
                    return 1;
                }
                foreach (var url in WebServer.Urls(web)) app.Log.Info("Open " + url);
                app.Log.Info(web.PinRequired ? "PIN: " + web.Pin + " (change it on the Settings page, or with --pin)"
                                             : "No PIN: anyone on the network can use the page.");

                // Stop cleanly on Ctrl+C or a service stop (SIGTERM): pause a running copy so its map is saved.
                var stop = new ManualResetEventSlim(false);
                Console.CancelKeyPress += (s, e) => { e.Cancel = true; stop.Set(); };
                using (PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Set(); }))
                {
                    stop.Wait();
                }
                app.Log.Info("Stopping...");
                server.Dispose();
                Task.Run(app.ShutdownAsync).Wait();
                app.Log.Info("Stopped.");
            }
            return 0;
        }

        private static void Usage(string version, string folder)
        {
            Console.WriteLine("xISOBurn " + version + " web server: copies CDs, DVDs and Blu-ray discs to images, sector by sector,");
            Console.WriteLine("with damaged-disc rescue, controlled from a browser on the local network.");
            Console.WriteLine();
            Console.WriteLine("Options (kept in web.json for the next start):");
            Console.WriteLine("  --port N       port of the web page (default " + WebConfig.DefaultPort + ")");
            Console.WriteLine("  --bind ADDR    listen on this address only (127.0.0.1 = this machine; \"\" = every interface)");
            Console.WriteLine("  --pin NNNN     PIN of the page (4 to 8 digits; a random one is made the first time)");
            Console.WriteLine("  --no-pin       no PIN: anyone on the network can use the page");
            Console.WriteLine("  --data DIR     data folder (settings, logs, Blu-ray keys); default " + folder);
            Console.WriteLine();
            Console.WriteLine("Linux: the user needs access to the drive (the cdrom group on Ubuntu: sudo usermod -aG cdrom $USER).");
        }
    }
}
