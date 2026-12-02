using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace xISOBurn.Scsi
{
    /// <summary>
    /// Linux: open("/dev/sr0") and the SG_IO ioctl (sg_io_hdr), which the sr driver accepts on the block
    /// device itself (no sg module needed). Drives are listed from /sys/class/block/sr*.
    ///
    /// Permissions: without root the kernel only passes the commands in its allow-list
    /// (scsi_cmd_allowed), and the "write-safe" ones (MODE SELECT, SET CD SPEED, SEND KEY, PREVENT ALLOW
    /// MEDIUM REMOVAL...) only when the device was opened for writing. Every command the engine sends is
    /// in that list, so it is enough to open the device read-write, which the drive's group (usually
    /// "cdrom") is allowed to do.
    ///
    /// The data buffer is page-aligned native memory, so a transfer never needs more pages than its
    /// length; the largest transfer is read from /sys/block/srN/queue (USB bridges often allow 120 KiB).
    /// Built for 64-bit Linux (x64 and ARM64 share the sg_io_hdr layout and the open flags below).
    /// </summary>
    internal sealed class LinuxDriveIo : DriveIo
    {
        private const string LibC = "libc";

        private const int O_RDONLY = 0, O_RDWR = 2, O_EXCL = 0x80, O_NONBLOCK = 0x800, O_CLOEXEC = 0x80000;
        private const int EPERM = 1, ENOENT = 2, EACCES = 13, EBUSY = 16;
        private const uint SG_IO = 0x2285, CDROMEJECT = 0x5309, CDROM_LOCKDOOR = 0x5329;
        private const int SG_DXFER_NONE = -1, SG_DXFER_TO_DEV = -2, SG_DXFER_FROM_DEV = -3;
        private const int SenseSize = 32;
        private const int PageSize = 4096;

        /// <summary>struct sg_io_hdr (scsi/sg.h), 88 bytes on 64-bit.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct SgIoHdr
        {
            public int InterfaceId;     // 'S'
            public int DxferDirection;
            public byte CmdLen;
            public byte MxSbLen;
            public ushort IovecCount;
            public uint DxferLen;
            public IntPtr Dxferp;
            public IntPtr Cmdp;
            public IntPtr Sbp;
            public uint Timeout;        // milliseconds
            public uint Flags;
            public int PackId;
            public IntPtr UsrPtr;
            public byte Status;
            public byte MaskedStatus;
            public byte MsgStatus;
            public byte SbLenWr;
            public ushort HostStatus;
            public ushort DriverStatus;
            public int Resid;
            public uint Duration;
            public uint Info;
        }

        [DllImport(LibC, SetLastError = true)]
        private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

        [DllImport(LibC, SetLastError = true)]
        private static extern int close(int fd);

        [DllImport(LibC, SetLastError = true)]
        private static extern int ioctl(int fd, nuint request, ref SgIoHdr hdr);

        [DllImport(LibC, SetLastError = true)]
        private static extern int ioctl(int fd, nuint request, nint arg);

        private readonly int _fd;
        private readonly string _path;
        private readonly int _bufferSize;
        /// <summary>One native block: [page-aligned data][CDB 16][sense 32]; _raw is what gets freed.</summary>
        private IntPtr _raw;
        private readonly IntPtr _data, _cdb, _sense;
        private int _exclusiveFd = -1;
        private bool _trayLocked, _disposed;

        private LinuxDriveIo(int fd, string path, int maxTransferBytes, int adapterMax)
        {
            _fd = fd;
            _path = path;
            AdapterMaxTransferBytes = adapterMax;
            _bufferSize = Math.Max(PageSize, (maxTransferBytes + PageSize - 1) / PageSize * PageSize);
            _raw = Marshal.AllocHGlobal(_bufferSize + PageSize + 16 + SenseSize);
            long aligned = (_raw.ToInt64() + PageSize - 1) & ~(long)(PageSize - 1);
            _data = new IntPtr(aligned);
            _cdb = new IntPtr(aligned + _bufferSize);
            _sense = new IntPtr(aligned + _bufferSize + 16);
        }

        private static string ErrnoText(int err)
        {
            return Marshal.GetPInvokeErrorMessage(err) + " (errno " + err + ")";
        }

        // ------------------------------------------------------------ listing

        /// <summary>Every sr device, with the model and bus from sysfs and the disc's label from udev.</summary>
        public static List<DriveEntry> Find()
        {
            var names = new List<string>();
            try
            {
                if (Directory.Exists("/sys/class/block"))
                {
                    foreach (var p in Directory.EnumerateFileSystemEntries("/sys/class/block", "sr*"))
                        names.Add(Path.GetFileName(p));
                }
                else if (Directory.Exists("/dev"))
                {
                    foreach (var p in Directory.EnumerateFileSystemEntries("/dev", "sr*"))
                        names.Add(Path.GetFileName(p));
                }
            }
            catch (Exception) { }
            names.Sort((a, b) => NumberOf(a).CompareTo(NumberOf(b)));

            var labels = Labels();
            var list = new List<DriveEntry>();
            foreach (var name in names)
            {
                var e = new DriveEntry { Id = "/dev/" + name };
                Describe(name, e);
                string label;
                if (labels.TryGetValue(name, out label)) e.VolumeLabel = label;
                list.Add(e);
            }
            return list;
        }

        private static int NumberOf(string srName)
        {
            int n;
            return int.TryParse(srName.Substring(2), out n) ? n : int.MaxValue;
        }

        private static string ReadSys(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path).Trim() : ""; }
            catch (Exception) { return ""; }
        }

        /// <summary>Vendor, model, revision and bus of /sys/class/block/srN.</summary>
        private static void Describe(string name, DriveEntry e)
        {
            string sys = "/sys/class/block/" + name;
            e.Vendor = ReadSys(sys + "/device/vendor");
            e.Product = ReadSys(sys + "/device/model");
            e.Revision = ReadSys(sys + "/device/rev");
            try
            {
                // The link shows where the drive hangs: .../usb2/2-1/... or .../ata1/host0/...
                var target = new DirectoryInfo(sys).ResolveLinkTarget(true);
                string where = target != null ? target.FullName : "";
                if (where.Contains("/usb")) e.Bus = "USB";
                else if (where.Contains("/ata")) e.Bus = "ATA";
                else if (where.Length > 0) e.Bus = "SCSI";
            }
            catch (Exception) { }
        }

        /// <summary>srN to the disc's volume label, from udev's /dev/disk/by-label links.</summary>
        private static Dictionary<string, string> Labels()
        {
            var map = new Dictionary<string, string>();
            try
            {
                if (!Directory.Exists("/dev/disk/by-label")) return map;
                foreach (var link in Directory.EnumerateFileSystemEntries("/dev/disk/by-label"))
                {
                    var target = new FileInfo(link).ResolveLinkTarget(true);
                    if (target == null) continue;
                    string dev = Path.GetFileName(target.FullName);
                    if (dev.StartsWith("sr", StringComparison.Ordinal)) map[dev] = UnescapeUdev(Path.GetFileName(link));
                }
            }
            catch (Exception) { }
            return map;
        }

        /// <summary>udev writes unsafe bytes as \xHH ("MY\x20DISC").</summary>
        private static string UnescapeUdev(string s)
        {
            var bytes = new List<byte>();
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\' && i + 3 < s.Length && s[i + 1] == 'x' &&
                    byte.TryParse(s.Substring(i + 2, 2), System.Globalization.NumberStyles.HexNumber, null, out byte b))
                {
                    bytes.Add(b);
                    i += 3;
                }
                else
                {
                    bytes.AddRange(Encoding.UTF8.GetBytes(s[i].ToString()));
                }
            }
            return Encoding.UTF8.GetString(bytes.ToArray());
        }

        /// <summary>
        /// The largest SG_IO transfer the queue takes: max_hw_sectors_kb, and no more pages than
        /// max_segments (the buffer is page-aligned). 0 if sysfs does not say.
        /// </summary>
        private static int QueryAdapterMaxTransfer(string name)
        {
            long kb, segments;
            string q = "/sys/class/block/" + name + "/queue/";
            long max = long.TryParse(ReadSys(q + "max_hw_sectors_kb"), out kb) && kb > 0 ? kb * 1024 : 0;
            if (long.TryParse(ReadSys(q + "max_segments"), out segments) && segments > 0)
                max = max > 0 ? Math.Min(max, segments * PageSize) : segments * PageSize;
            if (max < OpticalDrive.SectorSize || max > int.MaxValue) return 0;
            return (int)(max / OpticalDrive.SectorSize * OpticalDrive.SectorSize);
        }

        // ------------------------------------------------------------ open

        /// <summary>Opens "/dev/sr0" (or a link to it, such as /dev/cdrom). Throws UnauthorizedAccessException without permission.</summary>
        public static LinuxDriveIo Open(string deviceId, int maxTransferBytes, out DriveEntry info)
        {
            // O_NONBLOCK: the sr driver refuses a plain open while the tray is empty or open.
            int fd = open(deviceId, O_RDWR | O_NONBLOCK | O_CLOEXEC);
            if (fd < 0)
            {
                int err = Marshal.GetLastPInvokeError();
                if (err == EACCES || err == EPERM)
                    throw new UnauthorizedAccessException(OpticalDrive.AccessDeniedText(deviceId));
                if (err == ENOENT)
                    throw new IOException("Drive " + deviceId + " does not exist (unplugged?).");
                throw new IOException("Could not open drive " + deviceId + ": " + ErrnoText(err));
            }
            string name = Path.GetFileName(deviceId);
            try
            {
                var target = new FileInfo(deviceId).ResolveLinkTarget(true);
                if (target != null) name = Path.GetFileName(target.FullName);
            }
            catch (Exception) { }
            info = new DriveEntry { Id = deviceId };
            Describe(name, info);
            return new LinuxDriveIo(fd, deviceId, maxTransferBytes, QueryAdapterMaxTransfer(name));
        }

        // ------------------------------------------------------------ drive controls

        public override string EjectMedia()
        {
            // The kernel refuses (EBUSY) while anyone else has the device open or the tray is kept
            // locked (OpticalDrive calls EndExclusive first); the caller then falls back to START STOP UNIT.
            if (ioctl(_fd, CDROMEJECT, 0) == 0) return null;
            return "Linux: " + ErrnoText(Marshal.GetLastPInvokeError());
        }

        /// <summary>
        /// Exclusive use: a second descriptor opened with O_EXCL claims the block device, so it cannot be
        /// mounted and udev's cdrom_id (which opens it with O_EXCL) stays away during slow retries. Plus
        /// the tray lock (CDROM_LOCKDOOR), so the eject button does not cut the rescue.
        /// </summary>
        public override string BeginExclusive()
        {
            var parts = new List<string>();
            if (_exclusiveFd < 0)
            {
                int fd = open(_path, O_RDONLY | O_NONBLOCK | O_EXCL | O_CLOEXEC);
                if (fd >= 0)
                {
                    _exclusiveFd = fd;
                    parts.Add("exclusive access to the drive");
                }
                else
                {
                    int err = Marshal.GetLastPInvokeError();
                    parts.Add("no exclusive access (" + ErrnoText(err) +
                              (err == EBUSY ? ": the disc is mounted or another program holds the drive" : "") + ")");
                }
            }
            if (!_trayLocked)
            {
                if (ioctl(_fd, CDROM_LOCKDOOR, 1) == 0)
                {
                    _trayLocked = true;
                    parts.Add("tray locked");
                }
                else
                {
                    parts.Add("tray not locked (" + ErrnoText(Marshal.GetLastPInvokeError()) + ")");
                }
            }
            return string.Join(", ", parts);
        }

        public override void EndExclusive()
        {
            // Close the O_EXCL descriptor first: the cdrom driver refuses to unlock the tray (EBUSY) while
            // the device is open more than once, unless the caller is root.
            if (_exclusiveFd >= 0)
            {
                close(_exclusiveFd);
                _exclusiveFd = -1;
            }
            if (_trayLocked)
            {
                ioctl(_fd, CDROM_LOCKDOOR, 0);
                _trayLocked = false;
            }
        }

        // ------------------------------------------------------------ SG_IO

        private static readonly Dictionary<int, string> HostStatusNames = new Dictionary<int, string>
        {
            { 0x01, "DID_NO_CONNECT" }, { 0x02, "DID_BUS_BUSY" }, { 0x03, "DID_TIME_OUT (command timed out)" },
            { 0x04, "DID_BAD_TARGET" }, { 0x05, "DID_ABORT" }, { 0x06, "DID_PARITY" }, { 0x07, "DID_ERROR" },
            { 0x08, "DID_RESET" }, { 0x0C, "DID_IMM_RETRY" }, { 0x0D, "DID_REQUEUE" },
            { 0x0E, "DID_TRANSPORT_DISRUPTED" }, { 0x0F, "DID_TRANSPORT_FAILFAST" },
        };

        public override ScsiResult Send(byte[] cdb, int dataLength, byte[] dest, int destOffset, uint timeoutSeconds, byte[] outData)
        {
            var sw = Stopwatch.StartNew();
            var result = new ScsiResult();
            try
            {
                if (outData != null) dataLength = outData.Length;
                if (dataLength > _bufferSize) throw new ArgumentOutOfRangeException("dataLength");
                if (_disposed) throw new ObjectDisposedException("drive");
                Marshal.Copy(cdb, 0, _cdb, cdb.Length);
                var h = new SgIoHdr
                {
                    InterfaceId = 'S',
                    CmdLen = (byte)cdb.Length,
                    Cmdp = _cdb,
                    MxSbLen = SenseSize,
                    Sbp = _sense,
                    Timeout = (uint)Math.Min(uint.MaxValue, (ulong)timeoutSeconds * 1000),
                };
                if (outData != null)
                {
                    Marshal.Copy(outData, 0, _data, outData.Length);
                    h.DxferDirection = SG_DXFER_TO_DEV;
                    h.DxferLen = (uint)outData.Length;
                    h.Dxferp = _data;
                }
                else if (dataLength > 0)
                {
                    h.DxferDirection = SG_DXFER_FROM_DEV;
                    h.DxferLen = (uint)dataLength;
                    h.Dxferp = _data;
                }
                else
                {
                    h.DxferDirection = SG_DXFER_NONE;
                }

                if (ioctl(_fd, SG_IO, ref h) < 0)
                {
                    int err = Marshal.GetLastPInvokeError();
                    result.IoctlOk = false;
                    result.HResult = err == EACCES || err == EPERM ? OpticalDrive.AccessDeniedHResult : err;
                    result.IoctlError = ErrnoText(err) + (err == EPERM ? " - the kernel did not allow this command without root" : "");
                    return result;
                }

                // A transport failure (timeout, reset, bridge gone) comes back with status GOOD and a
                // host or driver status; DRIVER_SENSE (0x08) alone only says that sense data is there.
                int driver = h.DriverStatus & 0x07;
                if (h.Status == 0 && (h.HostStatus != 0 || driver != 0))
                {
                    string host;
                    if (!HostStatusNames.TryGetValue(h.HostStatus, out host)) host = "0x" + h.HostStatus.ToString("X2");
                    result.IoctlOk = false;
                    result.IoctlError = "host status " + host + ", driver status 0x" + h.DriverStatus.ToString("X2");
                    return result;
                }
                result.IoctlOk = true;
                result.ScsiStatus = h.Status;

                int senseLen = Math.Min((int)h.SbLenWr, SenseSize);
                if (h.Status != 0 && senseLen > 0)
                {
                    var sense = new byte[senseLen];
                    Marshal.Copy(_sense, sense, 0, senseLen);
                    result.Sense = SenseInfo.Parse(sense, senseLen);
                }

                if (h.Status == 0 && dataLength > 0 && outData == null)
                {
                    int transferred = dataLength - Math.Max(0, h.Resid);
                    if (transferred < 0 || transferred > dataLength)
                    {
                        result.IoctlOk = false;
                        result.IoctlError = "invalid residual count (" + h.Resid + " of " + dataLength + ")";
                        return result;
                    }
                    result.DataLength = transferred;
                    if (dest != null && transferred > 0)
                        Marshal.Copy(_data, dest, destOffset, transferred);
                }
            }
            catch (Exception ex)
            {
                result.IoctlOk = false;
                result.HResult = ex.HResult;
                result.IoctlError = ex.Message;
            }
            finally
            {
                result.ElapsedMs = sw.Elapsed.TotalMilliseconds;
            }
            return result;
        }

        public override void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { EndExclusive(); } catch (Exception) { }
            close(_fd);
            Marshal.FreeHGlobal(_raw);
            _raw = IntPtr.Zero;
        }
    }
}
