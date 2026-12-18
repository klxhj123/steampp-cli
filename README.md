# SteamPP CLI

[English](docs/README.en.md) | **简体中文**

**专为无 GUI 服务器设计的轻量级开发者加速器** —— 解决国内服务器访问 GitHub / Docker Hub / npm 慢的问题。

单文件、免运行时、内存约 25MB，2核2G 轻量服务器可直接跑。

```bash
scp steampp server:/tmp/ && ssh server /tmp/steampp start
```

## 为什么做这个

国内云服务器（阿里云 / 腾讯云 / 学生机）普遍是 2核2G、无图形界面：

- Watt Toolkit 需要图形界面，装不了
- dev-sidecar 基于 Electron，内存吃不下
- FastGithub 要装 .NET 运行时
- 手动改 hosts，IP 一挂就得重新找

这个项目就是填这个空：**一个二进制文件，scp 上去就能用。**

## 特性

| 特性 | 说明 |
|------|------|
| 单文件部署 | 自包含 .NET 8 发布，目标机无需任何运行时 |
| 三协议一体 | HTTP 代理 + SOCKS5 + 反向代理 |
| 内置加速 IP 池 | 25 个常用域名，开箱即用 |
| 故障自动切换 | IP 不可达进黑名单 2 分钟，自动换下一个 |
| 低配模式 | `--low-spec` 关闭 DoH/脚本、缩小缓冲区、限制并发 |
| 一键配置 | `setup all` 自动配好 git / npm / apt / pip |
| 默认安全 | 监听 `127.0.0.1`，不对外暴露端口 |

## 端口

| 端口 | 用途 |
|------|------|
| `26501` | HTTP 代理（git / npm / pip / apt / 浏览器） |
| `26502` | HTTP 反向代理 |
| `26503` | HTTPS 反向代理 |
| `1080` | SOCKS5（SSH / git over SSH） |

## 安装

### 方式一：二进制直接运行（推荐）

```bash
wget https://github.com/<your-name>/<repo>/releases/latest/download/steampp
chmod +x steampp

# 低配服务器加 --low-spec
./steampp start --low-spec
```

### 方式二：安装脚本

```bash
sudo bash install.sh
# 装到 /opt/steampp，并注册 systemd 服务
sudo systemctl start steampp
sudo systemctl enable steampp
```

### 方式三：源码编译

```bash
cd SteamPP.CLI

# Windows 普通版
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o ../publish/win-x64

# Windows 服务器版
dotnet publish -c Release -r win-x64 -p:ServerBuild=true --self-contained true -p:PublishSingleFile=true -o ../publish/win-server-x64

# Linux
dotnet publish -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o ../publish/linux-x64
```

## 两个 Windows 版本

| | 普通版 | 服务器版 |
|---|---|---|
| 文件名 | `steampp.exe` | `steampp-server.exe` |
| 适用 | Win10/11 桌面，临时加速 | Windows Server，长期后台常驻 |
| 启动 | 双击 / `steampp start` | `service install` 注册为服务 |
| 配置 | `%APPDATA%\SteamPP\config.json` | `%ProgramData%\SteamPP\config.json` |
| 日志 | 直接打印在窗口 | `%ProgramData%\SteamPP\logs\service.log` |
| `service` 命令 | 不存在 | 支持 |
| 默认资源模式 | 普通 | 低配（`--low-spec`） |

两者从同一份源码编译，服务器版通过 `-p:ServerBuild=true` 生成，普通版不包含 Windows 服务相关代码和依赖。

### 服务器版内置的资源限制

| 限制 | 值 | 生效方式 |
|------|-----|---------|
| 托管堆硬上限 | 256 MB | runtimeconfig 的 `System.GC.HeapHardLimit`，超限抛 OOM 而不是把整机内存吃光 |
| HTTP 代理并发 | 50 | `max_connections`，超出的连接直接关闭 |
| SOCKS5 并发 | 50 | 同上（两个服务各自计数，合计最多 100） |
| 隧道空闲超时 | 120 秒 | `tunnel_idle_timeout_seconds`，HTTP 与 SOCKS5 都生效 |
| 日志体积 | 10 MB | 超限后转存 `service.log.1`，只保留一份历史 |
| 监听地址 | 127.0.0.1 | 不对外暴露端口 |

这些值都可在 `%ProgramData%\SteamPP\config.json` 里改，改完 `service stop` + `service start` 生效。

## Windows Server（服务模式）

Windows Server 没有桌面，用服务方式后台常驻（**管理员 PowerShell**）：

```powershell
.\steampp.exe service install      # 安装为服务：开机自启 + 低配模式
.\steampp.exe service start        # 启动
.\steampp.exe service status       # 查看状态
.\steampp.exe service stop         # 停止
.\steampp.exe service uninstall    # 卸载
```

