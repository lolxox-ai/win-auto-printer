# PrintWatcher

A Windows desktop application that monitors a folder and automatically prints new files, then moves them to an output folder.

## Features

- Watches a folder for new files in real time
- Filters by file extension: `.pdf`, `.docx`, `.pptx`, `.png`, `.jpg`, `.jpeg`, `.xlsx`, `.txt`
- Sends files to any installed Windows printer via the system's default print handler
- Moves successfully printed files to a configurable output folder
- Remembers your settings between sessions
- Single `.exe` file — no installation required

---

## Getting the .exe (GitHub Actions build)

Since the app uses Windows-only libraries (`pywin32`), the `.exe` is built automatically on a Windows GitHub Actions runner.

### Steps

1. **Create a new GitHub repository** (public or private).

2. **Push this folder to it:**

   ```bash
   git init
   git add .
   git commit -m "Initial commit"
   git remote add origin https://github.com/<your-username>/<your-repo>.git
   git push -u origin main
   ```

3. **GitHub Actions will trigger automatically** on the push to `main`.  
   You can also trigger it manually:
   - Go to your repo on GitHub
   - Click **Actions** → **Build PrintWatcher.exe** → **Run workflow**

4. **Download the `.exe`:**
   - Click the completed workflow run
   - Scroll to **Artifacts** at the bottom
   - Download **PrintWatcher-exe**
   - Unzip — you'll find `PrintWatcher.exe` inside

> The artifact is retained for **30 days**. Re-run the workflow any time to get a fresh build.

---

## Usage (on Windows)

1. Double-click `PrintWatcher.exe` — no installation needed.
2. **Watch folder:** Select the folder to monitor for new files.
3. **Output folder:** Select where printed files will be moved.
4. **Printer:** Choose from the dropdown (all installed printers are listed). Click **Refresh** if you added a printer after opening the app.
5. **Extensions:** Check which file types should be auto-printed.
6. Click **▶ Start Monitoring** — the status indicator turns green.
7. Drop any matching file into the watch folder — it will be printed and moved automatically.
8. Click **■ Stop Monitoring** to pause.

### Notes

- A `config.json` file is saved next to the `.exe` to remember your settings.
- If printing fails, the file is left in the watch folder and the error is logged.
- The app waits for each file to finish writing before printing (checks that the file size is stable).
- Files with duplicate names in the output folder are renamed with a counter suffix (e.g. `report_1.pdf`).

---

## Building manually (on Windows)

If you prefer to build locally on a Windows machine:

```powershell
pip install -r requirements.txt
pyinstaller --onefile --noconsole --windowed --name PrintWatcher --hidden-import win32timezone win_print_watch.py
```

The output will be at `dist\PrintWatcher.exe`.

---

## Project Structure

```
win-print-watch/
├── win_print_watch.py          # Full application source
├── requirements.txt            # Python dependencies
├── README.md
└── .github/
    └── workflows/
        └── build.yml           # GitHub Actions build workflow
```

---

## Dependencies

| Package | Purpose |
|---|---|
| `watchdog` | Cross-platform filesystem event monitoring |
| `pywin32` | Windows printer enumeration and `ShellExecute` printing |
| `pyinstaller` | Packages everything into a single `.exe` |
