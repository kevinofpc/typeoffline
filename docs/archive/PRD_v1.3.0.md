# typeoffline（内网离线语音输入）v1.3.0 产品需求文档（PRD）

- **产品名称**：typeoffline（内网离线语音输入）
- **当前版本**：v1.3.0（金融与政企高精度离线正式版，打包规格 `precision`）
- **文档状态**：已发布定稿（与 v1.3.0 正式代码、模型、测试报告及安装包 100% 对齐）
- **更新日期**：2026-12-05
- **适用对象**：产品负责人、企业 IT/信息安全评审、开发与测试团队、试点推广人员

---

## 0. 版本演进总览（v1.0 → v1.3.0）

| 版本 | 定位 | 核心能力与变化 | 安装包形态与体积 |
| --- | --- | --- | --- |
| **v1.0.x** | M1 离线可用 MVP | 快捷键轮询、Silero VAD、多模型 ASR（Qwen3-ASR / SenseVoice / Zipformer）、规则文本整理、企业/个人热词、双模上屏 | 自包含便携版 + 早期 MSI |
| **v1.1.0** | M2/M3 体验与企业化 | 更名 `typeoffline`（自动迁移旧版 `OfflineVoiceInput` 目录）、边说边识别、光标前文 UIA 上下文、双击连续模式、实时预览、历史记录与改错加热词、WiX MSI + 策略管控 | 全量版约 1.45 GB |
| **v1.2.0** | M2 离线本地轻度润色 | 引入进程内 `llama.cpp`（零 Socket）+ `Qwen2.5-0.5B-Instruct` 轻度润色、Prompt Lookup 加速、FR-48 防翻车护栏、FR-50 自动降级、FR-51 一键复制未润色原稿、WiX 原生 ICE 校验 0 错误 | `full` 版 1,900.10 MB（MSI + 3 卷 CAB） |
| **v1.3.0（本版）** | **金融与政企高精度精简正式版** | 1. 升级为自训 **Qwen2.5-1.5B 语音专精纠错 SFT**（BF16 LoRA + 32-chunk 中文 iMatrix `Q4_K_M`，940.37 MB）<br>2. 新增 `precision` 精简规格（`SenseVoice Small` + `Silero VAD` + `1.5B SFT`）<br>3. 短句直出阈值由 12 字下调至 **4 字**，5–12 字中短句纳入同音/专词纠错<br>4. 随包内置无歧义金融与政企通用热词（`lexicon\default_hotwords.txt`，非侵入式）<br>5. 升级语音保真防意译护栏与模糊回声剥离；为 1.5B 模型校准 FR-50 2.0 GB 桌面常驻上限 | **`precision` 版 1,159.30 MB**（瘦身 **39%**，MSI 仅需**单卷 `app.cab`**） |

---

## 1. 背景、定位与核心目标

### 1.1 产品背景与定位

面向金融及政企内网 Windows 办公电脑的**完全离线语音输入桌面工具**：员工按住快捷键说话，松开后自动完成离线语音识别、行业专词/同音多音字纠错、口误自纠与口语轻度整理，并直接输入到当前光标位置，全程纯 CPU 本地计算，**零网络访问、零数据出机**。

- **目标用户**：金融、政企与内网办公人员，高频使用公文系统、OA、企业微信、WPS 文字/表格、业务核心系统与邮件客户端。
- **目标终端**：Windows 10（21H2+）/ Windows 11 x64，普通 4 核 i5 办公机、8 GB 内存、无独立显卡，物理隔离或严禁访问外网。
- **产品形态**：常驻系统托盘的轻量快捷键工具（非 TSF 输入法），与搜狗、微软拼音、五笔等现有输入法和平共存。
- **体验标杆**：对标云端豆包语音输入“按住即说、松手即出、口语自然成文、专业术语准确”的流畅体验，同时坚守内网纯离线安全红线。

### 1.2 v1.3.0 核心成功标准与实测达成情况

