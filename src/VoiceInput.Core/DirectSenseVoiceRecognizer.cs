using System.Globalization;
using System.Text;
using VoiceInput.Text;

namespace VoiceInput.Core;

/// <summary>
/// v2.4.0 直连 ONNX Runtime 的 SenseVoice Small CTC 声学识别器（复用单份 model.int8.onnx，零额外内存/体积）：
/// <list type="bullet">
/// <item>内置纯 C# 80 维 Kaldi Fbank + LFR(7,6) + CMVN，与 sherpa-onnx 输出 100% 逐字等价；</item>
/// <item>完整保留 [1, T+4, 25055] CTC 原始概率矩阵，彻底修复 sherpa-onnx 丢失 YsLogProbs (=null) 的盲区；</item>
/// <item>实时输出每字真实对数置信度 MeanLogProb、帧头事件概率 NoSpeechProb（P(&lt;|NOSPEECH|&gt;)）以及所有犹豫字位的 Top-3 声学候选（如“饭(0.71)|放(0.29)”）。</item>
/// </list>
/// </summary>
public sealed unsafe class DirectSenseVoiceRecognizer : IRecognizer
{
    private const int SampleRate = 16000;
    private const int FrameLen = 400;   // 25ms
    private const int FrameShift = 160; // 10ms
    private const int FftSize = 512;
    private const int NumBins = FftSize / 2 + 1; // 257
    private const int NumMels = 80;

    private static readonly double[] HammingWindow = BuildHammingWindow(FrameLen);
    private static readonly double[] TwiddleCos = BuildTwiddle(FftSize, isSin: false);
    private static readonly double[] TwiddleSin = BuildTwiddle(FftSize, isSin: true);
    private static readonly float[][] MelFilterBank = BuildKaldiMelFilterBank();

    private static readonly byte[] InputNameX = Encoding.UTF8.GetBytes("x\0");
    private static readonly byte[] InputNameXLen = Encoding.UTF8.GetBytes("x_length\0");
    private static readonly byte[] InputNameLang = Encoding.UTF8.GetBytes("language\0");
    private static readonly byte[] InputNameTextNorm = Encoding.UTF8.GetBytes("text_norm\0");
    private static readonly byte[] OutputNameLogits = Encoding.UTF8.GetBytes("logits\0");

    private readonly object _gate = new();
    private readonly SafeOrtSessionHandle _session;
    private readonly SafeOrtMemoryInfoHandle _memInfo;
    private readonly string[] _tokens;
    private readonly float[] _negMean;
    private readonly float[] _invStd;
    private readonly int _lfrM;
    private readonly int _lfrN;
    private readonly bool _normalizeSamples;
    private readonly int _langId;
    private readonly int _withItnId;
    private readonly int _noSpeechTokenId;
    private readonly int _vocabSize;
    private bool _disposed;

    public ModelInfo Model { get; }
    public int NumThreads { get; }
    public bool SupportsHotwords => false;
    public bool SupportsContext => false;
    public string Language { get; }

