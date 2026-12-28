using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using xISOBurn.Bluray;
using xISOBurn.Core;
using xISOBurn.Scsi;
using xISOBurn.Util;

namespace xISOBurn.Web
{
    /// <summary>Result of an action asked from the web page: Ok, or why it was refused.</summary>
    internal sealed class Reply
    {
        public bool Ok;
        public string Message;

        public static Reply Done(string message) { return new Reply { Ok = true, Message = message }; }
        public static Reply Refused(string message) { return new Reply { Ok = false, Message = message }; }
    }

    /// <summary>
    /// The app without a screen: the drive list, the disc, and the buttons of the Windows app (Detect
    /// disc, Copy / resume, Pause / cancel, Retry failed, Scan disc, Eject) as methods the web page calls.
    /// Long operations run in the background; the page reads the state (Status, Progress, DiscText...)
    /// on every refresh. One operation at a time, like the window.
    /// </summary>
    internal sealed class CopyService : IDisposable
    {
        private const int MaxLogLines = 400;
        private static readonly TimeSpan DrivePollInterval = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan AwakePulse = TimeSpan.FromSeconds(30);

        private readonly object _lock = new object();
        private readonly LinkedList<string> _logLines = new LinkedList<string>();
        private readonly Timer _pollTimer;
        private Timer _awakeTimer;

        private OpticalDrive _drive;
        private DiscProbe _probe;
        private CancellationTokenSource _cts;
        private volatile bool _busy, _running, _closing;
        private int _polling;
        private string _rescueLine = "";
        private bool _refusalShown;

        public string Folder { get; private set; }
        public Logger Log { get; private set; }

        // ------------------------------------------------------------ state shown by the page

        private volatile List<DriveEntry> _drives = new List<DriveEntry>();
        public IReadOnlyList<DriveEntry> Drives { get { return _drives; } }
        public volatile string SelectedId;
        public bool Busy { get { return _busy; } }
        /// <summary>A copy or a scan that "Pause / cancel" can stop.</summary>
        public bool Running { get { return _running; } }
        public volatile string Status = "Choose the drive, insert a disc and choose \"Detect disc\", then \"Copy / resume\".";
        public volatile string ProgressText = "";
        /// <summary>0..1 of the disc read (the current copy), or -1 when there is no copy.</summary>
        public double Fraction = -1;
        public volatile string DiscText = "";
        public long FailedSectors;

        public CopyService(string folder)
        {
            Folder = folder;
            Directory.CreateDirectory(folder);
            Log = new Logger(folder, "xisoburn-web", AddLine);
            _pollTimer = new Timer(_ => Poll(), null, TimeSpan.Zero, DrivePollInterval);
        }

        private void AddLine(string line)
        {
            string stamped = DateTime.Now.ToString("HH:mm:ss") + "  " + line;
            lock (_logLines)
            {
                _logLines.AddLast(stamped);
                while (_logLines.Count > MaxLogLines) _logLines.RemoveFirst();
            }
            // Also to stdout: the systemd journal keeps it (journalctl -u xisoburn-web).
            try { Console.Out.WriteLine(stamped); } catch (Exception) { }
        }

        public List<string> LogTail()
        {
            lock (_logLines) return new List<string>(_logLines);
        }

        public CopyConfig LoadConfig()
        {
            string msg;
            return CopyConfig.Load(Folder, out msg);
        }

        // ------------------------------------------------------------ drives

        /// <summary>USB drives come and go and a disc's label appears when it is inserted: list again while idle.</summary>
        private void Poll()
        {
            if (_busy || _closing || Interlocked.Exchange(ref _polling, 1) != 0) return;
            Task.Run(async () =>
            {
                try { await RefreshDrivesAsync(true); }
                catch (Exception ex) { Log.Info("Could not list the optical drives: " + ex.Message); }
                finally { _polling = 0; }
            });
        }

