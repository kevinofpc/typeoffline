using System.Globalization;
using System.Text;
using VoiceInput.Text;

namespace VoiceInput.Core;

/// <summary>v2.1.0 免按模式流式上屏策略。</summary>
public enum StreamingInputMode
{
    /// <summary>关闭流式上屏，全部说完后统一识别输出。</summary>
    Off,
    /// <summary>方案一：意群/短句停顿即精准成稿直出（绝对零回删，全软件兼容）。</summary>
    Segment,
    /// <summary>方案二（推荐）：第一轨流式意群平滑出字 + 第二轨句末五重安全锁 LCP 静默二修；特殊软件或无流式模型时自动降级为方案一。</summary>
    Dual,
}

/// <summary>v2.1.0 本次流式会话实际运行轨道（由配置、模型状态与目标软件安全评估共同决定）。</summary>
public enum EffectiveStreamingTrack
{
    Disabled,
    /// <summary>方案一：短句停顿零回删直出。</summary>
    SegmentDirect,
    /// <summary>方案二：第一轨流式初稿 + 第二轨静默差量二修。</summary>
    DualTrack,
}

/// <summary>光标内容校验状态（五重安全锁之锁 2）。</summary>
public enum CaretVerifyStatus
{
    /// <summary>UIA 读取成功且光标前文本与已上屏初稿完全一致。</summary>
    VerifiedMatch,
    /// <summary>UIA 读取成功但光标前文本不匹配（用户移动了光标或手动编辑过）。</summary>
    VerifiedMismatch,
    /// <summary>目标控件不支持 UIA 文本读取（如微信自绘输入框），转由零键鼠干预锁 + 严格字数上限兜底。</summary>
    Unavailable,
}

/// <summary>LCP 差量修正计划（纯函数输出）。</summary>
public sealed record StreamingDiffPlan(
    int CommonPrefixChars,
    int BackspaceCount,
    string AppendText,
    bool IsNoOp,
    bool BlockedByLimit = false)
{
    public bool NeedsBackspace => BackspaceCount > 0;
}

/// <summary>五重安全锁校验输入快照。</summary>
public sealed record StreamingSafetyCheck(
    bool SameForegroundWindow,
    bool HasInputFocus,
    bool IsElevatedTarget,
    bool IsContinuousMode,
    bool AnyModifierHeld,
    bool UserIntervened,
    bool IsUnsafeProcess,
    CaretVerifyStatus CaretStatus,
    int PlannedBackspaces);

/// <summary>五重安全锁校验结论。</summary>
public sealed record StreamingSafetyDecision(bool AllowCorrection, string Reason);

/// <summary>
/// v2.1.0 意群稳定缓冲器（Local Agreement + 词组批量输出）：
/// 1) 两帧一致才视为稳定（消除流式解码尾字抖动）；
/// 2) 按 2+ 字中文词组、标点边界或超时兜底批量吐字，避免单字蹦跳；
/// 3) 第一轨严格只追加不回删，彻底杜绝说话过程中的光标闪烁与文字回跳。
/// </summary>
public sealed class PhraseStabilizer
{
    public int MinBatchChars { get; init; } = 2;
    public int FlushStaleMs { get; init; } = 450;

    private string _lastHypothesis = "";
    private string _emitted = "";
    private long _lastEmitMs = -1;

    public string EmittedText => _emitted;

    public void Reset()
    {
        _lastHypothesis = "";
        _emitted = "";
        _lastEmitMs = -1;
    }

