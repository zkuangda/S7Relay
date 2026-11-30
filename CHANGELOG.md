# Changelog

本项目版本遵循语义化版本规范（Semantic Versioning）。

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
