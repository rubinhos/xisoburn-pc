using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using xISOBurn.Util;

namespace xISOBurn.Scsi
{
    /// <summary>
    /// Windows: CreateFile("\\.\E:") and DeviceIoControl(IOCTL_SCSI_PASS_THROUGH), the BUFFERED variant:
    /// the structure, the sense data and the data travel in one contiguous buffer. This is the same
    /// request the Xbox version sends through Windows.Devices.Custom.
    ///
    /// Works the same for internal SATA drives and external USB drives (usbstor/uaspstor). USB bridges
    /// often limit a single transfer (MaximumTransferLength, typically 64 KiB or 128 KiB): it is read from
    /// the adapter at open time.
    /// </summary>
    internal sealed class WindowsDriveIo : DriveIo
    {
        // SCSI_PASS_THROUGH layout on 64-bit Windows (ntddscsi.h), sizeof = 56:
        //   0 USHORT Length          2 UCHAR ScsiStatus      3 UCHAR PathId
        //   4 UCHAR TargetId         5 UCHAR Lun             6 UCHAR CdbLength
        //   7 UCHAR SenseInfoLength  8 UCHAR DataIn          (9..11 padding)
        //  12 ULONG DataTransferLength                       16 ULONG TimeOutValue
        //  (20..23 padding)         24 ULONG_PTR DataBufferOffset (8 bytes on 64-bit)
        //  32 ULONG SenseInfoOffset 36 UCHAR Cdb[16]         (52..55 padding)
        // The app is built for 64-bit only (x64 and ARM64 both use this layout).
        private const int SptSize = 56;
        private const int OffLength = 0, OffScsiStatus = 2, OffCdbLength = 6, OffSenseLength = 7, OffDataIn = 8;
        private const int OffTransferLength = 12, OffTimeout = 16, OffDataOffset = 24, OffSenseOffset = 32, OffCdb = 36;
        private const int SenseSize = 32;
        /// <summary>Header = structure + sense; the data starts right after it.</summary>
        private const int HeaderSize = SptSize + SenseSize; // 88

        private const byte SCSI_IOCTL_DATA_OUT = 0;
        private const byte SCSI_IOCTL_DATA_IN = 1;
        private const byte SCSI_IOCTL_DATA_UNSPECIFIED = 2;

