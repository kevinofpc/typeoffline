# 生成繁体→简体转换表（Qwen3-ASR 偶尔输出繁体字）。来源：OpenCC 词典 TSCharacters.txt、TSPhrases.txt（Apache-2.0），
# 取自 PyPI 包 opencc-python-reimplemented 0.1.7。只保留“映射结果不含原字”的单字（例如“乾→干 乾”这种兼作简体的字不转），
# 避免把本来就是简体的文本改坏。
# 用法: python gen_t2s.py <TSCharacters.txt> <TSPhrases.txt> <输出文件>
import sys
chars, phrases = [], []
for line in open(sys.argv[1], encoding="utf-8"):
    p = line.rstrip("\n").split("\t")
    if len(p) != 2:
        continue
    src, targets = p[0], p[1].split(" ")
    if len(src) != 1 or src in targets:
        continue
    chars.append(src + "\t" + targets[0])
for line in open(sys.argv[2], encoding="utf-8"):
    p = line.rstrip("\n").split("\t")
    if len(p) != 2:
        continue
    phrases.append(p[0] + "\t" + p[1].split(" ")[0])
with open(sys.argv[3], "w", encoding="utf-8") as f:
    f.write("# 繁体→简体，来源 OpenCC (Apache-2.0)。格式：繁<TAB>简；先词后字\n")
    f.write("\n".join(phrases) + "\n" + "\n".join(chars) + "\n")
print(len(chars), "chars", len(phrases), "phrases")
