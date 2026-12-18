# SteamPP CLI

**English** | [简体中文](../README.md)

A lightweight developer accelerator built for **headless servers** — fixes slow access to GitHub / Docker Hub / npm from mainland China.

Single binary, no runtime required, ~25MB RAM. Runs fine on a 2 vCPU / 2GB VPS.

```bash
scp steampp server:/tmp/ && ssh server /tmp/steampp start
```

## Why this exists

Most cloud VPS in mainland China (Alibaba Cloud, Tencent Cloud, student plans) are 2 vCPU / 2GB with no desktop environment:

- Watt Toolkit requires a GUI — can't install
- dev-sidecar is Electron-based — too heavy for 2GB
- FastGithub still needs the .NET runtime installed
- Editing `/etc/hosts` by hand means re-hunting IPs every time one dies

This project fills that gap: **one binary, scp it up, it works.**

## Features

| Feature | Details |
|---------|---------|
| Single-file deploy | Self-contained .NET 8 publish, no runtime on target |
| Three protocols | HTTP proxy + SOCKS5 + reverse proxy |
| Built-in IP pool | 25 common domains, works out of the box |
| Automatic failover | Unreachable IPs are blacklisted for 2 minutes, next one is used |
| Low-spec mode | `--low-spec` disables DoH/scripts, shrinks buffers, caps concurrency |
| One-command setup | `setup all` configures git / npm / apt / pip |
| Safe by default | Binds to `127.0.0.1`, nothing exposed to the network |

## Ports

| Port | Purpose |
|------|---------|
| `26501` | HTTP proxy (git / npm / pip / apt / browsers) |
| `26502` | HTTP reverse proxy |
| `26503` | HTTPS reverse proxy |
| `1080` | SOCKS5 (SSH / git over SSH) |

## Installation

### Option 1: run the binary (recommended)

```bash
wget https://github.com/<your-name>/<repo>/releases/latest/download/steampp
chmod +x steampp

# add --low-spec on small VPS
./steampp start --low-spec
```

### Option 2: install script

```bash
sudo bash install.sh
# installs to /opt/steampp and registers a systemd service
sudo systemctl start steampp
sudo systemctl enable steampp
```

### Option 3: build from source

```bash
cd SteamPP.CLI

# Windows, standard edition
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o ../publish/win-x64

# Windows, server edition
dotnet publish -c Release -r win-x64 -p:ServerBuild=true --self-contained true -p:PublishSingleFile=true -o ../publish/win-server-x64

# Linux
dotnet publish -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o ../publish/linux-x64
```

## Two Windows editions

| | Standard | Server |
|---|---|---|
| Binary | `steampp.exe` | `steampp-server.exe` |
| For | Win10/11 desktop, ad-hoc use | Windows Server, always-on background |
| Launch | double-click / `steampp start` | `service install` registers a service |
| Config | `%APPDATA%\SteamPP\config.json` | `%ProgramData%\SteamPP\config.json` |
| Logs | printed to the console | `%ProgramData%\SteamPP\logs\service.log` |
| `service` command | absent | available |
| Default memory mode | normal | low-spec (`--low-spec`) |

Both come from the same source tree. The server edition is built with `-p:ServerBuild=true`; the standard edition contains no Windows service code or dependency.

### Built-in resource limits (server edition)

| Limit | Value | How |
|-------|-------|-----|
| Managed heap hard limit | 256 MB | `System.GC.HeapHardLimit` in runtimeconfig; OOMs instead of eating the whole box |
| HTTP proxy concurrency | 50 | `max_connections`; excess connections are closed |
| SOCKS5 concurrency | 50 | same (counted per service, up to 100 total) |
| Tunnel idle timeout | 120 s | `tunnel_idle_timeout_seconds`, applies to HTTP and SOCKS5 |
| Log size | 10 MB | rotates to `service.log.1`, single generation kept |
| Listen address | 127.0.0.1 | no ports exposed to the network |

All of these are editable in `%ProgramData%\SteamPP\config.json`; run `service stop` then `service start` to apply.

## Windows Server (service mode)

Windows Server has no desktop. Run it as a background service (**elevated PowerShell**):

```powershell
.\steampp.exe service install      # install: auto-start on boot + low-spec mode
.\steampp.exe service start        # start
.\steampp.exe service status       # status
.\steampp.exe service stop         # stop
.\steampp.exe service uninstall    # remove
```

