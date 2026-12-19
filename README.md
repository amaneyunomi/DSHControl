# DSH 控制器（DshControl）

一个 Windows 托盘控制程序，用来启动、关闭、重启 DeepSeek Harness（DSH）Web 服务，并在窗口内实时显示 DSH 的运行日志。

- 技术栈：C# / .NET 10（WinForms）
- 目标平台：Windows x64
  ![Demo](https://github.com/amaneyunomi/DSHControl/blob/main/image.png "Demo")

## 功能

- 窗口按钮：**开启 DSH**、**关闭 DSH**、**重启 DSH**、**打开页面**、**隐藏到托盘**、**退出并关闭 DSH**。
- 一键部署：**一键部署 DSH…** 自动准备 Node.js、最新版 `@deepseek-ai/dsh` 和 `pnpm` 到本机托管运行时，可选同时安装 DSH 插件市场 `dshmarket`。
- 插件市场：**安装插件市场…** 单独把 `dshmarket` 安装到当前 profile，安装后可在 DSH 的“插件 → 插件市场”中浏览和安装插件。
- 配置迁移：**导出配置…** / **导入配置…**，把当前 profile 配置、已安装插件和控制器配置打包为一个 `.zip` 配置包，在另一台机器上还原；也可导入旧版手工导出的配置包。
- 关闭窗口或点击“隐藏到托盘”后，程序留在系统托盘；双击托盘图标可恢复窗口，再次运行 exe 也会唤出已有窗口。
- 托盘图标右键菜单：
  - 开启 DSH
  - 关闭 DSH
  - 重启 DSH
  - 开机自启（同时自启本程序）—— 带勾选状态，点击切换
  - 导出配置…
  - 导入配置…
  - 一键部署 DSH…
  - 安装插件市场…
  - 退出控制程序并关闭 DSH
- 开机自启：勾选后写入当前用户的 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 启动项，无需管理员权限。登录 Windows 时控制程序以隐藏窗口启动并自动启动 DSH；取消勾选会删除该启动项。
- 隐藏控制台：程序直接通过 `node.exe` 运行 DSH 的 `lib\bin.js`，启动参数带 `CreateNoWindow`，不会弹出 DSH 终端窗口。DSH 的 stdout/stderr 重定向到控制窗口的“运行日志”区域。
- 进程清理：DSH 子进程加入 Windows Job Object。关闭、重启或退出控制程序时终止整个 DSH 进程树；控制程序异常退出时 Job 句柄关闭也会清理 DSH。
- 打开页面：从 DSH 输出捕获带 token 的 Web 地址并用默认浏览器打开。默认参数含 `--no-open`，自动启动时不会抢浏览器窗口。
- 外部实例：若配置的地址上已存在非本程序启动的 DSH，状态显示“运行中（外部）”，既不重复启动也不强杀。先用原方式关闭后，再在本程序中开启。
- 日志文件：同时写入 `%LOCALAPPDATA%\DshControl\logs\dsh-control-YYYYMMDD.log`；启动失败详情写入 exe 同目录的 `dsh-control-crash.log`。

## 配置导出与导入

### 导出

点击窗口中的“导出配置…”或托盘菜单中的同名项，选择保存位置和选项：

- **包含已安装插件文件（node_modules）**：默认勾选。不勾选时配置包很小，但新机器需要自行重新安装插件。profile 中没有 `node_modules` 时会自动跳过并记录警告。
- **包含控制器配置（dsh-control.json）**：默认勾选。包含当前工作目录、`DshArgs`、`DshUrl`、`NodePath`、`DshScriptPath`、`DshHome`；导入后会替换目标机器上的同名配置。

配置包内容：

```text
manifest.json                        格式版本、导出时间、DSH 版本、profile、插件清单
README.txt                           恢复说明
dsh-control.json                     控制器配置（可选）
profile/<profile>/                   该 profile 的 package.json、cordis.yml、cordis.patch.yml、pnpm 配置与锁文件
profile/<profile>/node_modules/      已安装插件文件（可选）
home/settings.yaml                   全局设置
plugin-configs/                      插件配置文件（dsh-pet、our-free-model、dsh-windows-mcp、
                                     storages/ssh_ops_settings.json、storages/workspace.json、
                                     storages/cua_permissions_*.json、dsh-ssh-workspace/ 等）
```

**不包含**：会话记录（`sessions\`）、附件（`attachments\`）、缓存、日志、`dsh-video-skin.theme.json` 等运行时状态，以及密钥文件（`.env`、`.credentials.yaml`、`openai-gateway\api-key`）。迁移到新机器后需要重新填写密钥。导出使用临时文件写入，完成后原子替换目标文件；导出失败不会留下半成品配置包（`.tmp-*` 临时文件会自动删除）。

### 导入

1. 点击“导入配置…”，选择 `.zip` 配置包。程序先校验压缩包并显示预览：profile、目标 `DSH_HOME`、文件数、是否包含插件文件和控制器配置；发现旧格式配置包（profile 文件位于压缩包根目录）时按兼容模式导入。
2. 确认后，如果 DSH 正在由本程序运行，会先停止它；若 DSH 正由外部进程运行，程序不会强行接管或终止它，请先手动关闭。
3. 导入前自动把当前配置备份到 `%LOCALAPPDATA%\DshControl\backups\pre-import-yyyyMMdd-HHmmss.zip`（包含当前 profile 配置、全局设置、插件配置和控制器配置）。
4. 程序先把配置包解压到 `DSH_HOME\.dshcontrol-import-<guid>\` 暂存目录，校验通过后再应用到正式目录：
   - profile 配置文件覆盖到 `DSH_HOME\profiles\<profile>\`；
   - 配置包含 `node_modules` 时整体替换目标 `node_modules`（旧的会移走后清理，失败时回滚）；
   - 配置包不含 `node_modules` 时保留目标机器上已安装的插件目录，只更新配置文件；
   - 写入 `settings.yaml` 和 `plugin-configs` 下的插件配置；
   - 最后应用 `dsh-control.json`（若配置包包含）。
5. 导入完成后，如果 DSH 是被本次导入停止的，会询问是否立即启动。

路径处理：拒绝绝对路径、`..`、`:` 等不安全条目；解压后体积上限 8 GB、条目数上限 250,000。旧版手工导出的“仅配置”包（`profile\<profile>\...`）和“完整 profile”包（根目录 `<profile>\package.json`、`<profile>\node_modules\...`）均可导入。

目标 `DSH_HOME` 的解析顺序：控制器配置中的非空 `DshHome` → 环境变量 `DSH_HOME` → `%USERPROFILE%\.dsh`。profile 名称取自 `DshArgs` 中的 `--profile <name>` / `--profile=<name>`，否则取第一个位置参数（通常为 `web`）。

## 一键部署 DSH 与插件市场

点击窗口中的“一键部署 DSH…”或托盘菜单中的同名项，在弹出的对话框中确认 profile、运行时目录和“同时安装 DSH 插件市场（dshmarket）”选项（默认勾选），然后开始部署。部署过程会：

1. 从 npm registry 读取 `@deepseek-ai/dsh` 最新版本及其 `engines.node` 要求。
2. 查找可用的 Node.js：优先复用托管运行时 `%LOCALAPPDATA%\DshControl\runtime\node\<版本>\node.exe`，其次使用配置的 `NodePath` 或 PATH 中满足版本要求的 Node.js；都没有时自动从 Node.js 官方源下载 Windows x64 压缩包并解压。官方源不可用时会依次尝试 npmmirror、中科大和清华镜像，也可通过环境变量 `DSH_CONTROL_NODE_MIRROR` 指定镜像根地址（如 `https://npmmirror.com/mirrors/node`）。
3. 用 `npm install --prefix` 把最新版 DSH 安装到 `%LOCALAPPDATA%\DshControl\runtime\dsh`，已安装相同版本时跳过。
4. 查找 pnpm：优先复用托管运行时 `runtime\tools` 中的 pnpm，其次使用 PATH 中已有的 pnpm，都没有时通过 npm 安装到 `runtime\tools`。
5. 若勾选了插件市场，使用托管 DSH 执行 `dsh plugin --profile <profile> add dshmarket`，把插件市场安装到当前 profile。
6. 部署完成后把控制器配置的 `NodePath` 和 `DshScriptPath` 指向托管运行时并保存，随后询问是否立即启动 DSH。

部署前如果 DSH 正在由本程序运行会先停止它；若 DSH 由外部进程运行，程序不会强杀，会提示先手动关闭。安装日志实时显示在主窗口的运行日志中。

“安装插件市场…”使用相同的 DSH/pnpm 查找逻辑，只执行第 5 步并把 `dshmarket` 安装到当前 profile。运行目录可通过环境变量 `DSH_CONTROL_RUNTIME_ROOT` 覆盖；测试时设置 `DSH_CONTROL_DEPLOY_TEST=1` 会额外执行真实部署与插件市场安装测试。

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
  tests/DshControl.Smoke/    冒烟测试（启动/就绪/重启/停止/外部检测/配置导出导入/托盘菜单）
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
