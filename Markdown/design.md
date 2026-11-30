# S7Relay 架构与工程设计文档（v2.1.0）

## 1. 项目定位与核心目标

- **软件名称**：**S7Relay**
- **运行平台**：Windows 11 (x64) 桌面端，面向工业自动化现场联调、运维及学习测试场景。
- **交付形态**：.NET 8 单文件独立发布（Self-Contained Single-File），双击即用，零外部运行时与 Office 依赖。
- **设计原则**：
  - **南向双协议全覆盖**：一套界面同时覆盖 `S7CommPlus (0x72)` 免 PUT/GET 直采与 `传统 S7 (0x32)` 绝对地址直采；
  - **四合一低门槛建点**：在线浏览 PLC 变量树、`.db` 源文件拖拽解析、Excel 模板导入导出、UI 单条录入并存；
  - **北向插件式解耦**：所有转发服务统一实现 `IForwarder`，通过内存总线 `TagHub` 彻底隔离读写阻塞；
  - **7×24 无人值守长稳**：独立采集通道、不可变快照、断线退避重连、热重载、托盘休眠、日志滚动与 DPAPI 凭据保护。

---

## 2. 技术栈与 NuGet 依赖清单

| 模块 | 依赖包 / 框架 | 用途与选型理由 |
| :--- | :--- | :--- |
| **基础框架** | **.NET 8.0 (`net8.0-windows`)** | LTS 长期支持，原生支持单文件压缩自解压发布 |
| **桌面 UI** | **WPF + `WPF-UI` (`3.0.5`)** | Win11 Fluent Design 视觉规范（Mica 背景、深/浅主题、圆角卡片） |
| **MVVM 架构** | **`CommunityToolkit.Mvvm` (`8.3.2`)** | 源生成 `[ObservableProperty]` / `[RelayCommand]`，零样板代码 |
| **S7CommPlus 采集** | **`DotNetProjects.S7CommPlusDriver` (`6.5.0`)** | 纯托管 BouncyCastle TLS 1.3 / 旧版 Challenge / 明文自适应握手，支持优化块符号读取与在线浏览 |
| **传统 S7 采集** | **`S7netplus` (`0.20.0`)** | 经典 PUT/GET 协议直连 S7-200 SMART / 300 / 400 / 1200 / 1500 |
| **Excel 读写** | **`MiniExcel` (`1.35.0`)** | 零 Office 依赖、低内存流式读写 `.xlsx` 点表模板 |
| **Modbus TCP** | **`FluentModbus` (`5.3.2`)** | 轻量纯托管 Modbus TCP Server，支持多 UnitId 与大端保持寄存器映射 |
| **HTTP API** | **内置 `Microsoft.AspNetCore.App` (Kestrel)** | Minimal API 内嵌 HTTP 服务与 CORS 支持，无额外外部依赖 |
| **MySQL 同步** | **`MySqlConnector` (`3.0.0`)** | 纯托管异步高性能 MySQL 驱动，支持连接池与批量 `UPSERT` |
| **OPC UA Server** | **`OPCFoundation.NetStandard.Opc.Ua.Server` (`1.5.374.126`)** | OPC 基金会官方标准 SDK，自动生成并自愈应用证书，兼容主流工控客户端 |
| **日志系统** | **`Serilog` (`4.1.0`) + `Serilog.Sinks.File` (`6.0.0`)** | 结构化安全模板输出，按 10MB / 7 天自动滚动清理 |
| **测试框架** | **xUnit** (`S7Relay.Tests`) | 覆盖核心模型、解析器、并发安全、XAML 图标校验及三大转发协议端到端集成测试（45 项） |

---

## 3. 总体架构与工程目录

采用 **「南向采集 — 内存总线 — 北向转发 — 独立 UI」** 四层完全解耦架构，由 `GatewayHost` 统一编排生命周期：

