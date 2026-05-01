"""
PrintWatcher - Automatic File Print & Move Monitor
A Windows application that watches a folder and automatically prints
new files with selected extensions, then moves them to an output folder.

Changelog:
  v1 - Initial release
  v2 - Fix: stability check handles locked files; scan existing files on start;
       ShellExecute SW_SHOWMINIMIZED; UTF-8 config; CJK log font; on_moved handler;
       disk log file; Optional[Observer] type hint
  v3 - Fix: switch to 'printto' verb (printer name passed directly, no SetDefaultPrinter
       race condition); failed files moved to error subfolder with timestamp prefix;
       _failed_paths set prevents infinite re-detection loop; post-print wait spinbox
       (5-60 s, default 15 s); removed on_modified (caused retry loop)
  v4 - Fix: replace generic shell printing for PDF/Office files with dedicated backends:
       Adobe Reader command printing for PDF, COM automation for Word/PowerPoint/Excel,
       shell fallback reserved for remaining file types
"""

import os
import sys
import json
import time
import shutil
import logging
import threading
import subprocess
from typing import Optional, Tuple
from datetime import datetime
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
    import pythoncom
    import win32com.client
    WIN32_OK = True
except ImportError:
    WIN32_OK = False

# ---------------------------------------------------------------------------
# Constants
# ---------------------------------------------------------------------------
APP_NAME    = "PrintWatcher"
APP_VERSION = "v4"

# Resolve base dir: works for both .py and PyInstaller --onefile .exe
if getattr(sys, "frozen", False):
    _BASE_DIR = os.path.dirname(sys.executable)
else:
    _BASE_DIR = os.path.dirname(os.path.abspath(__file__))

CONFIG_FILE = os.path.join(_BASE_DIR, "config.json")
LOG_FILE    = os.path.join(_BASE_DIR, "printwatcher.log")

# Error subfolder name (created inside output_folder)
ERROR_FOLDER_NAME = "print_errors"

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
FILE_STABLE_TIMEOUT       = 60    # seconds before giving up
FILE_STABLE_CHECKS        = 4     # consecutive same-size polls required
FILE_INITIAL_WAIT         = 2.0   # seconds before starting stability poll
MIN_FILE_SIZE             = 1     # bytes — size=0 is not considered stable

SW_SHOWMINIMIZED = 2              # Windows ShowCmd constant

DEFAULT_POST_PRINT_WAIT   = 15    # seconds to wait after print before moving
MIN_POST_PRINT_WAIT       = 5
MAX_POST_PRINT_WAIT       = 60
PRINT_LAUNCH_WAIT         = 3

COMMON_ACROBAT_PATHS = [
    r"{ProgramFiles(x86)}\Adobe\Reader 9.0\Reader\AcroRd32.exe",
    r"{ProgramFiles}\Adobe\Reader 9.0\Reader\AcroRd32.exe",
    r"{ProgramFiles(x86)}\Adobe\Acrobat Reader DC\Reader\AcroRd32.exe",
    r"{ProgramFiles}\Adobe\Acrobat Reader DC\Reader\AcroRd32.exe",
    r"{ProgramFiles(x86)}\Adobe\Acrobat 2020\Acrobat\Acrobat.exe",
    r"{ProgramFiles}\Adobe\Acrobat 2020\Acrobat\Acrobat.exe",
    r"{ProgramFiles(x86)}\Adobe\Acrobat DC\Acrobat\Acrobat.exe",
    r"{ProgramFiles}\Adobe\Acrobat DC\Acrobat\Acrobat.exe",
]

PRINT_LOCK = threading.Lock()

# ---------------------------------------------------------------------------
# Logging
# ---------------------------------------------------------------------------
logger = logging.getLogger(APP_NAME)
logger.setLevel(logging.DEBUG)

_file_handler = logging.FileHandler(LOG_FILE, encoding="utf-8")
_file_handler.setLevel(logging.DEBUG)
_file_handler.setFormatter(
    logging.Formatter("%(asctime)s  %(levelname)-7s  %(message)s",
                      datefmt="%Y-%m-%d %H:%M:%S"))
logger.addHandler(_file_handler)

