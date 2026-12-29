# Serial AI Hub — 需求规格与架构设计 (V1.0)

> 独立项目，与 `debugbox_v1` 无关。专为 Windows 嵌入式/硬件调试场景设计，解决物理串口独占导致 **Xshell（人工）** 与 **AI 代理** 无法同时看日志、同时操作的问题。

---

## 1. 背景与核心痛点

1. Windows 下的物理串口（如 `COM13`、`COM20`）默认**独占访问**。
2. 当工程师使用 **Xshell** 打开 `COM13` 调试设备时，AI 代理无法访问该串口读取日志或发送命令；反过来，若 AI 占用串口，工程师无法实时看到设备输出，也无法随时手动接管。
3. 多板联调场景中（如主控板 `COM13` + 从机/MCU `COM20`），需要**同时监控多路串口**并按统一时间轴关联排查。
4. Windows 10/11 下安装开源内核虚拟串口驱动（如 `com0com`）容易触发驱动签名拦截（错误代码 52 / Secure Boot 冲突），部署成本高。

---

## 2. 产品目标与设计原则

- **零驱动折腾，原生适配 Xshell**：本地守护进程独占物理串口，每个托管端口暴露标准 **RFC 854 Telnet** 本地端口（如 `COM13 -> 127.0.0.1:10013`、`COM20 -> 127.0.0.1:10020`），Xshell 直接用 `TELNET` 协议接入，逐字符实时交互（支持 ANSI 颜色、`Tab`、方向键、`Ctrl+C`、`vi/top`），完全无需安装虚拟串口驱动。
- **人机同源输出，完整审计输入**：
  - 设备 RX 输出 100% 同步广播给 Xshell、Web 控制台与 AI；
  - 所有 TX 输入记录精确毫秒时间戳与来源（`tx_human` / `tx_ai`），不丢不混。
- **文本 + Hex 双模式**：同时满足 Linux/U-Boot/RTOS Shell/AT 等交互式文本场景，以及 Modbus/自定义二进制 Hex 协议帧调试。
- **按端口独立权限仲裁 & 人工最高优先**：
  - 每个端口独立切换：`manual`（纯人工）、`ai_readonly`（AI 只读看日志）、`ai_takeover`（AI 接管/人机协同）；
  - 全局一键急停（Emergency Stop），随时立即阻断所有 AI 写入；
  - 写通道原子加锁排队，杜绝人机并发写入导致字节交错/黏包。
- **AI 标准接入（MCP + CLI + REST/SSE）**：
  - 提供标准 **MCP (Model Context Protocol)** `stdio` 服务，可直接接入 Antigravity / Claude Code / Cursor；
  - 同时提供 `cli` 命令行和本地 HTTP/SSE 接口，任何脚本或 AI 代理均可无缝调用。
- **Windows 零依赖单文件部署**：基于 Windows 内置 .NET Framework 4.x (`csc.exe` + `System.IO.Ports.SerialPort`) 编译为单一可执行文件 `bin\serial-ai-hub.exe`，无需安装 Python、Node.js 或任何第三方驱动/运行库。

---

## 3. 系统架构

```text
物理串口设备                        本地单一进程 (serial-ai-hub.exe serve)                  接入端
                                ┌────────────────────────────────────────────┐
[设备1 UART] ── COM13 (独占) ──>│  HubManager (多端口管理 / 跨口时间线 / 急停)   │──> Xshell 7 (TELNET 127.0.0.1:10013)
                                │    ├── PortSession [COM13]                  │
[设备2 UART] ── COM20 (独占) ──>│    │     ├── SerialTransport (自动重连)       │──> Xshell 7 (TELNET 127.0.0.1:10020)
                                │    │     ├── TelnetServer (RFC854 字符模式)   │
(仿真演练)   ── SIM13 / SIM20 ─>│    │     ├── WriteLock + Mode仲裁             │──> 浏览器 Web 控制台 (http://127.0.0.1:18080)
                                │    │     └── RingBuffer + JSONL/RAW 落盘      │      (双口分屏 / 文本&Hex / 权限开关 / 急停)
                                │    └── PortSession [COM20]                  │
                                │  HttpServer (纯 TcpListener HTTP/1.1 + SSE) │<── serial-ai-hub.exe mcp (给 Antigravity/Claude/Cursor)
                                └────────────────────────────────────────────┘<── serial-ai-hub.exe cli (给脚本/终端/AI)
```

---

## 4. 关键技术细节

### 4.1 面向 Xshell 7 的 Telnet 协议适配 (`TelnetServer.cs`)
若仅做简单 Raw TCP 转发，Xshell 使用 `TELNET` 连接时会产生三大问题：连接瞬间把 `IAC` 协商字节发给设备导致乱码、默认行缓冲导致 `Tab`/`Ctrl+C` 失效、`0xFF` 字节被吞。

