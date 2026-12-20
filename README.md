# Windows Power Tools

Windows 上的一个工具箱。主程序用 WinUI 3 写的，驱动和注入用的 DLL 是 C++。程序启动时需要管理员权限。

## 功能

### 不需要驱动

- 快捷键置顶当前窗口，也可以用鼠标多击触发；置顶边框、提示音可调
- 窗口反捕获：把窗口从截屏、录屏里排除（部分程序不支持）
- 卡死窗口强制关闭：2 秒内连按两次 Alt + F4；开启内核功能并加载驱动后，还会在内核里再结束一次
- GitHub 修复：刷新 DNS 后重试访问，能给 Release 下载链接生成加速地址
- 二维码生成，可调尺寸、颜色、容错率
- 隐藏 / 显示 USB 等系统设备，眼不见为净
- 激活 Windows 和 Office，内置脚本，可选 HWID、Ohook、Online KMS、TSforge
- PNG 转 ICO，一次生成多种尺寸，可去掉白底或黑底
- 设置账户密码、打开启动项管理、查看和修改 BCD

### 内核功能

设置里的「内核功能」是内核总开关，默认关闭。打开后下面这些功能才会出现；关闭时已经加载的驱动会被卸载，内核操作全部隐藏。

「程序员」页不依赖驱动的部分（进程列表、窗口列表、文件浏览，普通结束 / 关闭 / 复制 / 删除等）不受开关影响，关闭时照常可用。打开开关后，页面上才会出现「加载驱动」「线程」「内存」等内核入口，使用前要在右上角加载驱动：

- 进程：内核结束、冻结 / 解冻、保护进程
- 线程：按 PID 枚举，普通或内核结束，单独保护一个线程
- 句柄：查看进程持有的句柄，内核方式废除
- 窗口：修改 Z 序
- 文件：解除文件占用
- 文件保护：过滤器模式按读取、写入、删除、重命名拦截；内核霸占模式由驱动一直持有文件句柄
- 强制删除、内核方式复制 / 删除
- 内存：按地址读写，十六进制和反汇编查看，数值 / 字节序列扫描

另外三个内核卡片也只在开关打开时出现：

- 文件右键菜单：强制删除、在「文件」视图查看
- 勒索病毒防护：监控诱饵文件，拦截勒索行为
- 软件隔离：限制指定程序的磁盘访问，禁止它遍历窗口和进程

驱动不会自己安装，也不会自己启动。需要时在界面里手动加载；例外是设置里同时开了「内核功能」和「启动时自动加载驱动」，这时程序启动会加载已装好的驱动。

### AI & Agent

在设置里可以打开或关闭 AI 入口。接口是 OpenAI 格式的，请求地址和 API Key 自己填，Key 用 Windows DPAPI 加密后存在本机。

- 问答模式，或者 Agent 模式（询问批准 / 完全批准）。Agent 能调用文件、进程等工具，内核工具需要先打开内核开关；询问批准模式下，敏感操作会先让你确认
- 支持深度思考开关、附件；上下文超过上限后自动压缩
- 每次对话自动保存为 Markdown 历史
- AI 单词：查翻译、音标、词性和常用用法；在任意程序里选中文本后可以用快捷键或鼠标多击直接查
- Markdown 和 LaTeX 用原生控件渲染，不用 WebView

内核功能相关的 AI 工具和文件工具的 `use_kernel` 选项，也只在内核开关打开后才提供。

## 运行环境

- Windows 10 1809（build 17763）及以上，x64
- 安装包只提供 x64
- 运行时已自带，不用另装 .NET

驱动和内核级功能会直接操作进程、窗口和文件，用之前先弄清它是干什么的。

## 下载

- 安装包和免安装版：[Releases](https://github.com/bytesthrong/WindowsPowerTools/releases)
- 源码：<https://github.com/bytesthrong/WindowsPowerTools>

免安装版解压后直接运行 `WindowsPowerTools.exe` 即可。配置和日志在 `%USERPROFILE%\AppData\WindowsPowerTools`（`WPT.Settings.Json`、`app.log`），要清干净可以手动删掉。

## 从源码构建

需要 Visual Studio（含 C++ 桌面开发、MSBuild 和 Windows SDK/WDK，用来编译原生 DLL、驱动）、.NET 8 SDK。完整发布还要 7-Zip、Inno Setup 6.5+ 和 `signtool.exe`（Windows SDK 里）。

所有构建都走 `build.ps1`：

```powershell
# 快速构建，只出免安装版，不签名、不压缩、不打安装包
.\build.ps1 -Configuration Debug

# 完整发布：免安装版 → 签名 → 7z → Inno Setup 安装包 → 签名安装包
.\build.ps1
```

- 产物在 `dist\`：`dist\exe\` 是免安装版，`dist\WindowsPowerTools-<版本>-portable.7z` 是压缩包，`dist\installer\` 是安装包。
- 不管 Debug 还是 Release，原生 DLL 和驱动都用 Release 配置编译。Debug 构建完成后会自动启动程序，加 `-NoLaunch` 跳过。
- 每次构建版本号最后一段加一，要指定版本用 `reversion.ps1`。
- 发布必须签名。默认证书路径和密码写在脚本参数里，可以用 `-CertPath`、`-CertPassword` 覆盖。没有证书就加 `-SkipSign`，但这样出来的驱动系统不会加载。
- 产物只保留中文和英文资源，pdb 等文件会在发布后清掉。

## 目录

| 路径 | 内容 |
| --- | --- |
| `WindowsPowerTools/` | WinUI 3 主程序，页面在 `Pages\`，功能实现在 `Services\` |
| `WindowsPowerToolsDriver/` | 内核驱动，进程管理和文件保护微过滤器在同一个驱动里 |
| `AntiCapture/` | 窗口反捕获注入 DLL 的源码 |
| `src/` | 随程序分发的资源：`7z.dll`、激活脚本、提示音 |
| `installer/` | Inno Setup 简体中文语言文件 |
| `Website/` | 官网页面，不纳入仓库 |
| `build.ps1` / `reversion.ps1` | 构建打包、修改版本号 |

## 许可证

Apache License 2.0，见 [LICENSE](LICENSE)。用到的第三方组件和各自许可证见 [NOTICE](NOTICE)。
