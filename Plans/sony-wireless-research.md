# Sony 相机无线连接规范调研与独立框架架构设计

> **定位**：评估以官方规范为唯一真源、在 .NET 10 下自实现 Sony 相机无线（兼顾有线）连接框架的工程可行性；提出可完整承载 Sony 官方协议全量能力的独立模块化框架设计、分期优先实现子集，以及与 PhotoViewer 的低侵入接线方案。
> **基线日期**：2026-11（官方规范基线：Camera Remote Command Ver. 2.02.00 / 《Camera Control PTP 3 Reference》v1.3.1 723 页 / Camera Remote SDK Ver. 2.02.00）。
> **证据分级**：`[A]` 官方标准/文档/固件说明；`[B]` 开源项目源码或真机实测；`[C]` 工程推断或待实机验证项。

---

## 1. 核心结论与可行性判定

### 1.1 总判断

**完全可行，且“基于官方 PTP 3 规范构建独立 .NET 框架”是跨四端（Windows / macOS / iOS / Android）场景下唯一兼具规范性、官方一致性与长期可维护性的正路。**

| 评估维度 | 结论 | 核心依据 |
|---|---|---|
| **官方协议完整度** | **极高（现代机身核心能力 85–90%）** | 《Camera Control PTP 3 Reference》已系统公开 56 个操作（14 标准 + 42 `SDIO_*`）、730+ 设备属性、69 控制码、32 事件及 15 种二进制数据格式（含完整 `ContentInfoList` 与 `FocalFrameInfo`）。`[A]` |
| **与官方 SDK 一致性** | **同源同协议** | Sony 官方 CrSDK 并非独立私有协议，其安装包底层的传输适配器就是 `Cr_PTP_USB`、`Cr_PTP_IP` 与 `libssh2`。自研 PTP 3 + SSH 在线协议层与官方 SDK 一致。`[A]` |
| **跨四端可行性** | **必须自研** | Sony 官方 CrSDK 仅提供 Windows 11 (x64) / macOS / Linux (x64/ARM) 闭源 C++ 二进制，**不支持 iOS 与 Android**，且不支持 Windows ARM。商业跨端产品（如 Cascable 6.6+）均采用自研 PTP/IP + SSH。`[A][B]` |
| **安全合规性** | **SSH 必须为一等公民** | Sony 2025 年多机型固件已移除 IPsec/WPA/WEP，将 Access Authentication（SSH 22 端口转发至 `localhost:15740` + 主机指纹校验）推为默认安全路径；开启 SSH 后 15740 对外关闭，禁止明文直连。`[A]` |
| **功能边界诚实度** | **存在明确官方边界** | 逐文件写星级（Rating）、写保护（Protect）、颜色标签在官方 PTP 3 与 CrSDK 中均**不存在**；BLE GATT 配网/遥控无官方文档，须严格隔离为可选扩展模块，不混入规范内核。`[A][B]` |
| **.NET 生态现状** | **存在明显空白** | 现有 C# 开源库（digiCamControl / SonyAlphaUSB）停留在已归档的 ScalarWebAPI 或 WIA USB，尚无现代 .NET PTP 3 + SSH 实现；自建独立框架具备长期复用价值。`[B]` |

### 1.2 官方方案与自实现路线对比

| 路线 | 协议规范性 | 平台覆盖 | 机型覆盖 | 授权与分发约束 | 结论 |
|---|---|---|---|---|---|
| **自研独立 PTP 3 框架（推荐）** | 直接对齐 ISO 15740 + CIPA DC-005 + Sony PTP 3 + RFC 4254 | **Win / macOS / iOS / Android**（及 Linux） | 2020+ 全系 PTP 3（约 50 款在列，能力动态探测） | Clean-room 独立实现，无闭源二进制分发限制；禁止再分发 Sony 官方 PDF/示例 | **唯一全平台长期主线** |
| **封装官方 CrSDK** | 官方高层封装 | 仅 Win11 x64 / macOS / Linux（**无 iOS/Android**） | 32 款（不含大量消费级/旧机） | 闭源二进制不可拆分、商业使用需申请、C# 版仅按需提供 | 仅可作为桌面验证参照（Oracle），不可作跨端底座 |
| **封装 `libgphoto2`** | 部分导入官方文档 | Linux/macOS 为主，Windows/移动端适配重 | 静态表覆盖广 | LGPL-2.1；**不支持 SSH、无 `0x9210` 会话模式、无 `0x923C/D/50` 内容浏览/下载/删除** | 不满足现代 Sony 无线规范 |
| **老 Camera Remote API** | 已归档（2020 终止支持） | 全平台 HTTP/JSON | 仅 2013–2017 老机型 | 无 SSH、无星级、新机已移除 | 仅作独立可选 Legacy 适配器 |

---

## 2. Sony 官方无线规范体系与协议代际

### 2.1 权威文档栈（四项标准协同）

严格遵循官方规范，需由以下四份标准共同定义，而非单一文档：`[A]`

1. **ISO 15740 (PIMA 15740)**：PTP 基础容器、事务三阶段（Command / Data / Response）、数据集与对象格式。
2. **CIPA DC-005-2005 (PTP-IP)**：PTP over TCP/IP 的分帧头、双连接初始化（Init Command / Init Event）、Cancel 与 Probe 包类型。
3. **Sony《Camera Control PTP 3 Reference》**（可核验 v1.3.1，2025-08，723 页；对应 Camera Remote Command 2.02.00，2026-06）：定义全部 Sony `SDIO_*` 扩展操作、设备属性、控制码、事件、二进制数据集、SSH 连接规范与机型兼容矩阵。
4. **RFC 4253 / 4254 (SSH 2.0)**：Sony Access Authentication 依赖的标准 SSH 传输加密与 `direct-tcpip` 端口转发协议。

