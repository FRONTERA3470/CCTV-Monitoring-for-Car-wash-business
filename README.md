# CarWash Monitor — Universal CCTV Vehicle & Standing-Time Tracker (`v1.1.0`)

A self-contained **Windows 10/11 (64-bit) desktop app** (with installer) that monitors **1 to 8 CCTV, DVR/NVR, IP, USB webcam, or local video feeds** simultaneously, detects vehicles inside each wash bay, **captures & reads vehicle number plates offline (ANPR / OCR)**, saves **full-frame, vehicle crop, and plate crop photos**, records exact **standing duration (entry time, exit time, dwell time)**, and runs on a **configurable daily schedule** (`08:00` to `22:00` by default).

## Download (`v1.1.0`)

- Grab **`CarWashMonitor-Setup.exe`** from the **[Releases page](https://github.com/FRONTERA3470/CCTV-Monitoring-for-Car-wash-business/releases/latest)**.
- No admin rights, Python, Tesseract, Node, or .NET install required.
- Bundles the .NET 8 desktop runtime, OpenCV, FFmpeg, ONNX Runtime, SQLite, **`yolov8n.onnx`**, and **`plate_detector.onnx`**.
- Opens as a native desktop window (starts maximized, no browser tab or console window).
- Closing the window minimizes it to the **system tray** so scheduled monitoring keeps running in the background.
- Also accessible from phones/tablets on the same Wi-Fi via the LAN URL shown above the live camera feeds (e.g., `http://<your-pc-ip>:5050`).

## Key Features

### Automatic Number Plate Capture & Offline OCR (`v1.1.0`)
- Detects license plates on each captured vehicle snapshot using **`plate_detector.onnx`** (with an automatic **OpenCV rectangular contour fallback**).
- Runs **strictly on capture / photo upgrade** — zero continuous CPU overhead during live monitoring.
- Crops and saves **`*_plate.jpg`** right beside `*_full.jpg` and `*_crop.jpg`.
- Reads characters **100% offline** using **Windows built-in OCR** (`Windows.Media.Ocr`) with 3 enhanced passes (CLAHE sharpened, Otsu binary, and inverted Otsu for dark/yellow plates).
- Supports **Indian standard plates** (`XX 00 XX 0000`), **Bharat Series** (`22 BH 1234 AA`), **2-line motorcycle/car plates**, generic alphanumeric plates, and positional OCR typo correction (`O↔0`, `I↔1`, `S↔5`, `B↔8`).
- Shows the **plate crop photo + bold plate badge** right beside each vehicle photo in the log table, plus a **3-panel Photo Lightbox** (*Full Camera Frame* | *Cropped Vehicle* | *Number Plate Crop*) with **manual edit**, **Save Plate**, and **Re-read Plate** buttons.
- Search logs directly by plate number; CSV exports include **Number Plate**, **Plate Confidence**, and **Plate Photo** columns.
- Toggle on/off or upload a custom `plate_detector.onnx` in **Settings**.

### Universal Multi-Camera Monitoring (`1–8` Feeds)
- Starts cleanly in **Demo Mode** (`Bay 1` and `Bay 2`) so you can verify detection, photos, standing timers, and CSV export immediately before connecting real cameras.
- **Find Wi-Fi Cameras** scanner auto-detects common CCTV/DVR/NVR ports (`554`, `8554`, TVT `6036`, Hikvision `8000`, Dahua/CP Plus `37777`, ONVIF `8899`).
- Add or remove cameras anytime in **Settings** (`+ Add Camera`, up to 8 feeds).
- Per-camera **Video Fit** option (*Fit (Original Aspect)* or *Stretch 16:9 (No Side Bars)* for anamorphic DVRs).
- **Wash Bay Zone (ROI)** editor — drag a box around each bay so passing street traffic isn't counted.

### Smart Scheduling, Dwell Tracking & Reliability
- Configurable daily schedule (`08:00`–`22:00`, Mon–Sun by default; setting `start == end` runs a **24-hour active window**; overnight windows supported).
- **Force Capture** override button in the top bar for testing or after-hours washes.
- Non-blocking AI inference (`Monitor.TryEnter`) prevents multi-camera pileups and keeps previews responsive on 4-core PCs.
- Saving **Schedule**, **Force Capture**, **Bay Zone**, **Video Fit**, or detection settings **never restarts live RTSP streams** or resets active vehicle standing timers.
- Monotonic detection ticks (immune to NTP clock jumps), SQLite WAL + `busy_timeout`, strict `camera.id` and date validation, CSV formula-injection neutralization, and automatic schema migration for older `carwash.db` files.

## Common RTSP URL Formats
| Brand | Main Stream RTSP URL |
|---|---|
| **TVT / Secureye / Provision DVR** | `rtsp://USER:PASSWORD@192.168.1.100:554/chID=1&streamType=main` *(or `streamType=sub`)* |
| **CP Plus / Dahua** | `rtsp://USER:PASSWORD@192.168.1.100:554/cam/realmonitor?channel=1&subtype=0` |
| **Hikvision / EZVIZ** | `rtsp://USER:PASSWORD@192.168.1.100:554/Streaming/Channels/101` |
| **TP-Link Tapo** | `rtsp://USER:PASSWORD@192.168.1.100:554/stream1` |
| **Reolink** | `rtsp://USER:PASSWORD@192.168.1.100:554/h264Preview_01_main` |
| **Uniview / Generic** | `rtsp://USER:PASSWORD@192.168.1.100:554/unicast/c1/s0/live` |

> Tip: URL-encode special characters in passwords (e.g., `@` → `%40`). The built-in **Quick RTSP Builder** does this automatically.

## Build from Source
Requirements: **.NET 8 SDK** (Windows 10/11) and optionally **Inno Setup 6** to compile the installer (`installer/CarWashMonitor.iss`).

```powershell
# Run in Release mode
dotnet run -c Release

# Publish self-contained desktop bundle
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o installer\app
```

> Note: ONNX model weights (`yolov8n.onnx` and `plate_detector.onnx`) are excluded from git history via `.gitignore` and bundled directly inside the Release installer.

## Privacy & Data Storage
All processing runs **100% locally** on your PC — no cloud accounts or telemetry:
- **Installed app data:** `%LOCALAPPDATA%\CarWashMonitor\` (`data/config.json`, `data/carwash.db`, `captures/YYYY-MM-DD/`, `models/`)
- **Portable mode:** stored next to `CarWashMonitor.exe`
- **CSV Export:** Click **Export CSV** on the dashboard for Excel-ready daily reports.

## Changelog
- **`v1.1.0`** — Added offline Number Plate Capture & OCR (ANPR), 3-panel Photo Lightbox with manual edit & Re-read Plate, plate search & CSV columns, automatic DB migration, and 8 stress-test/reliability fixes.
- **`v1.0.0`** — Initial universal Windows desktop app & installer release (1–8 cameras, YOLOv8n vehicle detection, Wash Bay ROI editor, daily schedule, Demo Mode).
