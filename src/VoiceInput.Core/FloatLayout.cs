namespace VoiceInput.Core;

/// <summary>
/// P1-1 胶囊浮窗 12 柱实时声波包络计算（纯函数/状态机，零 UI 依赖，便于对抗性单测）：
/// 对数刻度映射 + 快起慢落平滑 + 有机波纹调制，对 NaN/Infinity/负数/爆音输入严格钳位不崩溃。
/// </summary>
public sealed class WaveformEnvelope
{
    public const int BarCount = 12;

    private static readonly double[] ShapeWeights =
    {
        0.30, 0.44, 0.60, 0.76, 0.90, 1.00, 1.00, 0.90, 0.76, 0.60, 0.44, 0.30,
    };

    private readonly double[] _smoothed = new double[BarCount];
    private double _phase;

    public void Reset()
    {
        Array.Clear(_smoothed);
        _phase = 0;
    }

    /// <summary>将 RMS 电平（可能含非法浮点值）转为 12 根声波柱像素高度，保证结果有限且严格落在 [minHeight, maxHeight]。</summary>
    public double[] NextHeights(float rawRms, double minHeight = 4.0, double maxHeight = 22.0)
    {
        if (double.IsNaN(minHeight) || double.IsInfinity(minHeight) || minHeight < 1) minHeight = 4.0;
        if (double.IsNaN(maxHeight) || double.IsInfinity(maxHeight) || maxHeight < minHeight) maxHeight = minHeight + 16.0;

        double level = 0;
        if (float.IsFinite(rawRms) && rawRms > 0f)
        {
            double db = 20.0 * Math.Log10(Math.Max(rawRms, 1e-5));
            level = Math.Clamp((db + 52.0) / 40.0, 0.0, 1.0);
        }

        _phase = (_phase + 0.42) % (Math.PI * 200.0);
        var heights = new double[BarCount];
        double span = maxHeight - minHeight;

        for (int i = 0; i < BarCount; i++)
        {
            // 有机对称波纹调制：静默时微弱呼吸，说话时中间高两侧低平滑起伏
            double wave = 0.78 + 0.22 * Math.Sin(_phase + i * 0.75);
            double idleBreath = 0.06 * (0.5 + 0.5 * Math.Sin(_phase * 0.5 + i * 0.55));
            double target = level > 0.02
                ? Math.Clamp(level * ShapeWeights[i] * wave, 0.0, 1.0)
                : idleBreath * ShapeWeights[i];

            double alpha = target > _smoothed[i] ? 0.65 : 0.24; // 快起慢落
            _smoothed[i] = _smoothed[i] + (target - _smoothed[i]) * alpha;
            double h = minHeight + span * Math.Clamp(_smoothed[i], 0.0, 1.0);
            heights[i] = double.IsFinite(h) ? Math.Clamp(h, minHeight, maxHeight) : minHeight;
        }
        return heights;
    }
}

/// <summary>
/// v1.8.0 豆包深黑悬浮胶囊 20 柱 60fps 零分配声波包络状态机（纯逻辑，零 UI 依赖）：
/// 复现豆包输入法“两侧微圆点平滑过渡、中间多峰灵动起伏”的对称声波形态；
/// 使用外部预分配 Span 输出，60fps 渲染循环零 GC 分配，且对 NaN/Infinity/负数/爆音严格钳位。
/// </summary>
public sealed class DoubaoWaveEnvelope
{
    public const int BarCount = 20;

    // 对齐豆包实拍声波：左右 3 根柔和收敛为小圆点，中段形成主峰与副峰
    private static readonly double[] ShapeWeights =
    {
        0.09, 0.13, 0.18, 0.27, 0.42, 0.56, 0.44, 0.36, 0.54, 0.86,
        1.00, 0.80, 0.52, 0.38, 0.48, 0.40, 0.26, 0.18, 0.13, 0.09,
    };

    private readonly double[] _smoothed = new double[BarCount];
    private double _phase;

    public void Reset()
    {
        Array.Clear(_smoothed);
        _phase = 0;
    }

    /// <summary>将 RMS 电平写入预分配的 20 元素 Span，零堆分配，严格保证有限且落在 [minHeight, maxHeight]。</summary>
    public void FillHeights(float rawRms, Span<double> destination, double minHeight = 3.2, double maxHeight = 21.5)
    {
        if (destination.Length < BarCount)
            throw new ArgumentException($"需要至少 {BarCount} 个元素", nameof(destination));

        if (!double.IsFinite(minHeight) || minHeight < 1.0) minHeight = 3.2;
        if (!double.IsFinite(maxHeight) || maxHeight < minHeight) maxHeight = minHeight + 18.0;

        double level = 0.0;
        if (float.IsFinite(rawRms) && rawRms > 0f)
        {
            double db = 20.0 * Math.Log10(Math.Max(rawRms, 1e-5));
            level = Math.Clamp((db + 52.0) / 38.0, 0.0, 1.0);
        }

        // 60fps 步进相位（约每帧 ~16ms）
        _phase = (_phase + 0.17) % (Math.PI * 200.0);
        double span = maxHeight - minHeight;

        for (int i = 0; i < BarCount; i++)
        {
            // 双谐波有机流动，避免所有柱子同步机械跳动
            double wave = 0.72 + 0.18 * Math.Sin(_phase + i * 0.62) + 0.10 * Math.Cos(_phase * 1.45 - i * 0.48);
            double idleBreath = 0.055 * (0.5 + 0.5 * Math.Sin(_phase * 0.55 + i * 0.45));
            double target = level > 0.02
                ? Math.Clamp(level * ShapeWeights[i] * wave, 0.0, 1.0)
                : idleBreath * ShapeWeights[i];

            // 60fps 丝滑阻尼：快起慢落
            double alpha = target > _smoothed[i] ? 0.38 : 0.14;
            _smoothed[i] = _smoothed[i] + (target - _smoothed[i]) * alpha;
            double h = minHeight + span * Math.Clamp(_smoothed[i], 0.0, 1.0);
            destination[i] = double.IsFinite(h) ? Math.Clamp(h, minHeight, maxHeight) : minHeight;
        }
    }

