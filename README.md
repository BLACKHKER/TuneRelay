# PodRelay 0.0.4

SPDX-License-Identifier: GPL-3.0-only

把 Windows 11 x64 上正在播放的系统声音通过 AirPlay 2 发送到一台 HomePod。浏览器、音乐播放器和游戏都可以继续使用各自的播放控件。

## 安装和首次播放

1. 双击 **PodRelay-Setup-0.0.4-x64.exe**。在「安装位置」输入文件夹路径，或点「浏览」选择，然后点「安装」。默认位置为 `%LOCALAPPDATA%\Programs\PodRelay`。安装后可以从开始菜单打开。使用免安装版时，解压 **PodRelay-Portable-0.0.4-x64.zip** 到所选文件夹，运行其中的 **PodRelay.exe**。
2. 让电脑和音箱接入同一局域网。打开 PodRelay，选择音箱并点 **连接并播放**。列表会显示设备名称、地址以及设备广播的软件版本。也可以点 **输入 IP** 手动连接，默认端口为 7000。
3. 在电脑上播放音乐或视频。在 **HomePod 音量** 区域查看音箱音量并拖动滑块调节，也可以在音箱上调节。点 **断开连接** 即可结束投放。

## HomePod 音量

0.0.4 新增音箱音量显示和 0%～100% 滑块，0% 表示音箱静音。连接时保留设备原有音量，播放期间约每两秒读取一次，音箱端的调节也会同步到界面。滑块支持鼠标拖动和键盘方向键，移动时立即发送音量调整，无需等待停止拖动。

界面只显示滑块和音量百分比，不显示调整过程文字。拖动时百分比立即跟随目标音量，设备回报后同步实际音量；无法读取时显示 **—**。设备拒绝调整或未提供读回值时，详情可通过百分比的鼠标悬停提示查看。断开后控件禁用，重新连接时重新读取音箱的音量。

## 更改已安装的位置

再次打开 **PodRelay-Setup-0.0.4-x64.exe**，向导会显示已登记的位置。选择新文件夹后点 **迁移安装**。开始菜单入口和已启用的登录自启快捷方式会指向新位置。音箱、密码和自动连接偏好保存在当前账户的应用数据目录，迁移后可以继续使用。

0.0.1 是 C# 版的起始版本号。向导也能识别原先的 1.0.0 和 1.1.0 安装版。在原目录点 **更新安装** 可直接升级。

需要静默安装时，可以在 PowerShell 中指定完整路径。

```powershell
Start-Process -FilePath .\PodRelay-Setup-0.0.4-x64.exe -ArgumentList '--quiet --install-dir "D:\音频软件\PodRelay"' -Wait
```

## 0.0.3 安装修复

修复重复运行同一安装 EXE 时 MSI 哈希变化导致的 SecureRepair / 1603 错误。完整 MSI（含 CAB）现在在构建时生成，安装时仅复制提取，保证同一发布包重复提取的字节完全一致。已安装 0.0.2 的用户请使用后续版本升级。0.0.4 的安装包为每次构建分配独立产品标识，同版本重新打包后也可以替换旧构建；重复运行同一个安装 EXE 仍支持修复。应用内版本检测仅提示更高版本，同版本构建需手动运行新安装包。

0.0.4 的重装修复还将程序文件的实际版本写入 MSI 文件表，避免已有 EXE 被误判为比安装包更新，造成旧文件卸载后没有补装。安装返回成功后，向导会检查桌面 EXE、音频 EXE 和原生 DLL 是否齐全，缺少文件时会明确报错并允许重试。

## 检查更新

