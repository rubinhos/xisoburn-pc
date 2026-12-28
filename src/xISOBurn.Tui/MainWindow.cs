using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using xISOBurn.Bluray;
using xISOBurn.Core;
using xISOBurn.Scsi;
using xISOBurn.Util;

namespace xISOBurn
{
    /// <summary>
    /// The main screen: the same buttons and flow as the Windows app (Detect disc, Copy / resume, Pause,
    /// Retry failed, Scan disc, Settings, Blu-ray keys) with a drive list and the destination folder.
    ///
    /// Threading: copies, scans and detection run on worker threads; every change to the screen goes
    /// through Ui(), which runs it on the Terminal.Gui main loop. Modal dialogs open from button handlers,
    /// which already run there.
    /// </summary>
    internal sealed class MainWindow : Window
    {
        private const int MaxUiLines = 3000;
        private static readonly TimeSpan DrivePollInterval = TimeSpan.FromSeconds(3);

        private readonly IApplication _app;
        private readonly string _title;
        /// <summary>Settings, logs and Blu-ray keys: %LOCALAPPDATA%\xISOBurn or ~/.local/share/xISOBurn (same as the Windows app).</summary>
        private readonly string _folder = AppPaths.DataFolder;
        private readonly Logger _log;

        private OpticalDrive _drive;
        private DiscProbe _probe;
        private CancellationTokenSource _cts;
        private volatile bool _busy;
        private volatile bool _closing;
        private bool _quitConfirmed;
        private long _failedSectors;
        private string _rescueLine = "";
        private bool _refusalShown;
        private bool _accessHelpShown;

        private List<DriveEntry> _drives = new List<DriveEntry>();
        /// <summary>The chosen drive's id, kept in step with the list (read by the worker threads).</summary>
        private volatile string _selectedId;
        private bool _fillingDrives;
        private int _polling;

        // Controls
        private readonly ObservableCollection<string> _driveItems = new ObservableCollection<string>();
        private readonly ObservableCollection<string> _logLines = new ObservableCollection<string>();
        private readonly ListView _driveList = new ListView();
        private readonly Button _refreshButton = new Button { Text = "Re_fresh" };
        private readonly View _destLabel = TextBlock.Create(false);
        private readonly Button _destButton = new Button { Text = "C_hange..." };
        private readonly Button _detectButton = new Button { Text = "_Detect disc" };
        private readonly Button _copyButton = new Button { Text = "_Copy / resume" };
        private readonly Button _cancelButton = new Button { Text = "_Pause / cancel", Enabled = false };
        private readonly Button _retryButton = new Button { Text = "_Retry failed", Enabled = false };
        private readonly Button _scanButton = new Button { Text = "_Scan disc" };
        private readonly Button _settingsButton = new Button { Text = "Se_ttings..." };
        private readonly Button _keysButton = new Button { Text = "_Blu-ray keys..." };
        private readonly Button _quitButton = new Button { Text = "_Quit" };
        private readonly View _discText = TextBlock.Create();
        private readonly ProgressBar _bar = new ProgressBar { ProgressBarFormat = ProgressBarFormat.SimplePlusPercentage };
        private readonly View _progressText = TextBlock.Create();
        private readonly View _statusText = TextBlock.Create();
        private readonly ListView _logList = new ListView();
        private readonly View _configText = TextBlock.Create(false);

        public MainWindow(IApplication app, string version)
        {
            _app = app;
            Directory.CreateDirectory(_folder);
            _title = "xISOBurn " + version + HostSystem.PrivilegeTag;
            Title = _title + " (Esc quits)";
            BuildLayout();

            _log = new Logger(_folder, "xisoburn", AddLine);
            _log.Info("xISOBurn " + version + " for the terminal (" + HostSystem.OsName + ", " +
                      System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription + ") started. Data folder: " + _folder);
            string hint = HostSystem.DetachHint();
            if (hint != null) _log.Info(hint);

            string msg;
            var cfg = CopyConfig.Load(_folder, out msg);
            _log.Info(msg);
            ShowConfig(cfg);
            SetStatus("Choose the drive, insert a disc and choose \"Detect disc\", then \"Copy / resume\".");

            OnClick(_refreshButton, () => Start(() => RefreshDrivesAsync(false)));
            OnClick(_destButton, ChooseDestination);
            OnClick(_detectButton, () => Start(DetectClickAsync));
            OnClick(_copyButton, () => Start(() => RunRescueAsync(false)));
            OnClick(_retryButton, () => Start(() => RunRescueAsync(true)));
            OnClick(_scanButton, () => Start(ScanAsync));
            OnClick(_cancelButton, CancelRun);
            OnClick(_settingsButton, OpenSettings);
            OnClick(_keysButton, () =>
            {
                using (var d = new KeysDialog(_app, BluRaySession.KeysFolder(_folder), _log)) _app.Run(d);
            });
            OnClick(_quitButton, RequestStop);
            _driveList.ValueChanged += (s, e) => { if (!_fillingDrives) OnDriveChosen(e.NewValue); };
            IsRunningChanging += OnQuitting;

            SetBusy(false, false);
            Start(() => RefreshDrivesAsync(false));
            // USB drives come and go, and a disc's label appears when it is inserted: refresh the list
            // while idle (sysfs on Linux, the drive letters on Windows; cheap either way).
            _app.AddTimeout(DrivePollInterval, () =>
            {
                if (!_busy && !_closing && Interlocked.Exchange(ref _polling, 1) == 0)
                    Task.Run(async () => { try { await RefreshDrivesAsync(true); } finally { _polling = 0; } });
                return !_closing;
            });
        }

