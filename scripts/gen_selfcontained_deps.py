# 为手工组装的自包含目录生成 <app>.deps.json：把目录里的全部托管程序集列为 runtime 资产、原生 DLL 列为 native 资产。
# （Linux 构建机无法从 nuget.org 获取 runtime pack，因此不用 dotnet publish --self-contained，而是直接复制 Windows 运行库。）
import json
import os
import struct
import sys

def is_managed(path):
    try:
        with open(path, "rb") as f:
            d = f.read(4096)
        if d[:2] != b"MZ":
            return None
        pe = struct.unpack_from("<I", d, 0x3C)[0]
        if d[pe:pe+4] != b"PE\0\0":
            return None
        opt = pe + 24
        magic = struct.unpack_from("<H", d, opt)[0]
        dd = opt + (96 if magic == 0x10b else 112)
        rva, size = struct.unpack_from("<II", d, dd + 14 * 8)
        return size != 0
    except Exception:
        return None

out, app, rtver, version = sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4]
runtime, native = {}, {}
for name in sorted(os.listdir(out)):
    p = os.path.join(out, name)
    if not os.path.isfile(p) or not name.lower().endswith(".dll"):
        continue
    m = is_managed(p)
    if m is True:
        runtime[name] = {}
    elif m is False:
        native[name] = {}
tfm = ".NETCoreApp,Version=v8.0"
lib = f"{app}/{version}"
deps = {
    "runtimeTarget": {"name": f"{tfm}/win-x64", "signature": ""},
    "compilationOptions": {},
    "targets": {tfm: {}, f"{tfm}/win-x64": {lib: {"runtime": runtime, "native": native}}},
    "libraries": {lib: {"type": "project", "serviceable": False, "sha512": ""}},
}
json.dump(deps, open(os.path.join(out, app + ".deps.json"), "w", encoding="utf-8"), indent=1)
print(app, "managed", len(runtime), "native", len(native))
