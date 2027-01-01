# CX Drop · 1.6.1

## 选择设备

进入「☰ → 快速分享」，右上角只有两个选项：

- **安卓/Windows PC/Mac 设备**（默认）：发送时同时查找 Android Quick Share、互传联盟、Windows 就近共享和局域网 AirDrop（实验性），列表中标明协议。AirBridge 的 Mac 会根据 Quick Share 的 Laptop 设备类型单独标记为 `Mac · AirBridge / Quick Share`，避免显示成手机；发送页提供「Mac 安装指引」。当前网络可达的设备排在蓝牙设备前。同名、不同协议的条目分别显示。接收页支持 Android 和 Mac Quick Share，先收到有效连接的协议接管本次会话。某个协议不可用时，其他协议仍可工作。
- **其他设备**：在页面内选择「CX Drop 直连」（默认）、「浏览器直连」或「局域网直连」。直连时让对方在 CX Drop 开始接收；浏览器直连可让对方扫码；局域网直连可选择同网设备。详情见 [NEARBY.md](NEARBY.md)。

手动指定：在 **☰ → 设置 → 快速分享 → Android 设备** 选「自动选择」「仅 Quick Share」或「仅互传联盟」，点「保存设置」。选「仅 Quick Share」时还可指定网络。主页面和系统分享窗口均使用保存的设置。这些选项只控制安卓协议，发送时仍会查找 Windows 电脑和 Mac。

**显示名称**：在 **☰ → 设置 → 快速分享 → 对其他设备显示的名称** 选择「设备名称」（默认）、「账户名称」、「CX Drop」或「自定义」。核对预览后点「保存设置」。只有选择账户名称时才读取账户信息。无法获取名称时显示 `CX Drop`。不希望附近的人看到真实姓名时，请选「CX Drop」或自定义别名。

下次打开快速分享、系统分享窗口或启动网页服务器时使用新名称。局域网列表另附四位临时编号；Windows 直连的系统发现列表仍由系统提供名称，收件确认会显示发送方设置的名称。互传联盟蓝牙广播最多显示 16 个 UTF-8 字节，发送请求中保留完整名称。

点左上角 **☰** 打开导航菜单。**HTTP 网页传输** 和 **快速分享** 是两个同级页面，设置在菜单底部。窗口宽度达到 600 个有效像素时，左侧常驻图标栏；窄屏点 ☰ 后在内容上方展开。切换时如果网页服务器还在运行或有文件正在传输，应用会询问是否停止。

**默认启动页面**：应用默认打开「HTTP 网页传输」。在 **☰ → 设置 → 默认启动页面** 中可改选「快速分享」，点「保存设置」后，下次启动应用时生效。从后台返回会保留当前页面。恢复默认设置后，启动页面会重置为「HTTP 网页传输」。

## 文件列表和设置

- **HTTP 网页传输**：在顶部启动或停止服务器，点标题栏右侧刷新列表。底栏可以添加文件、打开文件夹和快速发送；「…」里可以保存、删除选中文件或清空临时文件。
- **快速分享**：点「发送 → 选择文件」，核对缩略图或类型图标、文件名、大小和修改时间。点「已选择 X 个文件」同一行右侧的「查找设备」。底栏可追加、清空或通过「…」重新选择。清空待发或移除一项不会删除源文件。
- **保留待发列表**：本次应用会话内，切换到 HTTP、设置或接收页再回来仍保留选择。从 HTTP 点「快速发送」会追加文件，同一个文件不会重复添加。浏览器的纯接收模式不公开待发文件。系统分享窗口有自己的独立列表。
- **传入请求**：开启接收后，收到有效文件请求时会显示系统通知。点通知回到应用核对并确认，拒绝、断开或超时会清理提示。系统挂起应用时连接会结束。
- **操作单个文件**：点文件行查看详情，长按、右键或点行末「…」打开操作菜单。可选择打开方式，在支持的窗口里还可以调用系统共享。接收完成后也有文件列表，点「查看文件」进入 HTTP 列表管理副本。
- **设置**：在同一页上下滑动，点开关显示对应的定时或磁贴选项。点时间按钮选择时刻；文件夹路径可换行。调整后点底部保存。更改磁贴开关和文件夹时立即生效。

## 在其他应用里分享文件

在照片、文件资源管理器等应用中选择文件，点系统的「分享 → CX Drop」。先核对文件数量和名称，选择以下一种方式：