        // ------------------------------------------------------------ plumbing

        /// <summary>Runs 'a' on the UI thread (now, if already there).</summary>
        private void Ui(Action a)
        {
            if (_app.MainThreadId == Environment.CurrentManagedThreadId) a();
            else _app.Invoke(a);
        }

        private static void OnClick(Button b, Action action)
        {
            b.Accepting += (s, e) =>
            {
                e.Handled = true;
                action();
            };
        }

        /// <summary>Starts a flow on a worker thread; an exception that escapes it goes to the log.</summary>
        private void Start(Func<Task> flow)
        {
            Task.Run(async () =>
            {
                try { await flow(); }
                catch (Exception ex) { _log.Info("ERROR: " + ex); SetStatus("Error: " + ex.Message); }
            });
        }

        private void SetStatus(string text)
        {
            Ui(() => { if (!_closing) _statusText.Text = text; });
        }

        // ------------------------------------------------------------ layout

        private void BuildLayout()
        {
            // One row per button row: no shadow line under the buttons.
            foreach (var b in new[] { _refreshButton, _destButton, _detectButton, _copyButton, _cancelButton, _retryButton,
                                      _scanButton, _settingsButton, _keysButton, _quitButton })
                b.ShadowStyle = ShadowStyles.None;

            var driveLabel = new Label { Text = "Drive:", X = 0, Y = 0 };
            _driveList.X = 14;
            _driveList.Y = 0;
            _driveList.Width = Dim.Fill(14);
            _driveList.Height = 2;
            _driveList.SetSource(_driveItems);
            _refreshButton.X = Pos.AnchorEnd();
            _refreshButton.Y = 0;

            var destCaption = new Label { Text = "Copies go to:", X = 0, Y = 2 };
            _destLabel.X = 14;
            _destLabel.Y = 2;
            _destLabel.Width = Dim.Fill(14);
            _destLabel.Height = 1;
            _destButton.X = Pos.AnchorEnd();
            _destButton.Y = 2;

            Row(3, _detectButton, _copyButton, _cancelButton, _retryButton);
            Row(4, _scanButton, _settingsButton, _keysButton, _quitButton);

            var disc = new FrameView { Title = "Disc", X = 0, Y = 5, Width = Dim.Fill(), Height = 6 };
            _discText.Width = Dim.Fill();
            _discText.Height = Dim.Fill();
            disc.Add(_discText);

            _bar.X = 0;
            _bar.Y = 11;
            _bar.Width = Dim.Fill();
            _bar.Height = 1;
            _progressText.X = 0;
            _progressText.Y = 12;
            _progressText.Width = Dim.Fill();
            _progressText.Height = 3;

            _statusText.X = 0;
            _statusText.Y = 15;
            _statusText.Width = Dim.Fill();
            _statusText.Height = 2;

            var log = new FrameView { Title = "Log", X = 0, Y = 17, Width = Dim.Fill(), Height = Dim.Fill(1) };
            _logList.Width = Dim.Fill();
            _logList.Height = Dim.Fill();
            _logList.SetSource(_logLines);
            log.Add(_logList);

            _configText.X = 0;
            _configText.Y = Pos.AnchorEnd(1);
            _configText.Width = Dim.Fill();
            _configText.Height = 1;

            Add(driveLabel, _driveList, _refreshButton, destCaption, _destLabel, _destButton,
                _detectButton, _copyButton, _cancelButton, _retryButton, _scanButton, _settingsButton, _keysButton, _quitButton,
                disc, _bar, _progressText, _statusText, log, _configText);
        }