_stream_handler = logging.StreamHandler()
_stream_handler.setLevel(logging.DEBUG)
_stream_handler.setFormatter(
    logging.Formatter("%(asctime)s %(levelname)s %(message)s"))
logger.addHandler(_stream_handler)


class GuiLogHandler(logging.Handler):
    """Pushes log records into a tkinter ScrolledText widget (thread-safe)."""

    def __init__(self, widget: scrolledtext.ScrolledText):
        super().__init__()
        self.widget = widget
        self.setFormatter(
            logging.Formatter("%(asctime)s  %(levelname)-7s  %(message)s",
                              datefmt="%H:%M:%S"))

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
# File stability
# ---------------------------------------------------------------------------

def wait_for_file_stable(path: str) -> bool:
    """
    Wait until the file exists, is non-empty, is unlocked, and its size
    has not changed for FILE_STABLE_CHECKS consecutive polls.
    Returns True when stable, False on timeout.
    """
    time.sleep(FILE_INITIAL_WAIT)

    stable_count = 0
    last_size    = -1
    deadline     = time.time() + FILE_STABLE_TIMEOUT

    while time.time() < deadline:
        if not os.path.exists(path):
            logger.debug(f"Waiting — not yet visible: {os.path.basename(path)}")
            time.sleep(FILE_STABLE_POLL_INTERVAL)
            stable_count = 0
            continue

        try:
            size = os.path.getsize(path)
        except PermissionError:
            logger.debug(f"Waiting — locked (PermissionError): {os.path.basename(path)}")
            time.sleep(FILE_STABLE_POLL_INTERVAL)
            stable_count = 0
            continue
        except OSError as exc:
            logger.debug(f"Waiting — OSError ({exc}): {os.path.basename(path)}")
            time.sleep(FILE_STABLE_POLL_INTERVAL)
            stable_count = 0
            continue

        if size < MIN_FILE_SIZE:
            logger.debug(f"Waiting — empty file: {os.path.basename(path)}")
            time.sleep(FILE_STABLE_POLL_INTERVAL)
            stable_count = 0
            last_size = size
            continue

        if size == last_size:
            stable_count += 1
            logger.debug(
                f"Stability {stable_count}/{FILE_STABLE_CHECKS} "
                f"({size} bytes): {os.path.basename(path)}")
            if stable_count >= FILE_STABLE_CHECKS:
                # Confirm the file is readable (not locked)
                try:
                    with open(path, "rb"):
                        pass
                    logger.debug(f"File stable and readable: {os.path.basename(path)}")
                    return True
                except PermissionError:
                    logger.debug(f"Size stable but still locked — retrying: {os.path.basename(path)}")
                    stable_count = 0
        else:
            stable_count = 0
            last_size    = size

        time.sleep(FILE_STABLE_POLL_INTERVAL)

    logger.warning(f"Stability timeout ({FILE_STABLE_TIMEOUT}s): {os.path.basename(path)}")
    return False


# ---------------------------------------------------------------------------
# File filters
# ---------------------------------------------------------------------------

def is_temporary_file(path: str) -> bool:
    """Return True for Office lock files and other temp artifacts we should ignore."""
    name = os.path.basename(path)
    lower_name = name.lower()
    return (
        name.startswith("~$")
        or name.startswith(".~")
        or lower_name.endswith(".tmp")
    )


# ---------------------------------------------------------------------------
# Printing
# ---------------------------------------------------------------------------

def get_printer_details(printer_name: str) -> Tuple[Optional[str], Optional[str]]:
    """Return (driver_name, port_name) for the selected printer."""
    try:
        handle = win32print.OpenPrinter(printer_name)
        try:
            info = win32print.GetPrinter(handle, 2)
            driver_name = info.get("pDriverName")
            port_name = info.get("pPortName")
            logger.debug(
                f"Printer details for [{printer_name}]: driver={driver_name!r}, port={port_name!r}"
            )
            return driver_name, port_name
        finally:
            win32print.ClosePrinter(handle)
    except Exception as exc:
        logger.warning(f"Could not read printer details for [{printer_name}]: {exc}")
        return None, None