        private const uint IOCTL_SCSI_PASS_THROUGH = 0x0004D004;
        private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
        private const uint IOCTL_STORAGE_EJECT_MEDIA = 0x002D4808;
        private const uint IOCTL_CDROM_EXCLUSIVE_ACCESS = 0x0002C05C;
        private const uint IOCTL_STORAGE_MEDIA_REMOVAL = 0x002D4804;
        private const int ExclusiveAccessLockDevice = 1, ExclusiveAccessUnlockDevice = 2;
        private const uint CDROM_LOCK_IGNORE_VOLUME = 0x1, CDROM_NO_MEDIA_NOTIFICATIONS = 0x2;
        private const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2;
        private const uint OPEN_EXISTING = 3;
        private const int ERROR_ACCESS_DENIED = 5;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
                                                         uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] inBuffer, int inSize,
                                                   byte[] outBuffer, int outSize, out int returned, IntPtr overlapped);

        private readonly SafeFileHandle _handle;
        private readonly byte[] _in;
        private readonly byte[] _out;
        private bool _exclusive, _trayLocked;

        private WindowsDriveIo(SafeFileHandle handle, int maxTransferBytes, int adapterMax)
        {
            _handle = handle;
            AdapterMaxTransferBytes = adapterMax;
            _in = new byte[HeaderSize + maxTransferBytes];
            _out = new byte[HeaderSize + maxTransferBytes];
        }

        private static string DevicePath(string id) { return @"\\.\" + id.TrimEnd('\\'); }

        private static int HResultFromWin32(int err) { return err <= 0 ? err : unchecked((int)(0x80070000u | (uint)(err & 0xFFFF))); }

        /// <summary>Every optical drive letter, with the model and bus when Windows tells them.</summary>
        public static List<DriveEntry> Find()
        {
            var list = new List<DriveEntry>();
            foreach (var d in DriveInfo.GetDrives())
            {
                if (d.DriveType != DriveType.CDRom) continue;
                var e = new DriveEntry { Id = d.Name.TrimEnd('\\') };
                try { if (d.IsReady) e.VolumeLabel = d.VolumeLabel ?? ""; } catch (Exception) { }
                // Querying the device descriptor needs no access rights (0 = query only).
                using (var h = CreateFileW(DevicePath(e.Id), 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                    if (!h.IsInvalid) QueryDevice(h, e);
                list.Add(e);
            }
            return list;
        }

        /// <summary>Opens "E:". Throws UnauthorizedAccessException if Windows refuses access.</summary>
        public static WindowsDriveIo Open(string deviceId, int maxTransferBytes, out DriveEntry info)
        {
            var h = CreateFileW(DevicePath(deviceId), GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                                IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                h.Dispose();
                if (err == ERROR_ACCESS_DENIED)
                    throw new UnauthorizedAccessException(OpticalDrive.AccessDeniedText(deviceId));
                throw new IOException("Could not open drive " + deviceId + ": " + new Win32Exception(err).Message, HResultFromWin32(err));
            }
            info = new DriveEntry { Id = deviceId };
            QueryDevice(h, info);
            return new WindowsDriveIo(h, maxTransferBytes, QueryAdapterMaxTransfer(h));
        }

        // STORAGE_PROPERTY_QUERY { PropertyId, QueryType = PropertyStandardQuery (0), AdditionalParameters[1] }
        private static byte[] PropertyQuery(int propertyId)
        {
            var q = new byte[12];
            Bytes.PutLE32(q, 0, (uint)propertyId);
            return q;
        }

        private static readonly string[] BusNames =
        {
            "", "SCSI", "ATAPI", "ATA", "IEEE 1394", "SSA", "Fibre", "USB", "RAID", "iSCSI", "SAS", "SATA", "SD", "MMC",
            "Virtual", "File-backed virtual", "Spaces", "NVMe", "SCM", "UFS",
        };

        /// <summary>STORAGE_DEVICE_DESCRIPTOR: vendor, product, revision and bus type.</summary>
        private static void QueryDevice(SafeFileHandle h, DriveEntry e)
        {
            var outBuf = new byte[1024];
            int got;
            var q = PropertyQuery(0 /* StorageDeviceProperty */);
            if (!DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, q, q.Length, outBuf, outBuf.Length, out got, IntPtr.Zero) || got < 32) return;
            Func<int, string> str = off =>
            {
                int p = (int)Bytes.LE32(outBuf, off);
                if (p <= 0 || p >= got) return "";
                int end = p;
                while (end < got && outBuf[end] != 0) end++;
                return Encoding.ASCII.GetString(outBuf, p, end - p).Trim();
            };
            e.Vendor = str(12);
            e.Product = str(16);
            e.Revision = str(20);
            int bus = (int)Bytes.LE32(outBuf, 28);
            e.Bus = bus > 0 && bus < BusNames.Length ? BusNames[bus] : "";
        }

        /// <summary>STORAGE_ADAPTER_DESCRIPTOR: the largest single transfer in whole sectors (0 if unknown).</summary>
        private static int QueryAdapterMaxTransfer(SafeFileHandle h)
        {
            var outBuf = new byte[64];
            int got;
            var q = PropertyQuery(1 /* StorageAdapterProperty */);
            if (!DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, q, q.Length, outBuf, outBuf.Length, out got, IntPtr.Zero) || got < 16) return 0;
            long maxLen = Bytes.LE32(outBuf, 8);
            long pages = Bytes.LE32(outBuf, 12);
            // A transfer that is not page-aligned can need one page more than its length.
            if (pages > 1) maxLen = Math.Min(maxLen, (pages - 1) * 4096);
            if (maxLen < OpticalDrive.SectorSize || maxLen > int.MaxValue) return 0;
            return (int)(maxLen / OpticalDrive.SectorSize * OpticalDrive.SectorSize);
        }

        public override string EjectMedia()
        {
            int got;
            if (DeviceIoControl(_handle, IOCTL_STORAGE_EJECT_MEDIA, null, 0, null, 0, out got, IntPtr.Zero))
                return null;
            return "Windows: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
        }

        /// <summary>
        /// Asks cdrom.sys for exclusive access, so Explorer, AutoPlay or an antivirus cannot send their own
        /// commands to the drive in the middle of slow retries, and locks the tray so a press of the eject
        /// button does not cut the rescue.
        /// </summary>
        public override string BeginExclusive()
        {
            var parts = new List<string>();
            if (!_exclusive)
            {
                // CDROM_EXCLUSIVE_LOCK: CDROM_EXCLUSIVE_ACCESS { RequestType, Flags } + CallerName[64].
                var lockReq = new byte[8 + 64];
                Bytes.PutLE32(lockReq, 0, ExclusiveAccessLockDevice);
                Bytes.PutLE32(lockReq, 4, CDROM_LOCK_IGNORE_VOLUME | CDROM_NO_MEDIA_NOTIFICATIONS);
                var name = Encoding.ASCII.GetBytes("xISOBurn");
                Buffer.BlockCopy(name, 0, lockReq, 8, name.Length);
                int got;
                if (DeviceIoControl(_handle, IOCTL_CDROM_EXCLUSIVE_ACCESS, lockReq, lockReq.Length, null, 0, out got, IntPtr.Zero))
                {
                    _exclusive = true;
                    parts.Add("exclusive access to the drive");
                }
                else
                {
                    parts.Add("no exclusive access (" + new Win32Exception(Marshal.GetLastWin32Error()).Message + ")");
                }
            }
            if (!_trayLocked)
            {
                int got;
                if (DeviceIoControl(_handle, IOCTL_STORAGE_MEDIA_REMOVAL, new byte[] { 1 }, 1, null, 0, out got, IntPtr.Zero))
                {
                    _trayLocked = true;
                    parts.Add("tray locked");
                }
                else
                {
                    parts.Add("tray not locked (" + new Win32Exception(Marshal.GetLastWin32Error()).Message + ")");
                }
            }
            return string.Join(", ", parts);
        }

        public override void EndExclusive()
        {
            int got;
            if (_trayLocked)
            {
                DeviceIoControl(_handle, IOCTL_STORAGE_MEDIA_REMOVAL, new byte[] { 0 }, 1, null, 0, out got, IntPtr.Zero);
                _trayLocked = false;
            }
            if (_exclusive)
            {
                var unlockReq = new byte[8 + 64];
                Bytes.PutLE32(unlockReq, 0, ExclusiveAccessUnlockDevice);
                DeviceIoControl(_handle, IOCTL_CDROM_EXCLUSIVE_ACCESS, unlockReq, unlockReq.Length, null, 0, out got, IntPtr.Zero);
                _exclusive = false;
            }
        }

        public override ScsiResult Send(byte[] cdb, int dataLength, byte[] dest, int destOffset, uint timeoutSeconds, byte[] outData)
        {
            var sw = Stopwatch.StartNew();
            var result = new ScsiResult();
            try
            {
                Array.Clear(_in, 0, HeaderSize);
                Array.Clear(_out, 0, HeaderSize);
                Bytes.PutLE16(_in, OffLength, SptSize);
                _in[OffCdbLength] = (byte)cdb.Length;
                _in[OffSenseLength] = SenseSize;
                if (outData != null)
                {
                    _in[OffDataIn] = SCSI_IOCTL_DATA_OUT;
                    dataLength = outData.Length;
                    Buffer.BlockCopy(outData, 0, _in, HeaderSize, outData.Length);
                }
                else
                {
                    _in[OffDataIn] = dataLength > 0 ? SCSI_IOCTL_DATA_IN : SCSI_IOCTL_DATA_UNSPECIFIED;
                }
                Bytes.PutLE32(_in, OffTransferLength, (uint)dataLength);
                Bytes.PutLE32(_in, OffTimeout, timeoutSeconds);
                Bytes.PutLE64(_in, OffDataOffset, HeaderSize);
                Bytes.PutLE32(_in, OffSenseOffset, SptSize);
                Buffer.BlockCopy(cdb, 0, _in, OffCdb, cdb.Length);

                // Input = header (+ outgoing data); output = header + room for the incoming data.
                int inSize = HeaderSize + (outData != null ? dataLength : 0);
                int outSize = HeaderSize + (outData != null ? 0 : dataLength);
                int received;
                if (!DeviceIoControl(_handle, IOCTL_SCSI_PASS_THROUGH, _in, inSize, _out, outSize, out received, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    result.IoctlOk = false;
                    result.HResult = HResultFromWin32(err);
                    result.IoctlError = new Win32Exception(err).Message + " (Win32 error " + err + ")";
                    return result;
                }
                result.IoctlOk = true;

                if (received < SptSize)
                {
                    result.IoctlOk = false;
                    result.IoctlError = "short response (" + received + " bytes)";
                    return result;
                }

                result.ScsiStatus = _out[OffScsiStatus];
                int senseLen = Math.Min((int)_out[OffSenseLength], SenseSize);
                uint senseOff = Bytes.LE32(_out, OffSenseOffset);
                if (result.ScsiStatus != 0 && senseLen > 0 && senseOff >= SptSize && senseOff + senseLen <= HeaderSize)
                {
                    var sense = new byte[senseLen];
                    Buffer.BlockCopy(_out, (int)senseOff, sense, 0, senseLen);
                    result.Sense = SenseInfo.Parse(sense, senseLen);
                }

                if (result.ScsiStatus == 0 && dataLength > 0 && outData == null)
                {
                    uint transferred = Bytes.LE32(_out, OffTransferLength);
                    long available = (long)received - HeaderSize;
                    if (transferred > dataLength || transferred > available)
                    {
                        result.IoctlOk = false;
                        result.IoctlError = "invalid DataTransferLength (" + transferred + ", received " + received + ")";
                        return result;
                    }
                    result.DataLength = (int)transferred;
                    if (dest != null)
                        Buffer.BlockCopy(_out, HeaderSize, dest, destOffset, (int)transferred);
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
            if (!_handle.IsInvalid && !_handle.IsClosed)
            {
                try { EndExclusive(); } catch (Exception) { }
            }
            _handle.Dispose();
        }
    }
}