        private static void Row(int y, params Button[] buttons)
        {
            for (int i = 0; i < buttons.Length; i++)
            {
                buttons[i].X = i == 0 ? (Pos)0 : Pos.Right(buttons[i - 1]) + 1;
                buttons[i].Y = y;
            }
        }

        private void ShowConfig(CopyConfig cfg)
        {
            Ui(() =>
            {
                _destLabel.Text = CopyStore.Resolve(cfg.OutputFolder);
                _configText.Text = cfg.Describe();
            });
        }

        // ------------------------------------------------------------ log

        private void AddLine(string line)
        {
            if (_closing) return;
            Ui(() =>
            {
                if (_closing) return;
                if (_logLines.Count >= MaxUiLines) _logLines.RemoveAt(0);
                _logLines.Add(line);
                // Follow the end, unless the user is reading the log.
                if (!_logList.HasFocus)
                {
                    _logList.Value = _logLines.Count - 1;
                    _logList.EnsureSelectedItemVisible();
                }
            });
        }

        // ------------------------------------------------------------ drives

        /// <summary>Lists the drives. 'quiet' (the idle poll): only touches the list when it changed.</summary>
        private async Task RefreshDrivesAsync(bool quiet)
        {
            if (_busy) return;
            IReadOnlyList<DriveEntry> drives;
            try { drives = await OpticalDrive.FindAsync(); }
            catch (Exception ex)
            {
                if (!quiet) _log.Info("Could not list the optical drives: " + ex.Message);
                return;
            }
            var names = drives.Select(d => d.ToString()).ToList();
            bool changed = !names.SequenceEqual(_drives.Select(d => d.ToString()));
            if (quiet && !changed) return;

            string wanted = _selectedId;
            if (wanted == null)
            {
                string msg;
                wanted = CopyConfig.Load(_folder, out msg).DriveId;
            }
            int select = 0;
            for (int i = 0; i < drives.Count; i++)
                if (string.Equals(drives[i].Id, wanted, StringComparison.OrdinalIgnoreCase)) { select = i; break; }

            Ui(() =>
            {
                if (_busy || _closing) return;
                _drives = drives.ToList();
                _fillingDrives = true;
                try
                {
                    _driveItems.Clear();
                    foreach (var n in names) _driveItems.Add(n);
                    _driveList.Value = _drives.Count > 0 ? select : (int?)null;
                }
                finally { _fillingDrives = false; }
                _selectedId = _drives.Count > 0 ? _drives[select].Id : null;
                if (_drive != null && !string.Equals(_drive.DeviceId, _selectedId, StringComparison.OrdinalIgnoreCase)) CloseDrive();
                SetBusy(false, false);
            });

            if (drives.Count == 0)
            {
                if (!quiet || changed)
                {
                    SetStatus("No optical drive found. Connect the drive (USB) and wait a moment, or choose \"Refresh\".");
                    _log.Info("No optical drive found." + (OperatingSystem.IsLinux() ? " (Looked for /dev/sr*.)" : ""));
                }
            }
            else
            {
                _log.Info("Optical drives: " + string.Join(" | ", drives));
            }
        }

        private void OnDriveChosen(int? index)
        {
            if (index == null || index.Value < 0 || index.Value >= _drives.Count) return;
            string id = _drives[index.Value].Id;
            if (string.Equals(id, _selectedId, StringComparison.OrdinalIgnoreCase)) return;
            _selectedId = id;
            if (_drive != null && !string.Equals(_drive.DeviceId, id, StringComparison.OrdinalIgnoreCase)) CloseDrive();
            _probe = null;
            _failedSectors = 0;
            _rescueLine = "";
            _discText.Text = "";
            SetBusy(false, false);
            string msg;
            var cfg = CopyConfig.Load(_folder, out msg);
            if (!string.Equals(cfg.DriveId, id, StringComparison.OrdinalIgnoreCase))
            {
                cfg.DriveId = id;
                cfg.Save(_folder);
            }
            _statusText.Text = "Drive " + id + " chosen. Insert a disc and choose \"Detect disc\".";
        }

