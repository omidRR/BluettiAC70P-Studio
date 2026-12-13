# BLUETTI AC70P Studio — Windows Web & Native Android Suite

> Monorepo containing both **BLUETTI AC70P Studio (Windows Desktop + Responsive Web Dashboard)** and **BLUETTI AC70P Studio Android (`com.voltedge.bluetti.ac70p`)**, built cleanly in pure **C# / .NET 10** with direct BLE ECDH V2 encryption, Modbus RTU register decoding, SQLite historical telemetry, and zero external cloud dependencies.

[English Documentation](#english) · [Screenshots](#screenshots) · [مستندات فارسی](#persian)

---

<a id="screenshots"></a>

## Screenshots · تصاویر محیط برنامه

### Windows Desktop Dashboard (`>= 768px`, Dark Mode)

| Live Energy Flow, SoC & 10-Cell Monitor | Controls, Hidden Settings & SoC Protection |
| :---: | :---: |
| <img src="docs/screenshots/desktop-overview-dark.png" width="480" alt="Desktop Overview Dark" /> | <img src="docs/screenshots/desktop-controls-dark.png" width="480" alt="Desktop Controls & SoC Protection Dark" /> |
| **Dual-Axis Telemetry Charts & Instant Power Mix** | **Hardware Architecture, BLE Log & System Specs** |
| <img src="docs/screenshots/desktop-charts-dark.png" width="480" alt="Desktop Charts Dark" /> | <img src="docs/screenshots/desktop-specs-dark.png" width="480" alt="Desktop System Specs & BLE Log Dark" /> |

### Mobile Responsive Dev Mode (`< 768px`) & Native Android App (Dark Mode)

| Device Home & AC70P Flow | Energy & Voltage Charts | Controls & SoC Protection | 10-Cell Diagnostics & Specs |
| :---: | :---: | :---: | :---: |
| <img src="docs/screenshots/mobile-home-dark.png" width="210" alt="Mobile Dark Home" /> | <img src="docs/screenshots/mobile-charts-dark.png" width="210" alt="Mobile Dark Charts" /> | <img src="docs/screenshots/mobile-settings-dark.png" width="210" alt="Mobile Dark Settings" /> | <img src="docs/screenshots/mobile-system-dark.png" width="210" alt="Mobile Dark System & Cells" /> |

---

<a id="english"></a>

## Overview (English)

**BLUETTI AC70P Studio** connects directly to the **BLUETTI AC70P (1000W / 864Wh LiFePO4)** over Bluetooth Low Energy (BLE) — replicating and extending the official mobile app workflow on both **Windows (`net10.0-windows10.0.19041.0`)** and **Android (`net10.0-android`)**.

Both platforms share core telemetry models, device auto-detection, Modbus codec, and BLUETTI V2 cryptography from a single C# source base.

### Repository Structure

```text
.
├── BluettiAC70P/                     # Windows BLE service + ASP.NET Minimal API + Web UI
│   ├── BluettiAC70P.csproj
│   ├── Program.cs                    # Kestrel localhost server & REST endpoints
│   ├── Start-BluettiAC70P.cmd        # Quick-launch script (--port 18950)
│   ├── Models/
│   │   ├── Ac70pModels.cs            # Shared telemetry, controls & register DTOs
│   │   └── DeviceCatalog.cs          # Auto capacity resolver (e.g. AC70P -> 864Wh)
│   ├── Bluetooth/
│   │   ├── Ac70pBleClient.cs         # WinRT BLE GATT + scan + poll/write loop
│   │   ├── BluettiCrypto.cs          # V2 ** handshake (MD5 IV, ECDSA, ECDH P-256, AES)
│   │   └── ModbusCodec.cs            # Modbus RTU (0x03 Read, 0x06 Write + CRC16)
│   ├── Services/
│   │   └── StationMonitorService.cs  # Background poll daemon, auto-reconnect, event log
│   ├── Storage/
│   │   └── TelemetryStore.cs         # SQLite telemetry history + JSON config
│   └── wwwroot/
│       ├── index.html                # Adaptive viewport router (<768px -> mobile.html, >=768px -> desktop.html)
│       ├── desktop.html              # Full multi-section PC Studio layout
│       ├── mobile.html               # Anker-inspired mobile web shell (matches Android UI)
│       ├── img/ac70p.png             # Transparent studio cutout of BLUETTI AC70P EU
│       ├── fonts/Vazirmatn.woff2
│       └── lib/                      # Local Tailwind Play & Chart.js UMD assets (offline)
│
└── BluettiAC70P-Android/             # Native Android Studio APK (.NET 10 for android-arm64)
    ├── BluettiAC70P.Android.csproj   # Links shared Models/ & Crypto/Codec from ../BluettiAC70P/
    ├── AndroidManifest.xml           # Android 8+ & Android 12+ BLE scan/connect permissions
    ├── MainActivity.cs               # Edge-to-edge WebView + WindowInsets + JS bridge
    ├── Bluetooth/
    │   └── AndroidBleClient.cs       # Native Android BluetoothGatt + cold-133 quick retry
    ├── Services/
    │   └── AndroidStationManager.cs  # Native poll loop & offline fetch router (/api/*)
    ├── Storage/
    │   └── AndroidTelemetryStore.cs  # Android SQLiteOpenHelper storage
    └── Assets/web/
        └── index.html                # Anker-inspired 4-tab Android WebView UI (Dark & Light modes)
```

### Key Features

- **Direct Local BLE + BLUETTI V2 Encryption:**
  - Implements BLUETTI IoT V2 encrypted key exchange (`BluettiCrypto`): MD5 seed IV derivation, static AES-128-CBC phase, ECDSA P-256 mutual verification, ephemeral ECDH P-256 session key negotiation, and AES-256-CBC encrypted Modbus RTU frames.
  - Native Windows `Windows.Devices.Bluetooth` (`Ac70pBleClient`) and native Android `BluetoothGatt` (`AndroidBleClient`, including MTU negotiation & single cold-connect `GattStatus 133` automatic retry).
- **Rich Telemetry & Cell Diagnostics:**
  - Real-time SoC (`%`), auto-resolved battery capacity (`864 Wh`), Remaining / Used `Wh`, Charge/Discharge ETA, net flow (`W`), inverter load (`%`), AC/PV input (`W`, `V`, `A`, `Hz`), AC/DC outputs, pack voltage & current, BMS **SoH (`%`)**, **Cycle Count + equivalent cycles**, dual NTC temperatures (`°C`), BMS fault bits, and **all 10 individual LiFePO4 cell voltages + mV delta**.
- **Full Station Controls & Hidden Registers:**
  - AC & DC output master switches (`#2011`, `#2012`), Charging Mode (`Standard`, `Silent`, `Turbo`), **Power Lifting (2000W)**, AC/DC ECO switches & timeout hours, LCD screen sleep timer, **SoC Protection Floor/Ceiling (`#2022`, `#2023`)** with Factory Reset, Grid Enhancement (`#2225`), Generator Mode (`#2246`), live register scanner & raw Modbus register writer.
- **Adaptive Web & Native Android UI:**
  - **PC View (`>= 768px`):** Wide multi-card Glass Dashboard (`desktop.html`) with SVG SoC ring, 3-column live power flow, dual synchronized Chart.js analytics (`1h`, `4h`, `24h`, `7d`), and hardware/register workbench.
  - **Mobile Web (`< 768px`) & Native APK:** Anker Power / SOLIX–inspired 4-tab shell (**Device**, **Charts**, **Settings**, **System**) with genuine BLUETTI AC70P product cutout, animated SVG flow conduits, and full Dark & Light (`وایت‌مود`) theme sync.
  - **Instant Bilingual Switcher (`FA RTL / EN LTR`):** Live language toggle across both Windows Web & Android that flips page directionality (`rtl` <-> `ltr`), SVG energy conduits, toggle switches, typography (`Vazirmatn` / `Inter`), dual-axis Chart.js scales, register inspector rows, event stream, and help modals.
  - Works **100% offline** (bundled `Vazirmatn.woff2`, `tailwind.js`, `chart.umd.min.js`).

### Local REST Endpoints (Windows Server)

The Windows backend binds `http://127.0.0.1:18950` (configurable with `--port`) and the Android JS bridge mirrors the exact same `/api/*` contract offline inside WebView:

| Method | Endpoint | Description |
| :--- | :--- | :--- |
| `GET` | `/api/health` | Service health check |
| `GET` | `/api/now` | Latest telemetry, config, scan flag, failure counter, recent events |
| `GET` | `/api/history?hours=24` | Downsampled SQLite telemetry history + summary stats (`1`–`720` hours) |
| `POST` | `/api/ble/scan` | BLE scan for nearby BLUETTI devices |
| `POST` | `/api/ble/auto-connect` | Scan and connect automatically to detected BLUETTI station |
| `POST` | `/api/ble/connect` | Connect to a specific MAC address (`{ macAddress, deviceName }`) |
| `POST` | `/api/ble/disconnect` | Disconnect active BLE session |
| `POST` | `/api/control` | Write control command (`{ control, value }`) |
| `GET` | `/api/ble/probe` | Probe extended/hidden Modbus registers |
| `POST` | `/api/register` | Write raw holding register (`{ address, value }`) |
| `POST` | `/api/settings` | Update poll interval (`pollIntervalSeconds`) |

### Prerequisites & Build Instructions

- **.NET 10 SDK** (`10.0+`)
- For Android APK builds: `.NET android` workload (`dotnet workload install android`) + Android SDK (`API 35+` / min `API 26`) + JDK 21.

#### Build & Run Windows Standalone Single-File Studio (`win-x64`)
All `wwwroot` web assets are embedded inside the assembly (`EmbeddedWwwrootFileProvider`), and launching the executable automatically opens `http://127.0.0.1:18950/` in the default browser (pass `--no-browser` to run headless):

```powershell
dotnet publish BluettiAC70P\BluettiAC70P.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o BluettiAC70P\publish-single
.\BluettiAC70P\publish-single\BluettiAC70P.exe
```

#### Build Android APK (`arm64`)
> Ensure both folders remain siblings in this repository so `BluettiAC70P.Android.csproj` resolves linked files cleanly from `..\BluettiAC70P\`.

```powershell
dotnet publish BluettiAC70P-Android\BluettiAC70P.Android.csproj -c Release -r android-arm64
# Signed APK output:
# BluettiAC70P-Android\bin\Release\net10.0-android\android-arm64\publish\com.voltedge.bluetti.ac70p-Signed.apk
adb install -r path\to\com.voltedge.bluetti.ac70p-Signed.apk
```

---

<a id="persian"></a>

## مستندات فارسی (Persian)

مجموعه **BLUETTI AC70P Studio** شامل دو نرم‌افزار بومی **ویندوز/وب** و **اندروید (`com.voltedge.bluetti.ac70p`)** است که به زبان **C# (.NET 10)** نوشته شده‌اند و بدون نیاز به سرور ابری یا اینترنت، به‌صورت مستقیم از طریق بلوتوث رمزنگاری‌شده به پاوراستیشن **BLUETTI AC70P** متصل می‌شوند.

### قابلیت‌های کلیدی
- **اتصال مستقیم و رمزنگاری‌شده بلوتوث (ECDH / AES / Modbus RTU):** پشتیبانی کامل از پروتکل V2 بلوتی، اسکن خودکار و اتصال هوشمند با تلاش مجدد خودکار در اندروید و ویندوز.
- **نمایش کامل مشخصات و سنسورهای واقعی پاوراستیشن:**
  - درصد شارژ (SoC)، ظرفیت خودکار (`864Wh`)، انرژی باقیمانده/مصرف‌شده، تخمین زمان پر شدن یا تخلیه و توان خالص.
  - ولتاژ، جریان، توان و فرکانس ورودی برق شهر (AC)، ورودی خورشیدی/فندکی (PV/DC)، خروجی اینورتر AC و خروجی USB/DC.
  - سلامت باتری (**SoH**)، تعداد **سایکل + سایکل معادل**، دمای دو سنسور داخلی (**NTC1 / NTC2**)، وضعیت خطاهای BMS و **ولتاژ دقیق تک‌تک ۱۰ سلول LiFePO4 به همراه اختلاف میلی‌ولتی (Delta)**.
- **کنترل کامل و تنظیمات مخفی:**
  - کلیدهای خروجی AC و DC، تغییر سرعت شارژ (**استاندارد / بی‌صدا / توربو**)، **Power Lifting (۲۰۰۰ وات)**، تنظیمات **AC/DC ECO**، تایمر صفحه نمایش LCD، **محدوده حفاظت شارژ و دشارژ باتری (SoC Min/Max)** همراه با دکمه بازگشت به پیش‌فرض کارخانه، حالت تقویت شبکه، حالت ژنراتور و خواندن/نوشتن مستقیم رجیسترهای Modbus.
- **دو رابط کاربری مجزا و هماهنگ:**
  - **نسخه پیسی و مرورگر (`>= 768px`):** داشبورد کامل چندبخشی با گیج دایره‌ای SoC، دیاگرام جریان توان، نمودارهای ۱ ساعت / ۴ ساعت / ۲۴ ساعت / ۷ روز و جدول رجیسترهای مخفی.
  - **نسخه ریسپانسیو موبایل (`< 768px`) و اپلیکیشن اندروید:** طراحی اختصاصی ۴ تبه (**دستگاه**، **نمودارها**، **تنظیمات**، **سیستم**) با الهام از اپ **Anker Power**، تصویر اصلی برش‌خورده **BLUETTI AC70P**، وایت‌مود و دارک‌مود کامل (همگام با نوار وضعیت اندروید) و کارکرد ۱۰۰٪ آفلاین با فونت **وزیرمتن**.
  - **انتخابگر زنده زبان (`FA / EN`) با چیدمان راست‌چین و چپ‌چین حرفه‌ای:** تغییر آنی زبان در هر دو نسخه ویندوز و اندروید همراه با چرخش خودکار خطوط جریان انرژی (SVG)، جهت سوییچ‌ها، محورها و راهنمای نمودارها، ترجمه جدول رجیسترها، رویدادهای بلوتوث و راهنماها.

### نکته مهم درباره بلوتوث AC70P
> [!NOTE]
> پاوراستیشن **BLUETTI AC70P** هم‌زمان فقط **یک اتصال بلوتوث فعال** را می‌پذیرد. بنابراین هنگام استفاده از نسخه ویندوز، باید اتصال اپ گوشی (یا اپ رسمی بلوتی) قطع باشد و برعکس.

### دریافت نسخه‌های آماده (ویندوز و اندروید)
فایل‌های کامپایل‌شده آماده اجرا بدون نیاز به پیش‌نیاز در بخش **Releases** همین مخزن قرار دارند:
- **نسخه ویندوز (تک‌فایل اجرایی بدون نیاز به پیش‌نیاز):** `BLUETTI-AC70P-Studio-v1.0-win-x64.exe` *(بلافاصله پس از اجرا، مرورگر را به‌صورت خودکار باز می‌کند)*
- **نسخه اندروید:** `BLUETTI-AC70P-Studio-v1.0-arm64.apk`
