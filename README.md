<p align="center">
  <img width="128" height="128" alt="TaskbarQuota" src="src/taskbarquota.png" />
</p>

<h1 align="center">TaskbarQuota</h1>

<p align="center">
  Live AI usage, cost, and agent activity in the Windows taskbar.
</p>

<p align="center">
  <a href="https://apps.microsoft.com/detail/9n3kl49vfpvn?hl=en-US&amp;gl=US&amp;mode=direct">
    <img src="https://get.microsoft.com/images/en-us%20dark.svg" width="200" alt="Get TaskbarQuota from Microsoft Store" />
  </a>
  <a href="https://github.com/zioder/TaskbarQuota/releases/latest">
    <img src="https://img.shields.io/badge/Download%20from-GitHub-24292f?logo=github&amp;logoColor=white&amp;labelColor=57606a" height="32" alt="Download from GitHub Releases" />
  </a>
  <a href="https://github.com/zioder/TaskbarQuota/stargazers">
    <img src="https://img.shields.io/github/stars/zioder/TaskbarQuota?style=for-the-badge&amp;logo=github&amp;label=Stars&amp;color=eab308&amp;labelColor=24292f" height="32" alt="GitHub Stars" />
  </a>
</p>

https://github.com/user-attachments/assets/c339b79f-f3c6-4344-a6e6-bd6d60f75da2

TaskbarQuota is a native Windows app for people who use several AI coding tools. It detects the provider in your focused app or terminal, then keeps the relevant quota visible beside the system tray. Open the dashboard for usage history, model-level costs, and a live view of local coding agents.

Everything runs on your PC. TaskbarQuota has no account system, cloud backend, or telemetry.

## Install

TaskbarQuota supports Windows 10 version 2004 (build 19041) and newer. Windows 11 is recommended.

