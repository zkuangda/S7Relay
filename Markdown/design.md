# S7Relay —— 西门子 PLC 数据采集与多协议转发网关设计规划书

## 1. 项目定位与核心指标

* **软件名称**：**S7Relay**
* **运行环境**：Windows 11 (x64) 专属，面向工业现场工控机及一线操作/运维人员。
* **部署形态**：单文件独立发布（Self-Contained），双击即用，无需现场安装 .NET 运行时或 Office。
* **核心目标**：采集层“三合一”灵活建点、转发层插件式解耦扩展、Win11 原生现代极简 UI（去术语化、低上手门槛）、支持 7×24 小时无人值守稳定运行。

## 2. 技术栈与 NuGet 依赖清单

| 模块 | 选型方案 | 选用理由 |
| :--- | :--- | :--- |
| **基础框架** | **.NET 8.0 (LTS)** | 性能优异、内存管理成熟、支持原生单文件裁剪发布 |
| **桌面 UI** | **WPF + `WPF-UI` (Fluent Design)** | 原生 Win11 现代视觉风格，支持浅色/深色主题自适应，控件精致轻量 |
| **架构模式** | **`CommunityToolkit.Mvvm`** | 微软官方轻量 MVVM 框架，彻底解耦界面与后台采集逻辑 |
| **PLC 采集** | **`S7netplus` + `DotNetProjects.S7CommPlusDriver`** | 双协议南向采集：既支持传统 `PUT/GET`（200 SMART/300/400/1200/1500 绝对偏移），又支持 `S7CommPlus`（1200/1500 免 PUT/GET、TLS 1.3/旧版 Challenge 自适应、优化块直采与在线变量浏览） |
| **Excel 处理** | **`MiniExcel`** | 零 Office 依赖，流式读写，极低内存占用 |
| **Modbus 服务** | **`FluentModbus`** | 纯 C# 编写，轻量稳定，快速构建 Modbus TCP Server |
| **HTTP 服务** | **内置 `Kestrel` (Minimal API)** | .NET 8 原生内置，零额外依赖，几行代码即可暴露 JSON 接口 |
| **MySQL 驱动** | **`MySqlConnector`** | 纯托管异步高性能驱动，替代臃肿的官方驱动 |
| **日志系统** | **`Serilog` + `Serilog.Sinks.File`** | 支持按文件大小/天数自动滚动删除，防止撑爆工控机硬盘 |

## 3. 总体架构与工程目录规划

采用**“南向采集 — 内存总线 — 北向转发 — 独立 UI”**四层解耦架构：

```text
S7Relay/
├── Core/
│   ├── Models/               # 点位定义(TagConfig)、实时数据(TagValue)、PLC配置(PlcConfig)
│   ├── TagHub.cs             # 内存数据总线 (ConcurrentDictionary)，采集与转发的唯一桥梁
│   └── ConfigManager.cs      # 本地 JSON 配置文件读写与持久化
├── Acquisition/
│   ├── S7Poller.cs           # 单台 PLC 独立采集引擎（含断线重连与批量读取优化）
│   └── Parsers/
│       ├── DbSourceParser.cs # 博途/STEP7 导出的 .db 文本源文件解析器
│       └── ExcelTagParser.cs # MiniExcel 点表模板导入/导出
├── Forwarding/
│   ├── IForwarder.cs         # 统一转发插件接口
│   ├── ModbusTcpForwarder.cs # 模块1：Modbus TCP Server
│   ├── HttpApiForwarder.cs   # 模块2：HTTP GET 被动拉取 API
│   ├── MySqlForwarder.cs     # 模块3：MySQL 实时表同步
│   └── OpcUaForwarder.cs     # [预留] 未来扩展占位
└── UI/
    ├── Views/                # 实时监控页、设备与点表页、转发服务页、运行日志页
    ├── ViewModels/           # 对应页面的 MVVM 逻辑
    └── Controls/             # 状态标签、单条点位录入弹窗等
```

## 4. 核心模块详细设计

