"""
PrintWatcher - Automatic File Print & Move Monitor
A Windows application that watches a folder and automatically prints
new files with selected extensions, then moves them to an output folder.

Fixes applied:
  - File stability check now handles PermissionError/locked files and ignores size=0
  - Existing files in the watch folder are scanned when monitoring starts
  - Manual "Scan Now" button added
  - ShellExecute uses SW_SHOWMINIMIZED (2) instead of SW_HIDE (0)
  - config.json read/write uses explicit UTF-8 encoding (Chinese path support)
  - Log font uses Microsoft YaHei for full Chinese character display
  - Optional[Observer] replaces X|Y union syntax (Python 3.8/3.9 compat)
  - on_moved handler added to catch drag-and-drop from other drives
  - Log file written to disk next to the .exe for post-session review
"""

import os
import sys
import json
import time
import shutil
import logging
import threading
from typing import Optional
import tkinter as tk
from tkinter import ttk, filedialog, scrolledtext

# watchdog and pywin32 are Windows-only runtime deps; guarded for import
try:
    from watchdog.observers import Observer
    from watchdog.events import FileSystemEventHandler
    WATCHDOG_OK = True
except ImportError:
    WATCHDOG_OK = False

try:
    import win32print
    import win32api
    WIN32_OK = True
except ImportError:
    WIN32_OK = False

# ---------------------------------------------------------------------------
# Constants
# ---------------------------------------------------------------------------
APP_NAME = "PrintWatcher"

# Resolve base dir: works both for .py and PyInstaller --onefile .exe
if getattr(sys, "frozen", False):
    _BASE_DIR = os.path.dirname(sys.executable)
else:
    _BASE_DIR = os.path.dirname(os.path.abspath(__file__))

CONFIG_FILE = os.path.join(_BASE_DIR, "config.json")
LOG_FILE    = os.path.join(_BASE_DIR, "printwatcher.log")

DEFAULT_EXTENSIONS = {
    "pdf":  True,
    "docx": True,
    "pptx": True,
    "png":  True,
    "jpg":  False,
    "jpeg": False,
    "xlsx": False,
    "txt":  False,
}

FILE_STABLE_POLL_INTERVAL = 0.5   # seconds between size checks
FILE_STABLE_TIMEOUT       = 60    # seconds before giving up waiting for stability
FILE_STABLE_CHECKS        = 4     # consecutive identical-size checks required
FILE_INITIAL_WAIT         = 2.0   # seconds to wait before starting stability poll
MIN_FILE_SIZE             = 1     # bytes — ignore size=0 as "stable"

SW_SHOWMINIMIZED = 2              # Windows ShowCmd: show minimised (allows app to init)

# ---------------------------------------------------------------------------
# Logging — GUI handler + rotating file handler
# ---------------------------------------------------------------------------
logger = logging.getLogger(APP_NAME)
logger.setLevel(logging.DEBUG)

# File handler (UTF-8 so Chinese paths are preserved)
_file_handler = logging.FileHandler(LOG_FILE, encoding="utf-8")
_file_handler.setLevel(logging.DEBUG)
_file_handler.setFormatter(
    logging.Formatter("%(asctime)s  %(levelname)-7s  %(message)s",
                      datefmt="%Y-%m-%d %H:%M:%S")
)
logger.addHandler(_file_handler)

# Stream handler (stderr, visible when running from console)
_stream_handler = logging.StreamHandler()
_stream_handler.setLevel(logging.DEBUG)
_stream_handler.setFormatter(
    logging.Formatter("%(asctime)s %(levelname)s %(message)s")
)
logger.addHandler(_stream_handler)


