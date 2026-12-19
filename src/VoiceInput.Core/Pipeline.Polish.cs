using System.Diagnostics;
using VoiceInput.Text;

namespace VoiceInput.Core;

public sealed partial class RecognitionPipeline
{
    /// <summary>
    /// FR-47 长段口述流水线后台预润色：将 acc 中尚未润色的已定稿前序段合并并执行轻度润色。
    /// 若中途收到取消信号（用户刚好松开快捷键），不提交 PrePolishedTextCount，交由松开后的 Compose 统一处理，保证不丢字不乱序。
    /// </summary>
    public bool PrePolishPending(RecognizedParts acc, CancellationToken ct, string context = "")
    {
        if (!CanPolish || ct.IsCancellationRequested || acc.Texts.Count <= acc.PrePolishedTextCount) return false;
        int start = acc.PrePolishedTextCount;
        int count = acc.Texts.Count - start;
        var sliceTexts = acc.Texts.GetRange(start, count);
        var sliceJoins = acc.Joins.GetRange(start, count);
        var leading = start == 0 ? JoinKind.Natural : sliceJoins[0];
        sliceJoins[0] = JoinKind.Natural;
        var segRaw = ChineseScript.ToSimplified(JoinSegments(sliceTexts, sliceJoins));
        if (string.IsNullOrWhiteSpace(segRaw))
        {
            acc.PrePolishedTextCount = acc.Texts.Count;
            return false;
        }
        // v1.7.0 G-01：后台预润色延迟执行最终分段与标点收口，待整段拼接完成后在 Compose 统一收口，防止跨段标点/分段不一致
        var seg = PolishSegmentInternal(segRaw, ct, onPolishing: null, context, deferFinalFormat: true, InputScene.General, acc.AcousticCandidates, out bool cancelled);
        if (cancelled || ct.IsCancellationRequested) return false;
        acc.PrePolished.Add(new PrePolishedSegment
        {
            RawSegment = segRaw,
            RuleText = seg.RuleText,
            FinalText = seg.FinalText,
            Join = leading,
            Applied = seg.Applied,
            Fallback = seg.Fallback,
            Note = seg.Note,
            PolishMs = seg.PolishMs,
            PostMs = seg.PostMs,
            Replacements = seg.Replacements,
        });
        acc.PrePolishedTextCount = acc.Texts.Count;
        acc.BackgroundPolishMs += seg.PolishMs;
        return true;
    }

