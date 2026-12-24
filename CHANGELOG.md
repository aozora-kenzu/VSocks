# Changelog

All notable changes to VSocks are documented here.
Format follows Keep a Changelog and Semantic Versioning.

## [Unreleased]

## [1.0.0] - 2026-12-25
First release: portable HTTP/SOCKS5 proxy manager with local bridge.

### Added
- Unified proxy feed from AKZ Team Proxy API (`https://proxy.akzteam.com/api/v1/proxies`) with direct (proxy-bypass) fetch, protocol/country filters, search, favorites, and hide-dead toggle.
- Parallel local proxy checker (40 concurrent workers, 10s timeout) with live row and alive-count updates, latency, exit IP, country, anonymity classification, and concise error labels with raw details in tooltips.
- Built-in local HTTP-to-SOCKS5 / authenticated HTTP bridge (`127.0.0.1:<port>`) so SOCKS5 and credentialed proxies work seamlessly with Windows System Proxy, Edge, Chrome, and WinINet apps.
- Full Windows system proxy snapshot and restore (`ProxyEnable`, `ProxyServer`, `ProxyOverride`, `AutoConfigURL`) on remove, app exit, or recovery after an interrupted local bridge session.
- Direct public IP check (always bypassing the system proxy) alongside active applied proxy exit IP readout via `myip.botsec.dev`.
- Manual proxy entry with Windows DPAPI (`CurrentUser`) password encryption, automatic legacy schema migration, and alive-proxy export (`data/alive-proxies.txt`).
- Zed-inspired GitHub Dark frameless Avalonia 12 UI with custom Hugeicons SVG window controls, `Ioskeley Mono` typography, instant `Force smooth animations` toggle, collapsible Live Logs drawer (`Ctrl+J`) with automatic secret redaction, and monitor-validated window state persistence.
- Deterministic SHA-256 single-instance mutex with named-pipe window activation and in-app toast notification.
- Portable auto/manual Update & Restart from GitHub Releases (`aozora-kenzu/VSocks`) with `.sha256` verification, safe binary swap without touching `data/`, and automatic rollback on failure.
