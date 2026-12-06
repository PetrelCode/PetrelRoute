<p align="center">
  <img src="docs/images/logo.png" width="88" alt="PetrelRoute" />
</p>

<h1 align="center">PetrelRoute</h1>

<p align="center">把指定域名 / 网段的流量，钉到你指定的那块网卡上。</p>

<p align="center">
  <img alt="platform" src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0a7cf5?logo=windows&logoColor=white" />
  <img alt=".net" src="https://img.shields.io/badge/.NET-8.0-512bd4?logo=dotnet&logoColor=white" />
  <img alt="version" src="https://img.shields.io/badge/version-0.1.0-f2ad4a" />
  <img alt="license" src="https://img.shields.io/badge/license-MIT-3fb950" />
</p>

---

## 它解决什么问题

一台机器同时插着内网和公网两块网卡时，系统只会走默认路由——要么内网通、外网不通，要么反过来。

PetrelRoute 不改网关、不动全局默认路由，只做一件事：**为特定目标单独铺一条更精确的路**。

- 访问 `gitlab.corp.example` 走公司内网卡，其他流量照常走 WiFi；
- 访问 `10.0.0.0/8` 走 VPN 网卡，`example.org` 走另一条线路；
- 只要目标 IP 匹配，Windows 的最长前缀匹配就会自动选中你指定的网卡。

因为域名对应的 IP 会变，PetrelRoute 内置了一个 DNS 代理：按规则用**目标网卡自己的 DNS** 解析，拿到 A/AAAA 地址后立刻写成 `/32`、`/128` 路由。

## 核心能力

| 能力 | 说明 |
|---|---|
| **域名分流** | 支持精确域名与通配符 `*.example.com`，通配符可额外指定具体子域（如 `gitlab.example.com`），不必为每个子域单开规则 |
| **网段分流** | 直接填 `10.0.0.0/8`、`30.0.16.3` 这类 IPv4 目标，写入静态路由 |
| **双栈解析** | 同时查询 A 与 AAAA，IPv4 写 `/32`、IPv6 写 `/128`，v6 自动使用网卡自己的 v6 默认网关 |
| **本地 DNS 代理** | 监听 `127.0.0.1:53`（UDP + TCP），命中规则时用目标网卡的 DNS 并以该网卡源地址发出，保证解析结果与线路一致 |
| **一键接管系统 DNS** | 把各网卡 IPv4 DNS 指向 `127.0.0.1`，未预解析的域名也能命中规则；服务停止时自动还原 |
| **解析缓存持久化** | 未过期的解析结果写入 `dnscache.json`，重启后直接复用，不必等下一次访问触发 |
| **不写默认路由** | 只添加/撤销自己创建的路由条目，停止服务时全部回收，避免留下指向死网关的黑洞 |
| **常驻服务 + 托盘** | Windows 服务开机自启、无窗口运行；托盘客户端提供 WebView2 界面，缺失运行时自动回退默认浏览器 |

## 界面

<p align="center">
  <img src="docs/images/overview.png" width="880" alt="概览" />
</p>

<p align="center"><sub><b>概览</b> —— 网卡状态、规则与路由统计，一眼看出哪块网卡带默认网关</sub></p>

<p align="center">
  <img src="docs/images/rules.png" width="880" alt="规则" />
</p>

<p align="center"><sub><b>规则</b> —— 目标 + 出口网卡 + Metric，域名规则可追加子域</sub></p>

<p align="center">
  <img src="docs/images/dns.png" width="880" alt="域名解析" />
</p>

<p align="center"><sub><b>域名解析</b> —— DNS 代理状态、查询命中统计、缓存条目与系统 DNS 接管开关</sub></p>

## 工作流程

```
             ┌──────────────── 可选：接管系统 DNS ────────────────┐
             │                                                  │
  浏览器 ──► 系统 DNS ──► PetrelRoute DNS 代理 (127.0.0.1:53)    │
                              │                                   │
                              │ 命中域名规则？                     │
                              ├─ 是 ─► 用规则指定网卡的 DNS 解析    │
                              │        并以该网卡源地址发出         │
                              └─ 否 ─► 按默认上游解析              │
                              │                                   │
                              ▼                                   │
                     拿到 A / AAAA 地址 ──► 写入 /32 与 /128 路由 ──┘
                              │
                              ▼
              系统按「最长前缀匹配」把流量交给指定网卡
```

## 快速开始

1. 运行 `PetrelRoute-Setup-0.1.0.exe` 安装，向导会注册并启动 Windows 服务（需要管理员权限）。
2. 双击桌面或开始菜单的 **PetrelRoute**，托盘图标打开控制台。
3. 在「路由规则」里填目标：域名（`*.example.com`）或网段（`10.0.0.0/8`），选出口网卡，点「添加」。
4. 回到「概览」点 **应用规则**，规则命中后会立刻写入路由。
5. 如果你的应用会自行解析 DNS（而不是走系统 DNS），在「域名解析」里打开 **接管系统 DNS**，未预解析的域名也会生效。