### 2.2 协议代际谱系与退场时间线

| 代际 | 代表时期 | 传输与协议 | 发现与安全 | 官方状态 |
|---|---|---|---|---|
| **Gen 1：Camera Remote API beta** | 2013–2017 | HTTP + JSON-RPC (`:10000`) | SSDP (`ScalarWebAPI`)；无应用层加密 | **已归档**（2020-12 终止支持）`[A]` |
| **Gen 2：Camera Control PTP 2** | ~2019–2020 | USB / PTP-IP (`:15740`) | SSDP；主要靠 Pairing（无 SSH）`[C]` | **不推荐使用**：官方 2026-06 声明 **2027 年起部分机型可能不可用** `[A]` |
| **Gen 3：Camera Control PTP 3** | 2020 至今 | USB / Wired LAN / Wi-Fi (PTP-IP `:15740`) | SSDP (`DigitalImaging:1`) + **SSH 22 端口转发** + 指纹校验 / Pairing | **当前唯一长期主线**（CrCmd & CrSDK 2.02.00 同步演进）`[A]` |
| **独立数据面：FTP / FTPS / SFTP** | 持续演进 | 相机主动推送至服务器 | FTP / FTPS / SFTP | 活跃；控制面已完整纳入 PTP 3（`0x9217–0x9220`, `0x9233`）`[A]` |

### 2.3 安全策略演进与 EU RED 背景

- EU RED 委托法规 `(EU) 2022/30` 及协调标准 `EN 18031-1/-2:2024` 已于 **2025-08-01** 强制生效，要求联网无线电设备具备唯一凭据与加密访问控制。`[A]`
- 与之高度同步，Sony 在 2025 年面向 α1 (4.00)、α7R V (4.00)、α7 IV (5.01)、α6700 (2.00)、ZV-E1 (2.01) 等多款主力机型发布固件更新，**全面移除 IPsec、WPA、WEP**，仅保留 **WPA2/WPA3**，并将出厂自动生成唯一凭据的 **Access Authentication（SSH）** 作为推荐/默认安全通道（升级后旧认证设置重置）。`[A]`
- **架构结论**：任何要求用户“关闭 Access Authentication 以走明文 15740”的方案都违背官方安全方向，不可作为默认路径。

### 2.4 合规与授权边界

- Sony 于 2024-04-12 公开发布 Camera Remote Command 时明确声明移除第三方软件开发限制，并允许基于规范开发和销售应用。`[A]`
- 官方门户当前对 Camera Remote Command 下载采用企业申请制，且 EULA 禁止再分发官方 PDF 文档、README 及示例代码（官方示例手册亦注明不得直接用于生产产品）。`[A]`
- **工程红线**：独立框架必须采用 **Clean-room 独立编写**，仓库内严禁存放 Sony 官方 PDF、示例源码、闭源 CrSDK 二进制或任何反编译 App 产物。

---

## 3. Sony PTP 3 / PTP-IP 完整协议栈与规范边界

### 3.1 发现与能力声明（Discovery & DID）

1. **SSDP**：相机通过 `239.255.255.250:1900` 广播 `NOTIFY (ssdp:alive)`，服务类型为 `urn:schemas-sony-com:service:DigitalImaging:1`，`LOCATION` 指向 `http://<ip>:80/dd.xml`。`[A]`
   - 注：官方 PTP 3 文档未明确规定 `M-SEARCH` 请求报文，工程上需同时支持被动监听 `NOTIFY`、主动 `M-SEARCH` 与已知 IP 单播直连。`[A][C]`
2. **`dd.xml`**：读取 `<friendlyName>`、`<UDN>` 及 `DigitalImaging:1` 服务下的 `<SCPDURL>`（通常为 `/DigitalImagingDesc.xml`，禁止硬编码路径）。`[A]`
3. **`DigitalImagingDesc.xml` (DID)**：遵循官方铁律 **“缺标签即不支持”**。关键标签：
   - `X_ModelName`、`X_SerialVersion`、`X_FirmwareVersion`
   - `X_ServerVersion`（≥ `3.00` 支持 PTP-IP）、`X_PTP_Versions`（`3.00`）
   - `X_SSH_Support`（`Enable` → **必须**走 SSH 隧道，禁止直连 15740）
   - `X_PTP_PairingNecessity`（文档同时出现 `Necessary` 与 `Enable` 两种表述，解析器须双向容错）
   - `X_PTP_RemoteControlSupport`（FunctionMode 0）、`X_PTP_MediaServerSupport`（FunctionMode 1）、`X_PTP_ContentsTransferSupport`（FunctionMode 2，遥控+传输）
4. **协议内兜底 `SDIO_GetDeviceDescriptionFile (0x923A)`**：可在 `OpenSession` 之前调用（`Param1=1` 取 `dd.xml`，`Param1=2` 取 DID），USB 与 IP 通用，适用于跨网段/无组播环境。`[A]`

### 3.2 安全认证层（Access Authentication / SSH vs Pairing）

| 模式 | 触发条件 | 官方技术规范 | 关键工程约束 |
|---|---|---|---|
| **SSH 隧道模式（默认首选）** | `X_SSH_Support == Enable` | TCP 22；加密算法 **`aes128-ctr`**；禁止执行远程命令（`-N`）；本地端口转发至相机 **`localhost:15740`**；校验相机屏幕显示的主机密钥 **fingerprint**。`[A]` | 1. 认证方式实测为 **`keyboard-interactive`**（兼容 `password` 回退）`[B]`。<br>2. 转发目标须写 **`localhost:15740`**，部分机型拒绝 `127.0.0.1` `[B]`。<br>3. 开启 SSH 时外部直连 15740 被关闭 `[A]`。<br>4. 须实现指纹展示与信任存储（TOFU/Pinning），禁止静默跳过校验。 |
| **Pairing 模式（兼容回退）** | `X_SSH_Support != Enable` 且 `X_PTP_PairingNecessity == Necessary/Enable` | 明文 TCP 15740 发 `InitCommandRequest(GUID[16], FriendlyName UTF-16LE)`，相机屏幕确认后保存 GUID（上限 20 条）。`[A]` | 须在 UI 明确提示明文传输风险；客户端持久化稳定 GUID，避免反复占满 20 条配对槽。 |
| **无认证直连** | 无 SSH 且无需配对 | 直接 TCP 15740 初始化。`[A]` | 同上，标注非加密连接。 |