def find_acrobat_exe() -> Optional[str]:
    """Try common install paths for Adobe Reader/Acrobat."""
    env = {
        "ProgramFiles": os.environ.get("ProgramFiles", r"C:\Program Files"),
        "ProgramFiles(x86)": os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)"),
    }
    for candidate in COMMON_ACROBAT_PATHS:
        resolved = candidate.format(**env)
        if os.path.exists(resolved):
            logger.debug(f"Found Acrobat executable: {resolved}")
            return resolved
    logger.warning("Adobe Reader/Acrobat executable not found in common install paths.")
    return None


def print_pdf_with_acrobat(path: str, printer_name: str) -> bool:
    """Use Adobe Reader/Acrobat command-line printing for PDF files."""
    acrobat = find_acrobat_exe()
    if not acrobat:
        return False

    driver_name, port_name = get_printer_details(printer_name)
    if not driver_name or not port_name:
        logger.warning("PDF printing requires printer driver and port details.")
        return False

    command = [acrobat, "/N", "/T", path, printer_name, driver_name, port_name]
    logger.info(f"PDF backend: Adobe Reader command print → [{printer_name}]: {os.path.basename(path)}")
    logger.debug(f"Acrobat command: {command}")

    try:
        with PRINT_LOCK:
            process = subprocess.Popen(command)
            logger.debug(f"Acrobat process started with pid={process.pid}")
            time.sleep(PRINT_LAUNCH_WAIT)
        return True
    except Exception as exc:
        logger.error(f"Adobe Reader PDF print failed for '{os.path.basename(path)}': {exc}")
        return False


def print_with_word(path: str, printer_name: str) -> bool:
    """Use Word COM automation for .docx files."""
    logger.info(f"Word backend: printing → [{printer_name}]: {os.path.basename(path)}")
    app = None
    document = None
    initialized = False
    try:
        with PRINT_LOCK:
            pythoncom.CoInitialize()
            initialized = True
            app = win32com.client.DispatchEx("Word.Application")
            app.Visible = False
            app.DisplayAlerts = 0
            app.ActivePrinter = printer_name
            document = app.Documents.Open(path, ReadOnly=True)
            document.PrintOut(Background=False)
            document.Close(False)
            document = None
            app.Quit()
            app = None
        return True
    except Exception as exc:
        logger.error(f"Word COM print failed for '{os.path.basename(path)}': {exc}")
        return False
    finally:
        try:
            if document is not None:
                document.Close(False)
        except Exception:
            pass
        try:
            if app is not None:
                app.Quit()
        except Exception:
            pass
        if initialized:
            try:
                pythoncom.CoUninitialize()
            except Exception:
                pass


def print_with_powerpoint(path: str, printer_name: str) -> bool:
    """Use PowerPoint COM automation for .pptx files."""
    logger.info(f"PowerPoint backend: printing → [{printer_name}]: {os.path.basename(path)}")
    app = None
    presentation = None
    initialized = False
    try:
        with PRINT_LOCK:
            pythoncom.CoInitialize()
            initialized = True
            app = win32com.client.DispatchEx("PowerPoint.Application")
            presentation = app.Presentations.Open(path, WithWindow=False)
            presentation.PrintOptions.ActivePrinter = printer_name
            presentation.PrintOut()
            presentation.Close()
            presentation = None
            app.Quit()
            app = None
        return True
    except Exception as exc:
        logger.error(f"PowerPoint COM print failed for '{os.path.basename(path)}': {exc}")
        return False
    finally:
        try:
            if presentation is not None:
                presentation.Close()
        except Exception:
            pass
        try:
            if app is not None:
                app.Quit()
        except Exception:
            pass
        if initialized:
            try:
                pythoncom.CoUninitialize()
            except Exception:
                pass


def print_with_excel(path: str, printer_name: str) -> bool:
    """Use Excel COM automation for .xlsx files."""
    logger.info(f"Excel backend: printing → [{printer_name}]: {os.path.basename(path)}")
    app = None
    workbook = None
    initialized = False
    try:
        with PRINT_LOCK:
            pythoncom.CoInitialize()
            initialized = True
            app = win32com.client.DispatchEx("Excel.Application")
            app.Visible = False
            app.DisplayAlerts = False
            app.ActivePrinter = printer_name
            workbook = app.Workbooks.Open(path, ReadOnly=True)
            workbook.PrintOut()
            workbook.Close(False)
            workbook = None
            app.Quit()
            app = None
        return True
    except Exception as exc:
        logger.error(f"Excel COM print failed for '{os.path.basename(path)}': {exc}")
        return False
    finally:
        try:
            if workbook is not None:
                workbook.Close(False)
        except Exception:
            pass
        try:
            if app is not None:
                app.Quit()
        except Exception:
            pass
        if initialized:
            try:
                pythoncom.CoUninitialize()
            except Exception:
                pass