| 方式 | 适合什么情况 | 选择后会发生什么 |
| --- | --- | --- |
| 传输至安卓/Windows PC/Mac 设备 | 安卓 Quick Share、互传联盟、Windows 系统就近共享或 Mac 局域网 AirDrop | 直接开始查找。核对接收方名称和协议；Quick Share 还需核对安全码。 |
| 分享给其他设备 | Windows 设备、浏览器或其他 CX Drop 客户端 | 带入本次选择，默认 CX Drop 直连。可在页内改选浏览器直连或局域网直连。 |
| 创建 HTTP 服务器 | 让其他设备自行下载 | 先复制到网页文件夹，随后打开 HTTP 网页传输并请求启动服务器。若已运行则刷新列表。在同一网络用浏览器访问显示的地址。网页也会列出该目录里的其他文件。 |

- 取消选择不会导入。HTTP 复制过程中可以取消；超限、权限和读取错误会给出提示。若系统不允许从分享窗口切回应用，请从应用列表打开 CX Drop，在 HTTP 网页传输中点「启动」。
- 系统分享支持以文件形式交给 CX Drop 的照片、视频、文档等。文件夹、纯文字、链接和只有位图数据的分享不支持。来源应用必须提供 StorageItems。
- 设备分享只读取所选文件，不会复制到 HTTP 目录。在设备查找页点返回键可以改选 HTTP。发送中请先取消传输再切换。HTTP 文件列表中也能勾选文件，用底部「快速发送」带到快速分享页。

### 建议真机复测

1. 从系统照片应用分享一张照片到 CX Drop，点「取消」，确认 HTTP 列表未新增文件。
2. 再次分享，选 HTTP，检查导入成功、同名另存和网页端下载。分别测试 CX Drop 尚未启动和已打开的情况。
3. 从文件管理器分享视频，选「传输至安卓/Windows PC/Mac 设备」，在 Android 上确认收到，检查 HTTP 列表没有新增该视频。再选「分享给其他设备」，依次验证三种连接方式。
4. 用 ☰ 菜单来回切换两页，试一次运行中的 HTTP 服务器，确认点「留在此页」后仍可访问原网页。
5. 在 4 寸 Lumia 上选择长文件名照片、视频和空文件，检查方向切换、长按菜单、详情、移除和再次添加。核对「移除」后源文件仍在。再接收一批文件检查图标和文件大小。
6. 设置页打开定时和自动停止，选择目录名较长的文件夹；上下快速滑动，在横屏和竖屏下分别选择时间、保存并重新进入，确认单位和时间正确。检查大字号、深浅色及高对比度。

## 从 Lumia 发到 Mac：局域网 AirDrop（实验性）

仅支持单向发送。目标是让 Mac 系统直接接收，无需中转电脑或安装接收应用。**要求 Mac 在普通局域网公布并接受 AirDrop 服务。** 尚未在 Lumia 和原生 macOS 上验证；如果 Mac 仅使用苹果的 AWDL 接口，CX Drop 无法发现它。此功能不提供 AWDL、Wi-Fi Aware、仅限联系人、AirDrop 验证码或 iPhone/iPad 支持。

1. 两端接入同一可信 IPv4 子网，开启蓝牙和 Wi-Fi，保持解锁并靠近。Mac 打开「访达 → 隔空投送」，临时允许「所有人」发现。若系统提供限时选项，在有效期内操作。
2. 在 Lumia 进入「快速分享 → 发送」，先选一张小照片，点「查找设备」。从系统分享窗口也可选「传输至安卓/Windows PC/Mac 设备」。只有通过 Bonjour 找到 `_airdrop._tcp.local.` 且 `/Discover` 返回有效名称的设备才会列出。
3. 选择标有「AirDrop（实验性）」的条目，核对 Mac 名称、IP 和文件清单，点「发送」。如果 Mac 弹出隔空投送提示，核对发送方后接受。先检查 Mac 上的文件，再试拒收、中文文件名、多文件和中途取消。用完恢复原来的可见范围。

