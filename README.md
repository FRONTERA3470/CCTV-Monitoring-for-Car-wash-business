# CarWash Monitor — Universal CCTV Vehicle & Standing-Time Tracker

A self-contained **Windows desktop app** (with installer) that monitors **1 to 8 CCTV, DVR/NVR, IP, USB webcam, or local video feeds** simultaneously, detects vehicles inside each wash bay, captures a **full-frame & cropped photo**, records exact **standing duration (entry time, exit time, dwell time)**, and runs on a **configurable daily schedule** (`08:00` to `22:00` by default).

## Quick Start

1. Run **`CarWashMonitor-Setup.exe`** to install on Windows 10/11 (64-bit).
   - No admin rights, Python, Node, or .NET install required.
   - Opens as a native desktop window (no browser tab or console window).
   - Closing the window minimizes it to the **system tray** so scheduled monitoring keeps running in the background.
   - Also accessible from phones/tablets on the same Wi-Fi using the LAN URL shown above the live camera feeds (e.g., `http://<your-pc-ip>:5050`).
2. On first launch, **Bay 1** and **Bay 2** start in **Demo Mode** so you can verify detection, photos, standing-time logs, and CSV export immediately before connecting your own cameras.

## Connecting Your Cameras / DVR

1. Click **Find Wi-Fi Cameras** in the top bar → **Start Scan**.
   - Automatically scans your local network for common CCTV ports (`554`, `8554`, TVT `6036`, Hikvision `8000`, Dahua/CP Plus `37777`, ONVIF `8899`).
2. Click **Use for Bay 1 / Bay 2** (or any added camera).
3. In **Settings**, use the **Quick RTSP Builder** (or paste your stream URL / local video path / webcam index), enter your camera username and password, choose **Video Fit** (*Fit* or *Stretch 16:9* for anamorphic DVRs), and click **Save & Apply**.
4. You can add or remove cameras anytime in **Settings** (`+ Add Camera`, up to 8 feeds).

### Common RTSP URL Formats
| Brand | Main Stream RTSP URL |
|---|---|
| **TVT / Secureye / Provision DVR** | `rtsp://USER:PASSWORD@192.168.1.100:554/chID=1&streamType=main` *(or `streamType=sub`)* |
| **CP Plus / Dahua** | `rtsp://USER:PASSWORD@192.168.1.100:554/cam/realmonitor?channel=1&subtype=0` |
| **Hikvision / EZVIZ** | `rtsp://USER:PASSWORD@192.168.1.100:554/Streaming/Channels/101` |
| **TP-Link Tapo** | `rtsp://USER:PASSWORD@192.168.1.100:554/stream1` |
| **Reolink** | `rtsp://USER:PASSWORD@192.168.1.100:554/h264Preview_01_main` |
| **Uniview / Generic** | `rtsp://USER:PASSWORD@192.168.1.100:554/unicast/c1/s0/live` |

> Tip: URL-encode special characters in passwords (e.g., `@` → `%40`). The **Quick RTSP Builder** handles this automatically.

## Wash Bay Zone (Ignore Passing Traffic)

Click **Bay Zone** under any camera feed and drag a box over the wash/parking area. Only vehicles standing inside that zone will be counted and photographed.

## Daily Schedule

- Configured under **Settings → Active Capture Schedule** (`08:00` to `22:00`, Mon–Sun by default).
- Outside scheduled hours, the app enters **Standby**, cleanly closes any open wash visit, and shows the countdown to the next active window.
- Use **Force Capture** in the top bar anytime to capture outside scheduled hours.

## AI Vehicle Detection

- Bundled with **`yolov8n.onnx`** (deep-learning detection for cars, motorcycles, buses, and trucks — ignores people walking around washing a vehicle).
- Automatic fallback to **OpenCV MOG2** motion detection if no ONNX model is present.
- Upload a custom `.onnx` model anytime via **Settings → Upload yolov8n.onnx**.

## Privacy & Saved Data

All processing happens **100% locally** on your PC — no cloud accounts or external telemetry:
- **Installed app data:** `%LOCALAPPDATA%\CarWashMonitor\` (`data/config.json`, `data/carwash.db`, `captures/YYYY-MM-DD/`, `models/`)
- **Portable mode:** stored next to `CarWashMonitor.exe`
- **CSV Export:** Click **Export CSV** on the dashboard for Excel-ready daily reports.