| Item | Location / notes |
|------|------------------|
| Config | `%ProgramData%\SteamPP\config.json` (created on first install) |
| Log | `%ProgramData%\SteamPP\logs\service.log` (rotates at 10 MB) |
| Account | `LocalSystem` |
| Recovery | Restart on crash after 5s / 10s / 30s, counter resets daily |

A service has no console, so all output goes to the log file. After editing `config.json`, run `service stop` then `service start`.

## Quick start

```bash
# 1. start the proxy (foreground, keep the window open)
./steampp start --low-spec

# 2. in another terminal, point your tools at it
./steampp setup all          # configures git / npm / apt / pip at once

# 3. use as usual
git clone https://github.com/dotnet/runtime.git
```

### Cloning over SSH

The SOCKS5 port works with SSH (requires `nc`):

```bash
# Ubuntu / Debian
sudo apt install netcat-openbsd

GIT_SSH_COMMAND="ssh -o 'ProxyCommand=nc -X 5 -x 127.0.0.1:1080 %h %p'" \
  git clone git@github.com:dotnet/runtime.git
```

## Commands

```bash
steampp start [options]     # start the proxy
  --low-spec                #   low-memory mode
  --port <port>             #   HTTP proxy port
  --socks5-port <port>      #   SOCKS5 port
  --no-socks                #   don't start SOCKS5
  --no-script               #   don't load user scripts
steampp stop                # stop the proxy
steampp status              # show running status

steampp accel list          # list the built-in acceleration IP pool
steampp accel test <domain> # latency-test candidate IPs, prints the best one

steampp setup <git|npm|apt|pip|all> [--remove]
                            # configure / remove proxy settings for tools

steampp config show         # print current config
steampp config init         # generate config.json

steampp cert install        # install the root CA into the system trust store
steampp cert show           # print root CA details

steampp script list         # list loaded user scripts
steampp script add <path>   # add a user script

steampp service install     # Windows: install as a service (auto-start, low-spec)
steampp service start       # Windows: start the service
steampp service stop        # Windows: stop the service
steampp service status      # Windows: service status
steampp service uninstall   # Windows: remove the service
```

## Configuration

`config.json` (generate with `config init`):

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

Leave `target_ip` empty in `domain_mappings` to use the built-in pool; set it to force a specific IP.
`allow_local_targets` defaults to `false`: the proxy refuses loopback and link-local targets (including cloud metadata endpoints). Enable it only if you really need to reach local services through the proxy.

## What low-spec mode changes

| Item | Normal | `--low-spec` |
|------|--------|--------------|
| DoH resolution | on | off |
| User scripts | optional | forced off |
| Tunnel idle timeout | 5 min | 2 min |
| Buffer size | 80 KB | 16 KB |
| Concurrency cap | unlimited | 50 |
| Log level | info | warn |

Memory drops from roughly 50MB to 25MB.

Combine with a systemd cap for a hard limit:

```ini
[Service]
MemoryMax=50M
CPUQuota=30%
```

## Use cases

- Slow GitHub access / clone timeouts on mainland cloud servers
- Slow dependency fetches in CI/CD pipelines
- Slow image pulls during Docker builds
- VPS or jump hosts with no desktop environment

## Comparison

| Tool | Headless server | Memory | Deploy |
|------|-----------------|--------|--------|
| **SteamPP CLI** | Yes | ~25MB | scp and run |
| Watt Toolkit | No (needs GUI) | ~200MB | needs desktop |
| dev-sidecar | No (Electron) | ~300MB | needs Node.js |
| FastGithub | Yes | ~80MB | needs .NET runtime |

## Compliance

This tool only accelerates access to **legitimate websites** (GitHub, npm, Docker Hub, etc.) and provides no censorship-circumvention capability. It binds to `127.0.0.1` by default, so it is local-only.

This is an independent project with no affiliation to Watt Toolkit (formerly Steam++) or its developers.

## Tech stack

.NET 8 · Kestrel · YARP · BouncyCastle · System.CommandLine

## License

[MIT](../LICENSE). For commercial deployment, read the [Commercial Use Notice](COMMERCIAL.en.md) first (trademark, compliance boundaries, disclaimer).
