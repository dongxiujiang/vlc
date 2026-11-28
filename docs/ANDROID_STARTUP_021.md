# Android 0.2.1 启动修复进度

2026-11-28，本地 MEmu Android 9 模拟器复现 0.2.0 无法打开。包已安装，但主线程启动时抛出 `java.lang.UnsatisfiedLinkError: No implementation found for ... MainActivity.n_onCreate(android.os.Bundle)`，还没有进入 C# 主界面。原始日志：`verification/android-startup-before.log`。

## 源码改动

- 安卓版本升为 0.2.1 / versionCode 3。
- 显式设置 `AndroidEnableMarshalMethods=false`，改用动态 JNI 注册以规避启动入口兼容问题。该调整仍需安装验证。
- 保留 Release AOT、分块 AES-GCM 和原生 LibVLC，未关闭播放硬件解码。
- 修复本地构建脚本：Android RID 只由 Android 项目指定，不强行传给普通 net10.0 共享库的恢复过程。
- 本机 JDK 21、SDK 36、Build Tools 36 和 LibVLC 3.7.0-beta 已下载到工程的 `.tools`，不需要云端工程。

## 当前阻塞

本机编译已完成 C#、裁剪以及 24 个程序集的 AOT 预编译；LLVM `llc.exe` 初始化返回 `permission denied`，APK 最后打包未完成。当前会话的权限策略明确禁止沙箱外执行请求。因此，**尚未产出经过启动验证的 0.2.1 APK**；旧 0.2.0 包仍有已复现的闪退，不应继续使用它判断修复效果。

在普通本机终端、工程根目录运行：

```powershell
.\tools\build-android.ps1
```

也可以双击工程根目录 `Build-Android.cmd`。脚本只进行本地恢复、Release/AOT 打包、签名和 ZIP 对齐验证；不安装或卸载设备上的应用，不上传源码。成功时输出 `artifacts/android/VaultMedia-0.2.1-Android-arm64.apk`。

## 后续验证

生成包后，需在已连接模拟器安装，运行 `tools/test-android-startup.py` 连续冷启动 3 次，保存进程、前台 Activity、崩溃日志、界面 XML 与截图。还要检查 LibVLC 初始化及实际加密样本播放，不能以编译通过代替启动验收。

模拟器旧包与应用数据已分别备份为 `backups/android-before-021.apk`、`backups/android-before-021-data.tar`。本地生成的测试签名可能与旧云端测试包不同；遇到签名不兼容时，不应直接卸载有用户媒体的应用，应先保存应用私有目录内的密文。