| 指标类别 | PRD 目标门槛 | v1.3.0 实测达成（i5-1135G7 4C/8T，7.8 GB RAM，4 线程） | 状态 |
| --- | --- | --- | --- |
| 识别与纠错速度 | 10 秒语音纯识别 ≤ 1.5 s；开启纠错润色 ≤ 2.5 s；40 字润色中位 ≤ 2.0 s；极短句（≤ 4 字）0 额外延迟 | `SenseVoice Small` 10 秒音频 **`0.410 s`**；1.5B SFT 40 字纠错中位 **`0.708 s`**（合计 ~1.12 s，远优于 2.5 s 门槛） | **已达标** |
| 通用同音/多音字/语境纠错 | 相比 ASR 原始输出大幅降错，不意译、不漏字 | 30 句盲测 CER **`8.06% → 2.63%`**（-67%，23/30）；100 句留出集 **`96.0%`**，CER **`3.51% → 0.19%`**（-95%），`fallback=0` | **已达标** |
| 金融与行业专词精度 | 专词准确率显著提升，日常口语零误替换 | 50 句金融行业留出集（零热词纯模型）：由基座 `12.0%`（CER `10.15%`）跃升至 **`76.0%`**（CER `1.68%`），信贷业务 `10/10 (100%)`；叠加内置热词后日常干扰句 **0 误替换** | **已达标** |
| 口误自纠与安全红线 | 问句误回答 = 0，核心数字/热词误改 = 0，异常 100% 熔断回退 | 40 句 M0 专项测试：口误自纠 **`14/15 (93.3%)`**（较基座翻倍），问句回答/数字误改/热词误改均为 **`0/0/0`** | **已达标** |
| 内存与安装包体积 | 1.5B 高精度组合常驻 ≤ 2.0 GB；安装包 ≤ 1.5 GB | `SenseVoice + 1.5B SFT` 叠加峰值 **`1,431.4 MB`**；便携 zip **`1,159.30 MB`**，MSI + 单卷 `app.cab` **`1,156.39 MB`** | **已达标** |
| 无联网与合规安全 | 零网络引用、零外置 RPC 服务、全量可商用许可 | 扫描发布目录 **30 个程序集 0 联网违规**；`ggml-rpc.dll`/`llama-server` = `0`；全量组件 MIT/Apache-2.0/已书面确认商用许可 | **已达标** |
| 真机办公软件兼容性 | 公文系统、OA、企业微信、WPS 文字/表格均稳定上屏 | 单元测试与双模上屏逻辑已完备；**内网目标办公软件真机走查待人工按 `docs/MANUAL_TEST.md` 执行** | **待人工验收** |

---

## 2. 产品范围

### 2.1 v1.3.0 已交付范围

- **极速交互**：按住说话、松开上屏、Esc 取消、误触防抖（< 300 ms）、双击连续输入模式（最长 5 分钟）、识别队列串行防丢字。
- **全离线高精度推理栈**：`Silero VAD` + `SenseVoice Small (int8)` 定稿识别 + 自训 `Qwen2.5-1.5B 语音专精纠错 SFT (Q4_K_M)` 本地进程内推理；支持边说边识别（长段停顿后台预识别/预润色）与光标前文 UIA 语境感知（纯内存不落盘）。
- **确定性护栏与文本整理**：语音保真防意译护栏、长度/数字/极性/问句/元回复/超时六重熔断与无感回退规则版、繁转简、三档口语整理（原样/标准/精简）、保守中文数字规整、空格与句末句号开关、托盘一键复制未润色原稿。
- **三层热词与替换规则**：企业只读词库（支持 UNC 共享自动同步与离线缓存）> 个人热词与强制替换规则 > 随包内置无歧义金融/政企行业默认热词；热词 5 秒热重载。
- **办公兼容上屏**：剪贴板多格式无损保护粘贴（屏蔽 Windows 剪贴板历史）+ `SendInput` 逐字输入，支持按进程名覆盖；提权窗口自动降级复制提示。
- **企业管理与分发**：WiX 3.14 静默 MSI（含单卷 `app.cab`、策略注入 `POLICYFILE`、全机自启 `AUTOSTART=1`、原生 ICE 全检通过）+ 免安装便携 zip（`portable.txt`）+ 管理员策略锁定 `policy.json` + 首次启动向导与自动性能自检。

### 2.2 明确不做（v1.3.0 边界）

- 重度 AI 改写与生成任务（会议纪要、风格扩写、待办提炼、翻译、语音操控指令）。
- 键盘输入法与 TSF 候选框。
- 音视频文件离线转写、多说话人分离。
- 任何联网能力（云端识别、自动更新、遥测上报、账号同步）。
- macOS、Linux、移动端。

---

## 3. 运行环境与 5 条不可突破的安全硬约束

### 3.1 运行环境

| 项目 | 规格要求 |
| --- | --- |
| 操作系统 | Windows 10 21H2 及以上、Windows 11（64 位 `x64`） |
| 硬件基线 | 酷睿 i5（含 4 核老款）及以上，≥ 8 GB 内存，无独立显卡（纯 CPU 推理） |
| 网络要求 | 运行期与安装期均 100% 离线，安装包自带全部模型与运行库 |
| 发布形态 | `.NET 8.0.34` 自包含发布（`self-contained, win-x64`），客户端免装 .NET 与 VC 运行库 |
| 托管依赖 | **零外部 NuGet 依赖**（`SherpaOnnx` 与 `NAudio` 源码审计后内置于 `third_party/`） |

