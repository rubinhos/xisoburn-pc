using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace xISOBurn.Web
{
    /// <summary>
    /// The web page's own settings, in web.json next to config.json. Kept apart because the Windows app
    /// rewrites config.json with the keys it knows, which would drop these.
    /// </summary>
    internal sealed class WebConfig
    {
        public const string FileName = "web.json";
        public const int DefaultPort = 8770;

        public int Port = DefaultPort;
        /// <summary>Address to listen on: "" = every interface (the local network), "127.0.0.1" = this machine only.</summary>
        public string Bind = "";
        public bool PinRequired = true;
        /// <summary>4 to 8 digits; a random one is made the first time.</summary>
        public string Pin = "";
        /// <summary>Random, per install: the login cookie is a hash of it and the PIN, never the PIN itself.</summary>
        public string Secret = "";

        public static WebConfig Load(string folder, out string message)
        {
            var cfg = new WebConfig();
            string path = Path.Combine(folder, FileName);
            message = null;
            if (File.Exists(path))
            {
                try
                {
                    using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
                    {
                        var o = doc.RootElement;
                        JsonElement v;
                        if (o.TryGetProperty("Port", out v) && v.ValueKind == JsonValueKind.Number) cfg.Port = v.GetInt32();
                        if (o.TryGetProperty("Bind", out v) && v.ValueKind == JsonValueKind.String) cfg.Bind = v.GetString();
                        if (o.TryGetProperty("PinRequired", out v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)) cfg.PinRequired = v.GetBoolean();
                        if (o.TryGetProperty("Pin", out v) && v.ValueKind == JsonValueKind.String) cfg.Pin = v.GetString();
                        if (o.TryGetProperty("Secret", out v) && v.ValueKind == JsonValueKind.String) cfg.Secret = v.GetString();
                    }
                }
                catch (Exception ex)
                {
                    message = "web.json is invalid (" + ex.Message + "); using the defaults and a new PIN.";
                    cfg = new WebConfig();
                }
            }
            if (cfg.Port < 1024 || cfg.Port > 65535) cfg.Port = DefaultPort;
            cfg.Bind = (cfg.Bind ?? "").Trim();
            if (!ValidPin(cfg.Pin)) cfg.Pin = RandomNumberGenerator.GetInt32(0, 1000000).ToString("D6");
            if (string.IsNullOrEmpty(cfg.Secret) || cfg.Secret.Length < 32) cfg.Secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            cfg.Save(folder);
            return cfg;
        }

        public static bool ValidPin(string pin)
        {
            if (string.IsNullOrEmpty(pin) || pin.Length < 4 || pin.Length > 8) return false;
            foreach (char c in pin) if (c < '0' || c > '9') return false;
            return true;
        }

        public void Save(string folder)
        {
            Directory.CreateDirectory(folder);
            string json = "{\n" +
                          "  \"Port\": " + Port + ",\n" +
                          "  \"Bind\": " + JsonSerializer.Serialize(Bind ?? "") + ",\n" +
                          "  \"PinRequired\": " + (PinRequired ? "true" : "false") + ",\n" +
                          "  \"Pin\": " + JsonSerializer.Serialize(Pin ?? "") + ",\n" +
                          "  \"Secret\": " + JsonSerializer.Serialize(Secret ?? "") + "\n" +
                          "}\n";
            string path = Path.Combine(folder, FileName);
            File.WriteAllText(path, json, new UTF8Encoding(false));
            // The PIN is in there: readable by the service's user only.
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch (Exception) { }
            }
        }

        /// <summary>The value of the login cookie for the current PIN.</summary>
        public string SessionToken()
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Secret + ":" + Pin)));
        }
    }
}
