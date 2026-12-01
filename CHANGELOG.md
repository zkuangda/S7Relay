# Changelog

本项目版本遵循语义化版本规范（Semantic Versioning）。

## [v2.2.0] - 2026-11-30

新增南向 **OPC UA Client 采集模式**与**通用 OPC UA 设备**支持，并完成一轮深度稳定性与安全回归修复（共 57 项自动化测试）。

### Added
- **南向 OPC UA Client 批量 `ReadAsync` 采集通道**（`OpcUaClientTransport`）：
  - 支持西门子 S7-1200 / S7-1500 直接切换为 OPC UA Client 协议采集（适合加密/严格访问保护且仅开放 OPC UA 的现场 PLC）。
  - 新增 **「通用 OPC UA 设备」**（`GenericOpcUa`）型号，支持对接 Kepware、汇川、倍福等任意标准 OPC UA Server。
  - 支持 `Auto / None / Sign / SignAndEncrypt` 安全策略与客户端独立 PKI 证书自动初始化（`%LocalAppData%\S7Relay\pki-client`），支持匿名与用户名/密码认证（密码 DPAPI 加密）。
  - 自动重写端点主机名并保留用户配置的 IP/端口，规避西门子 PLC 返回不可解析主机名导致的建连失败；接入 `KeepAlive` 心跳断线感知与统一重连状态机。
- **OPC UA 在线节点浏览**（`OpcUaBrowserService`）：复用现有「在线浏览」弹窗，递归浏览 `Objects` 变量树（自动跳过 `Server` 诊断子树），支持 `TypeTree` 子类型解析、批量属性读取与一键导入 `NodeId`。
- 补充 12 项 OPC UA Client 单元测试、安全策略与回归测试以及连接内置 `OpcUaForwarder` 的端到端回环测试。

### Fixed
- 修复 OPC UA `Auto` 模式下 `BadUserAccessDenied` 等非证书异常误降级至 `None` 明文信道的问题；端点选择优先匹配当前 `UserTokenType`（用户名密码/匿名）。
- 修复 OPC UA 浏览未传入 `session.TypeTree` 导致 `Duration`/`UtcTime` 等标量子类型被跳过的问题，并增加 `MaxVisitedNodes` 遍历上限与弹窗数组展开复选框联动。
- 修复点位编辑弹窗缩放系数输入 `NaN` / `Infinity` 绕过校验导致保存配置崩溃的问题。
- 修复 `GatewayHost.StartAllAsync` / `StopAllAsync` 缺少并发锁导致快速双击启停重入竞态的问题。
- 修复 `PlcEditDialog` 在 OPC UA / S7CommPlus 模式下仍强制校验已禁用 Rack/Slot 输入框的问题。
- 修复跨机或切换 Windows 账号迁移 `config.json` 时 DPAPI 密码解密失败静默清空无提示的问题，改为在日志中明确告警。

---

## [v2.1.0] - 2026-11-30

面向工业现场 7×24 无人值守场景的深度稳定性与协议修复版本（45 项自动化测试全部通过）。

### Fixed

#### 南向采集与点表解析
- 修复 `ClassicS7Transport.ReadBytesAsync` 缺少单次读取超时令牌，导致拔网线/TCP 半开连接时采集永久假死的问题，并改为按点位精确统计成败。
- 修复 `S7CommPlusTransport` 经典地址索引未区分 `Bool` 位与非 Bool 字/双字，导致 `M0.0` 与 `MB0`/`MW0`/`MD0` 同偏移碰撞读错数据的问题。
- 修复 `S7CommPlusTransport` 仅在全量点位失败时才触发目录自愈的局限，支持博途单独修改下载某个 DB 块后限频自动重载符号目录。
- 修复 `S7Poller` 全点位短暂读取失败恢复后 `State` 永久停留在 `Error` 无法回到在线态的问题。
- 修复 `S7Poller` 持有活体 `PlcConfig`/`TagConfig` 引用导致编辑配置未热重载即干扰运行中通道的问题。
- 修复 `S7PlusBrowserService` 在开启数组展开时放行未展开复合数组头（`ArrayElementCount > 0`）的问题。
- 修复 `DbSourceParser` 在 `VAR ... END_VAR` 中遇到嵌套 `STRUCT` 后丢弃后续字段、未处理 `VAR RETAIN`、未跳过跨行 `(* ... *)` 块注释、超大数组展开可能 OOM 以及部分固定长度未映射类型导致偏移错位的问题；新增中文/Unicode 标识符支持。
- 修复 `ExcelTagParser` 导出/导入丢失 `StringLength` 且受系统小数点区域设置影响的问题。