- Install the signed build from the [Microsoft Store](https://apps.microsoft.com/detail/9n3kl49vfpvn?hl=en-US&gl=US&mode=direct), or via `winget`:
  ```powershell
  winget install 9N3KL49VFPVN
  ```
- Or download the latest `x64` or `arm64` installer from [GitHub Releases](https://github.com/zioder/TaskbarQuota/releases/latest).

GitHub installers are currently unsigned, so Windows SmartScreen may ask for confirmation. Choose **More info**, then **Run anyway**.

## What it does

### Usage in the taskbar

TaskbarQuota places a compact, draggable widget next to the notification area. It shows quota windows, percentages, reset times, credits, or balances depending on the provider.

The widget can:

- follow the active tool automatically;
- keep providers pinned as taskbar space allows;
- appear on each taskbar in a multi-monitor setup, including native upright layouts and directional flyouts for left and right vertical taskbars;
- run as a floating always-on-top window instead;
- show bars, percentages, or both, as used or remaining.

Click the widget for a quick flyout. Open the main window to see every provider and change settings.

In **Settings > Taskbar display order**, drag widget-enabled providers into their preferred left-to-right order, or use **Move up** and **Move down**. The order is saved across restarts and stays fixed when you switch apps. Pinned providers retain priority when space is limited.

### Automatic tool detection

When an AI desktop app is focused, TaskbarQuota matches its process to a provider. When a terminal is focused, it looks for a running CLI agent such as Codex, Claude Code, OpenCode, Cline, Kimi, Grok, or GitHub Copilot.

Switching between an editor and a terminal updates the widget automatically. TaskbarQuota also follows provider changes inside supported hosts such as OpenCode (CLI, Electron, and Rune Desktop), Cline, Synara, and T3 Code.

### Agent activity

A separate activity widget shows what local coding agents are doing. Sessions can appear as working, waiting, idle, completed, or failed, and the flyout lets you jump between active sessions.

Activity is read from local processes and session data for Codex, Claude, OpenCode, Cline, Kimi, Grok, Antigravity, GitHub Copilot, and ZCode. Completed items expire automatically. You can hide the activity widget or disable monitoring completely.

### Cost and usage history

The Cost page combines locally available usage across providers. It includes:

- spend and token totals for today, the last 7 days, and the last 30 days;
- daily history and provider comparisons;
- per-model token and cost breakdowns;
- reported costs when available, with estimates from bundled pricing data otherwise;
- shareable summary cards.

Cost coverage depends on the data exposed by each provider. Codex (including compressed `.jsonl.zst` archives), Claude (including records up to 16 MiB), Grok, OpenCode, Cline, and Z.ai are read from local logs or databases. Grok Build (formerly Cursor) token history, tokenless Grok Bot spend/request counts, and reported API-rate cost come from its authenticated account usage events. Antigravity token history comes from the recorded counters in its local conversation databases; its dollar cost remains an API-rate estimate because Antigravity does not record billed cost. TaskbarQuota leaves unknown models unpriced instead of inventing a cost.

### Dashboard and notifications

The dashboard shows all enabled providers, their current plan, quota windows, reset times, balances, and recent history. TaskbarQuota can start with Windows and notify you when quota thresholds are crossed or Codex reset credits are close to expiring.

Quota replenishment notifications are enabled by default and remain independent from the optional Warning and Critical threshold alerts. They notify when a live percentage-based window gains at least **10 percentage points** of available quota, including partial replenishments and readings that reach 99% after a reset has already been used. Primary, Secondary, Model, Monthly, and named extra windows are tracked separately, and multiple replenished windows from the same provider are grouped into one notification.

The first live reading after launch or after re-enabling the option establishes a baseline without notifying. A separate, disabled-by-default **Changes since last session** option can compare the first live reading after startup with TaskbarQuota's last confirmed live observation. This can report a replenishment that happened while the app or PC was off, but only after TaskbarQuota starts and refreshes that provider.

Cross-session comparison requires the same provider and account identity, stable window metadata, and an observation no more than 35 days old. Missing or changing identity, stale state, cached or restored snapshots, failures, and changed window definitions establish a new baseline silently. The Consumed/Remaining display preference does not affect detection.

Notifications use the coordinator's existing provider refreshes. They work with the dashboard closed and the widget hidden while TaskbarQuota is running and receiving live observations for that provider. The feature adds no polling, timer, network request, telemetry, or remote notification service.

## Supported providers

| Provider | Usage shown | Automatic credential source |
| --- | --- | --- |
| Codex | Session and weekly windows, credits | Codex OAuth session |
| GitHub Copilot | Chat and completion quotas | Environment, saved token, or GitHub CLI |
| Claude | Session, weekly, and model windows | Claude OAuth session |
| Antigravity | Quota from `agy usage --json` | [Antigravity CLI](#antigravity-quota-setup) |
| Grok Build (Cursor) | Unified plan usage, credits, and limits | Local app data or browser session |
| OpenCode Zen | Spend and balance | Browser session or manual cookie |
| OpenCode Go | Rolling, weekly, and monthly windows | Browser session or local data |
| Cline Usage-Billing | Credit balance | Local Cline account session |
| ClinePass | Session, weekly, and monthly windows | Local Cline account session |
| Z.ai | Session, weekly, and MCP windows | ZCode config or API key |
| Kimi | Session quota; monthly quota while a Kimi Code CLI login is fresh (weekly on older plans) | Kimi Code OAuth or API key |
| Grok | Credits, prepaid extra usage, and monthly/weekly window | Grok CLI session or `grok usage --json` |
| Devin | Daily and weekly quota, extra usage | Devin CLI or desktop session |

TaskbarQuota reuses credentials already stored by supported tools when possible. If automatic detection fails, use **Fix** on the provider card to enter the required token or cookie manually.

## Supported languages

TaskbarQuota supports **87 languages** and automatically matches your Windows display language on launch (falling back to English for unsupported locales). You can switch languages at any time in **Settings > Appearance > Language** without restarting, including automatic right-to-left (RTL) layout for Arabic, Persian, Urdu, and Uyghur.

<details>
<summary>View all 87 supported languages</summary>

| Language | Native name | Locale |
| --- | --- | --- |
| Afrikaans | Afrikaans | `af-ZA` |
| Albanian | Shqip | `sq-AL` |
| Amharic | አማርኛ | `am-ET` |
| Arabic (RTL) | العربية | `ar-SA` |
| Armenian | Հայերեն | `hy-AM` |
| Assamese | অসমীয়া | `as-IN` |
| Azerbaijani | Azərbaycan | `az-Latn-AZ` |
| Bangla | বাংলা | `bn-IN` |
| Basque | Euskara | `eu-ES` |
| Belarusian | Беларуская | `be-BY` |
| Bosnian | Bosanski | `bs-Latn-BA` |
| Bulgarian | Български | `bg-BG` |
| Catalan | Català | `ca-ES` |
| Cherokee | ᏣᎳᎩ | `chr-Cher-US` |
| Chinese (Simplified) | 简体中文 | `zh-CN` |
| Chinese (Traditional) | 繁體中文 | `zh-TW` |
| Croatian | Hrvatski | `hr-HR` |
| Czech | Čeština | `cs-CZ` |
| Danish | Dansk | `da-DK` |
| Dutch | Nederlands | `nl-NL` |
| English | English | `en-US` |
| Estonian | Eesti | `et-EE` |
| Filipino | Filipino | `fil-PH` |
| Finnish | Suomi | `fi-FI` |
| French (Canada) | Français (Canada) | `fr-CA` |
| French (France) | Français (France) | `fr-FR` |
| Galician | Galego | `gl-ES` |
| Georgian | ქართული | `ka-GE` |
| German | Deutsch | `de-DE` |
| Greek | Ελληνικά | `el-GR` |
| Gujarati | ગુજરાતી | `gu-IN` |
| Hindi | हिन्दी | `hi-IN` |
| Hungarian | Magyar | `hu-HU` |
| Icelandic | Íslenska | `is-IS` |
| Indonesian | Bahasa Indonesia | `id-ID` |
| Irish | Gaeilge | `ga-IE` |
| Italian | Italiano | `it-IT` |
| Japanese | 日本語 | `ja-JP` |
| Kannada | ಕನ್ನಡ | `kn-IN` |
| Kazakh | Қазақ тілі | `kk-KZ` |
| Khmer | ខ្មែរ | `km-KH` |
| Konkani | कोंकणी | `kok-IN` |
| Korean | 한국어 | `ko-KR` |
| Kyrgyz | Кыргызча | `ky-KG` |
| Lao | ລາວ | `lo-LA` |
| Latvian | Latviešu | `lv-LV` |
| Lithuanian | Lietuvių | `lt-LT` |
| Luxembourgish | Lëtzebuergesch | `lb-LU` |
| Macedonian | Македонски | `mk-MK` |
| Malay | Bahasa Melayu | `ms-MY` |
| Malayalam | മലയാളം | `ml-IN` |
| Maltese | Malti | `mt-MT` |
| Maori | Māori | `mi-NZ` |
| Marathi | मराठी | `mr-IN` |
| Nepali | नेपाली | `ne-NP` |
| Norwegian Bokmål | Norsk bokmål | `nb-NO` |
| Norwegian Nynorsk | Norsk nynorsk | `nn-NO` |
| Odia | ଓଡ଼ିଆ | `or-IN` |
| Persian (RTL) | فارسی | `fa-IR` |
| Polish | Polski | `pl-PL` |
| Portuguese (Brazil) | Português (Brasil) | `pt-BR` |
| Portuguese (Portugal) | Português (Portugal) | `pt-PT` |
| Punjabi | ਪੰਜਾਬੀ | `pa-IN` |
| Quechua | Runasimi | `quz-PE` |
| Romanian | Română | `ro-RO` |
| Russian | Русский | `ru-RU` |
| Scottish Gaelic | Gàidhlig | `gd-GB` |
| Serbian (Cyrillic) | Српски (ћирилица) | `sr-Cyrl-RS` |
| Serbian (Latin) | Srpski (latinica) | `sr-Latn-RS` |
| Sinhala | සිංහල | `si-LK` |
| Slovak | Slovenčina | `sk-SK` |
| Slovenian | Slovenščina | `sl-SI` |
| Spanish (Mexico) | Español (México) | `es-MX` |
| Spanish (Spain) | Español (España) | `es-ES` |
| Swedish | Svenska | `sv-SE` |
| Tamil | தமிழ் | `ta-IN` |
| Tatar | Татар | `tt-RU` |
| Telugu | తెలుగు | `te-IN` |
| Thai | ไทย | `th-TH` |
| Turkish | Türkçe | `tr-TR` |
| Ukrainian | Українська | `uk-UA` |
| Urdu (RTL) | اردو | `ur-PK` |
| Uyghur (RTL) | ئۇيغۇرچە | `ug-CN` |
| Uzbek | Oʻzbek | `uz-Latn-UZ` |
| Valencian | Valencià | `ca-ES-valencia` |
| Vietnamese | Tiếng Việt | `vi-VN` |
| Welsh | Cymraeg | `cy-GB` |

</details>

## Privacy

- Usage requests go directly from your PC to the provider.
- Agent activity and prompt-derived session titles stay on your PC.
- TaskbarQuota does not collect telemetry or send data to a TaskbarQuota server.
- Diagnostics are written only to `%TEMP%\taskbarquota.log`.
- Automatic browser cookies are read in memory. Credentials entered manually are stored in plain JSON at `%LOCALAPPDATA%\TaskbarQuota\credentials.json`, so keep that file private.
- Optional cross-session replenishment state is stored locally in `quota-replenishment-state.json`. It contains percentage-window metadata, timestamps, and a one-way identity hash, never the plaintext account identifier. Disabling either replenishment notifications or the cross-session option clears it.

Disable **Monitoring** in the activity flyout to stop local process and session inspection and clear retained activity from memory.

## OpenCode sign-in note

Modern Chromium browsers protect cookies with App-Bound Encryption, so TaskbarQuota may not be able to read an OpenCode session from recent versions of Chrome, Edge, or Brave. Firefox-based browsers are supported, or you can paste a copied OpenCode request into the provider's **Fix** dialog. TaskbarQuota accepts either a full cURL command or its `Cookie` header.

Cookie headers are session credentials. Do not paste them into issues or public chat.

## Antigravity quota setup

Install Antigravity CLI **1.5.22 or later** and sign in with `agy`. Use the same Google account as your desktop app or IDE. TaskbarQuota runs `agy usage --json` to refresh quota automatically. Local conversation history is available independently. Replenishment alerts require an account identifier, which the direct CLI output currently lacks.

## Build from source

Requirements:

- Windows 10 build 19041 or newer
- [.NET SDK 10](https://dotnet.microsoft.com/download)
- Windows App SDK and WinUI 3 tooling

```powershell
# Build
dotnet build src/TaskbarQuota.App/TaskbarQuota.App.csproj -c Debug -p:Platform=x64

# Run
dotnet run --project src/TaskbarQuota.App/TaskbarQuota.App.csproj

# Test
dotnet test tests/TaskbarQuota.Tests/TaskbarQuota.Tests.csproj
```

The app is a self-contained WinUI 3 build. It does not require a separate backend.

## License

TaskbarQuota is available under the [MIT License](LICENSE).

## Support

If TaskbarQuota helps you stay ahead of rate limits, consider [starring the repository on GitHub](https://github.com/zioder/TaskbarQuota) — it helps other developers discover it. You can also [support its development](https://www.buymeacoffee.com/zioder).
