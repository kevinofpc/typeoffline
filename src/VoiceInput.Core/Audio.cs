using System.Text;

namespace VoiceInput.Core;

/// <summary>WAV 读写与简单音频处理。</summary>
public static class WavFile
{
    public const int SampleRate = 16000;

    /// <summary>读取 PCM WAV（8/16/24/32 位整型或 32 位浮点，任意声道），返回单声道 float 和采样率。</summary>
    public static (float[] Samples, int SampleRate) Read(string path)
    {
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs);
        if (Encoding.ASCII.GetString(br.ReadBytes(4)) != "RIFF") throw new InvalidDataException("不是 RIFF 文件");
        br.ReadInt32();
        if (Encoding.ASCII.GetString(br.ReadBytes(4)) != "WAVE") throw new InvalidDataException("不是 WAVE 文件");
        int channels = 1, rate = 16000, bits = 16, format = 1;
        byte[]? data = null;
        while (fs.Position + 8 <= fs.Length)
        {
            string id = Encoding.ASCII.GetString(br.ReadBytes(4));
            int size = br.ReadInt32();
            if (id == "fmt ")
            {
                format = br.ReadInt16(); channels = br.ReadInt16(); rate = br.ReadInt32();
                br.ReadInt32(); br.ReadInt16(); bits = br.ReadInt16();
                if (size > 16) br.ReadBytes(size - 16);
                if (format == 0xFFFE && size >= 26) format = 1; // WAVE_FORMAT_EXTENSIBLE：按 PCM/float 由位数推断
            }
            else if (id == "data")
            {
                data = br.ReadBytes(Math.Min(size, (int)(fs.Length - fs.Position)));
                break;
            }
            else br.ReadBytes(size + (size & 1));
        }
        if (data == null) throw new InvalidDataException("没有 data 块");
        int bytesPer = bits / 8;
        int frames = data.Length / (bytesPer * channels);
        var mono = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            float sum = 0;
            for (int c = 0; c < channels; c++)
            {
                int o = (i * channels + c) * bytesPer;
                float v = bits switch
                {
                    8 => (data[o] - 128) / 128f,
                    16 => BitConverter.ToInt16(data, o) / 32768f,
                    24 => ((data[o] | (data[o + 1] << 8) | (data[o + 2] << 16)) << 8 >> 8) / 8388608f,
                    32 when format == 3 => BitConverter.ToSingle(data, o),
                    32 => BitConverter.ToInt32(data, o) / 2147483648f,
                    _ => throw new InvalidDataException("不支持的位深 " + bits),
                };
                sum += v;
            }
            mono[i] = sum / channels;
        }
        return (mono, rate);
    }

    /// <summary>读取并转换成 16kHz 单声道。</summary>
    public static float[] Read16k(string path)
    {
        var (s, r) = Read(path);
        return r == SampleRate ? s : AudioUtil.Resample(s, r, SampleRate);
    }

    /// <summary>写 16-bit 单声道 PCM WAV。</summary>
    public static void Write(string path, float[] samples, int sampleRate = SampleRate)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        int dataLen = samples.Length * 2;
        bw.Write(Encoding.ASCII.GetBytes("RIFF")); bw.Write(36 + dataLen); bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt ")); bw.Write(16); bw.Write((short)1); bw.Write((short)1);
        bw.Write(sampleRate); bw.Write(sampleRate * 2); bw.Write((short)2); bw.Write((short)16);
        bw.Write(Encoding.ASCII.GetBytes("data")); bw.Write(dataLen);
        foreach (var f in samples) bw.Write((short)Math.Clamp(f * 32767f, -32768f, 32767f));
    }
}

public static class AudioUtil
{
    /// <summary>线性插值重采样（用于测试音频；实时录音由系统按 16kHz 采集）。</summary>
    public static float[] Resample(float[] input, int fromRate, int toRate)
    {
        if (fromRate == toRate || input.Length == 0) return input;
        // 降采样前做简单的盒式低通，避免明显混叠
        float[] src = input;
        if (toRate < fromRate)
        {
            int k = Math.Max(1, (int)Math.Round((double)fromRate / toRate));
            if (k > 1)
            {
                src = new float[input.Length];
                double acc = 0;
                for (int i = 0; i < input.Length; i++)
                {
                    acc += input[i];
                    if (i >= k) acc -= input[i - k];
                    src[i] = (float)(acc / Math.Min(i + 1, k));
                }
            }
        }
        long outLen = (long)src.Length * toRate / fromRate;
        var o = new float[outLen];
        double ratio = (double)fromRate / toRate;
        for (long i = 0; i < outLen; i++)
        {
            double pos = i * ratio;
            long i0 = (long)pos;
            double frac = pos - i0;
            float a = src[Math.Min(i0, src.Length - 1)], b = src[Math.Min(i0 + 1, src.Length - 1)];
            o[i] = (float)(a + (b - a) * frac);
        }
        return o;
    }

    public static float[] Pcm16ToFloat(byte[] buf, int offset, int count)
    {
        int n = count / 2;
        var f = new float[n];
        for (int i = 0; i < n; i++) f[i] = BitConverter.ToInt16(buf, offset + i * 2) / 32768f;
        return f;
    }

    /// <summary>均方根电平（0–1），用于音量条。</summary>
    public static float Rms(ReadOnlySpan<float> s)
    {
        if (s.Length == 0) return 0;
        double sum = 0;
        foreach (var v in s) sum += v * v;
        return (float)Math.Sqrt(sum / s.Length);
    }

    public static float[] Concat(IEnumerable<float[]> parts)
    {
        var list = parts as IList<float[]> ?? parts.ToList();
        var o = new float[list.Sum(p => p.Length)];
        int pos = 0;
        foreach (var p in list) { Array.Copy(p, 0, o, pos, p.Length); pos += p.Length; }
        return o;
    }

    public static float[] Silence(double seconds, int rate = WavFile.SampleRate) => new float[(int)(seconds * rate)];
}

/// <summary>线程安全的录音缓冲。</summary>
public sealed class AudioBuffer
{
    private readonly object _gate = new();
    private readonly List<float[]> _chunks = new();
    private int _length;

    public void Append(float[] samples)
    {
        lock (_gate) { _chunks.Add(samples); _length += samples.Length; }
    }

    public int Length { get { lock (_gate) return _length; } }

    public double Seconds => Length / (double)WavFile.SampleRate;

    public float[] ToArray() { lock (_gate) return AudioUtil.Concat(_chunks); }

    /// <summary>复制从样本位置 from 到当前末尾的音频（from 超出时返回空数组）。</summary>
    public float[] CopyFrom(int from)
    {
        lock (_gate)
        {
            if (from >= _length) return Array.Empty<float>();
            var result = new float[_length - from];
            int pos = 0, written = 0;
            foreach (var c in _chunks)
            {
                int end = pos + c.Length;
                if (end > from)
                {
                    int start = Math.Max(0, from - pos);
                    Array.Copy(c, start, result, written, c.Length - start);
                    written += c.Length - start;
                }
                pos = end;
            }
            return result;
        }
    }

    public void Clear() { lock (_gate) { _chunks.Clear(); _length = 0; } }
}
