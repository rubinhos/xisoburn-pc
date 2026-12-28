using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using xISOBurn.Bluray.Bdplus;

namespace xISOBurn.Core
{
    /// <summary>
    /// BD+ through MakeMKV's libmmbd, with its libbdplus API, the way libbluray uses it when a disc is
    /// played without menus (src/libbluray/disc/bdplus.c, dec.c).
    ///
    /// libmmbd keeps one session with MakeMKV per disc, opened by its libaacs half: aacs_open2 with the
    /// disc's location ("E:\" on Windows, "dev:/dev/sr0" on Linux, libbluray's form), then bdplus_init on
    /// that disc, bdplus_start and the BDPLUS_RUN_CONVTAB event (found on a real disc: bdplus_init alone, or
    /// with the files given through bdplus_set_fopen, is refused). MakeMKV reads the disc itself while
    /// preparing (about 100 s for a BD-50), so the app calls Prepare before it takes the drive for itself.
    /// During the copy: bdplus_m2ts / bdplus_seek / bdplus_fixup on every decrypted aligned unit of a clip.
    /// Nothing of MakeMKV is stored: the fixups only go into the image being copied.
    /// </summary>
    internal sealed class MmbdBdplus : IBdplusExternal
    {
        private const uint RunConvtab = 0xffffffff;   // BDPLUS_RUN_CONVTAB: disc played without menus

        // libbdplus / libaacs API (bdplus.h, aacs.h), C calling convention.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr InitFn(IntPtr path, IntPtr configPath, IntPtr vid);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int StartFn(IntPtr plus);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int EventFn(IntPtr plus, uint ev, uint p1, uint p2);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr M2tsFn(IntPtr plus, uint m2ts);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SeekFn(IntPtr st, ulong offset);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FixupFn(IntPtr st, int len, IntPtr buf);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void HandleFn(IntPtr handle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GenFn(IntPtr plus);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AacsOpen2Fn(IntPtr path, IntPtr keyfile, out int error);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AacsGetFn(IntPtr aacs);

        private readonly MmbdLibrary _lib;
        private IntPtr _handle, _aacs, _plus, _unit;
        private int _unitSize;
        private readonly InitFn _init;
        private readonly StartFn _start;
        private readonly EventFn _event;
        private readonly M2tsFn _m2ts;
        private readonly SeekFn _seek;
        private readonly FixupFn _fixup;
        private readonly HandleFn _m2tsClose, _free, _aacsClose;
        private readonly GenFn _gen;
        private readonly AacsOpen2Fn _aacsOpen2;
        private readonly AacsGetFn _aacsGetVid;
        private readonly Dictionary<uint, IntPtr> _streams = new Dictionary<uint, IntPtr>();
        private string _details = "";
        private string _prepared;   // null = not tried; "" = ready; else why not

        /// <summary>The disc's location for MakeMKV: "E:\" on Windows, "dev:/dev/sr0" on Linux.</summary>
        public string DiscPath;

        public MmbdBdplus(MmbdLibrary lib)
        {
            _lib = lib;
            _handle = NativeLibrary.Load(lib.Path);
            _init = Fn<InitFn>("bdplus_init");
            _start = Fn<StartFn>("bdplus_start");
            _event = Fn<EventFn>("bdplus_event");
            _m2ts = Fn<M2tsFn>("bdplus_m2ts");
            _seek = Fn<SeekFn>("bdplus_seek");
            _fixup = Fn<FixupFn>("bdplus_fixup");
            _m2tsClose = Fn<HandleFn>("bdplus_m2ts_close");
            _free = Fn<HandleFn>("bdplus_free");
            _aacsOpen2 = Fn<AacsOpen2Fn>("aacs_open2");
            _aacsGetVid = Fn<AacsGetFn>("aacs_get_vid");
            _aacsClose = Fn<HandleFn>("aacs_close");
            IntPtr g;
            _gen = NativeLibrary.TryGetExport(_handle, "bdplus_get_code_gen", out g) ? Marshal.GetDelegateForFunctionPointer<GenFn>(g) : null;
        }

        /// <summary>The disc's location for a drive id: "E:" -> "E:\", "/dev/sr0" -> "dev:/dev/sr0".</summary>
        public static string DiscPathFor(string driveId)
        {
            if (string.IsNullOrEmpty(driveId)) return null;
            if (OperatingSystem.IsWindows()) return driveId.TrimEnd('\\') + "\\";
            return driveId.StartsWith("/dev/", StringComparison.Ordinal) ? "dev:" + driveId : driveId;
        }

