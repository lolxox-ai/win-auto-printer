using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace PrintWatcher
{
    [DataContract]
    public sealed class AppConfig
    {
        [DataMember(Name = "watch_folder", Order = 1)]
        public string WatchFolder { get; set; } = "";

        [DataMember(Name = "output_folder", Order = 2)]
        public string OutputFolder { get; set; } = "";

        [DataMember(Name = "printer", Order = 3)]
        public string Printer { get; set; } = "";

        [DataMember(Name = "extensions", Order = 4)]
        public Dictionary<string, bool> Extensions { get; set; } = DefaultExtensions();

        [DataMember(Name = "post_print_wait", Order = 5)]
        public int PostPrintWait { get; set; } = 10;

        [DataMember(Name = "auto_start", Order = 6)]
        public bool AutoStart { get; set; } = false;

        [DataMember(Name = "minimize_to_tray", Order = 7)]
        public bool MinimizeToTray { get; set; } = true;

        [DataMember(Name = "cf_enabled", Order = 8)]
        public bool CloudflareEnabled { get; set; } = false;

        [DataMember(Name = "cf_worker_url", Order = 9)]
        public string CloudflareWorkerUrl { get; set; } = "";

        [DataMember(Name = "cf_api_token", Order = 10)]
        public string CloudflareApiToken { get; set; } = "";

        public static readonly string[] AllSupportedExtensions = new[]
        {
            "pdf", "docx", "pptx", "xlsx", "png", "jpg", "jpeg", "txt"
        };

        public static Dictionary<string, bool> DefaultExtensions()
        {
            return new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                { "pdf", true },
                { "docx", true },
                { "pptx", true },
                { "xlsx", false },
                { "png", true },
                { "jpg", false },
                { "jpeg", false },
                { "txt", false }
            };
        }

        public HashSet<string> GetEnabledExtensionSet()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Extensions == null) return set;
            foreach (var kv in Extensions)
            {
                if (kv.Value && !string.IsNullOrWhiteSpace(kv.Key))
                {
                    set.Add(kv.Key.Trim().TrimStart('.').ToLowerInvariant());
                }
            }
            return set;
        }

        public void Normalize()
        {
            var defaults = DefaultExtensions();
            if (Extensions == null)
            {
                Extensions = defaults;
            }
            else
            {
                foreach (var kv in defaults)
                {
                    if (!Extensions.ContainsKey(kv.Key))
                    {
                        Extensions[kv.Key] = kv.Value;
                    }
                }
            }

            if (PostPrintWait < 2) PostPrintWait = 2;
            if (PostPrintWait > 60) PostPrintWait = 60;
            WatchFolder = WatchFolder ?? "";
            OutputFolder = OutputFolder ?? "";
            Printer = Printer ?? "";
            CloudflareWorkerUrl = (CloudflareWorkerUrl ?? "").Trim().TrimEnd('/');
            CloudflareApiToken = (CloudflareApiToken ?? "").Trim();
        }

        public static string BaseDir =>
            AppDomain.CurrentDomain.BaseDirectory;

        public static string ConfigPath =>
            Path.Combine(BaseDir, "config.json");

        public static string LogPath =>
            Path.Combine(BaseDir, "printwatcher.log");

        public static string JournalPath =>
            Path.Combine(BaseDir, "cloudflare_jobs.json");

        public static AppConfig Load()
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    byte[] raw = File.ReadAllBytes(ConfigPath);
                    var settings = new DataContractJsonSerializerSettings
                    {
                        UseSimpleDictionaryFormat = true
                    };
                    var ser = new DataContractJsonSerializer(typeof(AppConfig), settings);
                    using (var ms = new MemoryStream(raw))
                    {
                        var cfg = (AppConfig)ser.ReadObject(ms) ?? new AppConfig();
                        cfg.Normalize();
                        return cfg;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Could not load config.json (using defaults): {ex.Message}");
            }

            var fresh = new AppConfig();
            fresh.Normalize();
            return fresh;
        }

        public void Save()
        {
            try
            {
                Normalize();
                var settings = new DataContractJsonSerializerSettings
                {
                    UseSimpleDictionaryFormat = true
                };
                var ser = new DataContractJsonSerializer(typeof(AppConfig), settings);
                using (var ms = new MemoryStream())
                {
                    using (var writer = JsonReaderWriterFactory.CreateJsonWriter(
                        ms, Encoding.UTF8, ownsStream: false, indent: true, indentChars: "  "))
                    {
                        ser.WriteObject(writer, this);
                    }
                    string tmp = ConfigPath + ".tmp";
                    File.WriteAllBytes(tmp, ms.ToArray());
                    if (File.Exists(ConfigPath))
                    {
                        File.Delete(ConfigPath);
                    }
                    File.Move(tmp, ConfigPath);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Could not save config.json: {ex.Message}");
            }
        }
    }

    public static class AppLogger
    {
        private static readonly object Sync = new object();
        public static event Action<string> OnLogLine;

        public static void Info(string msg) => Write("INFO", msg);
        public static void Warn(string msg) => Write("WARN", msg);
        public static void Error(string msg) => Write("ERROR", msg);
        public static void Debug(string msg) => Write("DEBUG", msg, guiVisible: false);

        private static void Write(string level, string message, bool guiVisible = true)
        {
            DateTime now = DateTime.Now;
            string diskLine = $"{now:yyyy-MM-dd HH:mm:ss}  {level,-5}  {message}";
            string guiLine = $"{now:HH:mm:ss}  {level,-5}  {message}";

            lock (Sync)
            {
                try
                {
                    File.AppendAllText(AppConfig.LogPath, diskLine + Environment.NewLine, Encoding.UTF8);
                }
                catch
                {
                    // Ignore disk log errors
                }
            }

            if (guiVisible)
            {
                var handler = OnLogLine;
                if (handler != null)
                {
                    try { handler(guiLine); } catch { }
                }
            }
        }
    }
}
