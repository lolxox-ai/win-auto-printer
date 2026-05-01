"""
PrintWatcher - Automatic File Print & Move Monitor
A Windows application that watches a folder and automatically prints
new files with selected extensions, then moves them to an output folder.
"""

import os
import sys
import json
import time
import shutil
import logging
import threading
import tkinter as tk
from tkinter import ttk, filedialog, scrolledtext
from datetime import datetime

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
CONFIG_FILE = os.path.join(os.path.dirname(os.path.abspath(sys.argv[0])), "config.json")

DEFAULT_EXTENSIONS = {
    "pdf": True,
    "docx": True,
    "pptx": True,
    "png": True,
    "jpg": False,
    "jpeg": False,
    "xlsx": False,
    "txt": False,
}

FILE_STABLE_POLL_INTERVAL = 0.5   # seconds between size checks
FILE_STABLE_TIMEOUT = 30          # seconds before giving up waiting for stability
FILE_STABLE_CHECKS = 3            # consecutive identical-size checks required

# ---------------------------------------------------------------------------
# Logging setup (in-memory handler feeds the GUI log widget)
# ---------------------------------------------------------------------------
logger = logging.getLogger(APP_NAME)
logger.setLevel(logging.DEBUG)


class GuiLogHandler(logging.Handler):
    """Logging handler that pushes records into a tkinter ScrolledText."""

    def __init__(self, text_widget: scrolledtext.ScrolledText):
        super().__init__()
        self.widget = text_widget
        self.setFormatter(logging.Formatter("%(asctime)s  %(levelname)-7s  %(message)s",
                                             datefmt="%H:%M:%S"))

    def emit(self, record):
        msg = self.format(record) + "\n"
        # Must schedule on the main thread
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
    """Return True when the file size has been stable for FILE_STABLE_CHECKS polls."""
    stable_count = 0
    last_size = -1
    deadline = time.time() + FILE_STABLE_TIMEOUT

    while time.time() < deadline:
        try:
            size = os.path.getsize(path)
        except OSError:
            time.sleep(FILE_STABLE_POLL_INTERVAL)
            continue

        if size == last_size:
            stable_count += 1
            if stable_count >= FILE_STABLE_CHECKS:
                return True
        else:
            stable_count = 0
            last_size = size

        time.sleep(FILE_STABLE_POLL_INTERVAL)

    return False  # timed out


def print_file(path: str, printer_name: str) -> bool:
    """
    Print a file using the Windows ShellExecute 'print' verb.
    Returns True on success, False on failure.
    """
    if not WIN32_OK:
        logger.error("pywin32 not available – cannot print.")
        return False

    try:
        # Set the default printer temporarily so ShellExecute sends to the right one
        original_printer = win32print.GetDefaultPrinter()
        if printer_name and printer_name != original_printer:
            win32print.SetDefaultPrinter(printer_name)

        # ShellExecute with verb 'print' opens the file's associated app and prints
        ret = win32api.ShellExecute(
            0,            # hwnd
            "print",      # verb
            path,         # file
            None,         # params
            os.path.dirname(path),  # working dir
            0             # show command (SW_HIDE)
        )

        # Restore original default printer
        if printer_name and printer_name != original_printer:
            win32print.SetDefaultPrinter(original_printer)

        # ShellExecute returns a value > 32 on success
        if ret > 32:
            logger.info(f"Printed: {os.path.basename(path)}")
            return True
        else:
            logger.error(f"ShellExecute returned {ret} for: {path}")
            return False

    except Exception as exc:
        logger.error(f"Print error for {os.path.basename(path)}: {exc}")
        return False


def move_file(src: str, dest_folder: str) -> bool:
    """Move src to dest_folder, handling name collisions with a counter suffix."""
    try:
        basename = os.path.basename(src)
        name, ext = os.path.splitext(basename)
        dest = os.path.join(dest_folder, basename)

        counter = 1
        while os.path.exists(dest):
            dest = os.path.join(dest_folder, f"{name}_{counter}{ext}")
            counter += 1

        shutil.move(src, dest)
        logger.info(f"Moved to: {dest}")
        return True
    except Exception as exc:
        logger.error(f"Move error for {os.path.basename(src)}: {exc}")
        return False


# ---------------------------------------------------------------------------
# Watchdog event handler
# ---------------------------------------------------------------------------