        private T Fn<T>(string name) where T : Delegate
        {
            return Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_handle, name));
        }

        public string Name { get { return _lib.ToString(); } }
        public int Generation { get; private set; } = -1;
        public string Details { get { return _details; } }

        /// <summary>
        /// Opens MakeMKV's session on the disc and gets its BD+ fixups ready; MakeMKV reads the disc during
        /// this (minutes), so call it on a worker thread, before the copy takes the drive exclusively.
        /// 'titles' is the number of titles in index.bdmv. Null when ready, otherwise why not.
        /// </summary>
        public string Prepare(int titles)
        {
            if (_prepared != null) return _prepared.Length == 0 ? null : _prepared;
            _prepared = Open(titles) ?? "";
            return _prepared.Length == 0 ? null : _prepared;
        }

        private string Open(int titles)
        {
            if (string.IsNullOrEmpty(DiscPath)) return "the disc's drive is not known";
            IntPtr path = OperatingSystem.IsWindows() ? Marshal.StringToHGlobalAnsi(DiscPath) : Marshal.StringToCoTaskMemUTF8(DiscPath);
            try
            {
                int error;
                _aacs = _aacsOpen2(path, IntPtr.Zero, out error);
                if (_aacs == IntPtr.Zero)
                {
                    _details = "aacs_open2(" + DiscPath + ") failed, error " + error;
                    return "MakeMKV could not open the disc at " + DiscPath + " (error " + error + "; is MakeMKV registered, and is its beta key current?)";
                }
                IntPtr vid = _aacsGetVid(_aacs);
                _plus = _init(path, IntPtr.Zero, vid);
                if (_plus == IntPtr.Zero) _plus = _init(IntPtr.Zero, IntPtr.Zero, vid);
                if (_plus == IntPtr.Zero)
                {
                    _details = "aacs_open2 ok, bdplus_init failed";
                    return "MakeMKV did not start BD+ for this disc";
                }
            }
            finally
            {
                if (OperatingSystem.IsWindows()) Marshal.FreeHGlobal(path); else Marshal.FreeCoTaskMem(path);
            }
            int start = _start(_plus);
            int ev = _event(_plus, RunConvtab, (uint)Math.Max(0, titles), 0);
            if (_gen != null)
            {
                int gen = _gen(_plus);
                if (gen > 0) Generation = gen;
            }
            _details = "disc at " + DiscPath + ", bdplus_start " + start + ", conversion table event " + ev;
            if (start < 0) return "bdplus_start returned " + start;
            if (ev < 0) return "the conversion table event returned " + ev;
            return null;
        }

        /// <summary>
        /// Called by the copy. The app has normally prepared the session already (then this returns at
        /// once); otherwise it is prepared here, which needs the drive to be free.
        /// </summary>
        public string Start(IDiscFiles files, byte[] vid, byte[] mk, int titles)
        {
            return Prepare(titles);
        }

        public int Fixup(uint clip, long offset, byte[] buf, int off, int len)
        {
            if (_plus == IntPtr.Zero) return -1;
            IntPtr st;
            if (!_streams.TryGetValue(clip, out st))
            {
                st = _m2ts(_plus, clip);
                _streams[clip] = st;
            }
            if (st == IntPtr.Zero) return -1;      // no fixups for this clip
            if (_seek(st, (ulong)offset) < 0) return 0;
            if (_unitSize < len)
            {
                if (_unit != IntPtr.Zero) Marshal.FreeHGlobal(_unit);
                _unit = Marshal.AllocHGlobal(len);
                _unitSize = len;
            }
            Marshal.Copy(buf, off, _unit, len);
            int n = _fixup(st, len, _unit);
            if (n > 0) Marshal.Copy(_unit, buf, off, len);
            return Math.Max(0, n);
        }

        public void Dispose()
        {
            foreach (var st in _streams.Values)
                if (st != IntPtr.Zero) { try { _m2tsClose(st); } catch (Exception) { } }
            _streams.Clear();
            if (_plus != IntPtr.Zero) { try { _free(_plus); } catch (Exception) { } _plus = IntPtr.Zero; }
            if (_aacs != IntPtr.Zero) { try { _aacsClose(_aacs); } catch (Exception) { } _aacs = IntPtr.Zero; }
            if (_unit != IntPtr.Zero) { Marshal.FreeHGlobal(_unit); _unit = IntPtr.Zero; }
            if (_handle != IntPtr.Zero) { NativeLibrary.Free(_handle); _handle = IntPtr.Zero; }
        }
    }
}