### 3.3 PTP/IP 双连接、官方握手与会话模式

1. **双通道初始化（CIPA DC-005）**：先连 Command/Data 通道（`InitCommandRequest (1)` → `InitCommandAck (2)` 得 `connectionNumber`），再连 Event 通道（`InitEventRequest (3)` → `InitEventAck (4)`）。帧格式统一为小端 `uint32 Length + uint32 PacketType + Body`。`[A][B]`
2. **官方强制握手序（PTP 3 Ref p.42–43）**：
   ```text
   OpenSession(0x1002) 或 SDIO_OpenSession(0x9210, SessionId, FunctionMode)
     → SDIO_Connect(0x9201, PhaseType=1, KeyCode1=0, KeyCode2=0, Data=UINT64(0))
     → SDIO_Connect(0x9201, PhaseType=2, KeyCode1=0, KeyCode2=0, Data=UINT64(0))
     → SDIO_GetExtDeviceInfo(0x9202, InitiatorVersion=0x012C, PropOptionFlag=1)
        ↳ 若返回数据长度=0 必须重试；响应得 VendorCodeVersion + 支持属性码[] + 支持控制码[]
        ↳ VendorCodeVersion ≥ 310 (3.10) 且 Flag=1 时启用扩展码段（属性 0xE000–0xEFFF，控制 0xF000–0xFFFF）
     → SDIO_Connect(0x9201, PhaseType=3, KeyCode1=0, KeyCode2=0, Data=UINT64(0))
   ```
3. **三种会话模式（`SDIO_OpenSession 0x9210`）**：

| `FunctionMode` | 官方名称 | 能力范围 | 约束 |
|---|---|---|---|
| `0x00000000` | Remote Control Mode | 遥控拍摄、属性/控制、Live View、拍后缓冲取图 | 不能访问存储卡历史列表 |
| `0x00000001` | Content Transfer Mode | 浏览/下载/删除存储卡内容（需配合 `0x9212` 与 `0xD295` 状态等待） | **锁相机 UI**，不可拍摄、无 Live View、属性不可调 |
| `0x00000002` | **Remote Control with Transfer Mode** | **同时遥控拍摄 + 访问/下载/删除存储卡内容** | 需 DID `X_PTP_ContentsTransferSupport=Enable`；取图/Live View 前需启用 `0xD312`/`0xD313`；内容读取须走 `0x923C/D` 而非 `GetObject` |

> **硬约束**：会话期间**禁止热切换模式**，切换必须 `CloseSession (0x1003)` 断开后以目标模式重连。`[A]`

### 3.4 官方 8 大功能域全量清单

