using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace xISOBurn
{
    /// <summary>The few things the terminal app does differently on Windows and Linux.</summary>
    internal static class HostSystem
    {
        /// <summary>" (administrator)" / " (root)" for the title, or "".</summary>
        public static string PrivilegeTag
        {
            get
            {
                if (!Environment.IsPrivilegedProcess) return "";
                return OperatingSystem.IsWindows() ? " (administrator)" : " (root)";
            }
        }

        public static string OsName { get { return OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : "this OS"; } }

        /// <summary>
        /// Over SSH, a copy dies with the connection unless the app runs inside tmux or screen. Returns
        /// a warning for the log, or null.
        /// </summary>
        public static string DetachHint()
        {
            if (OperatingSystem.IsWindows()) return null;
            bool ssh = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_CONNECTION")) ||
                       !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_TTY"));
            bool detachable = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TMUX")) ||
                              !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STY")) ||
                              (Environment.GetEnvironmentVariable("TERM") ?? "").StartsWith("screen", StringComparison.Ordinal);
            if (!ssh || detachable) return null;
            return "Running over SSH without tmux or screen: if the connection drops, the copy stops (it resumes later from the .map). " +
                   "For long copies, start xISOBurn inside tmux (tmux new -s xisoburn; reattach with tmux attach -t xisoburn).";
        }

        // ------------------------------------------------------------ keep the machine awake

        [DllImport("kernel32.dll")]
        private static extern uint SetThreadExecutionState(uint flags);
        private const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x00000001;

        private static Process _inhibitor;

        /// <summary>
        /// Keeps the machine from going to sleep while a copy or a scan runs. Windows: call it on the UI
        /// thread (the state belongs to the calling thread). Linux: holds a systemd-logind sleep inhibitor
        /// (systemd-inhibit) that also ends by itself if xISOBurn dies. Best effort; returns a line for the
        /// log, or null.
        /// </summary>
        public static string KeepAwake(bool on)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    SetThreadExecutionState(on ? ES_CONTINUOUS | ES_SYSTEM_REQUIRED : ES_CONTINUOUS);
                    return null;
                }
                if (!on)
                {
                    if (_inhibitor != null)
                    {
                        try { if (!_inhibitor.HasExited) _inhibitor.Kill(true); } catch (Exception) { }
                        _inhibitor.Dispose();
                        _inhibitor = null;
                    }
                    return null;
                }
                if (_inhibitor != null) return null;
                var psi = new ProcessStartInfo("systemd-inhibit")
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                foreach (var a in new[] { "--what=sleep:idle", "--who=xISOBurn", "--why=Copying a disc", "--mode=block",
                                          "tail", "--pid=" + Environment.ProcessId, "-f", "/dev/null" })
                    psi.ArgumentList.Add(a);
                _inhibitor = Process.Start(psi);
                return null;
            }
            catch (Exception ex)
            {
                _inhibitor = null;
                return on ? "Could not keep the machine awake (" + ex.Message + "); it is fine on a server that never sleeps." : null;
            }
        }

        /// <summary>
        /// Windows: resets the sleep idle timer once (no per-thread state, so any thread can call it; call
        /// it more often than the sleep timeout). Elsewhere it does nothing.
        /// </summary>
        public static void ResetIdleTimer()
        {
            try { if (OperatingSystem.IsWindows()) SetThreadExecutionState(ES_SYSTEM_REQUIRED); }
            catch (Exception) { }
        }

        /// <summary>The terminal bell: tmux and most terminals flag the window when it rings.</summary>
        public static void Bell()
        {
            try
            {
                Console.Out.Write('\a');
                Console.Out.Flush();
            }
            catch (Exception) { }
        }
    }
}