def print_with_shell(path: str, printer_name: str) -> bool:
    """Fallback shell printing for non-Office/non-PDF file types."""
    workdir = os.path.dirname(path)
    name = os.path.basename(path)

    try:
        logger.info(f"Fallback backend: 'printto' → [{printer_name}]: {name}")
        ret = win32api.ShellExecute(
            0,
            "printto",
            path,
            f'"{printer_name}"',
            workdir,
            SW_SHOWMINIMIZED,
        )
        if ret > 32:
            logger.info(f"Fallback 'printto' succeeded (ret={ret}): {name}")
            return True
        logger.warning(f"Fallback 'printto' returned {ret} for {name} — trying 'print'.")
    except Exception as exc:
        logger.warning(f"Fallback 'printto' exception for {name}: {exc} — trying 'print'.")

    try:
        original = win32print.GetDefaultPrinter()
        switched = False
        if printer_name and printer_name != original:
            logger.debug(f"SetDefaultPrinter: {original} → {printer_name}")
            win32print.SetDefaultPrinter(printer_name)
            switched = True

        ret = win32api.ShellExecute(
            0,
            "print",
            path,
            None,
            workdir,
            SW_SHOWMINIMIZED,
        )

        if switched:
            win32print.SetDefaultPrinter(original)
            logger.debug(f"Restored default printer: {original}")

        if ret > 32:
            logger.info(f"Fallback 'print' succeeded (ret={ret}): {name}")
            return True
        logger.error(
            f"Fallback 'print' returned {ret} for {name}.\n"
            f"  Common codes: 2=file not found, 3=path not found, 5=access denied, 31=device error"
        )
        return False
    except Exception as exc:
        logger.error(f"Fallback 'print' exception for '{name}': {exc}")
        return False


def print_file(path: str, printer_name: str) -> bool:
    """
    Print a file to the specified printer using a backend chosen by extension.
    """
    if not WIN32_OK:
        logger.error("pywin32 not available — cannot print.")
        return False

    ext = os.path.splitext(path)[1].lower()

    if ext == ".pdf":
        return print_pdf_with_acrobat(path, printer_name)
    if ext == ".docx":
        return print_with_word(path, printer_name)
    if ext == ".pptx":
        return print_with_powerpoint(path, printer_name)
    if ext == ".xlsx":
        return print_with_excel(path, printer_name)

    logger.info(f"No dedicated backend for {ext}; using shell fallback.")
    return print_with_shell(path, printer_name)


# ---------------------------------------------------------------------------
# File move helpers
# ---------------------------------------------------------------------------

def _unique_dest(dest_folder: str, basename: str) -> str:
    """Return a unique destination path, appending _1/_2/… on collision."""
    name, ext = os.path.splitext(basename)
    dest      = os.path.join(dest_folder, basename)
    counter   = 1
    while os.path.exists(dest):
        dest = os.path.join(dest_folder, f"{name}_{counter}{ext}")
        counter += 1
    return dest


def move_to_output(src: str, output_folder: str) -> bool:
    """Move a successfully printed file to the output folder."""
    try:
        dest = _unique_dest(output_folder, os.path.basename(src))
        shutil.move(src, dest)
        logger.info(f"Moved to output: {dest}")
        return True
    except Exception as exc:
        logger.error(f"Move-to-output failed for '{os.path.basename(src)}': {exc}")
        return False