| # | 功能域 | 核心官方操作 / 属性 / 事件 | 关键规范细则 |
|---|---|---|---|
| **1** | **设备属性与状态监控** | `SDIO_GetAllExtDevicePropInfo (0x9209)`、`SDIO_GetExtDeviceProp (0x9251)`、`SDIO_SetExtDevicePropValue (0x9205)` | 730+ 属性覆盖曝光/对焦/画质/媒体/电池/FTP/推流/镜头；`0x9209` 参数 `flag=1` 支持**增量差量获取**；`IsEnabled=0x02 (DispOnly)` 不可写，写前须校验最新状态。`[A]` |
| **2** | **遥控拍摄与相机控制** | `SDIO_ControlDevice (0x9207)`（69 控制码：S1 `0xD2C1` / S2 `0xD2C2` / S1&S2 `0xD2E6` / 录像 `0xD2C8`/`0xF001` / 变焦 `0xD2DD`/`0xF003` / 对焦 `0xD2EF`/`0xF004`/`0xD2DC`/`0xD2E4` / 按键转盘 / 媒体格式化 `0xD2E2`） | 严格遵循 `S1 Down → S2 Down → S2 Up → S1 Up`（含适度间隔）；`0x9207` 响应 `OK` 仅代表收到，须经 `SDIE_OperationResults (0xC222)`、专用事件或属性回读确认结果。`[A][B]` |
| **3** | **实时取景（Live View）与 OSD** | 主路径：`GetObject (0xFFFFC002)`（前置 `LiveViewStatus 0xD221 == Enabled`）；云台/HTTP 回退：`LiveViewURL (0xD278)`；OSD：`SDIO_GetOSDImage (0x9238)` | 1. 两条取景路径共用官方 **16 字节头**（4×UINT32：Image/Focal 偏移与长度）+ JPEG + **`FocalFrameInfo`**（1024× 定点对焦/人脸/跟踪/构图框）。<br>2. 帧率 ≤ 30 fps（间隔 ≥ 33 ms），`Access_Denied (0x200F)` 跳帧重试；`GetObjectInfo(0xFFFFC002)` 仅首取一次。<br>3. OSD 为独立 PNG + `OSDImageMetaInfo`（含旋转角 `ImageTilt`），客户端合成叠加。`[A][B]` |
| **4** | **拍后即时回传（Tether）** | `ShootingFileInfo (0xD215)`、`GetObjectInfo`/`GetObject (0xFFFFC001)`、`0xFFFFC003`（图+Info 合并）、`StillImageSaveDestination (0xD222)` | 轮询 `0xD215` 最高位 `0x8000` 联合 `SDIE_ObjectAdded (0xC201)`；`0xFFFFC001` 始终指代队列首张待传图；RAW+JPEG 同组顺序固定为 JPEG/HEIF 在前、RAW 在后。`[A]` |
| **5** | **存储卡内容浏览、传输与删除** | `0x923B`（日期列表）、`0x923C`（内容列表）、`0x923D`（64 位分段原图下载）、`0x923E`（缩略图=1 / 屏幕图=2）、`0x9250`（删除）、`0xC234`/`0xC240` | 1. **官方 p.702–705 完整公开 `ContentInfoList` 二进制结构**，包含 `ImageParam`（2×U32）、`VideoParam`（19×U32）、`AudioParam`（4×U32）、`UMID[32]`、`Rating`（-1/0/1–5）、`ProtectionStatus`、`Shotmarks[]` 及同组多文件 `Files[]`（RAW+JPEG/HEIF 天然结构化分组）。<br>2. **断点续传规范（p.720–721）**：重连比对 `ContentInfoList.DataTime` 与属性 `ContentInfoList regenerate time`，一致则按 offset 续传，不一致则重拉列表并按 `UMID` 对齐、丢弃半包。<br>3. `GetThumb` 恒不可用，缩略图必须走 `0x923E`。<br>4. `0x9250` 删除需机型支持且连续调用间隔 **≥ 600 ms**；列表内 `contentType == 0` 为删除压缩空位。`[A]` |
| **6** | **视频机媒体代理（MediaProfile）** | `Media SLOTx ProfileUrl (0xD031/0xD032)` + HTTP（经 SSH 端口转发） | 面向不支持 Content Transfer Mode 的纯视频机，读取 `MEDIAPRO.XML` 并拉取代理流。`[A]` |
| **7** | **相机系统管理与高阶扩展** | 设置备份/恢复 `GetObject`/`SendObject (0xFFFFC004)`；FTP 配置与任务 `0x920F`/`0x9217`/`0x9218`/`0x921F`/`0x9220`/`0x9233`/`0xFFFFC005`；时间/时区 `0xD223`/`0x9248`/`0x9249`；LUT/网格线/SceneFile 上传 `0x921A`/`0x921B`；远程固件更新 `0x9227–0x9229`/`0x9247`；推流 `0x9241`/`0x9242`；PTZF 云台 `0x9231`/`0x9245`/`0x9246`；电源/待机/WOL `0xD301`/`0xD315`/`0xD316` | 均在官方文档有逐条定义与 Tips 流程，按能力探测按需启用；部分高阶特性（如自定义网格线/批量摄影命令）受机身付费 License 控制。`[A]` |
| **8** | **事件与轮询协同** | 2 标准事件（`0x4004`/`0x4005`）+ 30 `SDIE_*` 事件 | 官方明示不可完全依赖事件（旧机/缓冲溢出可丢事件），`SDIE_DevicePropChanged (0xC203)` 条目直接推荐**以 `0x9209` 差量轮询为权威真源、以事件作低延迟提示**。`[A]` |

### 3.5 官方规范硬边界清单

| 能力项 | 官方 PTP 3 状态 | 框架定位 |
|---|---|---|
| 发现、SSH 认证、Pairing、会话模式、能力探测 | ✅ 完整规范 | 核心必选 |
| 属性读写、遥控拍摄、Live View + 对焦框 + OSD、拍后回传 | ✅ 完整规范 | 核心完整支持 |
| 卡内容浏览、缩略图/屏幕图、64 位分块断点续传、删除（部分机型）、读星级/保护 | ✅ 完整规范（按机型探测） | 核心完整支持 |
| 设置备份、时钟/时区、FTP、推流、LUT/网格线、固件、PTZF、电源/WOL | ✅ 完整规范（按机型探测） | 核心完整支持 |
| **逐文件写星级（Rating）/ 写保护（Protect）/ 写颜色标签** | ❌ **协议与 CrSDK 均不存在** | **明确不提供**（宿主侧落本地库/XMP） |
| **未公开 reserved opcode**（如 `0x920C`/`0x923F`/`0x9243`/`0x9252` 等） | ❌ 官方禁止使用 | **严禁进入核心框架** |
| **BLE 广播发现 / Wi-Fi 凭证交接 / 远程唤醒 / GPS / RMT-P1BT** | ❌ 无官方 GATT 规范 | 隔离为**独立可选扩展包**，显式标注非官方 |
| **录制视频任意段回放预览 / CrSDK `monitor_protocol`** | ❌ 仅闭源 CrSDK | 不在 PTP 3 核心范围内 |
| **2020 前旧机（ScalarWebAPI / PTP 2）** | ❌ 已归档 / 2027 退场 | 隔离为**独立可选 Legacy 适配器** |

---

## 4. 独立完整框架架构设计（`PtpRemote`）

> 独立框架已落户平级仓库 `../PtpRemote`（`github.com/XiaoJHcc/PtpRemote`），完整架构规范与阶段路线见 `../PtpRemote/DESIGN.md` 与 `../PtpRemote/Plans/roadmap.md`。以下保留与 PhotoViewer 接线直接相关的架构摘要。

### 4.1 设计原则

1. **宿主完全无关**：`PtpRemote.*` 不引用 PhotoViewer、不引用任何 UI 框架、不引用任何 OS 专属程序集；可在桌面、移动端、CLI、服务端完整移植，且项目命名零商标冲突。
2. **官方规范为唯一内核真源**：严格按 ISO 15740 + CIPA DC-005 + Sony PTP 3 + RFC 4254 建模；所有非官方（BLE）或历史协议（ScalarWebAPI/PTP 2）放在独立扩展包。
3. **动态能力驱动，零机型硬编码**：禁止按机型字符串开开关；所有功能可用性由 `SdiCapabilities`（四级探测结果）动态判定。
4. **严格串行、优先级分槽、故障安全**：用单会话优先级事务引擎与分块让出化解 PTP 串行瓶颈；异常取消绝不在脏流上续发。
5. **NativeAOT / Trimming 友好**：全程 `System.Buffers.Binary.BinaryPrimitives` + `Pipelines` + 静态表/Source Generator，零运行时反射。

