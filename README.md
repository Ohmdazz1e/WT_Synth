# WtSynth — 战争雷霆离线版多版本合成与完整性校验工具

纯 C# (.NET 8) 零第三方依赖实现，采用 **多源素材池（Donor Pool）+ 内容寻址对象仓（CAS `.wtpack`）+ 声明式 SHA-256 配方（Recipe）** 架构，支持从任意 N 个战雷在线版目录合成任意 M 个版本的 WOP 离线版，并预留未来 `HttpObjectProvider` 联网按需拉取接口。

## 已产出交付物

- **玩家端单文件 GUI EXE**：`dist/gui_exe/WtSynth.exe`（约 1.26 MB，内置 `WOP 0.9.5` 全量 14,154 文件 SHA-256 校验表，支持外部导入 `.wtrecipe.json` / `.wtrecipe.br` / `.wtpack` / `.sha256`）
- **开发端单文件 CLI EXE**：`dist/cli_exe/wt-synth.exe`
- **基准配方与 SHA-256 表**：
  - `recipes/wop_0.9.5.wtrecipe.json`（可读完整配方）
  - `recipes/wop_0.9.5.wtrecipe.br`（Brotli 压缩配方，嵌入 GUI EXE）
  - `recipes/wop_0.9.5.sha256`（标准 `sha256sum` 兼容文本表）
- **离线单包示例**：`dist/wop_0.9.5_no_infantry.wtpack`（5.08 GB，排除可选步兵缺失项，支持 O(1) 随机流式解压）

## 常用开发端命令（`wt-synth.exe`）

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

## 重新编译单文件 EXE

```powershell
dotnet publish src\WtSynth.Gui\WtSynth.Gui.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:_RequiresILLinkPack=false -p:DebugType=none -p:DebugSymbols=false -o dist\gui_exe
```
> 若希望目标玩家机器连 .NET 8 桌面运行时都不用装，在联网环境下把 `--self-contained false` 改为 `--self-contained true` 即可产出完全自包含单文件 EXE。
