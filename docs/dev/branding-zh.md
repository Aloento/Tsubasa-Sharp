# 项目 logo 与品牌资源（v20）

用户提供的原始文件为 1426×1426 JPEG、119,134 字节，SHA-256：
`2922ef8e59a040c39c6e30ef66e10c023f8ed932b6755edc09d576e539271cc8`。

- 原图按字节不改保存在 `assets/branding/Tsubasa-Sharp.jpeg`，复制前后 SHA-256 相同。
- `src/TsubasaSharp.App.Avalonia/Assets/app.ico` 与 `logo.png` 是由原图缩放得到的桌面图标和窗口/侧栏图；ICO 含 16–256 多尺寸。
- `src/TsubasaSharp.App.Avalonia/Platforms/Android/Resources/drawable/icon.png` 是 512×512 Android 图标；旧占位 T 矢量图已移除，Manifest/MainActivity 的 `@drawable/icon` 引用改成真实图标。
- `MainWindow.axaml` 设置窗口图标，`MainShellView.axaml` 在侧栏品牌位显示真实 logo；README 顶部显示品牌图。

派生 PNG/ICO SHA-256：`logo.png dc7a21d46c1e693e9f25067ad058d604fe99b61a10dc2f744487df0c53a8247d`，`app.ico e3111294a429ef68e3469074a363e80c2aaf7031f4ec3c260687ddd2d1c21685`，Android `icon.png 1d1173f3918c87cee0cde93140d591fed6c111f31304eb02bf272f919c52598a`。

已本地执行 `dotnet build src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj -c Release --nologo`，0 警告 0 错误；随后启动 Release DLL 4 秒仍存活（pid 3136）验证 XAML/Windows 图标资源加载没有中止进程。完整窗口截图/Android APK 需以提交 `1ede9d9` 的桌面/Android Actions 结果为准；不能把本地 4 秒存活冒烟当作跨平台界面验收。