### 3.2 五条安全硬约束（Hard Constraints）

1. **HC-1 绝对无联网**：运行时禁止任何 `HttpClient`、`WebRequest`、`Socket`、本地 HTTP/RPC Server、遥测或更新代码；删除 `ggml-rpc.dll` 与 `llama-server.exe`；企业词库同步仅读本地路径或内网 UNC 共享文件；自动化测试每次构建扫描发布产物全部程序集，发现任何网络命名空间引用即构建失败。
2. **HC-2 商用许可合规**：所有随包代码与模型均为明确允许商用的许可证（MIT、Apache-2.0、经产品负责人书面确认商用的 FunASR Model License），全部登记在 `docs/THIRD_PARTY_NOTICES.md` 并随包附带许可原文。
3. **HC-3 零底层键盘钩子**：不安装 `WH_KEYBOARD_LL`，快捷键采用 ≤ 20 ms 间隔轮询 `GetAsyncKeyState` 实现，避免触发终端安全软件/杀软“键盘记录器”误报。
4. **HC-4 默认零隐私落盘**：默认不落盘录音音频与识别文本；光标上下文与最近一次未润色原稿仅驻留内存；历史记录默认关闭（关闭即刻删除 `history.json`）；日志严禁输出任何语音内容或识别文本。
5. **HC-5 最小权限运行**：日常使用全程普通标准用户权限运行（仅 MSI 按机安装阶段需要管理员权限）。

---

## 4. 用户流程与交互规范

### 4.1 核心交互流程

1. **按住说话（默认 `右 Ctrl`）**：≤ 150 ms 启动 16 kHz 录音；浮窗置顶但不抢焦点，显示麦克风与实时音量条（若安装了预览模型且自检通过则同步显示实时预览）。
2. **长段边说边处理**：单次口述超过 20 秒或出现明显停顿时，后台流水线自动对已说完的前序段做定稿识别与纠错润色，显著压缩松手后的等待时间。
3. **松开上屏**：浮窗依次提示“识别中”→“整理中”（进入 SFT 纠错时），经防翻车护栏、后置热词/规则保护与数字规整后直接输入当前光标处，随后浮窗自动消失。
4. **兜底与异常处理**：
   - 按住 < 300 ms：视为误触直接忽略；
   - 录音中按 `Esc`：立即取消本次录入；
   - 整段无人声（VAD 判定）：不触发识别，浮窗提示“没听到声音”；
   - 无可输入焦点或目标进程提权（管理员窗口）：自动写入剪贴板并提示“已复制，可直接粘贴”/“目标程序以管理员身份运行，请手动粘贴”；
   - 识别/整理中再次按下快捷键：立即启动下一段录音，按顺序依次上屏不丢字；
   - 纠错结果不合预期：右键托盘一键“复制最近一次未润色原稿”。
5. **连续输入模式**：300 ms 内双击快捷键进入，浮窗提示“连续输入中”，最长 5 分钟自动结束，或再按一次快捷键结束并上屏。

### 4.2 浮窗规范

- **窗口属性**：无边框 WPF 置顶窗（`Topmost`、`ShowActivated=false`、`WS_EX_NOACTIVATE`、`WS_EX_TOOLWINDOW`、`WS_EX_TRANSPARENT` 鼠标穿透、不占任务栏）。
- **定位策略**：优先通过 `GetGUIThreadInfo` 定位在文本插入点下方；浏览器/部分 WPS 场景取不到插入点时自动回退当前屏幕底部居中；适配 100%–200% 高分屏 DPI 与多显示器。

---

## 5. 全量功能需求规格

### 5.1 快捷键（FR-01 – FR-04）

- **FR-01**：默认 `RightCtrl`，支持切换为 `RightAlt`、`CapsLock`、`F1`–`F12`、`MouseX1`/`MouseX2`。
- **FR-02**：后台 ≤ 20 ms 轮询 `GetAsyncKeyState`（无键盘钩子）；`CapsLock` 作为快捷键时松开后自动还原原大小写状态。
- **FR-03**：区分长按（≥ 300 ms）与双击（两次按下间隔 ≤ 300 ms 进入连续模式）。
- **FR-04**：托盘支持“暂停 / 恢复”，暂停期间完全屏蔽快捷键。

### 5.2 音频采集与静音检测（FR-05 – FR-08）

