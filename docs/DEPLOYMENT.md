# 企业部署与运维手册（DEPLOYMENT）

本文档面向企业 IT 运维管理员，说明 **typeoffline** 的批量静默安装、管理员策略下发、企业词库同步、终端安全软件加白及常见故障排障方法。

---

## 1. 交付形态选择

| 形态 | 文件 | 适用场景 |
| --- | --- | --- |
| **MSI 安装包（推荐）** | `typeoffline-<版本>-win-x64.msi`（若含外置 `app.cab` 或分卷 `app1.cab` / `app2.cab` 等，**全部文件必须放同一目录**） | 域控 GPO / SCCM / 终端管理平台批量静默推送到 `C:\Program Files\typeoffline` |
| **免安装便携版 zip** | `typeoffline-<版本>-win-x64-portable.zip` | 试点试用、无管理员权限电脑；解压后自带 `portable.txt`，所有数据存于程序目录 `data\` 下 |

---

## 2. MSI 静默安装、升级与卸载

安装、升级与卸载需要管理员权限（运行 `typeoffline.exe` 不需要）。

### 2.1 基础静默安装
```cmd
msiexec /i typeoffline-1.1.0-win-x64.msi /qn /l*v install.log
```
> 若发布目录同时包含 `app.cab`，请将 `.msi` 与 `app.cab` 放在同一本地文件夹或同一内网共享目录中再执行安装。

### 2.2 静默安装并同时下发策略文件与全员开机启动
```cmd
msiexec /i typeoffline-1.1.0-win-x64.msi /qn POLICYFILE="\\fileserver\voice\policy.json" AUTOSTART=1 /l*v install.log
```

支持公开安装属性：
- **`POLICYFILE`**：指定策略 JSON 文件路径（本地或 UNC 共享路径）。安装程序会在安装阶段校验 JSON 语法并将其复制到 `%ProgramData%\typeoffline\policy.json`。若文件不存在或 JSON 格式错误，安装将中止并干净回滚。
- **`AUTOSTART=1`**：写入 `HKLM\Software\Microsoft\Windows\CurrentVersion\Run`，为本机所有用户启用开机自启动（卸载时自动删除）。不传或设为 `0` 时，由程序首次运行按配置写入当前用户的 `HKCU` Run。

### 2.3 覆盖升级与静默卸载
- **升级**：直接安装新版本 MSI 即可（相同 `UpgradeCode`，采用 `afterInstallValidate` 先卸载旧版再装新版，保留用户词库与策略文件）。
- **静默卸载**：
  ```cmd
  msiexec /x typeoffline-1.1.0-win-x64.msi /qn
  ```
  卸载会删除 `C:\Program Files\typeoffline` 程序文件、开始菜单快捷方式与 `HKLM` 开机启动项；**默认保留**用户个人词库、配置、日志（`%AppData%`/`%LocalAppData%`）与 `%ProgramData%\typeoffline\policy.json`。

---

## 3. 管理员策略配置（`policy.json`）

策略文件位置：`%ProgramData%\typeoffline\policy.json`（UTF-8 编码，支持 `//` 注释与尾随逗号）。

**生效优先级**：`管理员策略（policy.json） > 用户设置（config.json） > 程序默认值`。

### 3.1 策略样例
参见 [installer/policy.sample.json](../installer/policy.sample.json)：
```json
{
  "locked": [
    "historyEnabled"
  ],
  "values": {
    "model": "auto",
    "hotkey": "RightCtrl",
    "historyEnabled": false,
    "incrementalRecognition": true,
    "contextFromCursor": true,
    "previewEnabled": "auto",
    "polishEnabled": "auto",
    "polishModel": "auto",
    "insertMethod": "clipboard",
    "insertMethodByProcess": {
      "example-oa-client.exe": "typing"
    }
  },
  "enterpriseLexiconPath": "\\\\fileserver\\voice\\hotwords.txt",
  "enterpriseRulesPath": "\\\\fileserver\\voice\\rules.txt",
  "lexiconSyncMinutes": 10
}
```

