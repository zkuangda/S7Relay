<div align="center">
  <img src="S7Relay/Assets/app.png" alt="S7Relay Logo" width="96" height="96" />
  <h1>S7Relay</h1>
  <p><strong>西门子 PLC 双协议数据采集与多协议转发桌面网关（Windows 11 x64）</strong></p>
  <p>
    <a href="https://github.com/zkuangda/S7Relay/releases/latest">
      <img src="https://img.shields.io/github/v/release/zkuangda/S7Relay?label=Release&color=0078D4" alt="Latest Release" />
    </a>
    <a href="https://github.com/zkuangda/S7Relay/actions/workflows/ci.yml">
      <img src="https://github.com/zkuangda/S7Relay/actions/workflows/ci.yml/badge.svg" alt="CI" />
    </a>
    <img src="https://img.shields.io/badge/.NET-8.0%20LTS-512BD4?logo=dotnet" alt=".NET 8.0" />
    <img src="https://img.shields.io/badge/Platform-Windows%2011%20x64-0078D4?logo=windows11" alt="Windows 11 x64" />
    <img src="https://img.shields.io/badge/UI-WPF--UI%20Fluent-009999" alt="WPF-UI" />
    <img src="https://img.shields.io/badge/Tests-57%20Passed-2EA043" alt="Tests" />
    <a href="LICENSE">
      <img src="https://img.shields.io/badge/License-Non--Commercial-orange" alt="Non-Commercial License" />
    </a>
  </p>
  <p>
    <a href="https://github.com/zkuangda/S7Relay/releases/latest"><strong>⬇️ 下载单文件免安装版</strong></a>
    &nbsp;·&nbsp;
    <a href="#-plc-型号与协议兼容矩阵">🔌 PLC 兼容矩阵</a>
    &nbsp;·&nbsp;
    <a href="#-北向协议接入指南">📡 协议接入指南</a>
    &nbsp;·&nbsp;
    <a href="Markdown/design.md">📘 架构设计文档</a>
    &nbsp;·&nbsp;
    <a href="CHANGELOG.md">📝 更新日志</a>
  </p>
</div>

---

## ✨ 项目简介

**S7Relay** 是一款面向工业自动化现场联调、教学研究与个人学习场景的西门子 PLC 数据采集与多协议转发桌面网关。基于 **.NET 8.0 + WPF + WPF-UI (Win11 Fluent Design)** 构建，采用单文件独立发布（Self-Contained），**双击即用，无需现场安装 .NET 运行时或 Office**。

### 核心亮点

- **🔌 西门子全系与跨品牌三协议直采**：
  - **S7CommPlus 符号协议（免改 PLC 组态）**：针对 S7-1200 / S7-1500（默认 `Auto` 智能自动适配），基于纯托管 TLS 1.3 / 旧版 Challenge / 明文自适应握手，**无需在博途勾选 PUT/GET、无需关闭「优化的块访问」、无需停机下载**；支持优化块符号采集、非优化块与 `M/I/Q` 绝对偏移自动映射直采（位/字/双字防碰撞），支持 PLC 访问保护密码（Windows DPAPI 本地加密）与单 DB 修改下载后自动重载目录自愈。
  - **OPC UA Client 协议（加密 PLC / 跨品牌通用）**：支持 S7-1200 / S7-1500 直接切至 OPC UA 采集，同时内置 **「通用 OPC UA 设备」** 型号对接 Kepware、汇川、倍福等任意标准 OPC UA Server；支持批量 `ReadAsync` 轮询、`Auto / None / Sign / SignAndEncrypt` 安全策略、匿名及用户名/密码认证、端点主机名自动修正与在线 `Objects` 节点树浏览导入。
  - **传统 S7 协议（PUT/GET 绝对地址）**：兼容 S7-200 SMART、S7-300、S7-400 及经典 1200/1500，支持 **`DB` / `M` / `I` / `Q`** 存储区及 **`Bool` / `Byte` / `Word` / `Int` / `DWord` / `DInt` / `Real` / `String`** 类型，支持按区/块合并批量读取与单次读取超时防假死。
- **📋 四合一灵活建点**：
  - **🔍 在线浏览 PLC / OPC UA 变量树**：支持 S7CommPlus（免 PUT/GET 拉取全部优化/非优化 DB 与博途多语言注释）与 OPC UA（递归浏览 `Objects` 节点树并自动解析 `TypeTree` 子类型），支持按分组筛选、关键字搜索与多选一键导入（跨设备同名自动加前缀防覆盖）。
  - **📄 博途 / STEP 7 `.db` 源文件导入**：支持直接拖拽 `.db` / `.awl` / `.scl` 文件，严格遵循西门子非优化块内存对齐规则（Bool 按位打包、偶数字节对齐、`VAR / VAR RETAIN`、嵌套 `STRUCT`、`ARRAY`、`STRING[n]`、跨行 `(* ... *)` 块注释及中文标识符）。
  - **📊 Excel 点表模板导出/导入**：基于 `MiniExcel`，零 Office 依赖，支持传统偏移地址、符号路径与 `字符串长度` 往返导入导出。
  - **✏️ UI 单条录入与批量管理**：支持「传统偏移 / 符号路径（NodeId）」双模式实时校验预览、全局唯一变量名校验、按设备筛选、多选批量删除、按筛选清空、Modbus 地址冲突/越界检测与一键自动分配。
