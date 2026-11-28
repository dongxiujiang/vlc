# 本地工程同步与验证

日期：2026-11-28。主工程：`.`。后续以此目录为准。

## 合并结果

- 0.2 源码直接合并到原工程的 `src`、`tests`、`tools` 等目录，没有另建一份平行的主工程。
- 合并前源码备份：`backups/local-before-v02-20261128-102819.zip`；已检查 ZIP 完整性。
- 保留原有 `.tools` SDK、依赖缓存、NuGet 本地源、命令行项目和 Windows 原生测试；解决方案也已包含这两个原有项目。
- 构建脚本继续使用原工程的 `tools/environment.ps1`，兼容工程内 .NET SDK，并支持 `-Offline -Test`。
- 原 CLI 和测试需要的解密块统计、密文读取统计及 VLC 回调统计接口已保留。
- 完整同步清单：`.tools/restore-v02/sync-manifest.json`。

## 本地产物

| 文件 | 状态 |
| --- | --- |
| `artifacts/windows-v02/VaultMedia.exe` | 本地 Windows Release 编译发布；整个输出目录需一起保留 |
| `artifacts/android/VaultMedia-0.2-Android-arm64-test.apk` | 已下载回本地的 ARM64 测试包；本轮未在本机重新编译 Android |
| `src/VaultMedia.Cli/bin/Release/net10.0/VaultMedia.Cli.dll` | 原命令行项目在新核心上重新编译，0 警告、0 错误 |

Windows 程序需要 x64 .NET 10 Desktop Runtime。旧的 `artifacts/windows` 保留，新输出单独使用 `windows-v02`。

## 本地验证

| 验证 | 结果 | 日志 |
| --- | --- | --- |
| 共享功能与独立 Python 格式兼容夹具 | 18 项通过 | `verification/local-shared-tests.log` |
| 原有 Windows 原生播放、定位、系统识别及回调错误测试 | 5 项通过 | `verification/local-playback-tests.log` |
| 新版原生 H.264/AAC、倍速、5/10/15 秒定位、内存预览与加密缓存 | 4 项通过 | `verification/local-native-tests.log` |
| CLI 本地编译 | 通过 | `verification/local-cli-build.log` |
| Windows 本地发布 | 通过 | `verification/local-windows-publish.log` |

原生测试使用合成媒体，不读取用户私人音视频。测试夹具的明文 MP4 仅用于验证；播放器不会将用户媒体解密成临时 MP4。

新版无窗口测试使用 dummy 视频输出。在本机启用硬件解码时，原生解码器在 Stop 阶段出现访问冲突；测试现明确使用软件解码。播放器继续保留硬件解码配置，尚未验证真实 VideoView 下的硬件解码与停止操作。软件解码测试通过不能代替 GPU 路径验收。

新 Windows 窗口的拖放、缩放及完整交互，Android 真机的文件夹授权、多选导入、横竖屏和硬件解码仍待实测。现有 Android APK 采用测试签名及 Release/JIT 配置，不能视为正式发行包。