        private async Task<bool> EnsureDriveAsync()
        {
            string id = _selectedId;
            if (id == null)
            {
                SetStatus("No optical drive selected. Connect the drive and choose \"Refresh\".");
                return false;
            }
            if (_drive != null) return true;
            try
            {
                _drive = await OpticalDrive.OpenAsync(id, CopyConfig.MaxSectorsPerRead * OpticalDrive.SectorSize);
                _log.Info("Drive opened: " + _drive.Info +
                          (_drive.AdapterMaxTransferBytes > 0 ? " | largest transfer " + (_drive.AdapterMaxTransferBytes / 1024) + " KiB" : ""));
                return true;
            }
            catch (UnauthorizedAccessException ex)
            {
                _log.Info("Could not open the drive: " + ex.Message);
                SetStatus(ex.Message);
                if (!_accessHelpShown)
                {
                    _accessHelpShown = true;
                    Ui(() => MessageBox.ErrorQuery(_app, "No access to the drive", ex.Message, true, "OK"));
                }
                return false;
            }
            catch (Exception ex)
            {
                _log.Info("Could not open the drive: 0x" + ex.HResult.ToString("X8") + " " + ex.Message);
                SetStatus("Could not open drive " + id + " (see log).");
                return false;
            }
        }

        private void CloseDrive()
        {
            var d = _drive;
            _drive = null;
            if (d != null) d.Dispose();
        }

        // ------------------------------------------------------------ busy state

        /// <summary>Marks the app busy at once (the flag) and updates the buttons on the UI thread.</summary>
        private void SetBusy(bool busy, bool running)
        {
            _busy = busy;
            Ui(() =>
            {
                if (_closing) return;
                bool haveDrive = _drives.Count > 0;
                _driveList.Enabled = !busy;
                _refreshButton.Enabled = !busy;
                _destButton.Enabled = !busy;
                _detectButton.Enabled = !busy && haveDrive;
                _copyButton.Enabled = !busy && haveDrive;
                _retryButton.Enabled = !busy && haveDrive && _failedSectors > 0;
                _scanButton.Enabled = !busy && haveDrive;
                _settingsButton.Enabled = !busy;
                _keysButton.Enabled = !busy;
                _cancelButton.Enabled = running;
            });
        }

        private void KeepAwake(bool on)
        {
            // Windows ties the "stay awake" state to the calling thread: use the long-lived UI thread.
            Ui(() =>
            {
                string note = HostSystem.KeepAwake(on);
                if (note != null) _log.Info(note);
            });
        }

        /// <summary>Exclusive access and a locked tray for the length of a copy or a scan (best effort).</summary>
        private void BeginExclusiveUse()
        {
            if (_drive == null) return;
            try { _log.Info("Drive " + _drive.DeviceId + ": " + _drive.BeginExclusive() + "."); }
            catch (Exception ex) { _log.Info("Drive: exclusive access not available: " + ex.Message); }
        }

        private void EndExclusiveUse()
        {
            if (_drive == null) return;
            try { _drive.EndExclusive(); _log.Info("Drive " + _drive.DeviceId + ": released (tray unlocked)."); }
            catch (Exception ex) { _log.Info("Drive: could not release the exclusive access: " + ex.Message); }
        }

        private void SetTitle(string suffix)
        {
            Ui(() => { if (!_closing) Title = _title + suffix; });
        }

        // ------------------------------------------------------------ detect

        private async Task<bool> DetectAsync(uint timeout)
        {
            if (!await EnsureDriveAsync()) return false;
            var drive = _drive;
            string cfgMsg;
            var lookup = new CdLookup
            {
                CacheFolder = Path.Combine(_folder, "cdinfo"),
                Online = CopyConfig.Load(_folder, out cfgMsg).CdLookupOnline,
            };
            _probe = await DiscProbe.RunAsync(drive, timeout, _log, lookup);
            if (!_probe.Ready && _probe.NotReadyReason.Contains("IOCTL"))
                CloseDrive(); // the handle may have gone stale (USB drive unplugged); reopen next time
            await CheckPreviousRescueAsync();
            return _probe.Ready && _probe.TotalSectors > 0;
        }

        private async Task CheckPreviousRescueAsync()
        {
            _failedSectors = 0;
            _rescueLine = "";
            var probe = _probe;
            if (probe != null && probe.Ready && probe.TotalSectors > 0)
            {
                string msg;
                var cfg = CopyConfig.Load(_folder, out msg);
                string mapName = RescueJob.BaseNameFor(cfg, probe) + ".map";
                long total = probe.TotalSectors;
                SectorStateMap map = null;
                try
                {
                    var store = await RescueJob.OpenStoreAsync(cfg, probe, _folder);
                    string text = await store.ReadTextAsync(mapName);
                    if (text != null)
                    {
                        string reason;
                        map = SectorStateMap.Parse(text, total, out reason);
                    }
                }
                catch (Exception ex)
                {
                    _log.Info("Could not read the previous map: " + ex.Message);
                }
                if (map != null)
                    SetRescueState(map.Count(SectorState.Ok), map.Count(SectorState.Bad), map.Count(SectorState.Pending),
                                   map.Count(SectorState.Untried), total);
            }
            ShowDisc();
        }

