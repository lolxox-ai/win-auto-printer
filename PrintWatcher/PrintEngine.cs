using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace PrintWatcher
{
    public sealed class PrintResult
    {
        public bool Success { get; set; }
        public bool Synchronous { get; set; }
        public string Backend { get; set; }
        public string ErrorMessage { get; set; }

        public static PrintResult Ok(string backend, bool synchronous) =>
            new PrintResult { Success = true, Synchronous = synchronous, Backend = backend, ErrorMessage = "" };

        public static PrintResult Fail(string backend, string error) =>
            new PrintResult { Success = false, Synchronous = true, Backend = backend, ErrorMessage = error ?? "Print failed" };
    }

    /// <summary>
    /// Printing backends & Windows Spooler utilities:
    ///   - .pdf : Windows 10/11 native WinRT Windows.Data.Pdf + GDI PrintDocument (zero Adobe needed),
    ///            with automatic fallback to Acrobat/Reader/SumatraPDF/Foxit CLI + Spooler verification
    ///   - .png / .jpg / .jpeg / .bmp / .tif : Native GDI PrintDocument (100% silent, no file locks)
    ///   - .txt : Native GDI PrintDocument with word wrap & CJK font support
    ///   - .docx: Word COM using WordBasic.FilePrintSetup(DoNotSetAsSysDefault=1) + Background=false
    ///   - .xlsx: Excel COM resolving "Printer on NeXX:" port name so PrintOut never throws 0x800A03EC
    ///   - .pptx: PowerPoint COM with PrintInBackground=0 so spooling completes before Quit()
    /// </summary>
    public static class PrintEngine
    {
        private static readonly object PrintLock = new object();

        #region Win32 Spooler P/Invoke

        [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

        [DllImport("winspool.drv", SetLastError = true)]
        private static extern bool ClosePrinter(IntPtr hPrinter);

        [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetPrinter(
            IntPtr hPrinter, int Level, IntPtr pPrinter, int cbBuf, out int pcbNeeded);

        [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool EnumJobs(
            IntPtr hPrinter, int FirstJob, int NoJobs, int Level,
            IntPtr pJob, int cbBuf, out int pcbNeeded, out int pcReturned);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr ShellExecute(
            IntPtr hwnd, string lpOperation, string lpFile,
            string lpParameters, string lpDirectory, int nShowCmd);

        private const int SW_SHOWMINIMIZED = 2;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PRINTER_INFO_2
        {
            public string pServerName;
            public string pPrinterName;
            public string pShareName;
            public string pPortName;
            public string pDriverName;
            public string pComment;
            public string pLocation;
            public IntPtr pDevMode;
            public string pSepFile;
            public string pPrintProcessor;
            public string pDatatype;
            public string pParameters;
            public IntPtr pSecurityDescriptor;
            public uint Attributes;
            public uint Priority;
            public uint DefaultPriority;
            public uint StartTime;
            public uint UntilTime;
            public uint Status;
            public uint cJobs;
            public uint AveragePPM;
        }

        public static List<string> GetInstalledPrinters()
        {
            var list = new List<string>();
            try
            {
                foreach (string p in PrinterSettings.InstalledPrinters)
                {
                    list.Add(p);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Could not enumerate printers: {ex.Message}");
            }
            return list;
        }

        public static string GetDefaultPrinterName()
        {
            try
            {
                var ps = new PrinterSettings();
                return ps.PrinterName ?? "";
            }
            catch
            {
                return "";
            }
        }

        public static bool TryGetPrinterDriverAndPort(string printerName, out string driverName, out string portName)
        {
            driverName = null;
            portName = null;
            if (!OpenPrinter(printerName, out IntPtr hPrinter, IntPtr.Zero) || hPrinter == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                GetPrinter(hPrinter, 2, IntPtr.Zero, 0, out int needed);
                if (needed <= 0) return false;

                IntPtr buffer = Marshal.AllocHGlobal(needed);
                try
                {
                    if (!GetPrinter(hPrinter, 2, buffer, needed, out _))
                    {
                        return false;
                    }
                    var info = Marshal.PtrToStructure<PRINTER_INFO_2>(buffer);
                    driverName = info.pDriverName;
                    portName = info.pPortName;
                    return !string.IsNullOrEmpty(driverName) && !string.IsNullOrEmpty(portName);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                ClosePrinter(hPrinter);
            }
        }

        public static int GetActiveSpoolerJobCount(string printerName)
        {
            if (!OpenPrinter(printerName, out IntPtr hPrinter, IntPtr.Zero) || hPrinter == IntPtr.Zero)
            {
                return -1;
            }

            try
            {
                EnumJobs(hPrinter, 0, 64, 1, IntPtr.Zero, 0, out int needed, out int returned);
                if (needed <= 0) return 0;

                IntPtr buf = Marshal.AllocHGlobal(needed);
                try
                {
                    if (EnumJobs(hPrinter, 0, 64, 1, buf, needed, out _, out returned))
                    {
                        return returned;
                    }
                    return 0;
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            finally
            {
                ClosePrinter(hPrinter);
            }
        }

        /// <summary>
        /// Wait for an external print tool to submit & finish spooling on the target printer.
        /// </summary>
        public static void WaitForSpoolerActivity(string printerName, int maxWaitSeconds)
        {
            int maxMs = Math.Max(3, maxWaitSeconds) * 1000;
            var sw = Stopwatch.StartNew();
            bool sawJob = false;

            // Phase 1: wait up to min(6s, maxWait) to observe a job enter the queue
            while (sw.ElapsedMilliseconds < Math.Min(6000, maxMs))
            {
                int jobs = GetActiveSpoolerJobCount(printerName);
                if (jobs > 0)
                {
                    sawJob = true;
                    break;
                }
                Thread.Sleep(350);
            }

            // Phase 2: if a job is active in queue, wait for it to drain (or until timeout)
            if (sawJob)
            {
                while (sw.ElapsedMilliseconds < maxMs)
                {
                    if (GetActiveSpoolerJobCount(printerName) <= 0)
                    {
                        Thread.Sleep(500);
                        return;
                    }
                    Thread.Sleep(500);
                }
            }
            else
            {
                // Spool job may have drained in <350ms on fast drivers; wait brief settle window
                int remaining = Math.Min(4000, Math.Max(1000, maxMs - (int)sw.ElapsedMilliseconds));
                Thread.Sleep(remaining);
            }
        }

        #endregion

        public static PrintResult PrintFile(string filePath, string printerName)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return PrintResult.Fail("Validator", "File does not exist.");
            }
            if (string.IsNullOrWhiteSpace(printerName))
            {
                return PrintResult.Fail("Validator", "No printer selected.");
            }

            string ext = (Path.GetExtension(filePath) ?? "").TrimStart('.').ToLowerInvariant();

            lock (PrintLock)
            {
                switch (ext)
                {
                    case "pdf":
                        return PrintPdf(filePath, printerName);
                    case "png":
                    case "jpg":
                    case "jpeg":
                    case "bmp":
                    case "gif":
                    case "tif":
                    case "tiff":
                        return PrintImageNative(filePath, printerName);
                    case "txt":
                    case "log":
                    case "csv":
                    case "md":
                        return PrintTextNative(filePath, printerName);
                    case "docx":
                    case "doc":
                    case "rtf":
                        return PrintWithWordCom(filePath, printerName);
                    case "xlsx":
                    case "xls":
                        return PrintWithExcelCom(filePath, printerName);
                    case "pptx":
                    case "ppt":
                        return PrintWithPowerPointCom(filePath, printerName);
                    default:
                        return PrintWithShellFallback(filePath, printerName);
                }
            }
        }

        #region 1. PDF Printing (WinRT Windows.Data.Pdf + CLI Fallback)

        private static PrintResult PrintPdf(string filePath, string printerName)
        {
            // Primary: Built-in Windows 10/11 WinRT PDF engine (zero external apps, zero popups, zero file locks)
            var winRtResult = TryPrintPdfWithWinRt(filePath, printerName);
            if (winRtResult.Success)
            {
                return winRtResult;
            }

            AppLogger.Warn($"Native WinRT PDF backend unavailable/failed ({winRtResult.ErrorMessage}); trying external PDF reader fallback.");

            // Secondary: SumatraPDF / Adobe Acrobat / Adobe Reader / Foxit CLI
            var cliResult = TryPrintPdfWithExternalReader(filePath, printerName);
            if (cliResult.Success)
            {
                return cliResult;
            }

            // Tertiary: Shell printto verb
            return PrintWithShellFallback(filePath, printerName);
        }

        private static object AwaitWinRtOperation(object asyncOp, Type declaredReturnType, int timeoutMs = 60000)
        {
            Type iAsyncInfo = Type.GetType("Windows.Foundation.IAsyncInfo, Windows, ContentType=WindowsRuntime", throwOnError: false);
            if (iAsyncInfo == null)
            {
                throw new NotSupportedException("WinRT IAsyncInfo is not available on this OS.");
            }

            PropertyInfo statusProp = iAsyncInfo.GetProperty("Status");
            PropertyInfo errorProp = iAsyncInfo.GetProperty("ErrorCode");
            PropertyInfo closeMethodInfo = null;
            MethodInfo cancelMethod = iAsyncInfo.GetMethod("Cancel");
            MethodInfo closeMethod = iAsyncInfo.GetMethod("Close");
            _ = closeMethodInfo;

            var sw = Stopwatch.StartNew();
            while (true)
            {
                int status = Convert.ToInt32(statusProp.GetValue(asyncOp));
                if (status != 0) // 0 = Started
                {
                    if (status == 1) // 1 = Completed
                    {
                        MethodInfo getResults = declaredReturnType.GetMethod("GetResults", Type.EmptyTypes);
                        object result = getResults != null ? getResults.Invoke(asyncOp, null) : null;
                        try { closeMethod?.Invoke(asyncOp, null); } catch { }
                        return result;
                    }
                    if (status == 3) // 3 = Error
                    {
                        var err = errorProp?.GetValue(asyncOp) as Exception;
                        try { closeMethod?.Invoke(asyncOp, null); } catch { }
                        throw err ?? new InvalidOperationException("WinRT async operation failed.");
                    }
                    try { closeMethod?.Invoke(asyncOp, null); } catch { }
                    throw new OperationCanceledException("WinRT async operation was canceled.");
                }

                if (sw.ElapsedMilliseconds > timeoutMs)
                {
                    try { cancelMethod?.Invoke(asyncOp, null); } catch { }
                    throw new TimeoutException("Timed out waiting for WinRT PDF operation.");
                }
                Thread.Sleep(15);
            }
        }

        private static PrintResult TryPrintPdfWithWinRt(string filePath, string printerName)
        {
            object storageFile = null;
            object pdfDoc = null;

            try
            {
                try
                {
                    Assembly.Load("System.Runtime.WindowsRuntime, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089");
                }
                catch { }

                Type storageFileType = Type.GetType("Windows.Storage.StorageFile, Windows, ContentType=WindowsRuntime", false);
                Type pdfDocType = Type.GetType("Windows.Data.Pdf.PdfDocument, Windows, ContentType=WindowsRuntime", false);
                Type pdfPageType = Type.GetType("Windows.Data.Pdf.PdfPage, Windows, ContentType=WindowsRuntime", false);
                Type pdfOptsType = Type.GetType("Windows.Data.Pdf.PdfPageRenderOptions, Windows, ContentType=WindowsRuntime", false);
                Type memStreamType = Type.GetType("Windows.Storage.Streams.InMemoryRandomAccessStream, Windows, ContentType=WindowsRuntime", false);
                Type dataReaderType = Type.GetType("Windows.Storage.Streams.DataReader, Windows, ContentType=WindowsRuntime", false);

                if (storageFileType == null || pdfDocType == null || pdfPageType == null ||
                    pdfOptsType == null || memStreamType == null || dataReaderType == null)
                {
                    return PrintResult.Fail("WinRT-PDF", "Windows.Data.Pdf not present on this Windows version.");
                }

                string fullPath = Path.GetFullPath(filePath);
                MethodInfo getFileAsync = storageFileType.GetMethod("GetFileFromPathAsync", new[] { typeof(string) });
                object fileOp = getFileAsync.Invoke(null, new object[] { fullPath });
                storageFile = AwaitWinRtOperation(fileOp, getFileAsync.ReturnType);

                MethodInfo loadPdfAsync = pdfDocType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .FirstOrDefault(m => m.Name == "LoadFromFileAsync" && m.GetParameters().Length == 1);
                if (loadPdfAsync == null)
                {
                    return PrintResult.Fail("WinRT-PDF", "PdfDocument.LoadFromFileAsync not found.");
                }

                object pdfOp = loadPdfAsync.Invoke(null, new[] { storageFile });
                pdfDoc = AwaitWinRtOperation(pdfOp, loadPdfAsync.ReturnType);

                bool isProtected = Convert.ToBoolean(pdfDocType.GetProperty("IsPasswordProtected").GetValue(pdfDoc));
                if (isProtected)
                {
                    return PrintResult.Fail("WinRT-PDF", "PDF is password-protected.");
                }

                uint pageCount = Convert.ToUInt32(pdfDocType.GetProperty("PageCount").GetValue(pdfDoc));
                if (pageCount == 0)
                {
                    return PrintResult.Fail("WinRT-PDF", "PDF contains 0 pages.");
                }

                MethodInfo getPageMethod = pdfDocType.GetMethod("GetPage", new[] { typeof(uint) });
                PropertyInfo pageSizeProp = pdfPageType.GetProperty("Size");
                MethodInfo renderMethod = pdfPageType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .First(m => m.Name == "RenderToStreamAsync" && m.GetParameters().Length == 2);

                PropertyInfo destWidthProp = pdfOptsType.GetProperty("DestinationWidth");
                PropertyInfo destHeightProp = pdfOptsType.GetProperty("DestinationHeight");
                PropertyInfo streamSizeProp = memStreamType.GetProperty("Size");
                MethodInfo getInputStreamAt = memStreamType.GetMethod("GetInputStreamAt", new[] { typeof(ulong) });
                ConstructorInfo readerCtor = dataReaderType.GetConstructors().First(c => c.GetParameters().Length == 1);
                MethodInfo readerLoadAsync = dataReaderType.GetMethod("LoadAsync", new[] { typeof(uint) });
                MethodInfo readerReadBytes = dataReaderType.GetMethod("ReadBytes", new[] { typeof(byte[]) });

                // Render helper for a single 0-indexed page at 300 DPI -> PNG bytes + aspect info
                Func<uint, Tuple<byte[], double, double>> renderPagePng = (uint idx) =>
                {
                    object page = getPageMethod.Invoke(pdfDoc, new object[] { idx });
                    object stream = null;
                    object inputStream = null;
                    object reader = null;
                    try
                    {
                        object sizeBox = pageSizeProp.GetValue(page);
                        Type sizeType = sizeBox.GetType();
                        double dipW = Convert.ToDouble(sizeType.GetField("Width")?.GetValue(sizeBox)
                            ?? sizeType.GetProperty("Width")?.GetValue(sizeBox) ?? 816.0);
                        double dipH = Convert.ToDouble(sizeType.GetField("Height")?.GetValue(sizeBox)
                            ?? sizeType.GetProperty("Height")?.GetValue(sizeBox) ?? 1056.0);

                        const double renderDpi = 300.0;
                        uint pxW = (uint)Math.Max(1, Math.Round(dipW * (renderDpi / 96.0)));
                        uint pxH = (uint)Math.Max(1, Math.Round(dipH * (renderDpi / 96.0)));

                        object opts = Activator.CreateInstance(pdfOptsType);
                        destWidthProp.SetValue(opts, pxW);
                        destHeightProp.SetValue(opts, pxH);

                        stream = Activator.CreateInstance(memStreamType);
                        object renderOp = renderMethod.Invoke(page, new[] { stream, opts });
                        AwaitWinRtOperation(renderOp, renderMethod.ReturnType);

                        ulong byteLen = Convert.ToUInt64(streamSizeProp.GetValue(stream));
                        inputStream = getInputStreamAt.Invoke(stream, new object[] { 0UL });
                        reader = readerCtor.Invoke(new[] { inputStream });
                        object loadOp = readerLoadAsync.Invoke(reader, new object[] { (uint)byteLen });
                        AwaitWinRtOperation(loadOp, readerLoadAsync.ReturnType);

                        byte[] png = new byte[(int)byteLen];
                        readerReadBytes.Invoke(reader, new object[] { png });
                        return Tuple.Create(png, dipW, dipH);
                    }
                    finally
                    {
                        (reader as IDisposable)?.Dispose();
                        (inputStream as IDisposable)?.Dispose();
                        (stream as IDisposable)?.Dispose();
                        (page as IDisposable)?.Dispose();
                        if (page != null && Marshal.IsComObject(page)) Marshal.ReleaseComObject(page);
                    }
                };

                AppLogger.Info($"PDF backend (Windows native WinRT) -> [{printerName}]: {Path.GetFileName(filePath)} ({pageCount} page(s))");

                uint currentPage = 0;
                Tuple<byte[], double, double> prefetched = renderPagePng(0);

                using (var printDoc = new PrintDocument())
                {
                    printDoc.DocumentName = Path.GetFileName(filePath);
                    printDoc.PrinterSettings.PrinterName = printerName;
                    if (!printDoc.PrinterSettings.IsValid)
                    {
                        return PrintResult.Fail("WinRT-PDF", $"Printer '{printerName}' is not valid.");
                    }

                    printDoc.PrintController = new StandardPrintController(); // Suppress 'Printing page X...' popup dialog

                    printDoc.QueryPageSettings += (sender, qe) =>
                    {
                        if (prefetched != null)
                        {
                            qe.PageSettings.Landscape = prefetched.Item2 > prefetched.Item3;
                        }
                    };

                    printDoc.PrintPage += (sender, pe) =>
                    {
                        var pageData = prefetched;
                        using (var ms = new MemoryStream(pageData.Item1))
                        using (var img = Image.FromStream(ms))
                        {
                            pe.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            pe.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            RectangleF area = pe.PageSettings.PrintableArea;
                            DrawImageFit(pe.Graphics, img, area);
                        }

                        currentPage++;
                        if (currentPage < pageCount)
                        {
                            prefetched = renderPagePng(currentPage);
                            pe.HasMorePages = true;
                        }
                        else
                        {
                            prefetched = null;
                            pe.HasMorePages = false;
                        }
                    };

                    printDoc.Print();
                }

                return PrintResult.Ok("WinRT-PDF", synchronous: true);
            }
            catch (Exception ex)
            {
                Exception root = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                return PrintResult.Fail("WinRT-PDF", root.Message);
            }
            finally
            {
                if (pdfDoc != null && Marshal.IsComObject(pdfDoc)) Marshal.ReleaseComObject(pdfDoc);
                if (storageFile != null && Marshal.IsComObject(storageFile)) Marshal.ReleaseComObject(storageFile);
            }
        }

        private static string FindInstalledPdfReader(out string readerKind)
        {
            readerKind = null;
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            // 1. Check SumatraPDF (fastest, cleanest exit on -print-to)
            string[] sumatraCandidates =
            {
                Path.Combine(localApp, "SumatraPDF", "SumatraPDF.exe"),
                Path.Combine(pf, "SumatraPDF", "SumatraPDF.exe"),
                Path.Combine(pf86, "SumatraPDF", "SumatraPDF.exe"),
            };
            foreach (string s in sumatraCandidates)
            {
                if (File.Exists(s)) { readerKind = "SumatraPDF"; return s; }
            }

            // 2. Check Registry App Paths for Adobe Reader / Acrobat
            string[] regExeNames = { "AcroRd32.exe", "Acrobat.exe" };
            foreach (string exeName in regExeNames)
            {
                try
                {
                    using (var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}"))
                    {
                        string val = key?.GetValue("") as string;
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            val = val.Trim('"');
                            if (File.Exists(val)) { readerKind = "Adobe"; return val; }
                        }
                    }
                }
                catch { }
            }

            // 3. Common Adobe Reader / Acrobat paths (including 64-bit Acrobat Reader)
            string[] adobeCandidates =
            {
                Path.Combine(pf, "Adobe", "Acrobat DC", "Acrobat", "Acrobat.exe"),
                Path.Combine(pf86, "Adobe", "Acrobat Reader DC", "Reader", "AcroRd32.exe"),
                Path.Combine(pf, "Adobe", "Acrobat Reader DC", "Reader", "AcroRd32.exe"),
                Path.Combine(pf86, "Adobe", "Acrobat DC", "Acrobat", "Acrobat.exe"),
                Path.Combine(pf, "Adobe", "Acrobat 2020", "Acrobat", "Acrobat.exe"),
                Path.Combine(pf86, "Adobe", "Acrobat 2020", "Acrobat", "Acrobat.exe"),
                Path.Combine(pf86, "Adobe", "Reader 11.0", "Reader", "AcroRd32.exe"),
                Path.Combine(pf86, "Adobe", "Reader 9.0", "Reader", "AcroRd32.exe"),
            };
            foreach (string a in adobeCandidates)
            {
                if (File.Exists(a)) { readerKind = "Adobe"; return a; }
            }

            return null;
        }

        private static PrintResult TryPrintPdfWithExternalReader(string filePath, string printerName)
        {
            string exe = FindInstalledPdfReader(out string kind);
            if (string.IsNullOrEmpty(exe))
            {
                return PrintResult.Fail("External-PDF", "No external PDF reader found.");
            }

            try
            {
                if (kind == "SumatraPDF")
                {
                    AppLogger.Info($"PDF backend (SumatraPDF) -> [{printerName}]: {Path.GetFileName(filePath)}");
                    var psi = new ProcessStartInfo
                    {
                        FileName = exe,
                        Arguments = $"-print-to \"{printerName}\" -silent \"{filePath}\"",
                        CreateNoWindow = true,
                        UseShellExecute = false
                    };
                    using (var proc = Process.Start(psi))
                    {
                        proc?.WaitForExit(45000);
                        return proc != null && proc.ExitCode == 0
                            ? PrintResult.Ok("SumatraPDF", synchronous: true)
                            : PrintResult.Fail("SumatraPDF", $"Exit code {proc?.ExitCode}");
                    }
                }

                // Adobe Reader / Acrobat /N /T
                if (!TryGetPrinterDriverAndPort(printerName, out string driver, out string port))
                {
                    return PrintResult.Fail("Adobe-PDF", "Could not query printer driver/port.");
                }

                AppLogger.Info($"PDF backend (Adobe CLI) -> [{printerName}]: {Path.GetFileName(filePath)}");
                var adobePsi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = $"/N /T \"{filePath}\" \"{printerName}\" \"{driver}\" \"{port}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                };

                using (var proc = Process.Start(adobePsi))
                {
                    WaitForSpoolerActivity(printerName, 20);
                    // Adobe /T often stays open holding a file lock; gently close the helper instance we launched
                    if (proc != null && !proc.HasExited)
                    {
                        try
                        {
                            proc.CloseMainWindow();
                            if (!proc.WaitForExit(2000))
                            {
                                proc.Kill();
                            }
                        }
                        catch { }
                    }
                }
                return PrintResult.Ok("Adobe-PDF", synchronous: true);
            }
            catch (Exception ex)
            {
                return PrintResult.Fail("External-PDF", ex.Message);
            }
        }

        #endregion

        #region 2. Native GDI Image & Text Printing (100% Silent, Zero File Locks)

        private static void DrawImageFit(Graphics g, Image img, RectangleF bounds)
        {
            if (img.Width <= 0 || img.Height <= 0 || bounds.Width <= 0 || bounds.Height <= 0) return;

            float scale = Math.Min(bounds.Width / img.Width, bounds.Height / img.Height);
            float drawW = img.Width * scale;
            float drawH = img.Height * scale;
            float drawX = bounds.X + (bounds.Width - drawW) / 2f;
            float drawY = bounds.Y + (bounds.Height - drawH) / 2f;
            g.DrawImage(img, drawX, drawY, drawW, drawH);
        }

        private static PrintResult PrintImageNative(string filePath, string printerName)
        {
            try
            {
                // Read entire image into RAM immediately so disk file handle is closed in milliseconds
                byte[] bytes = File.ReadAllBytes(filePath);
                using (var ms = new MemoryStream(bytes))
                using (var img = Image.FromStream(ms))
                using (var printDoc = new PrintDocument())
                {
                    AppLogger.Info($"Image backend (Native GDI) -> [{printerName}]: {Path.GetFileName(filePath)}");
                    printDoc.DocumentName = Path.GetFileName(filePath);
                    printDoc.PrinterSettings.PrinterName = printerName;
                    if (!printDoc.PrinterSettings.IsValid)
                    {
                        return PrintResult.Fail("GDI-Image", $"Printer '{printerName}' is not valid.");
                    }

                    printDoc.PrintController = new StandardPrintController();

                    Guid frameDimGuid = img.FrameDimensionsList.FirstOrDefault();
                    FrameDimension frameDim = frameDimGuid != Guid.Empty ? new FrameDimension(frameDimGuid) : null;
                    int totalFrames = 1;
                    if (frameDim != null)
                    {
                        try { totalFrames = Math.Max(1, img.GetFrameCount(frameDim)); } catch { totalFrames = 1; }
                    }
                    int frameIndex = 0;

                    printDoc.QueryPageSettings += (s, qe) =>
                    {
                        if (frameDim != null && totalFrames > 1)
                        {
                            try { img.SelectActiveFrame(frameDim, frameIndex); } catch { }
                        }
                        qe.PageSettings.Landscape = img.Width > img.Height;
                    };

                    printDoc.PrintPage += (s, pe) =>
                    {
                        if (frameDim != null && totalFrames > 1)
                        {
                            try { img.SelectActiveFrame(frameDim, frameIndex); } catch { }
                        }
                        pe.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        DrawImageFit(pe.Graphics, img, pe.MarginBounds);
                        frameIndex++;
                        pe.HasMorePages = frameIndex < totalFrames;
                    };

                    printDoc.Print();
                }

                return PrintResult.Ok("GDI-Image", synchronous: true);
            }
            catch (Exception ex)
            {
                return PrintResult.Fail("GDI-Image", ex.Message);
            }
        }

        private static PrintResult PrintTextNative(string filePath, string printerName)
        {
            try
            {
                string content;
                using (var sr = new StreamReader(filePath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                {
                    content = sr.ReadToEnd();
                }

                AppLogger.Info($"Text backend (Native GDI) -> [{printerName}]: {Path.GetFileName(filePath)}");
                int charOffset = 0;

                using (var font = new Font("Microsoft YaHei", 10f, FontStyle.Regular))
                using (var printDoc = new PrintDocument())
                {
                    printDoc.DocumentName = Path.GetFileName(filePath);
                    printDoc.PrinterSettings.PrinterName = printerName;
                    if (!printDoc.PrinterSettings.IsValid)
                    {
                        return PrintResult.Fail("GDI-Text", $"Printer '{printerName}' is not valid.");
                    }

                    printDoc.PrintController = new StandardPrintController();

                    printDoc.PrintPage += (s, pe) =>
                    {
                        if (charOffset >= content.Length)
                        {
                            pe.HasMorePages = false;
                            return;
                        }

                        string remaining = content.Substring(charOffset);
                        var fmt = new StringFormat(StringFormatFlags.LineLimit);
                        pe.Graphics.MeasureString(
                            remaining, font, pe.MarginBounds.Size, fmt,
                            out int charsFitted, out _);

                        if (charsFitted <= 0) charsFitted = Math.Min(1, remaining.Length);
                        pe.Graphics.DrawString(
                            remaining.Substring(0, charsFitted),
                            font, Brushes.Black, pe.MarginBounds, fmt);

                        charOffset += charsFitted;
                        pe.HasMorePages = charOffset < content.Length;
                    };

                    printDoc.Print();
                }

                return PrintResult.Ok("GDI-Text", synchronous: true);
            }
            catch (Exception ex)
            {
                return PrintResult.Fail("GDI-Text", ex.Message);
            }
        }

        #endregion

        #region 3. Fixed Office COM Backends (Word, Excel, PowerPoint)

        private static string ResolveExcelPrinterName(string printerName)
        {
            // Excel COM requires "<PrinterName> on <NeXX:>" format from HKCU\...\Devices
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\Devices"))
                {
                    string val = key?.GetValue(printerName) as string; // e.g. "winspool,Ne03:"
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        int comma = val.IndexOf(',');
                        if (comma >= 0 && comma + 1 < val.Length)
                        {
                            string port = val.Substring(comma + 1).Trim();
                            if (!string.IsNullOrEmpty(port))
                            {
                                return $"{printerName} on {port}";
                            }
                        }
                    }
                }
            }
            catch { }
            return printerName;
        }

        private static PrintResult RunStaComJob(string backendName, Func<PrintResult> action)
        {
            PrintResult result = null;
            Exception threadEx = null;

            var thread = new Thread(() =>
            {
                try
                {
                    result = action();
                }
                catch (Exception ex)
                {
                    threadEx = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            thread.Join();

            if (threadEx != null)
            {
                return PrintResult.Fail(backendName, threadEx.Message);
            }
            return result ?? PrintResult.Fail(backendName, "COM thread returned no result.");
        }

        private static void SafeReleaseCom(object obj)
        {
            if (obj != null && Marshal.IsComObject(obj))
            {
                try { Marshal.FinalReleaseComObject(obj); } catch { }
            }
        }

        private static PrintResult PrintWithWordCom(string filePath, string printerName)
        {
            return RunStaComJob("Word-COM", () =>
            {
                Type wordType = Type.GetTypeFromProgID("Word.Application");
                if (wordType == null)
                {
                    return PrintWithShellFallback(filePath, printerName);
                }

                AppLogger.Info($"Word COM backend -> [{printerName}]: {Path.GetFileName(filePath)}");
                dynamic app = null;
                dynamic docs = null;
                dynamic doc = null;
                dynamic wordBasic = null;

                try
                {
                    app = Activator.CreateInstance(wordType);
                    app.Visible = false;
                    app.DisplayAlerts = 0; // wdAlertsNone

                    // Set active printer inside Word WITHOUT mutating Windows' OS-wide default printer!
                    wordBasic = app.WordBasic;
                    wordBasic.FilePrintSetup(Printer: printerName, DoNotSetAsSysDefault: 1);

                    docs = app.Documents;
                    doc = docs.Open(
                        FileName: Path.GetFullPath(filePath),
                        ConfirmConversions: false,
                        ReadOnly: true,
                        AddToRecentFiles: false);

                    doc.PrintOut(Background: false);
                    doc.Close(SaveChanges: 0);
                    SafeReleaseCom(doc);
                    doc = null;

                    app.Quit(SaveChanges: 0);
                    SafeReleaseCom(wordBasic); wordBasic = null;
                    SafeReleaseCom(docs); docs = null;
                    SafeReleaseCom(app); app = null;

                    return PrintResult.Ok("Word-COM", synchronous: true);
                }
                catch (Exception ex)
                {
                    return PrintResult.Fail("Word-COM", ex.Message);
                }
                finally
                {
                    try { if (doc != null) doc.Close(SaveChanges: 0); } catch { }
                    try { if (app != null) app.Quit(SaveChanges: 0); } catch { }
                    SafeReleaseCom(doc);
                    SafeReleaseCom(wordBasic);
                    SafeReleaseCom(docs);
                    SafeReleaseCom(app);
                }
            });
        }

        private static PrintResult PrintWithExcelCom(string filePath, string printerName)
        {
            return RunStaComJob("Excel-COM", () =>
            {
                Type excelType = Type.GetTypeFromProgID("Excel.Application");
                if (excelType == null)
                {
                    return PrintWithShellFallback(filePath, printerName);
                }

                string excelPrinter = ResolveExcelPrinterName(printerName);
                AppLogger.Info($"Excel COM backend -> [{excelPrinter}]: {Path.GetFileName(filePath)}");
                dynamic app = null;
                dynamic workbooks = null;
                dynamic wb = null;

                try
                {
                    app = Activator.CreateInstance(excelType);
                    app.Visible = false;
                    app.DisplayAlerts = false;

                    workbooks = app.Workbooks;
                    wb = workbooks.Open(
                        Filename: Path.GetFullPath(filePath),
                        UpdateLinks: 0,
                        ReadOnly: true,
                        AddToMru: false);

                    // Pass ActivePrinter directly to PrintOut so Excel handles port resolution cleanly
                    wb.PrintOut(
                        From: Type.Missing,
                        To: Type.Missing,
                        Copies: 1,
                        Preview: false,
                        ActivePrinter: excelPrinter,
                        PrintToFile: false,
                        Collate: true);

                    wb.Close(SaveChanges: false);
                    SafeReleaseCom(wb);
                    wb = null;

                    app.Quit();
                    SafeReleaseCom(workbooks); workbooks = null;
                    SafeReleaseCom(app); app = null;

                    return PrintResult.Ok("Excel-COM", synchronous: true);
                }
                catch (Exception ex)
                {
                    return PrintResult.Fail("Excel-COM", ex.Message);
                }
                finally
                {
                    try { if (wb != null) wb.Close(SaveChanges: false); } catch { }
                    try { if (app != null) app.Quit(); } catch { }
                    SafeReleaseCom(wb);
                    SafeReleaseCom(workbooks);
                    SafeReleaseCom(app);
                }
            });
        }

        private static PrintResult PrintWithPowerPointCom(string filePath, string printerName)
        {
            return RunStaComJob("PowerPoint-COM", () =>
            {
                Type pptType = Type.GetTypeFromProgID("PowerPoint.Application");
                if (pptType == null)
                {
                    return PrintWithShellFallback(filePath, printerName);
                }

                AppLogger.Info($"PowerPoint COM backend -> [{printerName}]: {Path.GetFileName(filePath)}");
                dynamic app = null;
                dynamic presentations = null;
                dynamic pres = null;
                dynamic printOpts = null;

                try
                {
                    app = Activator.CreateInstance(pptType);
                    presentations = app.Presentations;
                    // ReadOnly = -1 (msoTrue), Untitled = 0 (msoFalse), WithWindow = 0 (msoFalse)
                    pres = presentations.Open(Path.GetFullPath(filePath), -1, 0, 0);

                    printOpts = pres.PrintOptions;
                    printOpts.ActivePrinter = printerName;
                    printOpts.PrintInBackground = 0; // Synchronous spooling before Close()!

                    pres.PrintOut();
                    pres.Close();
                    SafeReleaseCom(printOpts); printOpts = null;
                    SafeReleaseCom(pres); pres = null;

                    app.Quit();
                    SafeReleaseCom(presentations); presentations = null;
                    SafeReleaseCom(app); app = null;

                    return PrintResult.Ok("PowerPoint-COM", synchronous: true);
                }
                catch (Exception ex)
                {
                    return PrintResult.Fail("PowerPoint-COM", ex.Message);
                }
                finally
                {
                    try { if (pres != null) pres.Close(); } catch { }
                    try { if (app != null) app.Quit(); } catch { }
                    SafeReleaseCom(printOpts);
                    SafeReleaseCom(pres);
                    SafeReleaseCom(presentations);
                    SafeReleaseCom(app);
                }
            });
        }

        #endregion

        #region 4. Shell PrintTo Fallback

        private static PrintResult PrintWithShellFallback(string filePath, string printerName)
        {
            string fullPath = Path.GetFullPath(filePath);
            string dir = Path.GetDirectoryName(fullPath) ?? "";
            string name = Path.GetFileName(fullPath);

            AppLogger.Info($"Shell 'printto' fallback -> [{printerName}]: {name}");
            IntPtr ret = ShellExecute(
                IntPtr.Zero,
                "printto",
                fullPath,
                $"\"{printerName}\"",
                dir,
                SW_SHOWMINIMIZED);

            long code = ret.ToInt64();
            if (code > 32)
            {
                return PrintResult.Ok("Shell-printto", synchronous: false);
            }

            return PrintResult.Fail("Shell-printto", $"ShellExecute returned error code {code}.");
        }

        #endregion
    }
}
