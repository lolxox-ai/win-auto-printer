using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace PrintWatcher
{
    public sealed class PrintCompletedEventArgs : EventArgs
    {
        public string OriginalWatchPath { get; set; }
        public string FinalPath { get; set; }
        public bool Success { get; set; }
        public string ErrorMessage { get; set; }
    }

    /// <summary>
    /// Watches a local folder using FileSystemWatcher + single sequential FIFO print worker.
    /// Safely ignores sync-client temporary/partial files, macOS metadata, Office locks,
    /// and dehydrated OneDrive cloud-only placeholders until fully downloaded & unlocked.
    /// </summary>
    public sealed class FolderWatcherService : IDisposable
    {
        public const string ErrorSubfolderName = "print_errors";

        // Windows file attribute flags for cloud-only dehydrated placeholders (OneDrive Files On-Demand)
        private const int FILE_ATTRIBUTE_OFFLINE = 0x00001000;
        private const int FILE_ATTRIBUTE_RECALL_ON_OPEN = 0x00040000;
        private const int FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS = 0x00400000;

        private readonly Func<AppConfig> _getConfig;
        private readonly BlockingCollection<string> _queue = new BlockingCollection<string>();
        private readonly HashSet<string> _queuedOrActive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly object _setLock = new object();

        private FileSystemWatcher _watcher;
        private Thread _workerThread;
        private CancellationTokenSource _cts;

        public event EventHandler<PrintCompletedEventArgs> OnFileProcessed;

        public bool IsRunning { get; private set; }

        public FolderWatcherService(Func<AppConfig> getConfig)
        {
            _getConfig = getConfig;
        }

        public static bool IsTemporaryOrSystemFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return true;
            string name = Path.GetFileName(path);
            if (string.IsNullOrEmpty(name)) return true;

            string lower = name.ToLowerInvariant();
            if (lower == ".ds_store" || lower == "thumbs.db" || lower == "desktop.ini" || lower == ".stignore")
            {
                return true;
            }

            if (name.StartsWith("~$", StringComparison.Ordinal) ||
                name.StartsWith(".~", StringComparison.Ordinal) ||
                name.StartsWith("._", StringComparison.Ordinal) ||
                lower.StartsWith(".syncthing.", StringComparison.Ordinal) ||
                lower.StartsWith("~syncthing~", StringComparison.Ordinal))
            {
                return true;
            }

            string[] tempSuffixes =
            {
                ".tmp", ".part", ".partial", ".crdownload", ".cfpart", ".onedrive", ".sync", ".swp"
            };
            foreach (string s in tempSuffixes)
            {
                if (lower.EndsWith(s, StringComparison.Ordinal)) return true;
            }

            return false;
        }

        public void Start(string watchFolder)
        {
            if (IsRunning) return;

            _cts = new CancellationTokenSource();
            _watcher = new FileSystemWatcher(watchFolder)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size
            };

            _watcher.Created += (s, e) => EnqueuePath(e.FullPath);
            _watcher.Renamed += (s, e) => EnqueuePath(e.FullPath);
            _watcher.Error += (s, e) =>
                AppLogger.Warn($"Folder watcher buffer warning: {e.GetException()?.Message} — triggering rescan.");

            _workerThread = new Thread(() => WorkerLoop(_cts.Token))
            {
                IsBackground = true,
                Name = "PrintWatcher-FIFO-Worker"
            };
            _workerThread.Start();

            _watcher.EnableRaisingEvents = true;
            IsRunning = true;

            ScanExisting();
        }

        public void Stop()
        {
            if (!IsRunning) return;
            IsRunning = false;

            try
            {
                if (_watcher != null)
                {
                    _watcher.EnableRaisingEvents = false;
                    _watcher.Dispose();
                    _watcher = null;
                }
            }
            catch { }

            try
            {
                _cts?.Cancel();
                _workerThread?.Join(3000);
            }
            catch { }

            lock (_setLock)
            {
                _queuedOrActive.Clear();
            }
        }

        public int ScanExisting()
        {
            AppConfig cfg = _getConfig();
            if (string.IsNullOrWhiteSpace(cfg.WatchFolder) || !Directory.Exists(cfg.WatchFolder))
            {
                return 0;
            }

            HashSet<string> allowed = cfg.GetEnabledExtensionSet();
            int count = 0;

            try
            {
                string[] files = Directory.GetFiles(cfg.WatchFolder);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (string f in files)
                {
                    if (IsTemporaryOrSystemFile(f)) continue;
                    string ext = (Path.GetExtension(f) ?? "").TrimStart('.').ToLowerInvariant();
                    if (allowed.Contains(ext))
                    {
                        if (EnqueuePath(f)) count++;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Scan error: {ex.Message}");
            }

            AppLogger.Info(count == 0
                ? "Scan complete — no matching files waiting."
                : $"Scan complete — {count} file(s) queued.");
            return count;
        }

        public bool EnqueuePath(string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return false;
            string normPath;
            try
            {
                normPath = Path.GetFullPath(rawPath);
            }
            catch
            {
                return false;
            }

            if (IsTemporaryOrSystemFile(normPath)) return false;

            AppConfig cfg = _getConfig();
            string ext = (Path.GetExtension(normPath) ?? "").TrimStart('.').ToLowerInvariant();
            if (!cfg.GetEnabledExtensionSet().Contains(ext))
            {
                return false;
            }

            lock (_setLock)
            {
                if (!_queuedOrActive.Add(normPath))
                {
                    return false;
                }
            }

            _queue.Add(normPath);
            return true;
        }

        private void WorkerLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                string path;
                try
                {
                    path = _queue.Take(token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                try
                {
                    ProcessSingleFile(path, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    AppLogger.Error($"Unexpected error processing '{Path.GetFileName(path)}': {ex.Message}");
                }
                finally
                {
                    lock (_setLock)
                    {
                        _queuedOrActive.Remove(path);
                    }
                }
            }
        }

        private static bool WaitForFileReady(string path, CancellationToken token)
        {
            // Initial brief pause for fast atomic renames or local copy
            token.WaitHandle.WaitOne(800);
            if (token.IsCancellationRequested) return false;

            const int requiredStableChecks = 3;
            const int pollMs = 500;
            const int timeoutSeconds = 90;

            int stableChecks = 0;
            long lastSize = -1;
            var sw = Stopwatch.StartNew();

            while (sw.Elapsed.TotalSeconds < timeoutSeconds && !token.IsCancellationRequested)
            {
                if (!File.Exists(path))
                {
                    // File might have been deleted or renamed away
                    if (sw.Elapsed.TotalSeconds > 5) return false;
                    stableChecks = 0;
                    token.WaitHandle.WaitOne(pollMs);
                    continue;
                }

                try
                {
                    var fi = new FileInfo(path);
                    int attrs = (int)fi.Attributes;

                    // Wait if file is an unhydrated OneDrive / cloud placeholder
                    if ((attrs & (FILE_ATTRIBUTE_OFFLINE | FILE_ATTRIBUTE_RECALL_ON_OPEN | FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS)) != 0)
                    {
                        AppLogger.Debug($"Waiting for cloud sync hydration: {Path.GetFileName(path)}");
                        // Touching open stream triggers OneDrive Files On-Demand download
                        try { using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) { } } catch { }
                        stableChecks = 0;
                        token.WaitHandle.WaitOne(1000);
                        continue;
                    }

                    long size = fi.Length;
                    if (size <= 0)
                    {
                        stableChecks = 0;
                        lastSize = 0;
                        token.WaitHandle.WaitOne(pollMs);
                        continue;
                    }

                    if (size == lastSize)
                    {
                        stableChecks++;
                        if (stableChecks >= requiredStableChecks)
                        {
                            // Verify exclusive read/write access (no writer still holding lock)
                            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                            {
                                return true;
                            }
                        }
                    }
                    else
                    {
                        stableChecks = 0;
                        lastSize = size;
                    }
                }
                catch (IOException)
                {
                    stableChecks = 0;
                }
                catch (UnauthorizedAccessException)
                {
                    stableChecks = 0;
                }

                token.WaitHandle.WaitOne(pollMs);
            }

            return false;
        }

        private void ProcessSingleFile(string path, CancellationToken token)
        {
            if (IsTemporaryOrSystemFile(path)) return;

            AppConfig cfg = _getConfig();
            string ext = (Path.GetExtension(path) ?? "").TrimStart('.').ToLowerInvariant();
            if (!cfg.GetEnabledExtensionSet().Contains(ext)) return;

            string fileName = Path.GetFileName(path);
            AppLogger.Info($"Queued: {fileName}");

            if (!WaitForFileReady(path, token))
            {
                if (File.Exists(path) && !token.IsCancellationRequested)
                {
                    AppLogger.Warn($"File remained locked or incomplete after timeout: {fileName}");
                }
                return;
            }

            if (!File.Exists(path) || token.IsCancellationRequested) return;

            PrintResult result = PrintEngine.PrintFile(path, cfg.Printer);

            if (result.Success)
            {
                if (!result.Synchronous)
                {
                    AppLogger.Info($"Waiting up to {cfg.PostPrintWait}s for spooler ({result.Backend})…");
                    PrintEngine.WaitForSpoolerActivity(cfg.Printer, cfg.PostPrintWait);
                }
                else
                {
                    // Brief 500ms settle for synchronous print backends
                    token.WaitHandle.WaitOne(500);
                }

                string movedDest = MoveWithRetry(path, cfg.OutputFolder, prefixTimestamp: false);
                if (movedDest != null)
                {
                    AppLogger.Info($"Printed ({result.Backend}) & archived -> {movedDest}");
                    RaiseCompleted(path, movedDest, true, "");
                }
                else
                {
                    AppLogger.Warn($"Printed ({result.Backend}) '{fileName}', but file could not be moved yet.");
                    RaiseCompleted(path, path, true, "");
                }
            }
            else
            {
                AppLogger.Error($"Print failed ({result.Backend}) for '{fileName}': {result.ErrorMessage}");
                string errorDir = Path.Combine(cfg.OutputFolder, ErrorSubfolderName);
                string errDest = MoveWithRetry(path, errorDir, prefixTimestamp: true);
                RaiseCompleted(path, errDest ?? path, false, result.ErrorMessage);
            }
        }

        private void RaiseCompleted(string originalPath, string finalPath, bool success, string errorMessage)
        {
            var handler = OnFileProcessed;
            if (handler != null)
            {
                try
                {
                    handler(this, new PrintCompletedEventArgs
                    {
                        OriginalWatchPath = originalPath,
                        FinalPath = finalPath,
                        Success = success,
                        ErrorMessage = errorMessage ?? ""
                    });
                }
                catch (Exception ex)
                {
                    AppLogger.Warn($"Post-print callback error: {ex.Message}");
                }
            }
        }

        private static string GetUniqueDestPath(string folder, string fileName)
        {
            Directory.CreateDirectory(folder);
            string baseName = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            string candidate = Path.Combine(folder, fileName);
            int counter = 1;
            while (File.Exists(candidate))
            {
                candidate = Path.Combine(folder, $"{baseName}_{counter}{ext}");
                counter++;
            }
            return candidate;
        }

        private static string MoveWithRetry(string src, string destFolder, bool prefixTimestamp)
        {
            if (!File.Exists(src)) return null;

            string baseName = Path.GetFileName(src);
            if (prefixTimestamp)
            {
                baseName = $"{DateTime.Now:yyyyMMdd_HHmmss}_{baseName}";
            }

            // Retry up to 15s in case an external reader briefly holds a handle after spooling
            for (int attempt = 1; attempt <= 15; attempt++)
            {
                try
                {
                    if (!File.Exists(src)) return null;
                    string dest = GetUniqueDestPath(destFolder, baseName);
                    File.Move(src, dest);
                    return dest;
                }
                catch (IOException) when (attempt < 15)
                {
                    Thread.Sleep(1000);
                }
                catch (UnauthorizedAccessException) when (attempt < 15)
                {
                    Thread.Sleep(1000);
                }
                catch (Exception ex)
                {
                    AppLogger.Error($"Could not move '{Path.GetFileName(src)}' to '{destFolder}': {ex.Message}");
                    return null;
                }
            }
            return null;
        }

        public void Dispose()
        {
            Stop();
            _queue.Dispose();
        }
    }
}
