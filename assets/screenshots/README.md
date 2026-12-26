# Tsubasa-Sharp v1 screenshots

Native 1920×1040 frames of the Tsubasa-Sharp Avalonia desktop client (v1.0.0, Avalonia 12.2.2, .NET 11). Every image is the real application; no mockups, edited text, or post-processing.

## Capture notes

- The capture host's Windows desktop session was locked, so OS-level screen capture was unavailable. Each frame was rendered directly from the real Avalonia application composition (XAML views, theme resources, view models, built-in Inter font) with Avalonia 12.2.2's Skia renderer, 1920×1040 at 96 DPI, client area only (no title bar).
- Demo data lives in a throwaway data directory and contains three harmless profiles: Home Edge (`edge.example:443`, active), Office Relay (`relay.example:8443`) and Travel Backup (`travel.example:443`). No real session was started, so the dashboard truthfully reads Stopped with zero traffic. No password is stored — profiles only reference the `TSUBASA_PASSWORD` environment variable.
- The orange elevation notice is the app's real state when not running as administrator: TUN capture requires administrator/root privileges.
- Light theme unless the filename says dark. No personal paths or secrets appear; the profile catalog path shown is the neutral `C:\TsubasaShots\data\profiles`.
- Captured from branch `work/shots-v1` after the dashboard metrics-grid `RowDefinitions` fix that landed on top of `57cd18c`. That local one-line XAML edit is intentionally not part of the screenshot commit.

## Core pages

| File | Caption | What it shows |
| --- | --- | --- |
| [dashboard-en.png](dashboard-en.png), [dashboard-zh.png](dashboard-zh.png) | Dashboard / 仪表盘 | Fresh v1 dashboard: stopped session state, active Home Edge profile, connection password panel, local proxy endpoint placeholder, first traffic metric cards |
| [profiles-en.png](profiles-en.png), [profiles-zh.png](profiles-zh.png) | Nodes & profiles / 节点与档案 | Profile catalog with Home Edge active, inline details for the selected profile, import/new/reload and edit/probe/export/delete actions |
| [profiles-new-en.png](profiles-new-en.png), [profiles-new-zh.png](profiles-new-zh.png) | New profile editor / 新建档案 | Starting setup selector at Recommended with recommended-v1 defaults (127.0.0.1:443), blank password, collapsed advanced connection options, catalog below |
| [settings-en.png](settings-en.png), [settings-zh.png](settings-zh.png) | Settings / 设置 | Language and theme cards, capture method TUN with advanced TUN options collapsed, elevation notice, Updates and About |

## Additional views

| File | Caption | What it shows |
| --- | --- | --- |
| [dashboard-dark-en.png](dashboard-dark-en.png), [dashboard-dark-zh.png](dashboard-dark-zh.png) | Dashboard — dark theme / 仪表盘 — 深色主题 | The same dashboard using the built-in Dark theme |
| [settings-advanced-en.png](settings-advanced-en.png), [settings-advanced-zh.png](settings-advanced-zh.png) | Settings — advanced TUN options / 设置 — 高级 TUN 选项 | Settings with advanced TUN options expanded: managed netstack, IPv6, interface name, MTU, relay IP |
| [connections-en.png](connections-en.png), [connections-zh.png](connections-zh.png) | Connections / 连接 | Stopped-session summary (0 active/total connections, 0 B transferred) and empty per-connection detail state |
| [logs-en.png](logs-en.png), [logs-zh.png](logs-zh.png) | Logs / 日志 | Clean empty log state (0 of 0 entries) |
