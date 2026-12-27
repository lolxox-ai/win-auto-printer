using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PrintWatcher
{
    public sealed class MainForm : Form
    {
        private const string AppTitle = "PrintWatcher v5";

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        private AppConfig _config;
        private FolderWatcherService _watcherService;
        private CloudflareReceiver _cfReceiver;
        private bool _isMonitoring;
        private bool _allowExit;
        private string _cloudChannelStatus = "Local Only";

        // UI Controls
        private TextBox _txtWatchFolder;
        private TextBox _txtOutputFolder;
        private ComboBox _cmbPrinter;
        private readonly Dictionary<string, CheckBox> _chkExtensions = new Dictionary<string, CheckBox>(StringComparer.OrdinalIgnoreCase);

        private CheckBox _chkCfEnable;
        private TextBox _txtCfUrl;
        private TextBox _txtCfToken;
        private CheckBox _chkShowToken;
        private Button _btnTestCf;

        private CheckBox _chkAutoStart;
        private CheckBox _chkMinToTray;
        private NumericUpDown _numWaitSeconds;

        private Button _btnToggle;
        private Button _btnScanNow;
        private Label _lblStatus;
        private TextBox _txtLog;

        private NotifyIcon _trayIcon;
        private ToolStripMenuItem _trayToggleItem;
        private Icon _generatedIcon;

        public MainForm()
        {
            _config = AppConfig.Load();
            InitializeUi();
            InitializeTray();

            AppLogger.OnLogLine += AppendLogLineThreadSafe;

            _watcherService = new FolderWatcherService(SnapshotConfigFromUi);
            _cfReceiver = new CloudflareReceiver(
                SnapshotConfigFromUi,
                path => _watcherService.EnqueuePath(path),
                OnCloudStatusChanged);

            _watcherService.OnFileProcessed += (s, e) =>
            {
                _cfReceiver.NotifyLocalPrintCompleted(e.OriginalWatchPath, e.Success, e.ErrorMessage);
            };

            PopulatePrinters();
            AppLogger.Info($"{AppTitle} ready. Config: {AppConfig.ConfigPath}");

            if (_config.AutoStart)
            {
                Shown += (s, e) => StartMonitoring();
            }
        }

        private void InitializeUi()
        {
            Text = AppTitle;
            Font = new Font("Segoe UI", 9f, FontStyle.Regular);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(690, 620);

            _generatedIcon = CreatePrinterIcon();
            if (_generatedIcon != null)
            {
                Icon = _generatedIcon;
            }

            int y = 12;
            const int left = 12;
            const int width = 666;

            // 1. Folders Group
            var grpFolders = new GroupBox
            {
                Text = "Folders",
                Location = new Point(left, y),
                Size = new Size(width, 86)
            };

            grpFolders.Controls.Add(new Label { Text = "Watch folder:", Location = new Point(12, 25), AutoSize = true });
            _txtWatchFolder = new TextBox { Location = new Point(115, 22), Size = new Size(452, 23), Text = _config.WatchFolder };
            var btnBrowseWatch = new Button { Text = "Browse…", Location = new Point(575, 21), Size = new Size(78, 25) };
            btnBrowseWatch.Click += (s, e) => BrowseFolder(_txtWatchFolder, "Select Watch Folder");
            grpFolders.Controls.AddRange(new Control[] { _txtWatchFolder, btnBrowseWatch });

            grpFolders.Controls.Add(new Label { Text = "Printed folder:", Location = new Point(12, 55), AutoSize = true });
            _txtOutputFolder = new TextBox { Location = new Point(115, 52), Size = new Size(452, 23), Text = _config.OutputFolder };
            var btnBrowseOut = new Button { Text = "Browse…", Location = new Point(575, 51), Size = new Size(78, 25) };
            btnBrowseOut.Click += (s, e) => BrowseFolder(_txtOutputFolder, "Select Output (Printed) Folder");
            grpFolders.Controls.AddRange(new Control[] { _txtOutputFolder, btnBrowseOut });

            Controls.Add(grpFolders);
            y += grpFolders.Height + 8;

            // 2. Printer & Extensions Group
            var grpPrinter = new GroupBox
            {
                Text = "Printer & File Types",
                Location = new Point(left, y),
                Size = new Size(width, 92)
            };

            grpPrinter.Controls.Add(new Label { Text = "Printer:", Location = new Point(12, 25), AutoSize = true });
            _cmbPrinter = new ComboBox
            {
                Location = new Point(115, 22),
                Size = new Size(452, 23),
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            var btnRefreshPrinters = new Button { Text = "Refresh", Location = new Point(575, 21), Size = new Size(78, 25) };
            btnRefreshPrinters.Click += (s, e) => PopulatePrinters();
            grpPrinter.Controls.AddRange(new Control[] { _cmbPrinter, btnRefreshPrinters });

            grpPrinter.Controls.Add(new Label { Text = "Extensions:", Location = new Point(12, 58), AutoSize = true });
            int extX = 115;
            foreach (string ext in AppConfig.AllSupportedExtensions)
            {
                bool isChecked = _config.Extensions != null && _config.Extensions.TryGetValue(ext, out bool v) && v;
                var chk = new CheckBox
                {
                    Text = "." + ext,
                    Checked = isChecked,
                    AutoSize = true,
                    Location = new Point(extX, 57)
                };
                _chkExtensions[ext] = chk;
                grpPrinter.Controls.Add(chk);
                extX += 66;
            }

            Controls.Add(grpPrinter);
            y += grpPrinter.Height + 8;

            // 3. Cloudflare R2 Sync Group
            var grpCloud = new GroupBox
            {
                Text = "Cloudflare R2 Sync (Outbound HTTPS 443 — Zero Open Ports)",
                Location = new Point(left, y),
                Size = new Size(width, 114)
            };

            _chkCfEnable = new CheckBox
            {
                Text = "Enable Cloudflare R2 auto-download & post-print cloud delete (USARM pipeline)",
                Checked = _config.CloudflareEnabled,
                AutoSize = true,
                Location = new Point(14, 22)
            };
            _chkCfEnable.CheckedChanged += (s, e) => UpdateCloudControlsEnabled();
            grpCloud.Controls.Add(_chkCfEnable);

            grpCloud.Controls.Add(new Label { Text = "Worker URL:", Location = new Point(12, 52), AutoSize = true });
            _txtCfUrl = new TextBox
            {
                Location = new Point(115, 49),
                Size = new Size(452, 23),
                Text = _config.CloudflareWorkerUrl
            };
            _btnTestCf = new Button { Text = "Test", Location = new Point(575, 48), Size = new Size(78, 25) };
            _btnTestCf.Click += async (s, e) => await OnTestCloudflareClickedAsync();
            grpCloud.Controls.AddRange(new Control[] { _txtCfUrl, _btnTestCf });

            grpCloud.Controls.Add(new Label { Text = "API Token:", Location = new Point(12, 82), AutoSize = true });
            _txtCfToken = new TextBox
            {
                Location = new Point(115, 79),
                Size = new Size(452, 23),
                UseSystemPasswordChar = true,
                Text = _config.CloudflareApiToken
            };
            _chkShowToken = new CheckBox { Text = "Show", Location = new Point(577, 81), AutoSize = true };
            _chkShowToken.CheckedChanged += (s, e) => _txtCfToken.UseSystemPasswordChar = !_chkShowToken.Checked;
            grpCloud.Controls.AddRange(new Control[] { _txtCfToken, _chkShowToken });

            UpdateCloudControlsEnabled();
            Controls.Add(grpCloud);
            y += grpCloud.Height + 8;

            // 4. Controls & Options Row
            var pnlControls = new Panel
            {
                Location = new Point(left, y),
                Size = new Size(width, 62)
            };

            _btnToggle = new Button
            {
                Text = "▶ Start Monitoring",
                Location = new Point(0, 2),
                Size = new Size(150, 30),
                Font = new Font("Segoe UI", 9f, FontStyle.Bold)
            };
            _btnToggle.Click += (s, e) => ToggleMonitoring();

            _btnScanNow = new Button
            {
                Text = "⟳ Scan / Sync Now",
                Location = new Point(158, 2),
                Size = new Size(135, 30),
                Enabled = false
            };
            _btnScanNow.Click += (s, e) =>
            {
                _watcherService.ScanExisting();
                _cfReceiver.TriggerImmediateSync();
            };

            _lblStatus = new Label
            {
                Text = "● Stopped",
                ForeColor = Color.DimGray,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(305, 9)
            };

            _chkAutoStart = new CheckBox
            {
                Text = "Auto-start on launch",
                Checked = _config.AutoStart,
                AutoSize = true,
                Location = new Point(2, 39)
            };
            _chkMinToTray = new CheckBox
            {
                Text = "Minimize to tray on close",
                Checked = _config.MinimizeToTray,
                AutoSize = true,
                Location = new Point(165, 39)
            };

            var lblWait = new Label
            {
                Text = "Shell fallback wait (s):",
                AutoSize = true,
                Location = new Point(468, 40)
            };
            _numWaitSeconds = new NumericUpDown
            {
                Minimum = 2,
                Maximum = 60,
                Value = Math.Min(60, Math.Max(2, _config.PostPrintWait)),
                Location = new Point(606, 37),
                Size = new Size(58, 23)
            };

            pnlControls.Controls.AddRange(new Control[]
            {
                _btnToggle, _btnScanNow, _lblStatus,
                _chkAutoStart, _chkMinToTray, lblWait, _numWaitSeconds
            });
            Controls.Add(pnlControls);
            y += pnlControls.Height + 4;

            // 5. Activity Log Group
            var grpLog = new GroupBox
            {
                Text = "Activity Log",
                Location = new Point(left, y),
                Size = new Size(width, ClientSize.Height - y - 12)
            };

            _txtLog = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                BackColor = Color.FromArgb(250, 250, 252),
                Font = new Font("Microsoft YaHei", 9f, FontStyle.Regular),
                Location = new Point(10, 20),
                Size = new Size(width - 20, grpLog.Height - 58)
            };

            var btnOpenOut = new Button
            {
                Text = "Open Printed Folder",
                Location = new Point(width - 338, grpLog.Height - 32),
                Size = new Size(132, 25)
            };
            btnOpenOut.Click += (s, e) => OpenPathInExplorer(_txtOutputFolder.Text);

            var btnClearLog = new Button
            {
                Text = "Clear Log",
                Location = new Point(width - 198, grpLog.Height - 32),
                Size = new Size(88, 25)
            };
            btnClearLog.Click += (s, e) => _txtLog.Clear();

            var btnOpenLog = new Button
            {
                Text = "Open Log File",
                Location = new Point(width - 102, grpLog.Height - 32),
                Size = new Size(92, 25)
            };
            btnOpenLog.Click += (s, e) => OpenPathInExplorer(AppConfig.LogPath);

            grpLog.Controls.AddRange(new Control[] { _txtLog, btnOpenOut, btnClearLog, btnOpenLog });
            Controls.Add(grpLog);
        }

        private void InitializeTray()
        {
            var menu = new ContextMenuStrip();
            var showItem = new ToolStripMenuItem("Show PrintWatcher", null, (s, e) => RestoreFromTray());
            _trayToggleItem = new ToolStripMenuItem("Start Monitoring", null, (s, e) => ToggleMonitoring());
            var exitItem = new ToolStripMenuItem("Exit", null, (s, e) =>
            {
                _allowExit = true;
                Close();
            });

            menu.Items.Add(showItem);
            menu.Items.Add(_trayToggleItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exitItem);

            _trayIcon = new NotifyIcon
            {
                Icon = _generatedIcon ?? SystemIcons.Application,
                Text = AppTitle,
                Visible = true,
                ContextMenuStrip = menu
            };
            _trayIcon.DoubleClick += (s, e) => RestoreFromTray();
        }

        private static Icon CreatePrinterIcon()
        {
            try
            {
                using (var bmp = new Bitmap(32, 32))
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);

                    using (var paperBrush = new SolidBrush(Color.White))
                    using (var bodyBrush = new SolidBrush(Color.FromArgb(37, 99, 235)))
                    using (var darkPen = new Pen(Color.FromArgb(30, 58, 138), 1.5f))
                    {
                        // Top paper sheet
                        g.FillRectangle(paperBrush, 8, 3, 16, 10);
                        g.DrawRectangle(darkPen, 8, 3, 16, 10);
                        // Printer body
                        g.FillRectangle(bodyBrush, 3, 11, 26, 12);
                        g.DrawRectangle(darkPen, 3, 11, 26, 12);
                        // Bottom printed page
                        g.FillRectangle(paperBrush, 8, 19, 16, 10);
                        g.DrawRectangle(darkPen, 8, 19, 16, 10);
                    }

                    IntPtr hIcon = bmp.GetHicon();
                    try
                    {
                        using (Icon temp = Icon.FromHandle(hIcon))
                        {
                            return (Icon)temp.Clone();
                        }
                    }
                    finally
                    {
                        DestroyIcon(hIcon);
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        private void RestoreFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        private void UpdateCloudControlsEnabled()
        {
            bool on = _chkCfEnable.Checked;
            _txtCfUrl.Enabled = on;
            _txtCfToken.Enabled = on;
            _chkShowToken.Enabled = on;
            _btnTestCf.Enabled = on;
        }

        private void BrowseFolder(TextBox target, string title)
        {
            using (var dlg = new FolderBrowserDialog { Description = title, SelectedPath = target.Text })
            {
                if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                {
                    target.Text = Path.GetFullPath(dlg.SelectedPath);
                }
            }
        }

        private void PopulatePrinters()
        {
            List<string> printers = PrintEngine.GetInstalledPrinters();
            string saved = _cmbPrinter.SelectedItem as string ?? _config.Printer;

            _cmbPrinter.Items.Clear();
            foreach (string p in printers)
            {
                _cmbPrinter.Items.Add(p);
            }

            if (!string.IsNullOrEmpty(saved) && printers.Contains(saved))
            {
                _cmbPrinter.SelectedItem = saved;
            }
            else
            {
                string def = PrintEngine.GetDefaultPrinterName();
                if (!string.IsNullOrEmpty(def) && printers.Contains(def))
                {
                    _cmbPrinter.SelectedItem = def;
                }
                else if (printers.Count > 0)
                {
                    _cmbPrinter.SelectedIndex = 0;
                }
            }

            AppLogger.Info($"Found {printers.Count} printer(s). Selected: {_cmbPrinter.SelectedItem ?? "(none)"}");
        }

        private AppConfig SnapshotConfigFromUi()
        {
            if (InvokeRequired)
            {
                return (AppConfig)Invoke(new Func<AppConfig>(SnapshotConfigFromUi));
            }

            var exts = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _chkExtensions)
            {
                exts[kv.Key] = kv.Value.Checked;
            }

            var cfg = new AppConfig
            {
                WatchFolder = (_txtWatchFolder.Text ?? "").Trim(),
                OutputFolder = (_txtOutputFolder.Text ?? "").Trim(),
                Printer = _cmbPrinter.SelectedItem as string ?? "",
                Extensions = exts,
                PostPrintWait = (int)_numWaitSeconds.Value,
                AutoStart = _chkAutoStart.Checked,
                MinimizeToTray = _chkMinToTray.Checked,
                CloudflareEnabled = _chkCfEnable.Checked,
                CloudflareWorkerUrl = (_txtCfUrl.Text ?? "").Trim().TrimEnd('/'),
                CloudflareApiToken = (_txtCfToken.Text ?? "").Trim()
            };
            cfg.Normalize();
            _config = cfg;
            return cfg;
        }

        private bool ValidateBeforeStart(AppConfig cfg)
        {
            if (string.IsNullOrWhiteSpace(cfg.WatchFolder))
            {
                AppLogger.Error("Watch folder is not set.");
                return false;
            }
            try
            {
                Directory.CreateDirectory(cfg.WatchFolder);
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Watch folder is invalid: {ex.Message}");
                return false;
            }

            if (string.IsNullOrWhiteSpace(cfg.OutputFolder))
            {
                AppLogger.Error("Printed output folder is not set.");
                return false;
            }
            try
            {
                Directory.CreateDirectory(cfg.OutputFolder);
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Cannot create output folder: {ex.Message}");
                return false;
            }

            string watchNorm = Path.GetFullPath(cfg.WatchFolder).TrimEnd(Path.DirectorySeparatorChar);
            string outNorm = Path.GetFullPath(cfg.OutputFolder).TrimEnd(Path.DirectorySeparatorChar);
            if (string.Equals(watchNorm, outNorm, StringComparison.OrdinalIgnoreCase))
            {
                AppLogger.Error("Watch folder and Printed folder cannot be the exact same folder (would cause infinite reprints). Use a subfolder or separate folder.");
                return false;
            }

            if (cfg.GetEnabledExtensionSet().Count == 0)
            {
                AppLogger.Error("Select at least one file extension to print.");
                return false;
            }

            if (string.IsNullOrWhiteSpace(cfg.Printer))
            {
                AppLogger.Error("No printer selected.");
                return false;
            }

            if (cfg.CloudflareEnabled)
            {
                if (string.IsNullOrWhiteSpace(cfg.CloudflareWorkerUrl) ||
                    (!cfg.CloudflareWorkerUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                     !cfg.CloudflareWorkerUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
                {
                    AppLogger.Error("Cloudflare Worker URL must start with https://");
                    return false;
                }
                if (string.IsNullOrWhiteSpace(cfg.CloudflareApiToken) || cfg.CloudflareApiToken.Length < 8)
                {
                    AppLogger.Error("Cloudflare API Token must be at least 8 characters.");
                    return false;
                }
            }

            return true;
        }

        private async System.Threading.Tasks.Task OnTestCloudflareClickedAsync()
        {
            _btnTestCf.Enabled = false;
            try
            {
                var res = await CloudflareReceiver.TestConnectionAsync(_txtCfUrl.Text, _txtCfToken.Text);
                if (res.Item1)
                    AppLogger.Info("Cloudflare test OK: " + res.Item2);
                else
                    AppLogger.Error("Cloudflare test failed: " + res.Item2);
            }
            finally
            {
                _btnTestCf.Enabled = _chkCfEnable.Checked;
            }
        }

        private void ToggleMonitoring()
        {
            if (_isMonitoring)
                StopMonitoring();
            else
                StartMonitoring();
        }

        private void StartMonitoring()
        {
            if (_isMonitoring) return;

            AppConfig cfg = SnapshotConfigFromUi();
            if (!ValidateBeforeStart(cfg)) return;

            cfg.Save();

            _watcherService.Start(cfg.WatchFolder);
            _cfReceiver.Start();
            _isMonitoring = true;

            _btnToggle.Text = "■ Stop Monitoring";
            _trayToggleItem.Text = "Stop Monitoring";
            _btnScanNow.Enabled = true;
            SetInputControlsEnabled(false);
            RefreshStatusBadge();

            AppLogger.Info($"Monitoring started -> {cfg.WatchFolder}");
        }

        private void StopMonitoring()
        {
            if (!_isMonitoring) return;

            _cfReceiver.Stop();
            _watcherService.Stop();
            _isMonitoring = false;

            _btnToggle.Text = "▶ Start Monitoring";
            _trayToggleItem.Text = "Start Monitoring";
            _btnScanNow.Enabled = false;
            SetInputControlsEnabled(true);
            _lblStatus.Text = "● Stopped";
            _lblStatus.ForeColor = Color.DimGray;

            SnapshotConfigFromUi().Save();
            AppLogger.Info("Monitoring stopped.");
        }

        private void SetInputControlsEnabled(bool enabled)
        {
            _txtWatchFolder.Enabled = enabled;
            _txtOutputFolder.Enabled = enabled;
            _cmbPrinter.Enabled = enabled;
            _chkCfEnable.Enabled = enabled;
            if (enabled)
            {
                UpdateCloudControlsEnabled();
            }
            else
            {
                _txtCfUrl.Enabled = false;
                _txtCfToken.Enabled = false;
                _btnTestCf.Enabled = false;
            }
        }

        private void OnCloudStatusChanged(string channelStatus)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<string>(OnCloudStatusChanged), channelStatus); } catch { }
                return;
            }
            _cloudChannelStatus = channelStatus;
            RefreshStatusBadge();
        }

        private void RefreshStatusBadge()
        {
            if (!_isMonitoring)
            {
                _lblStatus.Text = "● Stopped";
                _lblStatus.ForeColor = Color.DimGray;
                return;
            }
            _lblStatus.Text = $"● Active ({_cloudChannelStatus})";
            _lblStatus.ForeColor = Color.FromArgb(22, 163, 74);
        }

        private void AppendLogLineThreadSafe(string line)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<string>(AppendLogLineThreadSafe), line); } catch { }
                return;
            }

            if (_txtLog.TextLength > 120000)
            {
                _txtLog.Text = _txtLog.Text.Substring(_txtLog.TextLength - 60000);
            }
            _txtLog.AppendText(line + Environment.NewLine);
        }

        private static void OpenPathInExplorer(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                if (File.Exists(path) || Directory.Exists(path))
                {
                    Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Could not open '{path}': {ex.Message}");
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_allowExit && e.CloseReason == CloseReason.UserClosing && _chkMinToTray.Checked)
            {
                e.Cancel = true;
                SnapshotConfigFromUi().Save();
                Hide();
                _trayIcon.ShowBalloonTip(
                    1500,
                    AppTitle,
                    _isMonitoring ? "Still monitoring and printing in the background." : "Minimized to system tray.",
                    ToolTipIcon.Info);
                return;
            }

            AppLogger.OnLogLine -= AppendLogLineThreadSafe;
            try { _cfReceiver?.Dispose(); } catch { }
            try { _watcherService?.Dispose(); } catch { }
            try { SnapshotConfigFromUi().Save(); } catch { }

            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            _generatedIcon?.Dispose();

            base.OnFormClosing(e);
        }
    }
}