- **FR-05**：`NAudio` 采集 16 kHz、单声道、16-bit PCM；支持指定麦克风或跟随系统默认设备，设备热插拔自动回切默认设备。
- **FR-06**：按下至开始采集 ≤ 150 ms；支持“保持麦克风打开（不存数据）”开关（`keepMicOpen`，默认关），解决部分蓝牙/USB 麦首字吞音。
- **FR-07**：`Silero VAD` 自动裁除首尾静音；纯静音不调用 ASR。
- **FR-08**：启动及录音前检测麦克风权限，被系统禁用时给出明确排障引导文案。

### 5.3 离线语音识别、边说边识别与光标上下文（FR-09 – FR-13）

- **FR-09**：统一 `IRecognizer` 抽象，已内置 `SenseVoiceRecognizer`（v1.3.0 `precision` 主力，自带 ITN 与标点）、`Qwen3AsrRecognizer`、`ZipformerCtcRecognizer`、`ParaformerRecognizer`，换模型不改业务代码。
- **FR-10**：长音频按 VAD 停顿切分为不超过 20 秒的片段逐段识别并智能拼接（区分自然停顿与强制切段逗号），60 秒连续口述不丢尾。
- **FR-11 / FR-12 / FR-13**：启动后后台加载并常驻内存；线程数默认 `min(物理核心数, 4)`；异步队列执行不阻塞 UI，失败仅记事件日志不含文本。
- **增量边说边识别（`incrementalRecognition`，默认开）**：录音超过停顿阈值时后台提前定稿前序段，松手仅处理尾段，策略可锁。
- **光标前文语境感知（`contextFromCursor`，默认开）**：录音启动时后台通过 Windows UI Automation 读取光标前最多 50 字（自动跳过密码框、纯内存不落盘），传给识别器或本地纠错模型辅助多音字/人名/承接语境判断，并内置模糊回声剥离算法（`StripEchoedContext`）防止模型重复输出前文。

### 5.4 性能自检与自动选型降级（FR-14、FR-37、FR-50）

- **FR-14**：首次启动通过独立子进程（`--selftest-model`）使用内置 10 秒测试音频实测已安装定稿模型耗时与 Private Bytes 峰值，按 `modelPriority` 选首个满足 `≤ 1.5 s` 且 `≤ 1.5 GB` 的模型。
- **FR-37**：若安装了实时预览模型（`full` 版），子进程（`--selftest-preview`）要求 2 线程 `RTF < 0.3` 且叠加峰值 `≤ 1.5 GB`，不达标自动关闭预览。
- **FR-50（v1.3.0 校准）**：子进程（`--selftest-polish`）实测 40 字口述润色中位数（门槛 `≤ 2.0 s`）与叠加常驻内存峰值：
  - 0.5B 轻量润色模型 + 快速档 ASR 内存上限 **`1,536 MB`**；
  - **v1.3.0 1.5B 高精度纠错模型**（`IsLargeModel = true`）及重型 ASR 组合内存上限 **`2,048 MB`**（为桌面 WPF 进程预留安全裕量，避免误降级）；
  - 超限时按“优先关实时预览保纠错 → 仍超限则关纠错回退纯规则”自动降级。

### 5.5 规则文本整理（FR-15 – FR-19）

- **FR-15**：三档整理强度（`raw` 原样仅热词 / `standard` 标准去独立语气词、合并口吃重复与重复标点 / `concise` 精简再去“那个、就是说、然后呢”）。
- **FR-16**：中文数字规整（`convertNumbers`，默认开）：开启 SenseVoice ITN 并用保守纯函数规则将日期/金额/百分比/带单位数量转为阿拉伯数字，保护“一个/第一/三点”等说法不误转。
- **FR-17 / FR-18 / FR-19**：中英数字间加空格开关（默认关，适配公文排版）、去句末句号开关（默认关）；内置 OpenCC 繁转简；全部文本规则为纯函数独立于 `VoiceInput.Text` 并具备全量单测。

### 5.6 离线语音专精纠错与轻度润色（FR-44 – FR-51，v1.3.0 核心升级）

- **FR-44 语义保真纠错边界**：覆盖 4 类改写——（1）去除口语冗余废话；（2）口误自纠（如“周三不对周四”→“周四”）；（3）**结合上下文修正同音字、多音字与金融/行业专词**；（4）补全自然标点与合理断句。严禁改变原意/肯定否定极性、严禁意译改写、严禁扩写或回答问句、严禁输出元回复前缀。
- **FR-45 进程内推理与模型协议自适配**：
  - 通过 `ITextPolisher` + P/Invoke 调用进程内 `llama.dll`（`llama.cpp b12921 win-cpu-x64`，零 Socket），贪心解码（`temp = 0`）保证输出稳定可复现；
  - `PolishModelCatalog` 按文件名自动识别 3 套 Prompt 协议（`AsrCorrectorSft` 专精纠错协议优先、`ChineseTextCorrection`、`GeneralInstruct`），`auto` 模式下优先加载 `qwen2.5-1.5b-asr-correct-q4_k_m.gguf`；
  - 1.5B 大模型单块上限收紧至 **90 字**（0.5B 为 160 字），确保长段切块与单次延迟稳定在可控范围内。