        public async Task RefreshDrivesAsync(bool quiet)
        {
            if (_busy) return;
            var drives = (await OpticalDrive.FindAsync()).ToList();
            var old = _drives;
            bool changed = !drives.Select(d => d.ToString()).SequenceEqual(old.Select(d => d.ToString()));
            if (quiet && !changed) return;

            string wanted = SelectedId ?? LoadConfig().DriveId;
            var chosen = drives.FirstOrDefault(d => string.Equals(d.Id, wanted, StringComparison.OrdinalIgnoreCase)) ?? drives.FirstOrDefault();
            lock (_lock)
            {
                if (_busy) return;
                _drives = drives;
                SelectedId = chosen != null ? chosen.Id : null;
                if (_drive != null && !string.Equals(_drive.DeviceId, SelectedId, StringComparison.OrdinalIgnoreCase)) CloseDrive();
            }
            if (drives.Count == 0)
            {
                if (!quiet || changed)
                {
                    Status = "No optical drive found. Connect the drive (USB); the list refreshes by itself.";
                    Log.Info("No optical drive found." + (OperatingSystem.IsLinux() ? " (Looked for /dev/sr*.)" : ""));
                }
            }
            else
            {
                Log.Info("Optical drives: " + string.Join(" | ", drives));
            }
        }

        public Reply Select(string id)
        {
            lock (_lock)
            {
                if (_busy) return Refused();
                var entry = _drives.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
                if (entry == null) return Reply.Refused("Drive " + id + " is not connected any more.");
                if (string.Equals(SelectedId, entry.Id, StringComparison.OrdinalIgnoreCase)) return Reply.Done("");
                SelectedId = entry.Id;
                if (_drive != null) CloseDrive();
                _probe = null;
                FailedSectors = 0;
                _rescueLine = "";
                DiscText = "";
                Fraction = -1;
                ProgressText = "";
            }
            var cfg = LoadConfig();
            if (!string.Equals(cfg.DriveId, id, StringComparison.OrdinalIgnoreCase))
            {
                cfg.DriveId = id;
                cfg.Save(Folder);
            }
            Status = "Drive " + id + " chosen. Insert a disc and choose \"Detect disc\".";
            return Reply.Done("");
        }

        private async Task<bool> EnsureDriveAsync()
        {
            string id = SelectedId;
            if (id == null)
            {
                Status = "No optical drive selected. Connect the drive; the list refreshes by itself.";
                return false;
            }
            if (_drive != null) return true;
            try
            {
                _drive = await OpticalDrive.OpenAsync(id, CopyConfig.MaxSectorsPerRead * OpticalDrive.SectorSize);
                Log.Info("Drive opened: " + _drive.Info +
                         (_drive.AdapterMaxTransferBytes > 0 ? " | largest transfer " + (_drive.AdapterMaxTransferBytes / 1024) + " KiB" : ""));
                return true;
            }
            catch (UnauthorizedAccessException ex)
            {
                Log.Info("Could not open the drive: " + ex.Message);
                Status = ex.Message;
                return false;
            }
            catch (Exception ex)
            {
                Log.Info("Could not open the drive: 0x" + ex.HResult.ToString("X8") + " " + ex.Message);
                Status = "Could not open drive " + id + " (see the log).";
                return false;
            }
        }

        private void CloseDrive()
        {
            var d = _drive;
            _drive = null;
            if (d != null) d.Dispose();
        }

        // ------------------------------------------------------------ the buttons

        private static Reply Refused()
        {
            return Reply.Refused("xISOBurn is busy with the drive. Wait for it, or choose \"Pause / cancel\".");
        }

        /// <summary>Starts a long operation in the background if nothing else is running.</summary>
        private Reply Begin(Func<Task> work, string what)
        {
            lock (_lock)
            {
                if (_closing) return Reply.Refused("xISOBurn is shutting down.");
                if (_busy) return Refused();
                _busy = true;
            }
            Task.Run(async () =>
            {
                try { await work(); }
                catch (Exception ex)
                {
                    Log.Info("ERROR while " + what + ": " + ex);
                    Status = "Error: " + ex.Message;
                }
                finally
                {
                    _running = false;
                    _busy = false;
                }
            });
            return Reply.Done("");
        }

        public Reply Detect() { return Begin(DetectFlowAsync, "detecting"); }
        /// <param name="useMmbd">The answer to the MakeMKV question (MmbdOffer): true, false, or null when it was not asked.</param>
        public Reply Copy(bool? useMmbd = null) { return Begin(() => RescueFlowAsync(false, useMmbd), "copying"); }
        public Reply Retry(bool? useMmbd = null)
        {
            if (Interlocked.Read(ref FailedSectors) == 0) return Reply.Refused("There are no failed sectors to retry. Detect the disc first.");
            return Begin(() => RescueFlowAsync(true, useMmbd), "copying");
        }