程序启动时会在后台检查 [BLACKHKER/PodRelay 的最新正式 Release](https://github.com/BLACKHKER/PodRelay/releases)，持续运行时每隔六小时再检查。主界面底部也可以手动点 **检查更新**。优先通过 Release 附件直链下载 `update.json`，不消耗 GitHub REST API 的匿名请求额度。仅在旧 Release 缺少清单（404）时回退到 API；API 限流时显示 GitHub 返回的恢复时间，并在本次运行中停止提前重试 API。上传清单后即使 API 仍在限流，也可继续检查。

失败时会区分发布信息、HTTP、超时、DNS、代理和网络权限等原因；完整详情可通过更新状态的鼠标悬停提示查看，也会保存在 `%LOCALAPPDATA%\PodRelay\updates.log`。检查失败仍可正常投放。

发现新版本时显示 **↑ 更新到版本号**。点击并确认后，应用下载完整安装包，显示进度，并允许取消。只有大小和清单（或 API）提供的 SHA-256 都校验通过后，才会打开安装向导，同时退出当前程序、停止投放并恢复本机静音状态。下载失败或取消时继续使用当前版本。

安装版向导会读取原安装位置和设置，点 **更新安装** 完成升级，默认安装完成后重新打开 PodRelay。便携版同样下载安装 EXE 并进入安装流程；如要继续使用便携方式，请从 Release 手动下载 ZIP 解压替换。

发布者需在公开仓库创建正式 Release（非草稿、非预发布），标签使用 `v0.0.4` 这样的三段版本号，并设为 Latest。把同一次构建生成的 **安装 EXE、便携 ZIP、update.json** 一起上传为 Release 附件，清单必须保持名称 `update.json`。清单记录安装包的准确大小、SHA-256 和固定版本下载地址；重新构建 EXE 后也要替换清单。仅推送 Git 标签不会提供应用更新。已安装旧构建的用户需手动安装一次这版 0.0.4，才能优先使用清单检查。

## 静音、重连和自启

- **连接后静音本机扬声器** 默认开启。开始发送音频后，程序将 Windows 当前默认播放设备静音。断开、掉线、退出或关闭此选项时，会恢复它原来的静音状态。投放期间切换默认输出也会更新静音对象。应用意外退出留下的静音记录会在下一次启动时恢复。
- **自动连接上次使用的设备** 默认开启。第一次连接成功后会记住音箱。下次启动时重新查找它，网络中断时按逐渐延长的间隔重试。主动断开会暂停本次运行的重连。
- **登录 Windows 后启动到托盘** 默认关闭。在主界面开启即可随当前用户登录启动。关闭窗口会保留托盘播放，右键托盘图标可以断开或退出。

## 连接问题

- 如发现列表为空，可先点 **刷新**，或手动填写局域网 IPv4 地址。Windows 出现网络授权提示时，允许 PodRelay 的音频进程 **PodRelay.Audio.exe** 访问使用 HomePod 的专用网络。日志中的 **10013** 表示 Windows 拒绝了套接字操作。
- 如提示配对被拒绝，在 iPhone 的 **家庭 → 家庭设置 → 扬声器与电视** 中检查访问方式。此发送端支持同一网络访问和扬声器播放密码。家庭中设了播放密码时，在 PodRelay 的 **连接选项** 中填写。成功连接后，密码通过当前 Windows 用户的 DPAPI 加密保存。[Apple 的 HomePod 访问设置说明](https://support.apple.com/zh-hans/guide/homepod/apdb68d3dec5/homepod)
- 默认先协商 NTP 时钟，在时钟或音频会话协商失败时尝试 PTP。如果界面显示正在投放，但播放音乐或视频时音箱没有声音，可核对音箱音量，再断开连接，在 **连接选项 → 时钟模式** 中选择 PTP 后重连。
- 应用设置和日志保存在 `%LOCALAPPDATA%\PodRelay`，其中 `audio.log` 记录配对、协商和断线信息，`updates.log` 记录更新失败详情。“打开日志”按钮已在界面隐藏。安装版可从 Windows **设置 → 应用 → 已安装的应用** 中卸载。

## 源码与构建

`src/desktop` 是 C# WPF 桌面界面，`src/audio` 是 C# 音频引擎，包含 mDNS / Bonjour 发现、AirPlay 2 配对、加密 RTSP、ALAC 音频、NTP / PTP 时钟和 RTP 重传。`src/native/audio.cpp` 负责 WASAPI 采集、端点静音和 Windows CNG 加解密。安装向导在 `src/installer`。

桌面程序和音频引擎使用 Windows 11 自带的 .NET Framework，并显式声明 4.8 目标框架，避免旧兼容模式在检查更新时触发 `sslProtocolType` 枚举错误。运行时无需安装 Python。开发机从项目根目录运行下面的打包脚本，需要 **64 位 CPython 3.12**、Visual Studio 2022 的 Roslyn C# 编译器和 MSVC x64 工具，以及 Windows SDK 10.0.22621 或更新版本。脚本使用本机工具离线构建。

```powershell
py -3.12 -B src\build.py
```

默认清单对应标签 `v0.0.4`；如果 GitHub 的标签不带 `v`，使用 `py -3.12 -B src\build.py --tag 0.0.4` 构建，确保清单地址与实际标签一致。

安装 EXE、免安装 ZIP 和 `update.json` 都会写入项目根目录。软件包含三个程序文件，即 `PodRelay.exe`、`engine\PodRelay.Audio.exe` 和 `engine\PodRelay.Native.dll`，并随附 `LICENSE` 和 `NOTICE`。此构建未做代码签名。

## 开源协议

Copyright (C) 2026 blackhker and contributors。

本项目采用 **GNU General Public License v3.0 only（GPL-3.0-only）**，完整条款见 [LICENSE](LICENSE)，版权和源码获取说明见 [NOTICE](NOTICE)。

- 允许使用、学习、修改和商业使用。
- 对外分发本项目或基于它的修改版时，必须按 GPLv3 保留相关许可及版权声明，并向接收者提供完整对应源码，包括自己的修改和构建脚本。
- 安装包和便携包均携带 `LICENSE`、`NOTICE`。再次分发时需保留这些文件。
- 仅在自己内部使用或修改、不对外分发时，无须公开源码。GPLv3 要求向接收者提供源码，并不要求所有私有修改都发布到公共 GitHub 仓库。
- 本软件不提供适销性、特定用途适用性等担保，具体以 GPLv3 正文为准。

发布二进制前，请先提交并发布与该构建完全对应的源码和构建脚本，将 Release 标签指向该提交，确保下载者能取得对应源码。分发修改版时应标明修改及日期，并提供自己的完整对应源码，不能只链接到不包含这些修改的上游仓库。

## 性能

移除电平显示前，本机以相同的 44.1 kHz、16 位立体声 PCM 输入，对比旧版 Python 和新版 C# 的 ALAC 打包、电平计算及 ChaCha20-Poly1305 加密。每帧 352 个采样点，每组 18,000 帧，预热后取五组中位数。旧版约 **21 微秒/帧**，C# 版约 **3.4 微秒/帧**。当前版本已移除电平计算，下述性能复测也不再包含该项计算。HomePod 的播放延迟还取决于网络和接收端协商的缓冲时间。

## 验证

下面的命令从 EXE 提取内置 MSI 和实际软件文件，逐文件核对免安装 ZIP，然后在本机回环地址上验证配对、音频解密、时钟、重传、断开恢复和桌面程序的自动重连。

```powershell
py -3.12 -B src\tests\verify_package.py PodRelay-Setup-0.0.4-x64.exe PodRelay-Portable-0.0.4-x64.zip .check\app --manifest update.json
.\src\tests\verify_location.ps1 -Installer .\PodRelay-Setup-0.0.4-x64.exe -App .check\app
py -3.12 -B src\tests\verify_audio.py --app .check\app
py -3.12 -B src\tests\verify_desktop.py --app .check\app
py -3.12 -B src\tests\verify_updates.py
py -3.12 -B src\tests\verify_volume.py --app .check\app
```

如保留了旧版免安装包，可以复测同一组性能指标。

```powershell
py -3.12 -B src\tests\verify_audio.py --app .check\app --benchmark-against .\PodRelay-Portable-1.0.0-x64.zip
```

本机用新版发现了一台广播版本 **27.2.1** 的 HomePod mini。Windows 虚拟输出静音期间，本地接收端仍能从加密音频中解出 997 Hz 测试音。测试环境限制了到实体音箱的 TCP 连接，Windows 返回 10013，实机出声仍待验证。

已用实际安装向导验证选择文件夹，并用 Windows Installer 验证中文及含空格路径、注册位置和快捷方式。测试环境限制写入 Windows Installer 系统缓存，完整安装和迁移事务仍待在普通 Windows 账户下验证。
