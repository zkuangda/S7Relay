<div align="center">
  <img src="S7Relay/Assets/app.png" alt="S7Relay Logo" width="96" height="96" />
  <h1>S7Relay</h1>
  <p><strong>西门子 PLC 数据采集与多协议转发桌面网关（Windows 11 x64）</strong></p>
  <p>
    <img src="https://img.shields.io/badge/.NET-8.0%20LTS-512BD4?logo=dotnet" alt=".NET 8.0" />
    <img src="https://img.shields.io/badge/Platform-Windows%2011%20x64-0078D4?logo=windows11" alt="Windows 11 x64" />
    <img src="https://img.shields.io/badge/UI-WPF--UI%20Fluent-009999" alt="WPF-UI" />
    <img src="https://img.shields.io/badge/License-Non--Commercial-orange" alt="Non-Commercial License" />
  </p>
  <p>
    <a href="https://github.com/zkuangda/S7Relay/releases/latest"><strong>⬇️ 下载单文件免安装版 (Release)</strong></a>
    &nbsp;·&nbsp;
    <a href="Markdown/design.md">📘 架构设计文档</a>
  </p>
</div>

---

## ✨ 项目简介

**S7Relay** 是一款面向工业自动化现场与学习联调场景的西门子 PLC 数据采集与多协议转发网关。基于 **.NET 8.0 + WPF + WPF-UI (Win11 Fluent Design)** 开发，采用单文件独立发布（Self-Contained），**双击即用，无需现场安装 .NET 运行时或 Office**。

### 核心特性

- **🔌 西门子全系双协议直采**：
  - **S7CommPlus 符号协议（免改 PLC 组态）**：针对 S7-1200 / S7-1500（默认 `Auto` 智能自动适配），基于纯托管 TLS 1.3 / 旧版 Challenge / 明文自适应握手，**无需在博途勾选 PUT/GET、无需关闭「优化的块访问」、无需停机下载**，支持优化块符号采集、非优化块 `DBx.DBDx` 自动映射直采与 PLC 访问保护密码（Windows DPAPI 本地加密）；
  - **传统 S7 协议（PUT/GET 绝对地址）**：兼容 S7-200 SMART、S7-300、S7-400 及经典 1200/1500，支持 **`DB` / `M` / `I` / `Q`** 存储区及 **`Bool` / `Byte` / `Word` / `Int` / `DWord` / `DInt` / `Real` / `String`** 数据类型。
- **🧪 内置仿真 PLC + 一键演示**：无需真实硬件，点击 **「一键仿真演示」** 3 秒生成仿真 PLC 与 8 个典型工业点位（正弦波、计数器、翻转 Bool、工单 String），并支持 **「模拟断线 / 恢复在线」** 故障注入，离厂前即可联调全链路。
- **📋 四合一灵活建点**：
  - **🔍 在线浏览 PLC 变量树（S7CommPlus）**：免 PUT/GET 直连 S7-1200 / S7-1500，在线扫描 CPU 中全部优化块与非优化块变量，支持关键字检索与多选一键导入点表；
  - **博途 / STEP 7 `.db` 源文件导入**：支持直接拖拽 `.db` 文件，严格按西门子内存对齐规则（Bool 按位打包、2/4 字节偶数字节对齐、嵌套 `STRUCT`、`ARRAY`、`STRING[n]`）自动推算偏移量；
  - **Excel 点表模板导出/导入**：基于 `MiniExcel`，零 Office 依赖，同时支持传统偏移列与 `符号路径` 列一键导出模板与批量导入；
  - **UI 单条录入与批量管理**：支持「传统偏移地址 / 符号路径」双模式实时校验预览，支持按 PLC 筛选、多选批量删除、清空点表、Modbus 地址冲突检测与一键自动分配。
- **🚀 四大北向转发协议（`IForwarder` 插件式解耦）**：
  - **Modbus TCP Server**：映射至 `4xxxx` 保持寄存器，支持 `ABCD` / `CDAB` / `BADC` / `DCBA` 字节序与 PLC 断线自动清零选项；
  - **HTTP API**：内嵌 Kestrel，提供 `GET /api/tags`、`GET /api/tags/{name}`、`GET /api/health`（已开启 CORS 跨域，前端大屏可直连）；
  - **MySQL 实时表同步**：自动建表 `plc_realtime_data`，周期性单条批量 `UPSERT`，密码采用 Windows DPAPI 本地加密存储；
  - **OPC UA Server**：基于 OPC Foundation 官方 SDK，自动生成并自愈证书，支持局域网与本机免配置直连订阅（`Objects/S7Relay/{PLC}/{Tag}`，节点 ID `ns=2;s={Tag}`）。
