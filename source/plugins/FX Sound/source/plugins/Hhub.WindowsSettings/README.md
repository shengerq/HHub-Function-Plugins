# Windows设置 0.4.2

使用主体内嵌 WinUI 页面，后台保持独立进程并复用主体随附的 .NET 10。包内只有插件业务 DLL、依赖元数据、UI DLL、清单和说明，不带运行库、主体程序集、独立控制窗口或调试工具。

## 功能范围

| 设置 | 读取与更改 |
| --- | --- |
| 屏幕刷新率 | 按显示器身份单独列出驱动报告、与当前分辨率及扫描方式一致的刷新率；只修改频率，不移动屏幕或修改分辨率。 |
| HDR | 优先使用区分 HDR/WCG 的新接口；旧接口需要额外的有效 HDR EDID 证据，无法确认时禁用。 |
| 动态刷新率 DRR | 读取 Windows 虚拟刷新率状态，满足模式条件后先执行无改动的配置校验，再允许切换；与游戏 VRR 是不同设置。 |
| 电源计划 | 枚举真实方案及当前激活方案，只能选择系统实际存在的计划，不创建或强制解锁计划。 |
| 硬件加速 GPU 调度 | 读取活动显卡的 WDDM 能力和当前状态，区分实际生效状态与待重启配置；更改前可点击标题右侧“给予管理员授权”，由用户完成 Windows UAC；仅受限子进程获得权限，不提升主体。 |
| 游戏模式 | 读取并保存 Windows 对应的用户配置；未提供可确认状态时禁用，不推测默认值。 |
| 控制器打开 Game Bar | 读取并保存 Windows 对应用户开关；不存在可靠状态时禁用。 |
| 鼠标指针速度 | 1–20 的 Windows 原生参数，保留鼠标其他设置。 |
| 键盘重复延迟、重复速度 | 使用 Windows 原生参数范围，独立更改及回读。 |
| 增强指针精确度、粘滞键和筛选键快捷方式 | 沿用既有三项真实读写，保留其他参数和辅助功能本身。 |

通常单显示器会提供 13 项控制；数量不代表所有设备均支持。HDR、DRR、GPU 调度取决于 Windows、硬件、连接方式、驱动与权限，缺少支持时保留明确的禁用原因。

## 刷新率保护与持久性

选择刷新率后先试用，内嵌行显示“保留更改 / 还原”及倒计时。15 秒内确认才保存永久配置。独立恢复保护进程会在超时、断管或主插件退出时检查原显示器身份及实际模式，并尝试还原。确认失败、自动恢复失败或无法确认时会报告原因，不把进程退出当成恢复成功。显示器被移动、换接、改为复制模式或设置被外部修改后，不会强行写回旧模式。复制显示模式不提供单屏刷新率调整。

HDR、DRR、电源、游戏与输入参数属于持久更改，停止或卸载不自动恢复。GPU 调度配置需要重启后才实际生效；界面明确显示待重启状态。旧版恢复文件与命令继续兼容，不作为新设置开关的前置条件。

## 刷新与界面

每次操作只回读所选设置，不重新扫描外设或重建页面，保留其他控件、焦点和滚动位置。后台每秒轮询一个选项，状态变化或五秒心跳才发送快照；正在等待确认的刷新率单独更新倒计时。显示 API 为定位目标会读取轻量显示拓扑，读取能力和参数仍限定于所选屏幕。插拔或换接后无法核对身份时禁用，重新进入页面重建显示器列表。

正常行只显示名称和操作控件，不常驻成功说明；只有不支持、读取失败、权限限制、待确认或需要重启等状态显示文字。

## 安装与构建

需支持 `runtime.dotnet10.shared.v1` 与 `page.module.v1` / UI API 1 的 Hhub，例如 `artifacts/0.5-shared-runtime/Hhub.App.exe`；保留整个主体目录。在插件管理导入 `artifacts/hhub.windows-settings-0.4.2.hhub` 即可，无需为新增设置修改主体。旧主体不支持共享运行时会拒绝安装，需要更新完整主体。

