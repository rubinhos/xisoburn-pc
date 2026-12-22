using System;
using System.Reflection;
using Terminal.Gui.App;

namespace xISOBurn
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            string version = ver != null ? ver.ToString(3) : "";
            foreach (var a in args)
            {
                if (a == "--version" || a == "-v")
                {
                    // The runtime is inside the executable: show which one, for security updates.
                    Console.WriteLine("xISOBurn " + version + " (terminal), " + System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);
                    return 0;
                }
                Console.WriteLine("xISOBurn " + version + ": copies CDs, DVDs and Blu-ray discs to ISO images, sector by sector, with damaged-disc rescue.");
                Console.WriteLine();
                Console.WriteLine("Run it with no arguments in a terminal (over SSH too; inside tmux for long copies).");
                Console.WriteLine("Linux: your user needs access to the drive (the cdrom group on Ubuntu: sudo usermod -aG cdrom $USER).");
                Console.WriteLine("Settings, logs and Blu-ray keys: " + xISOBurn.Core.AppPaths.DataFolder);
                return a == "--help" || a == "-h" ? 0 : 2;
            }
            if (Console.IsInputRedirected || Console.IsOutputRedirected)
            {
                Console.Error.WriteLine("xISOBurn needs an interactive terminal.");
                return 1;
            }

            using (IApplication app = Application.Create())
            {
                app.Init();
                using (var main = new MainWindow(app, version))
                    app.Run(main);
            }
            return 0;
        }
    }
}