| 项目 | 位置 / 说明 |
|------|------------|
| 配置文件 | `%ProgramData%\SteamPP\config.json`（首次安装自动生成） |
| 日志文件 | `%ProgramData%\SteamPP\logs\service.log`（超过 10MB 轮转） |
| 运行账户 | `LocalSystem` |
| 故障恢复 | 崩溃后 5s / 10s / 30s 自动重启，计数每天重置 |

服务模式下没有控制台输出，所有日志写入日志文件。想改端口或加速 IP，编辑 `config.json` 后执行 `service stop` + `service start`。

## 快速开始

```bash
# 1. 启动代理（前台运行，保持窗口不关）
./steampp start --low-spec

# 2. 另开终端，让工具走代理
./steampp setup all          # git / npm / apt / pip 一次配好

# 3. 正常使用
git clone https://github.com/dotnet/runtime.git
```

### SSH 方式克隆

SOCKS5 端口可直接给 SSH 用（需要 `nc`）：

```bash
# Ubuntu / Debian
sudo apt install netcat-openbsd

GIT_SSH_COMMAND="ssh -o 'ProxyCommand=nc -X 5 -x 127.0.0.1:1080 %h %p'" \
  git clone git@github.com:dotnet/runtime.git
```

## 命令

```bash
steampp start [选项]        # 启动代理
  --low-spec                #   低配模式
  --port <端口>             #   HTTP 代理端口
  --socks5-port <端口>      #   SOCKS5 端口
  --no-socks                #   不启动 SOCKS5
  --no-script               #   不加载用户脚本
steampp stop                # 停止代理
steampp status              # 查看运行状态

steampp accel list          # 查看内置加速 IP 池
steampp accel test <域名>   # 测试候选 IP 延迟，输出最优 IP

steampp setup <git|npm|apt|pip|all> [--remove]
                            # 配置 / 移除工具代理

steampp config show         # 查看当前配置
steampp config init         # 生成 config.json

steampp cert install        # 安装根证书到系统信任库
steampp cert show           # 查看根证书信息

steampp script list         # 列出已加载的用户脚本
steampp script add <路径>   # 添加用户脚本

steampp service install     # Windows：安装为服务（开机自启，默认低配模式）
steampp service start       # Windows：启动服务
steampp service stop        # Windows：停止服务
steampp service status      # Windows：查看服务状态
steampp service uninstall   # Windows：卸载服务
```

## 配置文件

`config.json`（可用 `config init` 生成）：

```json
{
  "listen_ip": "127.0.0.1",
  "http_proxy_port": 26501,
  "http_port": 26502,
  "https_port": 26503,
  "enable_doh": true,
  "domain_mappings": [
    { "domain": "github.com", "target_ip": "" }
  ],
  "enable_scripts": false,
  "log_level": "info",
  "allow_local_targets": false
}
```

`domain_mappings` 里 `target_ip` 留空则使用内置 IP 池；填了则强制走指定 IP。
`allow_local_targets` 默认为 `false`，代理会拒绝本机与链路本地目标（含云元数据地址）；确实需要通过代理访问本机服务时再打开。

## 低配模式做了什么

| 项目 | 普通模式 | `--low-spec` |
|------|---------|--------------|
| DoH 解析 | 开启 | 关闭 |
| 用户脚本 | 可选 | 强制关闭 |
| 隧道空闲超时 | 5 分钟 | 2 分钟 |
| 缓冲区 | 80 KB | 16 KB |
| 并发上限 | 不限 | 50 |
| 日志级别 | info | warn |

内存占用约从 50MB 降到 25MB。

配合 systemd 再限制一层：

```ini
[Service]
MemoryMax=50M
CPUQuota=30%
```

## 使用场景

- 国内云服务器访问 GitHub 慢、clone 超时
- CI/CD 流水线拉取依赖慢
- Docker 构建拉镜像慢
- 无图形界面的 VPS / 跳板机

## 与其他工具对比

| 工具 | 无 GUI 服务器 | 内存 | 部署 |
|------|--------------|------|------|
| **SteamPP CLI** | 支持 | ~25MB | scp 即用 |
| Watt Toolkit | 不支持（需 GUI） | ~200MB | 需图形环境 |
| dev-sidecar | 不支持（Electron） | ~300MB | 需 Node.js |
| FastGithub | 支持 | ~80MB | 需 .NET 运行时 |

## 合规说明

本工具仅用于加速访问**合法网站**（GitHub、npm、Docker Hub 等），不提供任何翻墙能力。默认监听 `127.0.0.1`，仅本机使用。

本项目为独立开发，与 Watt Toolkit（原 Steam++）及其开发方无任何关联。

## 技术栈

.NET 8 · Kestrel · YARP · BouncyCastle · System.CommandLine

## License

[MIT](LICENSE)。商业使用前请先阅读 [商用须知](docs/COMMERCIAL.md)（名称/商标、合规边界、免责范围）。