class GuiLogHandler(logging.Handler):
    """Logging handler that pushes records into a tkinter ScrolledText widget."""

    def __init__(self, text_widget: scrolledtext.ScrolledText):
        super().__init__()
        self.widget = text_widget
        self.setFormatter(
            logging.Formatter("%(asctime)s  %(levelname)-7s  %(message)s",
                              datefmt="%H:%M:%S")
        )

    def emit(self, record):
        msg = self.format(record) + "\n"
        try:
            self.widget.after(0, self._append, msg)
        except Exception:
            pass

    def _append(self, msg: str):
        self.widget.configure(state="normal")
        self.widget.insert(tk.END, msg)
        self.widget.see(tk.END)
        self.widget.configure(state="disabled")


# ---------------------------------------------------------------------------
# Print & Move logic
# ---------------------------------------------------------------------------

def wait_for_file_stable(path: str) -> bool:
    """
    Wait until the file:
      1. Exists and is readable (not locked)
      2. Has size > 0
      3. Has not changed size for FILE_STABLE_CHECKS consecutive polls

    Returns True when stable, False on timeout.
    """
    # Give the OS an initial moment before we start polling
    time.sleep(FILE_INITIAL_WAIT)

    stable_count = 0
    last_size    = -1
    deadline     = time.time() + FILE_STABLE_TIMEOUT

    while time.time() < deadline:
        # ---- Check existence ----
        if not os.path.exists(path):
            logger.debug(f"Waiting: file not yet visible: {os.path.basename(path)}")
            time.sleep(FILE_STABLE_POLL_INTERVAL)
            stable_count = 0
            continue

        # ---- Try to get size (file may be locked) ----
        try:
            size = os.path.getsize(path)
        except PermissionError:
            logger.debug(f"Waiting: file locked (PermissionError): {os.path.basename(path)}")
            time.sleep(FILE_STABLE_POLL_INTERVAL)
            stable_count = 0
            continue
        except OSError as exc:
            logger.debug(f"Waiting: OSError ({exc}): {os.path.basename(path)}")
            time.sleep(FILE_STABLE_POLL_INTERVAL)
            stable_count = 0
            continue

        # ---- Ignore empty files — still being created ----
        if size < MIN_FILE_SIZE:
            logger.debug(f"Waiting: file is empty: {os.path.basename(path)}")
            time.sleep(FILE_STABLE_POLL_INTERVAL)
            stable_count = 0
            last_size = size
            continue

        # ---- Check for size stability ----
        if size == last_size:
            stable_count += 1
            logger.debug(
                f"Stability check {stable_count}/{FILE_STABLE_CHECKS} "
                f"({size} bytes): {os.path.basename(path)}"
            )
            if stable_count >= FILE_STABLE_CHECKS:
                # Final check: try to open the file to confirm it's not locked
                try:
                    with open(path, "rb"):
                        pass
                    logger.debug(f"File stable and readable: {os.path.basename(path)}")
                    return True
                except PermissionError:
                    logger.debug(f"File size stable but still locked — waiting: {os.path.basename(path)}")
                    stable_count = 0
        else:
            stable_count = 0
            last_size    = size

        time.sleep(FILE_STABLE_POLL_INTERVAL)

    logger.warning(f"Stability timeout ({FILE_STABLE_TIMEOUT}s): {os.path.basename(path)}")
    return False


def print_file(path: str, printer_name: str) -> bool:
    """
    Print a file using Windows ShellExecute with verb 'print'.
    Temporarily sets the selected printer as the system default so that
    the launched application sends the job to the right destination.

    Returns True if ShellExecute reports success (return value > 32).
    """
    if not WIN32_OK:
        logger.error("pywin32 not available — cannot print.")
        return False

    try:
        original_printer = win32print.GetDefaultPrinter()

        # Temporarily redirect default printer
        if printer_name and printer_name != original_printer:
            logger.debug(f"Switching default printer: {original_printer} → {printer_name}")
            win32print.SetDefaultPrinter(printer_name)

        logger.info(f"Sending to printer [{printer_name}]: {os.path.basename(path)}")

        ret = win32api.ShellExecute(
            0,                        # hwnd
            "print",                  # verb
            path,                     # file  (Unicode path — Python 3 str is wide)
            None,                     # params
            os.path.dirname(path),    # working directory
            SW_SHOWMINIMIZED,         # nShowCmd: minimised so user sees it, app can init
        )

        # Restore original default printer
        if printer_name and printer_name != original_printer:
            win32print.SetDefaultPrinter(original_printer)
            logger.debug(f"Restored default printer: {original_printer}")

        if ret > 32:
            logger.info(f"Print job submitted successfully: {os.path.basename(path)}")
            return True
        else:
            logger.error(
                f"ShellExecute returned {ret} (error code) for: {path}\n"
                f"  Common codes: 2=file not found, 3=path not found, "
                f"5=access denied, 31=no association"
            )
            return False

    except Exception as exc:
        logger.error(f"Print exception for '{os.path.basename(path)}': {exc}")
        return False