        /// <summary>
        /// MakeMKV's libmmbd, when the detected disc uses BD+ and the library is on this machine: the page
        /// then asks whether to use it before a copy. Null otherwise (nothing to ask).
        /// </summary>
        public MmbdLibrary MmbdOffer()
        {
            var probe = _probe;
            if (probe == null || !probe.Bdplus || !probe.Aacs || !LoadConfig().DecryptBluray) return null;
            string searched;
            return MmbdLocator.Find(out searched);
        }
        public Reply Scan() { return Begin(ScanFlowAsync, "scanning"); }
        public Reply Eject() { return Begin(EjectFlowAsync, "ejecting"); }

        public Reply Cancel()
        {
            var cts = _cts;
            if (cts == null || cts.IsCancellationRequested) return Reply.Refused("Nothing to pause.");
            cts.Cancel();
            Status = "Pausing... (finishing the current block)";
            Log.Info("Pause / cancel chosen.");
            return Reply.Done("");
        }

        public Reply SaveSettings(CopyConfig cfg)
        {
            if (_busy) return Refused();
            cfg.Save(Folder);
            string msg;
            cfg = CopyConfig.Load(Folder, out msg); // normalises the values exactly as a run will see them
            Log.Info("Settings saved: " + cfg.Describe());
            Status = "Settings saved. They apply from the next run.";
            if (_probe != null) Task.Run(CheckPreviousRescueAsync);
            return Reply.Done("Settings saved. They apply from the next run.");
        }

        // ------------------------------------------------------------ detect

        private async Task DetectFlowAsync()
        {
            bool ok = await DetectAsync(20);
            if (ok) Status = "Disc detected. Choose \"Copy / resume\".";
            else if (_drive != null) Status = "No disc detected (see the log).";
        }

        private async Task<bool> DetectAsync(uint timeout)
        {
            if (!await EnsureDriveAsync()) return false;
            var lookup = new CdLookup
            {
                CacheFolder = Path.Combine(Folder, "cdinfo"),
                Online = LoadConfig().CdLookupOnline,
            };
            Status = "Detecting the disc...";
            _probe = await DiscProbe.RunAsync(_drive, timeout, Log, lookup);
            if (!_probe.Ready && _probe.NotReadyReason.Contains("IOCTL"))
                CloseDrive(); // the handle may have gone stale (USB drive unplugged); reopen next time
            await CheckPreviousRescueAsync();
            return _probe.Ready && _probe.TotalSectors > 0;
        }

        private async Task CheckPreviousRescueAsync()
        {
            Interlocked.Exchange(ref FailedSectors, 0);
            _rescueLine = "";
            var probe = _probe;
            if (probe != null && probe.Ready && probe.TotalSectors > 0)
            {
                var cfg = LoadConfig();
                string mapName = RescueJob.BaseNameFor(cfg, probe) + ".map";
                long total = probe.TotalSectors;
                SectorStateMap map = null;
                try
                {
                    var store = await RescueJob.OpenStoreAsync(cfg, probe, Folder);
                    string text = await store.ReadTextAsync(mapName);
                    if (text != null)
                    {
                        string reason;
                        map = SectorStateMap.Parse(text, total, out reason);
                    }
                }
                catch (Exception ex)
                {
                    Log.Info("Could not read the previous map: " + ex.Message);
                }
                if (map != null)
                    SetRescueState(map.Count(SectorState.Ok), map.Count(SectorState.Bad), map.Count(SectorState.Pending),
                                   map.Count(SectorState.Untried), total);
            }
            ShowDisc();
        }

        private void SetRescueState(long ok, long bad, long pending, long untried, long total)
        {
            long failed = bad + pending;
            Interlocked.Exchange(ref FailedSectors, failed);
            _rescueLine = "Previous rescue: " + (ok * 100.0 / total).ToString("0.000") + "% read" +
                          (failed > 0 ? ", " + failed.ToString("N0") + " failed sector(s)" : "") +
                          (untried > 0 ? ", " + untried.ToString("N0") + " not tried" : "") +
                          (untried == 0 && failed == 0 ? " (complete)" : "");
            Log.Info(_rescueLine);
        }

        private void ShowDisc()
        {
            var probe = _probe;
            if (probe == null) { DiscText = ""; return; }
            string text = string.Join("\n", probe.Describe());
            if (_rescueLine.Length > 0) text += "\n" + _rescueLine;
            DiscText = text;
        }

