using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using VoiceInput.Text;

namespace VoiceInput.Core;

public sealed unsafe partial class LlamaTextPolisher
{
    public PolishCallResult Polish(string rawText, PolishOptions options, CancellationToken ct = default)
    {
        var swTotal = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(rawText))
            return new PolishCallResult { Text = "", ElapsedMs = 0 };

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Volatile.Write(ref _abortFlag, 0);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (options.TimeoutMs > 0) timeoutCts.CancelAfter(options.TimeoutMs);
            using var reg = timeoutCts.Token.Register(() => Volatile.Write(ref _abortFlag, 1));

            try
            {
                // 1. 清空用户区与输出区 KV Cache，完整复用 [0, _prefixLen) 的 System Prompt KV Cache（FR-46）
                var mem = LlamaNative.llama_get_memory(_ctx!.RawHandle);
                LlamaNative.llama_memory_seq_rm(mem, 0, _prefixLen, -1);

                // 2. 分词用户原稿（可选带光标前文语境），并组装 [ctxPrefixTokens + rawTokens + assistantHeaderTokens]
                var swPrefill = Stopwatch.StartNew();
                var rawTrimmed = rawText.Trim();
                var rawTokens = Tokenize(rawTrimmed, addSpecial: false, parseSpecial: false);
                if (rawTokens.Length == 0)
                    return new PolishCallResult { Text = rawTrimmed, ElapsedMs = swTotal.Elapsed.TotalMilliseconds };

                // v2.0.0 经验保护：1.5B SFT 训练语料带 <ctx> 时原稿最小长度为 12 字；
                // 实测原稿 ≤ 5 个有效字时注入 <ctx> 易被长上文淹没并复述上文，极短句由 ContextualConfusableResolver 零延迟精准消歧。
                bool allowSftContext = _profile != PolishPromptProfile.AsrCorrectorSft ||
                                       PolishRouter.CountContentChars(rawTrimmed) >= 6;
                var trimmedCtx = allowSftContext
                    ? SessionContextMemory.TrimContext(options.CursorContext, MaxPolisherContextChars)
                    : "";
                var candList = allowSftContext && options.CandidateHotwords is { Count: > 0 }
                    ? options.CandidateHotwords.Where(w => !string.IsNullOrWhiteSpace(w)).Distinct(StringComparer.Ordinal).Take(5).ToList()
                    : null;
                var candHint = candList is { Count: > 0 } ? $"可能涉及专词：{string.Join("、", candList)}" : "";
                var combinedCtx = (trimmedCtx.Length > 0, candHint.Length > 0) switch
                {
                    (true, true) => $"{trimmedCtx}；{candHint}",
                    (true, false) => trimmedCtx,
                    (false, true) => candHint,
                    _ => "",
                };

                int[] ctxPrefixTokens;
                int[] lookupSourceTokens;
                int expectedOutBasisTokens;
                if (combinedCtx.Length > 0)
                {
                    if (_profile == PolishPromptProfile.ChineseTextCorrection)
                    {
                        // CTC 纠错模型按自然连续中文训练：仅拼接纯文本上文，输出后再精准剥离上文前缀
                        if (trimmedCtx.Length > 0)
                        {
                            ctxPrefixTokens = Tokenize(trimmedCtx, addSpecial: false, parseSpecial: false);
                            lookupSourceTokens = new int[ctxPrefixTokens.Length + rawTokens.Length];
                            Array.Copy(ctxPrefixTokens, 0, lookupSourceTokens, 0, ctxPrefixTokens.Length);
                            Array.Copy(rawTokens, 0, lookupSourceTokens, ctxPrefixTokens.Length, rawTokens.Length);
                            expectedOutBasisTokens = lookupSourceTokens.Length;
                        }
                        else
                        {
                            ctxPrefixTokens = Array.Empty<int>();
                            lookupSourceTokens = rawTokens;
                            expectedOutBasisTokens = rawTokens.Length;
                        }
                    }
                    else if (_profile == PolishPromptProfile.AsrCorrectorSft)
                    {
                        // SFT 模型已专项训练 <ctx>...</ctx> 语境理解与零复述，直接复用该通道注入光标前文与 R-05 候选专词
                        ctxPrefixTokens = Tokenize($"<ctx>{combinedCtx}</ctx>\n", addSpecial: false, parseSpecial: false);
                        lookupSourceTokens = rawTokens;
                        expectedOutBasisTokens = rawTokens.Length;
                    }
                    else
                    {
                        ctxPrefixTokens = Tokenize($"【前文】{combinedCtx}\n【口述】", addSpecial: false, parseSpecial: false);
                        lookupSourceTokens = rawTokens;
                        expectedOutBasisTokens = rawTokens.Length;
                    }
                }
                else
                {
                    ctxPrefixTokens = Array.Empty<int>();
                    lookupSourceTokens = rawTokens;
                    expectedOutBasisTokens = rawTokens.Length;
                }

                int available = (int)ContextSize - _prefixLen - ctxPrefixTokens.Length - _userTailTokens.Length - 16;
                if (available <= 16)
                    return new PolishCallResult { Error = "上下文空间不足", ElapsedMs = swTotal.Elapsed.TotalMilliseconds };

                // 单段若极端过长，保护上下文不越界
                int maxRawAllowed = Math.Max(32, available / 2);
                if (rawTokens.Length > maxRawAllowed)
                    return new PolishCallResult { Error = "输入超长，跳过润色", ElapsedMs = swTotal.Elapsed.TotalMilliseconds };

                var promptTokens = new int[ctxPrefixTokens.Length + rawTokens.Length + _userTailTokens.Length];
                if (ctxPrefixTokens.Length > 0)
                    Array.Copy(ctxPrefixTokens, 0, promptTokens, 0, ctxPrefixTokens.Length);
                Array.Copy(rawTokens, 0, promptTokens, ctxPrefixTokens.Length, rawTokens.Length);
                Array.Copy(_userTailTokens, 0, promptTokens, ctxPrefixTokens.Length + rawTokens.Length, _userTailTokens.Length);

                int rc = EvalTokens(promptTokens, startPos: _prefixLen, allLogits: false);
                double prefillMs = swPrefill.Elapsed.TotalMilliseconds;
                if (rc == 2 || timeoutCts.IsCancellationRequested)
                    return MakeTimeout(swTotal, prefillMs, 0, rawTokens.Length, 0, 1);
                if (rc != 0)
                    return new PolishCallResult { Error = $"prefill 失败: rc={rc}", ElapsedMs = swTotal.Elapsed.TotalMilliseconds, InputTokens = rawTokens.Length };

                int curPos = _prefixLen + promptTokens.Length;
                // PRD 6.5: 限制 max_tokens ≤ 预期输出基准 token 数的 1.3 倍（短句保留最小标点余量，不超过剩余上下文）
                int maxNewTokens = (int)Math.Floor(expectedOutBasisTokens * options.MaxOutputTokenRatio) + 6;
                maxNewTokens = Math.Clamp(maxNewTokens, 16, Math.Min(options.HardMaxTokens, (int)ContextSize - curPos - 2));

                // 3. 贪心解码（温度 0），支持 FR-46 查找式投机解码（Prompt Lookup Decoding）
                var swDecode = Stopwatch.StartNew();
                var generated = new List<int>(maxNewTokens);
                int forwardPasses = 1; // prefill 算 1 次
                int draftProposed = 0;
                int draftAccepted = 0;
                int lookupCursor = 0;

                int nextTok = ArgMaxLogits(-1);
                while (generated.Count < maxNewTokens)
                {
                    if (timeoutCts.IsCancellationRequested)
                        return MakeTimeout(swTotal, prefillMs, swDecode.Elapsed.TotalMilliseconds, rawTokens.Length, generated.Count, forwardPasses);

                    if (LlamaNative.llama_vocab_is_eog(_vocab.RawHandle, nextTok)) break;
                    generated.Add(nextTok);
                    if (generated.Count >= maxNewTokens) break;

                    // 查找式投机草稿（Prompt Lookup Decoding）：从原文 token 序列匹配后续 n-gram
                    // 注意：共享内存核显强制开启 Vulkan 时多 token 验证走非 DP4a GEMM 会严重拖慢，自动关闭 Lookup 保持单 token mmv 通路
                    bool allowLookup = options.LookupDecoding && !_usingIntegratedGpu;
                    int[] draft = allowLookup
                        ? FindLookupDraft(lookupSourceTokens, generated, ref lookupCursor, Math.Min(options.LookupDraftMax, maxNewTokens - generated.Count - 1))
                        : Array.Empty<int>();

                    if (draft.Length == 0)
                    {
                        // 单 token 解码
                        int stepRc = EvalSingleToken(nextTok, curPos);
                        forwardPasses++;
                        if (stepRc == 2 || timeoutCts.IsCancellationRequested)
                            return MakeTimeout(swTotal, prefillMs, swDecode.Elapsed.TotalMilliseconds, rawTokens.Length, generated.Count, forwardPasses);
                        if (stepRc != 0)
                            return new PolishCallResult { Error = $"decode 失败: rc={stepRc}", ElapsedMs = swTotal.Elapsed.TotalMilliseconds };
                        curPos++;
                        nextTok = ArgMaxLogits(-1);
                    }
                    else
                    {
                        // 一次前向评估 [nextTok, draft[0], ..., draft[k-1]] 并验证每个位置的贪心预测（数学上 100% 无损）
                        draftProposed += draft.Length;
                        int batchLen = 1 + draft.Length;
                        IntPtr batchPtr = _batch!.RawHandle;
                        IntPtr ctxPtr = _ctx!.RawHandle;
                        LlamaNative.llama_batch_ext_clear(batchPtr);
                        int p0 = curPos;
                        int i0 = LlamaNative.llama_batch_ext_add_token(batchPtr, 0, nextTok);
                        LlamaNative.llama_batch_ext_set_pos(batchPtr, i0, &p0);
                        LlamaNative.llama_batch_ext_set_output_logits(batchPtr, i0, true);
                        for (int k = 0; k < draft.Length; k++)
                        {
                            int pk = curPos + 1 + k;
                            int ik = LlamaNative.llama_batch_ext_add_token(batchPtr, 0, draft[k]);
                            LlamaNative.llama_batch_ext_set_pos(batchPtr, ik, &pk);
                            LlamaNative.llama_batch_ext_set_output_logits(batchPtr, ik, true);
                        }

                        int stepRc = LlamaNative.llama_process(ctxPtr, LlamaNative.LLAMA_PROCESS_TYPE_DECODE, batchPtr);
                        forwardPasses++;
                        if (stepRc == 2 || timeoutCts.IsCancellationRequested)
                            return MakeTimeout(swTotal, prefillMs, swDecode.Elapsed.TotalMilliseconds, rawTokens.Length, generated.Count, forwardPasses);
                        if (stepRc != 0)
                            return new PolishCallResult { Error = $"lookup decode 失败: rc={stepRc}", ElapsedMs = swTotal.Elapsed.TotalMilliseconds };

                        // 逐位验证草稿：第 0 位预测对应 draft[0]，第 m 位预测对应 draft[m]
                        int accepted = 0;
                        int correctedTok = -1;
                        bool hitEog = false;
                        for (int k = 0; k < draft.Length; k++)
                        {
                            int pred = ArgMaxLogits(k);
                            if (pred == draft[k])
                            {
                                if (LlamaNative.llama_vocab_is_eog(_vocab.RawHandle, pred))
                                {
                                    hitEog = true;
                                    break;
                                }
                                generated.Add(pred);
                                accepted++;
                                draftAccepted++;
                            }
                            else
                            {
                                correctedTok = pred;
                                break;
                            }
                        }

                        if (hitEog)
                        {
                            // 回滚多余草稿的 KV，结束生成
                            LlamaNative.llama_memory_seq_rm(mem, 0, curPos + 1 + accepted, -1);
                            break;
                        }

                        if (accepted == draft.Length)
                        {
                            // 全部草稿命中！再取最后一个位置预测出的额外 token（单步最多推进 K+1 个 token）
                            curPos += batchLen;
                            nextTok = ArgMaxLogits(draft.Length);
                        }
                        else
                        {
                            // 仅保留已接受的 [curPos .. curPos + accepted]，回滚未命中的草稿 KV
                            int keepEnd = curPos + 1 + accepted;
                            LlamaNative.llama_memory_seq_rm(mem, 0, keepEnd, -1);
                            curPos = keepEnd;
                            nextTok = correctedTok;
                        }
                    }
                }

                double decodeMs = swDecode.Elapsed.TotalMilliseconds;
                string output = Detokenize(generated).Trim();
                // 某些场景下模型可能在首尾残留换行或回显【口述】标签，清理干净
                output = output.Replace("\r\n", " ").Replace('\n', ' ').Trim();
                if (output.StartsWith("【口述】", StringComparison.Ordinal)) output = output[4..].TrimStart();
                if (combinedCtx.Length > 0) output = RecognitionPipeline.StripEchoedContext(output, combinedCtx, rawTrimmed);
                if (trimmedCtx.Length > 0 && trimmedCtx != combinedCtx) output = RecognitionPipeline.StripEchoedContext(output, trimmedCtx, rawTrimmed);

                // v2.1.1 兜底防回退：若 SFT v1 对 6–11 字中等短句复述了长 <ctx> 导致剥离后为空，在剩余超时充足时自动无 <ctx> 重试一次
                if (output.Length == 0 && combinedCtx.Length > 0 && !timeoutCts.IsCancellationRequested &&
                    (options.TimeoutMs <= 0 || swTotal.ElapsedMilliseconds < options.TimeoutMs / 2))
                {
                    return PolishNoContextRetry(rawTrimmed, options, swTotal, ct);
                }

                return new PolishCallResult
                {
                    Text = output,
                    ElapsedMs = swTotal.Elapsed.TotalMilliseconds,
                    PrefillMs = prefillMs,
                    DecodeMs = decodeMs,
                    InputTokens = rawTokens.Length,
                    OutputTokens = generated.Count,
                    ForwardPasses = forwardPasses,
                    DraftProposedTokens = draftProposed,
                    DraftAcceptedTokens = draftAccepted,
                    TimedOut = false,
                };
            }
            catch (OperationCanceledException)
            {
                return MakeTimeout(swTotal, 0, 0, 0, 0, 0);
            }
            catch (Exception e)
            {
                Log.Warn($"本地轻度润色异常: {e.GetType().Name}");
                return new PolishCallResult
                {
                    Error = e.Message,
                    ElapsedMs = swTotal.Elapsed.TotalMilliseconds,
                };
            }
            finally
            {
                Volatile.Write(ref _abortFlag, 0);
            }
        }
    }

    private PolishCallResult PolishNoContextRetry(string rawTrimmed, PolishOptions options, Stopwatch swTotal, CancellationToken ct)
    {
        int remainMs = options.TimeoutMs > 0 ? Math.Max(400, options.TimeoutMs - (int)swTotal.ElapsedMilliseconds) : 0;
        var retry = Polish(rawTrimmed, options with { CursorContext = null, CandidateHotwords = null, TimeoutMs = remainMs }, ct);
        return retry with { ElapsedMs = swTotal.Elapsed.TotalMilliseconds };
    }

    private static PolishCallResult MakeTimeout(Stopwatch sw, double prefillMs, double decodeMs, int inTok, int outTok, int passes) => new()
    {
        TimedOut = true,
        ElapsedMs = sw.Elapsed.TotalMilliseconds,
        PrefillMs = prefillMs,
        DecodeMs = decodeMs,
        InputTokens = inTok,
        OutputTokens = outTok,
        ForwardPasses = passes,
    };

    /// <summary>
    /// 查找式投机草稿（Prompt Lookup Decoding）：
    /// 用已生成序列末尾的 n-gram（优先 3-gram → 2-gram → 1-gram）在原文 token 序列中检索匹配位置，
    /// 优先选择游标附近（顺序推进）的匹配，返回紧随其后的最多 maxDraft 个 token 作为候选草稿。
    /// </summary>
    internal static int[] FindLookupDraft(int[] rawTokens, List<int> generated, ref int cursor, int maxDraft)
    {
        if (maxDraft <= 0 || rawTokens.Length < 2 || generated.Count == 0) return Array.Empty<int>();
        int maxN = Math.Min(3, generated.Count);
        for (int n = maxN; n >= 1; n--)
        {
            // 先从 cursor 往后找（顺序复写时命中率最高），找不到再从头找
            int hit = SearchNgram(rawTokens, generated, n, Math.Max(0, cursor - n), rawTokens.Length - n);
            if (hit < 0 && cursor > n)
                hit = SearchNgram(rawTokens, generated, n, 0, Math.Min(cursor - n, rawTokens.Length - n));
            if (hit >= 0)
            {
                int start = hit + n;
                int take = Math.Min(maxDraft, rawTokens.Length - start);
                if (take <= 0) continue;
                cursor = start;
                var draft = new int[take];
                Array.Copy(rawTokens, start, draft, 0, take);
                return draft;
            }
        }
        return Array.Empty<int>();
    }

    private static int SearchNgram(int[] raw, List<int> gen, int n, int from, int toExclusive)
    {
        int genStart = gen.Count - n;
        int lastTok = gen[^1];
        for (int i = from; i < toExclusive; i++)
        {
            if (raw[i + n - 1] != lastTok) continue;
            bool match = true;
            for (int k = 0; k < n - 1; k++)
            {
                if (raw[i + k] != gen[genStart + k]) { match = false; break; }
            }
            if (match) return i;
        }
        return -1;
    }

    private int EvalTokens(int[] tokens, int startPos, bool allLogits)
    {
        IntPtr batchPtr = _batch!.RawHandle;
        IntPtr ctxPtr = _ctx!.RawHandle;
        int offset = 0;
        while (offset < tokens.Length)
        {
            int chunk = Math.Min((int)BatchSize, tokens.Length - offset);
            LlamaNative.llama_batch_ext_clear(batchPtr);
            for (int i = 0; i < chunk; i++)
            {
                int pos = startPos + offset + i;
                int idx = LlamaNative.llama_batch_ext_add_token(batchPtr, 0, tokens[offset + i]);
                LlamaNative.llama_batch_ext_set_pos(batchPtr, idx, &pos);
                bool needLogit = allLogits || (offset + i == tokens.Length - 1);
                if (needLogit) LlamaNative.llama_batch_ext_set_output_logits(batchPtr, idx, true);
            }
            int rc = LlamaNative.llama_process(ctxPtr, LlamaNative.LLAMA_PROCESS_TYPE_DECODE, batchPtr);
            if (rc != 0) return rc;
            offset += chunk;
        }
        return 0;
    }

    private int EvalSingleToken(int token, int pos)
    {
        IntPtr batchPtr = _batch!.RawHandle;
        IntPtr ctxPtr = _ctx!.RawHandle;
        LlamaNative.llama_batch_ext_clear(batchPtr);
        int idx = LlamaNative.llama_batch_ext_add_token(batchPtr, 0, token);
        LlamaNative.llama_batch_ext_set_pos(batchPtr, idx, &pos);
        LlamaNative.llama_batch_ext_set_output_logits(batchPtr, idx, true);
        return LlamaNative.llama_process(ctxPtr, LlamaNative.LLAMA_PROCESS_TYPE_DECODE, batchPtr);
    }

    private int ArgMaxLogits(int idx)
    {
        float* logits = LlamaNative.llama_get_logits_ith(_ctx!.RawHandle, idx);
        if (logits == null) throw new InvalidOperationException($"无法读取 logits[{idx}]");
        return ArgMaxSpan(new ReadOnlySpan<float>(logits, _vocabSize));
    }

    /// <summary>v2.3.0 SIMD 向量化 ArgMax（AVX2 一次比较 8 个 float，严格保持与标量版一致的最小下标平局规则）。</summary>
    internal static int ArgMaxSpan(ReadOnlySpan<float> values)
    {
        int n = values.Length;
        if (n <= 0) return 0;

        float bestVal = values[0];
        int i = 0;

        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count * 4)
        {
            int stride = Vector<float>.Count;
            var vMax0 = new Vector<float>(values.Slice(0, stride));
            var vMax1 = new Vector<float>(values.Slice(stride, stride));
            var vMax2 = new Vector<float>(values.Slice(stride * 2, stride));
            var vMax3 = new Vector<float>(values.Slice(stride * 3, stride));
            i = stride * 4;
            int limit = n - stride * 4;
            while (i <= limit)
            {
                vMax0 = Vector.Max(vMax0, new Vector<float>(values.Slice(i, stride)));
                vMax1 = Vector.Max(vMax1, new Vector<float>(values.Slice(i + stride, stride)));
                vMax2 = Vector.Max(vMax2, new Vector<float>(values.Slice(i + stride * 2, stride)));
                vMax3 = Vector.Max(vMax3, new Vector<float>(values.Slice(i + stride * 3, stride)));
                i += stride * 4;
            }
            var vMax = Vector.Max(Vector.Max(vMax0, vMax1), Vector.Max(vMax2, vMax3));
            while (i <= n - stride)
            {
                vMax = Vector.Max(vMax, new Vector<float>(values.Slice(i, stride)));
                i += stride;
            }
            bestVal = vMax[0];
            for (int k = 1; k < stride; k++)
                if (vMax[k] > bestVal) bestVal = vMax[k];
            for (; i < n; i++)
                if (values[i] > bestVal) bestVal = values[i];

            if (float.IsFinite(bestVal))
            {
                var target = new Vector<float>(bestVal);
                int j = 0;
                int vLimit = n - stride;
                while (j <= vLimit)
                {
                    if (Vector.EqualsAny(new Vector<float>(values.Slice(j, stride)), target))
                    {
                        for (int k = 0; k < stride; k++)
                            if (values[j + k] == bestVal) return j + k;
                    }
                    j += stride;
                }
                for (; j < n; j++)
                    if (values[j] == bestVal) return j;
            }
        }

        // 标量兜底（含短切片或异常 NaN 防御）
        int bestId = 0;
        bestVal = values[0];
        for (int k = 1; k < n; k++)
        {
            float v = values[k];
            if (v > bestVal) { bestVal = v; bestId = k; }
        }
        return bestId;
    }

    private int[] Tokenize(string text, bool addSpecial, bool parseSpecial)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length == 0) return Array.Empty<int>();
        fixed (byte* pText = bytes)
        {
            int cap = bytes.Length + 16;
            var buf = new int[cap];
            fixed (int* pTok = buf)
            {
                int n = LlamaNative.llama_tokenize(_vocab.RawHandle, pText, bytes.Length, pTok, cap, addSpecial, parseSpecial);
                if (n < 0)
                {
                    cap = -n + 4;
                    buf = new int[cap];
                    fixed (int* pTok2 = buf)
                        n = LlamaNative.llama_tokenize(_vocab.RawHandle, pText, bytes.Length, pTok2, cap, addSpecial, parseSpecial);
                }
                if (n <= 0) return Array.Empty<int>();
                var res = new int[n];
                Array.Copy(buf, res, n);
                return res;
            }
        }
    }

    private string Detokenize(List<int> tokens)
    {
        if (tokens.Count == 0) return "";
        using var ms = new MemoryStream(tokens.Count * 4);
        var pieceBuf = new byte[256];
        foreach (var tok in tokens)
        {
            int n;
            fixed (byte* p = pieceBuf)
                n = LlamaNative.llama_token_to_piece(_vocab.RawHandle, tok, p, pieceBuf.Length, 0, special: false);
            if (n < 0)
            {
                var bigger = new byte[-n + 4];
                fixed (byte* p = bigger)
                    n = LlamaNative.llama_token_to_piece(_vocab.RawHandle, tok, p, bigger.Length, 0, special: false);
                if (n > 0) ms.Write(bigger, 0, n);
            }
            else if (n > 0)
            {
                ms.Write(pieceBuf, 0, n);
            }
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
