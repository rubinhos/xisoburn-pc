using System;
using System.IO;

namespace xISOBurn.Core
{
    /// <summary>Where the PC apps keep their settings, logs, Blu-ray keys and CD names.</summary>
    internal static class AppPaths
    {
        /// <summary>
        /// %LOCALAPPDATA%\xISOBurn on Windows, ~/.local/share/xISOBurn on Linux. Always a full path:
        /// Environment.GetFolderPath returns "" when the folder does not exist yet (a new user on a
        /// server often has no ~/.local/share), which made the data folder the relative "xISOBurn", in
        /// whatever directory the app was started from. Create asks .NET to make the folder instead.
        /// </summary>
        public static string DataFolder
        {
            get
            {
                string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
                if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root))
                    root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
                if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root))
                    root = AppContext.BaseDirectory; // no home at all: next to the executable
                return Path.Combine(root, "xISOBurn");
            }
        }
    }
}