- **🛡️ 7×24 无人值守长稳保障**：
  - 按存储区/DB 块合并批量读取、单块 DB 异常隔离不拖累其他正常块；
  - 独立通道与智能退避重连（前 10 次 `2s → 5s → 10s`，之后降频为 **2 分钟低频探测**，支持卡片一键「立即重连」）；
  - 运行中修改配置支持**一键热重载采集**（不中断转发服务）；
  - UI 500ms 降频刷新、默认暗色 Fluent 界面与多分辨率自适应、系统托盘防误关、开机自启、Serilog 日志 10MB/7天自动滚动清理与 `.txt`/`.csv` 一键导出。

---

## 🏗️ 系统架构

```mermaid
flowchart LR
    PLC["西门子 PLC / 仿真 PLC\n(S7-200 SMART / 300 / 400 / 1200 / 1500)"]
    ACQ["南向采集引擎 (S7Poller)\n批量合并读取 · 单块隔离 · 智能退避重连"]
    HUB["内存数据总线 (TagHub)\nConcurrentDictionary 线程安全解耦"]
    MODBUS["Modbus TCP Server\n(默认 502)"]
    HTTP["HTTP API (Kestrel)\n(默认 8080 · CORS)"]
    MYSQL["MySQL 实时表\n(批量 UPSERT)"]
    OPCUA["OPC UA Server\n(默认 4841)"]
    UI["Win11 Fluent 桌面 UI\n500ms 降频拉取 · 托盘防误关"]

    PLC --> ACQ --> HUB
    HUB --> MODBUS
    HUB --> HTTP
    HUB --> MYSQL
    HUB --> OPCUA
    HUB --> UI
```

---

## 🚀 快速开始

### 方式一：直接下载使用（推荐）
1. 前往 [Releases 页面](https://github.com/zkuangda/S7Relay/releases/latest) 下载 `S7Relay-v2.1.0-win-x64.zip`。
2. 解压后直接双击 **`S7Relay.exe`** 即可运行（Windows 11 x64 免安装环境）。
3. 首次体验可在 **「设备与点表」** 页面点击 **【一键仿真演示】**，再点击顶部 **【启动服务】** 即可查看实时数据并测试各转发协议。

### 方式二：从源码编译运行

环境要求：Windows 11 (x64)、[.NET 8.0 / 9.0 SDK](https://dotnet.microsoft.com/download)

```powershell
# 克隆仓库
git clone https://github.com/zkuangda/S7Relay.git
cd S7Relay

# 编译解决方案
dotnet build S7Relay.sln

# 运行全部单元测试与集成测试
dotnet test S7Relay.sln

# 发布 Win11 x64 单文件独立可执行程序
dotnet publish S7Relay/S7Relay.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish/win-x64
```

---

## 📡 北向协议快速参考

| 协议 | 默认端口 | 接口 / 地址格式 | 说明 |
| :--- | :---: | :--- | :--- |
| **HTTP API** | `8080` | `GET http://<IP>:8080/api/tags`<br>`GET http://<IP>:8080/api/tags/{name}`<br>`GET http://<IP>:8080/api/health` | 返回 JSON，包含值、质量戳与时间戳，支持 CORS 跨域 |
| **Modbus TCP** | `502` | 保持寄存器 `40001+` | 支持 1/2 寄存器映射、`ABCD`/`CDAB`/`BADC`/`DCBA`、断线清零 |
| **OPC UA Server** | `4841` | `opc.tcp://<HostOrIP>:4841/S7Relay`<br>节点 ID：`ns=2;s={TagName}` | 兼容 UaExpert、Kepware、WinCC、Ignition、Python `asyncua` |
| **MySQL 实时表** | `3306` | 默认表 `plc_realtime_data` | 主键 `tag_name`，周期性单条批量 `INSERT ... ON DUPLICATE KEY UPDATE` |

---

## 📄 版权与使用许可

- **作者**：张旷达
- **联系邮箱**：`zkuangda@gmail.com`
- **版权声明**：`Copyright © 2026 张旷达. All rights reserved.`
- **开源许可**：本软件允许开源，**仅限个人学习、研究与非商业测试使用**；未经作者书面授权，**禁止用于任何商业用途、商业项目交付或商业生产环境运行**。任何引用、修改或非商业分发均须保留原作者署名与版权信息。详见 [LICENSE](LICENSE)。