        private void SetRescueState(long ok, long bad, long pending, long untried, long total)
        {
            _failedSectors = bad + pending;
            _rescueLine = "Previous rescue: " + (ok * 100.0 / total).ToString("0.000") + "% read" +
                          (_failedSectors > 0 ? ", " + _failedSectors.ToString("N0") + " failed sector(s)" : "") +
                          (untried > 0 ? ", " + untried.ToString("N0") + " not tried" : "") +
                          (untried == 0 && _failedSectors == 0 ? " (complete)" : "");
            _log.Info(_rescueLine);
            bool canRetry = !_busy && _failedSectors > 0;
            Ui(() => { if (!_closing) _retryButton.Enabled = canRetry; });
        }

        private void ShowDisc()
        {
            var probe = _probe;
            if (probe == null) return;
            string text = string.Join("\n", probe.Describe());
            if (_rescueLine.Length > 0) text += "\n" + _rescueLine;
            Ui(() => { if (!_closing) _discText.Text = text; });
        }

        private async Task DetectClickAsync()
        {
            if (_busy) return;
            SetBusy(true, false);
            try
            {
                bool ok = await DetectAsync(20);
                if (_closing) return;
                if (ok) SetStatus("Disc detected. Choose \"Copy / resume\".");
                else if (_drive != null) SetStatus("No disc detected (see log).");
            }
            catch (Exception ex)
            {
                _log.Info("ERROR while detecting: " + ex);
                SetStatus("Error: " + ex.Message);
            }
            finally
            {
                if (!_closing) SetBusy(false, false);
                else _busy = false;
            }
        }

        // ------------------------------------------------------------ copy

        private async Task RunRescueAsync(bool extraRetryPass)
        {
            if (_busy) return;
            SetBusy(true, false);
            bool awake = false;
            MmbdBdplus mmbd = null;
            try
            {
                // Reload the config on every copy, so edits made in config.json take effect.
                string msg;
                var cfg = CopyConfig.Load(_folder, out msg);
                _log.Info(msg);
                ShowConfig(cfg);

                // Detect again: the disc may have been swapped since the last detection.
                if (!await DetectAsync((uint)cfg.TimeoutSeconds))
                {
                    if (_drive != null) SetStatus("No disc ready to copy (see log).");
                    return;
                }

                // BD+: offer MakeMKV's library when it is installed. It reads the disc itself, so before
                // the copy takes the drive exclusively.
                mmbd = await OfferMmbdAsync(cfg);
                if (_closing) return;

                // USB bridges often take at most 64 KiB per command.
                int maxSpr = Math.Max(1, _drive.MaxTransferBytes / OpticalDrive.SectorSize);
                if (cfg.SectorsPerRead > maxSpr)
                {
                    _log.Info("Sectors per read lowered from " + cfg.SectorsPerRead + " to " + maxSpr + ": the drive's connection accepts at most " +
                              (_drive.MaxTransferBytes / 1024) + " KiB per read.");
                    cfg.SectorsPerRead = maxSpr;
                }

                KeepAwake(true);
                BeginExclusiveUse();
                awake = true;
                _cts = new CancellationTokenSource();
                SetBusy(true, true);
                var probe = _probe;
                SetStatus("Copying to " + CopyStore.Resolve(cfg.OutputFolder) +
                          (probe.Cpst == 1 && cfg.DecryptCss ? " (CSS disc: decrypting the video)" : "") +
                          (probe.Aacs && cfg.DecryptBluray ? " (AACS disc: decrypting with the key files, see the log)" : "") +
                          "... \"Pause / cancel\" stops it; progress is kept.");
                Ui(() => _bar.Fraction = 0);
                _refusalShown = false;

                var progress = new Progress<RescueProgress>(UpdateProgress);
                var job = new RescueJob(_drive, probe, cfg, _log, _folder, extraRetryPass) { ExternalBdplus = mmbd };
                var result = await job.RunAsync(progress, _cts.Token);
                if (_closing) return;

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
                              (result.CssLeftScrambled > 0 ? ", " + result.CssLeftScrambled.ToString("N0") + " left scrambled (see log)" : "") + ".";
                if (result.BlurayDecrypting)
                    status += " Blu-ray: " + result.BlurayUnitsDecrypted.ToString("N0") + " unit(s) decrypted" +
                              (result.BlurayUnitsFailed > 0 ? ", " + result.BlurayUnitsFailed.ToString("N0") + " not decrypted (see log)" : "") + "." +
                              (result.BdplusMissing ? " BD+ not applied: the video has errors in the clips it protects (the log says which BD+ files to add with \"Blu-ray keys\")." : "");
                else if (probe.Aacs && cfg.DecryptBluray)
                    status += " Blu-ray: not decrypted (no usable keys; see the log and \"Blu-ray keys\").";
                if (result.RefusedThisRun >= RescueJob.RefusalNoticeAfter)
                    status += " " + RefusalMessage(result.RefusedThisRun);
                if (result.Ejected)
                    status += " The disc was ejected.";
                SetStatus(status);
                if (cfg.NotifyWhenDone) NotifyRunEnded(result, extraRetryPass, RescueJob.BaseNameFor(cfg, probe));
            }
            catch (Exception ex)
            {
                _log.Info("ERROR while copying: " + ex);
                if (!_closing)
                {
                    SetStatus("Error: " + ex.Message);
                    string msg;
                    if (CopyConfig.Load(_folder, out msg).NotifyWhenDone) Notify("Copy stopped", ex.Message);
                }
            }
            finally
            {
                SetTitle(" (Esc quits)");
                if (awake) { KeepAwake(false); EndExclusiveUse(); }
                if (mmbd != null) mmbd.Dispose();
                if (_cts != null) { _cts.Dispose(); _cts = null; }
                if (!_closing) SetBusy(false, false);
                else _busy = false;
            }
        }

