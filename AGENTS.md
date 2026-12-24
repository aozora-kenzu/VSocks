# VSocks - Project Notes

Free HTTP/SOCKS5 proxy manager and checker (classic VIP72-style client), for testing purposes.
Global rules: see ../AGENTS.md (apps_build). This file only records project specifics.

- Repository: `aozora-kenzu/VSocks` (`https://github.com/aozora-kenzu/VSocks`).
- Stack: .NET 10 + Avalonia (latest stable) + CommunityToolkit.Mvvm, portable single-file win-x64.
- Proxy source: AKZ Team Proxy API (https://proxy.akzteam.com/api/v1/proxies). Free public proxies are untrusted;
  the UI must keep the safety warning visible.
- The only registry writes allowed are the Windows system proxy settings
  (HKCU Internet Settings), and the previous value must be restored on exit
  when the app applied it.
- Settings, favorites and window state live in data/ next to the exe.
- UI/README/CHANGELOG in English, code comments in Indonesian.