    /// <summary>便携数组重载（便于测试或低频调用）。</summary>
    public double[] NextHeights(float rawRms, double minHeight = 3.2, double maxHeight = 21.5)
    {
        var dst = new double[BarCount];
        FillHeights(rawRms, dst, minHeight, maxHeight);
        return dst;
    }
}

/// <summary>物理像素矩形（支持多显示器负坐标）。</summary>
public readonly record struct IntRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
}

/// <summary>文本插入点屏幕物理坐标。</summary>
public readonly record struct CaretAnchor(int X, int Y, int Height);

/// <summary>
/// P1-1 多屏 DPI 安全定位器（纯函数）：
/// 优先停靠在光标下方；靠近底部自动翻到光标上方；取不到或坐标异常时居中于工作区底部；
/// 严格钳位在目标显示器工作区内（完整兼容左侧副屏负坐标与 100%–200% DPI 缩放）。
/// </summary>
public static class FloatPositioner
{
    public const int CaretGapPx = 8;
    public const int BottomMarginPx = 52;
    public const int EdgePaddingPx = 8;

    public static (int X, int Y, bool UsedCaret) Compute(
        CaretAnchor? caret,
        IntRect workArea,
        int windowWidth,
        int windowHeight,
        (int X, int Y)? lockedAnchor = null)
    {
        int w = Math.Max(1, windowWidth);
        int h = Math.Max(1, windowHeight);

        int areaLeft = Math.Min(workArea.Left, workArea.Right);
        int areaRight = Math.Max(workArea.Left, workArea.Right);
        int areaTop = Math.Min(workArea.Top, workArea.Bottom);
        int areaBottom = Math.Max(workArea.Top, workArea.Bottom);

        int x, y;
        bool usedCaret = false;

        bool validCaret = caret is { } c &&
                          c.X > -30000 && c.X < 30000 &&
                          c.Y > -30000 && c.Y < 30000 &&
                          c.Height is >= 0 and <= 4000;

        if (lockedAnchor is { } anchor)
        {
            x = anchor.X;
            y = anchor.Y;
            usedCaret = true;
        }
        else if (validCaret && caret is { } cv)
        {
            x = cv.X - Math.Min(36, w / 4);
            y = cv.Y + CaretGapPx;
            if (y + h > areaBottom - EdgePaddingPx)
            {
                int aboveY = cv.Y - Math.Max(16, cv.Height) - h - CaretGapPx;
                if (aboveY >= areaTop + EdgePaddingPx) y = aboveY;
            }
            usedCaret = true;
        }
        else
        {
            x = areaLeft + (areaRight - areaLeft - w) / 2;
            y = areaBottom - h - BottomMarginPx;
        }

        // 严格钳位在屏幕工作区内（即使窗口大于工作区也安全固定到左上角，绝不越界倒挂）
        int maxX = areaRight - w - EdgePaddingPx;
        int minX = areaLeft + EdgePaddingPx;
        if (maxX < minX) x = areaLeft;
        else x = Math.Clamp(x, minX, maxX);

        int maxY = areaBottom - h - EdgePaddingPx;
        int minY = areaTop + EdgePaddingPx;
        if (maxY < minY) y = areaTop;
        else y = Math.Clamp(y, minY, maxY);

        return (x, y, usedCaret);
    }

    /// <summary>
    /// v1.9.0 固定屏幕正中下方定位（纯函数）：
    /// 始终在目标显示器工作区水平绝对居中、悬停于任务栏上方 <paramref name="bottomMarginPx"/> 物理像素处，
    /// 严格钳位在工作区内（完整兼容多屏负坐标与 100%–200% DPI 缩放）。
    /// </summary>
    public static (int X, int Y) ComputeBottomCenter(
        IntRect workArea,
        int windowWidth,
        int windowHeight,
        int bottomMarginPx = 24)
    {
        int w = Math.Max(1, windowWidth);
        int h = Math.Max(1, windowHeight);
        int margin = Math.Max(EdgePaddingPx, bottomMarginPx);

        int areaLeft = Math.Min(workArea.Left, workArea.Right);
        int areaRight = Math.Max(workArea.Left, workArea.Right);
        int areaTop = Math.Min(workArea.Top, workArea.Bottom);
        int areaBottom = Math.Max(workArea.Top, workArea.Bottom);

        int x = areaLeft + (areaRight - areaLeft - w) / 2;
        int y = areaBottom - h - margin;

        int maxX = areaRight - w - EdgePaddingPx;
        int minX = areaLeft + EdgePaddingPx;
        if (maxX < minX) x = areaLeft;
        else x = Math.Clamp(x, minX, maxX);

        int maxY = areaBottom - h - EdgePaddingPx;
        int minY = areaTop + EdgePaddingPx;
        if (maxY < minY) y = areaTop;
        else y = Math.Clamp(y, minY, maxY);

        return (x, y);
    }
}
