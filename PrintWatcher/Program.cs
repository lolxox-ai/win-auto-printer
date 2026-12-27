using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace PrintWatcher
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        private static void Main()
        {
            using (var mutex = new Mutex(true, @"Local\WinAutoPrinter_PrintWatcher_v5", out bool createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show(
                        "PrintWatcher is already running (check the system tray).",
                        "PrintWatcher",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    return;
                }

                try { SetProcessDPIAware(); } catch { }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
        }
    }
}