    /// <summary>
    /// 喂入新一帧流式解码假设，返回本次应当追加上屏的稳定意群增量（空串表示暂缓输出）。
    /// </summary>
    public string Feed(string? rawHypothesis, long nowMs, bool forceFlush = false)
    {
        var hyp = NormalizePartial(rawHypothesis);
        if (hyp.Length == 0)
            return "";

        // 两帧公共前缀（Local Agreement）：首次无历史假设时，除非 forceFlush 否则等待下一帧确认稳定
        string stable;
        if (forceFlush)
        {
            stable = hyp;
        }
        else if (_lastHypothesis.Length == 0)
        {
            _lastHypothesis = hyp;
            if (_lastEmitMs < 0) _lastEmitMs = nowMs;
            return "";
        }
        else
        {
            int agree = CommonPrefixLength(_lastHypothesis, hyp);
            stable = hyp[..agree];
        }
        _lastHypothesis = hyp;

        // 严格保证只追加不回删：稳定串必须以已上屏内容为前缀
        if (!stable.StartsWith(_emitted, StringComparison.Ordinal))
        {
            // 若解码器局部重排导致不再共享完整前缀，暂停追加，等待句末第二轨统一校准
            return "";
        }

        if (stable.Length <= _emitted.Length)
            return "";

        var delta = stable[_emitted.Length..];
        if (_lastEmitMs < 0) _lastEmitMs = nowMs;
        long sinceEmit = Math.Max(0, nowMs - _lastEmitMs);

        bool hasBoundary = delta.Length > 0 && IsPhraseBoundary(delta[^1]);
        bool shouldFlush = forceFlush
                           || delta.Length >= MinBatchChars
                           || hasBoundary
                           || (sinceEmit >= FlushStaleMs && delta.Length >= 1);

        if (!shouldFlush)
            return "";

        // 若末尾是半个英文单词且非强制冲刷，等待空格或下一帧（避免英文单词被拆开闪烁）
        if (!forceFlush && delta.Length >= 1 && IsAsciiLetter(delta[^1]) && stable.Length == hyp.Length && sinceEmit < FlushStaleMs)
        {
            int lastNonLetter = delta.Length - 1;
            while (lastNonLetter >= 0 && IsAsciiLetter(delta[lastNonLetter])) lastNonLetter--;
            if (lastNonLetter < 0) return "";
            delta = delta[..(lastNonLetter + 1)];
            if (delta.Length == 0) return "";
        }

        _emitted += delta;
        _lastEmitMs = nowMs;
        return delta;
    }

    private static string NormalizePartial(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = ChineseScript.ToSimplified(raw.Trim());
        // 清理多余连续空白，保留中英文自然空格
        var sb = new StringBuilder(s.Length);
        bool prevSpace = false;
        foreach (char c in s)
        {
            if (char.IsControl(c)) continue;
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace && sb.Length > 0) sb.Append(' ');
                prevSpace = true;
            }
            else
            {
                sb.Append(c);
                prevSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    private static bool IsPhraseBoundary(char c) =>
        c is '，' or '。' or '？' or '！' or '、' or '；' or '：' or ',' or '.' or '?' or '!' or ' ';

    private static bool IsAsciiLetter(char c) => (c is >= 'a' and <= 'z') || (c is >= 'A' and <= 'Z');

    public static int CommonPrefixLength(string a, string b)
    {
        int n = Math.Min(a.Length, b.Length);
        int i = 0;
        while (i < n && a[i] == b[i]) i++;
        // 不截断 UTF-16 代理对中间
        if (i > 0 && i < a.Length && char.IsHighSurrogate(a[i - 1])) i--;
        return i;
    }
}

/// <summary>
/// v2.1.0 LCP 最长公共前缀差量规划器（纯函数）：
/// 计算将输入框内已写入的初稿 <paramref name="emittedDraft"/> 静默校准为 <paramref name="calibratedFinal"/>
/// 所需的最小回删步数与追加文本，并施加最大回删幅度熔断保护。
/// </summary>
public static class StreamingDiffPlanner
{
    /// <summary>UIA 实测核验通过时允许的单句最大回删字符数。</summary>
    public const int MaxVerifiedBackspaceElements = 28;
    /// <summary>控件不支持 UIA 读回（如微信自绘框）时更保守的最大回删字符数。</summary>
    public const int MaxUnverifiedBackspaceElements = 16;