- **FR-46 短句分流与 CPU 加速（v1.3.0 默认 4 字）**：
  - 有效字符数 ≤ `polishShortTextThreshold`（**v1.3.0 默认调整为 `4` 字**，原 12 字）且无自纠信号词与密集口头禅（≥ 2 处）时 0 延迟直出；5–12 字中短句进入 SFT 纠错；
  - 预计算并复用 System Prompt KV Cache；默认开启查找式投机解码（`polishLookupDecoding = true`）加速 CPU 复写型生成。
- **FR-47 长段后台预润色**：长口述按停顿切段后在后台对前序段提前执行纠错润色，松开后仅处理尾段按序无缝拼接。
- **FR-48 六重确定性防翻车护栏（纯函数 < 5 ms）**：任一触发即丢弃模型输出并无感回退规则版：
  1. 长度比例熔断（`< 0.55×` 或 `> 1.25×`）；
  2. 元回复前缀/后缀拦截（如“整理后：”“好的，”等）；
  3. 问句防回答检测；
  4. 核心阿拉伯数字一致性校验（防数字幻觉与漏数）；
  5. 肯定/否定极性翻转拦截；
  6. **v1.3.0 语音保真防意译校验**（允许同音/近音改错，拦截无声学依据的同义改写/漂移）+ 超时熔断（默认 `4000 ms`）。
- **FR-49 后置热词与规则保护**：热词模糊纠偏与强制替换规则置于 SFT 纠错与护栏校验之后执行，并做二次护栏核验，兜底确保企业专词不被改偏。
- **FR-51 原稿兜底**：内存保留最近一次未润色规则原稿（不写盘、退出清零），托盘菜单一键复制。

### 5.7 三层热词与替换规则体系（FR-20 – FR-25，v1.3.0 增强）

- **FR-20 / v1.3.0 三层优先级合并**：**企业词库（只读，策略同步） > 个人词库（可编辑） > 随包内置默认行业词库（只读）**。
  - **随包内置默认热词**（`lexicon\default_hotwords.txt`）：v1.3.0 `precision` 版内置精选的 3 字及以上无歧义金融、财资与政企办公通用专词（覆盖信贷、存款、理财、结算、风险合规、司库管理与信息安全等领域术语）。
  - **防误替换原则**：刻意不将易碰撞的 2 字短词放入无上下文拼音替换表，避免对日常口语造成误替换；2 字专词由随包 1.5B SFT 模型结合语义上下文识别。
  - **可随时停用**：删除或清空程序目录 `lexicon\default_hotwords.txt` 即可自动停用内置词库，不干扰企业/个人词库。
- **FR-21 / FR-22 / FR-23**：UTF-8 一行一词（`#` 注释），强制替换规则为 `原词 = 目标词`（长词优先）；拼音模糊替换默认阈值 `0.85`，带常用词保护与英文字母前后缀约束，单字不参与模糊替换。
- **FR-24 / FR-25**：历史记录编辑改错后提示一键加入个人热词；目录监视 + 2 秒轮询保证 5 秒内热重载生效。

### 5.8 办公软件兼容上屏（FR-26 – FR-29）

- **FR-26 剪贴板粘贴（默认）**：STA 线程保存并完整恢复原剪贴板多格式内容（文本、RTF、HTML、图片、文件列表等，单份快照上限 128 MB），写入时附加 `ExcludeClipboardContentFromMonitorProcessing` / `CanIncludeInClipboardHistory` 标记避免污染 Windows 剪贴板历史；发送 `Ctrl+V` 等待 300 ms 后恢复原剪贴板。
- **FR-27 逐字输入（备选）**：`SendInput` + `KEYEVENTF_UNICODE` 逐字发送；支持在 `insertMethodByProcess` 按目标进程 `.exe` 单独配置（如特定旧版 OA 客户端强制走 `typing`）。
- **FR-28 / FR-29**：实时输入到当前焦点；检测到高权限（管理员）目标进程阻止 UIPI 输入时自动回退剪贴板并浮窗提示手动粘贴。

### 5.9 托盘、界面、历史与诊断（FR-30 – FR-35、FR-42 – FR-43）

