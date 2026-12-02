using System;
using System.Collections.Generic;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using xISOBurn.Core;

namespace xISOBurn
{
    /// <summary>
    /// The settings: the same options and rules as the Windows and Xbox apps (CopyConfig.FromForm).
    /// Numbers are typed; the hint next to each one gives the useful values.
    /// </summary>
    internal sealed class SettingsDialog : Dialog
    {
        private const int FieldX = 26;

        private readonly CopyConfig _current;
        /// <summary>The new settings after "Save", or null.</summary>
        public CopyConfig Saved { get; private set; }

        private readonly TextField _outputName = new TextField();
        private readonly TextField _outputFolder = new TextField();
        private readonly CheckBox _writeImage = Check("Write the image (off = only test the drive and build the map)");
        private readonly CheckBox _decryptCss = Check("Decrypt CSS (DVD-Video) and CPPM (DVD-Audio)");
        private readonly CheckBox _decryptBluray = Check("Decrypt Blu-ray (AACS / BD+, with the key files)");
        private readonly CheckBox _markDecrypted = Check("Mark the Blu-ray image as decrypted (for VLC and Kodi)");
        private readonly CheckBox _cdLookup = Check("Audio CDs: look up album and track names on MusicBrainz (internet)");
        private readonly CheckBox _eject = Check("Eject the disc when the copy is complete (not with unreadable sectors)");
        private readonly CheckBox _notify = Check("Ring the terminal bell when a copy finishes or stops");
        private readonly TextField _sectorsPerRead = new TextField();
        private readonly TextField _timeout = new TextField();
        private readonly CheckBox _skip = Check("Skip ahead over areas with many errors");
        private readonly TextField _retryPasses = new TextField();
        private readonly TextField _retrySpeed = new TextField();
        private readonly TextField _driveRetry = new TextField();
        private readonly TextField _start = new TextField();
        private readonly TextField _limit = new TextField();
        private readonly IApplication _app;
        private int _y;

        private static CheckBox Check(string text) { return new CheckBox { Text = text }; }

        public SettingsDialog(IApplication app, CopyConfig current)
        {
            _app = app;
            _current = current;
            Title = "Settings";
            Width = Dim.Fill(1);
            Height = Dim.Fill(0);

            Field("File name", _outputName, "empty: the disc's name", 24);
            Field("Destination", _outputFolder, "empty: " + CopyStore.DefaultFolder);
            Wide(_writeImage);
            Wide(_decryptCss);
            Wide(_decryptBluray);
            Wide(_markDecrypted);
            Wide(_cdLookup);
            Wide(_eject);
            Wide(_notify);
            Field("Sectors per read", _sectorsPerRead, "16, 32 (default), 48 or 64", 6);
            Field("Timeout per command (s)", _timeout, "5 to 120", 6);
            Wide(_skip);
            Field("Retry passes", _retryPasses, "0 to 100", 6);
            Field("Drive speed for retries", _retrySpeed, "kB/s: 0 keep, 1385 DVD 1x, 4495 BD 1x", 6);
            Field("Drive's own retries", _driveRetry, "-1 = unchanged (default), 0 to 255", 6);
            Field("First sector", _start, "", 14);
            Field("Sectors (0 = to the end)", _limit, "", 14);

            // No button shadows: the dialog must fit an 80x24 terminal.
            var cancel = new Button { Text = "Cancel", ShadowStyle = ShadowStyles.None };
            var save = new Button { Text = "_Save", ShadowStyle = ShadowStyles.None };
            cancel.Accepting += (s, e) => { e.Handled = true; RequestStop(); };
            save.Accepting += (s, e) => { e.Handled = true; Save(); };
            // Enter in a field would reach the dialog as an Accept and close it without saving: handle it
            // in the field and save instead (the dialog stays open if a value is invalid).
            foreach (var f in new[] { _outputName, _outputFolder, _sectorsPerRead, _timeout, _retryPasses, _retrySpeed, _driveRetry, _start, _limit })
                f.Accepting += (s, e) => { e.Handled = true; Save(); };
            AddButton(cancel);
            AddButton(save);

            _outputName.Text = current.OutputName;
            _outputFolder.Text = current.OutputFolder;
            Set(_writeImage, current.WriteImage);
            Set(_decryptCss, current.DecryptCss);
            Set(_decryptBluray, current.DecryptBluray);
            Set(_markDecrypted, current.MarkBlurayDecrypted);
            Set(_notify, current.NotifyWhenDone);
            Set(_cdLookup, current.CdLookupOnline);
            Set(_eject, current.EjectWhenDone);
            _sectorsPerRead.Text = current.SectorsPerRead.ToString();
            _timeout.Text = current.TimeoutSeconds.ToString();
            Set(_skip, current.SkipOnErrors);
            _retryPasses.Text = current.RetryPasses.ToString();
            _retrySpeed.Text = current.RetryReadSpeedKBps.ToString();
            _driveRetry.Text = current.DriveReadRetryCount.ToString();
            _start.Text = current.StartSector.ToString();
            _limit.Text = current.SectorLimit.ToString();
        }

        private void Field(string label, TextField field, string hint, int width = 0)
        {
            Add(new Label { Text = label, X = 0, Y = _y });
            field.X = FieldX;
            field.Y = _y;
            if (width > 0)
            {
                field.Width = width;
                if (hint.Length > 0) Hint(hint, FieldX + width + 1);
                Add(field);
                _y++;
            }
            else
            {
                // A path or a name: the whole width, with the hint on the next line.
                field.Width = Dim.Fill();
                Add(field);
                _y++;
                if (hint.Length > 0) { Hint(hint, FieldX); _y++; }
            }
        }

        /// <summary>A hint may hold a path: a TextBlock keeps its '_' (a Label would take it as a hotkey).</summary>
        private void Hint(string text, int x)
        {
            var hint = TextBlock.Create(false);
            hint.Text = text;
            hint.X = x;
            hint.Y = _y;
            hint.Width = Dim.Fill();
            hint.Height = 1;
            Add(hint);
        }

        private void Wide(View v)
        {
            v.X = 0;
            v.Y = _y++;
            Add(v);
        }

        private static void Set(CheckBox c, bool on) { c.Value = on ? CheckState.Checked : CheckState.UnChecked; }

        private static string Flag(CheckBox c) { return c.Value == CheckState.Checked ? "true" : "false"; }

        private void Save()
        {
            var form = new Dictionary<string, string>
            {
                { "OutputName", _outputName.Text },
                { "OutputFolder", _outputFolder.Text },
                { "WriteImage", Flag(_writeImage) },
                { "DecryptCss", Flag(_decryptCss) },
                { "DecryptBluray", Flag(_decryptBluray) },
                { "MarkBlurayDecrypted", Flag(_markDecrypted) },
                { "NotifyWhenDone", Flag(_notify) },
                { "CdLookupOnline", Flag(_cdLookup) },
                { "EjectWhenDone", Flag(_eject) },
                { "SectorsPerRead", _sectorsPerRead.Text },
                { "TimeoutSeconds", _timeout.Text },
                { "SkipOnErrors", Flag(_skip) },
                { "RetryPasses", _retryPasses.Text },
                { "RetryReadSpeedKBps", _retrySpeed.Text },
                { "DriveReadRetryCount", _driveRetry.Text },
                { "StartSector", _start.Text },
                { "SectorLimit", _limit.Text },
            };
            string error;
            var cfg = CopyConfig.FromForm(_current, form, out error);
            if (cfg == null)
            {
                MessageBox.ErrorQuery(_app, "Settings", error, "OK");
                return;
            }
            Saved = cfg;
            RequestStop();
        }
    }
}