class PrintHandler(FileSystemEventHandler):
    def __init__(self, get_state_fn):
        """
        get_state_fn: callable returning a dict with keys:
            extensions, printer, output_folder
        """
        super().__init__()
        self.get_state = get_state_fn
        self._processing = set()  # track files being processed
        self._lock = threading.Lock()

    def on_created(self, event):
        if event.is_directory:
            return
        path = event.src_path
        with self._lock:
            if path in self._processing:
                return
            self._processing.add(path)
        thread = threading.Thread(target=self._handle, args=(path,), daemon=True)
        thread.start()

    def _handle(self, path: str):
        try:
            state = self.get_state()
            ext = os.path.splitext(path)[1].lstrip(".").lower()
            if ext not in state["extensions"]:
                return

            logger.info(f"Detected: {os.path.basename(path)}")

            if not wait_for_file_stable(path):
                logger.warning(f"File did not stabilise in time, skipping: {os.path.basename(path)}")
                return

            if not os.path.exists(path):
                logger.warning(f"File disappeared before printing: {os.path.basename(path)}")
                return

            # Give the OS a moment after stability is confirmed
            time.sleep(1)

            success = print_file(path, state["printer"])
            if success:
                # Wait a bit for the print job to be spooled before moving
                time.sleep(3)
                move_file(path, state["output_folder"])
            else:
                logger.warning(f"Print failed – file left in place: {os.path.basename(path)}")
        finally:
            with self._lock:
                self._processing.discard(path)


# ---------------------------------------------------------------------------
# Settings persistence
# ---------------------------------------------------------------------------

def load_config() -> dict:
    try:
        if os.path.exists(CONFIG_FILE):
            with open(CONFIG_FILE, "r") as f:
                return json.load(f)
    except Exception:
        pass
    return {}


