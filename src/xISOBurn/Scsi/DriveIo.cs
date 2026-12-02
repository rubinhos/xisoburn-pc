using System;

namespace xISOBurn.Scsi
{
    /// <summary>
    /// What OpticalDrive needs from the operating system: one SCSI command at a time, plus the drive
    /// controls that each OS does its own way (exclusive use, tray lock, eject). WindowsDriveIo uses
    /// DeviceIoControl on \\.\E:, LinuxDriveIo uses the SG_IO ioctl on /dev/sr0. Calls are never made
    /// at the same time (OpticalDrive serializes them).
    /// </summary>
    internal abstract class DriveIo : IDisposable
    {
        /// <summary>The adapter's largest single transfer in bytes (whole sectors), or 0 if the OS did not say.</summary>
        public int AdapterMaxTransferBytes { get; protected set; }

        /// <summary>
        /// Sends a CDB. dataLength > 0 with outData == null: DATA IN, copied to dest[destOffset..].
        /// outData != null: DATA OUT. Neither: no data. Never throws: errors come back in the ScsiResult.
        /// </summary>
        public abstract ScsiResult Send(byte[] cdb, int dataLength, byte[] dest, int destOffset, uint timeoutSeconds, byte[] outData);

        /// <summary>Asks the OS to eject the disc. Null when it went out, otherwise why not ("Linux: ...").</summary>
        public abstract string EjectMedia();

        /// <summary>Exclusive use and a locked tray, best effort. Returns what was done, or why not, for the log.</summary>
        public abstract string BeginExclusive();

        /// <summary>Releases what BeginExclusive took. Safe to call more than once.</summary>
        public abstract void EndExclusive();

        public abstract void Dispose();
    }
}
