# VaultMedia 0.3 · VLC 风格界面

VaultMedia 是基于 LibVLC 的 Android 和 Windows 加密音视频播放器。本项目包含播放器、命令行工具、测试和下载站。

## 下载站

站点域名预设为 `vlc.dongxiu.fun`。部署包包含网页、Android APK、完整 Windows ZIP 和 SHA-256 校验文件。可使用 Docker Compose 启动，并通过服务器已有的 Nginx 接入域名与 HTTPS。[部署说明](deploy/README.md)

## 本轮功能

| 功能 | 实现 |
| --- | --- |
| Windows 布局 | 参考 VLC 的顶部菜单、黑色播放区、浅色紧凑控制栏；橙色播放按钮和进度条，右侧媒体库可折叠，带预览、搜索和密码解锁；支持音量控制 |
| 手机布局 | 参考 VLC Android 的浅色媒体库与橙色强调；从播放页返回媒体库时自动保存进度并停止播放；横竖屏均可全屏播放；矢量图标、底部导航、折叠密码栏，触控按钮至少 48 dp 高 |
| 倍速 | 0.5 / 0.75 / 1 / 1.25 / 1.5 / 1.75 / 2 / 2.5 / 3 倍；通过 VLC SetRate 应用并保存设置 |
| 快进/后退 | 5 / 10 / 15 秒可选；两端共用设置和边界处理；Windows 支持左右方向键 |
| 批量加密 | 多选音视频、逐个显示进度，支持取消；重名不覆盖，单文件失败后继续，保留原文件 |
| 文件夹解析 | Windows 本机目录及子目录；Android 系统文件夹选择器（SAF），递归扫描音视频和 .dx，输入密码后显示匹配的密文 |
| 列表预览图 | 解锁后按可见行生成 256×144 图像；音频使用占位图，显示时长；图像缓存加密为 .vthumb |

“解析”不会把整个文件夹导出为明文。创建的 .dx 副本始终为密文，解密仅用于软件内部播放和生成预览。

## 使用

1. Android 先点“选择文件夹”，授权后自动扫描该目录及其子目录。媒体库先显示普通音视频，点文件即可播放。点右上角文件图标也能单独打开 MP4。
2. Android 点“多选加密”，勾选文件，再点“确认”。也可以点文件旁的锁头开始选择，或在多选时点“添加文件”，在系统选择器中长按第一项，再点选其他项。输入至少 8 个字符的密码，可保存在各文件所在目录，也可点“更改目录”选择同一个输出文件夹，最后点“确认加密”。每个原文件都会保留。
3. Android 点锁形按钮，输入文件密码并点“解锁”，通过验证的加密文件会加入预览列表。关闭应用后，下次启动会重新扫描上次的目录，并再次要求验证后才显示加密项。Windows 可在密码框输入密码后点“多选加密”，选择原文件和输出目录；播放时打开密文目录并解析。
4. 支持指纹的安卓手机可在首次用密码解锁后，再次点锁形按钮，选择“指纹”并按提示启用。绑定仅用于本机当前目录。下次可点“指纹”解锁，也可从同一菜单移除绑定。
5. 两端都可点击列表预览或文件名进入全屏播放。可切换上一项和下一项、拖动进度、调节倍速，并按 5、10 或 15 秒快进或后退。Windows 按 Esc 返回，Android 按返回键回到媒体库，轻触画面可收起或显示控件。安卓播放时跟随设备传感器旋转，控件约 3 秒后自动隐藏。横向滑动画面可预览目标时间，松手跳转；也可直接拖动底部进度条。倍速、跳转间隔和停止播放在右上角的更多菜单内。在安卓预览画面的左半边上下滑可调亮度，右半边上下滑可调预览音量。右上角「更多播放选项」中的「音量与亮度」提供滑块，可切换回系统亮度。返回媒体库时亮度自动恢复。
6. Android 长按已解锁的加密列表项可导出密文，再复制到 Windows 使用相同密码播放；导出不进行解密。

`samples/demo.dx` 是自行生成的 30 秒测试视频，密码为 **demo-2026**。可以先用它检查播放、倍速、跳转和列表预览。

Android 当前要求文件来源支持随机读取。不支持定位的云端文档需先将密文复制到本机；文件夹读取本身不产生明文副本。

Android 应用私有目录在卸载时可能随应用删除，请先长按列表项导出重要密文并备份。取消导出时目标位置可能保留不完整密文，需要自行清理或重新导出；源密文不变。

## 性能与保护

- 默认 1 MiB 分块 AES-256-GCM，当前文件头为 VLTAV002。旧 .vmedia 请从原始音视频重新加密为 .dx。
- 解锁时按文件验证密码；读取缓存一个认证通过的块，内存缓冲约 3 MiB，不随媒体大小增长。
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

0.3.5 在 OPPO A93s 5G 和 Android 9 模拟器上验证了 .dx 加密播放、控件自动隐藏和双向拖动定位。真机传感器测试见 [Android 0.3.5 测试记录](docs/ANDROID_035_TESTS.md)。

早期版本的 Windows 验证记录见 [本地同步与验证记录](docs/LOCAL_SYNC.md)。

```powershell
dotnet run --project tests/VaultMedia.Specs -c Release
# 可选：传入合成的 30 秒 H.264/AAC 测试视频运行原生测试
dotnet run --project tests/VaultMedia.NativeSpecs -c Release -- test.mp4
```

## 依赖与许可

使用 LibVLCSharp 3.10.2、LibVLC Windows 3.0.24 和上述 Android 原生库。依赖按照各自的 LGPL 等许可分发，见 `THIRD_PARTY_NOTICES.md`。自有源码尚未选择对外开源许可；本包用于用户自行开发与测试。
