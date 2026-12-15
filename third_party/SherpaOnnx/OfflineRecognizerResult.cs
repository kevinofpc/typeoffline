/// Copyright (c)  2024.5 by 东风破

using System;
using System.Runtime.InteropServices;
using System.Text;

namespace SherpaOnnx
{

    public class OfflineRecognizerResult
    {
        public OfflineRecognizerResult(IntPtr handle)
        {
            Impl impl = (Impl)Marshal.PtrToStructure(handle, typeof(Impl));

            // PtrToStringUTF8() requires .net standard 2.1
            // _text = Marshal.PtrToStringUTF8(impl.Text);

            int length = 0;

            unsafe
            {
                byte* buffer = (byte*)impl.Text;
                while (*buffer != 0)
                {
                    ++buffer;
                    length += 1;
                }
            }

            byte[] stringBuffer = new byte[length];
            Marshal.Copy(impl.Text, stringBuffer, 0, length);
            _text = Encoding.UTF8.GetString(stringBuffer);

            _tokens = new String[impl.Count];

            unsafe
            {
                byte* buf = (byte*)impl.Tokens;
                for (int i = 0; i < impl.Count; i++)
                {
                    length = 0;
                    byte* start = buf;
                    while (*buf != 0)
                    {
                        ++buf;
                        length += 1;
                    }
                    ++buf;

                    stringBuffer = new byte[length];
                    fixed (byte* pTarget = stringBuffer)
                    {
                        for (int k = 0; k < length; k++)
                        {
                            pTarget[k] = start[k];
                        }
                    }

                    _tokens[i] = Encoding.UTF8.GetString(stringBuffer);
                }
            }

            unsafe
            {
              if (impl.Timestamps != IntPtr.Zero)
              {
                float *t = (float*)impl.Timestamps;
                _timestamps = new float[impl.Count];
                fixed (float* f = _timestamps)
                {
                  for (int k = 0; k < impl.Count; k++)
                  {
                    f[k] = t[k];
                  }
                }
              }
            }

            unsafe
            {
              if (impl.Durations != IntPtr.Zero)
              {
                float *d = (float*)impl.Durations;
                _durations = new float[impl.Count];
                fixed (float* f = _durations)
                {
                  for (int k = 0; k < impl.Count; k++)
                  {
                    f[k] = d[k];
                  }
                }
              }
            }

            _lang = ReadUtf8String(impl.Lang);
            _emotion = ReadUtf8String(impl.Emotion);
            _event = ReadUtf8String(impl.Event);

            unsafe
            {
              if (impl.YsLogProbs != IntPtr.Zero && impl.Count > 0)
              {
                float* lp = (float*)impl.YsLogProbs;
                _ysLogProbs = new float[impl.Count];
                fixed (float* f = _ysLogProbs)
                {
                  for (int k = 0; k < impl.Count; k++)
                  {
                    f[k] = lp[k];
                  }
                }
              }
            }
        }

        private static string ReadUtf8String(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return "";
            int len = 0;
            unsafe
            {
                byte* b = (byte*)ptr;
                while (*b != 0) { ++b; ++len; }
            }
            if (len == 0) return "";
            var buf = new byte[len];
            Marshal.Copy(ptr, buf, 0, len);
            return Encoding.UTF8.GetString(buf);
        }

        // This struct mirrors SherpaOnnxOfflineRecognizerResult in c-api.h.
        // Field order and types must match the C layout exactly; a
        // Marshal.PtrToStructure on this struct reads raw memory from the C
        // side, so any deviation silently reads the wrong offsets. Note that
        // Durations sits near the end (after tokens_arr/json/lang/emotion/event),
        // not right after Tokens.
        [StructLayout(LayoutKind.Sequential)]
        struct Impl
        {
            public IntPtr Text;
            public IntPtr Timestamps;
            public int Count;
            public IntPtr Tokens;
            public IntPtr TokensArr;
            public IntPtr Json;
            public IntPtr Lang;
            public IntPtr Emotion;
            public IntPtr Event;
            public IntPtr Durations;
            public IntPtr YsLogProbs;
            public IntPtr SegmentTimestamps;
            public IntPtr SegmentDurations;
            public IntPtr SegmentTexts;
            public IntPtr SegmentTextsArr;
            public int SegmentCount;
        }

        private String _text;
        public String Text => _text;

        private String[] _tokens;
        public String[] Tokens => _tokens;

        private float[] _timestamps;
        public float[] Timestamps => _timestamps;

        private float[] _durations;
        public float[] Durations => _durations;

        private string _lang;
        public string Lang => _lang;

        private string _emotion;
        public string Emotion => _emotion;

        private string _event;
        public string Event => _event;

        private float[] _ysLogProbs;
        public float[] YsLogProbs => _ysLogProbs;
    }
}
