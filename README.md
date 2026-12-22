# cdesk

这是一个利用 Windows 的 **RDP 子会话（Child Session，终端服务子会话）** 机制，实现“桌面双开”的程序。

相较于同类型的工具，该程序更注重于**无痕、串流、轻量**。

1. 不注册（不装系统服务、不写快捷方式），无托盘图标、无声音泄露；
2. 适配了 Sunshine 和 RustDesk，可在保持静音的同时不影响游戏，且远程会话可自由选择；
3. 操作仅通过命令行，除会话本身的占用外，只有一个守护进程。

其灵感来源于 [BetterGI](https://github.com/babalae/better-genshin-impact) 中的桌面分身功能。
事实上，本程序的开发也大量借鉴了它，以及 [Annex](https://github.com/mattxslv/annex) 的源代码，在这里表示感谢。

---

cdesk 把 Windows 原生 RDP 子会话（Child Session）做成了一个**无窗口、无托盘、纯命令控制**的后台桌面：
主会话里不留任何可见窗口，子会话里跑一套独立桌面，再用 Sunshine（Moonlight）把它串流出去。

## 包内容

| 路径 | 说明 |
|---|---|
| `cdesk.exe` | 主程序（命令行） |
| `Sunshine\` | 便携版 Sunshine（已解压，离线可用；由 cdesk 单独管理配置/端口） |
| `scripts\` | `install-sunshine.ps1`、`repair-rdp-listener.ps1`、`restore-termsrv.ps1`、`build.ps1` |
| `docs\` | `使用说明.md`（先看这个）、`项目说明.md`、`开发日志.md`、`验证记录.md` |

## 系统要求

- Windows 10 1809 及以上 / Windows 11（依赖 `WTSEnableChildSessions`，Win10 1803+ 才有）
- 需要管理员权限（命令会自动请求提权；也可先开管理员终端）
- 跨账户子会话（控制台 A、分身 B）：**Windows 11 可以，Windows 10 会被系统拒绝**

## 快速开始

把整个文件夹放到一个固定位置（例如 `D:\childdesk\`），然后在终端里：

```powershell
# 1) 一次性准备：启用子会话、检查服务/监听器、写默认配置、登记助手、放行防火墙
.\cdesk.exe install

#    （跨账户）还要指定分身账户，首次会提示输入它的 Windows 密码：
#    .\cdesk.exe install --user wu2

# 2) 建立桌面分身（默认 2560x1440）
.\cdesk.exe up
#    .\cdesk.exe up --user wu2 --password <密码>

# 3) 启动串流（默认 -0 模式，不需要登录网页端）
.\cdesk.exe sun start

# 4) 在 Moonlight 里添加主机（用本机局域网 IP，端口默认 47989），
#    它给出 4 位 PIN 后，在这里执行：
.\cdesk.exe sun pin 1234

# 5) 用完注销（子会话里的程序一起关闭）
.\cdesk.exe down
```

可选：开机/睡眠唤醒后自动恢复（不跑这条就只是手动使用）：

```powershell
.\cdesk.exe autostart on      # 登录后 / 唤醒后自动 up + 起串流（静默，无命令行窗口）
.\cdesk.exe autostart off     # 取消
```

## 声音

默认 `audio.mode = stream`：**主会话听不到子会话声音，Moonlight / RustDesk 远程有声音**
（Sunshine 在子会话里抓 Remote Audio，主会话只静音守护进程自己那一路）。

```powershell
cdesk audio            # 看当前档位
cdesk audio mute       # BGI 方法：不重定向，串流也没有声音
cdesk audio stream     # 默认
cdesk audio off        # 不静音：主会话也能听到
```
切换后需要 `cdesk stop` 再 `cdesk up`（档位在守护进程启动时读取）。

## 其它常用命令

```powershell
cdesk status            # 守护进程 / 子会话 / 助手 / 串流 / 网页端地址（会自动提权）
cdesk web               # 打印网页端地址（本机 + 局域网）
cdesk sun restart       # 重起 Sunshine（配对卡住时用）
cdesk sun unpair        # 清空本机已配对客户端（换 Moonlight 客户端时用）
cdesk audio <档位>      # 声音档位
cdesk rd start|stop     # 在子会话里起一份 RustDesk（需要本机已装 RustDesk 1.5.5+）
cdesk help              # 全部命令
```

## 文档

- **`docs\使用说明.md`** —— 最完整的使用与排障说明（建议先看这个）
- `docs\项目说明.md` —— 架构、命令表、配置表、接手方式
- `docs\开发日志.md` —— 开发过程、踩坑与结论（含 409 / 重复证书等实录）
- `docs\验证记录.md` —— 各机器上的实测记录

---

## 从源码构建

仓库里只有源码与文档，分发包（含便携版 Sunshine）在 [Releases](https://github.com/Wulanyan-gh/childdesk/releases) 下载。

```
src\          C# 源码（.NET Framework 4.x，直接用系统自带 csc.exe 编译，无需 VS）
scripts\      build.ps1（编译/部署）、install-sunshine.ps1（装便携 Sunshine）等
docs\         完整文档：使用说明 / 项目说明 / 开发日志 / 验证记录
```

```powershell
# 编译到 dist\cdesk.exe
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1

# 部署到实例目录（如 D:\childdesk）
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 -Deploy D:\childdesk
```

## 许可

本项目以 **GPL-3.0** 许可发布（见 LICENSE）。
灵感来源 [BetterGI](https://github.com/babalae/better-genshin-impact)（GPL-3.0），
部分实现思路与代码参考 [Annex](https://github.com/mattxslv/annex)（MIT）。

---
版本：**cdesk v1.0**（`cdesk version` 可确认）