### 4.2 模块与程序集分层

```text
PtpRemote.Abstractions       # 极小契约包：领域模型、能力快照、IPlatformNetworkContext、ISshTunnelProvider
PtpRemote.Ptp                # 纯标准 ISO 15740 + CIPA DC-005：帧编解码、双通道、优先级事务引擎、IPtpTransport
PtpRemote.Transport.Ssh      # SSH 2.0 隧道传输：aes128-ctr、keyboard-interactive、localhost:15740、指纹校验
PtpRemote.Sdi                # 完整 Sony PTP 3 (SDIO/SDIE) 领域框架（8 大官方功能域）
  ├─ Discovery/              #   SSDP (NOTIFY + M-SEARCH) / dd.xml / DID / 0x923A 兜底 / W01 二维码解析
  ├─ Session/                #   连接状态机 / SSH-Pairing 路由 / 三步握手 / ModeManager / 保活重连
  ├─ Capabilities/           #   DID + GetDeviceInfo + ExtDeviceInfo + PropSchema 四级探测
  ├─ Properties/             #   730+ 属性强类型描述符 + 0x9209 差量状态仓 + RawPtpValue 向前兼容
  ├─ Control/                #   69 控制码 + S1/S2 时序机 + AF/TouchAF/Zoom/Rec/PTZF/Format
  ├─ LiveView/               #   0xFFFFC002 & 0xD278 双路径 + 16B头/FocalFrameInfo/0x9238 OSD
  ├─ Tether/                 #   0xFFFFC001 / 0xFFFFC003 + 0xD215 + SaveDestination + RAW+JPEG 配对
  ├─ Contents/               #   0x923B/C/D/E/50 + 完整 ContentInfoList 解析 + UMID 断点续传 + 删除节流
  ├─ MediaProfile/           #   视频机 MEDIAPRO.XML + HTTP 代理下载
  ├─ System/                 #   设置备份恢复 / 时钟时区 / FTP / 推流 / LUT&网格线 / 固件更新 / 电源WOL
  └─ Events/                 #   32 事件总线 + 轮询混合同步
PtpRemote.Transport.Usb      # [预留] USB PTP 传输（Win WPD / Apple ImageCaptureCore / Android UsbDevice）
PtpRemote.Ble                # [可选独立扩展] BLE 广播/配网交接/遥控（显式标注社区非官方）
```

### 4.3 五大核心工程机制

#### (1) 单会话 5 级优先级事务引擎（解决 PTP 严格串行冲突）

ISO 15740 规定单会话同一时刻只能有一个在途事务，且 PTP/IP 的 Event 通道不可用于发命令。框架内部维护单一 `PtpTransactionScheduler`（基于 `Channel` + 单消费循环）：

| 优先级槽（Lane） | 承载业务 | 调度与让出规则 |
|---|---|---|
| **L0 — Control** | 握手、断开、快门 S1/S2、急停控制 | 最高优先，立即抢占下一事务窗口 |
| **L1 — LiveView** | `0xFFFFC002` 取帧 / `0x9238` OSD | 限流 ≤ 30 fps，队列只保留最新一帧，丢帧不积压 |
| **L2 — Sync** | `0x9209` 差量轮询、关键状态校验 | 合并去重（同一轮询周期最多排队 1 次） |
| **L3 — Thumbnail** | `0x923E` 缩略图 / 屏幕图 | 载荷小（几十 KB），可插入大文件块间快速完成 |
| **L4 — BulkTransfer** | `0x923D` 原图/视频分块下载、`0x9229` 上传 | **强制分块（1–4 MB/块）**，每块结束释放调度权，允许 L0–L3 无饥饿穿插；取消只需在块边界停止，零状态破坏 |

> 对无法分块的单次大事务（如 `0xFFFFC001`），取消时尝试发 `CancelTransaction (11)`；若 500 ms 内未收到干净 `END_DATA`，立即标记传输故障并重建会话，严禁在错位字节流上继续发命令。

#### (2) 可替换的 SSH 隧道抽象（`ISshTunnelProvider`）

```csharp
public interface ISshTunnelProvider
{
    Task<ISshTunnel> ConnectAsync(
        SshConnectionEndpoint endpoint,
        SshHostKeyVerifier verifyHostKeyAsync,
        CancellationToken ct);
}

public interface ISshTunnel : IAsyncDisposable
{
    Task<Stream> OpenDirectTcpIpAsync(string targetHost, int targetPort, CancellationToken ct);
}
```

- **默认托管实现**：基于 `SSH.NET`（2026.0.1 已原生支持 `net10.0`），配置 `aes128-ctr` + `KeyboardInteractiveAuthenticationMethod`（回退密码认证）+ `HostKeyReceived` 指纹核验，使用 `ForwardedPortLocal("127.0.0.1", 0, "localhost", 15740)` 映射回环端口封装为 `Stream`（同时暴露 Command/Event 两条隧道流），并在 iOS/Android Release 保留 trim 根与真机验证 ECDsa/SHA512。
- **可替换原生实现**：若移动端 AOT 或特殊加密算法受限，可无缝实现 `LibSsh2TunnelProvider`（P/Invoke `libssh2_channel_direct_tcpip_ex`，无需本地监听端口，与 Sony CrSDK 自身完全同栈），上层协议零修改。

#### (3) 四级动态能力探测与向前兼容 Schema