def move_to_error(src: str, output_folder: str) -> bool:
    """
    Move a file that failed to print into an 'print_errors' subfolder
    inside the output folder, prefixed with a timestamp for easy identification.
    """
    try:
        error_folder = os.path.join(output_folder, ERROR_FOLDER_NAME)
        os.makedirs(error_folder, exist_ok=True)

        ts       = datetime.now().strftime("%Y%m%d_%H%M%S")
        basename = os.path.basename(src)
        dest     = _unique_dest(error_folder, f"{ts}_{basename}")

        shutil.move(src, dest)
        logger.warning(f"Moved to error folder: {dest}")
        return True
    except Exception as exc:
        logger.error(f"Move-to-error failed for '{os.path.basename(src)}': {exc}")
        return False


# ---------------------------------------------------------------------------
# Watchdog handler
# ---------------------------------------------------------------------------

class PrintHandler(FileSystemEventHandler):
    """
    Handles filesystem events.
    get_state_fn: callable → dict(extensions, printer, output_folder, post_print_wait)
    """

    def __init__(self, get_state_fn):
        super().__init__()
        self.get_state    = get_state_fn
        self._processing  = set()   # paths currently in-flight
        self._failed      = set()   # paths moved to error folder (never retry)
        self._lock        = threading.Lock()

    def process_path(self, path: str):
        """Public entry point — queues a path for processing in a background thread."""
        # Normalise to avoid slash-style mismatches
        path = os.path.normpath(path)
        if is_temporary_file(path):
            logger.debug(f"Skipping temporary file: {os.path.basename(path)}")
            return
        with self._lock:
            if path in self._processing or path in self._failed:
                return
            self._processing.add(path)
        threading.Thread(target=self._handle, args=(path,), daemon=True).start()

    # watchdog callbacks — NOTE: on_modified intentionally omitted to prevent
    # infinite retry loop when a file remains in the folder after failed print
    def on_created(self, event):
        if not event.is_directory:
            self.process_path(event.src_path)

    def on_moved(self, event):
        # Fired when a file is moved/renamed INTO the watched folder
        if not event.is_directory:
            self.process_path(event.dest_path)

    def _handle(self, path: str):
        try:
            if is_temporary_file(path):
                logger.debug(f"Skipping temporary file during processing: {os.path.basename(path)}")
                return

            state = self.get_state()
            ext   = os.path.splitext(path)[1].lstrip(".").lower()

            if ext not in state["extensions"]:
                logger.debug(f"Skipping (.{ext} not selected): {os.path.basename(path)}")
                return

            logger.info(f"Detected: {os.path.basename(path)}")

            if not wait_for_file_stable(path):
                logger.warning(f"File never became stable — skipping: {os.path.basename(path)}")
                return

            if not os.path.exists(path):
                logger.warning(f"File disappeared before printing: {os.path.basename(path)}")
                return

            success = print_file(path, state["printer"])

            if success:
                wait_secs = state["post_print_wait"]
                logger.info(f"Waiting {wait_secs}s for spooler before moving…")
                time.sleep(wait_secs)
                move_to_output(path, state["output_folder"])
            else:
                # Move to error folder and record so we never re-process this path
                moved = move_to_error(path, state["output_folder"])
                if moved:
                    with self._lock:
                        # The original path is now gone; nothing to block — but
                        # store normalised path anyway to guard against edge cases
                        self._failed.add(path)

        except Exception as exc:
            logger.error(f"Unexpected error processing '{os.path.basename(path)}': {exc}")
        finally:
            with self._lock:
                self._processing.discard(path)


