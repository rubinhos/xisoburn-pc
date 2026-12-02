using System.Text;
using Terminal.Gui.ViewBase;

namespace xISOBurn
{
    /// <summary>
    /// Read-only text that wraps: a plain View. Not a Label, which takes '_' as a hotkey marker and would
    /// drop it from paths and file names ("/srv/my_isos"), and not TextView (obsolete in Terminal.Gui 2.6).
    /// </summary>
    internal static class TextBlock
    {
        private static readonly Rune NoHotKey = (Rune)0xFFFF;

        public static View Create(bool wrap = true)
        {
            var v = new View { CanFocus = false, HotKeySpecifier = NoHotKey };
            v.TextFormatter.HotKeySpecifier = NoHotKey; // '_' is text here, not a hotkey marker
            v.TextFormatter.WordWrap = wrap;
            return v;
        }
    }
}