```powershell
./tools/Build-WindowsSettings.ps1
dotnet run --project tests/Hhub.WindowsSettings.Tests -c Release -p:Platform=x64
```

主体通过 `Hhub.PluginHost.exe` 启动本插件 DLL。开发只读诊断可使用 `Hhub.PluginHost.exe <插件 DLL 绝对路径> --once --data-root <隔离目录>`，正常用户在主体内使用所有控制。子恢复保护进程也复用同一主体入口和运行库。

## 本轮验证边界

116 项无界面检查通过，包括 Windows ABI、单项更新、参数范围、能力禁用、多屏目标、确认/还原决策、超时与断管、失败状态、包内白名单和真实只读通信。真实电源计划和输入参数已读取。当前执行会话无可读取的活动显示器，因此没有验证真实屏幕的刷新率、HDR、DRR 切换，也未实际写入 GPU 调度或其他本机设置。硬件写入与多屏交互仍需用户实机验收，不能将模拟后端检查当作实机效果证明。

实现依据 Microsoft SDK 的 [显示 API 定义](https://github.com/microsoft/win32metadata/blob/main/generation/WinSDK/RecompiledIdlHeaders/um/wingdi.h)、[WDDM 查询定义](https://github.com/microsoft/win32metadata/blob/main/generation/WinSDK/RecompiledIdlHeaders/shared/d3dkmthk.h)、[SetDisplayConfig](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setdisplayconfig)、[SystemParametersInfo](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-systemparametersinfow)、[PowerSetActiveScheme](https://learn.microsoft.com/en-us/windows/win32/api/powersetting/nf-powersetting-powersetactivescheme)、[Windows 游戏设置对应键](https://learn.microsoft.com/en-us/windows/apps/develop/settings/settings-windows-11)。HAGS 能力读取依赖驱动兼容查询，查询不可用时禁用，不保证所有驱动适配。


## 0.4.1 界面与授权修正

- 标题右侧增加小型“给予管理员授权”按钮。点击后才请求 UAC；等待期间显示“等待授权…”，管理员进程及通信身份验证成功才显示“已授权”。取消、失败或连接关闭不会伪装为授权成功。授权本身不修改任何设置。
- 当前授权接口仅允许读取和写入固定的 GPU 硬件调度配置，及关闭授权进程，不接收任意注册表路径、文件路径或命令。通道只授予当前用户与管理员必要访问，拒绝网络身份，并校验操作系统返回的双方进程身份和会话。提升后的账户可以与普通进程不同，仍须通过实际进程身份校验。
- 授权在当前插件会话内有效；停止、退出或按需结束插件后释放。授权尚在等待时关闭插件，之后才到达的授权连接也会释放。窗口和主程序保持原权限，不创建永久服务或自动授权任务。
- 显示区域只保留一个“显示”标题，单屏不再重复显示“显示器”标题；多屏通过选项名称保留设备区分。
- 键盘选项改名为“连按五次 Shift 开启粘滞键”和“长按右 Shift 八秒开启筛选键”。开关打开表示允许此触发方式，关闭表示禁止此触发方式；不擅自改变辅助功能本身已启用或关闭的状态。
- 修复刷新率保护通道在连接前设置 AutoFlush 引起的 `Pipe hasn't been connected yet`：先完成连接，再创建读写对象。新增真实命名管道的 UTF-8 往返回归检查。

本轮未触发真实 UAC、未操作桌面或修改本机设置。授权状态、取消、退出及受限命令使用模拟会话验证；真实管理员同意、GPU 写入和刷新率切换仍需用户实机验收。

## 0.4.2 控件布局

收紧卡片内边距与控件宽度，开关靠右并隐藏开关文字；滑块取消刻度和原始数值。键盘重复延迟采用原生的长到短方向（左侧为 Windows 值 3，右侧为 0），重复速度采用慢到快方向（0 到 31）。后台仍使用原来的 Windows API 读写及逐项回读，不更改其他设置。