```text
S7Relay.sln
├── S7Relay/
│   ├── App.xaml / App.xaml.cs                  # 单实例互斥锁、主题初始化、--minimized 静默启动
│   ├── MainWindow.xaml / MainWindow.xaml.cs    # Fluent 主窗口、托盘防误关、异步退出编排
│   ├── Core/
│   │   ├── GatewayHost.cs                      # 核心宿主：统一管理配置、总线、采集与转发插件
│   │   ├── ConfigManager.cs                    # 原子写 config.json（快照副本 DPAPI 加密，不改活体内存）
│   │   ├── TagHub.cs                           # 线程安全内存数据总线（ConcurrentDictionary 不可变快照）
│   │   ├── Models/
│   │   │   ├── AppConfig.cs                    # 转发器与全局应用配置模型
│   │   │   ├── TagModels.cs                    # PlcConfig / TagConfig / TagRuntimeData（含 Clone 与校验）
│   │   │   └── Enums.cs                        # 型号、协议、数据类型、质量戳与中文文案扩展
│   │   └── Services/
│   │       ├── AppLogger.cs                    # Serilog 滚动日志 + 200 条内存环形缓冲 + 单调 Sequence
│   │       ├── AutoStartService.cs             # HKCU Run 开机自启管理与单文件迁移路径自校
│   │       ├── ErrorTranslator.cs              # 底层网络/S7/MySQL/端口异常中文化翻译
│   │       ├── ModbusAddressHelper.cs          # Modbus 寄存器 65536 上限校验、冲突检测与自动分配
│   │       └── SecretProtector.cs              # Windows DPAPI CurrentUser 凭据加解密
│   ├── Acquisition/
│   │   ├── AcquisitionManager.cs               # 多 PLC 通道生命周期、热重载与状态聚合
│   │   ├── IPlcTransport.cs                    # 南向传输抽象（ClassicS7 / S7CommPlus 共享状态机）
│   │   ├── S7Poller.cs                         # 单台 PLC 采集引擎（快照隔离、退避重连、内置仿真器）
│   │   ├── ClassicS7Transport.cs               # 传统 S7 批量分块读取与单次读超时防假死
│   │   ├── S7CommPlusTransport.cs              # S7CommPlus 符号与经典偏移防碰撞映射、单 DB 变更自愈
│   │   ├── S7PlusBrowserService.cs             # 在线变量树扫描与博途多语言注释拉取
│   │   └── Parsers/
│   │       ├── DbSourceParser.cs               # .db 源文件对齐推算（支持跨行块注释、嵌套结构、防 OOM）
│   │       └── ExcelTagParser.cs               # MiniExcel 点表模板双向解析（含字符串长度与区域无关缩放）
│   ├── Forwarding/
│   │   ├── IForwarder.cs                       # 北向转发插件统一接口
│   │   ├── ForwardingManager.cs                # 插件注册与启停调度
│   │   ├── ModbusTcpForwarder.cs               # Modbus TCP（大端线序、UnitId 支持、残留寄存器清零）
│   │   ├── HttpApiForwarder.cs                 # Kestrel Minimal API（CORS、NaN 清洗、含 / 路由）
│   │   ├── MySqlForwarder.cs                   # MySQL 实时表（批量 UPSERT、离线退避重试）
│   │   └── OpcUaForwarder.cs                   # OPC UA Server（动态类型更新、热重载节点清理）
│   └── UI/
│       ├── Views/                              # MonitorView / DevicesAndTagsView / ForwardingView / LogsView / AboutView
│       ├── ViewModels/                         # 对应 MVVM ViewModel（串行化开关锁、防重名校验）
│       ├── Controls/                           # PlcEditDialog / TagEditDialog / DbImportDialog / PlcSymbolBrowserDialog
│       ├── Converters/UiConverters.cs          # 静态冻结画刷转换器（零 7×24 GC 抖动）
│       └── Services/TrayIconService.cs         # 系统托盘图标与右键确认退出
└── S7Relay.Tests/
    ├── CoreAndParserTests.cs                   # 解析器、配置加密并发、总线、偏移索引、ViewModel 回归测试
    ├── ForwarderTests.cs                       # HTTP / Modbus TCP 原始报文 / OPC UA 客户端端到端集成测试
    └── XamlValidationTests.cs                  # 全量 XAML WPF-UI 图标名静态校验
```

---

## 4. 核心模块设计要点

### 4.1 南向采集层（Acquisition）

1. **双协议传输抽象（`IPlcTransport`）**：
   - `S7Poller` 构造时对 `PlcConfig` 与所属 `TagConfig` 执行深拷贝，确保运行中界面修改配置不会干扰活体采集线程，直到用户主动触发 **热重载采集**。
   - S7-1200 / S7-1500 默认采用 `Auto` 模式：优先走 `S7CommPlusTransport`（HMI 角色 `SIMATIC-ROOT-HMI`，不抢占博途下载连接）；当目标不支持 `0x72` 且未配置符号点位时，自动回退至 `ClassicS7Transport`（网络超时与密码错误不触发误回退）。
2. **传统 S7 批量合并与超时防护（`ClassicS7Transport`）**：
   - 按 `(Area, DbNumber)` 分组，相邻字节间隙 `<= 16` 且单块总长 `<= 200` 字节合并为单次 `ReadBytesAsync`，显著减少 TCP 往返。
   - 每次 `ReadBytesAsync` 均绑定独立超时 `CancellationTokenSource`，避免 `S7netplus` 底层 `NetworkStream.ReadAsync` 忽略 `ReadTimeout` 导致拔网线后永久挂起。
   - 单块 `ReadData` 异常仅标记该块点位 `Bad` 并按点位统计成败，不拖累同台 PLC 其他正常块。