- **🧪 内置仿真 PLC + 一键演示**：无需真实 PLC，点击 **「一键仿真演示」** 即刻生成仿真 PLC 与 8 个典型工业点位（正弦波、计数器、周期翻转 Bool、工单 String，并自动避开已有真实 PLC 的 Modbus 映射区间），支持 **「模拟断线 / 恢复在线」** 故障注入，离厂前即可联调全链路。
- **🚀 四大北向转发协议（`IForwarder` 插件式解耦）**：
  - **Modbus TCP Server**：映射至 `4xxxx` 保持寄存器，严格遵循 Modbus 大端线序，支持 `UnitId`（默认 `1` + 标准 `255` 及 `0`）、`ABCD / CDAB / BADC / DCBA` 32 位字节序、删除/改址自动清零残留寄存器与断线/停采自动清零。
  - **HTTP API（Kestrel）**：提供 `GET /api/tags`、`GET /api/tags/{*name}`、`GET /api/health`，内置 CORS 跨域支持与 `NaN/Infinity` 安全清洗，前端大屏/看板可直连。
  - **MySQL 实时表同步**：自动建表 `plc_realtime_data`，周期批量 `UPSERT`，区域无关小数格式化、密码 DPAPI 加密、启动不可达或断网自动退避重连与恢复。
  - **OPC UA Server**：基于 OPC Foundation 官方 SDK，证书自动生成与自愈，支持 `Objects/S7Relay/{PLC}/{Tag}` 浏览与 `ns=2;s={TagName}` 直连订阅，热重载动态同步节点类型与增删清理。
- **🛡️ 7×24 无人值守长稳保障**：
  - 独立通道、运行态快照隔离与智能退避重连（前 10 次 `2s → 5s → 10s`，随后 2 分钟低频探测，支持卡片一键「立即重连」）；
  - 运行中修改设备与点表支持**一键热重载采集**（不中断运行中的转发服务）；
  - 系统托盘防误关、隐藏托盘自动暂停 UI 刷新、冻结静态画刷、`--minimized` 无闪屏开机自启（自动校正移动目录后的 exe 路径）、Serilog 日志 10MB / 7 天自动滚动清理与 `.txt`/`.csv` 导出。

---

## 🏗️ 系统架构

```mermaid
flowchart LR
    PLC["西门子 PLC / 通用 OPC UA / 仿真 PLC\nS7-200 SMART · 300 · 400 · 1200 · 1500 · OPC UA"]
    ACQ["南向采集引擎 (AcquisitionManager / S7Poller)\nS7CommPlus (0x72) · OPC UA Client · 传统 S7 (0x32)\n批量合并 · 超时防挂死 · 智能退避重连"]
    HUB["内存数据总线 (TagHub)\nConcurrentDictionary 不可变快照解耦"]
    MODBUS["Modbus TCP Server\n(默认 502 · 标准大端 · 4xxxx)"]
    HTTP["HTTP API (Kestrel)\n(默认 8080 · JSON · CORS)"]
    MYSQL["MySQL 实时表\n(批量 UPSERT · 断网退避重试)"]
    OPCUA["OPC UA Server\n(默认 4841 · 热重载同步)"]
    UI["Win11 Fluent 桌面 UI\n500ms 降频拉取 · 托盘休眠 · 零闪屏自启"]

    PLC --> ACQ --> HUB
    HUB --> MODBUS
    HUB --> HTTP
    HUB --> MYSQL
    HUB --> OPCUA
    HUB --> UI
```

---

## 🔌 PLC 型号与协议兼容矩阵

| PLC 型号 | 支持协议 | 推荐模式 | 免开 PUT/GET | 优化 DB 块 | 在线浏览变量树 | 默认 Rack / Slot |
| :--- | :--- | :---: | :---: | :---: | :---: | :---: |
| **S7-1500** | S7CommPlus / 传统 S7 | `Auto`（自动） | ✅ | ✅ | ✅（含注释） | `0 / 1` |
| **S7-1200** | S7CommPlus / 传统 S7 | `Auto`（自动） | ✅ | ✅ | ✅（含注释） | `0 / 1` |
| **S7-300 / 400** | 传统 S7 (`0x32`) | `S7Classic` | 需开放访问 | 不适用 | ❌ | `0 / 2` |
| **S7-200 SMART** | 传统 S7 (`0x32`) | `S7Classic` | 默认支持 | 不适用（V 区 = DB1） | ❌ | `0 / 1` |
| **内置仿真 PLC** | 内存模拟信号源 | `Simulator` | ✅ 零硬件 | ✅（兼容传统与符号） | ✅（示例树） | 无需配置 |

---

## 🚀 快速开始

### 方式一：直接下载使用（推荐）