def save_config(data: dict):
    try:
        with open(CONFIG_FILE, "w") as f:
            json.dump(data, f, indent=2)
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

        self._observer: Observer | None = None
        self._monitoring = False

        cfg = load_config()

        # ---- Variables ----
        self.watch_folder = tk.StringVar(value=cfg.get("watch_folder", ""))
        self.output_folder = tk.StringVar(value=cfg.get("output_folder", ""))
        self.selected_printer = tk.StringVar(value=cfg.get("printer", ""))
        self.ext_vars: dict[str, tk.BooleanVar] = {}
        saved_exts = cfg.get("extensions", DEFAULT_EXTENSIONS)
        for ext, default in DEFAULT_EXTENSIONS.items():
            self.ext_vars[ext] = tk.BooleanVar(value=saved_exts.get(ext, default))

        self._build_ui()
        self._populate_printers()

        # Attach GUI log handler after log widget exists
        gui_handler = GuiLogHandler(self.log_widget)
        gui_handler.setLevel(logging.DEBUG)
        logger.addHandler(gui_handler)

        # Also log to stderr for debugging
        stream_handler = logging.StreamHandler()
        stream_handler.setLevel(logging.DEBUG)
        stream_handler.setFormatter(logging.Formatter("%(asctime)s %(levelname)s %(message)s"))
        logger.addHandler(stream_handler)

        if not WATCHDOG_OK:
            logger.warning("watchdog not installed – monitoring unavailable.")
        if not WIN32_OK:
            logger.warning("pywin32 not installed – printing unavailable.")

        logger.info("PrintWatcher ready.")

    # ------------------------------------------------------------------ UI --

    def _build_ui(self):
        PAD = 10
        ENTRY_W = 45

        main = ttk.Frame(self, padding=PAD)
        main.grid(sticky="nsew")

        # --- Folders ---
        folder_frame = ttk.LabelFrame(main, text="Folders", padding=PAD)
        folder_frame.grid(row=0, column=0, sticky="ew", pady=(0, PAD))

        ttk.Label(folder_frame, text="Watch folder:").grid(row=0, column=0, sticky="w")
        ttk.Entry(folder_frame, textvariable=self.watch_folder, width=ENTRY_W).grid(
            row=0, column=1, padx=(PAD // 2, PAD // 2))
        ttk.Button(folder_frame, text="Browse…", command=self._browse_watch).grid(row=0, column=2)

        ttk.Label(folder_frame, text="Output folder:").grid(row=1, column=0, sticky="w", pady=(PAD // 2, 0))
        ttk.Entry(folder_frame, textvariable=self.output_folder, width=ENTRY_W).grid(
            row=1, column=1, padx=(PAD // 2, PAD // 2), pady=(PAD // 2, 0))
        ttk.Button(folder_frame, text="Browse…", command=self._browse_output).grid(
            row=1, column=2, pady=(PAD // 2, 0))

        # --- Printer ---
        printer_frame = ttk.LabelFrame(main, text="Printer", padding=PAD)
        printer_frame.grid(row=1, column=0, sticky="ew", pady=(0, PAD))

        ttk.Label(printer_frame, text="Default printer:").grid(row=0, column=0, sticky="w")
        self.printer_combo = ttk.Combobox(printer_frame, textvariable=self.selected_printer,
                                          width=ENTRY_W - 2, state="readonly")
        self.printer_combo.grid(row=0, column=1, padx=(PAD // 2, PAD // 2))
        ttk.Button(printer_frame, text="Refresh", command=self._populate_printers).grid(row=0, column=2)

        # --- Extensions ---
        ext_frame = ttk.LabelFrame(main, text="File Extensions to Print", padding=PAD)
        ext_frame.grid(row=2, column=0, sticky="ew", pady=(0, PAD))

        for i, (ext, var) in enumerate(self.ext_vars.items()):
            ttk.Checkbutton(ext_frame, text=f".{ext}", variable=var).grid(
                row=i // 4, column=i % 4, sticky="w", padx=PAD, pady=2)

        # --- Controls ---
        ctrl_frame = ttk.Frame(main)
        ctrl_frame.grid(row=3, column=0, sticky="ew", pady=(0, PAD))

        self.toggle_btn = ttk.Button(ctrl_frame, text="▶  Start Monitoring",
                                     command=self._toggle_monitoring)
        self.toggle_btn.pack(side="left", padx=(0, PAD))

        self.status_label = ttk.Label(ctrl_frame, text="● Stopped", foreground="gray")
        self.status_label.pack(side="left")

        # --- Log ---
        log_frame = ttk.LabelFrame(main, text="Activity Log", padding=PAD)
        log_frame.grid(row=4, column=0, sticky="nsew")

        self.log_widget = scrolledtext.ScrolledText(log_frame, height=14, width=70,
                                                     state="disabled", font=("Courier New", 9))
        self.log_widget.pack(fill="both", expand=True)

        ttk.Button(log_frame, text="Clear Log", command=self._clear_log).pack(
            anchor="e", pady=(PAD // 2, 0))

    # --------------------------------------------------------------- Helpers --

    def _browse_watch(self):
        folder = filedialog.askdirectory(title="Select Watch Folder")
        if folder:
            self.watch_folder.set(folder)

    def _browse_output(self):
        folder = filedialog.askdirectory(title="Select Output Folder")
        if folder:
            self.output_folder.set(folder)

    def _populate_printers(self):
        printers = []
        if WIN32_OK:
            try:
                flags = win32print.PRINTER_ENUM_LOCAL | win32print.PRINTER_ENUM_CONNECTIONS
                for p in win32print.EnumPrinters(flags, None, 2):
                    printers.append(p["pPrinterName"])
            except Exception as exc:
                logger.warning(f"Could not list printers: {exc}")
        else:
            printers = ["(pywin32 not available)"]

        self.printer_combo["values"] = printers

        # Select current default or first available
        if WIN32_OK and not self.selected_printer.get():
            try:
                self.selected_printer.set(win32print.GetDefaultPrinter())
            except Exception:
                if printers:
                    self.selected_printer.set(printers[0])
        elif printers and not self.selected_printer.get():
            self.selected_printer.set(printers[0])

    def _get_state(self) -> dict:
        return {
            "extensions": {ext for ext, var in self.ext_vars.items() if var.get()},
            "printer": self.selected_printer.get(),
            "output_folder": self.output_folder.get(),
        }

    def _validate(self) -> bool:
        if not self.watch_folder.get() or not os.path.isdir(self.watch_folder.get()):
            logger.error("Watch folder is not set or does not exist.")
            return False
        if not self.output_folder.get():
            logger.error("Output folder is not set.")
            return False
        os.makedirs(self.output_folder.get(), exist_ok=True)
        if not any(v.get() for v in self.ext_vars.values()):
            logger.error("No file extensions selected.")
            return False
        if not self.selected_printer.get():
            logger.error("No printer selected.")
            return False
        return True

    def _toggle_monitoring(self):
        if self._monitoring:
            self._stop_monitoring()
        else:
            self._start_monitoring()

    def _start_monitoring(self):
        if not WATCHDOG_OK:
            logger.error("watchdog is not installed. Cannot start monitoring.")
            return
        if not self._validate():
            return

        handler = PrintHandler(self._get_state)
        self._observer = Observer()
        self._observer.schedule(handler, self.watch_folder.get(), recursive=False)
        self._observer.start()
        self._monitoring = True

        self.toggle_btn.configure(text="■  Stop Monitoring")
        self.status_label.configure(text="● Monitoring", foreground="green")
        logger.info(f"Monitoring started → {self.watch_folder.get()}")
        self._save_settings()

    def _stop_monitoring(self):
        if self._observer:
            self._observer.stop()
            self._observer.join(timeout=5)
            self._observer = None
        self._monitoring = False

        self.toggle_btn.configure(text="▶  Start Monitoring")
        self.status_label.configure(text="● Stopped", foreground="gray")
        logger.info("Monitoring stopped.")
        self._save_settings()

    def _save_settings(self):
        save_config({
            "watch_folder": self.watch_folder.get(),
            "output_folder": self.output_folder.get(),
            "printer": self.selected_printer.get(),
            "extensions": {ext: var.get() for ext, var in self.ext_vars.items()},
        })

    def _clear_log(self):
        self.log_widget.configure(state="normal")
        self.log_widget.delete("1.0", tk.END)
        self.log_widget.configure(state="disabled")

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
