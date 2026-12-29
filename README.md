# Serial AI Hub

**让 Xshell（人工）与 AI 代理同时查看、同时操作电脑上的多个串口（如 `COM13`、`COM20`）。**

Windows 零依赖单文件工具（无需安装 Python、Node.js 或虚拟串口驱动），提供 **Xshell Telnet 无缝桥接 + Web 路由管理界面 + AI 标准 MCP / CLI 接口**。

---

## 一、背景与需求

1. **串口独占痛点**：Windows 物理串口（`COMx`）同一时间只能被一个程序打开——Xshell 打开后 AI 读不到日志，AI 占用后人无法实时查看与手动干预。
2. **虚拟串口驱动门槛高**：在 Windows 10/11 上安装开源虚拟串口驱动（如 `com0com`）容易触发驱动签名拦截或 Secure Boot 冲突。
3. **多口与安全协作需求**：联调时常需同时监控多路串口（文本终端 + Hex 二进制协议），并清楚区分设备输出、人工输入与 AI 输入，做到**人工优先、可只读观察、可授权接管、可一键急停**。

---

## 二、适用场景

- **人机协同调试开发板**：Xshell 照常连 Linux / U-Boot / RTOS / AT 终端操作，AI 同步读取同一份实时日志协助定位问题，或在授权后接管执行排查命令。
- **多串口联调（如 `COM13` + `COM20`）**：主控与从机/传感器双口同屏监控，AI 按统一毫秒时间戳跨口联合读取日志，定位先后时序问题。
- **文本与 Hex 二进制协议调试**：既支持 ANSI 彩色交互终端，也支持 Modbus/自定义二进制帧的 Hex 查看、发送与应答匹配。
- **频繁切换烧录与调试**：通过 Web 界面一键 **关闭路由** 即可彻底释放物理 COM 口给烧录工具，烧完再点 **开启路由** 或 **重新开启** 恢复。

---

## 三、实现方法（核心原理）

由本地轻量守护进程 `serial-ai-hub.exe` 统一独占物理串口，向上同时分发三个通道：

```text
物理串口 (COM13 / COM20)
        │  独占打开 + 断线自动重连 + 写通道加锁防串包
        ▼
  Serial AI Hub (本机 127.0.0.1)
   ├── Xshell 7       ──▶ RFC 854 Telnet (如 COM13→10013, COM20→10020)
   ├── Web 控制台      ──▶ http://127.0.0.1:18080 (COM 路由管理 / 分屏 / 文本&Hex / 权限与急停)
   └── AI 代理接入     ──▶ MCP Server (stdio) + CLI + HTTP/SSE
```

**关键机制：**
- **Xshell 零驱动适配**：内置完整 RFC 854 Telnet 协商（`WILL ECHO / WILL SGA / WILL&DO BINARY`），自动剥离全部 `IAC` 协商包、透明转义 `0xFF`，让 Xshell 以逐字符模式实时交互（`Tab`、方向键、`Ctrl+C`、ANSI 颜色均正常，体验与原生串口一致）。
- **人机同源数据**：物理串口收到的每个字节同步广播给 Xshell、Web 界面与 AI；所有收发按毫秒时间戳记录来源（`rx` / `tx_human` / `tx_ai` / `sys`）并自动落盘至 `logs/`。
- **分级权限与安全仲裁**：每个 COM 口独立切换 `纯人工 (manual)` / `AI只读 (ai_readonly)` / `AI接管 (ai_takeover)`；带人工输入优先保护窗与全局一键急停。

---

## 四、快速上手（3 步）

### 1. 启动服务与管理界面

双击 [start_hub.bat](start_hub.bat)，或在 PowerShell 运行：

```powershell
.\start.ps1
```

首次运行会自动调用 Windows 内置 `.NET Framework` 编译器生成 `bin\serial-ai-hub.exe`，从 `config.example.json` 初始化 `config.json`，并自动打开浏览器管理界面 **`http://127.0.0.1:18080`**。

### 2. 在界面配置并开启 COM 路由

1. 先断开 Xshell 中原本直连 `COM13` / `COM20` 的 Serial 会话。
2. 在左侧 **COM 路由管理** 中点击扫描到的物理 COM 口（或点击 `+ 新增 COM 路由`），配置波特率、别名与 Telnet 端口（填 `0` 自动映射为 `COM13 → 10013`、`COM20 → 10020`）。
3. 点击 **▶ 开启路由** 接管串口；随时可点 **■ 关闭路由**（释放物理 COM 口）、**↻ 重新开启** 或 **⚙ 编辑**，所有变更自动保存到 `config.json`。
4. *(无硬件体验：点击左侧 **⚡ 仿真演示**，立即生成 `SIM13` 交互终端与 `SIM20` Hex 设备供测试。)*

### 3. 用 Xshell 7 连接

在 Xshell 7 中新建会话：
- **协议（Protocol）**：`TELNET`
- **主机（Host）**：`127.0.0.1`
- **端口号（Port）**：`10013`（`COM13`）或 `10020`（`COM20`）

连上后即可正常查看与敲命令；需要让 AI 介入发命令时，在 Web 界面将该端口切到 **`AI接管`** 即可。

---

## 五、AI 接入方式

### 方式 A：MCP Server（推荐，支持 Antigravity / Claude Code / Cursor 等）

```json
{
  "mcpServers": {
    "serial-ai-hub": {
      "command": "C:\\work_c\\serial-ai-hub\\bin\\serial-ai-hub.exe",
      "args": ["mcp", "--url", "http://127.0.0.1:18080"]
    }
  }
}
```

提供工具：`serial_list_ports`、`serial_get_status`、`serial_read_logs`、`serial_send`、`serial_send_and_expect`、`serial_set_control_lines`、`serial_manage_port`。

### 方式 B：CLI 命令行

```powershell
# 查看已配置路由与本机物理 COM 口
.\bin\serial-ai-hub.exe cli list

# 开启 / 关闭（释放 COM 口）/ 重启路由
.\bin\serial-ai-hub.exe cli start COM13
.\bin\serial-ai-hub.exe cli stop COM13
.\bin\serial-ai-hub.exe cli restart COM13

# 读取 COM13 与 COM20 最新 100 条联合时间轴日志（支持 --after-global-seq 增量拉取）
.\bin\serial-ai-hub.exe cli read COM13,COM20 --limit 100

# 切换权限并执行“发送并等待匹配响应”
.\bin\serial-ai-hub.exe cli mode COM13 ai_takeover
.\bin\serial-ai-hub.exe cli expect COM13 --text "status" --line-ending crlf --expect "OK"

# 发送 Hex 二进制帧
.\bin\serial-ai-hub.exe cli send COM20 --hex "AA 55 01 02"
```

---

## 六、构建、测试与文档

```powershell
.\build.ps1   # 编译单文件 bin\serial-ai-hub.exe（依赖 Windows 内置 .NET Framework 4.x）
.\test.ps1    # 运行完整端到端自测（覆盖启停重启、Xshell Telnet 协商、Hex/0xFF、权限急停、SSE、MCP）
```

- 完整需求规格与系统架构见 [docs/PRD_and_Architecture.md](docs/PRD_and_Architecture.md)
- 开源协议：MIT License