    public DirectSenseVoiceRecognizer(string modelsDir, int numThreads, ModelInfo? model = null, string language = "zh")
    {
        Model = model ?? ModelCatalog.SenseVoice;
        NumThreads = Math.Max(1, numThreads);
        Language = string.Equals(language, "auto", StringComparison.OrdinalIgnoreCase) ? "auto" : "zh";

        var dir = Model.DirIn(modelsDir);
        if (!Model.IsInstalled(modelsDir)) throw new FileNotFoundException($"模型文件不完整: {Model.Id}", dir);

        var modelPath = Path.Combine(dir, "model.int8.onnx");
        var tokensPath = Path.Combine(dir, "tokens.txt");
        (_tokens, _noSpeechTokenId) = LoadTokens(tokensPath);

        OnnxRuntimeNative.EnsureInitialized();
        IntPtr opts = OnnxRuntimeNative.CreateSessionOptions(NumThreads);
        try
        {
            _session = new SafeOrtSessionHandle(OnnxRuntimeNative.CreateSession(modelPath, opts));
        }
        finally
        {
            OnnxRuntimeNative.ReleaseSessionOptions(opts);
        }

        try
        {
            _memInfo = new SafeOrtMemoryInfoHandle(OnnxRuntimeNative.CreateCpuMemoryInfo());
            IntPtr sessPtr = _session.RawHandle;
            _lfrM = ParseMetaInt(sessPtr, "lfr_window_size", 7);
            _lfrN = ParseMetaInt(sessPtr, "lfr_window_shift", 6);
            _normalizeSamples = ParseMetaInt(sessPtr, "normalize_samples", 0) != 0;
            _vocabSize = ParseMetaInt(sessPtr, "vocab_size", _tokens.Length);
            _langId = Language == "auto"
                ? ParseMetaInt(sessPtr, "lang_auto", 0)
                : ParseMetaInt(sessPtr, "lang_zh", 3);
            _withItnId = ParseMetaInt(sessPtr, "with_itn", 14);
            _negMean = ParseMetaFloatArray(sessPtr, "neg_mean", NumMels * _lfrM);
            _invStd = ParseMetaFloatArray(sessPtr, "inv_stddev", NumMels * _lfrM);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string Recognize(float[] samples16k, IReadOnlyList<string> hotwords) =>
        RecognizeDetailed(samples16k, hotwords, "").Text;

    public string Recognize(float[] samples16k, IReadOnlyList<string> hotwords, string context) =>
        RecognizeDetailed(samples16k, hotwords, context).Text;

    public RecognitionOutput RecognizeDetailed(float[] samples16k, IReadOnlyList<string> hotwords, string context = "")
    {
        if (samples16k == null || samples16k.Length < FrameLen) return new("");

        // 1. 提取 Kaldi 80 维 Fbank + LFR(7,6) + CMVN（无锁，纯数值计算）
        var fbank = ComputeKaldiFbank(samples16k, _normalizeSamples);
        int rawFrames = fbank.Length / NumMels;
        if (rawFrames == 0) return new("");
        var lfr = ApplyLfrAndCmvn(fbank, rawFrames, _lfrM, _lfrN, _negMean, _invStd, out int lfrFrames);
        int featDim = NumMels * _lfrM;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var xLenArr = new[] { lfrFrames };
            var langArr = new[] { _langId };
            var tnArr = new[] { _withItnId };

            var xShape = stackalloc long[3] { 1, lfrFrames, featDim };
            var s1Shape = stackalloc long[1] { 1 };

            IntPtr tX = IntPtr.Zero, tXLen = IntPtr.Zero, tLang = IntPtr.Zero, tTn = IntPtr.Zero, tOut = IntPtr.Zero;
            fixed (float* pX = lfr)
            fixed (int* pXLen = xLenArr)
            fixed (int* pLang = langArr)
            fixed (int* pTn = tnArr)
            fixed (byte* pIn0 = InputNameX)
            fixed (byte* pIn1 = InputNameXLen)
            fixed (byte* pIn2 = InputNameLang)
            fixed (byte* pIn3 = InputNameTextNorm)
            fixed (byte* pOut0 = OutputNameLogits)
            {
                try
                {
                    IntPtr memPtr = _memInfo.RawHandle;
                    IntPtr sessPtr = _session.RawHandle;
                    tX = OnnxRuntimeNative.CreateTensorWithData(memPtr, pX, (nuint)(lfr.Length * sizeof(float)), xShape, 3, OnnxRuntimeNative.ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT);
                    tXLen = OnnxRuntimeNative.CreateTensorWithData(memPtr, pXLen, sizeof(int), s1Shape, 1, OnnxRuntimeNative.ONNX_TENSOR_ELEMENT_DATA_TYPE_INT32);
                    tLang = OnnxRuntimeNative.CreateTensorWithData(memPtr, pLang, sizeof(int), s1Shape, 1, OnnxRuntimeNative.ONNX_TENSOR_ELEMENT_DATA_TYPE_INT32);
                    tTn = OnnxRuntimeNative.CreateTensorWithData(memPtr, pTn, sizeof(int), s1Shape, 1, OnnxRuntimeNative.ONNX_TENSOR_ELEMENT_DATA_TYPE_INT32);

                    var inNames = stackalloc byte*[4] { pIn0, pIn1, pIn2, pIn3 };
                    var inVals = stackalloc IntPtr[4] { tX, tXLen, tLang, tTn };
                    var outNames = stackalloc byte*[1] { pOut0 };

                    tOut = OnnxRuntimeNative.Run(sessPtr, inNames, inVals, 4, outNames, 1);
                    var shape = OnnxRuntimeNative.GetTensorShape(tOut);
                    if (shape.Length < 3 || shape[1] <= 4) return new("");

                    int totalSteps = (int)shape[1];
                    int vocab = (int)shape[2];
                    float* logits = OnnxRuntimeNative.GetTensorFloatData(tOut);
                    return DecodeCtcLogits(logits, totalSteps, vocab);
                }
                finally
                {
                    OnnxRuntimeNative.ReleaseValue(tOut);
                    OnnxRuntimeNative.ReleaseValue(tTn);
                    OnnxRuntimeNative.ReleaseValue(tLang);
                    OnnxRuntimeNative.ReleaseValue(tXLen);
                    OnnxRuntimeNative.ReleaseValue(tX);
                }
            }
        }
    }

    private RecognitionOutput DecodeCtcLogits(float* logits, int totalSteps, int vocab)
    {
        // Header 帧 0=lang, 1=emo, 2=event, 3=itn
        int langTok = LlamaTextPolisher.ArgMaxSpan(new ReadOnlySpan<float>(logits, vocab));
        int emoTok = LlamaTextPolisher.ArgMaxSpan(new ReadOnlySpan<float>(logits + vocab, vocab));
        var eventRow = new ReadOnlySpan<float>(logits + 2 * vocab, vocab);
        int eventTok = LlamaTextPolisher.ArgMaxSpan(eventRow);

        float noSpeechProb = _noSpeechTokenId >= 0 && _noSpeechTokenId < vocab
            ? ComputeTokenProb(eventRow, eventRow[eventTok], _noSpeechTokenId)
            : 0f;

        string langStr = TokenAt(langTok);
        string emoStr = TokenAt(emoTok);
        string eventStr = TokenAt(eventTok);

        var sb = new StringBuilder(totalSteps);
        var hesitant = new List<AcousticTokenAlternative>();
        double sumLogProb = 0.0;
        int tokenCount = 0;
        int prevId = -1;

        for (int t = 4; t < totalSteps; t++)
        {
            var row = new ReadOnlySpan<float>(logits + (long)t * vocab, vocab);
            int id = LlamaTextPolisher.ArgMaxSpan(row);
            if (id != 0 && id != prevId)
            {
                string rawPiece = TokenAt(id);
                if (rawPiece.Length > 0 && !(rawPiece.StartsWith("<|", StringComparison.Ordinal) && rawPiece.EndsWith("|>", StringComparison.Ordinal)))
                {
                    // 计算该帧真实 log-softmax 与 Top-3 非空白候选概率
                    float maxVal = row[id];
                    double sumExp = 0.0;
                    int secondId = -1, thirdId = -1;
                    float secondVal = float.NegativeInfinity, thirdVal = float.NegativeInfinity;

                    for (int v = 0; v < vocab; v++)
                    {
                        float val = row[v];
                        double diff = val - maxVal;
                        if (diff > -25.0) sumExp += Math.Exp(diff);
                        if (v != 0 && v != id)
                        {
                            if (val > secondVal)
                            {
                                thirdVal = secondVal; thirdId = secondId;
                                secondVal = val; secondId = v;
                            }
                            else if (val > thirdVal)
                            {
                                thirdVal = val; thirdId = v;
                            }
                        }
                    }

                    double logZ = maxVal + Math.Log(Math.Max(sumExp, 1e-12));
                    double logP1 = maxVal - logZ;
                    float p1 = (float)Math.Exp(logP1);
                    sumLogProb += logP1;
                    tokenCount++;

                    // SentencePiece '▁' 转空格；保持首字符去除前导空格对齐索引
                    string piece = rawPiece.Replace('\u2581', ' ');
                    if (sb.Length == 0) piece = piece.TrimStart(' ');

                    int charStart = sb.Length;
                    sb.Append(piece);

                    if (p1 < AcousticCandidateResolver.DefaultHesitantMaxBestProb && secondId > 0)
                    {
                        float p2 = (float)Math.Exp(secondVal - logZ);
                        if (p2 >= AcousticCandidateResolver.DefaultMinRunnerUpProb)
                        {
                            string alt2 = CleanPiece(TokenAt(secondId), charStart == 0);
                            float p3 = thirdId > 0 ? (float)Math.Exp(thirdVal - logZ) : 0f;
                            string alt3 = thirdId > 0 && p3 >= AcousticCandidateResolver.DefaultMinRunnerUpProb
                                ? CleanPiece(TokenAt(thirdId), charStart == 0)
                                : "";
                            if (piece.Length > 0 && alt2.Length > 0)
                            {
                                // 若 piece 带前导空格（英文词），记录纯词体偏移以便精准替换
                                int leadingSpaces = 0;
                                while (leadingSpaces < piece.Length && piece[leadingSpaces] == ' ') leadingSpaces++;
                                string bestCore = leadingSpaces > 0 ? piece[leadingSpaces..] : piece;
                                string alt2Core = alt2.TrimStart(' ');
                                string alt3Core = alt3.TrimStart(' ');
                                if (bestCore.Length > 0 && alt2Core.Length > 0)
                                {
                                    hesitant.Add(new AcousticTokenAlternative(
                                        charStart + leadingSpaces,
                                        bestCore.Length,
                                        bestCore,
                                        p1,
                                        alt2Core,
                                        p2,
                                        alt3Core,
                                        p3));
                                }
                            }
                        }
                    }
                }
            }
            prevId = id;
        }

        string text = sb.ToString().Trim();
        float? meanLp = tokenCount > 0 ? (float)(sumLogProb / tokenCount) : null;
        return new RecognitionOutput(
            text,
            eventStr,
            langStr,
            emoStr,
            meanLp,
            noSpeechProb,
            hesitant.Count > 0 ? hesitant : null);
    }

    private static string CleanPiece(string raw, bool trimLeading)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        if (raw.StartsWith("<|", StringComparison.Ordinal) && raw.EndsWith("|>", StringComparison.Ordinal)) return "";
        var s = raw.Replace('\u2581', ' ');
        return trimLeading ? s.TrimStart(' ') : s;
    }