**找不到 Mac：** 检查访客网络隔离、VPN、组播 UDP 5353 和 Mac 防火墙的入站规则。部分旧系统可以尝试让 Mac 通过网线接入同一路由器，保持 Wi-Fi、蓝牙开启。在 Mac 终端用 `defaults read com.apple.NetworkBrowser BrowseAllInterfaces` 记下原值。可选试验：`defaults write com.apple.NetworkBrowser BrowseAllInterfaces -bool true`，重新启动访达后再试。该偏好影响浏览行为，不能保证系统开放接收端口，现代 macOS 可能忽略它。原先无此项时用 `defaults delete com.apple.NetworkBrowser BrowseAllInterfaces` 撤销；原来为假则改回 `-bool false`。仍搜不到时可直接使用「其他设备 → 浏览器直连」。

**传输与隐私：** 发送查找期间尝试广播不含联系人信息的 BLE 提示，硬件无法广播时仍查询局域网。发现阶段不发送显示名称或文件清单。确认后通过新 TLS 1.2 连接向同一证书的设备发出 `/Ask`，收到同意后才以分块方式上传 DVZip/CPIO 数据。首次发现无法认证 Apple 身份，兼容服务也可自报同名。请只在可信网络使用。最多 100 个文件，每个小于 4 GiB；同名文件请分开发送，避免 `._` 开头的名称。收到 `/Upload` 成功响应才报告完成。断线后请先检查 Mac 下载目录。

## 从 WP 发到 Windows 电脑（实验性）

如果电脑已安装 CX Drop，x86/x64 桌面版可在「快速分享 → 安卓/Windows/Mac」的发送或接收页点击「就近共享设置」，直接打开本机的 Windows 设置。窄窗口只显示齿轮图标，Lumia 上隐藏此按钮。

1. 电脑使用 Windows 10 1803 或更新版本、Windows 11 的系统就近共享，无需安装 CX Drop。Windows 11 在「设置 → 系统 → 就近共享」选择「附近的所有人」；Windows 10 在「设置 → 系统 → 体验共享」开启就近共享并选择相同的接收范围。暂不支持「仅我的设备」。
2. 打开两端蓝牙，建议同时连接允许设备互访的同一专用网络。WP 打开「☰ → 快速分享 → 发送 → 选择文件」，点「查找设备」。系统照片或文件管理器也可用「分享 → CX Drop → 传输至安卓/Windows PC/Mac 设备」。
3. 点电脑名称下标有「Windows 就近共享」的条目。同一电脑可能分别显示 IP 地址和蓝牙地址尾号，优先尝试 IP 条目。蓝牙方式通过 RFCOMM 传文件，不会中途切换到 Wi-Fi。WP 端蓝牙方式需要 14393 起的相关 API、硬件和驱动支持，系统可能要求配对。
4. 如果只有蓝牙条目或搜不到电脑，在设备列表下方输入电脑的 IPv4 地址，点「连接」。在电脑「设置 → 网络和 Internet」中查看与手机同一局域网的 Wi-Fi 或以太网属性。只支持同一子网，不能填 VPN 地址、网关或公网出口地址。Windows 可能不返回电脑名，手动连接时请在发送前对照电脑核实 IP。
5. 核对设备和文件清单，在 WP 点「发送」，在电脑的系统通知中选择保存。等待电脑返回完成回执再离开。若停在「等待电脑保存回执」，重试前先查看电脑的保存目录。传输结束后可恢复原来的接收范围。

每次最多选 100 个文件。MS-CDP 会话加密并验证签名和消息完整性。公开共享没有账户信任或四位核对码，附近设备可以使用相同名称，请只在可信环境中发送。局域网发现表示电脑提供 CDP 服务，能否接收文件还取决于系统设置。找不到电脑时，检查蓝牙、网络隔离、系统通知和就近共享范围；单一网络可能不允许 UDP 5050 发现或 TCP 5040 连接。

**错误 80072743（网络不可达）**：先看所选条目。蓝牙尾号表示使用 RFCOMM，电脑的专用网络设置不会改变这条连接。可先配对，或重新查找并选择 IP 条目。若 IP 条目也失败，确认手机和电脑处于同一子网，检查访客 Wi-Fi、客户端隔离和 VPN 是否阻止本地互访。手动输入地址可以跳过 UDP 发现，仍需 TCP 5040 可达。应用仅在建连时对网络或主机不可达重试一次，不会自行切换到同名的其他设备。

