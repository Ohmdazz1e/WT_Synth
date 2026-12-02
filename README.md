# WtSynth — War Thunder Offline Multi-Version Synthesizer & Verifier / 战争雷霆离线版多版本合成与完整性校验工具

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

**English Overview:**
WtSynth is an open-source .NET 8 (WPF GUI + CLI) utility for managing, deduplicating, upgrading, and verifying local War Thunder Offline (WOP) installations on Windows. It uses a **Multi-Source Donor Pool + Content-Addressed Archive (`.wtpack`) + Declarative SHA-256 Recipe** architecture to reuse existing local game files via NTFS hardlinks (zero extra disk usage), build and apply bidirectional differential upgrade/downgrade patches (with multi-volume FAT32 splitting, selective diff file retention, and save inheritance/backup), and run fast or full byte-level SHA-256 integrity checks.

> **Disclaimer:** WtSynth does **not** contain or distribute any copyrighted game client assets. It operates strictly on local user-provided files.

---

采用 .NET 8、**多源素材池（Donor Pool）+ 内容寻址对象仓（CAS `.wtpack`）+ 声明式 SHA-256 配方（Recipe）** 架构，支持从任意 N 个战雷在线版目录合成任意 M 个版本的 WOP 离线版、制作与执行双向升降级差分包、存档继承与备份、差异文件搜索与复选保留，并预留未来 `HttpObjectProvider` 联网按需拉取接口。

## 已产出交付物

- **玩家端单文件 GUI EXE**：`dist/gui_exe/WtSynth.exe`（约 1.26 MB，内置 `WOP 0.9.5` 全量 14,154 文件 SHA-256 校验表，支持外部导入 `.wtrecipe.json` / `.wtrecipe.br` / `.wtpack` / `.sha256`）
- **开发端单文件 CLI EXE**：`dist/cli_exe/wt-synth.exe`
- **基准配方与 SHA-256 表**：
  - `recipes/wop_0.9.5.wtrecipe.json`（可读完整配方）
  - `recipes/wop_0.9.5.wtrecipe.br`（Brotli 压缩配方，嵌入 GUI EXE）
  - `recipes/wop_0.9.5.sha256`（标准 `sha256sum` 兼容文本表）
- **离线单包示例**：`dist/wop_0.9.5_no_infantry.wtpack`（5.08 GB，排除可选步兵缺失项，支持 O(1) 随机流式解压）

## 跨电脑用旧版清单制作升级包

使用 WtSynth V1.0.5 或更新版本，主窗口标题可查看版本号。

1. 在标准版所在电脑上，打开 **制作补丁包 → 升级 / 降级包**，点击 **导出源版本清单**。选择标准版 WOP 目录并保存 `.wtrecipe.br`，把清单文件发给新版持有者。
2. 在新版所在电脑上，进入同一页，在「源 WOP」点击 **选包/清单** 并打开收到的清单。在「目标 WOP」选本机新版目录，再指定 `.wtpack` 输出路径。可先在高级选项打开 **差异复选窗口**，确认新增、修改和移除的文件。
3. 点击 **生成升级 / 降级包**，把生成的 `.wtpack` 发回标准版所在电脑，在 **版本迁移** 中载入并应用。

清单记录版本、文件相对路径、大小及 SHA-256 等校验信息。扫描会跳过个人账号存档目录。仅凭清单制包时，变更文件以可独立解码的对象存储。

```powershell
# 标准版电脑
wt-synth export-manifest --wop "D:\WOP-old" --out "D:\baseline.wtrecipe.br"

# 新版电脑
wt-synth diff-pack --from "D:\baseline.wtrecipe.br" --to "D:\WOP-new" --out "D:\upgrade.wtpack"
```

## 跨电脑用原版本清单制作在线合成包

1. 在原版本所在电脑上，打开 **制作补丁包 → 在线合成包 → 导出原版本清单**，扫描原版 WOP 或联机版根目录，保存 `.wtrecipe.br`。
2. 在待打包 WOP 所在电脑上，进入同一页，点击 **导入原版本清单**，再添加待打包 WOP 目录并指定输出路径。可在 **差异复选窗口** 查看比对结果。
3. 生成补丁包后，安装时在 **合成安装** 中添加对应的原版目录作为素材。使用「更小的体积」或「更好的兼容性」策略时，可复用的相同文件由原版本提供，变更文件随包分发。

支持同时参考多个目录和清单。可复用文件须在所有参考中均有匹配，清单按相对路径、大小和 SHA-256 比对。

## 常用开发端命令（`wt-synth.exe`）

WtSynth V1.2.0 起支持 `.wtpack` v1、v2 和 v3。v3 使用纯托管 `ZstdSharp.Port`，分卷和密码保护均可使用。压缩打包时，符合条件的地图会尝试对原始 DXT5 纹理做可逆重排。“更小体积”包和使用实际旧版目录制作的升级包会尝试为 `client/patch/` 对象选取基准片段。差分对象需要匹配的基准 SHA-256，合成和迁移会在写入游戏文件前完成新对象的解码和校验。