> 域名规则依赖解析结果，所以第一次访问前可以先点「立即解析」，或把常用子域填进规则的「额外子域」。

## 规则字段

| 字段 | 说明 |
|---|---|
| **目标** | `10.0.0.0/8`、`30.0.16.3`、`gitlab.example.com`、`*.example.com` |
| **出口网卡** | 用网卡 GUID 记录，插拔后只要 GUID 不变仍然有效；网卡消失时规则会被跳过并给出提示 |
| **Metric** | 写入路由的接口跃点数，默认 `1`；多条规则命中同一地址时，Metric 小者优先 |
| **备注** | 仅用于列表展示 |
| **额外子域** | 只有通配符规则才显示，逗号或分号分隔，例如 `gitlab.a.com, jira.a.com` |

## 命令行

单 exe 同时是服务、客户端和 CLI：

| 命令 | 作用 |
|---|---|
| `PetrelRoute.exe install` | 注册服务并设为自动启动 |
| `PetrelRoute.exe uninstall` | 停止并删除服务（会先撤销所有托管路由） |
| `PetrelRoute.exe status` | 打印服务状态与基本信息 |
| `PetrelRoute.exe cleanup` | 清理上次异常退出遗留的托管路由 |
| `PetrelRoute.exe selftest` | 自检：路由表读写、IPv4/IPv6 双栈探测 |
| `PetrelRoute.exe server` | 前台运行服务主体（调试用） |

Web 控制台默认地址：`http://127.0.0.1:5175`，也可以直接用浏览器打开。

## 构建

需要 .NET 8 SDK；打包安装程序还需要 [Inno Setup 6](https://jrsoftware.org/isinfo.php)。

```powershell
# 直接发布
dotnet publish src\PetrelRoute -c Release -r win-x64 --self-contained false -o dist

# 一键出安装包（发布 + 图标 + Inno 编译）
.\tools\Build-Installer.ps1 -Version 0.1.0
```

产物在 `release\PetrelRoute-Setup-<版本>.exe`。图标由 `tools\Make-Icon.ps1` 绘制生成（程序图标、安装向导小图与大图同源）。

## 项目结构

```
src/PetrelRoute
├─ Program.cs                 三模式入口：服务 / CLI / 托盘客户端
├─ Client/                    WinForms 托盘、WebView2 窗口、自启动
├─ Interop/IpForward.cs       GetIpForwardTable2 / CreateIpForwardEntry2 封装
├─ Models/                    规则与网卡模型
├─ Services
│  ├─ RouteEngine.cs          规则 → 路由的比对、增删与清理
│  ├─ NetworkInfoService.cs   网卡、网关、DNS、IPv6 探测
│  ├─ RuleStore.cs            规则持久化
│  └─ Dns
│     ├─ DnsProxyService.cs   本地 DNS 代理（UDP/TCP）
│     ├─ DomainResolver.cs    按规则解析域名
│     ├─ DnsTakeoverService.cs 系统 DNS 接管与还原
│     ├─ DomainCache.cs       解析缓存与落盘
│     └─ DnsPacket.cs         最小 DNS 报文编解码
└─ wwwroot/                   内置 Web 控制台（原生 JS）
```

## 数据文件

全部位于 `C:\ProgramData\PetrelRoute`：

| 文件 | 内容 |
|---|---|
| `rules.json` | 规则列表 |
| `state.json` | 本工具写入的路由，用于异常后回收 |
| `dnscache.json` | 未过期的解析结果 |
| `dns-backup.json` | 接管前的原 DNS 配置（还原后删除） |
| `logs\petrelroute-yyyyMMdd.log` | 运行日志 |

卸载程序会**一并删除**这个数据目录（含 `%LOCALAPPDATA%\PetrelRoute` 下的客户端日志与 WebView2 缓存），规则、缓存、日志不会残留。如果需要保留规则，卸载前把 `rules.json` 备份出来即可；覆盖安装/升级则不会动这些数据。

## 已知限制

- **需要管理员权限**：写入路由表、修改网卡 DNS 都要求提权。
- **IP 规则只支持 IPv4**：`10.0.0.0/8` 这类目标目前只接受 IPv4 网段；IPv6 由域名解析自动产生 `/128` 路由。
- **DNS 接管只影响 IPv4 解析**：接管会把各网卡 IPv4 DNS 改为 `127.0.0.1`，IPv6 DNS 保持不变。
- **已缓存的解析结果不会立刻改变**：系统或浏览器里已有的 DNS 缓存需要等 TTL 过期，或先手动「立即解析」。
- **不做进程级分流**：路由基于目标地址，同一目标地址的所有程序走同一条线路。

## License

[MIT](LICENSE) © 2026 PetrelCode
