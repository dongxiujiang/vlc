# VLC 风格界面改版

2026-11-28，所有修改位于 `.`。改版前源代码已备份到 `backups/ui-before-vlc-20261128-110038.zip`。

## 参考

- VLC 官方桌面界面与控制区：https://docs.videolan.me/vlc-user/desktop/3.0/en/gettingstarted/desktopoverview/windows_and_linux/index.html
- 官方播放控件截图：https://docs.videolan.me/vlc-user/desktop/3.0/en/_images/playback_controls_windows.png
- VLC Android 媒体库：https://docs.videolan.me/vlc-android-user/video/index.html
- VLC Android 主题说明：https://docs.videolan.me/vlc-user/android/3.X/en/getting_started/interface/standard_interface.html

采用菜单、媒体库、控制栏的组织方式与橙色强调，自绘播放图标，保留 VaultMedia 名称。没有照搬网站的下载页面，也没有加入不支持的菜单功能。

## Windows

顶部媒体 / 播放 / 视图菜单，中央黑色播放区，右侧白色媒体库，底部浅色进度与控制栏。导入、文件夹、密码解锁从播放控件中分离。播放 / 暂停、停止、跳转、全屏和列表均使用矢量图标；快进后退的实际秒数显示在提示中。

新增真实音量控制，空媒体库提示；保留虚拟化列表、拖放、搜索、加密缓存、所有倍速和 5/10/15 秒设置。全屏隐藏菜单与列表，退出时恢复之前窗口状态与列表显示。

运行文件：`artifacts/windows-vlc-ui/VaultMedia.exe`。需要整个输出文件夹及 x64 .NET 10 Desktop Runtime。

## Android

- 白色媒体库、橙色强调，首页不再常驻空白视频区域。
- 顶部文件与密码入口；底部媒体库、浏览、导入加密三个可用操作。
- 带图标的搜索栏、缩略图列表与空状态；列表逐行复用，搜索不改变原文件。
- 点击媒体后展开播放页，返回媒体库保留迷你播放条；横屏播放区与媒体库并排。
- 倍速与跳转位于播放区域，密码栏折叠；任务期间保留取消入口。
- 文件导出可长按条目或点击行尾导出图标；导出仍复制密文。
- 自绘矢量图标适配不同密度，原生控件触摸区域至少 48 dp，保留 Release AOT 和硬件解码配置。

版本为 0.3.0 / versionCode 4。`Build-Android.cmd` / `tools/build-android.ps1` 的目标输出为 `artifacts/android/VaultMedia-0.3.0-Android-arm64.apk`；只有脚本成功后才会生成该文件。

## 验证情况

- Windows 本地 Release 发布成功：`verification/windows-vlc-ui-build.log`。
- 实际打开新窗口检查整体布局、媒体库和底部图标；列表折叠 / 展开正常，跳转选择 15 秒后提示同步更新，随后恢复默认 10 秒。
- 检查中发现暗色空状态按钮文字对比度不足，已修复文本前景色继承并重新发布。
- 后续窗口处于最小化状态，界面工具未能恢复；本轮没有完成窄窗口、实际视频播放和完整全屏流程的人工验收。
- Android C# 编译通过，0 警告、0 错误：`verification/android-vlc-ui-compile.log`。这只证明界面代码编译，不代表 APK 或手机运行验收。
- Android 完整本地打包仍受到前一轮记录的 LLVM 沙箱权限问题影响；没有把旧 APK 当作新布局安装包交付。普通本机终端可执行 `tools/build-android.ps1` 继续打包。

本轮没有改变加密格式、密钥派生、分块解密或缓存加密算法，也没有把界面移到云端。
