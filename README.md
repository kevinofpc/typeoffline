# typeoffline（纯离线智能语音输入）

> **v2.4.0** · 面向企业内网与高隐私办公场景的 **100% 纯本地离线 Windows 桌面语音输入工具**。
> 按住 `F1` 说话、松手极速精修上屏，或单按 `右 Ctrl` 免按连续口述；全程断网零上传，与系统现有输入法和平共存。

📖 **完整产品说明、特色介绍与图文级使用教程，请阅读：[《typeoffline 产品说明书与用户手册》](docs/USER_MANUAL.md)**

---

## 核心特点与特色

- **100% 物理断网安全合规（HC-1 / HC-3 / HC-4）**：零网络与 Socket 引用（自动程序集扫描把关）、零底层键盘钩子（`WH_KEYBOARD_LL`）、默认零录音与识别原文落盘，支持企业 `policy.json` 策略锁定与内网 UNC 共享词库同步。
- **全天候办公抗干扰 + “只听我的声音”**：录音期间全时并行运行 `GTCRN` 神经语音降噪与流式 Silero VAD，搭配三档拾音抗干扰模式与抗噪静息声波胶囊；按需开启 5 秒 `CAM++` 本机声纹门控（仅存 768 字节不可逆向量，关闭即物理删除），屏蔽邻座同事交谈误触。
- **声学 Top-3 + 1.5B 语义双引擎深度纠偏**：纯 C# 直连 ONNX Runtime 运行 `SenseVoice Small`，实时提取逐字真实置信度、`P(<|NOSPEECH|>)` 与 Top-3 声学候选（支持热词/会话实体零延迟声学救回及 `<ctx>` 候选桥接），搭配 `Qwen2.5-1.5B` 语音专精 SFT 模型自动清理口头禅、执行口误自纠、修复停顿碎句并守护数字/问句/专词原意。
- **极速响应与智能分级硬件加速**：动态 0ms 尾静音、停顿投机预识别、异步无损剪贴板恢复与 CPU `FlashAttn` 加速（实机清洁短句约 `570 ms`、35% 强噪约 `618 ms`、停顿投机命中约 `362 ms`）；内置原生 `Vulkan` 后端，独立显卡（≥ 2 GB 独立显存）自动加速，共享内存核显自动走更优的 CPU `FlashAttn` 防降速。
- **四级热词体系 + 极速救场工具**：支持企业只读词库、个人热词与强制替换规则（TXT/CSV UTF-8/GBK 导入导出）、本机自动专词学习与内置金融/政企通用默认热词（5,000 热词匹配 `< 0.6 ms`）；支持 `Ctrl+Alt+Z` 一键复制未润色原稿、就地改错学习与 `他/她/它` 一键批量替换。
- **场景化智能排版 + 整洁零散落目录**：支持 4 档场景化标点、多条列举自动分段（表格与代码场景自动保护）与按进程单独指定逐字输入；安装版与免安装便携版统一为**根目录零散落 DLL** 的整洁分类结构。

---

## 运行环境要求

- **操作系统**：Windows 10（21H2 及以上）/ Windows 11（x64）
- **硬件建议**：酷睿 i5 / Ryzen 5 及以上、8 GB 及以上内存（常规驻留约 `850–900 MB`）；无独显要求（具备 ≥ 2 GB 独显自动开启 Vulkan 加速）
- **运行依赖**：自包含发布包内置 `.NET 8` 运行库与原生推理引擎，目标电脑无需额外安装任何运行库

---

## 安装与目录结构（安装版 / 便携版一致）

- **单文件安装程序（推荐）**：直接双击 `typeoffline-2.4.0-setup.exe`（WiX Burn 单文件自包含封装，带产品图标，纯离线零联网），向导式一键安装；亦支持 `/install /quiet /norestart` 静默部署。
- **企业 MSI 安装包**：将 `typeoffline-2.4.0-win-x64.msi` 与同目录 `app.cab` 放在一起双击安装（或 `msiexec /i typeoffline-2.4.0-win-x64.msi /qn` 静默推送）。
- **免安装便携版 ZIP**：解压 `typeoffline-2.4.0-win-x64-portable.zip` 后直接双击 `typeoffline.exe`，用户数据自动存于本地 `data\` 目录。

```text
typeoffline/
├── typeoffline.exe          ← 根目录唯一主程序入口（官方 .NET 8 AppHost，零散落 DLL）
├── portable.txt             ← （仅便携版包含，自动启用本地 data\ 目录）
├── README.md                ← 产品说明
├── assets/                  ← 内置静态资源（selftest_10s.wav）
├── bin/                     ← 程序主体托管库与 .NET 8 自包含运行库（含 zh-Hans）
├── native/                  ← 离线 AI 推理原生引擎（llama、ggml*、ggml-vulkan、onnxruntime、sherpa-onnx）
├── models/                  ← 离线 AI 模型（SenseVoice、Silero VAD、GTCRN、CAM++、Qwen2.5-1.5B）
├── lexicon/                 ← 内置默认行业热词库
├── tools/                   ← 命令行压测工具（VoiceInput.Bench.exe）与模型下载脚本
├── docs/                    ← 用户手册、安全白皮书、部署手册、策略/热词样例与第三方声明
└── licenses/                ← 第三方组件开源许可证原文
```

---

## 源码仓库结构与离线构建（面向开发者）

```text
typeoffline.sln
src/
  VoiceInput.App/        纯原生 WPF + Win32 托盘主程序（零 WinForms / 零第三方 UI NuGet）
  VoiceInput.Core/       录音在线前级（GTCRN+流式VAD）、Direct ONNX SenseVoice、CAM++ 声纹、llama.cpp 润色、增量投机、原生库安全加载器
  VoiceInput.Text/       纯函数文本整理、声学 Top-3 救援、整型倒排热词、语义标点修复、智能分段与护栏
  VoiceInput.Platform/   Win32 封装：零钩子快捷键轮询、NAudio 录音、异步无损剪贴板恢复、双模上屏
  VoiceInput.Bench/      命令行基准测试、录音与稳定性压测工具
