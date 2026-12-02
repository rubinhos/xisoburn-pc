using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace xISOBurn
{
    /// <summary>A one-field dialog that asks for a folder path (a terminal has no folder browser).</summary>
    internal sealed class PathDialog : Dialog
    {
        private readonly TextField _field = new TextField();
        public string Value { get; private set; }

        private PathDialog(string title, string prompt, string initial)
        {
            Title = title;
            Width = Dim.Fill(4);
            Height = 9;
            var text = TextBlock.Create();
            text.Text = prompt;
            text.X = 0;
            text.Y = 0;
            text.Width = Dim.Fill();
            text.Height = 3;
            _field.X = 0;
            _field.Y = 3;
            _field.Width = Dim.Fill();
            _field.Text = initial ?? "";
            Add(text, _field);
            var cancel = new Button { Text = "Cancel", ShadowStyle = ShadowStyles.None };
            var ok = new Button { Text = "_OK", ShadowStyle = ShadowStyles.None };
            cancel.Accepting += (s, e) => { e.Handled = true; RequestStop(); };
            ok.Accepting += (s, e) => { e.Handled = true; Value = _field.Text ?? ""; RequestStop(); };
            // Enter in the field: the same as OK.
            _field.Accepting += (s, e) => { e.Handled = true; Value = _field.Text ?? ""; RequestStop(); };
            AddButton(cancel);
            AddButton(ok);
        }

        /// <summary>The typed path, or null if cancelled.</summary>
        public static string Ask(IApplication app, string title, string prompt, string initial)
        {
            using (var d = new PathDialog(title, prompt, initial))
            {
                app.Run(d);
                return d.Value;
            }
        }
    }
}