### 4.1 采集层（Acquisition）

* **兼容范围与双协议模式**：
  * **S7-1200 / S7-1500**：支持三档协议模式——`Auto`（智能自动选择，推荐：优先走 `S7CommPlus` 免 PUT/GET 连接，目标不支持且无符号点位时自动回退传统 S7）、`S7CommPlus`（纯托管 BouncyCastle TLS 1.3 / HarpoS7 旧版 Challenge / 明文自适应，免开 PUT/GET、免关优化块、支持 PLC 访问密码 DPAPI 加密）、`S7Classic`（传统 PUT/GET）。
  * **S7-200 SMART / S7-300 / S7-400**：自动锁定传统 S7 协议（`0x32`），无需额外配置。
* **四种建点方式并存**：
  1. **🔍 在线浏览 PLC 变量树（S7CommPlus）**：免 PUT/GET 直连 S7-1200/1500 拉取全部 DB（含优化块与非优化块）及 M/I/Q 符号，支持按块筛选、关键字搜索与多选一键导入。
  2. **`.db` 源文件导入**：支持直接拖入博途/STEP 7“从块生成源”导出的 `.db` 文件，内置解析器按西门子内存对齐规则（Bool 按位打包，Word/Int/DInt/Real 偶数字节对齐）自动提取变量名、数据类型并推算偏移量。
  3. **Excel 模板导入/导出**：提供标准模板下载，支持传统偏移列（`存储区`/`DB号`/`偏移量`）与可选 `符号路径` 列双模式导入导出。
  4. **UI 界面单条录入**：支持在弹窗中切换「传统偏移地址」或「符号路径寻址」，自动校验并实时预览地址。
* **读取性能优化**：在界面与配置中保留 `DB1.DBD0` 的直观表达，底层采集循环优先调用 `S7netplus` 的 `ReadMultipleVars`（或按 DB 块合并 `ReadBytes`）批量读取，将单次轮询耗时控制在百毫秒级，降低 PLC 通信负荷。

### 4.2 内存数据总线（TagHub）

* 维护全局线程安全字典 `ConcurrentDictionary<string, TagRuntimeData>`。
* 每个点位包含：`TagName`（唯一键）、`Value`（当前值）、`DataType`、`Quality`（Good / Bad / Disconnected）、`UpdateTime`（时间戳）。
* 采集线程只负责写入，转发模块和 UI 只负责读取，彻底消除跨层阻塞。

### 4.3 转发层（Forwarding —— 插件式解耦）

所有转发模块均实现统一接口 `IForwarder`：

```csharp
public interface IForwarder
{
    string Name { get; }
    bool IsEnabled { get; set; }
    ForwarderStatus Status { get; }
    Task StartAsync(CancellationToken ct);
    Task StopAsync();
}
```

* **模块 1：Modbus TCP Server**
  * 监听可配置端口（默认 `502`）。
  * 将 `TagHub` 中的点位按配置映射到保持寄存器（4xxxx），支持 `Int16`（1 寄存器）、`Int32 / Float`（2 寄存器）及字节序选择（默认 `ABCD` 大端，支持在高级选项中切换 `CDAB`）。
* **模块 2：HTTP API（被动拉取）**
  * 内嵌 Kestrel 监听可配置端口（默认 `8080`）。
  * 提供 `GET /api/tags`（返回全量点位 JSON 数组）和 `GET /api/tags/{name}`（返回单点 JSON），包含值、质量戳和时间戳。
* **模块 3：MySQL 实时表同步**
  * **仅维护单张实时表** `plc_realtime_data`（主键 `tag_name`，字段 `tag_value`, `data_type`, `quality`, `update_time`），历史归档由上游自行处理。
  * 按可配置周期（如 1 秒）将内存数据拼装为单条批量 `INSERT INTO ... ON DUPLICATE KEY UPDATE` 语句写入，避免高频单条 SQL 压垮数据库。
* **未来扩展**：新增 OPC UA Server 或 MQTT 时，只需新建类实现 `IForwarder` 并在启动容器注册即可，无需改动采集层和总线代码。

