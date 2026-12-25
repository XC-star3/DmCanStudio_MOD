# DmCanStudio_MOD

本仓库用于集中存放和维护面向 **DmCanStudio**（达妙科技 CAN / CAN FD 设备调试软件）的各类第三方扩展插件（`.dmplug` MOD）。

[English Overview](#english-overview)

---

## 插件列表

| 插件目录 | 插件名称 | 当前版本 | 适配宿主 | 说明 |
| :--- | :--- | :--- | :--- | :--- |
| [`HighTorqueMotorPlugin/`](HighTorqueMotorPlugin/) | HighTorque Motor Debug | `v1.1.3` | `DmCanStudio >= 1.0.2` (`API v2`) | 高擎（HighTorque）电机 CAN / CAN FD 调试插件，支持宿主通道与直连串口、原生 Avalonia 工作区、状态树按需轮询、实时波形、命令行及中英双语切换。 |
| *(规划中)* `market/` | 插件市场 MOD | 规划中 | `DmCanStudio >= 1.0.2` | 用于在 DmCanStudio 内浏览、检索与管理社区 MOD 插件的市场扩展（后续新增）。 |

---

## 仓库结构约定

仓库采用 **一插件一独立顶层目录** 的多 MOD 结构，便于独立构建、测试与发布：

```text
DMCanStudio_MOD/
├── LICENSE                    # 仓库许可证 (MIT)
├── README.md                  # 仓库总览与插件索引
├── .gitignore                 # 忽略构建产物与官方二进制契约包
└── HighTorqueMotorPlugin/     # 高擎电机调试插件（完整独立工程）
    ├── README.md              # 该插件的详细使用与构建说明
    ├── Directory.Build.props
    ├── scripts/pack-dmplug.ps1
    ├── src/
    └── tests/
```

后续新增其他插件（例如插件市场 `market` MOD 等）时，将按相同规范在仓库根目录建立独立的子目录。

---

## 快速开始

### 直接安装使用
1. 从本仓库 **Releases** 下载对应插件的 `.dmplug` 安装包。
2. 打开 **DmCanStudio**，进入 **「设置 → 插件管理 → 安装插件」** 选择 `.dmplug` 并启用。
3. 从顶部 **「扩展」** 菜单打开对应插件工作区。

### 从源码构建
1. 安装 [.NET 11.0 SDK](https://dotnet.microsoft.com/)。
2. 获取达妙官方插件契约包 `DmCanStudio.Contracts.1.0.2`，解压至本仓库根目录的 `DmCanStudio.Contracts.1.0.2/`（所有插件共享），或通过 MSBuild 参数 `-p:DmCanStudioContractsDll=<dll路径>` 指定。
3. 进入目标插件目录按其 `README.md` 运行测试与打包脚本，例如：
   ```powershell
   cd HighTorqueMotorPlugin
   dotnet run --project tests/HighTorqueMotorPlugin.Tests/HighTorqueMotorPlugin.Tests.csproj -c Release
   pwsh -File scripts/pack-dmplug.ps1
   ```

---

## English Overview

**DMCanStudio_MOD** is a collection repository hosting third-party `.dmplug` extension plugins (MODs) for **DmCanStudio 1.0.2+** (`.NET 11.0` / `Avalonia 12.1.5` / `API v2`).

- **`HighTorqueMotorPlugin/`** (`v1.1.3`): HighTorque CAN/CAN-FD motor debugging plugin with native Avalonia workspace, host channel + direct serial transports (`UsbFdcan`/`CommFdcan`), on-demand telemetry tree polling, embedded host waveform chart, CLI console, and live Chinese/English switching.
- **Planned MODs**: Additional extensions such as a plugin marketplace (`market`) MOD will be added as separate top-level directories under this repository.

To build from source, place the official `DmCanStudio.Contracts.1.0.2` package in the repository root (or pass `-p:DmCanStudioContractsDll=...`), then follow each plugin directory's `README.md`.

---

## 安全声明

本仓库插件均为第三方社区扩展，非达妙科技官方出品。涉及电机与硬件总线操作时请务必确认接线、供电、限位与硬件急停保护完备。