    public static StreamingDiffPlan Plan(string? emittedDraft, string? calibratedFinal, int maxBackspaceElements = MaxVerifiedBackspaceElements)
    {
        var draft = emittedDraft ?? "";
        var final = calibratedFinal ?? "";

        int lcp = PhraseStabilizer.CommonPrefixLength(draft, final);
        var tailToDelete = draft[lcp..];
        var tailToAppend = final[lcp..];
        int backspaces = CountTextElements(tailToDelete);

        if (backspaces == 0 && tailToAppend.Length == 0)
            return new(lcp, 0, "", IsNoOp: true);

        if (backspaces > Math.Max(0, maxBackspaceElements))
            return new(lcp, backspaces, tailToAppend, IsNoOp: false, BlockedByLimit: true);

        return new(lcp, backspaces, tailToAppend, IsNoOp: false, BlockedByLimit: false);
    }

    /// <summary>按用户感知字符（TextElement / 代理对整体计 1）统计 Windows 退格键次数。</summary>
    public static int CountTextElements(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        return new StringInfo(s).LengthInTextElements;
    }

    /// <summary>
    /// 计算跨段流式上屏的衔接文本：避免聊天/无句末句号模式下两段直接粘连（如“核对报表”+“明天开会”→补“，”）。
    /// </summary>
    public static string FormatNextSegmentJoin(string previousEmitted, string nextSegment, PunctuationMode punctMode, InputScene scene)
    {
        if (string.IsNullOrEmpty(nextSegment)) return "";
        if (string.IsNullOrEmpty(previousEmitted)) return nextSegment;

        char prev = previousEmitted[^1];
        char next = nextSegment[0];
        if (CharUtil.IsPunct(prev) || char.IsWhiteSpace(prev) || CharUtil.IsPunct(next) || char.IsWhiteSpace(next))
            return nextSegment;

        bool spaceMode = punctMode == PunctuationMode.SpaceInstead ||
                         (punctMode == PunctuationMode.SceneAuto && scene == InputScene.Spreadsheet);
        if (spaceMode)
            return " " + nextSegment;

        if (CharUtil.IsLatinOrDigit(prev) && CharUtil.IsLatinOrDigit(next))
            return " " + nextSegment;

        // 聊天场景省去句末句号后，连续说下一句自然补一个逗号防止词语粘连
        return "，" + nextSegment;
    }
}

/// <summary>
/// v2.1.0 五重安全锁与进程降级策略（纯函数，零外部依赖）：
/// 1) 进程黑名单：Excel/表格、终端、远程桌面禁用退格回改，自动降级为方案一零回删直出；
/// 2) 句末二修五重门控：窗口锁 + 光标/内容锁 + 零键鼠干预锁 + 幅度熔断锁 + 模式/修饰键锁。
/// </summary>
public static class StreamingSafetyPolicy
{
    private static readonly HashSet<string> BackspaceUnsafeProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        // 电子表格（非编辑态退格直接清空整格）
        "excel.exe", "et.exe", "scalc.exe",
        // 终端与 SSH 工具（退格易破坏命令行/远程会话缓冲）
        "cmd.exe", "powershell.exe", "pwsh.exe", "windowsterminal.exe", "conhost.exe",
        "mintty.exe", "putty.exe", "xshell.exe", "xshellcore.exe", "mobaxterm.exe", "securecrt.exe", "tabby.exe", "wezterm-gui.exe",
        // 远程桌面与虚拟桌面客户端（远程输入延迟下退格易错位）
        "mstsc.exe", "vmware-view.exe", "wfica32.exe", "todesk.exe", "sunloginclient.exe", "anydesk.exe", "rustdesk.exe",
    };