原地迁移生成的恢复点保存在实例目录中，回滚直接读取其中的旧文件。`.wtbackup` 是独立的用户数据归档，可用于恢复存档、配置和所选内容。

V1.2.0-r2 为 `client/ui/` 和 `client/sound/` 增加分段二进制差分。它适用于有匹配基准的“更小体积”包，以及使用实际旧版 WOP 目录制作的升级包。高兼容和全量独立合成包保留完整的 UI 与音频对象。读取使用此编码的包需要 V1.2.0-r2 或更新版本。

### 1. 录入新版本 WOP（生成配方与 SHA-256 表）
```powershell
.\dist\cli_exe\wt-synth.exe ingest `
  --wop "E:\Path\To\WarThunderOffline_0.9.6" `
  --out "recipes\wop_0.9.6.wtrecipe.json" `
  --out-br "recipes\wop_0.9.6.wtrecipe.br" `
  --out-sha "recipes\wop_0.9.6.sha256"
```

### 2. 打包单版本或多版本合集 `.wtpack`（支持自动/手动分卷适配 FAT32 等文件系统）
```powershell
# 单版本 WOP，兼容多个在线版（默认 --split-size auto：FAT32 自动按 3800 MB 分卷，NTFS/exFAT 单文件）
.\dist\cli_exe\wt-synth.exe pack `
  --recipe "recipes\wop_0.9.5.wtrecipe.json" --wop "E:\...\WarThunderOffline" `
  --online "F:\SteamLibrary\steamapps\common\War Thunder" `
  --out "dist\wop_0.9.5_no_infantry.wtpack" `
  --split-size fat32 `
  --level fastest

# 将已有单文件 .wtpack 或分卷 .zip.001 无损流式拆分为分卷 .wtpack.001/.002...（无需 >4GB 临时文件）
.\dist\cli_exe\wt-synth.exe split-pack --in "dist\wop_0.9.5_no_infantry.wtpack" --out "dist\fat32\wop_0.9.5.wtpack" --split-size 3800M

# 将分卷 .wtpack.001/.002... 合并回单文件 .wtpack（需 NTFS / exFAT 等支持 >4GB 的文件系统）
.\dist\cli_exe\wt-synth.exe merge-pack --in "dist\fat32\wop_0.9.5.wtpack.001" --out "dist\wop_0.9.5_merged.wtpack"
```
> **分卷直接使用**：`synthesize` / `plan` / `apply-patch` / `diff-pack` / `verify` / `inspect-pack` 及 GUI 均支持直接选择 `.wtpack.001`（或 `.wtpack.part001`、仅存储模式的 `.zip`/`.zip.001`）执行 O(1) 随机寻址解压，无需合并、不产生 4 GB 以上临时文件，且与 7-Zip 分卷拆分二进制完全兼容。

### 3. 一键合成 / 精准修复
```powershell
# 同盘符自动 NTFS 硬链接（0 额外空间复用 ~83 GB）
.\dist\cli_exe\wt-synth.exe synthesize `
  --donor "F:\SteamLibrary\steamapps\common\War Thunder" `
  --pack "dist\wop_0.9.5_no_infantry.wtpack" `
  --target "F:\WarThunderOffline_0.9.5"

# 仅针对损坏或缺失文件执行精准修复
.\dist\cli_exe\wt-synth.exe synthesize --repair `
  --donor "F:\SteamLibrary\steamapps\common\War Thunder" `
  --pack "dist\wop_0.9.5_no_infantry.wtpack" `
  --target "F:\WarThunderOffline_0.9.5"
```

### 4. 文件完整性校验（支持内置/外部配方或 `.sha256`）
```powershell
# 快速抽样验真（约 10–15 秒）
.\dist\cli_exe\wt-synth.exe verify --recipe "recipes\wop_0.9.5.wtrecipe.br" --target "F:\WT_OFFLINE\test_synth_095" --mode quick

# 完整 SHA-256 逐字节校验
.\dist\cli_exe\wt-synth.exe verify --recipe "recipes\wop_0.9.5.wtrecipe.br" --target "F:\WT_OFFLINE\test_synth_095" --mode full
```

### 5. 多版本覆盖率矩阵评估
```powershell
.\dist\cli_exe\wt-synth.exe matrix `
  --recipe "recipes\wop_0.9.5.wtrecipe.br" `
  --donor "F:\SteamLibrary\steamapps\common\War Thunder"
```

### 6. 用户资产备份与实例恢复点（V1.1.0+）
在桌面端左侧导航栏进入 **备份与恢复**，可一键备份/校验/差异对比/按账号或分组还原用户资产（`Save/`、`data/active-save.txt`、`client/offline-native/Saves/`、`client/config.blk`、`Mod/` 及可选涂装/任务/回放/截图），也可管理原地迁移、覆写合成与精准修复前自动保留的实例恢复点。

```powershell
# 创建与校验 .wtbackup 归档（默认存入 <WOP>\.wtsynth\backups\，支持 --out 存到其他盘）
wt-synth backup-create --wop "D:\WOP" --note "升级前手动备份"
wt-synth backup-verify --backup "D:\WOP\.wtsynth\backups\wtbackup_xxxx.wtbackup"

