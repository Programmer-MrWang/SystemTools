<div align="center">

<img src="https://github.com/user-attachments/assets/d81127fb-1b17-412f-90ac-a3b008c11a5c" alt="SystemTools Logo" height="100">

# SystemTools

<img width="6111" height="1547" alt="SystemTools - Hoshimi Miyabi" src="https://github.com/user-attachments/assets/a08b0c8d-72ee-4e48-a564-eba3765750d7" />

[![GitHub](https://img.shields.io/badge/GitHub-%23121011.svg?logo=github&logoColor=white)](https://github.com/Programmer-MrWang/SystemTools)
[![Gitee](https://img.shields.io/badge/Gitee-FC6D26?logo=gitee&logoColor=fff)](https://gitee.com/Programmer_Wang/SystemTools)

![GitHub Forks](https://img.shields.io/github/forks/Programmer-MrWang/SystemTools)
![GitHub Watchers](https://img.shields.io/github/watchers/Programmer-MrWang/SystemTools)
![GitHub Repo Stars](https://img.shields.io/github/stars/Programmer-MrWang/SystemTools)

**为 ClassIsland 提供多彩而丰富的组件、行动、规则集、触发器、实用工具与 AI 功能！**

![RepoBeats](https://repobeats.axiom.co/api/embed/d7ed2cf283c8ab3457f5a01ec214c458d0e34190.svg)

![GitHub License](https://img.shields.io/github/license/Programmer-MrWang/SystemTools)
![GitHub top language](https://img.shields.io/github/languages/top/Programmer-MrWang/SystemTools)
![GitHub Downloads (all assets, all releases)](https://img.shields.io/github/downloads/Programmer-MrWang/SystemTools/total)

![GitHub Release Date](https://img.shields.io/github/release-date-pre/Programmer-MrWang/SystemTools)
![GitHub Release](https://img.shields.io/github/v/release/Programmer-MrWang/SystemTools?include_prereleases)
![GitHub Repo Size](https://img.shields.io/github/repo-size/Programmer-MrWang/SystemTools)
[![Visitors](https://api.visitorbadge.io/api/visitors?path=https%3A%2F%2Fgithub.com%2FProgrammer-MrWang%2FSystemTools&countColor=%23263759&style=flat)](https://visitorbadge.io/status?path=https%3A%2F%2Fgithub.com%2FProgrammer-MrWang%2FSystemTools)
![GitHub Commit Activity](https://img.shields.io/github/commit-activity/t/Programmer-MrWang/SystemTools)
![GitHub Commits Since Latest Release](https://img.shields.io/github/commits-since/Programmer-MrWang/SystemTools/latest)
![GitHub Created At](https://img.shields.io/github/created-at/Programmer-MrWang/SystemTools)

</div>

- 本仓库已开启 Discussions 板块，欢迎提出疑问、展示使用方式或提交功能建议。

> [!WARNING]
> - 本分支为 **SystemTools 3.0.0.0 2.2 主版**，适用于 **ClassIsland 2.2 核心（含版本号为 2.1.2.0 的技术预览版）**，插件 API 为 **2.2.0.0**。ClassIsland 2.1.0.1 请使用 2.1 兼容版。
> - 运行环境为 Windows x64（内部版本 19041 及以上）和 .NET 10。安装包为 `SystemTools-3.0.0.0-CI-2.2.cipx`。
> - 两版的插件 ID 都是 `SystemTools`，版本号独立维护。同一宿主只安装一版。请从对应渠道更新，混用市场源时请关闭插件自动更新，手动核对安装包。

> [!NOTE]
> - 由于不同 Windows 版本、硬件和驱动环境存在差异，亮度调整、显示器切换、摄像头、设备控制、Windows Hello、语音识别等功能可能无法在所有设备上正常工作。如遇问题，请提交 issue，并附上日志、诊断信息、Windows 版本和硬件环境。
> - 在主设置中更改实验性功能、悬浮窗、AI 服务、依赖功能或组件/行动/触发器/规则集的启用状态后，需要点击 **“应用并重启”** 才能完成注册或卸载。

> [!IMPORTANT]
> - 行动 **[禁用鼠标]、[启用鼠标]** 仅在 *[SystemTools 设置 > 主设置 > 实验性功能]* 启用后可用。
> - 行动 **[摄像头抓拍]** 需要先在 *[SystemTools 设置 > 主设置 > 启用扩展功能]* 下载 FFmpeg 依赖，并启用需要 FFmpeg 的功能。
> - **人脸识别验证器** 需要 YuNet 和 SFace 模型及运行时。已有新版凭据而模型缺失时，可以在验证窗口在线修复或选择本地安装包。修复后仍须完成身份验证。
> - **Windows Hello 验证器** 需要 Windows 11（内部版本 22000 及以上）。可用的人脸、指纹或 PIN 由 Windows 安全界面决定。
> - **关键词触发器、AI 语音输入和语音唤醒** 依赖可用的麦克风与语音识别环境。AI 语音功能还需要下载 VoskWorker 和一个经 SystemTools 认证的语音识别模型。
> - AI 服务接收你发送的消息、附件和工具读取的档案内容。请使用可信服务。远程 HTTP 会明文传输数据和密钥，需要单独确认，换地址后重新确认。本机回环 HTTP 可直接使用。

## 安装和升级

1. 在 ClassIsland 插件管理页从本地安装 `SystemTools-3.0.0.0-CI-2.2.cipx`，然后重启。在 SystemTools 的“关于”页核对适用的宿主。
2. 同一宿主内升级会沿用插件配置、对话和原有工作流。切换宿主前，请先备份档案、自动化和 `Config/Plugins/SystemTools`。旧宿主不能处理新日程，回退时请恢复对应的备份。
3. 在“主设置”中按需下载语音识别服务及模型。未安装过服务时不会自动下载。已有旧版时，启动后会静默尝试升级，语音忙碌时推迟替换，网络失败时可以手动点击更新。两版共用 Worker，按文件大小和 SHA-256 校验。
4. 在“主设置”启用 AI 后，填写服务地址、模型和服务要求的密钥。换 Windows 账户后如果密钥失效，请重新填写。

## AI 修改和行动确认

- 修改档案前会展示变更，提交时会复查权限和档案状态。集控档案禁止 AI 写入。支持传统课表和新日程。编辑日程和调课时，档案、课表、时间表及科目编辑权限都必须开放。可预览循环、例外日期、临时替换和调课变更。导出时可选择日期范围，默认本周，同时生成规则明细和实际周表。
- 改动时间表中的自动行动、触发时刻或关联执行条件，需要逐项检查并验证管理员身份。无法识别或验证的改动会被拒绝。
- 即时高风险行动需要详细确认。没有任何凭据且不受管理限制的个人电脑可以确认后执行。仅配置普通用户凭据时不能代替管理员认证。
- 连续语音对话只使用临时会话。全局 Esc 可退出，退出时清空播报队列。

## 目前实现的功能

<details open>
<summary>设置页面：</summary>

- **主设置**
  - 按组件、行动、触发器和规则集分别启用或禁用功能，并通过“应用并重启”应用设置
  - 启用实验性功能、悬浮窗功能和更多功能选项
  - 配置兼容 OpenAI 格式的 AI 服务：供应商名称、API Key、API 地址和模型
  - 配置 AI 唤醒词和语音唤醒开关
  - 下载和管理 FFmpeg、人脸识别模型及运行时、VoskWorker 与语音识别模型
  - 启用人脸识别验证器和 Windows Hello 验证器
- **更多功能选项**
  - 根据主界面背后画面亮度自动切换 ClassIsland 明暗主题
  - 提取桌面壁纸主色调并应用为 ClassIsland 主题色，更换壁纸后自动更新
  - 检测主界面覆盖区域文字，并在遮挡文字时自动隐藏主界面
  - ClassIsland 内存超过 500 MB 时自动执行垃圾回收与工作集修剪
  - 以管理员权限按内存占用阈值自动清理系统内存，或手动执行一键清理
  - U 盘插入后自动打开驱动器
  - 虚拟放学事件功能，并在指定时长内覆盖 ClassIsland 课程状态
  - 导出课表、时间表和科目为 .xlsx 或 .xls 文件，日程模式还可导出规则、调课记录和实际周表
  - 安装 SuperAutoIsland 后可使用 SystemTools 积木。设备列表在后台读取，读取文件积木支持不超过 8 MiB 的 UTF-8 文本。
- **AI 对话**
  - 管理多段对话历史，支持新建、重命名和删除会话
  - 支持流式对话、语音输入、文件附件与拖放添加附件
  - 可将 AI 回复共享到 ClassIsland 通知
  - 读取当前档案，在确认后修改允许编辑的内容或执行受支持的行动
- **悬浮窗编辑**
  - 创建、切换和删除多套悬浮窗配置方案
  - 通过拖拽调整按钮顺序、跨行布局、显示状态和按钮行
  - 设置悬浮窗缩放、图标大小、文字大小、透明度、阴影和拖动把手
  - 选择跟随 ClassIsland、明亮、黑暗或自适应背景主题
  - 设置悬浮窗置顶/置底、层级刷新频率，并按规则集自动隐藏
- **关于**
  - 查看帮助、插件介绍、更新日志和 Lyricify Lite 适配说明
  - 提供问题反馈、功能建议、调研问卷和插件社群入口
- **插件调试**
  <!-- 调整 AI 对话的柔化、折射、文字窗圆角和语音审批按钮反馈 -->
  - 调试 AI 语音唤醒和操作确认界面

</details>

<details open>
<summary>主题：</summary>

- **Card-type Component**
  - 提供更高的主界面组件布局，并为主界面预留 20 px 垂直安全区域
- **ClassWidgets 2 Style** 和 **Notch Style** 也可在主题设置中选择

</details>

<details open>
<summary>组件：</summary>

- **网络延迟检测**：支持 Ping 与 HTTP 检测模式，可设置目标网址和显示前缀
- **音乐软件歌词显示**：适配网易云音乐、QQ 音乐、酷狗音乐、汽水音乐和 Lyricify Lite；支持歌词缩放、刷新率及部分歌词窗口强制置底功能
- **显示剪切板内容**：在 ClassIsland 主界面实时显示剪切板文本
- **本地一言**：从 txt 文件读取内容，支持顺序/随机轮播、翻页动画、轮播进度记忆与进度条
- **下节课是**：显示下一节课程、课程时间段和任教老师
- **更好的轮播容器**：支持为每个组件分别设置显示时长、顺序策略、切换动画、进度条位置、低频刷新和手动切换按钮
- **LED 文本仿真显示框**：以 LED 跑马灯样式滚动显示自定义文本，可设置宽度、滚动速度和相关显示选项

</details>

<details open>
<summary>触发器：</summary>

- **从悬浮窗触发**

  > 可自定义按钮图标、文字与按钮 ID，并将多个按钮按行编排到悬浮窗中。
  >
  > 启用恢复时，可再次点击按钮执行恢复；按钮处于恢复状态时，可右键退出恢复状态而不触发恢复。
  >
  > 自适应背景主题会在本机取色，悬浮窗可能不会出现在录屏中。需要录课时可选择跟随 ClassIsland、明亮或黑暗主题。
  >
  > 悬浮窗支持多配置方案、主题与层级设置、规则隐藏，以及托盘菜单显示/隐藏。
- **USB设备插入时**：支持限定为 U 盘设备
- **按下自定义热键时**：支持 `Ctrl` / `Alt` / `Shift` / `Win` 组合键或单独按键；相同热键可触发多个自动化
- **行动进行时**：与 **[触发指定触发器]** 行动联动，多个匹配实例均可收到通知。保留旧配置和外部 `auto.json` 兼容入口。
- **长时间未操作电脑时**：指定时间内无操作时触发；启用恢复后，可在再次操作电脑时恢复
- **关键词触发**：持续识别指定关键词，可调整识别灵敏度；需要 Windows 中文语音识别支持
- **点击主界面时**：左键点击任意可见的 ClassIsland 主界面行区域时触发，保留穿透点击，不支持恢复

</details>

<details open>
<summary>规则集：</summary>

- **程序正在运行**：判断指定进程是否正在运行
- **正在使用某课程表**：判断当前是否使用指定课程表
- **正在使用某时间表**：判断当前是否使用指定时间表
  > 上述两条规则默认严格匹配当前 ID。需要让临时换课也匹配原表时，勾选“同时匹配此表的临时副本”。
- **是否在某时间段**：判断当前时间是否处于指定区间
- **正在播放媒体音乐**：通过系统媒体传输控制信息判断是否正在播放媒体音乐

</details>

<details open>
<summary>行动：</summary>

**模拟操作…**

- 常用模拟键
  - **按下 Alt+F4**
  - **按下 Alt+Tab**
  - **按下 Ctrl+Z**
  - **按下 Enter 键**
  - **按下 Esc 键**
  - **按下 F11 键**
- 键入内容会覆盖剪贴板并保留新内容。写入失败会停止粘贴。
- 模拟鼠标：左键、右键、拖动和滚轮，支持运行期间禁用鼠标输入
- 模拟组合键：支持录入 2~5 个按键并同时按下，未录入的行会自动跳过
- 模拟键盘：支持录制后手动编辑按键内容
- 窗口操作：最大化、最小化、向下还原或关闭窗口

**显示设置…**

- 复制屏幕
- 扩展屏幕
- 仅电脑屏幕
- 仅第二屏幕
- **黑屏html**
- 显示桌面
- 调整屏幕亮度

**电源选项…**

- 计时关机
- 高级计时关机：显示独立倒计时界面，支持立即关机、延迟、取消计划和已阅
- 取消关机计划
- 锁定屏幕
- 立即重启
- 立即关机
- 睡眠

> 高级计时关机的外观设计灵感来源：[GitHub 项目“waity”](https://github.com/Xwei1645/waity)

**文件操作…**（支持文件和文件夹）

- 复制、移动会合并同名目录，保留目标独有的内容。默认在新文件写入成功后替换同名文件，也可选跳过、保留两份或停止。
- 移动完成目标写入和校验后再清理源文件。跳过的文件仍留在原处。
- 删除

**系统个性化…**

- 切换壁纸：支持图片和纯色壁纸，以及多种图片填充方式
- 切换主题色

**实用工具…**

- 退出进程
- 屏幕截图
- **拉起自定义Windows通知**
- 禁用硬件设备
- 启用硬件设备

**悬浮窗设置…**

- **显示悬浮窗**：显示或隐藏悬浮窗，支持恢复
- **切换悬浮窗层级**：切换或设置为置顶/置底，支持恢复
- **切换悬浮窗配置方案**：切换到下一套或指定方案，支持恢复
- **切换悬浮窗主题**：切换到下一种或指定主题，支持恢复

**媒体工具…**

- 后台播放音频
- 设置系统音量
- 摄像头抓拍（需要启用 FFmpeg 扩展功能并安装依赖）

**更多功能选项…**

- 自动切换 ClassIsland 主题：通过行动启用或关闭该功能
- 遮挡文字时隐藏主界面：通过行动启用或关闭该功能
- 自动播放：通过行动启用或关闭 U 盘插入后自动打开功能

**高级自动化工具…**

- 行动流执行确认：执行到此行动时可选择立即执行、延迟执行或停止整个行动流
- 触发指定触发器：与 **[行动进行时]** 触发器联动使用
- 开关自动化：启用、禁用或切换指定自动化，支持恢复

**AI 功能…**

- **启用语音唤醒 AI**：启用或关闭语音唤醒
- **唤醒语音对话 AI**
- **显示AI对话框**

**其他工具…**

- 沉浸式时钟

**ClassIsland…**

- 清除全部提醒
- 重启应用为管理员身份
- 加载临时课表（支持恢复）
- 打开应用设置
- 打开档案编辑
- 打开换课窗口

**实验性功能…**

- 禁用鼠标
- 启用鼠标

</details>

## 本地构建与验证

`main` 使用 .NET 10 SDK 和 PowerShell 7。在 Windows x64 的仓库根目录执行以下命令。测试脚本会还原依赖并构建各测试项目。

```powershell
./scripts/Test-Plugin.ps1
dotnet publish SystemTools.csproj -p:CreateCipx=true -c Release --no-restore
```

没有桌面宿主时，会跳过宿主设置清单核对和运行时主题测试。可为脚本传入 `-HostDirectory` 指向对应版本的桌面输出目录，并用 `-FaceArchive` 指定已校验的人脸模型包，完成这两项检查和真实模型测试。液态玻璃及其测试源码保留，当前暂停维护。

用于分发的文件位于 `artifacts/release/SystemTools-3.0.0.0-CI-2.2.cipx`，同目录包含 SHA-256 校验文件和市场摘要。构建仍会生成兼容旧工具的 `cipx/SystemTools.cipx`。语音服务、模型、FFmpeg 及人脸运行时均独立下载。

## 计划实现的功能

### 欢迎根据班级电脑的实际使用情况提出更多功能请求

---

## 声明

### 贡献者

**感谢以下人员对本仓库做出的贡献：**

<a href="https://github.com/Programmer-MrWang/SystemTools/graphs/contributors">
  <img src="https://contrib.rocks/image?repo=Programmer-MrWang/SystemTools" alt="SystemTools Contributors" />
</a>

- 该插件仅适用于 Windows x64。
- 当前插件版本为 **3.0.0.0**，插件清单 API 版本为 **2.2.0.0**。
- 本项目采用 [GNU GPLv3](./LICENSE) 许可证。
- “沉浸式时钟”服务由 QQHKX 提供。
<!-- - 玻璃按钮交互参考了 `LiquidGlassAvaloniaUI`，许可见 [`ThirdParty/LiquidGlassAvaloniaUI/LICENSE`](./ThirdParty/LiquidGlassAvaloniaUI/LICENSE)。 -->

> [“沉浸式时钟”网址](https://clock.qqhkx.com/) |
> [“沉浸式时钟”项目仓库](https://github.com/QQHKX/immersive-clock)