        // ------------------------------------------------------------ copy

        private async Task RescueFlowAsync(bool extraRetryPass, bool? useMmbd)
        {
            bool awake = false;
            MmbdBdplus mmbd = null;
            try
            {
                // Reload the config on every copy, so edits made in config.json take effect.
                string msg;
                var cfg = CopyConfig.Load(Folder, out msg);
                Log.Info(msg);

                // Detect again: the disc may have been swapped since the last detection.
                if (!await DetectAsync((uint)cfg.TimeoutSeconds))
                {
                    if (_drive != null) Status = "No disc ready to copy (see the log).";
                    return;
                }

                // USB bridges often take at most 64 KiB per command.
                int maxSpr = Math.Max(1, _drive.MaxTransferBytes / OpticalDrive.SectorSize);
                if (cfg.SectorsPerRead > maxSpr)
                {
                    Log.Info("Sectors per read lowered from " + cfg.SectorsPerRead + " to " + maxSpr + ": the drive's connection accepts at most " +
                             (_drive.MaxTransferBytes / 1024) + " KiB per read.");
                    cfg.SectorsPerRead = maxSpr;
                }

                // BD+ with MakeMKV's library, as answered on the page. It reads the disc itself, so before
                // the copy takes the drive exclusively.
                mmbd = await PrepareMmbdAsync(cfg, useMmbd);

                KeepAwake(true);
                BeginExclusiveUse();
                awake = true;
                _cts = new CancellationTokenSource();
                _running = true;
                var probe = _probe;
                Status = "Copying to " + CopyStore.Resolve(cfg.OutputFolder) +
                         (probe.Cpst == 1 && cfg.DecryptCss ? " (CSS disc: decrypting the video)" : "") +
                         (probe.Aacs && cfg.DecryptBluray ? " (AACS disc: decrypting with the key files, see the log)" : "") +
                         "... \"Pause / cancel\" stops it; progress is kept.";
                Fraction = 0;
                _refusalShown = false;

                var progress = new Progress<RescueProgress>(UpdateProgress);
                var job = new RescueJob(_drive, probe, cfg, Log, Folder, extraRetryPass) { ExternalBdplus = mmbd };
                var result = await job.RunAsync(progress, _cts.Token);

                SetRescueState(result.Ok, result.Bad, result.Pending, result.Untried, probe.TotalSectors);
                ShowDisc();

                string counts = result.Ok.ToString("N0") + " ok, " + result.Bad.ToString("N0") + " bad, " +
                                result.Pending.ToString("N0") + " pending, " + result.Untried.ToString("N0") + " not tried";
                string status;
                if (extraRetryPass && !result.Cancelled && result.Error == null)
                    status = "Retry done: recovered " + result.RecoveredThisRun.ToString("N0") + " of " +
                             result.RetriedThisRun.ToString("N0") + " sector(s); " + (result.Bad + result.Pending).ToString("N0") +
                             " still failed." + (result.Sha256 != null ? " SHA-256 " + result.Sha256 : "");
                else if (result.Finished)
                    status = "Finished: " + counts + "." +
                             (result.Hashes != null ? " " + result.Hashes.Describe() + " (also in the .hashes file, to compare with redump.org)."
                                                    : result.Sha256 != null ? " SHA-256 " + result.Sha256 : "") +
                             (result.Bad > 0 ? " \"Retry failed\" tries the bad sectors once more." : "");
                else if (result.Cancelled)
                    status = "Paused: " + counts + ". Choose \"Copy / resume\" to continue.";
                else if (result.Error != null)
                    status = "Stopped: " + result.Error + " (" + counts + ")";
                else
                    status = "Range done: " + counts + ".";
                if (result.CssDecrypting)
                    status += " CSS: " + result.CssDescrambled.ToString("N0") + " sector(s) decrypted" +
                              (result.CssLeftScrambled > 0 ? ", " + result.CssLeftScrambled.ToString("N0") + " left scrambled (see the log)" : "") + ".";
                if (result.BlurayDecrypting)
                    status += " Blu-ray: " + result.BlurayUnitsDecrypted.ToString("N0") + " unit(s) decrypted" +
                              (result.BlurayUnitsFailed > 0 ? ", " + result.BlurayUnitsFailed.ToString("N0") + " not decrypted (see the log)" : "") + "." +
                              (result.BdplusMissing ? " BD+ not applied: the video has errors in the clips it protects (the log says which BD+ files to upload under \"Blu-ray keys\")." : "");
                else if (probe.Aacs && cfg.DecryptBluray)
                    status += " Blu-ray: not decrypted (no usable keys; see the log and \"Blu-ray keys\").";
                if (result.RefusedThisRun >= RescueJob.RefusalNoticeAfter)
                    status += " " + RefusalMessage(result.RefusedThisRun);
                if (result.Ejected)
                    status += " The disc was ejected.";
                Status = status;
                Log.Info("Status: " + status);
            }
            finally
            {
                if (awake) { KeepAwake(false); EndExclusiveUse(); }
                if (mmbd != null) mmbd.Dispose();
                var cts = _cts;
                _cts = null;
                if (cts != null) cts.Dispose();
            }
        }