# 仅还原指定账号（默认保留其他账号与当前活动账号，并在还原前自动创建保护性备份）
wt-synth backup-diff --backup "D:\WOP\.wtsynth\backups\wtbackup_xxxx.wtbackup" --wop "D:\WOP" --accounts qwe123456
wt-synth backup-restore --backup "D:\WOP\.wtsynth\backups\wtbackup_xxxx.wtbackup" --wop "D:\WOP" --accounts qwe123456

# 查看、预览冲突并回退实例恢复点（若上次操作中途异常中断，可用 snapshot-recover 恢复）
wt-synth snapshot-list --wop "D:\WOP"
wt-synth snapshot-preview --wop "D:\WOP"
wt-synth snapshot-rollback --wop "D:\WOP"
wt-synth snapshot-recover --wop "D:\WOP"
```

### 7. 多语言与外部语言包（V1.2.2+）
WtSynth 内置简体中文（`zh-CN`）与英文（`en-US`），默认随系统语言自动选择，并支持外部 `locales/*.json` 语言包（部分词条覆盖或新增社区语言）。

- **桌面端**：侧边栏左下角与「关于」页支持实时热切换语言（偏好保存在 `%LocalAppData%\WtSynth\settings.json`）；「关于」页提供 **打开语言包目录**、**重新加载** 与 **导出语言模板…**。
- **命令行**：支持全局参数 `--lang <auto|zh-CN|en-US|code>`、`--locale-dir <dir>`（或环境变量 `WTSYNTH_LANG` / `WTSYNTH_LOCALE_DIR`），以及 `locales` / `export-locale` 子命令：
```powershell
wt-synth --lang en-US --help
wt-synth locales
wt-synth export-locale --out ja-JP.json --from en-US --code ja-JP
```
- **外部语言包加载目录**：`<程序目录>/locales/*.json`、`%LocalAppData%\WtSynth\locales\*.json` 以及 `WTSYNTH_LOCALE_DIR`。

## 更新 WtSynth 桌面程序

在「关于」页点击「检查更新」，即可查看最新稳定版的版本号、下载大小和更新说明。下载完成后，点击「重启并更新」。应用会验证发布签名和下载文件的 SHA-256，然后在原位置替换 EXE。也可以关闭「启动时检查更新」，或从官方下载页手动下载。如果当前版本没有更新入口，需要先从官方下载页手动升级一次。

### 发布带在线更新的版本

1. 生成一对至少 2048 位的 RSA 签名密钥。在 GitHub 仓库的 Actions 设置中，将 Base64 编码的 SPKI DER 公钥存为变量 `WTSYNTH_UPDATE_PUBLIC_KEY`，将对应的 Base64 编码 PKCS#8 DER 私钥存为 Secret `WTSYNTH_UPDATE_SIGNING_KEY`。私钥只用于签发 Release 更新清单。后续版本沿用同一对密钥，已发布的程序内置公钥用于验证签名。
2. 更新 GUI 和 CLI 的项目版本以及文件版本。文件版本使用四段数字，第四段对应修订号，例如 `1.2.3.0` 对应 `1.2.3`，`1.2.3.2` 对应 `1.2.3-r2`。
3. 给待发布提交创建正式标签，例如 `WT_Synth_V1.2.3`，用标签说明填写更新内容。推送标签后，工作流运行测试、构建产物、签发 `wtsynth-update.json` 并上传到草稿 Release。全部附件上传成功后，工作流将其发布为最新稳定版。

## 运行自动化测试与重新编译单文件 EXE

```powershell
# 构建并运行零依赖回归测试套件
dotnet build WtSynth.sln -c Release -p:ContinuousIntegrationBuild=true -p:Deterministic=true
dotnet run --project tests\WtSynth.Tests\WtSynth.Tests.csproj -c Release --no-build

# 发布单文件 GUI EXE
dotnet publish src\WtSynth.Gui\WtSynth.Gui.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:_RequiresILLinkPack=false -p:DebugType=none -p:DebugSymbols=false -o dist\gui_exe
```
> 若希望目标玩家机器连 .NET 8 桌面运行时都不用装，在联网环境下把 `--self-contained false` 改为 `--self-contained true` 即可产出完全自包含单文件 EXE。

---

## Code Signing Policy & Privacy Policy

### Code Signing Policy
- Release binaries published on GitHub are built deterministically from public source code in this repository via GitHub Actions (`.github/workflows/build.yml`).
- Repository maintainers and release approvers: [OhmDazzle](https://github.com/Ohmdazz1e).
- Once enrolled in free code signing provided by [SignPath.io](https://signpath.io/) with a certificate by [SignPath Foundation](https://signpath.org/), signed release binaries will be produced exclusively from verified CI builds in this repository.

### Privacy Policy
- WtSynth is an offline local file utility. It does **not** collect, store, or transmit any personal data, telemetry, analytics, or user files to any remote server.
- Project links in the About tab open in the default browser when selected.

## License

This project is licensed under the **MIT License** — see the [LICENSE](LICENSE) file for details.
