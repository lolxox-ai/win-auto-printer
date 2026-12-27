using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PrintWatcher
{
    [DataContract]
    public sealed class CloudJobDto
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "filename")] public string Filename { get; set; }
        [DataMember(Name = "rel_path")] public string RelPath { get; set; }
        [DataMember(Name = "size")] public long Size { get; set; }
        [DataMember(Name = "sha256")] public string Sha256 { get; set; }
        [DataMember(Name = "status")] public string Status { get; set; }
        [DataMember(Name = "error")] public string Error { get; set; }
    }

    [DataContract]
    public sealed class CloudJobsEnvelope
    {
        [DataMember(Name = "ok")] public bool Ok { get; set; }
        [DataMember(Name = "error")] public string Error { get; set; }
        [DataMember(Name = "service")] public string Service { get; set; }
        [DataMember(Name = "jobs")] public List<CloudJobDto> Jobs { get; set; }
        [DataMember(Name = "job")] public CloudJobDto Job { get; set; }
    }

    [DataContract]
    internal sealed class PendingAckRecord
    {
        [DataMember(Name = "job_id")] public string JobId { get; set; }
        [DataMember(Name = "status")] public string Status { get; set; }
        [DataMember(Name = "error")] public string Error { get; set; }
    }

    [DataContract]
    internal sealed class CloudJobJournal
    {
        // Normalized full local path -> Cloudflare Job ID
        [DataMember(Name = "active_files")]
        public Dictionary<string, string> ActiveFiles { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // ACKs waiting to be delivered if network blipped right after print finished
        [DataMember(Name = "pending_acks")]
        public List<PendingAckRecord> PendingAcks { get; set; } = new List<PendingAckRecord>();
    }

    /// <summary>
    /// Connects outbound-only over standard port 443 (WSS WebSocket with automatic fallback
    /// to HTTPS Long-Poll if corporate proxy blocks WebSockets). Uses Windows native TLS & system proxy.
    /// Downloads files from Cloudflare R2, verifies SHA-256, queues for local printing, and sends
    /// post-print ACK so R2 and the USARM Syncthing folder auto-delete the file only after print succeeds.
    /// </summary>
    public sealed class CloudflareReceiver : IDisposable
    {
        private readonly Func<AppConfig> _getConfig;
        private readonly Action<string> _onConnectionStatusChanged;
        private readonly Action<string> _enqueueLocalPrintFile;
        private readonly object _journalLock = new object();

        private CloudJobJournal _journal;
        private HttpClient _http;
        private CancellationTokenSource _cts;
        private Task _runnerTask;
        private readonly SemaphoreSlim _syncGate = new SemaphoreSlim(1, 1);

        static CloudflareReceiver()
        {
            // Enable TLS 1.2 and TLS 1.3 (0x3000) via Windows native SChannel
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            try
            {
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)12288;
            }
            catch { }
        }

        public CloudflareReceiver(
            Func<AppConfig> getConfig,
            Action<string> enqueueLocalPrintFile,
            Action<string> onConnectionStatusChanged)
        {
            _getConfig = getConfig;
            _enqueueLocalPrintFile = enqueueLocalPrintFile;
            _onConnectionStatusChanged = onConnectionStatusChanged;
            _journal = LoadJournal();
        }

        public static async Task<Tuple<bool, string>> TestConnectionAsync(string workerUrl, string apiToken)
        {
            string baseUrl = (workerUrl ?? "").Trim().TrimEnd('/');
            string token = (apiToken ?? "").Trim();

            if (string.IsNullOrEmpty(baseUrl) || !baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                !baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                return Tuple.Create(false, "Worker URL must start with https://");
            }
            if (token.Length < 8)
            {
                return Tuple.Create(false, "API Token must be at least 8 characters.");
            }

            using (var client = CreateCorporateSafeHttpClient(token, TimeSpan.FromSeconds(15)))
            {
                try
                {
                    using (var resp = await client.GetAsync(baseUrl + "/api/health").ConfigureAwait(false))
                    {
                        string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (!resp.IsSuccessStatusCode)
                        {
                            return Tuple.Create(false, $"HTTP {(int)resp.StatusCode}: {body}");
                        }
                        return Tuple.Create(true, "Connected to Cloudflare Worker & R2 queue.");
                    }
                }
                catch (Exception ex)
                {
                    return Tuple.Create(false, ex.Message);
                }
            }
        }

        public void Start()
        {
            Stop();
            AppConfig cfg = _getConfig();
            if (!cfg.CloudflareEnabled)
            {
                UpdateStatus("Local Only");
                return;
            }

            _http = CreateCorporateSafeHttpClient(cfg.CloudflareApiToken, TimeSpan.FromSeconds(90));
            _cts = new CancellationTokenSource();
            CancellationToken token = _cts.Token;
            _runnerTask = Task.Run(() => RunLoopAsync(cfg.CloudflareWorkerUrl, cfg.CloudflareApiToken, token), token);
        }

        public void Stop()
        {
            try { _cts?.Cancel(); } catch { }
            try { _runnerTask?.Wait(1500); } catch { }
            try { _http?.Dispose(); } catch { }
            _http = null;
            _cts = null;
            _runnerTask = null;
        }

        public void TriggerImmediateSync()
        {
            AppConfig cfg = _getConfig();
            if (!cfg.CloudflareEnabled || _http == null || _cts == null || _cts.IsCancellationRequested)
            {
                return;
            }
            CancellationToken token = _cts.Token;
            string url = cfg.CloudflareWorkerUrl;
            Task.Run(() => SyncPendingJobsAsync(url, token), token);
        }

        /// <summary>
        /// Called by FolderWatcherService after a file finishes printing (or moves to print_errors).
        /// If the file originated from Cloudflare R2, sends POST /api/jobs/{id}/ack to delete from R2 & USARM.
        /// </summary>
        public void NotifyLocalPrintCompleted(string originalWatchPath, bool printSucceeded, string errorMessage)
        {
            string normPath;
            try { normPath = Path.GetFullPath(originalWatchPath); } catch { return; }

            string jobId = null;
            lock (_journalLock)
            {
                if (_journal.ActiveFiles.TryGetValue(normPath, out jobId))
                {
                    _journal.ActiveFiles.Remove(normPath);
                    _journal.PendingAcks.Add(new PendingAckRecord
                    {
                        JobId = jobId,
                        Status = printSucceeded ? "printed" : "failed",
                        Error = printSucceeded ? "" : (errorMessage ?? "Print failed")
                    });
                    SaveJournalLocked();
                }
            }

            if (!string.IsNullOrEmpty(jobId))
            {
                Task.Run(() => FlushPendingAcksAsync(CancellationToken.None));
            }
        }

        private static HttpClient CreateCorporateSafeHttpClient(string apiToken, TimeSpan timeout)
        {
            var handler = new HttpClientHandler
            {
                UseProxy = true,
                Proxy = WebRequest.GetSystemWebProxy(),
                UseDefaultCredentials = true
            };
            if (handler.Proxy != null)
            {
                handler.Proxy.Credentials = CredentialCache.DefaultNetworkCredentials;
            }

            var client = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = timeout
            };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiToken);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("PrintWatcher/5.0");
            return client;
        }

        private async Task RunLoopAsync(string workerUrl, string apiToken, CancellationToken token)
        {
            string baseUrl = workerUrl.Trim().TrimEnd('/');
            bool preferLongPoll = false;
            int wsFailures = 0;

            while (!token.IsCancellationRequested)
            {
                await FlushPendingAcksAsync(token).ConfigureAwait(false);
                await SyncPendingJobsAsync(baseUrl, token).ConfigureAwait(false);

                if (!preferLongPoll)
                {
                    bool wsCleanSession = await RunWebSocketSessionAsync(baseUrl, apiToken, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested) break;

                    if (!wsCleanSession)
                    {
                        wsFailures++;
                        if (wsFailures >= 2)
                        {
                            AppLogger.Info("Cloudflare WebSocket blocked or dropped by proxy — switching to HTTPS Long-Poll mode.");
                            preferLongPoll = true;
                        }
                        else
                        {
                            await DelaySafe(2000, token).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        wsFailures = 0;
                        await DelaySafe(1000, token).ConfigureAwait(false);
                    }
                }
                else
                {
                    await RunLongPollCycleAsync(baseUrl, token).ConfigureAwait(false);
                }
            }
        }

        private async Task<bool> RunWebSocketSessionAsync(string baseUrl, string apiToken, CancellationToken token)
        {
            string wsUrl;
            if (baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                wsUrl = "wss://" + baseUrl.Substring("https://".Length) + "/api/ws?role=pc";
            else if (baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                wsUrl = "ws://" + baseUrl.Substring("http://".Length) + "/api/ws?role=pc";
            else
                return false;

            bool connectedAtLeastOnce = false;
            using (var ws = new ClientWebSocket())
            {
                ws.Options.SetRequestHeader("Authorization", "Bearer " + apiToken);
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
                try
                {
                    IWebProxy sysProxy = WebRequest.GetSystemWebProxy();
                    if (sysProxy != null)
                    {
                        sysProxy.Credentials = CredentialCache.DefaultNetworkCredentials;
                        ws.Options.Proxy = sysProxy;
                    }
                }
                catch { }

                try
                {
                    await ws.ConnectAsync(new Uri(wsUrl), token).ConfigureAwait(false);
                    connectedAtLeastOnce = true;
                    UpdateStatus("Cloudflare WSS Connected");
                    AppLogger.Info("Connected to Cloudflare real-time notification channel (WSS/443).");

                    // Immediately reconcile any jobs queued while reconnecting
                    await SyncPendingJobsAsync(baseUrl, token).ConfigureAwait(false);

                    byte[] buffer = new byte[8192];
                    while (ws.State == WebSocketState.Open && !token.IsCancellationRequested)
                    {
                        var segment = new ArraySegment<byte>(buffer);
                        using (var ms = new MemoryStream())
                        {
                            WebSocketReceiveResult recv;
                            do
                            {
                                recv = await ws.ReceiveAsync(segment, token).ConfigureAwait(false);
                                if (recv.MessageType == WebSocketMessageType.Close)
                                {
                                    return connectedAtLeastOnce;
                                }
                                ms.Write(buffer, 0, recv.Count);
                            }
                            while (!recv.EndOfMessage);

                            string msg = Encoding.UTF8.GetString(ms.ToArray());
                            if (msg.Contains("\"job_created\""))
                            {
                                await SyncPendingJobsAsync(baseUrl, token).ConfigureAwait(false);
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return true;
                }
                catch (Exception ex)
                {
                    AppLogger.Debug($"WSS session ended: {ex.Message}");
                }
            }

            return connectedAtLeastOnce;
        }

        private async Task RunLongPollCycleAsync(string baseUrl, CancellationToken token)
        {
            UpdateStatus("Cloudflare HTTPS Poll");
            try
            {
                string excludeCsv = GetKnownJobIdsCsv();
                string url = $"{baseUrl}/api/poll?role=pc&timeout=25";
                if (!string.IsNullOrEmpty(excludeCsv))
                {
                    url += "&exclude=" + Uri.EscapeDataString(excludeCsv);
                }

                using (var resp = await _http.GetAsync(url, token).ConfigureAwait(false))
                {
                    if (resp.IsSuccessStatusCode)
                    {
                        byte[] raw = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                        var env = DeserializeJson<CloudJobsEnvelope>(raw);
                        if (env?.Jobs != null && env.Jobs.Count > 0)
                        {
                            await ProcessPendingJobListAsync(baseUrl, env.Jobs, token).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        await DelaySafe(5000, token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                UpdateStatus("Cloudflare Reconnecting…");
                AppLogger.Warn($"Cloudflare poll error (retrying in 5s): {ex.Message}");
                await DelaySafe(5000, token).ConfigureAwait(false);
            }
        }

        private string GetKnownJobIdsCsv()
        {
            lock (_journalLock)
            {
                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (string id in _journal.ActiveFiles.Values) ids.Add(id);
                foreach (var ack in _journal.PendingAcks) ids.Add(ack.JobId);
                return string.Join(",", ids);
            }
        }

        private async Task SyncPendingJobsAsync(string baseUrl, CancellationToken token)
        {
            if (_http == null || token.IsCancellationRequested) return;
            if (!await _syncGate.WaitAsync(0, token).ConfigureAwait(false)) return;

            try
            {
                await FlushPendingAcksAsync(token).ConfigureAwait(false);

                using (var resp = await _http.GetAsync($"{baseUrl}/api/jobs?status=pending", token).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) return;
                    byte[] raw = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    var env = DeserializeJson<CloudJobsEnvelope>(raw);
                    if (env?.Jobs != null && env.Jobs.Count > 0)
                    {
                        await ProcessPendingJobListAsync(baseUrl, env.Jobs, token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Could not fetch pending Cloudflare print jobs: {ex.Message}");
            }
            finally
            {
                _syncGate.Release();
            }
        }

        private async Task ProcessPendingJobListAsync(string baseUrl, List<CloudJobDto> jobs, CancellationToken token)
        {
            AppConfig cfg = _getConfig();
            if (string.IsNullOrWhiteSpace(cfg.WatchFolder) || !Directory.Exists(cfg.WatchFolder))
            {
                return;
            }

            HashSet<string> allowedExts = cfg.GetEnabledExtensionSet();

            foreach (var job in jobs)
            {
                if (token.IsCancellationRequested) break;
                if (job == null || string.IsNullOrWhiteSpace(job.Id)) continue;

                // Skip if already downloaded and currently waiting to print (or waiting to flush ACK)
                if (IsJobAlreadyTracked(job.Id, out string trackedPath))
                {
                    if (!string.IsNullOrEmpty(trackedPath) && File.Exists(trackedPath))
                    {
                        _enqueueLocalPrintFile(trackedPath);
                    }
                    continue;
                }

                string safeName = SanitizeFileName(job.Filename);
                string ext = (Path.GetExtension(safeName) ?? "").TrimStart('.').ToLowerInvariant();
                if (!allowedExts.Contains(ext))
                {
                    AppLogger.Warn($"Skipping Cloudflare file '{safeName}' (.{ext} is disabled in PrintWatcher).");
                    continue;
                }

                await DownloadAndStageJobAsync(baseUrl, cfg.WatchFolder, job, safeName, token).ConfigureAwait(false);
            }
        }

        private bool IsJobAlreadyTracked(string jobId, out string existingPath)
        {
            existingPath = null;
            lock (_journalLock)
            {
                if (_journal.PendingAcks.Any(a => a.JobId == jobId))
                {
                    return true;
                }

                foreach (var kv in _journal.ActiveFiles.ToList())
                {
                    if (kv.Value == jobId)
                    {
                        if (File.Exists(kv.Key))
                        {
                            existingPath = kv.Key;
                            return true;
                        }
                        // Local staged file vanished before print completed — allow re-download from R2
                        _journal.ActiveFiles.Remove(kv.Key);
                        SaveJournalLocked();
                        return false;
                    }
                }
            }
            return false;
        }

        private async Task DownloadAndStageJobAsync(
            string baseUrl, string watchFolder, CloudJobDto job, string safeName, CancellationToken token)
        {
            string tempPartPath = Path.Combine(watchFolder, $".{job.Id}.cfpart");
            try
            {
                AppLogger.Info($"Downloading from Cloudflare R2: {safeName} ({job.Size:N0} bytes)…");
                string url = $"{baseUrl}/api/jobs/{Uri.EscapeDataString(job.Id)}/download";

                using (var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode)
                    {
                        AppLogger.Warn($"Download HTTP {(int)resp.StatusCode} for '{safeName}'.");
                        return;
                    }

                    string actualSha;
                    using (var netStream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var fs = new FileStream(tempPartPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var sha = SHA256.Create())
                    {
                        byte[] buf = new byte[65536];
                        int read;
                        while ((read = await netStream.ReadAsync(buf, 0, buf.Length, token).ConfigureAwait(false)) > 0)
                        {
                            fs.Write(buf, 0, read);
                            sha.TransformBlock(buf, 0, read, null, 0);
                        }
                        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                        actualSha = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
                    }

                    if (!string.IsNullOrWhiteSpace(job.Sha256) &&
                        !string.Equals(actualSha, job.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(tempPartPath);
                        AppLogger.Error($"SHA-256 mismatch for '{safeName}' (expected {job.Sha256}, got {actualSha}).");
                        return;
                    }
                }

                string finalDest = ReserveUniqueWatchPath(watchFolder, safeName);
                string normDest = Path.GetFullPath(finalDest);

                // Persist mapping BEFORE atomic move so FolderWatcherService completion always finds the jobId
                lock (_journalLock)
                {
                    _journal.ActiveFiles[normDest] = job.Id;
                    SaveJournalLocked();
                }

                File.Move(tempPartPath, normDest);
                AppLogger.Info($"Downloaded & verified SHA-256 -> {Path.GetFileName(normDest)}");
                _enqueueLocalPrintFile(normDest);
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tempPartPath)) File.Delete(tempPartPath); } catch { }
                AppLogger.Error($"Failed downloading '{safeName}': {ex.Message}");
            }
        }

        private async Task FlushPendingAcksAsync(CancellationToken token)
        {
            AppConfig cfg = _getConfig();
            if (!cfg.CloudflareEnabled || string.IsNullOrWhiteSpace(cfg.CloudflareWorkerUrl) ||
                string.IsNullOrWhiteSpace(cfg.CloudflareApiToken))
            {
                return;
            }

            List<PendingAckRecord> snapshot;
            lock (_journalLock)
            {
                if (_journal.PendingAcks.Count == 0) return;
                snapshot = _journal.PendingAcks.ToList();
            }

            string baseUrl = cfg.CloudflareWorkerUrl.Trim().TrimEnd('/');
            using (var client = CreateCorporateSafeHttpClient(cfg.CloudflareApiToken, TimeSpan.FromSeconds(25)))
            {
                foreach (var ack in snapshot)
                {
                    if (token.IsCancellationRequested) break;
                    try
                    {
                        string payload = $"{{\"status\":\"{EscapeJson(ack.Status)}\",\"error\":\"{EscapeJson(ack.Error)}\"}}";
                        var content = new StringContent(payload, Encoding.UTF8, "application/json");
                        string ackUrl = $"{baseUrl}/api/jobs/{Uri.EscapeDataString(ack.JobId)}/ack";

                        using (var resp = await client.PostAsync(ackUrl, content, token).ConfigureAwait(false))
                        {
                            if (resp.IsSuccessStatusCode || (int)resp.StatusCode == 404)
                            {
                                lock (_journalLock)
                                {
                                    _journal.PendingAcks.RemoveAll(p => p.JobId == ack.JobId);
                                    SaveJournalLocked();
                                }
                                if (resp.IsSuccessStatusCode)
                                {
                                    AppLogger.Info($"Cloudflare R2 & USARM notified ({ack.Status}) -> remote auto-delete triggered (job={ack.JobId}).");
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn($"Will retry Cloudflare post-print ACK ({ack.JobId}): {ex.Message}");
                    }
                }
            }
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "document.pdf";
            string baseName = Path.GetFileName(name.Replace('\\', '/'));
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                baseName = baseName.Replace(c, '_');
            }
            return string.IsNullOrWhiteSpace(baseName) ? "document.pdf" : baseName;
        }

        private static string ReserveUniqueWatchPath(string folder, string fileName)
        {
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            string candidate = Path.Combine(folder, fileName);
            int idx = 1;
            while (File.Exists(candidate))
            {
                candidate = Path.Combine(folder, $"{stem}_{idx}{ext}");
                idx++;
            }
            return candidate;
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
        }

        private static T DeserializeJson<T>(byte[] utf8Bytes) where T : class
        {
            var ser = new DataContractJsonSerializer(typeof(T));
            using (var ms = new MemoryStream(utf8Bytes))
            {
                return ser.ReadObject(ms) as T;
            }
        }

        private static CloudJobJournal LoadJournal()
        {
            try
            {
                if (File.Exists(AppConfig.JournalPath))
                {
                    byte[] raw = File.ReadAllBytes(AppConfig.JournalPath);
                    var settings = new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true };
                    var ser = new DataContractJsonSerializer(typeof(CloudJobJournal), settings);
                    using (var ms = new MemoryStream(raw))
                    {
                        var j = ser.ReadObject(ms) as CloudJobJournal;
                        if (j != null)
                        {
                            j.ActiveFiles = new Dictionary<string, string>(
                                j.ActiveFiles ?? new Dictionary<string, string>(),
                                StringComparer.OrdinalIgnoreCase);
                            j.PendingAcks = j.PendingAcks ?? new List<PendingAckRecord>();
                            return j;
                        }
                    }
                }
            }
            catch { }
            return new CloudJobJournal();
        }

        private void SaveJournalLocked()
        {
            try
            {
                var settings = new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true };
                var ser = new DataContractJsonSerializer(typeof(CloudJobJournal), settings);
                using (var ms = new MemoryStream())
                {
                    ser.WriteObject(ms, _journal);
                    string tmp = AppConfig.JournalPath + ".tmp";
                    File.WriteAllBytes(tmp, ms.ToArray());
                    if (File.Exists(AppConfig.JournalPath)) File.Delete(AppConfig.JournalPath);
                    File.Move(tmp, AppConfig.JournalPath);
                }
            }
            catch { }
        }

        private void UpdateStatus(string text)
        {
            try { _onConnectionStatusChanged?.Invoke(text); } catch { }
        }

        private static async Task DelaySafe(int ms, CancellationToken token)
        {
            try { await Task.Delay(ms, token).ConfigureAwait(false); } catch { }
        }

        public void Dispose()
        {
            Stop();
            _syncGate.Dispose();
        }
    }
}
