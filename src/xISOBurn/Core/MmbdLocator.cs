using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace xISOBurn.Core
{
    /// <summary>MakeMKV's libmmbd, found on this machine and checked.</summary>
    internal sealed class MmbdLibrary
    {
        public string Path = "";
        public string Version = "";
        /// <summary>Where it was found ("MakeMKV install", "VLC folder", "PATH"...).</summary>
        public string Source = "";

        public override string ToString()
        {
            return "MakeMKV libmmbd" + (Version.Length > 0 ? " " + Version : "") + " (" + Path + ")";
        }
    }

    /// <summary>
    /// Looks for MakeMKV's libmmbd, the library libbluray (VLC, Kodi) loads in place of libbdplus. It is
    /// not shipped with xISOBurn: it comes with an installed MakeMKV, and it works only while MakeMKV is
    /// installed and registered. A candidate is accepted when it is built for this process (x64 / x86 /
    /// ARM64), loads, is libmmbd (exports mmbd_open, so not VideoLAN's own libbdplus) and has the
    /// libbdplus functions the copy uses.
    /// </summary>
    internal static class MmbdLocator
    {
        internal static readonly string[] RequiredExports =
        {
            "bdplus_init", "bdplus_set_fopen", "bdplus_set_mk", "bdplus_start", "bdplus_event",
            "bdplus_m2ts", "bdplus_seek", "bdplus_fixup", "bdplus_m2ts_close", "bdplus_free",
        };

        /// <summary>The first usable libmmbd, or null; 'searched' says where it looked and what it rejected (for the log).</summary>
        public static MmbdLibrary Find(out string searched)
        {
            var notes = new List<string>();
            var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var c in Candidates())
            {
                string full;
                try { full = System.IO.Path.GetFullPath(c.Key); }
                catch (Exception) { continue; }
                if (!seen.Add(full) || !File.Exists(full)) continue;
                string why = Check(full);
                if (why == null)
                {
                    searched = string.Join("; ", notes);
                    return new MmbdLibrary { Path = full, Version = VersionOf(full), Source = c.Value };
                }
                notes.Add(full + ": " + why);
            }
            notes.Insert(0, OperatingSystem.IsWindows()
                ? "MakeMKV install folder, Program Files, the VLC folder, PATH and the xISOBurn folder"
                : "the system library folders and LD_LIBRARY_PATH");
            searched = string.Join("; ", notes);
            return null;
        }

        private static IEnumerable<KeyValuePair<string, string>> Candidates()
        {
            if (OperatingSystem.IsWindows())
            {
                // libmmbd64.dll for a 64-bit process, libmmbd.dll for 32-bit. MakeMKV has no ARM64 build:
                // the x64 DLL is then rejected by the architecture check, with the reason in the log.
                string[] names = Environment.Is64BitProcess ? new[] { "libmmbd64.dll", "libmmbd.dll" } : new[] { "libmmbd.dll" };
                var dirs = new List<KeyValuePair<string, string>>();
                foreach (var d in MakeMkvInstallDirs()) dirs.Add(new KeyValuePair<string, string>(d, "MakeMKV install"));
                foreach (var env in new[] { "ProgramFiles(x86)", "ProgramFiles", "ProgramW6432" })
                {
                    string pf = Environment.GetEnvironmentVariable(env);
                    if (!string.IsNullOrEmpty(pf)) dirs.Add(new KeyValuePair<string, string>(System.IO.Path.Combine(pf, "MakeMKV"), "Program Files"));
                }
                dirs.Add(new KeyValuePair<string, string>(AppContext.BaseDirectory, "xISOBurn folder"));
                foreach (var d in PathDirs()) dirs.Add(new KeyValuePair<string, string>(d, "PATH"));
                foreach (var d in dirs)
                    foreach (var n in names)
                        yield return new KeyValuePair<string, string>(System.IO.Path.Combine(d.Key, n), d.Value);
                // A libmmbd copied into VLC under libbluray's names (libbdplus.dll / libaacs.dll), a common setup.
                foreach (var env in new[] { "ProgramFiles", "ProgramW6432", "ProgramFiles(x86)" })
                {
                    string pf = Environment.GetEnvironmentVariable(env);
                    if (string.IsNullOrEmpty(pf)) continue;
                    foreach (var n in new[] { "libbdplus.dll", "libaacs.dll" })
                        yield return new KeyValuePair<string, string>(System.IO.Path.Combine(pf, "VideoLAN", "VLC", n), "VLC folder");
                }
            }
            else
            {
                var dirs = new List<string>();
                string ld = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH");
                if (!string.IsNullOrEmpty(ld)) dirs.AddRange(ld.Split(':'));
                dirs.AddRange(new[]
                {
                    "/usr/lib", "/usr/local/lib", "/usr/lib64", "/usr/lib/x86_64-linux-gnu", "/usr/lib/aarch64-linux-gnu",
                    "/usr/local/lib64", "/opt/makemkv/lib", AppContext.BaseDirectory,
                });
                foreach (var d in dirs)
                {
                    if (string.IsNullOrEmpty(d)) continue;
                    foreach (var n in new[] { "libmmbd.so.0", "libmmbd.so" })
                        yield return new KeyValuePair<string, string>(System.IO.Path.Combine(d, n), "system libraries");
                    // libbdplus.so.0 pointing to libmmbd, as some VLC setups have it.
                    yield return new KeyValuePair<string, string>(System.IO.Path.Combine(d, "libbdplus.so.0"), "system libraries");
                }
            }
        }

        /// <summary>MakeMKV's folder from its uninstall entry (UninstallString, DisplayIcon), when installed.</summary>
        private static IEnumerable<string> MakeMkvInstallDirs()
        {
            var dirs = new List<string>();
            if (!OperatingSystem.IsWindows()) return dirs;
            foreach (var key in new[]
            {
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\MakeMKV",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MakeMKV",
            })
            {
                foreach (var hive in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
                {
                    try
                    {
                        using (var k = hive.OpenSubKey(key))
                        {
                            if (k == null) continue;
                            foreach (var value in new[] { "UninstallString", "DisplayIcon", "InstallLocation" })
                            {
                                string v = (k.GetValue(value) as string ?? "").Trim().Trim('"');
                                if (v.Length == 0) continue;
                                string dir = v.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? System.IO.Path.GetDirectoryName(v) : v;
                                if (!string.IsNullOrEmpty(dir)) dirs.Add(dir);
                            }
                        }
                    }
                    catch (Exception) { }
                }
            }
            return dirs;
        }

        private static IEnumerable<string> PathDirs()
        {
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var d in path.Split(System.IO.Path.PathSeparator))
                if (d.Trim().Length > 0) yield return d.Trim().Trim('"');
        }

        /// <summary>Null if the file is a usable libmmbd for this process, otherwise why not.</summary>
        private static string Check(string path)
        {
            if (OperatingSystem.IsWindows())
            {
                string arch = PeMachine(path);
                string mine = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? "x64"
                            : RuntimeInformation.ProcessArchitecture == Architecture.X86 ? "x86"
                            : RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "ARM64" : "?";
                if (arch == null) return "not a Windows library";
                if (arch != mine) return "built for " + arch + ", xISOBurn runs as " + mine;
            }
            IntPtr h;
            if (!NativeLibrary.TryLoad(path, out h)) return "could not be loaded";
            try
            {
                IntPtr f;
                if (!NativeLibrary.TryGetExport(h, "mmbd_open", out f)) return "not libmmbd (no mmbd_open: VideoLAN's libbdplus or another library)";
                foreach (var name in RequiredExports)
                    if (!NativeLibrary.TryGetExport(h, name, out f)) return "lacks " + name;
                return null;
            }
            finally
            {
                NativeLibrary.Free(h);
            }
        }

        /// <summary>"x64", "x86", "ARM64" from the PE header, or null if it is not a PE file.</summary>
        private static string PeMachine(string path)
        {
            try
            {
                using (var fs = File.OpenRead(path))
                using (var r = new BinaryReader(fs))
                {
                    if (fs.Length < 0x40 || r.ReadUInt16() != 0x5A4D) return null;
                    fs.Position = 0x3C;
                    int pe = r.ReadInt32();
                    if (pe <= 0 || pe + 6 > fs.Length) return null;
                    fs.Position = pe;
                    if (r.ReadUInt32() != 0x00004550) return null;
                    switch (r.ReadUInt16())
                    {
                        case 0x8664: return "x64";
                        case 0x014C: return "x86";
                        case 0xAA64: return "ARM64";
                        default: return "another architecture";
                    }
                }
            }
            catch (Exception) { return null; }
        }

        private static string VersionOf(string path)
        {
            try
            {
                var v = FileVersionInfo.GetVersionInfo(path);
                string s = (v.FileVersion ?? v.ProductVersion ?? "").Trim();
                return s;
            }
            catch (Exception) { return ""; }
        }
    }
}