1. 前往 [Releases 页面](https://github.com/zkuangda/S7Relay/releases/latest) 下载 `S7Relay-v2.2.0-win-x64.zip`。
2. 解压后直接双击 **`S7Relay.exe`** 即可运行（Windows 11 x64 免安装环境，无需预装 .NET 运行时）。
3. 首次体验可在 **「设备与点表」** 页面点击 **【一键仿真演示】**，再点击顶部 **【启动服务】** 即可在 **「实时监控」** 查看动态数据并测试四大转发协议。

### 方式二：从源码编译与测试

环境要求：Windows 11 (x64)、[.NET 8.0 / 9.0 SDK](https://dotnet.microsoft.com/download)

```powershell
# 克隆仓库
git clone https://github.com/zkuangda/S7Relay.git
cd S7Relay

# 编译解决方案
dotnet build S7Relay.sln

# 运行全部 57 项单元测试与协议集成测试
dotnet test S7Relay.sln

# 发布 Win11 x64 单文件独立可执行程序
dotnet publish S7Relay/S7Relay.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish/win-x64
```

---

## 📡 北向协议接入指南

| 协议 | 默认端口 | 接口 / 地址格式 | 核心特性 |
| :--- | :---: | :--- | :--- |
| **HTTP API** | `8080` | `GET http://<IP>:8080/api/tags`<br>`GET http://<IP>:8080/api/tags/{name}`<br>`GET http://<IP>:8080/api/health` | JSON 输出、CORS 跨域、兼容含 `/` 变量名、`NaN/Infinity` 自动转 `null` |
| **Modbus TCP** | `502` | 保持寄存器 `40001`–`105536`<br>默认 `UnitId = 1`（同时响应 `255`） | 标准大端线序、1/2 寄存器映射、`ABCD/CDAB/BADC/DCBA`、删点与断线清零 |
| **OPC UA Server** | `4841` | `opc.tcp://<HostOrIP>:4841/S7Relay`<br>节点 ID：`ns=2;s={TagName}` | 兼容 UaExpert、Kepware、WinCC、Ignition、Python `asyncua`，热重载同步节点 |
| **MySQL 实时表** | `3306` | 默认表 `plc_realtime_data`（自动建表） | 主键 `tag_name`，每批 200 行 `UPSERT`，区域无关小数格式，断网自动退避重试 |

<details>
<summary><strong>📄 查看 HTTP API 响应示例与 MySQL 自动建表结构</strong></summary>

#### HTTP API（`GET /api/tags/Sim_Tank_Temp`）
```json
{
  "tagName": "Sim_Tank_Temp",
  "plcName": "Sim_PLC",
  "s7Address": "DB1.DBD2",
  "dataType": "Real",
  "value": 64.382,
  "quality": "Good",
  "qualityText": "正常",
  "updateTime": "2026-11-30 22:30:15.128"
}
```

#### MySQL 自动建表 DDL（`plc_realtime_data`）
```sql
CREATE TABLE IF NOT EXISTS `plc_realtime_data` (
    `tag_name` VARCHAR(191) NOT NULL,
    `tag_value` VARCHAR(512) NULL,
    `data_type` VARCHAR(32) NOT NULL,
    `quality` VARCHAR(32) NOT NULL,
    `update_time` DATETIME(3) NOT NULL,
    PRIMARY KEY (`tag_name`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
```

</details>

---

## ❓ 常见问题（FAQ）

<details>
<summary><strong>1. S7-1200 / S7-1500 需要改博途组态或勾选 PUT/GET 吗？</strong></summary>

不需要。将设备协议保持默认 **「智能自动选择」** 或选择 **「S7CommPlus」** 即可免 PUT/GET 直采，且支持优化的 DB 块。如果 PLC 设置了访问保护密码（或 TIA V17+ 开启了用户管理），在「编辑设备」中填写对应密码/用户名即可（本地采用 Windows DPAPI 加密存储）。
</details>

<details>
<summary><strong>2. 启动 Modbus TCP 502 端口或 OPC UA 端口提示失败怎么办？</strong></summary>

- Windows 上监听 `502` 等低端口若被防火墙或权限限制，可尝试以管理员身份运行，或将端口改为 `5020` 等高位端口；
- OPC UA 默认端口刻意设为 **`4841`**，以避开西门子/系统常见发现服务（`opcualds`）占用的 `4840` 端口。
</details>

<details>
<summary><strong>3. 移动了单文件 S7Relay.exe 的文件夹后，开机自启还生效吗？</strong></summary>

生效。从 `v2.1.0` 起，程序启动时会自动检测注册表自启路径与当前 `S7Relay.exe` 实际位置是否一致，若检测到目录移动会自动修正路径；并且开机 `--minimized` 启动会静默驻留托盘、不闪现主窗口。
</details>

---

## 📄 版权与使用许可

- **作者**：张旷达
- **联系邮箱**：`zkuangda@gmail.com`
- **版权声明**：`Copyright © 2026 张旷达. All rights reserved.`
- **开源许可**：本软件允许开源，**仅限个人学习、研究与非商业测试使用**；未经作者书面授权，**禁止用于任何商业用途、商业项目交付或商业生产环境运行**。任何引用、修改或非商业分发均须保留原作者署名与版权信息。详见 [LICENSE](LICENSE)。