**验证边界**：本机 Windows 原生服务已通过 UDP 发现、TCP 加密握手、通知确认、分块传输、保存和完成回执测试。保存的 3 MiB + 19 字节测试文件与源文件 SHA-256 一致。Windows 在文件清单后可能发送 4 字节的 MS-CDP ReliabilityResponse（类型 6），发送端处理后继续等待文件请求。独立的开源接收端另测中文文件名、多文件和拒收。Lumia 跨设备局域网与 RFCOMM 传输仍需真机验证。建议先用小照片，记录双方系统版本、连接方式、出错阶段和错误码。

## 互传联盟（实验性）

在 **☰ → 快速分享** 使用默认的 **安卓/Windows PC/Mac 设备**。如需限定安卓协议，在设置中选「仅互传联盟」。打开两边的蓝牙和 Wi-Fi，保持应用在前台。此方式使用 BLE 发现、GATT 加密交换临时 Wi-Fi 参数、Wi-Fi Direct 和 WSS/HTTPS 传文件，连接时可能离开原来的 Wi-Fi。没有四位安全码，请只在确定对方身份时确认。

- **发到 Android**：对方开启系统互传或 CatShare 接收。选照片或文件，点「查找设备」，核对名称后发送，对方尽快点接收。也可在系统照片或文件管理器中选「分享 → CX Drop → 传输至安卓/Windows PC/Mac 设备」。需要 Windows 10 1703 起的 BLE 中心角色和 Wi-Fi Direct 组主。只向提供加密公钥的接收方发送网络参数。若 Windows 尚未分配组主地址或无法读取组接口 MAC，使用 CatShare 的占位 MAC；要求真实 MAC 的机型可能连接失败。
- **从 Android 收**：点「接收 → 开始接收」。桌面 Windows 可由 Android 系统 Quick Share 搜索；Windows 10 Mobile 由于缺少标准 BLE 服务数据广播，OnePlus、vivo 等手机的系统互传无法发现它，需使用带补丁的 CatShare。补丁客户端只显示 `CX Drop XXXX`，请核对接收页提示中的四位编号；在 CX Drop 尽快确认加入临时网络，再核对发送方、首个文件名、总数和大小后接收。CatShare 建连只等待约 10 秒。按设置的单文件限额接收，每批最多 100 个文件，暂存 ZIP 和解压后的文件都需要空间；成功后在临时文件夹查看，重名自动另存。
- **接收端限制**：需要 BLE 外设角色。Windows 10 1903 起使用系统 GATT 服务数据广播，是否能完整发布取决于驱动和广播空间。Windows 10 Mobile 没有该广播接口，原版 Android 系统互传（包括 OnePlus/vivo）无法按标准广播发现它。支持 GATT 外设的 1703/1709 设备可用 [CatShare 扫描补丁](Tests/CatShare-Mobile.patch)：在下方指定的 CatShare 源码根目录执行 `git apply <补丁绝对路径>` 后自行编译安装 Android 版。补丁只增加对 CX Drop 临时服务 UUID 的识别。只有 BLE 中心角色的设备只能发送。
- **发现后未能传输**：请记录提示中的阶段和错误码。「交换互传蓝牙参数」失败时，请让对方重新开启互传并保持接收页打开。「等待对方加入 Wi-Fi 直连」失败时，检查双方 Wi-Fi，关闭本机移动热点。若停在「等待对方连接互传服务」，请记录接收方是否已加入临时网络。请勿提供临时密码或私人文件名。
- **验证范围**：加密邀请从 259 字节缩至 243 字节（五位端口），可在 ATT MTU 为 247 时一次写入。更小的 MTU 仍取决于对方能否处理长写入。回环测试覆盖 TCP 先于直连地址通知到达、双方地址核对、WSS 协商、HTTPS ZIP 收发、PNG 照片、多文件、空文件、重名、拒收、路径和大小校验。仍需实机验证蓝牙广播、Android 发现、组网、移动版补丁和各品牌系统互传的兼容性。

