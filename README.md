# CX Drop

<p align="center">
  <img src="CX%20Drop/Assets/StoreLogo.scale-400.png" width="128" alt="CX Drop Logo" />
</p>

<p align="center">
  <strong>让 Windows、Windows Phone、Android、Mac 和浏览器之间传文件更简单。</strong><br />
  局域网优先，支持网页传输、Quick Share、Windows 就近共享、Mac AirBridge 和多种直连方式。
</p>

<p align="center">
  <a href="https://apps.microsoft.com/detail/9p1qtzpwjf12?referrer=appbadge&mode=full">
    <img src="https://get.microsoft.com/images/zh-cn%20dark.svg" width="220" alt="在 Microsoft Store 中获取" />
  </a>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/version-1.7.5.0-0078D4?style=flat-square" alt="版本 1.7.5.0" />
  <img src="https://img.shields.io/badge/platform-Windows%2010%20%7C%20UWP-5C2D91?style=flat-square" alt="Windows UWP" />
  <img src="https://img.shields.io/badge/license-GPL--3.0-2EA44F?style=flat-square" alt="GPL-3.0" />
</p>

## 目录

- [项目概览](#项目概览)
- [安装](#安装)
- [快速开始](#快速开始)
- [传输方式](#传输方式)
- [Mac 安装 AirBridge](#mac-安装-airbridge)
- [截图](#截图)
- [系统要求](#系统要求)
- [隐私与安全](#隐私与安全)
- [构建与测试](#构建与测试)
- [文档与许可](#文档与许可)

## 项目概览

CX Drop 是一个面向 Windows 通用平台的文件传输客户端。它可以把 Windows 10 Mobile 或 Windows 电脑变成一个局域网文件中转站，也可以直接连接附近的 Android、Windows 电脑、Mac 和浏览器。

```text
                     ┌──────────────────────┐
                     │       CX Drop        │
                     │  Windows / WP 客户端  │
                     └──────────┬───────────┘
                                │
       ┌────────────────────────┼────────────────────────┐
       │                        │                        │
  HTTP 网页传输           快速分享协议                直连模式
       │             ┌──────────┼──────────┐             │
       │             │          │          │             │
    浏览器        Android    Windows      Mac         CX Drop
                  Quick     就近共享    AirBridge     浏览器
                  Share                              局域网
```

![CX Drop 传输架构](docs/images/overview.svg)

### 主要功能

| 功能 | 说明 |
| --- | --- |
| **HTTP 网页传输** | 启动本地网页服务器，让手机、电脑或平板通过浏览器上传和下载文件。 |
| **Android Quick Share** | 发现 Android Quick Share 设备，支持安全码确认、临时 Wi-Fi 和当前网络传输。 |
| **互传联盟** | 通过 BLE、Wi-Fi Direct 和加密会话连接支持互传的 Android 设备。 |
| **Windows 就近共享** | 从 WP 或 CX Drop 向 Windows 10/11 电脑发送文件。 |
| **Mac AirBridge** | 发现并连接运行 AirBridge 的 Mac；列表会标记为 `Mac · AirBridge / Quick Share`。 |
| **局域网 AirDrop** | 向普通 IPv4 局域网中公布 AirDrop 服务的 Mac 发送文件，属于实验性功能。 |
| **CX Drop 直连** | 两台 CX Drop 设备通过 Wi-Fi Direct 或同一网络互传文件。 |
| **浏览器直连** | 创建临时 Wi-Fi 和网页入口，让没有安装客户端的设备参与传输。 |

## 安装

### Microsoft Store

点击下方按钮安装正式版本：

<a href="https://apps.microsoft.com/detail/9p1qtzpwjf12?referrer=appbadge&mode=full">
  <img src="https://get.microsoft.com/images/zh-cn%20dark.svg" width="220" alt="在 Microsoft Store 中查看 CX Drop" />
</a>

也可以使用 Microsoft 提供的直接安装入口：

<https://get.microsoft.com/installer/download/9p1qtzpwjf12?referrer=appbadge>

### 从源码包安装

仓库中的侧载包位于 `CX Drop/AppPackages`。根据设备架构安装对应依赖和应用包：

- Windows 10 Mobile：使用 `arm` 依赖。
- Windows 电脑：使用 `x86` 或 `x64` 依赖。
- 安装前请退出旧版 CX Drop 的附近互传页面。
- 侧载版 `1.7.5.0` 使用独立包身份 `MasterTea.CXDrop.Sideload`，与 Microsoft Store 版和旧侧载版分开注册，但显示名称仍为 `CX Drop`。安装前建议卸载旧侧载版，避免开始菜单出现两个同名入口；应用设置不会自动迁移。
- 如果安装后显示 `Status: Ok`、`IsPartiallyStaged: False`，点击仍无反应，请在解压目录运行 `Repair-CXDropRegistration.ps1`。脚本只处理检测到的 CX Drop 孤立注册记录，并在修改前创建备份。PowerShell 执行策略阻止脚本时，可以使用：

  ```powershell
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Repair-CXDropRegistration.ps1
  ```

完整的首次使用说明见 [QUICKSHARE.md](QUICKSHARE.md#第一次用)。

## 快速开始

![CX Drop 使用流程](docs/images/workflow.svg)

### 方式一：通过浏览器传输

1. 打开 CX Drop 的 **HTTP 网页传输** 页面。
2. 点击顶部的 **启动**，记下页面显示的 IP 地址和端口。
3. 让另一台设备连接同一 Wi-Fi，在浏览器中打开该地址。
4. 浏览器可以上传文件到 CX Drop，也可以下载中转箱中的文件。
5. 传输完成后回到 CX Drop，按需保存或清理临时文件。

### 方式二：发送到附近设备

1. 打开 **☰ → 快速分享**。
2. 选择 **安卓/Windows PC/Mac 设备**。
3. 进入 **发送 → 选择文件**，然后点击 **查找设备**。
4. 选择目标设备，核对名称、协议、IP 地址和文件列表。
5. Quick Share 传输时核对两端显示的安全码，再确认发送。

### 方式三：接收文件

1. 打开 **☰ → 快速分享 → 接收**。
2. 点击 **开始接收**，保持页面在前台。
3. 在 Android、Mac AirBridge 或其他兼容设备上选择 CX Drop。
4. 在 CX Drop 中核对发送方、文件名、数量和总大小。
5. 确认后，文件会保存到设置中的临时文件夹。

## 传输方式

| 连接对象 | 推荐入口 | 典型场景 | 注意事项 |
| --- | --- | --- | --- |
| Android | 快速分享 | Android Quick Share 或互传应用 | 蓝牙用于发现和握手，文件内容通过 Wi-Fi 传输。 |
| Windows 电脑 | 快速分享 | Windows 就近共享 | 建议选择 IP 条目；电脑需要允许“附近的所有人”。 |
| Mac | 快速分享 | Mac 安装 AirBridge | Mac 会显示为 `Mac · AirBridge / Quick Share`。 |
| Mac 原生 AirDrop | 快速分享 | Mac 在普通局域网公布 AirDrop 服务 | 当前为实验性局域网功能，暂不支持 AWDL-only 发现。 |
| 浏览器设备 | 其他设备 → 浏览器直连 | iPhone、Android、Mac 或没有 CX Drop 的电脑 | 需要加入临时 Wi-Fi 或使用同一局域网。 |
| CX Drop 设备 | 其他设备 → CX Drop 直连 | 两台 CX Drop 之间互传 | 双方都要保持传输页面打开。 |

### 文件和设置

- 每批最多发送 100 个文件。
- 接收文件默认受到单文件大小限制，可在设置中调整；设为 `0` 表示不限制。
- 文件在接收完成前会暂存在临时文件夹，重要文件请及时另存。
- 支持图片缩略图和常见文件类型图标。
- 可在 **设置 → 对其他设备显示的名称** 中使用设备名、账户名、CX Drop 或自定义名称。
- HTTP 网页传输和快速分享是两个独立入口，待发送列表会在当前应用会话内保留。

## Mac 安装 AirBridge

AirBridge 让 Mac 出现在 Android 和 CX Drop 的 Quick Share 设备列表中。CX Drop 会读取 Quick Share 的 Laptop 设备类型，并把它显示为 Mac，避免与手机条目混淆。

### 一键安装

在 Mac 的“终端”中执行官方安装命令：

```bash
curl -fsSL https://raw.githubusercontent.com/sunkaramahesh09/airbridge/main/install.sh | bash
```

项目地址：<https://github.com/sunkaramahesh09/airbridge>

### 使用步骤

1. 安装 AirBridge。
2. 打开“访达 → 隔空投送”，临时允许“所有人”发现。
3. 确保 Mac 的 Wi-Fi 和蓝牙已开启，并允许本地网络访问。
4. 让 Mac 和 WP 连接同一可信 Wi-Fi。
5. 在 CX Drop 进入快速分享并点击 **查找设备**。
6. 选择标有 `Mac · AirBridge / Quick Share` 的条目，核对名称和地址后发送。

如果设备没有出现，请保持访达的隔空投送窗口打开，检查访客网络隔离、VPN 和防火墙。也可以在 Mac 终端运行：

```bash
airbridge doctor
```

AirBridge 的安装脚本来自第三方项目。执行前请根据自己的安全要求查看脚本内容和项目来源。

## 截图

下方截图展示了 CX Drop 的网页传输页面、桌面版界面和 Windows 10 Mobile 界面。

<table>
  <tr>
    <td align="center">
      <img src="https://github.com/user-attachments/assets/7704bf75-239a-42e6-83e8-ce23eb63e4fc" width="160" alt="iPhone Safari 网页传输界面" /><br />
      <sub>iPhone Safari · 网页传输</sub>
    </td>
    <td align="center">
      <img src="https://github.com/user-attachments/assets/7becb868-0547-4835-8024-b4a697247c07" width="420" alt="Windows 浏览器网页传输界面" /><br />
      <sub>Windows 浏览器 · 网页传输</sub>
    </td>
  </tr>
  <tr>
    <td align="center">
      <img src="https://github.com/user-attachments/assets/3df8e927-1cac-4d08-9c4b-8e4dad8d26e5" width="220" alt="Windows 桌面 UWP 界面" /><br />
      <sub>Windows 桌面 · UWP 客户端</sub>
    </td>
    <td align="center">
      <img src="https://github.com/user-attachments/assets/77500ccd-0f00-4b50-ae66-ea65d3bbf7cc" width="190" alt="Windows 10 Mobile 界面" /><br />
      <sub>Lumia 930 · Windows 10 Mobile</sub>
    </td>
  </tr>
</table>

## 系统要求

| 项目 | 要求 |
| --- | --- |
| UWP 客户端 | Windows 10 版本 10586 或更高版本 |
| 架构 | ARM、x86、x64；具体功能取决于设备的蓝牙和 Wi-Fi 能力 |
| Windows 电脑 | Windows 10/11；Windows 就近共享需要系统开启对应功能 |
| 浏览器 | 现代浏览器；网页传输也兼容部分旧版 WebView、IE11 和 EdgeHTML |
| Android | 系统 Quick Share 或支持对应协议的互传应用 |
| Mac | AirBridge，或在普通 IPv4 局域网中公布 AirDrop 服务 |
| 网络 | 推荐同一可信 Wi-Fi；访客网络、VPN 和客户端隔离可能阻止发现或连接 |

Windows Phone 8.1、Windows 10 10240 不在支持范围内。无线功能需要硬件、驱动和系统 API 支持，旧设备可使用网页传输或浏览器直连。

## 隐私与安全

- CX Drop 的网页、局域网和快速分享功能主要面向同一可信网络，不提供云端中转。
- HTTP 网页传输和局域网直连应只在可信网络使用，文件内容取决于当前连接的安全性。
- Quick Share、互传联盟和 Windows 就近共享会使用协议自身的握手、加密或系统确认流程。
- 发送前请核对设备名称、协议、IP 地址和安全码。附近设备可能使用相同名称。
- 接收文件会先进入临时文件夹，拒绝、取消和失败传输会尽力清理未完成文件。
- 应用不提供账户信任、联系人白名单或自动接收。请保持接收页面在前台并确认每次请求。

## 构建与测试

需要 Visual Studio 2022 UWP 工作负载、Windows SDK 10.0.19041.0、.NET Framework 4.8 和 NuGet 还原支持。

### 构建应用和 AppxBundle

在包含 `CX Drop` 和 `Tests` 的仓库根目录执行：

```powershell
MSBuild.exe 'CX Drop\CX Drop.csproj' /t:Restore /p:Configuration=Debug /p:Platform=x64
MSBuild.exe 'CX Drop\CX Drop.csproj' /t:Build /p:Configuration=Debug /p:Platform=x64 /p:DebugSymbols=false /p:DebugType=None
```

项目配置会生成三架构安装包，输出在：

```text
CX Drop\AppPackages\CX Drop_版本号_Debug_Test\
```

### 运行协议回归测试

```powershell
MSBuild.exe 'Tests\NearbySmoke.proj' /t:Test /verbosity:minimal
```

测试覆盖 HTTP/局域网直连、Quick Share 帧、DNS-SD/mDNS、Android 入站、Windows 就近共享、AirDrop 解析、文件校验、取消清理和待发队列。

真实 Android、Windows Phone、Mac 无线链路、蓝牙广播、Wi-Fi Direct 组网和不同品牌设备仍需要实体设备复测。

## 文档与许可

- [Quick Share、Windows、Mac 和真机验证说明](QUICKSHARE.md)
- [CX Drop 直连和浏览器直连说明](NEARBY.md)
- [AirBridge 项目](https://github.com/sunkaramahesh09/airbridge)
- [Microsoft Store](https://apps.microsoft.com/detail/9p1qtzpwjf12?referrer=appbadge&mode=full)

CX Drop 按 [GNU GPL v3](LICENSE.txt) 分发。项目包含来自相关开源协议实现的适配代码，具体来源和许可证见 [QUICKSHARE.md](QUICKSHARE.md#源码与构建) 及仓库中的许可证文件。

## 反馈

报告问题时请附上：

1. Windows 或 Windows Phone 系统版本；
2. 两端设备型号和连接方式；
3. 最后显示的阶段、提示和错误码；
4. 是否能通过 HTTP 网页传输完成同一文件的传输。

请不要在公开 issue 中提供临时 Wi-Fi 密码、安全码、公网地址或私人文件名。
