# VaultMedia 0.3 · VLC 风格界面

VaultMedia 是基于 LibVLC 的 Android 和 Windows 加密音视频播放器。本项目包含播放器、命令行工具、测试和下载站。

## 下载站

站点域名预设为 `vlc.dongxiu.fun`。部署包包含网页、Android APK、完整 Windows ZIP 和 SHA-256 校验文件。可使用 Docker Compose 启动，并通过服务器已有的 Nginx 接入域名与 HTTPS。[部署说明](deploy/README.md)

## 本轮功能

| 功能 | 实现 |
| --- | --- |
| Windows 布局 | 参考 VLC 的顶部菜单、黑色播放区、浅色紧凑控制栏；橙色播放按钮和进度条，右侧媒体库可折叠，带预览、搜索和密码解锁；支持音量控制 |
| 手机布局 | 参考 VLC Android 的浅色媒体库与橙色强调；媒体库、播放页、迷你播放条分开；横竖屏均可全屏播放；矢量图标、底部导航、折叠密码栏，触控按钮至少 48 dp 高 |
| 倍速 | 0.5 / 0.75 / 1 / 1.25 / 1.5 / 1.75 / 2 / 2.5 / 3 倍；通过 VLC SetRate 应用并保存设置 |
| 快进/后退 | 5 / 10 / 15 秒可选；两端共用设置和边界处理；Windows 支持左右方向键 |
| 批量加密 | 多选音视频、逐个显示进度，支持取消；重名不覆盖，单文件失败后继续，保留原文件 |
| 文件夹解析 | Windows 本机目录及子目录；Android 系统文件夹选择器（SAF），递归扫描 .vmedia，按密码在内部读取 |
| 列表预览图 | 解锁后按可见行生成 256×144 图像；音频使用占位图，显示时长；图像缓存加密为 .vthumb |

“解析”不会把整个文件夹导出为明文。保存的音视频始终为密文，解密仅用于软件内部播放和生成预览。

## 使用

1. 在密码框输入至少 8 位密码，点击“批量加密”或“多选加密”，选择多个原音视频。Windows 另选输出目录；Android 写入应用私有媒体目录。原文件默认保留。
2. 点击“打开文件夹”或“文件夹”，选择保存密文的目录。Android 使用系统授予的文件夹读取权限。
3. 下次启动会自动扫描上次选择的文件夹。文件密码仅在本次会话有效。输入这些文件的密码，点击“解析 / 解锁”。列表为可见项逐步读取预览图；使用不同密码的文件会单独显示失败。
4. 两端都可点击列表预览或文件名进入全屏播放。可切换上一项和下一项、拖动进度、调节倍速，并按 5、10 或 15 秒快进或后退。Windows 按 Esc 返回，Android 按返回键回到媒体库，轻触画面可收起或显示控件。
5. Android 长按列表项可导出密文，再复制到 Windows 使用相同密码播放；导出不进行解密。

`samples/demo.vmedia` 是自行生成的 30 秒测试视频，密码为 **demo-2026**。可以先用它检查播放、倍速、跳转和列表预览。

Android 当前要求文件来源支持随机读取。不支持定位的云端文档需先将密文复制到本机；文件夹读取本身不产生明文副本。

Android 应用私有目录在卸载时可能随应用删除，请先长按列表项导出重要密文并备份。取消导出时目标位置可能保留不完整密文，需要自行清理或重新导出；源密文不变。

## 性能与保护

- 默认 1 MiB 分块 AES-256-GCM，格式与前一版 VLTAV001 相同；已用独立 Python 实现验证读取兼容。
- 每次解锁只进行一次密码派生；读取缓存一个认证通过的块，内存缓冲约 3 MiB，不随媒体大小增长。
- 主播放器使用原生 VLC 视频视图，并请求硬件解码。后台预览使用独立低分辨率解码器，最多一个任务；开始播放会取消排队的预览任务。
- Windows 虚拟化列表，Android 复用列表行。预览按可见区域生成，滚动离开后释放图像。
- 原媒体文件头和索引一并加密；预览图也加密落盘，不创建 PNG/JPEG 明文缓存。
- 图片像素、音视频明文及解码帧会在播放期间存在于内存中；本实现不属于硬件 DRM。

## 构建

需要 .NET 10 SDK。Windows 运行包需要 **x64 .NET 10 Desktop Runtime**。

```powershell
.\tools\build.ps1 -Test
```

项目固定保留两份发布成果。Windows 的入口为 `artifacts/windows/VaultMedia.exe`，分发时请复制整个 `windows` 目录。Android 安装包为 `artifacts/android/VaultMedia.apk`。再次构建会更新同一位置。示例媒体位于 `samples/`。

Android 最低 API 26，默认构建 ARM64；需要 Android workload、JDK 21、Android SDK 36。

```powershell
dotnet workload install android
.\tools\build.ps1 -Android -AndroidSdkDirectory '你的SDK路径' -JavaSdkDirectory '你的JDK路径'
```

如构建环境不允许 MSBuild 的跨进程任务主机，可用 `-JitTestPackage` 生成 Release/JIT 测试包；保留原生 AES 和原生播放引擎，关闭 AOT 与裁剪。默认发布使用 AOT。

当前 Android 依赖官方 `VideoLAN.LibVLC.Android 3.7.0-beta`，其 ARM64 / x64 原生库的 LOAD 段已检查为 16 KiB 对齐。它仍是预发布 NuGet 包，需要在目标手机上验证稳定性。

## 验证范围

0.3.0 的 ARM64 Release APK 已通过签名与 ZIP 对齐检查，已在模拟器覆盖安装并连续三次冷启动进入媒体库。0.3.1 已在模拟器验证目录恢复、解锁预览、切换媒体、跳转与倍速。真机上的加密媒体播放与硬件解码仍待验证。

早期版本的 Windows 验证记录见 [本地同步与验证记录](docs/LOCAL_SYNC.md)。

```powershell
dotnet run --project tests/VaultMedia.Specs -c Release
# 可选：传入合成的 30 秒 H.264/AAC 测试视频运行原生测试
dotnet run --project tests/VaultMedia.NativeSpecs -c Release -- test.mp4
```

## 依赖与许可

使用 LibVLCSharp 3.10.2、LibVLC Windows 3.0.24 和上述 Android 原生库。依赖按照各自的 LGPL 等许可分发，见 `THIRD_PARTY_NOTICES.md`。自有源码尚未选择对外开源许可；本包用于用户自行开发与测试。
