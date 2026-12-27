# PrintWatcher v5 — Ultra-Small Windows Auto-Printer + Cloudflare R2 Sync Pipeline

An end-to-end, corporate-firewall-safe automatic printing system designed for strict Windows environments (**zero open ports, zero VPN/virtual network adapters, zero `%TEMP%` self-extracting binaries**).

- **`PrintWatcher.exe` (~94 KB standalone C# `.NET Framework 4.8` executable)** — ~370× smaller than the legacy ~35 MB Python/PyInstaller build, with zero external `.dll` files.
- **Closed-Loop Auto-Cleanup Pipeline**:
  1. **Mac / Personal Machine** syncs files via **Syncthing** to your **USARM Server** centralization folder (Syncthing never runs on the corporate PC).
  2. **USARM Daemon (`usarm-sync/`)** detects newly synced files (ignoring `.syncthing.*.tmp`, macOS `._*` / `.DS_Store`, and Office `~$` lock files) and uploads them to **Cloudflare R2 Free Tier**.
  3. **Cloudflare Worker + Durable Object (`cloudflare-worker/`)** notifies `PrintWatcher.exe` in real time over **standard outbound HTTPS/WSS port 443** (with automatic fallback to **HTTPS Long-Polling** if a corporate proxy strips WebSockets).
  4. **Company Windows PC (`PrintWatcher.exe`)** downloads the file, verifies its **SHA-256** checksum, prints it silently, archives the local copy into your `Printed` folder, and sends a **Print-Success ACK**.
  5. **Auto-Delete**: Upon receiving the Print-Success ACK, Cloudflare **immediately deletes the file from R2** (keeping R2 usage at ~0 GB) and notifies the **USARM server to auto-delete the file from the Syncthing folder** (which Syncthing propagates back to your Mac).

---

## Architecture

```
┌──────────────────┐   Syncthing    ┌──────────────────────┐   HTTPS POST (443)   ┌─────────────────────────────┐
│  Mac / Personal  │ ◄────────────► │     USARM Server     │ ───────────────────► │  Cloudflare Worker (Free)   │
│  ToPrint Folder  │  (auto-cleans  │ usarm_print_sync.py  │ ◄─────────────────── │  + R2 Free Tier + SQLite DO │
└──────────────────┘  after print!) └──────────────────────┘   Delete on PC ACK   └──────────────┬──────────────┘
                                                                                                 │
                                                                            Outbound WSS / HTTPS Long-Poll (443)
                                                                            (Zero inbound ports, Windows SChannel TLS)
                                                                                                 │
                                                                                                 ▼
                                                                                  ┌─────────────────────────────┐
                                                                                  │   Company Windows 10/11 PC  │
                                                                                  │   PrintWatcher.exe (~94 KB) │
                                                                                  │   1. Verify SHA-256         │
                                                                                  │   2. Silent Print           │
                                                                                  │   3. Move -> Printed Folder │
                                                                                  │   4. Send Print-Success ACK │
                                                                                  └─────────────────────────────┘
```

---

## Key Improvements Over Legacy v4 (`legacy/win_print_watch.py`)

| Area | Legacy v4 (Python + PyInstaller) | PrintWatcher v5 (C# `.NET Framework 4.8`) |
|---|---|---|
| **Executable Size** | ~35 MB (`--onefile` bundle) | **~94 KB** single `.exe` (zero extra DLLs) |
| **EDR / Antivirus Profile** | Unpacks `.dll`/`.pyd` to `%TEMP%\_MEI*` on launch | Pure managed `.NET 4.8` PE — zero `%TEMP%` extraction |
| **PDF Printing (`.pdf`)** | Required Adobe Reader installed; left background window & file locks | **Built-in Windows 10/11 `Windows.Data.Pdf` engine** (no Adobe needed, 100% silent, zero file locks) + Sumatra/Adobe fallback |
| **Images & Text (`.png/.jpg/.txt`)** | `ShellExecute` often failed or hung in Windows 11 Photos | **100% Native GDI `PrintDocument`** (silent, auto portrait/landscape, CJK font support) |
| **Excel COM (`.xlsx`)** | `app.ActivePrinter = name` failed without `on NeXX:` port suffix | Resolves `Printer on NeXX:` port from Registry & passes to `PrintOut` |
| **Word & PowerPoint COM** | Mutated Windows OS default printer; PowerPoint quit during async spool | `WordBasic.FilePrintSetup(DoNotSetAsSysDefault=1)` + synchronous `PrintInBackground=0` |
| **Corporate Proxy / SSL** | Bundled OpenSSL often fails corporate TLS inspection | Native Windows SChannel + System Proxy + automatic WSS → HTTPS Long-Poll fallback |

---

## Step 1: Deploy Cloudflare Worker + R2 (100% Free Tier)

### One-Command Auto-Deploy (Recommended — run on your Mac or USARM server)
```bash
./cloudflare-worker/deploy.sh
```
This script automatically logs you into Cloudflare, creates the `win-auto-printer` R2 bucket, generates a 64-character secret `API_TOKEN`, deploys the Worker, verifies `/api/health`, and prints the exact command to paste on your USARM server!

<details>
<summary>Manual Wrangler steps (if you prefer step-by-step)</summary>

1. Install dependencies and log in:
   ```bash
   cd cloudflare-worker
   npm install
   npx wrangler login
   ```
2. Create the free R2 bucket (10 GB/month free; files are deleted right after printing so storage stays near 0 bytes):
   ```bash
   npx wrangler r2 bucket create win-auto-printer
   ```
3. Generate a strong secret token and store it in Cloudflare:
   ```bash
   openssl rand -hex 32
   npx wrangler secret put API_TOKEN
   ```
4. Deploy the Worker:
   ```bash
   npx wrangler deploy
   ```
</details>

> **Corporate Tip:** If your company web filter blocks `*.workers.dev` subdomains, attach a normal custom domain on your Cloudflare account (Workers → Settings → Domains & Routes) and use `https://print.yourdomain.com` as the Worker URL.

---

## Step 2: Set Up USARM Server (Syncthing Folder → Cloudflare R2)

`usarm_print_sync.py` uses **only the Python 3 standard library** (zero `pip install` needed) and runs on any Linux ARM64 or x86_64 server.

### One-Command USARM Installer (Recommended)
1. Sync a folder (e.g. `~/syncthing/to-print`) between your Mac (and any other personal devices) and your USARM server using Syncthing.
2. On your USARM server, clone the repo and run the installer (using the `Worker URL` and `API Token` printed by Step 1):
   ```bash
   git clone https://github.com/lolxox-ai/win-auto-printer.git
   cd win-auto-printer
   sudo ./usarm-sync/install_usarm.sh \
     --watch-dir "/home/<your-user>/syncthing/to-print" \
     --worker-url "https://win-auto-printer-sync.<your-subdomain>.workers.dev" \
     --api-token "<YOUR_API_TOKEN>"
   ```
   The installer tests `/api/health`, writes `/etc/usarm-print-sync/config.json` (`chmod 600`), configures `systemd` under your Linux user, and starts `usarm-print-sync.service` 24/7!

**What happens on failure or cancellation?**
- **Print succeeds on PC:** File is deleted from Cloudflare R2 **and** deleted from the USARM Syncthing folder (so your Mac's `to-print` folder empties automatically!).
- **Print fails on PC:** File is deleted from Cloudflare R2, moved to `Printed\print_errors\` on the PC, and moved to `to-print/print_failed/` on USARM/Mac so you immediately see which file had an issue.
- **Deleted on Mac before PC prints:** USARM automatically cancels and deletes the pending job from Cloudflare R2.

---

## Step 3: Get & Run `PrintWatcher.exe` on Windows

### Option A — Download from GitHub Actions
1. Push to `main` (or trigger **Actions → Build PrintWatcher.exe → Run workflow** on GitHub).
2. Download the **`PrintWatcher-exe`** artifact and unzip `PrintWatcher.exe` (~94 KB).

### Option B — Build Locally
```powershell
dotnet build PrintWatcher/PrintWatcher.csproj -c Release -o dist
```

### Configuring `PrintWatcher.exe` on the Windows PC
1. Double-click `PrintWatcher.exe` (no installation or admin rights needed).
2. **Watch folder:** Select a local staging folder (e.g. `C:\AutoPrint\inbox`). You can also drop local files here directly at any time.
3. **Printed folder:** Select where printed files are archived (e.g. `C:\AutoPrint\printed`).
4. **Printer & Extensions:** Select your Windows printer and enabled file types.
5. **Cloudflare R2 Sync:**
   - Check **Enable Cloudflare R2 auto-download & post-print cloud delete**.
   - Paste your **Worker URL** and **API Token**, then click **Test** to verify connectivity.
6. *(Optional)* Check **Auto-start on launch** and **Minimize to tray on close** for unattended background operation.
7. Click **▶ Start Monitoring**.

---

## Project Structure

```
win-auto-printer/
├── PrintWatcher/               # C# (.NET Framework 4.8) ~94 KB standalone Windows app
│   ├── PrintWatcher.csproj
│   ├── Program.cs
│   ├── MainForm.cs
│   ├── AppConfig.cs
│   ├── PrintEngine.cs          # Native WinRT PDF, GDI Image/Text, fixed Word/Excel/PPT COM
│   ├── FolderWatcherService.cs # Sequential FIFO queue, file-ready & placeholder checks
│   └── CloudflareReceiver.cs   # Outbound WSS + HTTPS Long-Poll fallback + SHA-256 + ACK
├── cloudflare-worker/          # Cloudflare Worker + R2 + SQLite Durable Object (Free Tier)
│   ├── wrangler.toml
│   ├── package.json
│   └── src/index.js
├── usarm-sync/                 # Zero-dependency Python 3 daemon for USARM Linux server
│   ├── usarm_print_sync.py
│   ├── config.example.json
│   └── usarm-print-sync.service
├── tests/
│   └── test_pipeline.py        # End-to-end automated pipeline tests
├── legacy/                     # Original Python v4 app kept for reference
└── .github/workflows/build.yml # Builds PrintWatcher.exe & runs tests on GitHub Actions
```
