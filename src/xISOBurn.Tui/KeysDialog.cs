using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using xISOBurn.Bluray;
using xISOBurn.Util;

namespace xISOBurn
{
    /// <summary>
    /// The Blu-ray key files: KEYDB.cfg and the other libaacs files, BD+ player files (vm0) or cached
    /// conversion tables, or a .zip of them. On a server they arrive by scp: type the path of a file
    /// (or several, separated by ';') and choose "Add". The app ships no keys.
    /// </summary>
    internal sealed class KeysDialog : Dialog
    {
        private readonly IApplication _app;
        private readonly string _keys;
        private readonly Logger _log;
        private readonly ObservableCollection<string> _items = new ObservableCollection<string>();
        private readonly ListView _list = new ListView();
        private readonly TextField _path = new TextField();
        private readonly View _status = TextBlock.Create();

        public KeysDialog(IApplication app, string keysFolder, Logger log)
        {
            _app = app;
            _keys = keysFolder;
            _log = log;
            Title = "Blu-ray keys";
            Width = Dim.Fill(2);
            Height = Dim.Fill(1);

            var about = TextBlock.Create();
            about.X = 0;
            about.Y = 0;
            about.Width = Dim.Fill();
            about.Height = 6;
            about.Text = "AACS: KEYDB.cfg (and optionally ProcessingDeviceKeysSimple.txt, HostKeyCertificate.txt). " +
                         "BD+: the libbdplus vm0 player files, or cached conversion tables (*.bin). A .zip of them also works. " +
                         "xISOBurn ships no keys.\n\nFolder: " + keysFolder;
            _list.X = 0;
            _list.Y = 6;
            _list.Width = Dim.Fill();
            _list.Height = Dim.Fill(5);
            _list.SetSource(_items);

            var pathLabel = new Label { Text = "File(s) to add:", X = 0, Y = Pos.AnchorEnd(5) };
            _path.X = 16;
            _path.Y = Pos.AnchorEnd(5);
            _path.Width = Dim.Fill(10);
            var add = new Button { Text = "_Add", X = Pos.AnchorEnd(), Y = Pos.AnchorEnd(5), ShadowStyle = ShadowStyles.None };
            _status.X = 0;
            _status.Y = Pos.AnchorEnd(4);
            _status.Width = Dim.Fill();
            _status.Height = 2;
            // The path field first: it gets the focus when the dialog opens.
            Add(about, pathLabel, _path, add, _list, _status);

            var delete = new Button { Text = "_Delete all", ShadowStyle = ShadowStyles.None };
            var close = new Button { Text = "_Close", ShadowStyle = ShadowStyles.None };
            add.Accepting += (s, e) => { e.Handled = true; AddFiles(); };
            delete.Accepting += (s, e) => { e.Handled = true; DeleteAll(); };
            close.Accepting += (s, e) => { e.Handled = true; RequestStop(); };
            // Enter in the path field adds the file(s) instead of closing the dialog.
            _path.Accepting += (s, e) => { e.Handled = true; AddFiles(); };
            AddButton(delete);
            AddButton(close);
            Refill();
        }

        private void Refill()
        {
            _items.Clear();
            foreach (var f in KeyStore.List(_keys))
                _items.Add(f.Key + "   (" + f.Value.ToString("N0") + " bytes)");
            if (_items.Count == 0) _items.Add("(no key files)");
        }

        private void AddFiles()
        {
            string text = (_path.Text ?? "").Trim();
            if (text.Length == 0)
            {
                _status.Text = "Type the path of a key file or a .zip (copy it to the server first, e.g. with scp).";
                return;
            }
            var done = new StringBuilder();
            foreach (var raw in text.Split(';'))
            {
                string path = raw.Trim().Trim('"');
                if (path.Length == 0) continue;
                if (path.StartsWith("~/", StringComparison.Ordinal))
                    path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.Substring(2));
                try
                {
                    if (!File.Exists(path)) throw new FileNotFoundException("file not found");
                    Directory.CreateDirectory(_keys);
                    // Install moves (or unzips and deletes) the file it gets: give it a copy.
                    string temp = Path.Combine(_keys, Guid.NewGuid().ToString("N") + ".upload");
                    File.Copy(path, temp, true);
                    string r = KeyStore.Install(_keys, Path.GetFileName(path), temp);
                    if (File.Exists(temp)) File.Delete(temp);
                    _log.Info("Keys: " + r);
                    done.Append(r).Append(' ');
                }
                catch (Exception ex)
                {
                    _log.Info("Keys: " + path + " not installed: " + ex.Message);
                    done.Append(Path.GetFileName(path)).Append(": ").Append(ex.Message).Append(". ");
                }
            }
            _status.Text = done.ToString().Trim();
            _path.Text = "";
            Refill();
        }

        private void DeleteAll()
        {
            int? answer = MessageBox.Query(_app, "Blu-ray keys", "Delete every key file in " + _keys + "?", "_Delete", "_Keep");
            if (answer != 0) return;
            try
            {
                KeyStore.DeleteAll(_keys);
                _log.Info("Keys: every key file deleted.");
                _status.Text = "Every key file was deleted.";
            }
            catch (Exception ex)
            {
                _status.Text = "Could not delete: " + ex.Message;
            }
            Refill();
        }
    }
}
