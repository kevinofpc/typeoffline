# 生成 VoiceInput.Text 使用的离线数据（开发期运行一次，产物随源码提交）
#   pinyin.txt       单字拼音表（带声调数字，多音字按常用度排序），来源 pypinyin (MIT)
#   common_words.txt 常用词表（用于 FR-23 常用词保护），来源 jieba dict.txt (MIT)
# 用法: pip install pypinyin jieba && python gen_text_data.py <输出目录>
import sys
import os
import re
from pypinyin import pinyin, Style
from pypinyin.constants import PINYIN_DICT
import jieba
out = sys.argv[1]
lines = []
for cp in sorted(PINYIN_DICT.keys()):
    ch = chr(cp)
    if not (0x3400 <= cp <= 0x9FFF or ch == '〇'):
        continue
    r = pinyin(ch, style=Style.TONE3, heteronym=True, neutral_tone_with_five=True)[0]
    r = [x for x in r if re.fullmatch(r"[a-zü]+[1-5]", x.replace('v', 'ü'))]
    if r:
        lines.append(ch + "\t" + ",".join(dict.fromkeys(x.replace('ü', 'v') for x in r)))
with open(os.path.join(out, "pinyin.txt"), "w", encoding="utf-8") as f:
    pypinyin_ver = __import__('pypinyin').__version__
    f.write(f"# 来源: pypinyin {pypinyin_ver} (MIT)  格式: 字<TAB>拼音1,拼音2（声调数字，5=轻声，v=ü）\n")
    f.write("\n".join(lines) + "\n")
dict_path = os.path.join(os.path.dirname(jieba.__file__), "dict.txt")
words = []
for line in open(dict_path, encoding="utf-8"):
    p = line.split()
    if len(p) < 2:
        continue
    w, freq = p[0], int(p[1])
    if 2 <= len(w) <= 4 and re.fullmatch(r"[一-鿿]+", w) and freq >= int(sys.argv[2] if len(sys.argv) > 2 else 30):
        words.append(w)
with open(os.path.join(out, "common_words.txt"), "w", encoding="utf-8") as f:
    f.write("# 来源: jieba 0.42.1 dict.txt (MIT)，2–4 字、词频阈值以上的常用词\n")
    f.write("\n".join(words) + "\n")
print(len(lines), "chars;", len(words), "words")