        /// <summary>A question on the UI thread, awaited from the copy's worker thread: true for the first button.</summary>
        private Task<bool> AskAsync(string title, string text, string yes, string no)
        {
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Ui(() =>
            {
                try { answer.TrySetResult(!_closing && MessageBox.Query(_app, title, text, true, yes, no) == 0); }
                catch (Exception) { answer.TrySetResult(false); }
            });
            return answer.Task;
        }

        /// <summary>
        /// A BD+ disc to decrypt and MakeMKV's libmmbd on this machine: asks whether to use it for this copy
        /// and, if so, lets MakeMKV read the disc's BD+ now (minutes). Null: the built-in BD+ only.
        /// </summary>
        private async Task<MmbdBdplus> OfferMmbdAsync(CopyConfig cfg)
        {
            var probe = _probe;
            if (probe == null || !probe.Bdplus || !probe.Aacs || !cfg.DecryptBluray) return null;
            string searched;
            var lib = MmbdLocator.Find(out searched);
            if (lib == null)
            {
                _log.Info("BD+: MakeMKV's library (libmmbd) was not found; the built-in BD+ is used. Looked in: " + searched + ".");
                return null;
            }
            _log.Info("BD+: found " + lib + " (" + lib.Source + ").");
            bool use = await AskAsync("BD+ with MakeMKV",
                "This Blu-ray uses BD+, and MakeMKV's library is installed:\n" + lib.Path + "\n\n" +
                "Use it during this copy to apply BD+? MakeMKV reads the disc's BD+ first (a few minutes); it must be registered " +
                "(or have a current beta key), and its terms apply.\n\n" +
                "Otherwise xISOBurn's built-in BD+ is used, which needs a conversion table or player files for this disc.",
                "_Use MakeMKV", "_Built-in BD+");
            if (!use)
            {
                _log.Info("BD+: MakeMKV's library not used (declined).");
                return null;
            }
            var mmbd = new MmbdBdplus(lib) { DiscPath = MmbdBdplus.DiscPathFor(_drive.DeviceId) };
            SetStatus("MakeMKV is reading the disc's BD+ (a few minutes)... the copy starts after it.");
            _log.Info("BD+: MakeMKV is reading the disc at " + mmbd.DiscPath + "...");
            int titles = probe.BdIndex != null ? probe.BdIndex.Titles : 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string why;
            try { why = await Task.Run(() => mmbd.Prepare(titles)); }
            catch (Exception ex) { why = ex.GetType().Name + ": " + ex.Message; }
            _log.Info("BD+: " + mmbd.Name + ": " + mmbd.Details + " (" + sw.Elapsed.TotalSeconds.ToString("0") + " s).");
            if (why != null)
            {
                _log.Info("BD+: MakeMKV's library could not be used: " + why + ". The built-in BD+ is used.");
                mmbd.Dispose();
                return null;
            }
            return mmbd;
        }