1. **L1 — DID XML**：判定协议大版本、SSH 强制性、Pairing 需求、支持的 FunctionMode（0/1/2）。
2. **L2 — `GetDeviceInfo`**：标准 PTP 支持操作/对象格式集合。
3. **L3 — `SDIO_GetExtDeviceInfo (0x9202)`**：`VendorCodeVersion` + 机身真实支持的属性码数组与控制码数组。
4. **L4 — `SDIO_GetAllExtDevicePropInfo (0x9209)`**：每个属性的 `DataType`、`GetSet`、`IsEnabled`（`False`/`True`/`DispOnly`）与当前合法 `Range`/`Enum` 值域。
- **向前兼容**：已知 730+ 属性由静态描述符提供强类型访问；未收录的新固件属性以 `RawPtpValue` 保真透传，不抛解析异常。
- **能力缓存键**：`Model + FirmwareVersion + VendorCodeVersion + FunctionMode`，固件变化自动失效。

#### (4) 官方双轨状态同步与容错守则

- **权威状态**：周期执行 `0x9209 (diffFlag=1)` 维护本地属性镜像；`SDIE_DevicePropChanged (0xC203)` 仅触发提前一次 diff poll。
- **拍摄与控制确认**：`0x9207` 返回 `OK` 后，根据 `SDIO_OperationResultsSupported (0x922F)` 订阅 `0xC222` / `0xC206` / 专用结果事件，并结合属性回读确认最终态。
- **文本与时间防御**：PTP 字符串兼容无 NUL 结尾（绝不无条件截掉末字符）；`ContentInfoList` 时间戳同时保留原始 UTC/Local 字段并做时钟偏移校核；`0x9250` 删除内置 600 ms 最小间隔器。

#### (5) 四端平台网络约束与 `IPlatformNetworkContext` 注入

| 平台 | SSDP 发现 | 无外网相机 AP 路由 | 权限 / Entitlement | 平台实现策略 |
|---|---|---|---|---|
| **Windows** | `UdpClient` 指定接口 `ifindex` + 绑定同网段本地 IP | 显式 `Bind` 本地接口避开以太网/VPN 路由漂移 | 打包版自动入网需 `wiFiControl`（手动入网免） | 枚举 `NetworkInterface` 逐接口收发；提供手动 IP 兜底 |
| **macOS** | BSD UDP + `IP_MULTICAST_IF`（无需 multicast entitlement） | 绑定接口 / `IP_BOUND_IF` | Sandbox 需 `com.apple.security.network.client`；macOS 15+ 本地网络隐私需 Developer ID 签名 | 自动触发本地网络授权；CoreWLAN 扫描受定位限制时走系统 Wi-Fi + SSDP/直连 |
| **Android** | 须先 `WifiManager.MulticastLock.acquire()` | **必须** `ConnectivityManager.bindProcessToNetwork(network)` 或 `Network.bindSocket()`（否则走蜂窝必超时） | `CHANGE_WIFI_MULTICAST_STATE`、`NEARBY_WIFI_DEVICES`（API 33+）/ `ACCESS_FINE_LOCATION`（≤32） | 发现期持锁退出即释；入网通过 `WifiNetworkSpecifier`（移去 `NET_CAPABILITY_INTERNET`）并绑定 Socket |
| **iOS** | 多播须向 Apple 申请 **`com.apple.developer.networking.multicast`** 审批 | **无进程绑定 API**；须用 `NWParameters.requiredInterfaceType = .wifi` / 禁蜂窝防回落 | 必配 `NSLocalNetworkUsageDescription`；可选 `HotspotConfiguration` | **默认支持单播路径**（候选网关 `192.168.122.1` + 手动 IP + `0x923A` 取 DID），获批 multicast entitlement 后自动启用 SSDP；首次本地网络授权失败自动重试 |

---

## 5. 分期实施路线（完整蓝图 → 优先子集）

| 阶段 | 目标与实现范围 | 验收标准 |
|---|---|---|
| **Phase 0：实机协议基线与 CLI 探针** | 在平级仓库 `../PtpRemote` 搭建 `Abstractions` / `Ptp` / `Transport.Ssh` / `Sdi` 核心骨架 + 独立 CLI 工具 `tools/PtpRemote.Cli`。跑通发现/直连 → DID → SSH (`aes128-ctr`, `keyboard-interactive`, 指纹核验) → 握手 → Mode 2/1 → `0x923B/C/D/E`。 | 真机（如 A7C II / A6700 等）在 **Access Authen. 开启**状态下完成端到端握手、列卡、拉缩略图、分块下载 ARW，并录制完整离线报文用于自动化回放测试。 |
| **Phase 1：PhotoViewer 优先子集（无线看图选片）** | 完善 `PtpRemote` 的 `Discovery`、`Session`（重连/保活）、`Capabilities`、`Properties`（基础设备态/电量/regenerate time）、`Contents`（完整 `ContentInfoList`、缩略图/屏幕图、UMID 断点续传、保护态校验删除）、`Events`（`0xC234`/`0xC240`）；完成 PhotoViewer 存储层与四端网络接线。 | 四端可规范连接相机、胶片栏快速出缩略图与机内星级（只读）、主图按需下载并复用现有解码/色彩/AI 分析、支持导入本地与安全删除、断网/取消下载不卡死且可恢复。 |
| **Phase 2：联机拍摄与实时取景子集** | 补齐 `PtpRemote` 的 `Control`（S1/S2/AF/TouchAF/Zoom/曝光参数）、`Tether`（`0xFFFFC001`/`0xFFFFC003` + `0xD215`）、`LiveView`（`0xFFFFC002`/`0xD278` + `FocalFrameInfo` + `0x9238` OSD）。 | 支持无线联机拍摄即时回传进入 PhotoViewer 胶片栏与 AI 清晰度/抖动评估，并具备独立 Live View 取景与遥控能力。 |
| **Phase 3：官方全量能力 & 可选扩展** | 补齐 `PtpRemote` 剩余官方模块：`MediaProfile`、`System`（设置备份恢复/时钟/FTP/推流/LUT/网格线/固件/PTZF/WOL）、`Transport.Usb`；按需独立交付 `PtpRemote.Ble`。 | `PtpRemote` 成为独立可移植的完整 .NET PTP 3 协议实现，覆盖官方 PTP 3 全部已公开功能域。 |

