# -*- coding: utf-8 -*-
"""
用离线中文 TTS 合成测试音频（开发期使用，PRD M0 关卡：真人录音到位前跑通流程用）。
注意：合成音频得到的数据必须标明“合成音频”，选型结论只能基于真人录音。

  python synth_corpus.py <corpus目录> <tts模型目录>

- 中文句子：Kokoro v1.1-zh（Apache-2.0），轮换多个说话人；
- 中英混合句：MeloTTS zh_en（MIT）。
生成 corpus/<类别>/<编号>.wav（16kHz 单声道 16-bit，前后各留 0.4 秒静音，模拟按键说话）。
另生成 assets/selftest_10s.wav（约 10 秒，供性能自检 FR-14 使用）。
"""
import os, sys, glob
import numpy as np
import sherpa_onnx
import soundfile as sf

corpus = sys.argv[1]
tts_dir = sys.argv[2]
out_selftest = sys.argv[3] if len(sys.argv) > 3 else None
force = "--force" in sys.argv

def kokoro():
    d = os.path.join(tts_dir, "kokoro-int8-multi-lang-v1_1")
    cfg = sherpa_onnx.OfflineTtsConfig(
        model=sherpa_onnx.OfflineTtsModelConfig(
            kokoro=sherpa_onnx.OfflineTtsKokoroModelConfig(
                model=f"{d}/model.int8.onnx", voices=f"{d}/voices.bin", tokens=f"{d}/tokens.txt",
                data_dir=f"{d}/espeak-ng-data", dict_dir=f"{d}/dict",
                lexicon=f"{d}/lexicon-us-en.txt,{d}/lexicon-zh.txt"),
            num_threads=2),
        rule_fsts=f"{d}/date-zh.fst,{d}/number-zh.fst,{d}/phone-zh.fst",
        max_num_sentences=1)
    return sherpa_onnx.OfflineTts(cfg)

def melo():
    d = os.path.join(tts_dir, "vits-melo-tts-zh_en")
    cfg = sherpa_onnx.OfflineTtsConfig(
        model=sherpa_onnx.OfflineTtsModelConfig(
            vits=sherpa_onnx.OfflineTtsVitsModelConfig(
                model=f"{d}/model.onnx", lexicon=f"{d}/lexicon.txt", tokens=f"{d}/tokens.txt", dict_dir=f"{d}/dict"),
            num_threads=2),
        rule_fsts=f"{d}/date.fst,{d}/number.fst,{d}/phone.fst,{d}/new_heteronym.fst",
        max_num_sentences=1)
    return sherpa_onnx.OfflineTts(cfg)

def to16k(samples, sr):
    samples = np.asarray(samples, dtype=np.float32)
    if sr == 16000:
        return samples
    n = int(len(samples) * 16000 / sr)
    x = np.linspace(0, len(samples) - 1, n)
    return np.interp(x, np.arange(len(samples)), samples).astype(np.float32)

def pad(a, sec=0.4):
    z = np.zeros(int(16000 * sec), dtype=np.float32)
    return np.concatenate([z, a, z])

# Kokoro v1.1-zh：说话人 3 起为中文音色（女声 zf_*、男声 zm_*），这里轮换使用
SPEAKERS = [3, 12, 25, 38, 50, 58, 66, 75, 88, 99]

k = kokoro()
m = None
count = 0
for cat in ["gongwen", "oa", "chat", "wps", "numbers", "mixed", "hotword", "distractor"]:
    files = sorted(glob.glob(os.path.join(corpus, cat, "*.txt")))
    for i, f in enumerate(files):
        wav = f[:-4] + ".wav"
        if os.path.exists(wav) and not force:
            continue
        text = open(f, encoding="utf-8").read().strip()
        tts_text = text.replace("〇", "零")  # Kokoro 词典里没有“〇”
        if cat == "mixed":
            m = m or melo()
            audio = m.generate(tts_text, sid=0, speed=1.0)
        else:
            sid = SPEAKERS[(i + hash(cat)) % len(SPEAKERS)]
            speed = 0.9 if cat == "wps" else 1.0
            audio = k.generate(tts_text, sid=sid, speed=speed)
        a = pad(to16k(audio.samples, audio.sample_rate))
        peak = float(np.max(np.abs(a))) or 1.0
        a = a / peak * 0.7
        sf.write(wav, a, 16000, subtype="PCM_16")
        count += 1
print("synthesized", count)

if out_selftest:
    text = "根据公司统一部署，定于下周三上午九点召开年度工作会议，请各部门负责人准时参加，并提前准备好汇报材料。"
    audio = k.generate(text, sid=25, speed=1.0)
    a = to16k(audio.samples, audio.sample_rate)
    a = a / (float(np.max(np.abs(a))) or 1.0) * 0.7
    target = 10 * 16000
    if len(a) < target:
        a = np.concatenate([a, np.zeros(target - len(a), dtype=np.float32)])
    else:
        a = a[:target]
    os.makedirs(os.path.dirname(out_selftest), exist_ok=True)
    sf.write(out_selftest, a, 16000, subtype="PCM_16")
    print("selftest", len(a) / 16000.0, "s")