    /// <summary>拼接各段并做轻度润色、热词替换和文本整理（PRD 6.3 第 5–7 步），生成最终结果。</summary>
    public RecognitionResult Compose(RecognizedParts acc, int audioSamples, CancellationToken ct = default, Action? onPolishing = null, string context = "", InputScene scene = InputScene.General)
    {
        if (acc.Chunks == 0 || acc.Texts.Count == 0)
            return new RecognitionResult
            {
                Status = RecognitionStatus.NoSpeech,
                AudioSeconds = audioSamples / 16000.0,
                VadMs = acc.VadMs,
                AsrMs = acc.AsrMs,
                RejectedBySpeaker = acc.SpeakerRejectedChunks > 0 && acc.Texts.Count == 0,
                FilteredChunks = acc.FilteredChunks,
            };
        // Qwen3-ASR 偶尔输出繁体字：统一转成简体（不改动本来就是简体的字）
        var raw = ChineseScript.ToSimplified(JoinSegments(acc.Texts, acc.Joins));
        var post = _post;
        var polisher = _polisher;
        var pcfg = _polishConfig;

        // 情况 A：未开启轻度润色且没有后台预润色段 → 纯规则直出（零额外开销）
        if (acc.PrePolished.Count == 0 && (polisher == null || !pcfg.Enabled || post.Options.Cleanup == CleanupLevel.Raw))
        {
            var sw = Stopwatch.StartNew();
            var reps = new List<HotwordReplacement>();
            var core = post.ProcessCore(raw, reps);
            if (post.Options.Cleanup != CleanupLevel.Raw)
                core = ContextualConfusableResolver.Resolve(core, context);
            var final = post.FinalizeFormatting(core, scene);
            string note = polisher == null || !pcfg.Enabled ? "disabled" : "raw_mode";
            return new RecognitionResult
            {
                Status = final.Length == 0 ? RecognitionStatus.NoSpeech : RecognitionStatus.Ok,
                RawText = raw,
                RuleDraftText = final,
                FinalText = final,
                AudioSeconds = audioSamples / 16000.0,
                SpeechSeconds = acc.SpeechSeconds,
                Chunks = acc.Chunks,
                VadMs = acc.VadMs,
                AsrMs = acc.AsrMs,
                PostMs = sw.Elapsed.TotalMilliseconds,
                PolishNote = note,
                Replacements = reps,
            };
        }

        // 情况 B：无后台预润色，直接对整段做分流 + 轻度润色 + FR-48 护栏 + FR-49 后置热词整理 + 统一版式收口
        if (acc.PrePolished.Count == 0)
        {
            var seg = PolishSegmentInternal(raw, ct, onPolishing, context, deferFinalFormat: false, scene, acc.AcousticCandidates, out _);
            return new RecognitionResult
            {
                Status = seg.FinalText.Length == 0 ? RecognitionStatus.NoSpeech : RecognitionStatus.Ok,
                RawText = raw,
                RuleDraftText = seg.RuleText,
                FinalText = seg.FinalText,
                AudioSeconds = audioSamples / 16000.0,
                SpeechSeconds = acc.SpeechSeconds,
                Chunks = acc.Chunks,
                VadMs = acc.VadMs,
                AsrMs = acc.AsrMs,
                PolishMs = seg.PolishMs,
                PostMs = seg.PostMs,
                PolishApplied = seg.Applied,
                PolishFallback = seg.Fallback,
                PolishNote = seg.Note,
                Replacements = seg.Replacements,
            };
        }

        // 情况 C（FR-47）：前序段已在说话时完成后台预润色，松开后只处理尾段并按原顺序拼接，最后统一执行分段与场景化标点收口（v1.7.0 / v2.0.0）
        var finalParts = new List<string>(acc.PrePolished.Count + 1);
        var finalJoins = new List<JoinKind>(acc.PrePolished.Count + 1);
        var allReps = new List<HotwordReplacement>();
        bool anyApplied = false;
        bool anyFallback = false;
        string? lastNote = null;
        double tailPolishMs = 0;
        double tailPostMs = 0;

        foreach (var pre in acc.PrePolished)
        {
            if (pre.FinalText.Length > 0)
            {
                finalParts.Add(pre.FinalText);
                finalJoins.Add(pre.Join);
            }
            allReps.AddRange(pre.Replacements);
            anyApplied |= pre.Applied;
            anyFallback |= pre.Fallback;
            if (!string.IsNullOrEmpty(pre.Note)) lastNote = pre.Note;
        }

        if (acc.PrePolishedTextCount < acc.Texts.Count)
        {
            int start = acc.PrePolishedTextCount;
            int count = acc.Texts.Count - start;
            var tailTexts = acc.Texts.GetRange(start, count);
            var tailJoins = acc.Joins.GetRange(start, count);
            var tailLead = tailJoins[0];
            tailJoins[0] = JoinKind.Natural;
            var tailRaw = ChineseScript.ToSimplified(JoinSegments(tailTexts, tailJoins));
            if (!string.IsNullOrWhiteSpace(tailRaw))
            {
                var tailSeg = PolishSegmentInternal(tailRaw, ct, onPolishing, context, deferFinalFormat: true, scene, acc.AcousticCandidates, out _);
                if (tailSeg.FinalText.Length > 0)
                {
                    finalParts.Add(tailSeg.FinalText);
                    finalJoins.Add(tailLead);
                }
                allReps.AddRange(tailSeg.Replacements);
                anyApplied |= tailSeg.Applied;
                anyFallback |= tailSeg.Fallback;
                if (!string.IsNullOrEmpty(tailSeg.Note)) lastNote = tailSeg.Note;
                tailPolishMs += tailSeg.PolishMs;
                tailPostMs += tailSeg.PostMs;
            }
        }

        var swRule = Stopwatch.StartNew();
        var fullRuleDraft = post.Process(raw, scene: scene);
        var composedFinal = post.FinalizeFormatting(JoinSegments(finalParts, finalJoins), scene);
        tailPostMs += swRule.Elapsed.TotalMilliseconds;

        return new RecognitionResult
        {
            Status = composedFinal.Length == 0 ? RecognitionStatus.NoSpeech : RecognitionStatus.Ok,
            RawText = raw,
            RuleDraftText = fullRuleDraft,
            FinalText = composedFinal,
            AudioSeconds = audioSamples / 16000.0,
            SpeechSeconds = acc.SpeechSeconds,
            Chunks = acc.Chunks,
            VadMs = acc.VadMs,
            AsrMs = acc.AsrMs,
            PolishMs = tailPolishMs,
            PostMs = tailPostMs,
            PolishedChunksWhileSpeaking = acc.PrePolished.Count,
            PolishApplied = anyApplied,
            PolishFallback = anyFallback,
            PolishNote = anyFallback ? (lastNote ?? "fallback") : anyApplied ? "applied" : (lastNote ?? "short_direct"),
            Replacements = allReps,
        };
    }