协议参考 [kmod-midori/CatShare](https://github.com/kmod-midori/CatShare/tree/034a52b67fd1a5834c9cb3de2656dc244f3c3b3b)（[MIT，Copyright 2025 Midori Kochiya](https://github.com/kmod-midori/CatShare/blob/034a52b67fd1a5834c9cb3de2656dc244f3c3b3b/LICENSE)），实现 v1 文件传输。新增 NuGet 依赖 `Portable.BouncyCastle 1.8.5`（适配旧 UWP 的 netstandard1.3，用于 GATT 参数和 TLS 服务端），运行测试前先还原应用工程依赖。

## 从 Android 接收

在 Windows 10 Mobile 打开 **☰ → 快速分享 → 接收 → 开始接收**。Android 系统 Quick Share 不能发现 Windows 10 Mobile；需要带 CX Drop 扫描补丁的 CatShare 才能接收。两端都要保持在前台。

本版已在 Windows 上测试文件导入、回环互传和模拟发件端，并静态检查页面入口、Android 页脚及事件绑定。系统分享窗口、页面显示、滚动流畅度及无线互传尚需在真机复测。

## 第一次用

1. 解压安装包，按《安装说明》安装「CX Drop」。Windows 10 Mobile 使用 `Dependencies\arm` 下的依赖。本版侧载包使用包名 `MasterTea.CXDrop.Sideload`、发布者 `CN=MasterTea`、版本 `1.7.5.0`，与 Microsoft Store 版和旧侧载版分开注册。安装前建议卸载旧侧载版；应用设置不会自动迁移。如果安装后点击没有反应且包状态正常，请在解压目录运行 `powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Repair-CXDropRegistration.ps1`，再从当前用户会话启动应用。复测时先退出旧版的附近互传。
2. 关闭 CX Drop 主界面的网页服务器，打开两台手机的 Wi-Fi 和蓝牙，解锁屏幕。部分系统还需要开启位置信息或授予附近设备权限。
3. 在 WP「☰ → 快速分享」右上角确认显示「安卓/Windows/Mac」。网络默认「自动选择」。系统询问 Wi-Fi 权限时允许访问。每次查找或等待最长 3 分钟。

### 从 WP 发到 Android

Android 打开快速分享接收页，可见性临时设为「所有人（10 分钟）」。在 WP 点「发送 → 选择文件」，或从 HTTP 列表勾选后点「快速发送」。核对待发列表，点文件数量右侧的「查找设备」。从系统分享窗口选择「传输至安卓/Windows PC/Mac 设备」则会直接查找。等 Android 名称出现后点选。若 WP 请求建立临时 Wi-Fi，确认是自己的设备后允许。**两边显示的四位安全码一致，再在 WP 允许发送并在 Android 点接收。** 如果 Android 未显示安全码或显示不同数字，请取消重试。接收后在 Android 的通知或下载目录查看文件。

### 从 Android 发到 WP

在 WP 点「接收 → 开始接收」，记住接收页显示的名称。在 Android 的相册或文件管理器选择文件，点「分享 → 快速分享」，选择这个名称。WP 可能先请求连接或创建临时 Wi-Fi。核对两端的四位安全码和文件清单后点「接收」。

返回 CX Drop 主列表查看文件，保存在设置指定的临时文件夹中。重名自动另存。单次最多 100 个文件，默认每个文件上限 100 MB，可在设置中调整，设为 0 可取消大小限制。保存前会先暂存整批文件，手机需要足够空间。需要长期保留的文件请另存。文字、网址、联系人和应用分享暂不支持。

## 在外面只有两台手机（Android Quick Share）

| WP 连接方式 | 操作与适用场景 |
| --- | --- |
| 自动 | 优先点选当前网络可达的设备。也会尝试用蓝牙发现和握手，协商由 Android 或 WP 创建临时 Wi-Fi。无需预先连接路由器、填 IP 或扫码。切换时可能暂时离开原来的 Wi-Fi。 |
| 本机创建临时 Wi-Fi | WP 选择发送或等待接收后，会显示本次网络名和随机密码。Android 在 Wi-Fi 设置里手动加入，提示无互联网时选择保持连接。返回 Android 快速分享继续收发。无需打开浏览器。 |
| 仅使用当前网络 | 若 WP 无法建网，可先开启 Android 个人热点，让 WP 加入，再用此模式。两台设备已有可互访的 Wi-Fi 时也可直接使用。部分机型的个人热点会限制组播或快速分享。 |

自动模式会根据硬件和系统选择可用方式。所有连接都需要对方确认。**蓝牙只参与发现和会话协商，文件内容只在 Wi-Fi 或当前本地网络上传输。** 文件清单中可能包含文件名、类型和大小。切网失败会结束传输，即使是空文件或一字节文件也没有蓝牙传输路径。应用会停止本次创建的临时网络，或尝试断开它加入的临时网络。原有 Wi-Fi 是否自动恢复取决于系统。

### Android 出现红色叹号时

先看 WP 屏幕最上方的提示。长按或选中可复制。请保留失败阶段、提示和括号里的错误码，以及是否看到安全码、是否已经点了接收。

| WP 最后显示 | 下一步 |
| --- | --- |
| 仍在等待接收 | 核对 Android 点选的名称是否与接收页一致。若重名，可改用自定义名称后重新分享。 |
| 建立加密连接 / 交换设备信息 / 切换 Wi-Fi | 先用「设置 → 快速分享 → 仅 Quick Share → 本机创建临时 Wi-Fi」复测。若这个方式成功，请记录自动模式停在哪一步。 |
| 读取文件清单 / 确认收件 | 用文件管理器只选一张小照片，检查大小限制，60 秒内确认。 |
| 回复接收请求 / 接收文件 / 保存文件 | 记录最后的进度和错误码。检查可用空间、临时文件夹权限。若 WP 已提示成功，先点「查看文件」核对，再决定是否重发。 |

### 其他问题

- **WP 能发却搜不到 WP**。部分 Lumia 只支持蓝牙中心角色，不能发布 GATT 服务。先用「本机创建临时 Wi-Fi」，再从 Android 的分享菜单选择 WP。
- **能看到名字，切换 Wi-Fi 失败**。有些 Android 机型只给出 WPS PIN、特定频段或厂商专用连接方式。试用手动加入的临时 Wi-Fi，或用「仅使用当前网络」。只打开任意厂商的互传应用并不一定会启用 Google Quick Share。
- **同一 Wi-Fi 也搜不到**。退出查找后再开始一次，确认两端保持前台，网络允许设备互访和 mDNS 组播。访客网络、热点隔离、VPN 或驱动限制都可能使发现失败。
- **显示“未收到结束确认”**。发送方已经写完数据，未收到对方的会话结束应答。请在接收端检查文件后再决定是否重发。返回、挂起、连接中断或拒绝确认会结束当前会话，未完成的暂存文件会尽力清理。

### 建议的真机验证顺序

1. 尽量保持上次出现红色叹号时的网络条件，从 Android 向 WP 发一张小照片。记录两端能否显示相同的安全码、是否出现 Wi-Fi 提示及最终提示。点「查看文件」检查大小和内容。
2. 成功后再试反方向、同名文件和大一些的视频。拒绝一次传输，检查没有新增文件。
3. 如果自动模式失败，改用 WP 临时 Wi-Fi，重复两个方向。这样可以判断问题发生在无线发现、建网还是文件会话。记录两台手机型号、系统版本和最后一条提示即可，请勿公开临时密码、安全码及私人文件名。

## 系统与验证范围

| 项目 | 本版范围 |
| --- | --- |
| 系统 | Windows 10 Mobile、Windows 10，系统最低版本 10586。Windows Phone 8.1 不适用。ARM、x86、x64 三种架构。 |
| 蓝牙 | 14393 起尝试经典蓝牙可见设备名和 RFCOMM 发起端。15063 起按能力启用 BLE 扫描和 GATT 外设广播。旧版可用当前网络和受驱动支持的临时 Wi-Fi。 |
| 协议 | DNS-SD / mDNS、FE2C 发现提示、FEF3 广播与 GATT、Weave 分片、RFCOMM、Nearby Connections v1、UKEY2、加密消息和 Wi-Fi 热点或带密码的 Wi-Fi Direct。无需 Google 账号登录，不提供联系人信任或自动接收。 |
| Windows 就近共享 | 仅发送。BLE 广播与同网 IPv4 发现、RFCOMM 或 TCP 连接、MS-CDP v3 加密会话、NearShare v1 文件清单、分块读取和完成回执。默认测试覆盖广播过滤、同名设备、协议选择、签名和消息校验、文件请求范围和取消消息。独立接收端另测单文件、多文件和拒收。 |
| 局域网 AirDrop | 默认测试覆盖 mDNS 过滤、同名路由、二进制 plist、响应长度、分块响应、读取中断、同名文件与准备时取消。独立开源接收端另测单文件、多文件、拒收、证书变化。未测试 Mac 原生弹窗、蓝牙广播和跨设备发现。 |
| 本地验证 | `Tests/NearbySmoke.proj` 默认 56 项，含 Windows 子网、握手和传输状态消息、手机 XAML 和取消清理、名称回退与中文截断、协议并存和单次会话互斥。互传测试覆盖广播解析、联盟设备主广播与扫描响应的分段重组、加密邀请长度、直连地址核对、模拟 Android 控制帧、WSS/HTTPS 多文件收发、拒收和路径校验。待发队列覆盖同名不同文件、重复添加、清空、快照独立和只接收模式隔离。文件处理覆盖原文件引用、目录与空选择拒绝、限额、重名、空文件和中途取消。Android 格式模拟发件测试覆盖空探测连接、附件详情、旧式回执、等待确认时保活、不同编号、未指定长度、续传位置回复、安全断开和编号中途变化的回滚。覆盖设备名与隐藏过滤、Base64URL 和原始蓝牙广播头、五个 GATT 槽位、分片错序、蓝牙拒绝文件帧、双向模拟切网、四位码、拒收、超限、中断清理、重名和空文件。 |
| 无线实测 | 模拟切网以软件传送 Weave 分片，用真实 WinRT 回环 TCP 收发文件。LiveDrop 互测使用原版会话源码，双方共享部分协议实现。Android 原生兼容性、真实无线链路、真机安装、速度和续航仍待验证。 |

## 源码与构建

本包包含对应源码和 GPLv3 许可。构建直接使用 `CX Drop/Package.appxmanifest` 中的名称、发布者、版本和手机产品 ID，使用项目配置的签名证书。分发包中仅包含公开证书。原有点选直连、同网和浏览器使用方法见 [NEARBY.md](NEARBY.md)。

使用 Visual Studio 2022 的 UWP 工作负载、Windows SDK 10.0.19041.0、.NET Native 和桌面 MSBuild。在包含 `CX Drop` 与 `Tests` 的源码根目录下执行以下命令。先还原 NuGet 包。编译自己的安装包需要使用与自己的清单发布者一致的证书签名。

```powershell
MSBuild.exe 'CX Drop\CX Drop.csproj' -restore -t:Build -p:Configuration=Release -p:Platform=ARM -p:AppxBundle=Never -p:AppxPackageSigningEnabled=false -p:GenerateAppxPackageOnBuild=true
MSBuild.exe 'Tests\NearbySmoke.proj' -nologo -v:normal
```

将 `ARM` 改为 `x86` 或 `x64` 可构建对应架构。原脚本 `Tests\BuildQuickPreview.ps1` 已改为直接按项目清单和签名配置生成三架构侧载包，运行前须配置与发布者匹配的证书。`Tests\NearbySmoke.proj` 默认不需要无线硬件。需要复现 LiveDrop 互测时，检出下列 LiveDrop 提交，加入 `-p:LiveDrop=该仓库的绝对路径`。

复现 NearShare 独立接收端测试：安装 .NET 9 SDK，检出 [nearby-sharing/android v1.9.5](https://github.com/nearby-sharing/android/tree/cade0ab7b6f69f2b478f5e6b6e3ff8e0f69ec20f)，运行 `MSBuild.exe 'Tests\NearbySmoke.proj' '-p:NearShareRoot=该仓库的绝对路径'`。`Tests/NearSharePeer` 只监听本机回环地址，按次使用临时端口。测试工程的依赖不会打入 WP 应用。

复现 Windows 原生回环测试：本机就近共享设为「附近的所有人」，在 PowerShell 中设置 `$env:CX_NEARSHARE_NATIVE='1'` 后运行测试工程。增加两项检查：从临时端口向 `127.0.0.1:5050` 发送 UDP 发现请求，以及在 `127.0.0.1:5040` 上打开 NearShare 通道。测试不提交文件清单。结束后可恢复接收范围并执行 `Remove-Item Env:CX_NEARSHARE_NATIVE`。

手动验证原生保存：单独设置 `$env:CX_NEARSHARE_NATIVE='send-test-file'` 后运行测试工程，在本机 Windows 通知中接受来自「CX Drop Test」的 `CX-Drop-Test-*.bin`，点「保存」。测试检查完成回执，并打印源文件 SHA-256，供使用 `Get-FileHash` 对照已保存的文件。完成后执行 `Remove-Item Env:CX_NEARSHARE_NATIVE`，按需删除保存的测试文件。

复现 AirDrop 独立接收端测试：使用 Python 3.12 和 OpenSSL 3，检出下列 AirDrop-for-Everything 提交，运行 `MSBuild.exe 'Tests\NearbySmoke.proj' '-p:AirDropRoot=该仓库的绝对路径'`。若 `python` 或 `openssl` 不在 PATH，可设置环境变量 `CX_PYTHON`、`CX_OPENSSL` 为对应可执行文件的绝对路径。`Tests/AirDropPeer.py` 在回环接口启动参考接收端，用临时证书验证两次 TLS 连接及文件内容。两个独立接收端参数可以同时传入，共计 63 项；再启用 Windows 原生回环测试共 65 项。

## 许可与来源

本预览基于 [Master-Tea/CX-Drop-Core](https://github.com/Master-Tea/CX-Drop-Core)，按随附的 [GNU GPL v3](LICENSE.txt) 分发。下列修改日期为 2026-12-19。

- [RetiredLake/LiveDrop](https://github.com/RetiredLake/LiveDrop/tree/ce641ccca3060d188fcf342f5b3ee9b78ed82f21)，GPL-3.0，原作者及贡献者。`QuickShare/LiveDrop` 适配其 P-256、UKEY2 安全消息、Protobuf、Quick Share 帧、DNS-SD、mDNS、BLE 提示和套接字代码。`QuickSession.cs`、`QuickFiles.cs` 参考其会话实现，接入 CX Drop 的文件选择、确认、限额、暂存和取消逻辑，增加蓝牙控制通道、切换 Wi-Fi 和文件路径限制。
- [kyujin-cho/Bada](https://github.com/kyujin-cho/Bada/tree/8f92b7a2a85ee5747a114ed12bef3ac1cd57bdc3)，Bada contributors，GPL-3.0-or-later。参考其 Nearby 协议定义、设备名、BLE 服务数据、Weave 与带宽升级消息。
- [ignotusbucius/open-quickshare](https://github.com/ignotusbucius/open-quickshare/tree/bb35ca08571252f56d5ad50ad048453976ccd614)，Martin Andre 与贡献者，GPL-3.0。参考 BLE 服务字段、握手、建网角色协商和先前通道关闭时序。协议字段另见 [Google Nearby](https://github.com/google/nearby) 的 `offline_wire_formats.proto` 和 `ble_frames.proto`。
- 2026-12-26：`QuickShare/Cdp*.cs` 和 `QuickShare/NearShare*.cs` 参考 [微软 MS-CDP 规范](https://learn.microsoft.com/openspecs/windows_protocols/ms-cdp/) 和 [nearby-sharing/android v1.11.3](https://github.com/nearby-sharing/android/tree/66436156d478f553b054e2fa0b1336507a0c4d4f)（ShortDevelopment 及贡献者，[GPL-3.0](https://github.com/nearby-sharing/android/blob/66436156d478f553b054e2fa0b1336507a0c4d4f/LICENSE.md)）的设备发现、MS-CDP v3 和 NearShare v1 消息格式。为旧版 UWP 实现发送端和所需的 Bond Compact Binary 数据类型，复用现有 Portable.BouncyCastle。
- 2026-12-26：`QuickShare/AirDrop*.cs` 和 `LiveDrop/MdnsCodec.cs` 的局域网发送支持依据 [AirDrop-for-Everything](https://github.com/BenItBuhner/AirDrop-for-Everything/tree/34bdc8dfdd9c3eebd5b5bd8588b2fad2243a8e9c)（MIT，许可如下）、[OpenDrop](https://github.com/seemoo-lab/opendrop)（GPL-3.0）及 [omdrop-awdl](https://github.com/brentkearney/omdrop-awdl) 所示的协议行为，在 UWP 上实现发现、TLS、文件请求和流式上传。局域网可见性的实验背景见 [AirDrop between Android and macOS](https://blog.i1nfo.com/posts/open-airdrop)。AirDrop 是 Apple 的商标，本项目与 Apple 无隶属关系。
- 原项目 NuGet 依赖保留 Microsoft.NETCore.UniversalWindowsPlatform 6.2.14 和 ZXing.Net.Mobile 2.2.0。侧载框架使用 Windows SDK 和 UWP 构建工具生成的原始依赖包。

Quick Share 是 Google 的产品名称。本项目为独立开发的兼容性实现，与 Google 无隶属关系。

### AirDrop-for-Everything

```text
MIT License

Copyright (c) 2026 AirDrop-for-Everything contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```