        private void UpdateProgress(RescueProgress p)
        {
            if (_closing) return;
            double okPct = p.Total > 0 ? p.Ok * 100.0 / p.Total : 0;
            double phasePct = p.PhaseTotal > 0 ? p.PhaseDone * 100.0 / p.PhaseTotal : 100;
            string text =
                p.Phase + ": " + p.PhaseDone.ToString("N0") + " / " + p.PhaseTotal.ToString("N0") + " (" + phasePct.ToString("0.0") + "%) | LBA " + p.CurrentLba.ToString("N0") + "\n" +
                "Speed: " + (p.BytesPerSecond / 1048576.0).ToString("0.00") + " MiB/s | Elapsed: " + RescueJob.FormatTime(p.Elapsed) +
                " | Phase remaining: " + (p.Remaining.HasValue ? RescueJob.FormatTime(p.Remaining.Value) : "-") + "\n" +
                "Disc: " + okPct.ToString("0.000") + "% read | bad " + p.Bad.ToString("N0") + " | pending " + p.Pending.ToString("N0") +
                " | not tried " + p.Untried.ToString("N0") +
                (p.Refused > 0 ? " | refused " + p.Refused.ToString("N0") : "");
            Ui(() =>
            {
                if (_closing) return;
                _bar.Fraction = (float)Math.Max(0, Math.Min(1, okPct / 100));
                _progressText.Text = text;
                Title = _title + " - " + okPct.ToString("0.0") + "%";
            });
            if (p.Refused >= RescueJob.RefusalNoticeAfter && !_refusalShown)
            {
                _refusalShown = true;
                SetStatus(RefusalMessage(p.Refused) + " \"Pause / cancel\" stops the copy.");
            }
        }

        // ------------------------------------------------------------ "copy finished" notification

        /// <summary>
        /// The end of a copy the user did not stop: a finished copy, one with unreadable sectors, a retry
        /// pass, or an error. A pause chosen by the user gives no notification.
        /// </summary>
        private void NotifyRunEnded(RescueResult result, bool extraRetryPass, string name)
        {
            if (_closing || result.Cancelled) return;
            long failed = result.Bad + result.Pending;
            if (result.Error != null)
                Notify("Copy stopped", name + ": " + result.Error);
            else if (extraRetryPass)
                Notify("Retry finished", name + ": recovered " + result.RecoveredThisRun.ToString("N0") + " of " +
                       result.RetriedThisRun.ToString("N0") + " sector(s); " + failed.ToString("N0") + " still unreadable.");
            else if (result.Finished && failed == 0)
                Notify("Copy finished", name + ": the whole disc was read" +
                       (result.Hashes != null ? "; the checksums are in the .hashes file." : ".") +
                       (result.Ejected ? " The disc was ejected." : ""));
            else if (result.Finished)
                Notify("Copy finished with unreadable sectors", name + ": " + failed.ToString("N0") +
                       " sector(s) could not be read. \"Retry failed\" tries them once more.");
            else
                Notify("Copy finished (partial range)", name + ": the range set in Settings was copied.");
        }

        /// <summary>The terminal bell (tmux flags the window) and a line in the log.</summary>
        private void Notify(string title, string text)
        {
            _log.Info("Notification: " + title + " - " + text);
            Ui(HostSystem.Bell);
        }

        private string RefusalMessage(long refused)
        {
            var probe = _probe;
            return "The drive refused " + refused.ToString("N0") + " read(s) at once: that is copy protection or a " +
                   "region mismatch, not disc damage" +
                   (probe != null && probe.Cpst == 1 ? " (check the CSS section of the log: the disc's region must match the drive's region)" : "") +
                   ". Retrying will not recover those sectors.";
        }

        // ------------------------------------------------------------ scan