    private sealed record SegmentPolishOutcome(
        string RuleText,
        string FinalText,
        bool Applied,
        bool Fallback,
        string Note,
        double PolishMs,
        double PostMs,
        List<HotwordReplacement> Replacements);

    /// <summary>
    /// 对单段原文执行：FR-46 分流 → FR-45 本地轻度润色 → FR-48 护栏校验 → FR-49 热词/规则/数字核心整理 → 二次护栏校验（含 G-01 热词精准锚定回写）→ 统一版式收口。
    /// </summary>
    private SegmentPolishOutcome PolishSegmentInternal(
        string segRaw,
        CancellationToken ct,
        Action? onPolishing,
        string context,
        bool deferFinalFormat,
        InputScene scene,
        IReadOnlyList<string>? acousticCandidates,
        out bool cancelled)
    {
        cancelled = false;
        var post = _post;
        var polisher = _polisher;
        var pcfg = _polishConfig;
        var hotwords = _hotwords;

        // v2.0.0 先修复明显的停顿错断句号，使分流判断与 1.5B 看到更连贯的语意结构
        var repairedRaw = post.Options.Cleanup == CleanupLevel.Raw ? segRaw : SemanticPunctuationRepair.Repair(segRaw);

        var swPost = Stopwatch.StartNew();
        var ruleReps = new List<HotwordReplacement>();
        var rawRuleCore = post.ProcessCore(repairedRaw, ruleReps);
        bool ruleConfusableResolved = false;
        var ruleCore = post.Options.Cleanup == CleanupLevel.Raw
            ? rawRuleCore
            : ContextualConfusableResolver.Resolve(rawRuleCore, context, out ruleConfusableResolved);
        var rawRuleFinal = deferFinalFormat ? rawRuleCore : post.FinalizeFormatting(rawRuleCore, scene);
        var ruleFinal = deferFinalFormat ? ruleCore : post.FinalizeFormatting(ruleCore, scene);
        double rulePostMs = swPost.Elapsed.TotalMilliseconds;

        if (polisher == null || !pcfg.Enabled)
            return new(rawRuleFinal, ruleFinal, false, false, "disabled", 0, rulePostMs, ruleReps);

        bool hasContext = !string.IsNullOrWhiteSpace(context);
        bool hasAcousticCands = acousticCandidates is { Count: > 0 };
        bool hasRecalled = pcfg.DynamicCandidateInjection &&
                           PolishRouter.CountContentChars(repairedRaw) <= Math.Max(0, pcfg.ShortTextThreshold) &&
                           (hasAcousticCands || _candidateIndex.Recall(post.ApplyLexiconOnly(repairedRaw), maxCandidates: 5).Count > 0);
        var route = PolishRouter.Decide(repairedRaw, post.Options.Cleanup, pcfg.ShortTextThreshold, hasContext, hasRecalled);
        if (!route.ShouldPolish)
            return new(rawRuleFinal, ruleFinal, ruleConfusableResolved, false, ruleConfusableResolved ? "short_context_resolved" : route.Reason, 0, rulePostMs, ruleReps);

        // v2.0.0 极短句语境消歧快捷通道：当 ≤ 阈值字数且已通过语境易混词消歧精准修正（无口误自纠/密集口头禅）时，
        // 无需再耗费 150–900ms 调用 1.5B，0 延迟直接返回高质量消歧结果并保留原规则稿供撤销。
        if (ruleConfusableResolved && route.Reason is "short_context_disambig" or "short_candidate_disambig")
            return new(rawRuleFinal, ruleFinal, true, false, "short_context_resolved", 0, rulePostMs, ruleReps);

        // 真正需要调用本地 LLM 时才通知上层切换“整理中”状态
        onPolishing?.Invoke();

        int maxChunk = polisher.Model.IsLargeModel ? MaxLargeModelPolishChunkChars : MaxPolishChunkChars;
        var pieces = SplitForPolish(repairedRaw, maxChunk);
        var pOpts = new PolishOptions
        {
            LookupDecoding = pcfg.LookupDecoding,
            TimeoutMs = pcfg.TimeoutMs,
            CursorContext = context,
        };
        var preGuardOpts = new PolishGuardOptions { CheckHotwords = false };

        var outPieces = new List<string>(pieces.Count);
        var allReps = new List<HotwordReplacement>();
        double totalPolishMs = 0;
        double totalPostMs = rulePostMs;
        bool anyApplied = false;
        bool anyFallback = false;
        string? lastReject = null;

        foreach (var piece in pieces)
        {
            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                return new(ruleFinal, ruleFinal, false, false, "cancelled", totalPolishMs, totalPostMs, ruleReps);
            }

            // 切块后的极短尾片若也不满足润色分流，直接走核心规则整理
            var subRoute = pieces.Count == 1 ? route : PolishRouter.Decide(piece, post.Options.Cleanup, pcfg.ShortTextThreshold);
            if (!subRoute.ShouldPolish)
            {
                var swSub = Stopwatch.StartNew();
                var subReps = new List<HotwordReplacement>();
                outPieces.Add(post.ProcessCore(piece, subReps));
                allReps.AddRange(subReps);
                totalPostMs += swSub.Elapsed.TotalMilliseconds;
                continue;
            }

            var pieceRuleReps = pieces.Count == 1 ? ruleReps : new List<HotwordReplacement>();
            var pieceRuleCore = pieces.Count == 1 ? ruleCore : post.ProcessCore(piece, pieceRuleReps);

            // R-03/FR-49 前置词库纠偏（仅做热词与替换规则，保留口语与自纠词给 LLM）：避免未知专词（如“丝库/私募国资监管平台”）在进 LLM 前被改偏为其他常见词
            var preLexReps = new List<HotwordReplacement>();
            var polishInput = post.ApplyLexiconOnly(piece, preLexReps);

            // R-05 / v2.4.0：融合“直连 ONNX 声学 Top-3 犹豫候选”与“音韵倒排词库召回 Top-5”，注入本地纠错模型择优消歧
            var pieceOpts = pOpts;
            if (pcfg.DynamicCandidateInjection)
            {
                var merged = new List<string>(5);
                if (acousticCandidates is { Count: > 0 })
                {
                    foreach (var ac in acousticCandidates)
                    {
                        if (merged.Count >= 5) break;
                        if (!string.IsNullOrWhiteSpace(ac) && !merged.Contains(ac, StringComparer.Ordinal))
                            merged.Add(ac);
                    }
                }
                if (merged.Count < 5)
                {
                    var recalled = _candidateIndex.Recall(polishInput, maxCandidates: 5 - merged.Count);
                    foreach (var rc in recalled)
                    {
                        if (merged.Count >= 5) break;
                        if (!merged.Contains(rc, StringComparer.Ordinal))
                            merged.Add(rc);
                    }
                }
                if (merged.Count > 0)
                    pieceOpts = pOpts with { CandidateHotwords = merged };
            }

            PolishCallResult call;
            try
            {
                call = polisher.Polish(polishInput, pieceOpts, ct);
            }
            catch (Exception e)
            {
                Log.Warn($"轻度润色调用异常，已回退规则版: {e.GetType().Name}");
                outPieces.Add(pieceRuleCore);
                allReps.AddRange(pieceRuleReps);
                anyFallback = true;
                lastReject = PolishRejectReason.Error.ToString();
                continue;
            }

            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                return new(ruleFinal, ruleFinal, false, false, "cancelled", totalPolishMs + call.ElapsedMs, totalPostMs, ruleReps);
            }