### 3.2 字段说明
- **`locked`**（字符串数组）：列出要禁止员工修改的设置项键名（不区分大小写）。在设置页中，被锁定的项会显示为灰色并注明“由管理员设置”，且保存时不会覆盖。
- **`values`**（对象）：强制覆盖配置的值。可配置常用字段包括：
  - `hotkey`：`RightCtrl` / `RightAlt` / `CapsLock` / `F1`–`F12` / `MouseX1` / `MouseX2`
  - `model`：`auto` 或模型 ID（`qwen3-asr-0.6b`、`sensevoice-small`、`zipformer-ctc-zh`）
  - `modelPriority`：性能自检优先顺序数组，默认 `["qwen3-asr-0.6b", "sensevoice-small", "zipformer-ctc-zh"]`
  - `numThreads`：识别线程数，`0` 为自动 `min(物理核心数, 4)`
  - `cleanupLevel`：`raw`（原样）/ `standard`（标准）/ `concise`（精简）
  - `convertNumbers` / `spaceBetweenCjkAndLatin` / `removeTrailingPeriod`：布尔值
  - `insertMethod`：`clipboard`（推荐）/ `typing`
  - `insertMethodByProcess`：按目标进程名覆写上屏方式（如老旧 C/S OA 客户端屏蔽 Ctrl+V 时设为 `"typing"`）
  - `fuzzyThreshold`：拼音模糊热词阈值（`0.5`–`1.0`，默认 `0.85`）
  - `keepMicOpen`：是否常开麦克风（默认 `false`）
  - `previewEnabled`：`auto` / `on` / `off`
  - `polishEnabled`：`auto` / `on` / `off`（M2 离线本地轻度润色开关；`auto` 下由性能自检按内存/耗时自动降级，可在 `locked` 中锁定）
  - `polishModel`：`auto` 或 `models\polish\` 下的 `.gguf` 模型 ID/文件名（默认首选 `qwen2.5-0.5b-instruct-q4_k_m`；IT 可将自训练的 LoRA/SFT 微调版 `.gguf` 放入 `models\polish\` 后直接切换）
  - `polishShortTextThreshold`：短句直出阈值（默认 `12` 个有效字，0–100）
  - `polishTimeoutMs`：单次润色超时熔断时间（毫秒，默认 `4000`，范围 500–30000）
  - `polishLookupDecoding`：查找式投机解码开关（默认 `true`）
  - `incrementalRecognition`：边说边识别与长段流水线预润色开关（默认 `true`）
  - `contextFromCursor`：读取光标前文字作为识别上下文开关（默认 `true`）
  - `historyEnabled`：是否保存最近 200 条历史记录（默认 `false`，高敏环境建议在 `locked` 中锁定为 `false`）
  - `startWithWindows`：是否开机自启（默认 `true`）
- **`enterpriseLexiconPath` / `enterpriseRulesPath`**：企业热词文件和替换规则文件的本地路径或 UNC 共享路径（支持 `%环境变量%`）。
- **`lexiconSyncMinutes`**：同步检查周期（分钟，默认 `10`）。

---

## 4. 企业词库与替换规则同步

1. 在内网只读共享目录（例如 `\\fileserver\voice\`）维护两个 UTF-8 文本文件：
   - `hotwords.txt`：每行一个热词，`#` 开头为注释，空行忽略（支持中英组合如 `泛微 OA`、`用友 NC`）。
   - `rules.txt`：每行一条强制替换规则，格式 `原词 = 目标词`（如 `毫安时 = mAh`）。
2. 客户端在启动时以及每隔 `lexiconSyncMinutes` 分钟检查源文件修改时间与文件大小：
   - 有变化时原子复制到 `%LocalAppData%\typeoffline\cache\` 并立即热重载，无需重启；
   - 共享目录离线或不可达时，静默回退使用本地缓存，不弹窗打扰员工。
3. 企业词库与个人词库合并时，**企业词库与企业规则始终优先**。

---

## 5. 企业安全软件 / EDR 加白名单指南

虽然本程序无联网、不装底层键盘钩子，但因涉及**模拟粘贴/键盘输入（`SendInput`）**、**访问麦克风**及**通过 UI Automation 读取焦点文本**，部分高敏终端防护软件（如火绒、360 天擎、奇安信、深信服 EDR、Symantec、CrowdStrike 等）可能会提示拦截或误报。建议 IT 在批量推送前配置如下白名单：

- **可信目录白名单**：`C:\Program Files\typeoffline\`
- **核心进程白名单**：
  - `C:\Program Files\typeoffline\typeoffline.exe`（主程序与性能自检子进程）
  - `C:\Program Files\typeoffline\tools\VoiceInput.Bench.exe`（可选，基准测试工具）
- **签名信任（推荐）**：使用企业内部或商用代码签名证书对上述 `.exe`、自有 `VoiceInput.*.dll` 和 `.msi` 签名后，直接按证书发布者加白效果最佳。
- **典型可预期的系统行为**（供安全策略审计对照）：
  1. 轮询 `GetAsyncKeyState` 检测快捷键；
  2. 通过 WinMM (`NAudio`) 采集麦克风音频；
  3. 调用 `SendInput` 注入 `Ctrl+V` 或 Unicode 字符上屏；
  4. 读写剪贴板并在 300ms 后还原原剪贴板内容；
  5. 读取 `%AppData%\typeoffline`、`%LocalAppData%\typeoffline`、`%ProgramData%\typeoffline` 及配置的 UNC 企业词库共享路径。

---

## 6. 常见故障排障

| 现象 | 排查要点与解决方法 |
| --- | --- |
| 提示“请在 设置 → 隐私 → 麦克风 中允许桌面应用访问麦克风” | 检查 Windows 隐私设置或组策略注册表 `ConsentStore\microphone` 与 `ConsentStore\microphone\NonPackaged` 是否为 `Deny`，允许桌面应用访问麦克风。 |
| 某软件里无法直接上屏，提示“目标程序以管理员身份运行” | 目标软件以高权限运行导致 Windows UIPI 拦截 `SendInput`，文字已自动放入剪贴板，按 `Ctrl+V` 即可粘贴；或将目标软件改为普通用户权限运行。 |
| 某老旧 OA 客户端不支持 `Ctrl+V` 粘贴 | 在 `policy.json` 或用户 `config.json` 的 `insertMethodByProcess` 中为该客户端 `.exe` 指定 `"typing"`。 |
| 提示“没有找到识别模型” | 检查 `C:\Program Files\typeoffline\models\` 下是否存在 `silero_vad.onnx` 及对应模型子目录；如安装自定义模型包，确认目录名与要求文件完整。 |
| 识别速度慢或内存偏高 | 右键托盘 → 关于 查看当前模型、线程数、内存和上次耗时；老旧 8GB 机器可在设置页将识别模型切换为 `SenseVoice Small（快速）` 或运行“重新运行性能自检”。 |
| 需要确认某软件是否支持光标前上下文 | 运行 `"C:\Program Files\typeoffline\typeoffline.exe" --test-caret`，5 秒内把光标点入目标软件输入框，查看弹窗结果。 |
| 收集故障日志 | 托盘右键 → 关于 → 打开日志文件夹，收集 `%LocalAppData%\typeoffline\logs\` 下最近日志（不含用户识别文字）。 |