    /// <summary>判断目标进程是否禁止使用退格回改（禁止时自动降级为方案一零回删分段直出）。</summary>
    public static bool IsBackspaceUnsafeProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        var exe = Path.GetFileName(processName.Trim());
        if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) exe += ".exe";
        return BackspaceUnsafeProcesses.Contains(exe);
    }

    /// <summary>在免按录音启动时决策本次会话实际使用的流式轨道。</summary>
    public static EffectiveStreamingTrack ResolveTrack(
        StreamingInputMode configuredMode,
        bool isContinuousMode,
        bool hasStreamingModel,
        bool hasInputFocus,
        bool isElevatedTarget,
        string? processName)
    {
        // 锁 5：仅在免按连续模式生效（长按模式保持松手即出，规避修饰键与 F1 连发冲突）
        if (!isContinuousMode || configuredMode == StreamingInputMode.Off)
            return EffectiveStreamingTrack.Disabled;
        if (!hasInputFocus || isElevatedTarget)
            return EffectiveStreamingTrack.Disabled;

        if (configuredMode == StreamingInputMode.Segment)
            return EffectiveStreamingTrack.SegmentDirect;

        // Dual 模式：无流式模型或处于表格/终端/远程桌面时，自动无感降级为方案一零回删分段直出
        if (!hasStreamingModel || IsBackspaceUnsafeProcess(processName))
            return EffectiveStreamingTrack.SegmentDirect;

        return EffectiveStreamingTrack.DualTrack;
    }

    /// <summary>评估五重安全锁是否放行一次第二轨差量校准操作。</summary>
    public static StreamingSafetyDecision EvaluateCorrection(StreamingSafetyCheck c)
    {
        // 锁 5：模式与修饰键锁
        if (!c.IsContinuousMode) return new(false, "not_continuous_mode");
        if (c.AnyModifierHeld) return new(false, "modifier_held");

        // 锁 1：前台窗口与权限锁
        if (!c.SameForegroundWindow) return new(false, "window_changed");
        if (!c.HasInputFocus) return new(false, "no_focus");
        if (c.IsElevatedTarget) return new(false, "elevated_target");

        // 纯追加（0 退格）只要窗口锁与模式锁满足即绝对安全
        if (c.PlannedBackspaces <= 0)
            return new(true, "append_only");

        // 锁 3：高风险进程黑名单锁
        if (c.IsUnsafeProcess) return new(false, "unsafe_process");

        // 锁 2：光标内容校验锁 + 零键鼠干预锁
        if (c.UserIntervened) return new(false, "user_intervened");
        if (c.CaretStatus == CaretVerifyStatus.VerifiedMismatch) return new(false, "caret_mismatch");

        // 锁 4：回删幅度熔断锁（UIA 核验通过放宽至 28 字；不可读 UIA 时严控 16 字）
        int limit = c.CaretStatus == CaretVerifyStatus.VerifiedMatch
            ? StreamingDiffPlanner.MaxVerifiedBackspaceElements
            : StreamingDiffPlanner.MaxUnverifiedBackspaceElements;
        if (c.PlannedBackspaces > limit)
            return new(false, $"backspace_limit_exceeded:{c.PlannedBackspaces}>{limit}");

        return new(true, c.CaretStatus == CaretVerifyStatus.VerifiedMatch ? "verified_replace" : "guarded_replace");
    }

    /// <summary>校验 UIA 读回的光标前文本末尾是否与已写入初稿一致。</summary>
    public static CaretVerifyStatus VerifyCaretSuffix(string? caretBeforeText, bool uiaReadable, string? expectedDraft)
    {
        if (!uiaReadable) return CaretVerifyStatus.Unavailable;
        if (string.IsNullOrEmpty(expectedDraft)) return CaretVerifyStatus.VerifiedMatch;
        var before = caretBeforeText ?? "";
        if (before.EndsWith(expectedDraft, StringComparison.Ordinal))
            return CaretVerifyStatus.VerifiedMatch;
        // 兼容个别编辑器将尾空格吞并或转换普通空白的情况
        var normBefore = before.Replace('\u00A0', ' ');
        var normDraft = expectedDraft.Replace('\u00A0', ' ');
        if (normBefore.EndsWith(normDraft, StringComparison.Ordinal))
            return CaretVerifyStatus.VerifiedMatch;
        return CaretVerifyStatus.VerifiedMismatch;
    }
}