- **FR-30 / FR-31**：托盘菜单含暂停/恢复、复制最近一次未润色原稿、热词、历史记录、设置、关于、退出；单页设置页覆盖全部核心项，策略锁定项置灰并标注“由管理员设置”；热词窗口顶部提示当前已加载的随包内置行业热词数量。
- **FR-32 / FR-33**：首次启动向导包含麦克风测试、性能自检、快捷键提示（可跳过）；开机自启默认写入当前用户 `HKCU\...\Run`（启动参数 `--autostart`，若用户关闭自启则静默退出）。
- **FR-34 / FR-35**：历史记录默认关闭，开启后仅存本机最近 200 条，关闭立即物理删除文件。
- **FR-42 / FR-43**：日志按天滚动保留 7 天，零文本泄露；“关于”页展示版本号、当前识别/润色模型、线程数、Lookup 加速状态与最近耗时。

### 5.10 企业管理与分发（FR-38 – FR-41）

- **FR-38**：`%ProgramData%\typeoffline\policy.json` 管理员策略文件（兼容旧版 `OfflineVoiceInput` 目录回退），优先级 `策略 > 用户配置 > 默认值`。
- **FR-39**：`enterpriseLexiconPath` / `enterpriseRulesPath` 支持本地或内网 UNC 路径，启动与每 N 分钟（默认 10 分钟）按修改时间同步到本地缓存；离线或路径不可达时无感复用缓存不弹窗。
- **FR-40 / FR-41**：WiX 3.14 按机安装到 `Program Files\typeoffline`（支持升级自动覆盖旧版 `UpgradeCode={8F2E3A71-5B4C-4D8E-9A1F-3C6B7D2E5F90}`、静默安装 `msiexec /i ... /qn`、策略导入 `POLICYFILE=<路径>`、全机开机自启 `AUTOSTART=1`；卸载删程序但保留用户词库与策略）；同步提供内置 `portable.txt` 的免安装便携 zip。

---

## 6. 技术架构与处理管线

### 6.1 模块架构与处理流程

```mermaid
flowchart LR
    HK["快捷键轮询\n(GetAsyncKeyState ≤20ms)"] --> MIC["NAudio 16kHz 采集\n(VoiceInput.Platform)"]
    MIC --> VAD["Silero VAD\n静音裁剪与停顿切段"]
    CTX["UIA 光标前文\n(≤50字, 纯内存)"] -.-> POL
    VAD --> ASR["SenseVoice Small int8\n(sherpa-onnx CPU)"]
    ASR --> ROUTER{"FR-46 短句分流\n≤4字且无自纠/密集冗余?"}
    ROUTER -- 是(直出) --> POST["FR-49 后置整理\n繁转简 + 三层热词\n+ 替换规则 + 数字/口语"]
    ROUTER -- 否(进入纠错) --> POL["Qwen2.5-1.5B SFT\n(进程内 llama.dll\nKV Cache + Lookup)"]
    POL --> GUARD{"FR-48 六重护栏\n长度/数字/极性/问句\n防意译/4s超时"}
    GUARD -- 通过 --> POST
    GUARD -- 拦截/超时 --> RULE["无感回退纯规则版\n(FR-51 保留原稿)"]
    RULE --> INS["双模兼容上屏\n剪贴板无损粘贴 / 逐字输入"]
    POST --> INS
```

### 6.2 工程与打包规格

| 工程模块 | 职责 |
| --- | --- |
| `VoiceInput.App` | WPF + WinForms 托盘主程序（产出 `typeoffline.exe`，含 `--selftest-*`、`--install-policy`、`--machine-autostart`、`--test-caret`、`--autostart` 子命令） |
| `VoiceInput.Core` | VAD、多模型 ASR、进程内 `LlamaTextPolisher`、边说边识别流水线、配置/策略、三层词库同步、性能自检 |
| `VoiceInput.Text` | 纯函数文本整理、保守数字规整、OpenCC 繁转简、拼音模糊热词、短句分流与六重防翻车护栏、CER 计算 |
| `VoiceInput.Platform` | Win32 快捷键轮询、NAudio 录音、剪贴板多格式保护、双模上屏、UIA 光标前文、开机自启 |
| `VoiceInput.Bench` | 基准压测、同音/润色专项评测、录音录制、连续 500 次稳定性压测工具 |
| `third_party/` | 源码内置 `SherpaOnnx v2.0.1`、`NAudio 2.2.1` 及全部第三方许可证原文（零 NuGet 依赖） |

| 打包规格（`-Edition`） | 内置模型与词库 | 适用场景 | 便携 zip 体积 |
| --- | --- | --- | --- |
| **`precision`（v1.3.0 默认）** | `Silero VAD` + `SenseVoice Small` + `Qwen2.5-1.5B SFT` + 行业通用默认热词 | **金融与政企高精度单机正式部署（推荐）** | **1,159.30 MB**（单卷 `app.cab`） |
| `official` | `Silero VAD` + `Qwen3-ASR` + `SenseVoice Small` + `Qwen2.5-0.5B` | 通用双 ASR 轻量润色版 | ~1.7 GB |
| `full` | 全部 4 个 ASR/预览模型 + `Silero VAD` + `Qwen2.5-0.5B` | 全量对比与实时预览体验版 | ~1,900 MB（3 卷 CAB） |

