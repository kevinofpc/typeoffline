# -*- coding: utf-8 -*-
"""
修改微软官方 .NET 8 AppHost 可执行文件内嵌的托管入口相对路径（UTF-8，固定 1024 字节槽位）。
用法：
  python scripts/patch_apphost.py <exe_path> <old_rel_path> <new_rel_path>

示例：
  python scripts/patch_apphost.py dist/typeoffline/typeoffline.exe typeoffline.dll bin\\typeoffline.dll
  python scripts/patch_apphost.py dist/typeoffline/tools/VoiceInput.Bench.exe VoiceInput.Bench.dll ..\\bin\\VoiceInput.Bench.dll
"""
import sys


def main():
    if len(sys.argv) != 4:
        sys.exit("用法: patch_apphost.py <exe_path> <old_rel_path> <new_rel_path>")

    exe_path, old_rel, new_rel = sys.argv[1], sys.argv[2], sys.argv[3]
    old_bytes = old_rel.encode("utf-8") + b"\x00"
    new_bytes = new_rel.encode("utf-8") + b"\x00"

    if len(new_bytes) > 1024:
        sys.exit(f"新入口路径过长（>1024 字节）: {new_rel}")

    with open(exe_path, "rb") as f:
        data = bytearray(f.read())

    # 幂等支持：若已经改写为目标路径则直接校验通过
    if data.find(new_bytes) != -1 and data.find(old_bytes) == -1:
        print(f"apphost already patched: {exe_path} -> {new_rel}")
        return

    idx = data.find(old_bytes)
    if idx == -1:
        sys.exit(f"未在 {exe_path} 中找到内嵌入口路径: {old_rel}")
    if data.find(old_bytes, idx + 1) != -1:
        sys.exit(f"在 {exe_path} 中找到多处匹配 {old_rel}，中止修改以防损坏二进制")

    # 校验 .NET AppHost 1024 字节零填充槽位余量，避免越界覆盖后续段
    extra = len(new_bytes) - len(old_bytes)
    if extra > 0:
        pad_start = idx + len(old_bytes)
        pad_end = idx + len(new_bytes)
        if pad_end > len(data) or any(b != 0 for b in data[pad_start:pad_end]):
            sys.exit(f"{exe_path} 槽位零填充不足，无法安全写入 {new_rel}")

    data[idx:idx + len(new_bytes)] = new_bytes
    if len(old_bytes) > len(new_bytes):
        data[idx + len(new_bytes):idx + len(old_bytes)] = b"\x00" * (len(old_bytes) - len(new_bytes))

    with open(exe_path, "wb") as f:
        f.write(data)

    # 回读校验
    verify = open(exe_path, "rb").read()
    if verify[idx:idx + len(new_bytes)] != new_bytes:
        sys.exit(f"回读校验失败: {exe_path}")
    print(f"patched apphost: {exe_path} ({old_rel} -> {new_rel}, offset={idx})")


if __name__ == "__main__":
    main()