本系统实现了完整的 RFC 854 服务端协商与状态机：
1. 客户端连入立即下发：`IAC WILL ECHO`、`IAC WILL SGA`、`IAC WILL BINARY`、`IAC DO BINARY`；
2. 入站流经状态机剥离所有 `IAC` 命令及 `SB ... SE` 子协商，绝不向物理串口泄漏任何协商字节；
3. `IAC IAC` (`0xFF 0xFF`) 还原为单字节 `0xFF`；收到 `IAC BRK` 时可映射触发串口 Break；
4. 出站流自动将设备数据中的 `0xFF` 转义为 `0xFF 0xFF`，确保二进制数据透明传输；
5. 可按端口配置 `mirror_ai_tx_to_telnet`：
   - 默认 `false`（适合 Linux/U-Boot 等自带回显设备及 Hex 协议，避免重复显示或污染字节流）；
   - 开启 `true` 时（适合无回显的纯文本串口），AI 发指令会向 Xshell 推送一行黄色 ANSI 提示，让工程师无需切屏即可看到 AI 动作。

### 4.2 权限模式与安全仲裁 (`PortSession.cs`)

| 模式 | Xshell / Web 人工 | AI 读日志 | AI 发送指令 / 控线 | 典型场景 |
|---|---|---|---|---|
| `manual` | 可读可写 | 允许只读状态（或可按需静音） | ❌ 拒绝 | 人工独占调试、固件烧录等高危操作 |
| `ai_readonly` | 可读可写 | ✅ 实时/历史可读 | ❌ 拒绝 | 让 AI 盯 `COM20` 日志协助排障，不干预硬件 |
| `ai_takeover` | 可读可写（最高优先） | ✅ 实时/历史可读 | ✅ 允许（受写锁与人工保护窗约束） | 授权 AI 在 `COM13` 交互执行诊断与测试 |

- **人工介入保护窗 (`human_priority_pause_ms`)**：默认 1500 ms。当人工刚在 Xshell 或 Web 发送指令时，AI 的写入请求会自动检测保护窗（可设为 0 关闭），防止人机同时敲命令导致状态错乱。
- **全局急停 (`estop`)**：一键激活后立刻拦截全端口所有 AI 写入与控制线操作，直至人工显式解除。

### 4.3 统一日志与跨口关联
每条收发事件包含统一结构：
- `global_seq`：全局单调递增序号（跨 `COM13`/`COM20` 严格有序）
- `seq`：端口内单调递增序号
- `ts_ms`：UTC 毫秒时间戳（`ts_iso` 为本地可读时间）
- `port` / `alias`：端口名与业务别名
- `source`：`rx`（设备输出）、`tx_human`（人工输入）、`tx_ai`（AI 输入）、`sys`（上下线/重连/模式变更等系统事件）
- `text`（UTF-8 文本视图）与 `hex`（原始十六进制字节，空格分隔）

所有事件实时落盘至 `logs/<PORT>_<YYYYMMDD>.jsonl`，纯 RX 原始字节同时追加到 `logs/<PORT>_<YYYYMMDD>.raw.log`。

---

## 5. MCP 工具清单 (`serial-ai-hub.exe mcp`)

| 工具名 | 作用 |
|---|---|
| `serial_list_ports` | 列出所有已托管端口（状态、别名、模式、Telnet 端口、Xshell 连接数）及本机物理 `COMx` 列表 |
| `serial_get_status` | 查看全局急停状态及单口/全口统计信息 |
| `serial_read_logs` | 读取单口或跨多口联合日志（支持 `after_seq` / `after_global_seq` 增量拉取、`limit`、`sources` 过滤、`format=text\|hex\|both`） |
| `serial_send` | 向指定端口发送文本、Hex 字节或控制键（`ctrl_c`/`ctrl_d`/`ctrl_z`/`enter`/`break`），受端口模式与急停校验 |
| `serial_send_and_expect` | 发送文本或 Hex 后等待设备 RX 匹配关键词/正则/Hex 片段或超时，返回期间全部输出与匹配结果 |
| `serial_set_control_lines` | 在 `ai_takeover` 模式下设置 DTR / RTS 电平 |
| `serial_open_port` | 动态新增或重配托管串口（支持指定物理 `COMx` 或仿真口 `SIMxx`，默认以安全模式 `ai_readonly` 启动） |

---

## 6. 本地 HTTP / SSE 接口概要

基础地址：`http://127.0.0.1:18080`（仅绑定本机回环地址 `127.0.0.1`，不对外网暴露）

- `GET /` — 内嵌离线单页 Web 控制台
- `GET /api/health` — 健康检查与版本信息
- `GET /api/system-ports` — 枚举 Windows 当前物理 `COMx`
- `GET /api/ports` — 获取所有托管端口状态与全局急停标志
- `POST /api/ports` — 动态添加/更新托管端口
- `DELETE /api/ports/{port}` — 停止并移除托管端口
- `POST /api/ports/{port}/mode` — 切换模式 (`manual` / `ai_readonly` / `ai_takeover`) 及开关项
- `POST /api/ports/{port}/reconnect` — 触发串口立即重连
- `POST /api/ports/{port}/send` — 发送文本/Hex/控制键（显式标明 `actor`: `human` 或 `ai`）
- `POST /api/ports/{port}/expect` — 发送并等待匹配响应
- `POST /api/ports/{port}/control` — 设置 DTR / RTS / Break
- `GET /api/logs` — 查询单口或跨多口日志
- `GET /api/events` — SSE (`text/event-stream`) 实时推送全端口事件与状态变化
- `POST /api/estop` — 设置或解除全局急停