        /// <summary>
        /// MakeMKV's libmmbd for this copy when the page's answer was yes and the disc uses BD+: MakeMKV reads
        /// the disc's BD+ now (minutes). Null: the built-in BD+ only.
        /// </summary>
        private async Task<MmbdBdplus> PrepareMmbdAsync(CopyConfig cfg, bool? useMmbd)
        {
            var probe = _probe;
            if (probe == null || !probe.Bdplus || !probe.Aacs || !cfg.DecryptBluray) return null;
            string searched;
            var lib = MmbdLocator.Find(out searched);
            if (lib == null)
            {
                Log.Info("BD+: MakeMKV's library (libmmbd) was not found; the built-in BD+ is used. Looked in: " + searched + ".");
                return null;
            }
            if (useMmbd != true)
            {
                Log.Info("BD+: " + lib + " is installed but not used for this copy" +
                         (useMmbd == false ? " (declined)." : " (the disc was not detected before the copy, so the page could not ask: choose \"Detect disc\", then copy)."));
                return null;
            }
            var mmbd = new MmbdBdplus(lib) { DiscPath = MmbdBdplus.DiscPathFor(_drive.DeviceId) };
            Status = "MakeMKV is reading the disc's BD+ (a few minutes)... the copy starts after it.";
            Log.Info("BD+: MakeMKV is reading the disc at " + mmbd.DiscPath + "...");
            int titles = probe.BdIndex != null ? probe.BdIndex.Titles : 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string why;
            try { why = await Task.Run(() => mmbd.Prepare(titles)); }
            catch (Exception ex) { why = ex.GetType().Name + ": " + ex.Message; }
            Log.Info("BD+: " + mmbd.Name + ": " + mmbd.Details + " (" + sw.Elapsed.TotalSeconds.ToString("0") + " s).");
            if (why != null)
            {
                Log.Info("BD+: MakeMKV's library could not be used: " + why + ". The built-in BD+ is used.");
                mmbd.Dispose();
                return null;
            }
            return mmbd;
        }

        private void UpdateProgress(RescueProgress p)
        {
            double okPct = p.Total > 0 ? p.Ok * 100.0 / p.Total : 0;
            double phasePct = p.PhaseTotal > 0 ? p.PhaseDone * 100.0 / p.PhaseTotal : 100;
            Fraction = Math.Max(0, Math.Min(1, okPct / 100));
            ProgressText =
                p.Phase + ": " + p.PhaseDone.ToString("N0") + " / " + p.PhaseTotal.ToString("N0") + " (" + phasePct.ToString("0.0") + "%) | LBA " + p.CurrentLba.ToString("N0") + "\n" +
                "Speed: " + (p.BytesPerSecond / 1048576.0).ToString("0.00") + " MiB/s | Elapsed: " + RescueJob.FormatTime(p.Elapsed) +
                " | Phase remaining: " + (p.Remaining.HasValue ? RescueJob.FormatTime(p.Remaining.Value) : "-") + "\n" +
                "Disc: " + okPct.ToString("0.000") + "% read | bad " + p.Bad.ToString("N0") + " | pending " + p.Pending.ToString("N0") +
                " | not tried " + p.Untried.ToString("N0") +
                (p.Refused > 0 ? " | refused " + p.Refused.ToString("N0") : "");
            if (p.Refused >= RescueJob.RefusalNoticeAfter && !_refusalShown)
            {
                _refusalShown = true;
                Status = RefusalMessage(p.Refused) + " \"Pause / cancel\" stops the copy.";
            }
        }