def move_file(src: str, dest_folder: str) -> bool:
    """
    Move src into dest_folder.
    Handles name collisions by appending _1, _2, … suffix.
    Fully supports Unicode/Chinese paths.
    """
    try:
        basename    = os.path.basename(src)
        name, ext   = os.path.splitext(basename)
        dest        = os.path.join(dest_folder, basename)
        counter     = 1

        while os.path.exists(dest):
            dest = os.path.join(dest_folder, f"{name}_{counter}{ext}")
            counter += 1

        shutil.move(src, dest)
        logger.info(f"Moved: {basename} → {dest_folder}")
        return True

    except Exception as exc:
        logger.error(f"Move failed for '{os.path.basename(src)}': {exc}")
        return False


# ---------------------------------------------------------------------------
# Watchdog event handler
# ---------------------------------------------------------------------------

class PrintHandler(FileSystemEventHandler):
    """
    Handles filesystem events from watchdog.
    get_state_fn: callable → dict with keys: extensions, printer, output_folder
    """

    def __init__(self, get_state_fn):
        super().__init__()
        self.get_state   = get_state_fn
        self._processing = set()      # paths currently being processed
        self._lock       = threading.Lock()

    # ---- Public API: process a path directly (for pre-existing file scan) ----
    def process_path(self, path: str):
        with self._lock:
            if path in self._processing:
                return
            self._processing.add(path)
        thread = threading.Thread(target=self._handle, args=(path,), daemon=True)
        thread.start()

    # ---- Watchdog callbacks ----
    def on_created(self, event):
        if not event.is_directory:
            self.process_path(event.src_path)

    def on_moved(self, event):
        # Fired when a file is moved/renamed INTO the watched folder
        if not event.is_directory:
            self.process_path(event.dest_path)

    def on_modified(self, event):
        # Some copy tools trigger modified instead of created
        if not event.is_directory:
            self.process_path(event.src_path)

    # ---- Core processing ----
    def _handle(self, path: str):
        try:
            state = self.get_state()
            ext   = os.path.splitext(path)[1].lstrip(".").lower()

            if ext not in state["extensions"]:
                logger.debug(f"Skipping (extension .{ext} not selected): {os.path.basename(path)}")
                return

            logger.info(f"Detected: {os.path.basename(path)}")

            if not wait_for_file_stable(path):
                logger.warning(
                    f"File did not become stable — skipping: {os.path.basename(path)}"
                )
                return

            if not os.path.exists(path):
                logger.warning(f"File disappeared before printing: {os.path.basename(path)}")
                return

            success = print_file(path, state["printer"])

            if success:
                # Allow extra time for the print spooler to receive the job
                # before we move the file away from under it
                time.sleep(5)
                move_file(path, state["output_folder"])
            else:
                logger.warning(
                    f"Print failed — file left in watch folder: {os.path.basename(path)}"
                )

        except Exception as exc:
            logger.error(f"Unexpected error processing '{os.path.basename(path)}': {exc}")
        finally:
            with self._lock:
                self._processing.discard(path)


# ---------------------------------------------------------------------------
# Settings persistence  (UTF-8 throughout for Chinese path support)
# ---------------------------------------------------------------------------

