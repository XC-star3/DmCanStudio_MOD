# HighTorqueMotorPlugin for DmCanStudio

高擎电机（HighTorque）CAN / CAN FD 调试插件（`.dmplug`），面向 **DmCanStudio 1.0.2+**（`.NET 11.0` / `Avalonia 12.1.5` / `API v2`）。

[English Summary](#english-summary)

---

## 核心功能

- **双通道架构**：同时支持 **DmCanStudio 宿主 CAN / CAN FD 通道** 与 **Windows 零依赖直连串口**（高擎 `UsbFdcan` `0483:5740` 与 `CommFdcan` `CAF1:FFFF`），并支持热插拔断线自动检测与高擎端口置顶识别。
- **原生 Avalonia 桌面工作区（`desktopView`）+ 声明式回退面板**：
  - **状态树（`tel.*`）按需轮询**：展开顶层分组或加入波形时才按各分组独立频率（`1 / 2 / 5 / 10 / 20 / 50 Hz`）轮询，折叠自动休眠；单分组连续超时自动暂停且不影响其他分组。
  - **配置树（`conf.*`）**：树形浏览、路径筛选、双击内联编辑（`bool` 下拉 / 数值回车写入）、十六进制切换、写入 Flash 与 JSON 导入/导出。
  - **嵌入式实时波形图**：直接挂载宿主原生时域图控件，支持运动/温度/电压/DQ 电流及任意数值型 `tel.*` 状态树节点曲线，切换单位（圈 / 弧度 / 角度）自动统一换算。
  - **运动控制与安全保护**：支持 MIT 运控、位置、速度、力矩、位置+速度+最大力矩、速度+加速度、梯形位置、DQ 电压/电流、停止、刹车与一键全部急停，发送前强制校验力矩/速度/电压安全限幅。
  - **交互式命令行**：支持 `id>cmd`、`id cmd`、`A>cmd` 广播与 `tools init|id|cali|save|zero|reset|stop` 快捷指令。
- **中英双语实时切换**：支持顶部工具栏与插件配置页在「自动 / 中文 / English」间即时切换，涵盖界面文本与错误提示。
- **硬件安全边界**：为保障电机硬件安全，本插件有意省略 Bootloader 固件刷写功能。

---

## 安装使用

1. 从本仓库 **Releases** 下载最新的 `HighTorqueMotorPlugin.dmplug`（或按下方步骤自行构建）。
2. 打开 **DmCanStudio**，进入 **「设置 → 插件管理 → 安装插件」**，选择 `.dmplug` 文件并启用插件开关。
3. 从顶部 **「扩展」** 菜单打开 **HighTorque Motor** 工作区：
   - **使用达妙官方 USB-CAN/CANFD 模块**：先在「CAN → 设备与通道」连接并启用通道，再在插件顶部选择 `[宿主]` 通道。
   - **使用高擎 USB-FDCAN / 通信板串口**：无需打开宿主「设备与通道」，直接在插件顶部选择 `[直连] COMxx - 高擎 UsbFdcan / CommFdcan`，点击 **「连接串口」**（或直接点 **「扫描电机」** 自动连接）。

---

## 从源码构建

### 环境要求
- [.NET 11.0 SDK](https://dotnet.microsoft.com/)（当前验证版本：`11.0.101`）
- DmCanStudio 官方契约包 `DmCanStudio.Contracts.1.0.2`

### 构建与打包步骤

1. 将官方契约包解压至上级仓库根目录（`../DmCanStudio.Contracts.1.0.2/`）或本插件目录（`DmCanStudio.Contracts.1.0.2/`，需包含 `lib/net11.0/DmCanStudio.Contracts.dll`），也可通过 `-p:DmCanStudioContractsDll=<dll路径>` 指定路径。
2. 在 `HighTorqueMotorPlugin/` 目录运行单元测试：
   ```powershell
   dotnet run --project tests/HighTorqueMotorPlugin.Tests/HighTorqueMotorPlugin.Tests.csproj -c Release
   ```
3. 构建并打包 `.dmplug`：
   ```powershell
   pwsh -File scripts/pack-dmplug.ps1
   ```
   产物输出至 `dist/HighTorqueMotorPlugin.dmplug`，脚本会自动校验清单（`api: 2`、`minHostVersion: 1.0.2`、`desktopView`）并确保不打入宿主自带的 `DmCanStudio.Contracts*.dll` 和 `Avalonia*.dll`。

---

## 目录结构

```text
HighTorqueMotorPlugin/
├── Directory.Build.props               # 契约包路径自动解析
├── README.md
├── scripts/
│   └── pack-dmplug.ps1                 # 构建、校验与 .dmplug 打包脚本
├── src/
│   ├── HighTorqueMotorPlugin/          # 核心协议、传输层、调度器与声明式面板
│   │   ├── Protocol/                   # CAN/FD 帧编解码、定浮点转换、参数树模型
│   │   ├── Services/                   # 总线服务、按需协调器、波形缓冲、双语本地化
│   │   ├── Transports/                 # Win32 零依赖串口、UsbFdcan、CommFdcan 驱动
│   │   └── plugin.json                 # 插件清单 (API v2 + desktopView)
│   └── HighTorqueMotorPlugin.View/     # Avalonia 12.1.5 原生桌面工作区
└── tests/
    └── HighTorqueMotorPlugin.Tests/    # 16 项协议、调度与集成测试
```

---

## English Summary

**HighTorqueMotorPlugin** is a C# `.dmplug` extension for **DmCanStudio 1.0.2+** targeting `.NET 11.0` and `Avalonia 12.1.5`.

- Supports both DmCanStudio host CAN/CAN-FD channels and direct Windows serial adapters (`UsbFdcan 0483:5740` and `CommFdcan CAF1:FFFF`) with automatic disconnect detection.
- Provides a native Avalonia desktop workspace (`IDesktopWorkspaceFactory`) with hierarchical `tel.*` on-demand polling trees, inline-editable `conf.*` trees, embedded host time-series charts, motor control with safety clamps, interactive CLI console, and live Chinese/English language switching.
- Extract `DmCanStudio.Contracts.1.0.2` into the repository root (`../DmCanStudio.Contracts.1.0.2/`) or this plugin directory (or pass `-p:DmCanStudioContractsDll=...`), then run `scripts/pack-dmplug.ps1` from `HighTorqueMotorPlugin/` to build `dist/HighTorqueMotorPlugin.dmplug`.

---

## 安全与免责声明

调试电机存在机械运动与电气风险，使用本插件前请确认供电、限位与急停保护措施完备；软件停止或断开连接不代表硬件已处于安全状态。

## 致谢

- 协议实现参考了 HighTorque 官方开源仓库（`hightorque_fdcan`、`hightorque_robot`、`motor_can_h730`）与达妙科技 `DmCanStudio.Contracts` 插件契约。