        private string RefusalMessage(long refused)
        {
            var probe = _probe;
            return "The drive refused " + refused.ToString("N0") + " read(s) at once: that is copy protection or a " +
                   "region mismatch, not disc damage" +
                   (probe != null && probe.Cpst == 1 ? " (check the CSS section of the log: the disc's region must match the drive's region)" : "") +
                   ". Retrying will not recover those sectors.";
        }

        // ------------------------------------------------------------ scan and eject

        private async Task ScanFlowAsync()
        {
            bool awake = false;
            try
            {
                var cfg = LoadConfig();
                if (!await DetectAsync((uint)cfg.TimeoutSeconds))
                {
                    if (_drive != null) Status = "No disc ready to scan (see the log).";
                    return;
                }
                KeepAwake(true);
                BeginExclusiveUse();
                awake = true;
                _cts = new CancellationTokenSource();
                _running = true;
                Status = "Scanning (reads ~90 spots once each, writes nothing)... \"Pause / cancel\" stops it.";
                var progress = new Progress<string>(s => ProgressText = s);
                var scan = new DiscScan(_drive, _probe, Log, (uint)cfg.TimeoutSeconds);
                Status = await scan.RunAsync(progress, _cts.Token);
            }
            catch (OperationCanceledException)
            {
                Status = "Scan cancelled.";
            }
            finally
            {
                if (awake) { KeepAwake(false); EndExclusiveUse(); }
                var cts = _cts;
                _cts = null;
                if (cts != null) cts.Dispose();
            }
        }

        private async Task EjectFlowAsync()
        {
            if (!await EnsureDriveAsync()) return;
            string why = await _drive.EjectAsync();
            if (why == null)
            {
                Log.Info("Drive " + _drive.DeviceId + ": disc ejected.");
                Status = "Disc ejected.";
                _probe = null;
                _rescueLine = "";
                Interlocked.Exchange(ref FailedSectors, 0);
                DiscText = "";
                Fraction = -1;
                ProgressText = "";
            }
            else
            {
                Log.Info("Drive " + _drive.DeviceId + ": could not eject: " + why);
                Status = "Could not eject the disc (see the log).";
            }
        }

        // ------------------------------------------------------------ drive use during a run

        private void BeginExclusiveUse()
        {
            if (_drive == null) return;
            try { Log.Info("Drive " + _drive.DeviceId + ": " + _drive.BeginExclusive() + "."); }
            catch (Exception ex) { Log.Info("Drive: exclusive access not available: " + ex.Message); }
        }

        private void EndExclusiveUse()
        {
            if (_drive == null) return;
            try { _drive.EndExclusive(); Log.Info("Drive " + _drive.DeviceId + ": released (tray unlocked)."); }
            catch (Exception ex) { Log.Info("Drive: could not release the exclusive access: " + ex.Message); }
        }

        /// <summary>
        /// Keeps the machine awake during a run. Linux: a systemd-inhibit lock (thread-independent).
        /// Windows: the run hops between pool threads, so instead of the per-thread ES_CONTINUOUS state the
        /// idle timer is reset every 30 s.
        /// </summary>
        private void KeepAwake(bool on)
        {
            if (OperatingSystem.IsWindows())
            {
                if (on && _awakeTimer == null) _awakeTimer = new Timer(_ => HostSystem.ResetIdleTimer(), null, TimeSpan.Zero, AwakePulse);
                if (!on && _awakeTimer != null) { _awakeTimer.Dispose(); _awakeTimer = null; }
                return;
            }
            string note = HostSystem.KeepAwake(on);
            if (note != null) Log.Info(note);
        }

        // ------------------------------------------------------------ shutdown

        /// <summary>Pauses a running copy (so its map is saved) and releases the drive. Waits up to 30 s.</summary>
        public async Task ShutdownAsync()
        {
            _closing = true;
            _pollTimer.Dispose();
            var cts = _cts;
            if (cts != null && !cts.IsCancellationRequested)
            {
                Log.Info("Stopping: pausing the copy so it can resume later.");
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            }
            for (int i = 0; i < 300 && _busy; i++) await Task.Delay(100);
            KeepAwake(false);
            lock (_lock) CloseDrive();
        }

        public void Dispose()
        {
            _pollTimer.Dispose();
            if (_awakeTimer != null) _awakeTimer.Dispose();
            lock (_lock) CloseDrive();
        }
    }
}