3. **S7CommPlus 符号直采、经典偏移反查与目录自愈（`S7CommPlusTransport`）**：
   - 符号点位优先走 `GetTagsBySymbolsAsync` 批量解析，未命中时回退完整 `BrowseAsync`（兼容大小写与引号差异）。
   - 经典偏移索引以 `(Area, Db, ByteOffset, BitOffset, IsBool)` 为键并按 `Softdatatype` 择优匹配，彻底避免 `M0.0`（Bool）与 `MB0` / `MW0` / `MD0` 在同字节偏移下碰撞。
   - 当博途修改单个或多个 DB 块结构并在线下载后，连续 3 轮绑定读取失败即触发 `InvalidateSymbolCatalogAsync` + 重新绑定（部分失败限频 60 秒冷却），无需人工重启网关。
4. **退避重连策略**：
   - 前 10 次连续失败按 `2s → 5s → 10s` 快速退避；达到 10 次后自动降频为 **2 分钟低频探测**，避免无效建连占满日志与网络；支持设备卡片一键「立即重连」立即唤醒等待。

### 4.2 内存数据总线（`TagHub`）

- 基于 `ConcurrentDictionary<string, TagRuntimeData>`（忽略变量名大小写）实现读写无锁解耦。
- 所有写操作（`SyncTags` / `UpdateTag` / `MarkPlcQuality`）均写入新的不可变 `TagRuntimeData` 对象，避免转发插件或 UI 读取快照时出现字段撕裂。

### 4.3 北向转发插件（Forwarding）

所有转发器实现 `IForwarder`，并内置独立 `SemaphoreSlim` 串行化启停生命周期，避免 UI 快速切换开关或“保存并应用”引发并发竞态：

- **Modbus TCP Server**：
  - 每次刷新将打包后的 16 位寄存器字通过 `BinaryPrimitives.WriteUInt16BigEndian` 写入底层缓冲区，确保线序严格符合 Modbus 大端协议；
  - 依据配置自动适配单从站（`UnitId = 0`）或多从站模式（配置 `UnitId` 默认 `1` + 标准 `255`）；
  - 追踪 `_occupiedRegisters`，点位被删除、取消映射或改址时自动清零原寄存器；单点值异常隔离处理，不中断同轮其他寄存器刷新。
- **HTTP API**：
  - 内嵌 Kestrel Minimal API，默认允许任意来源 CORS；
  - 路由 `/api/tags/{*name}` 兼容含 `/` 变量名；序列化前将非有限浮点（`NaN` / `Infinity`）清洗为 `null`，防止单个异常点位导致全量接口 500。
- **MySQL 实时表**：
  - 仅维护单张实时快照表 `plc_realtime_data`（每批 200 行参数化 `INSERT ... ON DUPLICATE KEY UPDATE`）；
  - 启动期若 MySQL 尚未就绪，仍启动后台循环按 `2s → 5s → 15s → 30s` 退避重试并限频记日志，恢复后自动建表续写；数值使用 `InvariantCulture` 格式化，杜绝跨区域小数逗号。
- **OPC UA Server**：
  - 内部目录节点使用 `__Root.S7Relay` / `__PLC.{name}` 作为 `NodeId`，彻底避免与同名点位（如 `S7Relay`、`PLC.PLC_1`）碰撞；
  - 运行中支持缩放后 `double` / `LReal` 的动态 `DataType` 同步，热重载删除或迁移点位时同步移除旧节点与空 PLC 目录；
  - 关闭匿名访问时配置 `UserTokenType.Certificate` 策略，保证服务校验与证书客户端正常接入。

### 4.4 7×24 长稳运行与安全机制

1. **凭据本地加密**：`ConfigManager.Save` 构建独立快照副本并对 MySQL 与 PLC 密码执行 Windows DPAPI 加密，通过 `.tmp` 临时文件原子替换 `config.json`，全程不修改内存中的活体配置。
2. **生命周期闭环**：`App` 精确追踪互斥锁所有权避免第二实例退出异常；关闭“最小化到托盘”时先拦截关闭事件，异步停止采集与全部非 `Stopped` 转发插件后显式 `Shutdown()`，杜绝僵尸进程。
3. **UI 低开销刷新**：`--minimized` 启动不闪现主窗口；隐藏到托盘期间暂停 500ms UI 定时器，所有状态画刷均为静态 `Freeze()` 实例，日志视图基于 `AppLogger.Sequence` 按需刷新。