            totalPolishMs += call.ElapsedMs;

            if (!call.Ok)
            {
                var reason = call.TimedOut ? PolishRejectReason.Timeout.ToString() : PolishRejectReason.Error.ToString();
                // FR-42 / FR-48：仅记事件与原因，绝不记录识别文字
                Log.Warn($"轻度润色回退规则版: reason={reason} elapsed={call.ElapsedMs:F0}ms");
                outPieces.Add(pieceRuleCore);
                allReps.AddRange(pieceRuleReps);
                anyFallback = true;
                lastReject = reason;
                continue;
            }

            // FR-48 第一段护栏（后置热词前先拦截空输出、模板泄漏、元回复前缀、问句误答、长度异常、数字幻觉与极性翻转）
            var swGuard = Stopwatch.StartNew();
            var candText = call.Text;
            if (pieceOpts.CandidateHotwords is { Count: > 0 } && candText.Contains("可能涉及专词", StringComparison.Ordinal))
            {
                var hintEcho = $"可能涉及专词：{string.Join("、", pieceOpts.CandidateHotwords)}";
                candText = StripEchoedContext(candText, hintEcho, polishInput);
            }
            var g1 = PolishGuardrail.Validate(polishInput, candText, hotwords, preGuardOpts);
            if (!g1.Accepted)
            {
                totalPostMs += swGuard.Elapsed.TotalMilliseconds;
                Log.Warn($"轻度润色护栏回退: reason={g1.Reason}");
                outPieces.Add(pieceRuleCore);
                allReps.AddRange(pieceRuleReps);
                anyFallback = true;
                lastReject = g1.Reason.ToString();
                continue;
            }