---

## 6. PhotoViewer 接线方案（Phase 1 聚焦）

### 6.1 模块边界与依赖方向

```text
../PtpRemote/src/PtpRemote.*（平级独立 Git 仓库，纯 net10.0，零 PhotoViewer 依赖）
        ▲
        │ 条件 ProjectReference（开发期平级引用 / 发布期可切 NuGet 包）
PhotoViewer（共享核心工程）
  ├─ Core/Storage/          新增 2 个极简通用可选接口：IPrefetchedImageMetadata / IThumbnailSource
  └─ Core/Remote/Ptp/       接线适配器：PtpCameraFolderRef / PtpCameraFileRef / RemoteFileCache / CameraConnectionService
        ▲
        │ 启动期 DI 注入 IPlatformNetworkContext & ICredentialStore
PhotoViewer.{Windows,Mac,iOS,Android}（四端头工程：仅实现平台网络绑定、权限、凭据安全存储）
```

### 6.2 存储与元数据接线（避免远程 I/O 风暴）

PhotoViewer 现有的 `Core/Storage` 抽象（`IFileRef` / `IFolderRef` / `StorageCapabilities` / `StorageItemId`）已经非常干净，只需极小扩展即可避免对 `FolderLoadSession` / `BitmapLoader` 做破坏性改造：

1. **全局唯一身份**：
   `StorageItemId.FromProvider("sony-ptp", $"{serial}/{slot}/{umidHex}/{fileId}")`，避免多卡槽或重启重号导致的缓存污染。
2. **能力三态天然对齐只读评分**：
   `SonyCameraFileRef.Capabilities` 声明 `RandomAccessWrite = Unsupported`、`AtomicReplace = Unsupported`、`CreateChild = Unsupported`，`Delete` 按 `camera.Capabilities.SupportsDeleteContent && !file.IsProtected` 动态设为 `Supported` 或 `Unsupported`。
   - 现有 `RatingService` 预检即自动判定远程文件不可写，不破坏本地 XMP 评分事务模型。
3. **两个通用可选能力接口（对本地存储零影响，未来可复用于其他相机/NAS）**：
   - **`IPrefetchedImageMetadata`**（由 `SonyCameraFileRef` 实现）：直接暴露 `ContentInfoList` 枚举时已取得的 `CaptureDate`、`PixelSize`、`ReadOnlyRating`（相机星级 `-1/0/1–5`）。`FolderLoadSession` 与 `ImageFile` 检测到该接口时跳过 `OpenReadAsync()` 扫流，彻底消除打开 1000 张卡内照片时的并发下载风暴。
   - **`IThumbnailSource`**（由 `SonyCameraFileRef` 实现）：提供 `OpenThumbnailStreamAsync(ThumbnailTier, ct)`，`List` 档映射 `0x923E (Thumbnail)`，`QuickPreview` 档映射 `0x923E (Screennail)`。`ThumbnailService` 与主图空窗快速预览优先消费该流，实现胶片栏秒级加载与主图即时出图。
4. **本地分块缓存（`RemoteFileCache`）与零改动解码管线**：
   - 仅当主图需要 Proxy/Full 高质量解码、查看完整 EXIF、开启分析栏/AI 索引或用户执行“导入到本地”时，才触发 `SonyCameraFileRef.OpenReadAsync()`。
   - `RemoteFileCache` 按 `UMID` 查本地临时缓存目录；未命中时经框架 L4 优先级通道按 1–4 MB 分块下载（支持断线后校验 `DataTime`/`regenerate time` 断点续传），落临时文件原子重命名后返回本地只读 `FileStream`。
   - 下游 `BitmapLoader`、四端硬件 RAW/HEIF 解码器、色彩管理、EXIF 解析与 DINO/CV 分析**一行代码无需改动**，且二次切换该照片直接命中本地缓存。
5. **目录可用性监控对齐**：
   - `SonyCameraFolderRef.CheckAccessAsync` 检查相机连接会话态；断线时抛出标准 `StorageException`（可用性失败），直接复用 `FolderViewModel` 既有的 `STATE-05` 不可访问收尾流程。

### 6.3 待审批的 UI 接入点清单（仅规划，落地前须先改 `Design/` 并获审批）

> 遵循项目《设计规范总则》（[Design/README.md](../Design/README.md)）与 UI 审批纪律：Phase 1 接线前须先将以下 UI 行为写入 `Design/spec/` 并经用户审批，再按四端一致落地，**不提前添加未审批控件或解释性文案**：

1. **连接设备入口**：在打开源/选择器入口旁或设备菜单中增加“连接相机”入口，支持自动发现列表 + 手动输入 IP + SSH 凭据输入/主机指纹确认弹窗（含记住凭据选项）。
2. **设备状态呈现**：当前源为相机时，状态/标题区展示相机型号与连接态；断线触发 `STATE-05` 重连入口。
3. **只读星级态**：相机源照片在卡片与控制栏正常显示相机星级，评分写入口呈禁用态（不提供虚假可点态）。
4. **导入到本地命令**：支持将单张/筛选后的照片从相机下载并落盘至用户指定的本地目录，落盘后自动按本地文件打开以解锁完整评分写入。
5. **显式删除命令（仅受支持且未保护项）**：在 `Capabilities.Delete == Supported` 时暴露二次确认的“从相机删除”显式动作。

---

## 7. 实机验证清单与主要风险

### 7.1 Phase 0 必做实机验证