tests/
  TestKit/               零外部依赖的 xUnit 兼容测试运行器
  VoiceInput.Text.Tests/ 142 项纯函数文本与声学候选单元测试
  VoiceInput.Core.Tests/ 95 项管线、抗噪、声纹、Direct ONNX、Vulkan、无联网与目录结构测试
third_party/             源码内置的 sherpa-onnx C# 绑定、NAudio 及所有第三方许可证原文
native/                  sherpa-onnx、ONNX Runtime 与 llama.cpp（含 Vulkan）原生库
models/                  离线语音与语义模型（不进 Git，由 scripts/download-models.ps1 下载校验）
installer/               WiX 3.14 MSI 与 Burn 单文件 setup.exe 构建脚本、管理员策略样例
scripts/                 依赖/模型下载、AppHost 入口改写、离线自包含发布打包脚本
docs/                    用户手册、安全说明、部署手册、人工验收清单与第三方许可登记
website/                 纯离线零外链静态产品官网
```

### 开发与打包命令

> 所有第三方托管依赖已以源码形式内置于 `third_party/`，支持全离线编译打包。

1. **下载原生依赖与模型（开发机联网执行一次）**：
   ```powershell
   powershell -ExecutionPolicy Bypass -File scripts\download-deps.ps1
   powershell -ExecutionPolicy Bypass -File scripts\download-models.ps1 -Edition full -IncludePolish
   ```
2. **编译与运行全部自动化测试**：
   ```powershell
   dotnet build typeoffline.sln -c Release
   dotnet run --project tests\VoiceInput.Text.Tests\VoiceInput.Text.Tests.csproj -c Release
   dotnet run --project tests\VoiceInput.Core.Tests\VoiceInput.Core.Tests.csproj -c Release
   ```
3. **一键离线自包含发布（便携 ZIP + WiX MSI + 单文件 setup.exe）**：
   ```powershell
   powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1 -Version 2.4.0 -Edition precision -OfflineRuntime
   ```
   - 如需代码签名，传入 `-SignCertPfx` / `-SignCertPassword`（或 `-SignCertSha1`）及 `-SignTimestampUrl`。

---

## 实用命令行参数

- `typeoffline.exe --test-caret`：光标上下文诊断（启动后 5 秒内点击目标输入框，弹窗显示读到的光标前文本与耗时）。
- `typeoffline.exe --autostart`：开机自启动入口（若用户在设置中关闭开机启动则静默退出）。
- `tools\VoiceInput.Bench.exe hwinfo`：输出当前硬件与系统信息。
- `tools\VoiceInput.Bench.exe run --corpus corpus --models models`：生成 CSV 明细与 HTML 基准测试报告。
- `tools\VoiceInput.Bench.exe stress --models models --model sensevoice-small --n 500`：连续 500 次识别内存稳定性压测。

---

## 完整文档索引

- **[产品说明书与用户手册（docs/USER_MANUAL.md）](docs/USER_MANUAL.md)**
- [安全与隐私白皮书（docs/SECURITY.md）](docs/SECURITY.md)
- [企业部署与运维手册（docs/DEPLOYMENT.md）](docs/DEPLOYMENT.md)
- [人工验收测试清单（docs/MANUAL_TEST.md）](docs/MANUAL_TEST.md)
- [第三方组件与模型许可登记（docs/THIRD_PARTY_NOTICES.md）](docs/THIRD_PARTY_NOTICES.md)
- [管理员策略文件样例（installer/policy.sample.json）](installer/policy.sample.json)

---

## 开源许可

本项目源码采用 [MIT License](LICENSE) 开源许可协议；第三方组件与离线模型许可详见 [docs/THIRD_PARTY_NOTICES.md](docs/THIRD_PARTY_NOTICES.md)。