# ---------------------------------------------------------------------------
# Config persistence  (UTF-8 for full Unicode / Chinese path support)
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
        self.title(f"{APP_NAME} {APP_VERSION}")
        self.resizable(False, False)
        self.protocol("WM_DELETE_WINDOW", self._on_close)

        self._observer: Optional[Observer]     = None
        self._handler:  Optional[PrintHandler] = None
        self._monitoring = False

        cfg = load_config()

        # ---- tkinter variables ----
        self.watch_folder      = tk.StringVar(value=cfg.get("watch_folder", ""))
        self.output_folder     = tk.StringVar(value=cfg.get("output_folder", ""))
        self.selected_printer  = tk.StringVar(value=cfg.get("printer", ""))
        self.post_print_wait   = tk.IntVar(
            value=cfg.get("post_print_wait", DEFAULT_POST_PRINT_WAIT))

        self.ext_vars: dict[str, tk.BooleanVar] = {}
        saved_exts = cfg.get("extensions", DEFAULT_EXTENSIONS)
        for ext, default in DEFAULT_EXTENSIONS.items():
            self.ext_vars[ext] = tk.BooleanVar(value=saved_exts.get(ext, default))

        self._build_ui()
        self._populate_printers()

        gui_handler = GuiLogHandler(self.log_widget)
        gui_handler.setLevel(logging.DEBUG)
        logger.addHandler(gui_handler)

        if not WATCHDOG_OK:
            logger.warning("watchdog not installed — monitoring unavailable.")
        if not WIN32_OK:
            logger.warning("pywin32 not installed — printing unavailable.")

        logger.info(f"{APP_NAME} {APP_VERSION} ready.  Log: {LOG_FILE}")

    # ------------------------------------------------------------------ UI --

    def _build_ui(self):
        PAD     = 10
        ENTRY_W = 46

        main = ttk.Frame(self, padding=PAD)
        main.grid(sticky="nsew")

        # ---- Folders ----
        folder_frame = ttk.LabelFrame(main, text="Folders", padding=PAD)
        folder_frame.grid(row=0, column=0, sticky="ew", pady=(0, PAD))

        ttk.Label(folder_frame, text="Watch folder:").grid(row=0, column=0, sticky="w")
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

        ttk.Label(printer_frame, text="Printer:").grid(row=0, column=0, sticky="w")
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
        self.status_label.pack(side="left", padx=(0, PAD * 2))

        # Post-print wait spinbox
        ttk.Label(ctrl_frame, text="Wait before move (s):").pack(side="left")
        ttk.Spinbox(
            ctrl_frame,
            from_=MIN_POST_PRINT_WAIT,
            to=MAX_POST_PRINT_WAIT,
            textvariable=self.post_print_wait,
            width=5,
            increment=5,
        ).pack(side="left", padx=(PAD // 2, 0))

        # ---- Log ----
        log_frame = ttk.LabelFrame(main, text="Activity Log", padding=PAD)
        log_frame.grid(row=4, column=0, sticky="nsew")

        # Microsoft YaHei supports full CJK character set; present on all modern Windows
        self.log_widget = scrolledtext.ScrolledText(
            log_frame, height=16, width=74,
            state="disabled", font=("Microsoft YaHei", 9), wrap="none")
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

        logger.info(
            f"Found {len(printers)} printer(s). Selected: {self.selected_printer.get()}")

    def _get_state(self) -> dict:
        return {
            "extensions":      {ext for ext, var in self.ext_vars.items() if var.get()},
            "printer":         self.selected_printer.get(),
            "output_folder":   self.output_folder.get(),
            "post_print_wait": self.post_print_wait.get(),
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

    # ---- Monitoring lifecycle ----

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
        """Scan the watch folder for already-present matching files and queue them."""
        if not self._handler:
            return
        watch = self.watch_folder.get()
        if not watch or not os.path.isdir(watch):
            return

        extensions = self._get_state()["extensions"]
        found      = 0

        try:
            for fname in os.listdir(watch):
                fpath = os.path.join(watch, fname)
                if not os.path.isfile(fpath):
                    continue
                if is_temporary_file(fpath):
                    logger.debug(f"Skipping temporary file during scan: {fname}")
                    continue
                ext = os.path.splitext(fname)[1].lstrip(".").lower()
                if ext in extensions:
                    logger.info(f"Pre-existing file queued: {fname}")
                    self._handler.process_path(fpath)
                    found += 1
        except Exception as exc:
            logger.error(f"Scan error: {exc}")

        if found == 0:
            logger.info("Scan complete — no matching files found.")
        else:
            logger.info(f"Scan complete — {found} file(s) queued.")

    # ---- Log helpers ----

    def _clear_log(self):
        self.log_widget.configure(state="normal")
        self.log_widget.delete("1.0", tk.END)
        self.log_widget.configure(state="disabled")

    def _open_log_file(self):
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
            "watch_folder":    self.watch_folder.get(),
            "output_folder":   self.output_folder.get(),
            "printer":         self.selected_printer.get(),
            "extensions":      {ext: var.get() for ext, var in self.ext_vars.items()},
            "post_print_wait": self.post_print_wait.get(),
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