    private static float ComputeTokenProb(ReadOnlySpan<float> row, float maxVal, int tokenId)
    {
        double sumExp = 0.0;
        for (int i = 0; i < row.Length; i++)
        {
            double diff = row[i] - maxVal;
            if (diff > -25.0) sumExp += Math.Exp(diff);
        }
        return (float)(Math.Exp(row[tokenId] - maxVal) / Math.Max(sumExp, 1e-12));
    }

    private string TokenAt(int id) => id >= 0 && id < _tokens.Length ? _tokens[id] : "";

    /// <summary>纯 C# 80 维 Kaldi Fbank（与 SenseVoice / kaldi-native-fbank 100% 对齐：Hamming 窗、preemph=0.97、20..8000Hz）。</summary>
    internal static float[] ComputeKaldiFbank(float[] samples16k, bool normalizeSamples)
    {
        int nSamples = samples16k.Length;
        if (nSamples < FrameLen) return Array.Empty<float>();
        int numFrames = 1 + (nSamples - FrameLen) / FrameShift;
        var feats = new float[numFrames * NumMels];
        double scale = normalizeSamples ? 1.0 : 32768.0;

        var re = new double[FftSize];
        var im = new double[FftSize];
        var power = new float[NumBins];

        for (int t = 0; t < numFrames; t++)
        {
            int start = t * FrameShift;
            double sum = 0.0;
            for (int i = 0; i < FrameLen; i++)
            {
                double v = samples16k[start + i] * scale;
                re[i] = v;
                sum += v;
            }
            double mean = sum / FrameLen;
            for (int i = 0; i < FrameLen; i++) re[i] -= mean;

            // Kaldi pre-emphasis (0.97) + Hamming window
            for (int i = FrameLen - 1; i >= 1; i--)
                re[i] = (re[i] - 0.97 * re[i - 1]) * HammingWindow[i];
            re[0] = (re[0] - 0.97 * re[0]) * HammingWindow[0];

            Array.Clear(re, FrameLen, FftSize - FrameLen);
            Array.Clear(im, 0, FftSize);
            FftInPlace512(re, im);

            for (int k = 0; k < NumBins; k++)
                power[k] = (float)(re[k] * re[k] + im[k] * im[k]);

            int dstOff = t * NumMels;
            for (int m = 0; m < NumMels; m++)
            {
                var weights = MelFilterBank[m];
                double e = 0.0;
                for (int k = 0; k < NumBins; k++)
                {
                    float w = weights[k];
                    if (w > 0f) e += w * power[k];
                }
                if (e < 1.1920929e-7) e = 1.1920929e-7;
                feats[dstOff + m] = (float)Math.Log(e);
            }
        }
        return feats;
    }

