using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace xISOBurn.Scsi
{
    /// <summary>An optical drive seen by the OS (internal, USB or any other bus).</summary>
    internal sealed class DriveEntry
    {
        /// <summary>"E:" on Windows, "/dev/sr0" on Linux (what OpticalDrive.OpenAsync takes).</summary>
        public string Id;
        public string Vendor = "", Product = "", Revision = "", Bus = "";
        public string VolumeLabel = "";

        public string Model { get { return (Vendor + " " + Product).Trim(); } }

        public override string ToString()
        {
            var sb = new StringBuilder(Id);
            if (Model.Length > 0) sb.Append("  ").Append(Model);
            if (Revision.Length > 0) sb.Append(" (").Append(Revision).Append(')');
            if (Bus.Length > 0) sb.Append("  [").Append(Bus).Append(']');
            if (VolumeLabel.Length > 0) sb.Append("  - ").Append(VolumeLabel);
            return sb.ToString();
        }
    }

    /// <summary>
    /// A PC optical drive, through SCSI pass-through: the same requests the Xbox version sends through
    /// Windows.Devices.Custom, so the rest of the engine (detection, rescue, CSS, AACS) is unchanged.
    /// The OS part lives in a DriveIo: WindowsDriveIo (DeviceIoControl) or LinuxDriveIo (SG_IO).
    ///
    /// USB bridges often limit a single transfer (typically 64 KiB or 128 KiB): the limit is read from
    /// the OS at open time and MaxTransferBytes is lowered to it.
    /// </summary>
    internal sealed class OpticalDrive : IDisposable
    {
        public const int SectorSize = 2048;

        /// <summary>HRESULT_FROM_WIN32(ERROR_ACCESS_DENIED), as stored in ScsiResult.HResult (also for EACCES/EPERM on Linux).</summary>
        public const int AccessDeniedHResult = unchecked((int)0x80070005);

        private readonly DriveIo _io;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

        /// <summary>Largest data transfer this object accepts (buffer size, limited by the adapter).</summary>
        public int MaxTransferBytes { get; private set; }
        /// <summary>The adapter's own limit, or 0 if the OS did not say.</summary>
        public int AdapterMaxTransferBytes { get { return _io.AdapterMaxTransferBytes; } }
        public string DeviceId { get; private set; }
        public DriveEntry Info { get; private set; }

        private OpticalDrive(DriveIo io, string id, int maxTransferBytes, DriveEntry info)
        {
            _io = io;
            DeviceId = id;
            int adapterMax = io.AdapterMaxTransferBytes;
            MaxTransferBytes = adapterMax > 0 ? Math.Min(maxTransferBytes, adapterMax) : maxTransferBytes;
            Info = info;
        }

        /// <summary>What to tell the user when the OS refuses access to the drive.</summary>
        public static string AccessDeniedText(string deviceId)
        {
            if (OperatingSystem.IsWindows())
                return "Windows refused SCSI commands on drive " + deviceId + " (access denied). Run xISOBurn as administrator.";
            return "Linux refused SCSI commands on " + deviceId + " (permission denied). Add your user to the group that owns the " +
                   "drive (ls -l " + deviceId + "; usually cdrom: sudo usermod -aG cdrom $USER, then log in again), or run xISOBurn with sudo.";
        }

        /// <summary>Every optical drive, with the model and bus when the OS tells them.</summary>
        public static Task<IReadOnlyList<DriveEntry>> FindAsync()
        {
            List<DriveEntry> list = OperatingSystem.IsWindows() ? WindowsDriveIo.Find() : LinuxDriveIo.Find();
            return Task.FromResult<IReadOnlyList<DriveEntry>>(list);
        }

        /// <summary>Opens the drive. Throws UnauthorizedAccessException if the OS refuses pass-through.</summary>
        public static async Task<OpticalDrive> OpenAsync(string deviceId, int maxTransferBytes)
        {
            DriveEntry info;
            DriveIo io = OperatingSystem.IsWindows()
                ? (DriveIo)WindowsDriveIo.Open(deviceId, maxTransferBytes, out info)
                : LinuxDriveIo.Open(deviceId, maxTransferBytes, out info);
            var drive = new OpticalDrive(io, deviceId, maxTransferBytes, info);

            // TEST UNIT READY: "not ready" is fine (no disc), but an access-denied IOCTL means this user
            // may not send SCSI commands at all.
            var r = await drive.SendAsync(ScsiCommands.TestUnitReady(), 0, null, 0, 10);
            if (!r.IoctlOk && r.HResult == AccessDeniedHResult)
            {
                drive.Dispose();
                throw new UnauthorizedAccessException(AccessDeniedText(deviceId));
            }
            return drive;
        }

        /// <summary>Opens the first optical drive. Throws if there is none.</summary>
        public static async Task<OpticalDrive> FindAndOpenAsync(int maxTransferBytes)
        {
            var devices = await FindAsync();
            if (devices.Count == 0)
                throw new InvalidOperationException("No optical drive found.");
            return await OpenAsync(devices[0].Id, maxTransferBytes);
        }

        // ------------------------------------------------------------ eject

        /// <summary>
        /// Ejects the disc (part of what the shared engine expects of a drive): releases the exclusive
        /// access and the tray lock of the copy, then asks the OS, and if that fails sends START STOP UNIT
        /// with LoEj. Returns null when the disc went out, or why not.
        /// </summary>
        public async Task<string> EjectAsync()
        {
            EndExclusive();
            string os = _io.EjectMedia();
            if (os == null) return null;
            await SendAsync(ScsiCommands.PreventAllowMediumRemoval(false), 0, null, 0, 10);
            var r = await SendAsync(ScsiCommands.Eject(), 0, null, 0, 30);
            return r.Success ? null : os + "; SCSI: " + r.Describe();
        }

        // ------------------------------------------------------------ exclusive use during a copy

        /// <summary>
        /// For a copy or a scan: exclusive access, so other programs cannot send their own commands to the
        /// drive in the middle of slow retries, and a locked tray, so a press of the eject button does not
        /// cut the rescue. Best effort: returns what was done, or why not, for the log. Undone by
        /// EndExclusive (or when the drive is closed).
        /// </summary>
        public string BeginExclusive() { return _io.BeginExclusive(); }

        /// <summary>Releases what BeginExclusive took. Safe to call more than once.</summary>
        public void EndExclusive() { _io.EndExclusive(); }

        // ------------------------------------------------------------ commands

        /// <summary>
        /// READ(10) of 'count' sectors into buf, split into transfers the adapter accepts (USB bridges
        /// often take at most 64 KiB at once). True if every sector came back.
        /// </summary>
        public async Task<bool> ReadSectorsAsync(long lba, int count, byte[] buf, uint timeoutSeconds)
        {
            int perRead = Math.Max(1, MaxTransferBytes / SectorSize);
            int done = 0;
            while (done < count)
            {
                int n = Math.Min(perRead, count - done);
                var r = await SendAsync(ScsiCommands.Read10((uint)(lba + done), n), n * SectorSize, buf, done * SectorSize, timeoutSeconds);
                if (!r.Success || r.DataLength != n * SectorSize) return false;
                done += n;
            }
            return true;
        }

        /// <summary>
        /// Sends a CDB. If dataLength > 0 it is a read command (DATA IN) and the data is copied to
        /// dest[destOffset..]. Never throws: errors come back in the ScsiResult.
        /// </summary>
        public async Task<ScsiResult> SendAsync(byte[] cdb, int dataLength, byte[] dest, int destOffset, uint timeoutSeconds)
        {
            if (cdb.Length == 0 || cdb.Length > 16) throw new ArgumentException("A CDB must be 1..16 bytes");
            if (dataLength < 0 || dataLength > MaxTransferBytes) throw new ArgumentOutOfRangeException("dataLength");

            await _gate.WaitAsync();
            try
            {
                var result = _io.Send(cdb, dataLength, dest, destOffset, timeoutSeconds, null);

                // A CHECK CONDITION without sense data: ask for it explicitly (REQUEST SENSE, 0x03).
                if (!result.Success && result.IoctlOk && result.Sense == null && cdb[0] != 0x03)
                {
                    var sense = new byte[18];
                    var rs = _io.Send(ScsiCommands.RequestSense(18), 18, sense, 0, 10, null);
                    if (rs.Success && rs.DataLength >= 8)
                    {
                        var parsed = SenseInfo.Parse(sense, rs.DataLength);
                        if (parsed != null && parsed.Key != 0)
                        {
                            parsed.FromRequestSense = true;
                            result.Sense = parsed;
                        }
                    }
                }
                return result;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Sends a CDB that carries data TO the drive (DATA OUT), e.g. MODE SELECT.</summary>
        public async Task<ScsiResult> SendOutAsync(byte[] cdb, byte[] data, uint timeoutSeconds)
        {
            if (cdb.Length == 0 || cdb.Length > 16) throw new ArgumentException("A CDB must be 1..16 bytes");
            if (data == null || data.Length == 0 || data.Length > MaxTransferBytes) throw new ArgumentOutOfRangeException("data");
            await _gate.WaitAsync();
            try
            {
                return _io.Send(cdb, 0, null, 0, timeoutSeconds, data);
            }
            finally
            {
                _gate.Release();
            }
        }

        public void Dispose()
        {
            _io.Dispose();
        }
    }
}