---

## 7. v1.3.0 自训纠错模型与量化规格

为解决通用 0.5B/1.5B 基座模型“容易意译改写、不认识行业及金融专词、口误自纠率偏低”的痛点，v1.3.0 基于 `Qwen/Qwen2.5-1.5B-Instruct`（Apache-2.0）完成了领域专精微调与量化：

- **防泄漏数据集构建（`training/build_dataset.py`）**：覆盖同音/近音错字、多音字、口语冗余、口误自纠、中英混排、数字标点、防意译恒等保持样本，以及金融/财资与政企办公专业语料（开源仓库提供通用脱敏版本）。
- **训练与量化参数**：NVIDIA L4 GPU **全精度 BF16 LoRA**（2 epochs），合并权重后基于中文语料执行 **32-chunk Importance Matrix（iMatrix）+ `Q4_K_M` 量化**，导出 `qwen2.5-1.5b-asr-correct-q4_k_m.gguf`（`940.37 MB`，SHA-256 `9fa2e1b5719ffef8f1a955292d0683b99143ef79cd9458374ccdbb5a7932b230`）。
- **四套留出集纯 CPU 实测结果（i5-1135G7，4 线程，Lookup=on）**：
  1. **30 句盲测同音/多音/专词/语境**：整句通过 **`23/30 (76.7%)`**，CER **`8.06% → 2.63%`**（-67%），`fallback = 0/30`，中位 `626 ms`（P90 `748 ms`）。
  2. **100 句扩展留出测试**：整句通过 **`96/100 (96.0%)`**，CER **`3.51% → 0.19%`**（-95%），多音字/专词/语境/防意译均为 **100%**，`fallback = 0/100`。
  3. **50 句金融行业专词留出测试（零热词纯模型）**：较基座 1.5B 从 `6/50 (12.0%)`（CER `10.15%`）跃升至 **`38/50 (76.0%)`**（CER `1.68%`），信贷 `10/10 (100%)`、理财 `7/8 (87.5%)`、存款 `6/8 (75.0%)`、保持句 `3/3 (100%)`。
  4. **40 句 M0 润色基准**：口误自纠 **`14/15 (93.3%)`**（较 0.5B 基座 46.7% 翻倍），问句回答/数字误改/热词误改全 **`0/0/0`**，40 字 `0.915 s`、150 字 `3.500 s`。

---

## 8. 验收记录与正式交付物

### 8.1 自动化与发布态验收（均已通过）

- **编译**：`typeoffline.sln` Release **0 警告，0 错误**。
- **单元测试**：`VoiceInput.Text.Tests` **115/115**（含 156 条内置金融热词零误替换与 4 字短句分流）；`VoiceInput.Core.Tests` **56/56**（含三层词库优先级合并、1.5B 内存上限与端到端管线测试）。
- **零联网安全审计**：`NoNetworkTests.HC1_NoNetworkReferences` 扫描已发布 `dist\typeoffline` 共 **30 个程序集，0 违规**；禁用原生文件（`ggml-rpc.dll` / `llama-server.exe`）计数 **`0`**。
- **原生 WiX MSI 校验**：WiX 3.14 `light.exe` 原生 ICE 校验 **0 错误**；`verify_msi` 通过（**530 个文件**，`RemoveExistingProducts=1401`，代码页 `936`，GBK 中文无乱码）。
- **无全局 `.NET` 自包含冒烟**（`DOTNET_ROOT=""`、`DOTNET_MULTILEVEL_LOOKUP=0`）：
  - `VoiceInput.Bench.exe hwinfo`：退出码 `0`（内置 `.NET 8.0.34`）；
  - `typeoffline.exe --selftest-model sensevoice-small`：退出码 `0`，加载 `1.62 s`，10 秒音频 **`0.410 s`**，峰值 **`359.6 MB`**；
  - `typeoffline.exe --selftest-polish qwen2.5-1.5b-asr-correct-q4_k_m sensevoice-small none 4`：退出码 `0`，加载 `3.25 s`，40 字中位 **`0.708 s`**，叠加峰值 **`1,431.4 MB`**。

### 8.2 正式交付物清单（`dist/SHA256SUMS-1.3.0.txt`）