        private async Task ScanAsync()
        {
            if (_busy) return;
            SetBusy(true, false);
            bool awake = false;
            try
            {
                string msg;
                var cfg = CopyConfig.Load(_folder, out msg);
                if (!await DetectAsync((uint)cfg.TimeoutSeconds))
                {
                    if (_drive != null) SetStatus("No disc ready to scan (see log).");
                    return;
                }
                KeepAwake(true);
                BeginExclusiveUse();
                awake = true;
                _cts = new CancellationTokenSource();
                SetBusy(true, true);
                SetStatus("Scanning (reads ~90 spots once each, writes nothing)... \"Pause / cancel\" stops it.");
                var progress = new Progress<string>(s => Ui(() => { if (!_closing) _progressText.Text = s; }));
                var scan = new DiscScan(_drive, _probe, _log, (uint)cfg.TimeoutSeconds);
                string summary = await scan.RunAsync(progress, _cts.Token);
                if (!_closing) SetStatus(summary);
            }
            catch (OperationCanceledException)
            {
                if (!_closing) SetStatus("Scan cancelled.");
            }
            catch (Exception ex)
            {
                _log.Info("ERROR while scanning: " + ex);
                if (!_closing) SetStatus("Error: " + ex.Message);
            }
            finally
            {
                if (awake) { KeepAwake(false); EndExclusiveUse(); }
                if (_cts != null) { _cts.Dispose(); _cts = null; }
                if (!_closing) SetBusy(false, false);
                else _busy = false;
            }
        }

        private void CancelRun()
        {
            var cts = _cts;
            if (cts != null && !cts.IsCancellationRequested)
            {
                cts.Cancel();
                _statusText.Text = "Cancelling... (finishing the current block)";
            }
        }

        // ------------------------------------------------------------ settings and destination

        private void OpenSettings()
        {
            if (_busy) return;
            string msg;
            var cfg = CopyConfig.Load(_folder, out msg);
            using (var d = new SettingsDialog(_app, cfg))
            {
                _app.Run(d);
                if (d.Saved == null) return;
                SaveSettings(d.Saved);
            }
        }

        private void SaveSettings(CopyConfig cfg)
        {
            cfg.Save(_folder);
            string msg;
            cfg = CopyConfig.Load(_folder, out msg); // normalises the values exactly as a run will see them
            ShowConfig(cfg);
            _log.Info("Settings saved: " + cfg.Describe());
            _statusText.Text = "Settings saved. They apply from the next run.";
            if (_probe != null) Start(CheckPreviousRescueAsync);
        }

        private void ChooseDestination()
        {
            if (_busy) return;
            string msg;
            var cfg = CopyConfig.Load(_folder, out msg);
            string chosen = PathDialog.Ask(_app, "Copies go to",
                "Folder for the copies (.iso or .bin/.cue, .map, .sha256, .hashes). Empty = " + CopyStore.DefaultFolder + ". " +
                "Blu-ray images need a file system that takes files over 4 GiB (not FAT32).",
                CopyStore.Resolve(cfg.OutputFolder));
            if (chosen == null) return;
            chosen = chosen.Trim();
            if (chosen.Length > 0 && !Path.IsPathFullyQualified(chosen))
            {
                MessageBox.ErrorQuery(_app, "Copies go to", "The destination must be a full folder path, such as " +
                                      (OperatingSystem.IsWindows() ? "D:\\ISOs" : "/srv/isos") + ".", "OK");
                return;
            }
            cfg.OutputFolder = string.Equals(chosen, CopyStore.DefaultFolder, StringComparison.Ordinal) ? "" : chosen;
            SaveSettings(cfg);
            _statusText.Text = "Copies go to " + CopyStore.Resolve(cfg.OutputFolder) + ".";
        }

        // ------------------------------------------------------------ quitting

        private void OnQuitting(object sender, CancelEventArgs<bool> e)
        {
            if (e.NewValue || _quitConfirmed || !_busy)
            {
                if (!e.NewValue) Shutdown();
                return;
            }
            e.Cancel = true;
            bool running = _cts != null && !_cts.IsCancellationRequested;
            int? answer = MessageBox.Query(_app, "Quit xISOBurn?",
                running ? "A copy or scan is running. It will be paused; \"Copy / resume\" continues it next time.\n\nQuit xISOBurn?"
                        : "xISOBurn is busy with the drive. Quit anyway?",
                "_Quit", "_Keep running");
            if (answer != 0) return;
            _log.Info("Quit chosen while busy.");
            var cts = _cts;
            if (cts != null && !cts.IsCancellationRequested)
            {
                // Let the copy stop at the end of the current block so the .map is saved.
                cts.Cancel();
                _statusText.Text = "Pausing before quitting...";
            }
            Task.Run(async () =>
            {
                for (int i = 0; i < 300 && _busy; i++) await Task.Delay(100);
                Ui(() => { _quitConfirmed = true; RequestStop(); });
            });
        }

        private void Shutdown()
        {
            _closing = true;
            try { HostSystem.KeepAwake(false); } catch (Exception) { }
            CloseDrive();
        }
    }
}