| # | 验证项 | 目标与判据 |
|---|---|---|
| 1 | **Access Authen. (SSH) 端到端连接** | 开启相机 Access Authen.，验证进程内 `SSH.NET`（`aes128-ctr`、`keyboard-interactive`、转发 `localhost:15740`、读取并比对主机指纹）能否稳定建立双 PTP/IP 通道。 |
| 2 | **DID 与 FunctionMode 2 探测** | 记录实机 `dd.xml` 与 `DigitalImagingDesc.xml` 全文，确认 `X_SSH_Support`、`X_PTP_ContentsTransferSupport` 及 Mode 2（遥控+传输）与 Mode 1（纯传输）实测差异。 |
| 3 | **`ContentInfoList` 全量解码** | 含照片（RAW+JPEG/HEIF）、视频、已评星、已保护项的混合存储卡，逐字节核验官方 p.702–705 `ImageParam`/`VideoParam`/`AudioParam` 全解析不越界、时间戳与星级准确。 |
| 4 | **优先级穿插与断点续传** | 下载 60 MB ARW 期间并发发起 `0x923E` 缩略图与 `0x9209` 轮询，确认块间让出有效、中途取消或断网重连后 UMID/`DataTime` 续传正常。 |
| 5 | **移动端真机 Release 验证** | iOS/Android Release（开启 Trimming/AOT）真机验证 `SSH.NET` 握手加密算法、无外网相机 AP 下的网络绑定（不回退蜂窝）及单播回退路径。 |

### 7.2 核心风险与缓解

| 风险 | 影响 | 缓解策略 |
|---|---|---|
| **相机 sshd 密钥交换/主机密钥算法随固件变化** | 默认 SSH 算法协商失败 | `ISshTunnelProvider` 暴露可配置算法优先级；保留 `libssh2` 后端可切换路径 |
| **iOS Multicast Entitlement 审批周期不可控** | iOS 无法收发 SSDP | 单播路径（候选网关 + 手动 IP + `0x923A`）作为一等默认路径，SSDP 作为获批后增强 |
| **移动系统无外网 Wi-Fi 回落蜂窝** | 已连相机热点但 TCP 超时 | Android 强制 `bindProcessToNetwork`；iOS 强制 `NWParameters.requiredInterfaceType = .wifi` |
| **部分机型 `ContentInfoList` 或 `DeleteContent` 受限** | 旧机或特定型号无法浏览/删除 | 严格运行时能力探测，不可用项清晰降级；不依赖机型硬编码 |
| **相机 Wi-Fi 异常后深度休眠 / 拒绝重连** | 断线后自动重连失败 | 区分可恢复超时与需用户重开相机网络的状态，给出清晰状态码与恢复动作 |

---

## 8. 权威参考索引

### 官方文档与规范
- Sony Camera Remote Command 门户（Ver. 2.02.00，机型/接口/FAQ/PTP 2 弃用通告）：<https://support.d-imaging.sony.co.jp/app/cameraremotecommand/en/index.html?id=portal>
- Sony Camera Remote SDK 门户（Ver. 2.02.00，OS 限制/架构）：<https://support.d-imaging.sony.co.jp/app/sdk/en/>
- Sony《Camera Control PTP 3 Reference》v1.3.1（2025-08，723 页，公开镜像供研发核验，禁再分发）：<https://github.com/jakkuh/sony-alpha-python/blob/main/docs/Camera%20Control%20PTP%203%20Reference.pdf>
- Sony Help Guide — Access Authen. Settings（SSH 认证与加密说明）：<https://helpguide.sony.net/ilc/2420/v1/en/contents/221h_access_authentication_settings.html>
- Sony 2025 安全固件说明示例（α1 4.00 / α7R V 4.00 / α6700 2.00 移除 IPsec/WPA/WEP）：<https://support.d-imaging.sony.co.jp/www/cscs/firm/?mdl=ILCE-7RM5&area=jp&lang=jp>
- EU RED Delegated Regulation (EU) 2022/30 & Implementing Decision (EU) 2025/138 (EN 18031)：<https://eur-lex.europa.eu/eli/dec_impl/2025/138/oj>
- ISO 15740:2013（PTP）与 CIPA DC-005-2005（PTP-IP 白皮书）：<https://www.cipa.jp/std/documents/e/CIPA_DC-005_Whitepaper_ENG.pdf>
- Apple TN3179（Local Network Privacy）与 Multicast Entitlement：<https://developer.apple.com/documentation/technotes/tn3179-understanding-local-network-privacy>
- Android Wi-Fi Network Request (`WifiNetworkSpecifier`) 与 `MulticastLock`：<https://developer.android.com/develop/connectivity/wifi/wifi-bootstrap>

### 开源实现与行业架构参照
- `Knallli/alpha2go`（Go，最完整的现代 PTP 3 + SSH + 内容/断点续传/删除/LiveView 参考）：<https://github.com/Knallli/alpha2go>
- `gphoto/libgphoto2`（C，2.5.32+ 导入 Sony 官方文档，通用 PTP 分层参考）：<https://github.com/gphoto/libgphoto2>
- `Streetblock/remote-camera-control-rs`（Rust，多后端能力路由参考）：<https://github.com/Streetblock/remote-camera-control-rs>
- `jakkuh/sony-alpha-python`（Python，SSH 隧道实测与 PTP 3 参考）：<https://github.com/jakkuh/sony-alpha-python>
- `sarnau/sony-camera-protocol`（Python，A7R V 实机坑点与 Live View / 时序实证）：<https://github.com/sarnau/sony-camera-protocol>
- Cascable 6.6 Sony SSH 加密实践与 CascableCore 能力模型：<https://www.cascable.se/blog/cascable-66-sony-encryption/>
- SSH.NET（.NET 10 托管 SSH 客户端）：<https://github.com/sshnet/SSH.NET>