            // FR-49 热词模糊替换、强制替换规则与核心规则整理（暂不剥离标点或插换行，保证 g2 问句与跨段一致性校验准确）
            var polishReps = new List<HotwordReplacement>(preLexReps);
            var processedCore = post.ProcessCore(g1.Text, polishReps);
            if (post.Options.Cleanup != CleanupLevel.Raw)
                processedCore = ContextualConfusableResolver.Resolve(processedCore, context);

            // FR-48 + FR-49 最终护栏（含热词完整性与自纠尾段数字/热词强保护）
            var g2 = PolishGuardrail.Validate(polishInput, processedCore, hotwords);
            if (!g2.Accepted && g2.Reason == PolishRejectReason.HotwordAltered)
            {
                // v1.7.0 G-01：热词微偏时尝试精准锚定回写并复检完整护栏，保留 1.5B 已完成的去口语废话与自然标点整理
                var repaired = PolishGuardrail.TryRepairAlteredHotwords(polishInput, processedCore, hotwords);
                if (repaired != null)
                {
                    var repairReps = new List<HotwordReplacement>(polishReps);
                    var repairedCore = post.ProcessCore(repaired, repairReps);
                    var g3 = PolishGuardrail.Validate(polishInput, repairedCore, hotwords);
                    if (g3.Accepted)
                    {
                        processedCore = repairedCore;
                        polishReps = repairReps;
                        g2 = g3;
                        Log.Info("轻度润色热词精准锚定回写成功");
                    }
                }
            }
            totalPostMs += swGuard.Elapsed.TotalMilliseconds;
            if (!g2.Accepted)
            {
                Log.Warn($"轻度润色后置护栏回退: reason={g2.Reason}");
                outPieces.Add(pieceRuleCore);
                allReps.AddRange(pieceRuleReps);
                anyFallback = true;
                lastReject = g2.Reason.ToString();
                continue;
            }

            outPieces.Add(processedCore);
            allReps.AddRange(polishReps);
            anyApplied = true;
        }

        string joinedCore = pieces.Count == 1 ? outPieces[0] : JoinSegments(outPieces);
        string finalOut = deferFinalFormat ? joinedCore : post.FinalizeFormatting(joinedCore, scene);
        string note = anyFallback
            ? (anyApplied ? $"partial_fallback:{lastReject}" : $"fallback:{lastReject}")
            : anyApplied ? "applied" : route.Reason;
        return new(ruleFinal, finalOut, anyApplied, anyFallback, note, totalPolishMs, totalPostMs, allReps);
    }

    /// <summary>超长段按句末/分句标点切分为不超过 maxChars 个有效字的小块，保证不超时、不丢字、不乱序。</summary>
    public static List<string> SplitForPolish(string text, int maxChars = MaxPolishChunkChars)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        if (PolishRouter.CountContentChars(text) <= maxChars)
        {
            result.Add(text);
            return result;
        }

        int start = 0;
        int n = text.Length;
        while (start < n)
        {
            while (start < n && char.IsWhiteSpace(text[start])) start++;
            if (start >= n) break;

            int content = 0;
            int lastSentenceBreak = -1;
            int lastClauseBreak = -1;
            int i = start;
            while (i < n)
            {
                char ch = text[i];
                if (CharUtil.IsCjk(ch) || CharUtil.IsLatinOrDigit(ch)) content++;
                if (ch is '。' or '！' or '？' or '!' or '?' or '；' or ';' or '\n') lastSentenceBreak = i + 1;
                else if (ch is '，' or ',') lastClauseBreak = i + 1;
                i++;
                if (content >= maxChars) break;
            }

            if (i >= n)
            {
                var tail = text[start..].Trim();
                if (tail.Length > 0) result.Add(tail);
                break;
            }

            int cut = lastSentenceBreak > start ? lastSentenceBreak
                    : lastClauseBreak > start ? lastClauseBreak
                    : i;
            var chunk = text[start..cut].Trim();
            if (chunk.Length > 0) result.Add(chunk);
            start = cut;
        }
        return result;
    }
}