#### 北向转发插件
- **Modbus TCP**：修复保持寄存器在 x64 小端环境下按小端发包导致标准主站高低字节颠倒的问题，改为严格按 Modbus 标准大端线序写入；修复未注册 `UnitId` 导致从站号 `1` 断连的问题（完整支持 `UnitId = 1`、`255` 及单从站 `0`）；删除/取消映射/改址点位时自动清零残留寄存器；停采（`NotStarted`）遵循断线清零策略；单点 `NaN`/异常值隔离；补充 `65536` 寄存器上限校验。
- **HTTP API**：修复 `Real` 点位出现 `NaN`/`Infinity` 导致 `/api/tags` 返回 500 的问题；支持含 `/` 变量名路由（`/api/tags/{*name}`）；修复启动失败泄漏 `WebApplication` 与空 `ListenAddress` 异常。
- **OPC UA Server**：修复 `Scale != 1` / `LReal` 节点类型不匹配；热重载同步清理已删除/迁移节点及空 PLC 目录；隔离目录 `NodeId` 避免与同名点位冲突；修复 `AllowAnonymous = false` 时令牌策略为空的问题。
- **MySQL 实时表**：修复启动瞬间 MySQL 不可达时永久停留在 `Error` 不重试的问题，改为后台指数退避重试并限频记日志；数值统一使用 `InvariantCulture` 格式化，避免欧标系统小数逗号与小数值截断。

#### 桌面端生命周期、并发与 UI
- 修复关闭“最小化到托盘”后点击关窗未调用 `Shutdown()` 导致进程变僵尸并锁死单实例互斥锁的问题；修复第二实例退出时释放未持有互斥锁抛出 `ApplicationException` 的问题。
- 修复 `ConfigManager.Save` 原地加密覆盖内存密码导致并发认证失败的问题，改为独立快照副本序列化。
- 修复 `GatewayHost.StopAllAsync` 在仅存在 `Error`/`Starting` 转发器时提前返回未释放后台任务的问题。
- 修复 `TagHub.SyncTags` 原地修改运行态对象以及 `ModbusTcpForwarder` 跨线程枚举 `Config.Tags` 的并发隐患。
- 修复 `AppLogger` 将拼接字符串直接传入 Serilog 消息模板导致的 `{}` 解析异常与缓存抖动，并新增单调 `Sequence` 优化日志视图刷新。
- 修复 `--minimized` 开机自启闪现主窗口、隐藏托盘期间 UI 定时器空转、未冻结画刷持续分配及移动单文件 exe 目录后自启路径失效的问题。
- 修复编辑点位未校验重名、多 PLC 导入 `.db` 同名覆盖、「一键仿真演示」覆盖已有真实 PLC Modbus 地址、删除 PLC 缺少二次确认、转发端口绑定退格异常、正常状态徽章弹出空白 ToolTip、开机自启失败未回滚勾选框、PLC 弹窗 IPv4 校验过宽及拖拽 Excel 吞警告等问题。

---

## [v2.0.0] - 2026-11-30

### Added
- 新增 **S7CommPlus (`0x72`) 符号协议**直采支持：免 PUT/GET、支持 S7-1200/1500 优化 DB 块、纯托管 TLS 1.3 / 旧版 Challenge / 明文自适应握手与 PLC 访问密码 DPAPI 加密。
- 新增 **在线浏览 PLC 变量树**弹窗：支持在线拉取全部 DB 与 M/I/Q 符号及博途多语言注释，支持按块筛选、关键字搜索与批量勾选导入。
- 新增 `Auto` 双协议智能模式（优先 S7CommPlus，必要时自动回退传统 S7）。

---

## [v1.0.0] - 2026-11-30

### Added
- 初始版本发布：支持传统 S7 协议（S7-200 SMART / 300 / 400 / 1200 / 1500）与内置仿真 PLC。
- 支持 `.db` 源文件解析、Excel 模板导入导出与 UI 单条建点。
- 内置 Modbus TCP Server、HTTP API、MySQL 实时表同步、OPC UA Server 四大转发插件及 Win11 Fluent 桌面界面。