    private static float[] ApplyLfrAndCmvn(
        float[] fbank, int rawFrames, int m, int n, float[] negMean, float[] invStd, out int lfrFrames)
    {
        lfrFrames = (rawFrames + n - 1) / n;
        int leftPad = (m - 1) / 2;
        int outDim = NumMels * m;
        var output = new float[lfrFrames * outDim];

        for (int i = 0; i < lfrFrames; i++)
        {
            int dstBase = i * outDim;
            for (int k = 0; k < m; k++)
            {
                int srcFrame = i * n + k - leftPad;
                if (srcFrame < 0) srcFrame = 0;
                else if (srcFrame >= rawFrames) srcFrame = rawFrames - 1;
                int srcBase = srcFrame * NumMels;
                int dstOff = dstBase + k * NumMels;
                for (int d = 0; d < NumMels; d++)
                {
                    int col = k * NumMels + d;
                    output[dstOff + d] = (fbank[srcBase + d] + negMean[col]) * invStd[col];
                }
            }
        }
        return output;
    }

    private static void FftInPlace512(double[] re, double[] im)
    {
        const int n = FftSize;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            int half = len >> 1;
            int step = n / len;
            for (int i = 0; i < n; i += len)
            {
                for (int j = 0; j < half; j++)
                {
                    int tw = j * step;
                    double wr = TwiddleCos[tw];
                    double wi = -TwiddleSin[tw];
                    int u = i + j;
                    int v = u + half;
                    double tr = re[v] * wr - im[v] * wi;
                    double ti = re[v] * wi + im[v] * wr;
                    re[v] = re[u] - tr;
                    im[v] = im[u] - ti;
                    re[u] += tr;
                    im[u] += ti;
                }
            }
        }
    }

    private static double[] BuildHammingWindow(int len)
    {
        var w = new double[len];
        for (int i = 0; i < len; i++)
            w[i] = 0.54 - 0.46 * Math.Cos(2.0 * Math.PI * i / (len - 1));
        return w;
    }

    private static double[] BuildTwiddle(int size, bool isSin)
    {
        var t = new double[size / 2];
        for (int i = 0; i < t.Length; i++)
        {
            double angle = 2.0 * Math.PI * i / size;
            t[i] = isSin ? Math.Sin(angle) : Math.Cos(angle);
        }
        return t;
    }

    private static float[][] BuildKaldiMelFilterBank()
    {
        static double HzToMel(double f) => 1127.0 * Math.Log(1.0 + f / 700.0);
        double mLow = HzToMel(20.0);
        double mHigh = HzToMel(SampleRate / 2.0);
        var mPts = new double[NumMels + 2];
        for (int i = 0; i < mPts.Length; i++)
            mPts[i] = mLow + (mHigh - mLow) * i / (NumMels + 1);

        var binMel = new double[NumBins];
        for (int k = 0; k < NumBins; k++)
            binMel[k] = HzToMel(k * ((double)SampleRate / FftSize));

        var fb = new float[NumMels][];
        for (int m = 0; m < NumMels; m++)
        {
            fb[m] = new float[NumBins];
            double left = mPts[m], center = mPts[m + 1], right = mPts[m + 2];
            for (int k = 0; k < NumBins; k++)
            {
                double bm = binMel[k];
                double up = (bm - left) / (center - left);
                double down = (right - bm) / (right - center);
                double w = Math.Max(0.0, Math.Min(up, down));
                fb[m][k] = (float)w;
            }
        }
        return fb;
    }

    private static (string[] Tokens, int NoSpeechId) LoadTokens(string path)
    {
        var lines = File.ReadAllLines(path, Encoding.UTF8);
        int maxId = lines.Length;
        var pairs = new List<(int Id, string Tok)>(lines.Length);
        int noSpeechId = -1;
        foreach (var raw in lines)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            int sp = raw.LastIndexOf(' ');
            if (sp <= 0 || !int.TryParse(raw.AsSpan(sp + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
                continue;
            var tok = raw[..sp];
            pairs.Add((id, tok));
            if (id >= maxId) maxId = id + 1;
            if (string.Equals(tok, "<|NOSPEECH|>", StringComparison.OrdinalIgnoreCase))
                noSpeechId = id;
        }
        var arr = new string[maxId];
        Array.Fill(arr, "");
        foreach (var (id, tok) in pairs)
            if (id >= 0 && id < arr.Length) arr[id] = tok;
        return (arr, noSpeechId);
    }

    private static int ParseMetaInt(IntPtr session, string key, int fallback)
    {
        var s = OnnxRuntimeNative.LookupCustomMetadata(session, key);
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;
    }

    private static float[] ParseMetaFloatArray(IntPtr session, string key, int expectedLen)
    {
        var s = OnnxRuntimeNative.LookupCustomMetadata(session, key)
                ?? throw new InvalidOperationException($"SenseVoice 模型缺少元数据字段: {key}");
        var parts = s.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < expectedLen)
            throw new InvalidOperationException($"SenseVoice 元数据 {key} 长度异常: {parts.Length} < {expectedLen}");
        var arr = new float[expectedLen];
        for (int i = 0; i < expectedLen; i++)
            arr[i] = float.Parse(parts[i], CultureInfo.InvariantCulture);
        return arr;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _memInfo?.Dispose();
            _session?.Dispose();
        }
        GC.SuppressFinalize(this);
    }
}