| 交付文件 | 大小 | SHA-256 |
| --- | --- | --- |
| `dist/typeoffline-1.3.0-win-x64-portable.zip` | 1,159.30 MB | `63d8310b1a6e387eb61b53abcc119aabe9209eca847244a26331a2a1814a4a4d` |
| `dist/typeoffline-1.3.0-win-x64.msi` | 0.20 MB | `a17b6db48959a9ce027577ad9a5eb8a3766d08c894edf55ddef01a67273f86c7` |
| `dist/app.cab` | 1,156.19 MB | `86a479880726c0ce3b4e9c80115ac110a6ee794a2da13c3d58dcdac8278bd5d4` |

---

## 9. 目录位置、配置与策略格式（v1.3.0 现行规范）

### 9.1 目录与文件位置

> 当程序目录存在 `portable.txt`（免安装便携版）或设置了环境变量 `OVI_DATA_ROOT` 时，以下用户/策略目录全部收敛至程序目录 `data\` 下。

| 文件 | 默认安装版位置 |
| --- | --- |
| 用户配置 | `%AppData%\typeoffline\config.json` |
| 个人热词 | `%AppData%\typeoffline\hotwords.txt` |
| 个人替换规则 | `%AppData%\typeoffline\rules.txt` |
| 随包内置默认热词（v1.3.0） | `<安装目录>\lexicon\default_hotwords.txt`（只读，删除即停用） |
| 管理员策略 | `%ProgramData%\typeoffline\policy.json` |
| 企业词库本地缓存 | `%LocalAppData%\typeoffline\cache\` |
| 历史记录（默认关闭） | `%LocalAppData%\typeoffline\history.json` |
| 日志（保留 7 天，无内容） | `%LocalAppData%\typeoffline\logs\` |

### 9.2 用户配置 `config.json`（v1.3.0 默认值）

```json
{
  "hotkey": "RightCtrl",
  "microphone": "default",
  "model": "auto",
  "modelPriority": ["qwen3-asr-0.6b", "sensevoice-small", "zipformer-ctc-zh"],
  "numThreads": 0,
  "cleanupLevel": "standard",
  "convertNumbers": true,
  "spaceBetweenCjkAndLatin": false,
  "removeTrailingPeriod": false,
  "insertMethod": "clipboard",
  "insertMethodByProcess": {},
  "fuzzyThreshold": 0.85,
  "keepMicOpen": false,
  "previewEnabled": "auto",
  "polishEnabled": "auto",
  "polishModel": "auto",
  "polishShortTextThreshold": 4,
  "polishTimeoutMs": 4000,
  "polishLookupDecoding": true,
  "incrementalRecognition": true,
  "contextFromCursor": true,
  "historyEnabled": false,
  "startWithWindows": true
}
```

### 9.3 管理员策略 `policy.json` 示例

```json
{
  "locked": ["historyEnabled"],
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

---

## 10. 已知边界与下一版（v1.4.0）规划建议

### 10.1 当前已知边界与待办

1. **待人工真机验证项**：按 `docs/MANUAL_TEST.md` 在干净 Win10/11 及实际内网办公软件（公文系统、OA、企业微信、WPS、终端杀软）完成人工验收；正式对外大规模分发前按需接入企业代码签名证书（构建脚本已预留 `-SignCertPfx` / `-SignCertSha1`）。
2. **非传统模糊声母近音词与长尾新专词**：如 `司库`（`sī kù`）被听成 `私募`（`sī mù`）等跨声母近音错误，且词条尚未进入训练语料/内置热词时，当前只能通过“替换规则”或人工补充词条解决；传统拼音模糊替换对非模糊声母（`k/m`）仍采用严格否决。
3. **个人历史用词尚未自动参与纠错**：当前出于隐私默认不留痕，未将用户历史高频专词自动反馈给纠错环节。

### 10.2 v1.4.0 重点演进建议（100% 纯本地离线）

1. **长词同韵单字容错（热词引擎升级）**：对 ≥ 4 字专词（例如 8 字中 7 字一致、仅 1 字同韵异声母 `kù/mù`）放宽单音节一票否决，提升长专词纠偏命中率且保持零误替换。
2. **可选“本地个人词频记忆”（对标云端越用越准，零上云）**：新增默认关闭的可选开关，开启后本机从用户历史输入与改错中提取高频专词并建立本地拼音/同韵倒排索引。
3. **动态候选热词 RAG 注入本地 1.5B 模型**：推理前按拼音/同韵从“企业词库 + 个人词库 + 本地高频专词”动态召回 Top-5 候选词送入纠错模型，实现“用户说过或改过一次，后续同音/近音稳定命中”。
4. **行业词库与 SFT 迭代**：扩充央国企**司库体系、国资监管、财资管理**及更多银行对公/零售业务长尾术语至词库与二期微调数据。
