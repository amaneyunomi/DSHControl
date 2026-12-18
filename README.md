# DSH 控制器（DshControl）

一个 Windows 托盘控制程序，用来启动、关闭、重启 DeepSeek Harness（DSH）Web 服务，并在窗口内实时显示 DSH 的运行日志。

- 仓库位置：`E:\project\dsh-control`
- 技术栈：C# / .NET 10（WinForms）
- 目标平台：Windows x64
  ![Demo](https://github.com/amaneyunomi/DSHControl/blob/main/image.png "Demo")

## 功能

- 窗口按钮：**开启 DSH**、**关闭 DSH**、**重启 DSH**、**打开页面**、**隐藏到托盘**、**退出并关闭 DSH**。
- 关闭窗口或点击“隐藏到托盘”后，程序留在系统托盘；双击托盘图标可恢复窗口，再次运行 exe 也会唤出已有窗口。
- 托盘图标右键菜单：
  - 开启 DSH
  - 关闭 DSH
  - 重启 DSH
  - 开机自启（同时自启本程序）—— 带勾选状态，点击切换
  - 退出控制程序并关闭 DSH
- 开机自启：勾选后写入当前用户的 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 启动项，无需管理员权限。登录 Windows 时控制程序以隐藏窗口启动并自动启动 DSH；取消勾选会删除该启动项。
- 隐藏控制台：程序直接通过 `node.exe` 运行 DSH 的 `lib\bin.js`，启动参数带 `CreateNoWindow`，不会弹出 DSH 终端窗口。DSH 的 stdout/stderr 重定向到控制窗口的“运行日志”区域。
- 进程清理：DSH 子进程加入 Windows Job Object。关闭、重启或退出控制程序时终止整个 DSH 进程树；控制程序异常退出时 Job 句柄关闭也会清理 DSH。
- 打开页面：从 DSH 输出捕获带 token 的 Web 地址并用默认浏览器打开。默认参数含 `--no-open`，自动启动时不会抢浏览器窗口。
- 外部实例：若配置的地址上已存在非本程序启动的 DSH，状态显示“运行中（外部）”，既不重复启动也不强杀。先用原方式关闭后，再在本程序中开启。
- 日志文件：同时写入 `%LOCALAPPDATA%\DshControl\logs\dsh-control-YYYYMMDD.log`；启动失败详情写入 exe 同目录的 `dsh-control-crash.log`。

## 运行

构建产物不随仓库提交，需要本机已构建好的发布目录（见“从源码构建”）：

- **推荐版本**：双击 `publish\DshControl.exe`（单文件，需要本机安装 .NET 10 Desktop Runtime）。
- **免运行时版本**：解压 `DshControl-standalone-win-x64.zip`，或使用 `publish-standalone\DshControl.exe`。整个 `publish-standalone` 文件夹需一起复制，不能只复制 exe。
- 配置文件 `dsh-control.json` 必须与 exe 放在同一目录。当前机器的工作目录为 `D:\doc\deepseek-harness\default-workspace`，默认地址 `http://127.0.0.1:3080`。
- 若同目录没有 `dsh-control.json`，程序会自动生成默认配置（工作目录为用户主目录）。

## 配置文件

`dsh-control.json` 示例：

```json
{
  "WorkingDirectory": "D:\\doc\\deepseek-harness\\default-workspace",
  "DshArgs": [
    "web",
    "--no-open"
  ],
  "DshUrl": "http://127.0.0.1:3080",
  "NodePath": "",
  "DshScriptPath": "",
  "DshHome": ""
}
```

| 字段 | 说明 |
|---|---|
| `WorkingDirectory` | 启动 DSH 时的工作目录，也是新会话的默认工作区。 |
| `DshArgs` | 传给 DSH 的参数，默认 `web --no-open`。改端口时（如加 `--port 3081`）需同步修改 `DshUrl`。 |
| `DshUrl` | DSH Web 的基础地址，用于就绪检测、外部实例检测和打开页面时的回退地址。 |
| `NodePath` | 可选。指定 `node.exe` 完整路径；留空自动从 PATH 或 npm 前缀查找。 |
| `DshScriptPath` | 可选。指定 DSH 的 `lib\bin.js`、`dsh.cmd`、`dsh.exe` 或 `dsh.ps1`；留空自动从 PATH 和 npm 全局目录查找。 |
| `DshHome` | 可选。指定 DSH 的 `DSH_HOME`；留空使用正常的用户 DSH 配置目录。 |

本机 DSH 的自动解析结果：

```text
C:\Program Files\nodejs\node.exe
C:\Users\kawai\AppData\Roaming\npm\node_modules\@deepseek-ai\dsh\lib\bin.js
```

## 从源码构建

需要 .NET 10 SDK。在项目根目录运行：

```powershell
.\tools\build.ps1
```

脚本会先运行冒烟测试，再生成 `publish\`（单文件，依赖本机 .NET 10 Desktop Runtime）和 `publish-standalone\`（自包含文件夹）。测试使用 3199 端口和隔离的 `DSH_HOME`，不会启动或关闭 3080 上正在运行的 DSH。

只重新构建、不跑测试：

```powershell
.\tools\build.ps1 -SkipTests
```

## 项目结构

```text
dsh-control/
  src/DshControl/            WinForms 源代码、app.ico、默认配置
  tests/DshControl.Smoke/    冒烟测试（启动/就绪/重启/停止/外部检测/托盘菜单）
  tools/build.ps1            构建脚本
  tools/make_icon.py         图标生成脚本
  publish/                   单文件发布版（构建产物，不提交）
  publish-standalone/        自包含发布版（构建产物，不提交）
  DshControl-standalone-win-x64.zip
                             自包含发布版压缩包（构建产物，不提交）
```

## 仓库说明

- 仅 `src/`、`tests/`、`tools/`、`README.md` 和 `.gitignore` 纳入版本控制。
- `bin/`、`obj/`、`publish/`、`publish-standalone/`、`*.zip`、测试目录和日志文件均被 `.gitignore` 忽略。