def load_config() -> dict:
    try:
        if os.path.exists(CONFIG_FILE):
            with open(CONFIG_FILE, "r", encoding="utf-8") as f:
                return json.load(f)
    except Exception as exc:
        logger.warning(f"Could not load config: {exc}")
    return {}


def save_config(data: dict):
    try:
        with open(CONFIG_FILE, "w", encoding="utf-8") as f:
            json.dump(data, f, indent=2, ensure_ascii=False)
    except Exception as exc:
        logger.warning(f"Could not save config: {exc}")


# ---------------------------------------------------------------------------
# GUI
# ---------------------------------------------------------------------------

class App(tk.Tk):
    def __init__(self):
        super().__init__()
        self.title(APP_NAME)
        self.resizable(False, False)
        self.protocol("WM_DELETE_WINDOW", self._on_close)

        self._observer: Optional[Observer] = None
        self._handler:  Optional[PrintHandler] = None
        self._monitoring = False

        cfg = load_config()

        # ---- tkinter variables ----
        self.watch_folder     = tk.StringVar(value=cfg.get("watch_folder", ""))
        self.output_folder    = tk.StringVar(value=cfg.get("output_folder", ""))
        self.selected_printer = tk.StringVar(value=cfg.get("printer", ""))

        self.ext_vars: dict[str, tk.BooleanVar] = {}
        saved_exts = cfg.get("extensions", DEFAULT_EXTENSIONS)
        for ext, default in DEFAULT_EXTENSIONS.items():
            self.ext_vars[ext] = tk.BooleanVar(value=saved_exts.get(ext, default))

        self._build_ui()
        self._populate_printers()

        # Attach GUI log handler after log widget is built
        gui_handler = GuiLogHandler(self.log_widget)
        gui_handler.setLevel(logging.DEBUG)
        logger.addHandler(gui_handler)

        if not WATCHDOG_OK:
            logger.warning("watchdog not installed — monitoring unavailable.")
        if not WIN32_OK:
            logger.warning("pywin32 not installed — printing unavailable.")

        logger.info(f"PrintWatcher ready.  Log file: {LOG_FILE}")

    # ------------------------------------------------------------------ UI --

    def _build_ui(self):
        PAD    = 10
        ENTRY_W = 46

        main = ttk.Frame(self, padding=PAD)
        main.grid(sticky="nsew")

        # ---- Folders ----
        folder_frame = ttk.LabelFrame(main, text="Folders", padding=PAD)
        folder_frame.grid(row=0, column=0, sticky="ew", pady=(0, PAD))

        ttk.Label(folder_frame, text="Watch folder:").grid(
            row=0, column=0, sticky="w")
        ttk.Entry(folder_frame, textvariable=self.watch_folder, width=ENTRY_W).grid(
            row=0, column=1, padx=(PAD // 2, PAD // 2))
        ttk.Button(folder_frame, text="Browse…",
                   command=self._browse_watch).grid(row=0, column=2)

        ttk.Label(folder_frame, text="Output folder:").grid(
            row=1, column=0, sticky="w", pady=(PAD // 2, 0))
        ttk.Entry(folder_frame, textvariable=self.output_folder, width=ENTRY_W).grid(
            row=1, column=1, padx=(PAD // 2, PAD // 2), pady=(PAD // 2, 0))
        ttk.Button(folder_frame, text="Browse…",
                   command=self._browse_output).grid(row=1, column=2, pady=(PAD // 2, 0))

        # ---- Printer ----
        printer_frame = ttk.LabelFrame(main, text="Printer", padding=PAD)
        printer_frame.grid(row=1, column=0, sticky="ew", pady=(0, PAD))

        ttk.Label(printer_frame, text="Default printer:").grid(
            row=0, column=0, sticky="w")
        self.printer_combo = ttk.Combobox(
            printer_frame, textvariable=self.selected_printer,
            width=ENTRY_W - 2, state="readonly")
        self.printer_combo.grid(row=0, column=1, padx=(PAD // 2, PAD // 2))
        ttk.Button(printer_frame, text="Refresh",
                   command=self._populate_printers).grid(row=0, column=2)

        # ---- Extensions ----
        ext_frame = ttk.LabelFrame(main, text="File Extensions to Print", padding=PAD)
        ext_frame.grid(row=2, column=0, sticky="ew", pady=(0, PAD))

        for i, (ext, var) in enumerate(self.ext_vars.items()):
            ttk.Checkbutton(ext_frame, text=f".{ext}", variable=var).grid(
                row=i // 4, column=i % 4, sticky="w", padx=PAD, pady=2)

        # ---- Controls ----
        ctrl_frame = ttk.Frame(main)
        ctrl_frame.grid(row=3, column=0, sticky="ew", pady=(0, PAD))

        self.toggle_btn = ttk.Button(
            ctrl_frame, text="▶  Start Monitoring",
            command=self._toggle_monitoring)
        self.toggle_btn.pack(side="left", padx=(0, PAD // 2))

        self.scan_btn = ttk.Button(
            ctrl_frame, text="⟳  Scan Now",
            command=self._scan_existing, state="disabled")
        self.scan_btn.pack(side="left", padx=(0, PAD))

        self.status_label = ttk.Label(ctrl_frame, text="● Stopped", foreground="gray")
        self.status_label.pack(side="left")

        # ---- Log ----
        log_frame = ttk.LabelFrame(main, text="Activity Log", padding=PAD)
        log_frame.grid(row=4, column=0, sticky="nsew")

        # Use a CJK-capable font so Chinese filenames render correctly.
        # Microsoft YaHei is present on all modern Windows systems.
        # Fall back gracefully if somehow unavailable.
        cjk_font = ("Microsoft YaHei", 9)
        self.log_widget = scrolledtext.ScrolledText(
            log_frame, height=16, width=72,
            state="disabled", font=cjk_font, wrap="none")
        self.log_widget.pack(fill="both", expand=True)

        btn_row = ttk.Frame(log_frame)
        btn_row.pack(anchor="e", pady=(PAD // 2, 0))
        ttk.Button(btn_row, text="Clear Log",
                   command=self._clear_log).pack(side="left", padx=(0, PAD // 2))
        ttk.Button(btn_row, text="Open Log File",
                   command=self._open_log_file).pack(side="left")

    # --------------------------------------------------------------- Helpers --

    def _browse_watch(self):
        folder = filedialog.askdirectory(title="Select Watch Folder")
        if folder:
            # tkinter returns forward-slash paths; convert to Windows native
            self.watch_folder.set(os.path.normpath(folder))

    def _browse_output(self):
        folder = filedialog.askdirectory(title="Select Output Folder")
        if folder:
            self.output_folder.set(os.path.normpath(folder))

    def _populate_printers(self):
        printers = []
        if WIN32_OK:
            try:
                flags = win32print.PRINTER_ENUM_LOCAL | win32print.PRINTER_ENUM_CONNECTIONS
                for p in win32print.EnumPrinters(flags, None, 2):
                    printers.append(p["pPrinterName"])
            except Exception as exc:
                logger.warning(f"Could not enumerate printers: {exc}")
        else:
            printers = ["(pywin32 not available — run on Windows)"]

        self.printer_combo["values"] = printers

        current = self.selected_printer.get()
        if WIN32_OK and not current:
            try:
                self.selected_printer.set(win32print.GetDefaultPrinter())
            except Exception:
                if printers:
                    self.selected_printer.set(printers[0])
        elif not current and printers:
            self.selected_printer.set(printers[0])

        logger.info(f"Found {len(printers)} printer(s). Selected: {self.selected_printer.get()}")

    def _get_state(self) -> dict:
        return {
            "extensions":    {ext for ext, var in self.ext_vars.items() if var.get()},
            "printer":       self.selected_printer.get(),
            "output_folder": self.output_folder.get(),
        }

    def _validate(self) -> bool:
        watch = self.watch_folder.get()
        if not watch or not os.path.isdir(watch):
            logger.error("Watch folder is not set or does not exist.")
            return False

        out = self.output_folder.get()
        if not out:
            logger.error("Output folder is not set.")
            return False
        try:
            os.makedirs(out, exist_ok=True)
        except Exception as exc:
            logger.error(f"Cannot create output folder: {exc}")
            return False

        if not any(v.get() for v in self.ext_vars.values()):
            logger.error("No file extensions selected.")
            return False

        if not self.selected_printer.get():
            logger.error("No printer selected.")
            return False

        return True

    # ---- Monitoring ----

    def _toggle_monitoring(self):
        if self._monitoring:
            self._stop_monitoring()
        else:
            self._start_monitoring()

    def _start_monitoring(self):
        if not WATCHDOG_OK:
            logger.error("watchdog is not installed — cannot start monitoring.")
            return
        if not self._validate():
            return

        self._handler  = PrintHandler(self._get_state)
        self._observer = Observer()
        self._observer.schedule(self._handler, self.watch_folder.get(), recursive=False)
        self._observer.start()
        self._monitoring = True

        self.toggle_btn.configure(text="■  Stop Monitoring")
        self.scan_btn.configure(state="normal")
        self.status_label.configure(text="● Monitoring", foreground="green")

        logger.info(f"Monitoring started → {self.watch_folder.get()}")
        self._save_settings()

        # Immediately scan for files already present in the watch folder
        self._scan_existing()

    def _stop_monitoring(self):
        if self._observer:
            self._observer.stop()
            self._observer.join(timeout=5)
            self._observer = None
        self._handler    = None
        self._monitoring = False

        self.toggle_btn.configure(text="▶  Start Monitoring")
        self.scan_btn.configure(state="disabled")
        self.status_label.configure(text="● Stopped", foreground="gray")
        logger.info("Monitoring stopped.")
        self._save_settings()

    def _scan_existing(self):
        """Scan watch folder for already-present matching files and queue them."""
        if not self._handler:
            return
        watch = self.watch_folder.get()
        if not watch or not os.path.isdir(watch):
            return

        state      = self._get_state()
        extensions = state["extensions"]
        found      = 0

        try:
            for fname in os.listdir(watch):
                fpath = os.path.join(watch, fname)
                if not os.path.isfile(fpath):
                    continue
                ext = os.path.splitext(fname)[1].lstrip(".").lower()
                if ext in extensions:
                    logger.info(f"Pre-existing file queued: {fname}")
                    self._handler.process_path(fpath)
                    found += 1
        except Exception as exc:
            logger.error(f"Scan error: {exc}")

        if found == 0:
            logger.info("Scan complete — no matching files found in watch folder.")
        else:
            logger.info(f"Scan complete — {found} file(s) queued for printing.")

    # ---- Log helpers ----

    def _clear_log(self):
        self.log_widget.configure(state="normal")
        self.log_widget.delete("1.0", tk.END)
        self.log_widget.configure(state="disabled")

    def _open_log_file(self):
        """Open the on-disk log file in the default text editor."""
        if os.path.exists(LOG_FILE):
            try:
                if WIN32_OK:
                    win32api.ShellExecute(0, "open", LOG_FILE, None, "", SW_SHOWMINIMIZED)
                else:
                    os.startfile(LOG_FILE)
            except Exception as exc:
                logger.warning(f"Could not open log file: {exc}")
        else:
            logger.warning("Log file does not exist yet.")

    def _save_settings(self):
        save_config({
            "watch_folder":  self.watch_folder.get(),
            "output_folder": self.output_folder.get(),
            "printer":       self.selected_printer.get(),
            "extensions":    {ext: var.get() for ext, var in self.ext_vars.items()},
        })

    def _on_close(self):
        self._stop_monitoring()
        self._save_settings()
        self.destroy()


# ---------------------------------------------------------------------------
# Entry point
# ---------------------------------------------------------------------------

if __name__ == "__main__":
    app = App()
    app.mainloop()