### 4.4 长稳运行保障机制

1. **独立通道与退避重连**：每台 PLC 运行独立异步任务，断线后显式释放 Socket，采用退避间隔（2s → 5s → 10s）自动重连，单台掉线不影响其他 PLC。
2. **UI 降频刷新**：严禁采集线程直接触发界面重绘。UI 仅通过独立的 `DispatcherTimer`（默认每 500ms）从 `TagHub` 拉取当前视图数据，杜绝界面卡顿与内存泄漏。
3. **防误操作保护**：点击窗口右上角关闭按钮默认**最小化到系统托盘**，真正退出需右键托盘并二次确认；支持一键勾选“开机自启”。
4. **日志自清理**：Serilog 限制单日志文件最大 10MB，最多保留最近 7 天，自动清理旧日志。

## 5. 现代化与低门槛 UI/UX 设计（Win11 Fluent 风格）

界面设计的核心原则是**“现代克制、文案直白、隐藏复杂性”**：

* **视觉风格**：严格遵循 Windows 11 Fluent Design 规范（Mica 云母背景、圆角卡片、合理留白、标准字号层级），避免传统工控软件密密麻麻的表格与复古弹窗。
* **文案友好化**：
  * 所有状态和报错翻译为易懂的中文人话（例如将 `SocketException / Timeout` 显示为“无法连接 PLC，请检查网线或 IP”，将质量戳显示为“正常 / 通信中断”）。
  * 表单项附带简短清晰的引导说明（如在 S7-1200/1500 选项旁提示“需在博途中关闭优化块访问并允许 PUT/GET”）。
* **渐进式信息披露**：主界面只保留日常高频必填项；字节序、采集超时、重连间隔等专业参数统一收纳进“高级设置”折叠面板，不干扰普通使用者。
* **页面结构（左侧极简导航 + 顶部状态条）**：
  * **顶部状态栏**：简洁的**【启动 / 停止】**主控按钮，右侧以轻量状态标签展示：`PLC 在线 (2/2)`、`转发服务运行中`、`运行时长`。
  * **实时监控（默认页）**：带快速搜索和“仅看异常”过滤；表格清爽展示变量名、S7 地址、当前值、状态标签、更新时间。
  * **设备与点表**：上方为 PLC 卡片列表（支持一键“测试连接”）；下方为点表区，提供**【手动添加】**、**【导入 .db】**、**【导入 Excel】**、**【下载模板】**四个清晰入口。
  * **转发服务**：卡片式布局，依次排列 **Modbus TCP**、**HTTP API**、**MySQL 实时表**（以及置灰的 **OPC UA 预留位**）。每张卡片右上角配独立开关，下方仅展示端口/地址等核心配置与“测试连接”按钮。
  * **运行日志**：仅展示最近 200 条关键事件（启停、断线重连、写入异常），支持按级别筛选和一键打开日志目录。

## 6. Antigravity 分阶段实施路线图

建议在 Antigravity 中按以下 4 个阶段逐步生成与验证：

1. **Phase 1（骨架与核心采集）**：搭建 `S7Relay`（.NET 8 WPF + WPF-UI + MVVM）工程骨架；完成 `TagHub`、JSON 配置持久化、`S7netplus` 采集引擎及“手动添加点位 + 实时监控页”联调跑通。
2. **Phase 2（批量建点能力）**：实现 `MiniExcel` 模板导出/导入，以及博途 `.db` 源文件文本解析器，验证偏移量自动计算准确性。
3. **Phase 3（插件式转发层）**：定义 `IForwarder` 接口，依次实现 `HttpApiForwarder` → `ModbusTcpForwarder` → `MySqlForwarder`，并在转发服务页挂载独立开关。
4. **Phase 4（长稳加固与打包）**：加入系统托盘防误关、开机自启、Serilog 日志滚动清理，最后配置 `.csproj` 为 Win11 x64 单文件独立发布并压测稳定性。