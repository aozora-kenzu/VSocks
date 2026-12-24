<div align="center">

<img src="src/VSocks.App/Assets/appicon.png" width="96" alt="VSocks icon" />

# VSocks v1 (v1.0.0)

**Portable Windows free HTTP/SOCKS5 proxy manager and checker**<br/>
.NET 10 + Avalonia - single-file portable, zero install

<p>
  <a href="https://github.com/aozora-kenzu/VSocks/actions/workflows/ci.yml"><img src="https://badges.botsec.dev/github/actions/workflow/status/aozora-kenzu/VSocks/ci.yml?logo=githubactions&amp;logoColor=white" alt="CI" /></a>
  <a href="https://github.com/aozora-kenzu/VSocks/actions/workflows/release.yml"><img src="https://badges.botsec.dev/github/actions/workflow/status/aozora-kenzu/VSocks/release.yml?logo=githubactions&amp;label=release&amp;logoColor=white" alt="Release build" /></a>
  <a href="https://github.com/aozora-kenzu/VSocks/releases"><img src="https://badges.botsec.dev/github/v/release/aozora-kenzu/VSocks?logo=github&amp;logoColor=white" alt="Release" /></a>
  <a href="https://github.com/aozora-kenzu/VSocks/commits/main"><img src="https://badges.botsec.dev/github/last-commit/aozora-kenzu/VSocks?logo=github&amp;logoColor=white" alt="Last commit" /></a>
</p>
<p>
  <a href="LICENSE"><img src="https://badges.botsec.dev/github/license/aozora-kenzu/VSocks?logo=github&amp;logoColor=white" alt="License" /></a>
  <a href="https://github.com/aozora-kenzu/VSocks/releases"><img src="https://badges.botsec.dev/github/downloads/aozora-kenzu/VSocks/total?logo=github&amp;logoColor=white" alt="Total downloads" /></a>
  <img src="https://badges.botsec.dev/badge/Windows-10%2F11-0078D4" alt="Windows 10/11" />
  <img src="https://badges.botsec.dev/badge/.NET-10-512BD4?logo=dotnet&amp;logoColor=white" alt=".NET 10" />
  <img src="https://badges.botsec.dev/badge/Avalonia-12.2-3fb950?logo=avaloniaui&amp;logoColor=white" alt="Avalonia 12.2" />
</p>
<p>
  <a href="https://t.me/AozoraKZ"><img src="https://badges.botsec.dev/badge/Telegram-2CA5E0?logo=telegram&amp;logoColor=white" alt="Telegram" /></a>
  <a href="mailto:aozora@botsec.dev"><img src="https://badges.botsec.dev/badge/Email-D14836?logo=gmail&amp;logoColor=white" alt="Email" /></a>
  <a href="https://botsec.dev"><img src="https://badges.botsec.dev/badge/Website-58a6ff?logo=googlechrome&amp;logoColor=white" alt="Website" /></a>
</p>

<br />

<img src="docs/screenshots/main.png" alt="VSocks v1 Main Window" width="900" />

</div>

## Overview

**VSocks** is a classic-style, 100% portable Windows desktop proxy manager and checker built with **C# / .NET 10** and **Avalonia UI 12**. Fetch live HTTP and SOCKS5 proxy lists from the AKZ Team Proxy API, re-verify them in parallel, and apply the fastest proxy as the Windows system proxy with a single click&mdash;complete with an automatic in-process local HTTP-to-SOCKS5 bridge (`127.0.0.1`) so SOCKS5 and authenticated proxies work seamlessly in Edge, Chrome, and WinINet apps.

> **Safety note:** free public proxies are untrusted. Their operators can observe
> traffic passing through them. Never use them for logins, API keys, or private data.

## Screenshots

| Main Window | About & Updates |
|---|---|
| ![VSocks Main Window](docs/screenshots/main.png) | ![VSocks About Modal](docs/screenshots/about.png) |

## Highlights

- **Unified Proxy Feed** &mdash; Fetch pre-checked HTTP/SOCKS5 lists from AKZ Team Proxy API (`proxy.akzteam.com`), with instant protocol, country, search, and hide-dead filters.
- **Parallel Local Checker** &mdash; Re-verify proxies in parallel (40 concurrent, 10s timeout) with live row & alive count updates, latency, exit IP, country, anonymity classification, and concise error labels with raw error tooltips.
- **One-Click System Proxy + Local Bridge** &mdash; Apply or remove the Windows system proxy; SOCKS5 and authenticated manual proxies run through a built-in local HTTP bridge (`127.0.0.1`) for full browser compatibility, and full previous settings (`ProxyEnable`, `ProxyServer`, `ProxyOverride`, `AutoConfigURL`) are restored on exit.
- **Direct Public IP & Applied Exit IP** &mdash; Always displays your real direct IP (bypassing the system proxy) alongside the active proxy exit IP via `myip.botsec.dev`.
- **DPAPI Security & Live Logs** &mdash; Manual proxy passwords are encrypted with Windows DPAPI (`CurrentUser`) in `data/settings.json` and automatically redacted in the collapsible **Live Logs** drawer (`Ctrl+J`).
- **Zed-Inspired Portable Desktop Experience** &mdash; GitHub Dark frameless UI with custom Hugeicons window controls, `Ioskeley Mono` typography, `Force smooth animations` toggle, deterministic single-instance focus activation, and auto/manual **Update & Restart** from GitHub Releases.

## Supported Capabilities

| Capability | Details |
|---|---|
| Protocols | HTTP, SOCKS5 (RFC 1928 + RFC 1929 username/password auth) |
| Sources | AKZ Team Proxy API (`proxy.akzteam.com`), manual entry |
| Checker | Parallel (40 concurrent), 10s timeout, live updates, exit IP + anonymity |
| System proxy | Windows Internet Settings + local HTTP-to-SOCKS5 bridge (`127.0.0.1`), full snapshot restore |
| Security | Windows DPAPI (`CurrentUser`) password encryption + automatic log secret redaction |
| Storage | `data/settings.json`, `data/window-state.json`, `data/alive-proxies.txt` |
| Updates | Startup auto-check & manual GitHub Releases update with `.sha256` verification and atomic restart |

## Portable Setup & Directory Layout

Download `VSocks.exe` (or the portable zip) from Releases and run it anywhere.
No installer, no admin rights, no registry use except the system proxy setting itself.

```
VSocks.exe
data/
  settings.json
  window-state.json
  alive-proxies.txt   (created on export)
```

## Build, Test & Publish from Source

```bat
build.bat --no-pause
```

This runs the unit tests and publishes a self-contained single-file
`dist\win-x64\VSocks.exe` plus its SHA-256 checksum.

## Solution Architecture

```
src/VSocks.Core     AKZ proxy source, parallel checker, local HTTP-to-SOCKS5 bridge,
                    system proxy manager, DPAPI settings store, update service, redactor
src/VSocks.App      Avalonia 12 UI (GitHub Dark, Ioskeley Mono, Hugeicons, Live Logs, About)
tests/              xUnit tests for parsers, bridge, DPAPI migration, bounds, and updater
scripts/            publish.ps1, generate-icon.ps1
docs/screenshots/   Application screenshots for README documentation
```

## Support & Links

- Developer: Aozora Kenzu
- Organization: AKZ Team
- Email: [aozora@botsec.dev](mailto:aozora@botsec.dev)
- Website: https://botsec.dev
- Telegram: [@AozoraKZ](https://t.me/AozoraKZ)
- Repository: https://github.com/aozora-kenzu/VSocks

## License

MIT License - Copyright (c) 2026 Aozora Kenzu / AKZ Team. See [LICENSE](LICENSE).