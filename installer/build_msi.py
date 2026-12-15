# -*- coding: utf-8 -*-
r"""
生成 WiX 源文件并构建 MSI（FR-40）。

  python installer/build_msi.py <发布目录 dist/typeoffline> <输出 .msi> [版本号] [选项]

可选参数：
  --no-build                 只生成 .wxs，不编译 MSI
  --embed-cab yes|no|auto    是否将 app.cab 嵌入 MSI（Linux 下固定为 no；Windows 下 auto 在 >512MB 时用外置 cab）
  --skip-ice                 跳过 WiX light 的 ICE 校验（默认仅在 Linux/Wine 下跳过）
  --sign-cert <pfx>          代码签名证书路径（亦可通过环境变量 SIGN_CERT_PFX 传入）
  --sign-pass <pwd>          证书密码（亦可通过环境变量 SIGN_CERT_PASSWORD 传入）
  --sign-sha1 <thumbprint>   系统证书存储中的证书指纹（亦可通过环境变量 SIGN_CERT_SHA1 传入）
  --sign-timestamp <url>     时间戳服务器 URL（亦可通过环境变量 SIGN_TIMESTAMP_URL 传入）

特性：
- 按机器安装到 Program Files\typeoffline（需要管理员权限，运行程序本身不需要）；
- 支持静默安装：msiexec /i typeoffline.msi /qn
- 安装属性 POLICYFILE=<路径>：把指定的策略文件复制为 %ProgramData%\typeoffline\policy.json
- 安装属性 AUTOSTART=1：为所有用户写入开机启动（HKLM Run）；默认由程序首次运行时为当前用户写入 HKCU Run
- 卸载时删除程序文件；用户词库、配置、日志（%AppData%、%LocalAppData%）和策略文件默认保留。

用 WiX Toolset 3.14 的 candle/light 编译（环境变量 WIX3_DIR 指向 wix314-binaries 目录，或从 WIX/Program Files 自动发现）。
构建完成后自动校验安装顺序、延迟自定义动作位置、代码页 936、中文 GBK 编码与文件数，任一不过即构建失败。
"""
import argparse
import ctypes
import glob
import html
import os
import shutil
import struct
import subprocess
import sys
import tempfile
import uuid


def msi_strings_olefile(path):
    """通过 olefile 读取 MSI 字符串池，返回 (代码页, [bytes])。"""
    import olefile
    o = olefile.OleFileIO(path)
    names = {e[0]: e for e in o.listdir()}
    data = o.openstream(names["\u4840\u3f3f\u4577\u446c\u3b6a\u45e4\u4824"]).read()  # _StringData
    pool = o.openstream(names["\u4840\u3f3f\u4577\u446c\u3e6a\u44b2\u482f"]).read()  # _StringPool
    cp = struct.unpack_from("<I", pool, 0)[0] & 0xFFFF
    out, off, i = [], 0, 4
    while i + 4 <= len(pool):
        ln, ref = struct.unpack_from("<HH", pool, i)
        i += 4
        if ln == 0 and ref != 0:  # 长字符串：紧跟一个 32 位长度
            ln = struct.unpack_from("<I", pool, i)[0]
            i += 4
        out.append(data[off:off + ln])
        off += ln
    o.close()
    return cp, out


def export_tables_windows(msi_path, table_names):
    """在原生 Windows 上调用 msi.dll 的 MsiDatabaseExportW 导出指定表（原始字节），零外部依赖。"""
    msi = ctypes.windll.msi
    hdb = ctypes.c_uint32(0)
    rc = msi.MsiOpenDatabaseW(ctypes.c_wchar_p(os.path.abspath(msi_path)), ctypes.c_void_p(0), ctypes.byref(hdb))
    if rc != 0:
        raise RuntimeError(f"MsiOpenDatabaseW 失败，错误码 {rc}")
    raw_tables = {}
    tmp = tempfile.mkdtemp(prefix="msi-verify-")
    try:
        for name in table_names:
            fname = f"{name}.idt"
            rc = msi.MsiDatabaseExportW(hdb, ctypes.c_wchar_p(name), ctypes.c_wchar_p(tmp), ctypes.c_wchar_p(fname))
            if rc != 0:
                continue
            with open(os.path.join(tmp, fname), "rb") as f:
                raw_tables[name] = f.read()
    finally:
        msi.MsiCloseHandle(hdb)
        shutil.rmtree(tmp, ignore_errors=True)
    return raw_tables


def verify_msi(out, version, expected_file_count):
    """构建后校验（Windows 原生 msi.dll 与 Linux msiinfo 双平台支持），任何一项不过即失败。"""
    if os.name == "nt":
        raw = export_tables_windows(out, [
            "InstallExecuteSequence", "_ForceCodepage", "Property", "Shortcut", "File", "Error", "LaunchCondition", "Upgrade"
        ])

        def table(name):
            text = raw[name].decode("gbk", "strict")
            rows = text.splitlines()[3:]
            return [r.split("\t") for r in rows if r]

        cp_tokens = raw["_ForceCodepage"].decode("ascii", "replace").split()
        assert "936" in cp_tokens, f"数据库代码页不是 936: {cp_tokens}"

        # 核对中文字段以 GBK 正常存储、无 UTF-8 乱码残留
        utf8_marker = "已安装更新的版本。".encode("utf-8")
        gbk_marker = "已安装更新的版本。".encode("gbk")
        all_bytes = b"\n".join(raw.values())
        assert utf8_marker not in all_bytes, "检测到 UTF-8 字节残留，中文字段可能乱码"
        assert gbk_marker in all_bytes, "未在 MSI 表中找到 GBK 编码的中文字段“已安装更新的版本。”"
        non_ascii_found = ["已安装更新的版本。"]
        # 如果本机装了 olefile，额外做一次字符串池全量校验
        try:
            pool_cp, pool = msi_strings_olefile(out)
            assert pool_cp == 936, f"字符串池代码页 {pool_cp}"
            non_ascii_found = sorted({b.decode("gbk") for b in pool if any(c > 0x7F for c in b)})
            assert set(non_ascii_found) == {"已安装更新的版本。"}, f"中文字段不对: {non_ascii_found}"
        except ImportError:
            pass
    else:
        def table(name):
            rows = subprocess.check_output(["msiinfo", "export", out, name]).decode("utf-8", "replace").splitlines()[3:]
            return [r.split("\t") for r in rows if r]

        cp_tokens = subprocess.check_output(["msiinfo", "export", out, "_ForceCodepage"]).decode().split()
        assert "936" in cp_tokens, f"数据库代码页不是 936: {cp_tokens}"
        pool_cp, pool = msi_strings_olefile(out)
        assert pool_cp == 936, f"字符串池代码页 {pool_cp}"
        non_ascii_found = sorted({b.decode("gbk") for b in pool if any(c > 0x7F for c in b)})
        assert set(non_ascii_found) == {"已安装更新的版本。"}, f"中文字段不对（乱码？）: {non_ascii_found}"

    print("check: 中文字段", non_ascii_found)

    seq = {r[0]: int(r[2]) for r in table("InstallExecuteSequence")}
    # 1) RemoveExistingProducts 位置（避免错误 2613）
    rep = seq["RemoveExistingProducts"]
    assert seq["InstallValidate"] < rep < seq["InstallInitialize"] or rep > seq["InstallFinalize"], \
        f"RemoveExistingProducts 位置非法: {rep}"
    # 2) 标准动作顺序
    order = [
        "FindRelatedProducts", "LaunchConditions", "CostInitialize", "FileCost", "CostFinalize", "InstallValidate",
        "InstallInitialize", "ProcessComponents", "RemoveFiles", "InstallFiles", "CreateShortcuts",
        "WriteRegistryValues", "RegisterProduct", "PublishFeatures", "PublishProduct", "InstallFinalize",
    ]
    assert [seq[a] for a in order] == sorted(seq[a] for a in order), "标准动作顺序不对"
    # 3) 延迟自定义动作必须在 InstallInitialize 与 InstallFinalize 之间，且依赖的文件已安装
    for ca in ("CopyPolicy", "AddAutostart"):
        assert seq["InstallFiles"] < seq[ca] < seq["InstallFinalize"], ca
    assert seq["InstallInitialize"] < seq["RemoveAutostart"] < seq["RemoveFiles"], "RemoveAutostart"
    # 4) 关键字段非空
    props = {r[0]: r[1] for r in table("Property")}
    assert props.get("ProductName") and props.get("ProductVersion") == version, "ProductName/ProductVersion"
    assert "POLICYFILE" in props.get("SecureCustomProperties", "") and "AUTOSTART" in props["SecureCustomProperties"]
    assert all(r[2] for r in table("Shortcut")), "快捷方式名为空"
    assert all(r[2] for r in table("File")), "文件名为空"
    nfiles = len(table("File"))
    assert nfiles == expected_file_count, f"文件数 {nfiles} != {expected_file_count}"
    print(f"check: 通过（RemoveExistingProducts={rep}，文件 {nfiles} 个，代码页 936）")


def find_wix_dir():
    repo_root = os.path.abspath(os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
    candidates = [
        os.environ.get("WIX3_DIR"),
        os.path.join(os.environ.get("WIX", ""), "bin") if os.environ.get("WIX") else None,
        os.path.join(repo_root, ".tools", "wix314"),
        r"C:\Program Files (x86)\WiX Toolset v3.14\bin",
        r"C:\Program Files (x86)\WiX Toolset v3.11\bin",
    ]
    for c in candidates:
        if c and os.path.isfile(os.path.join(c, "candle.exe")) and os.path.isfile(os.path.join(c, "light.exe")):
            return c
    candle = shutil.which("candle.exe")
    if candle:
        return os.path.dirname(candle)
    return None


def find_signtool():
    st = shutil.which("signtool.exe")
    if st:
        return st
    kits = r"C:\Program Files (x86)\Windows Kits\10\bin"
    if os.path.isdir(kits):
        for root, _, files in os.walk(kits):
            if "x64" in root.lower() and "signtool.exe" in [f.lower() for f in files]:
                return os.path.join(root, "signtool.exe")
    return None


def sign_file_if_configured(path, cert_pfx, cert_pass, cert_sha1, timestamp_url):
    """代码签名预留步骤（PRD M3 验收要求）：配置证书后自动签名，未配置时跳过并给出提示。"""
    if not cert_pfx and not cert_sha1:
        print(f"sign: 跳过代码签名（未提供签名证书，已预留步骤）: {os.path.basename(path)}")
        return
    if os.name != "nt":
        print("sign: 当前非 Windows 环境，跳过 signtool 代码签名")
        return
    signtool = find_signtool() or sys.exit("配置了代码签名证书，但未找到 signtool.exe（请安装 Windows SDK）")
    cmd = [signtool, "sign", "/fd", "SHA256", "/d", "typeoffline"]
    if cert_pfx:
        cmd += ["/f", cert_pfx]
        if cert_pass:
            cmd += ["/p", cert_pass]
    else:
        cmd += ["/sha1", cert_sha1]
    if timestamp_url:
        cmd += ["/tr", timestamp_url, "/td", "SHA256"]
    cmd.append(os.path.abspath(path))
    subprocess.check_call(cmd)
    print(f"sign: 已签名 {os.path.basename(path)}")


def winpath(p):
    p = os.path.abspath(p)
    return p if os.name == "nt" else "Z:" + p.replace("/", "\\")


def main():
    parser = argparse.ArgumentParser(description="生成 WiX 源文件并构建 typeoffline MSI 安装包")
    parser.add_argument("src", help="发布目录（如 dist/typeoffline）")
    parser.add_argument("out", help="输出 .msi 路径")
    parser.add_argument("version", nargs="?", default="1.1.0", help="版本号（默认 1.1.0）")
    parser.add_argument("--no-build", action="store_true", help="只生成 .wxs，不编译")
    parser.add_argument("--embed-cab", choices=["yes", "no", "auto"], default="auto", help="是否内嵌 cab（默认 auto）")
    parser.add_argument("--skip-ice", action="store_true", help="跳过 light.exe 的 ICE 校验")
    parser.add_argument("--sign-cert", default=os.environ.get("SIGN_CERT_PFX", ""), help="PFX 签名证书路径")
    parser.add_argument("--sign-pass", default=os.environ.get("SIGN_CERT_PASSWORD", ""), help="PFX 证书密码")
    parser.add_argument("--sign-sha1", default=os.environ.get("SIGN_CERT_SHA1", ""), help="证书库 SHA1 指纹")
    parser.add_argument("--sign-timestamp", default=os.environ.get("SIGN_TIMESTAMP_URL", ""), help="RFC3161 时间戳 URL")
    args = parser.parse_args()

    src = os.path.abspath(args.src)
    out = os.path.abspath(args.out)
    version = args.version
    version4 = ".".join((version.split(".") + ["0"] * 4)[:4])

    if not os.path.isfile(os.path.join(src, "typeoffline.exe")):
        sys.exit(f"发布目录缺少 typeoffline.exe: {src}")

    NS = uuid.UUID("6b1c2f4e-3d0a-4a7e-9c55-1d2b6f0a9e10")
    UPGRADE_CODE = "{8F2E3A71-5B4C-4D8E-9A1F-3C6B7D2E5F90}"  # 固定不变，用于升级

    def guid(s):
        return "{" + str(uuid.uuid5(NS, s)).upper() + "}"

    def ident(prefix, s):
        return f"{prefix}_{uuid.uuid5(NS, s).hex[:20]}"

    lines = []
    comp_refs = []
    total_bytes = 0

    def walk(rel_dir, indent):
        nonlocal total_bytes
        full = os.path.join(src, rel_dir)
        for e in sorted(os.listdir(full)):
            p = os.path.join(full, e)
            rel = os.path.join(rel_dir, e) if rel_dir else e
            if os.path.isdir(p):
                did = ident("d", rel)
                lines.append(f'{indent}<Directory Id="{did}" Name="{html.escape(e)}">')
                walk(rel, indent + "  ")
                lines.append(f"{indent}</Directory>")
            else:
                if rel == "portable.txt":
                    continue  # MSI 安装版不含便携标记
                fsize = os.path.getsize(p)
                total_bytes += fsize
                cid = ident("c", rel)
                fid = ident("f", rel)
                comp_refs.append(cid)
                src_path = winpath(p)
                key = ' KeyPath="yes"'
                # 超大数据文件（模型）声明默认版本号，避免 32 位 light.exe 对数百 MB 无版本文件计算 MsiFileHash 导致内存映射失败。
                # 升级时先完整卸载旧版本（RemoveExistingProducts 在 InstallValidate 之后），不依赖文件版本比较。
                if fsize > 64 * 1024 * 1024:
                    key += f' DefaultVersion="{version4}"'
                lines.append(f'{indent}<Component Id="{cid}" Guid="{guid(rel)}" Win64="yes">')
                if rel == "typeoffline.exe":
                    lines.append(f'{indent}  <File Id="{fid}" Name="{html.escape(e)}" Source="{html.escape(src_path)}"{key}>')
                    lines.append(f'{indent}    <Shortcut Id="StartMenuShortcut" Directory="ProgramMenuFolder" Name="typeoffline" WorkingDirectory="INSTALLDIR" Icon="StartMenuIcon.exe" Advertise="yes" />')
                    lines.append(f'{indent}  </File>')
                else:
                    lines.append(f'{indent}  <File Id="{fid}" Name="{html.escape(e)}" Source="{html.escape(src_path)}"{key} />')
                lines.append(f"{indent}</Component>")

    walk("", "          ")
    exe_fid = ident("f", "typeoffline.exe")

    # 单 CAB 存在微软 MS-CAB 2GB 上限；超过 1.5GB 时自动切换 WiX 3.14 MediaTemplate 外置分卷 CAB（每卷 ≤ 1.1GB 未压缩）
    multi_cab = total_bytes > 1500 * 1024 * 1024
    if multi_cab:
        embed = "no"
    elif os.name != "nt":
        embed = "no"
    elif args.embed_cab == "auto":
        # 超过 512MB 时使用外置 app.cab：规避 32 位 light.exe 内嵌大 cab 的内存限制，也避免每台客户机 C:\Windows\Installer 多缓存一份 1GB+ 副本
        embed = "no" if total_bytes > 512 * 1024 * 1024 else "yes"
    else:
        embed = args.embed_cab

    media_xml = (
        '<MediaTemplate EmbedCab="no" MaximumUncompressedMediaSize="1100" CabinetTemplate="app{0}.cab" />'
        if multi_cab else
        f'<Media Id="1" Cabinet="app.cab" EmbedCab="{embed}" />'
    )

    wxs = f'''<?xml version="1.0" encoding="utf-8"?>
<Wix xmlns="http://schemas.microsoft.com/wix/2006/wi">
  <Product Id="*" Name="typeoffline" Language="2052" Codepage="936" Version="{version}"
           Manufacturer="typeoffline" UpgradeCode="{UPGRADE_CODE}">
    <Package InstallerVersion="500" Compressed="yes" InstallScope="perMachine" Platform="x64"
             Description="Offline Voice Input" Comments="Runs fully offline, no network features" SummaryCodepage="936" />
    {media_xml}
    <MajorUpgrade DowngradeErrorMessage="已安装更新的版本。" AllowSameVersionUpgrades="yes" Schedule="afterInstallValidate" />
    <Property Id="ARPNOMODIFY" Value="1" />
    <!-- 公共属性默认值：POLICYFILE="-" 表示不传策略文件 -->
    <Property Id="POLICYFILE" Value="-" Secure="yes" />
    <Property Id="AUTOSTART" Value="0" Secure="yes" />
    <Icon Id="AppIcon.ico" SourceFile="{winpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'src', 'VoiceInput.App', 'Assets', 'app.ico'))}" />
    <Icon Id="StartMenuIcon.exe" SourceFile="{winpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'src', 'VoiceInput.App', 'Assets', 'app.ico'))}" />
    <Property Id="ARPPRODUCTICON" Value="AppIcon.ico" />

    <Directory Id="TARGETDIR" Name="SourceDir">
      <Directory Id="ProgramFiles64Folder">
        <Directory Id="INSTALLDIR" Name="typeoffline">
{chr(10).join(lines)}
        </Directory>
      </Directory>
      <Directory Id="ProgramMenuFolder" />
      <Directory Id="CommonAppDataFolder">
        <Directory Id="PolicyDir" Name="typeoffline">
          <Component Id="c_policydir" Guid="{guid('policydir')}" Win64="yes">
            <CreateFolder />
            <RegistryValue Root="HKLM" Key="Software\\typeoffline" Name="PolicyDir" Type="string" Value="[PolicyDir]" KeyPath="yes" />
            <RegistryValue Root="HKLM" Key="Software\\typeoffline" Name="InstallDir" Type="string" Value="[INSTALLDIR]" />
          </Component>
        </Directory>
      </Directory>
    </Directory>

    <Feature Id="Main" Title="typeoffline" Level="1">
{chr(10).join(f'      <ComponentRef Id="{c}" />' for c in comp_refs)}
      <ComponentRef Id="c_policydir" />
    </Feature>

    <!-- 安装属性 POLICYFILE：把策略文件复制到 %ProgramData%\\typeoffline\\policy.json；AUTOSTART=1：为所有用户写入开机启动。
         由已安装的 typeoffline.exe 以系统权限执行（不显示界面），卸载时删除开机启动项。 -->
    <CustomAction Id="CopyPolicy" FileKey="{exe_fid}" Execute="deferred" Impersonate="no" Return="check"
                  ExeCommand="--install-policy &quot;[POLICYFILE]&quot;" />
    <CustomAction Id="AddAutostart" FileKey="{exe_fid}" Execute="deferred" Impersonate="no" Return="ignore"
                  ExeCommand="--machine-autostart on" />
    <CustomAction Id="RemoveAutostart" FileKey="{exe_fid}" Execute="deferred" Impersonate="no" Return="ignore"
                  ExeCommand="--machine-autostart off" />
    <InstallExecuteSequence>
      <Custom Action="CopyPolicy" After="InstallFiles">POLICYFILE AND POLICYFILE &lt;&gt; "-" AND NOT REMOVE</Custom>
      <Custom Action="AddAutostart" After="CopyPolicy">AUTOSTART = "1" AND NOT REMOVE</Custom>
      <Custom Action="RemoveAutostart" Before="RemoveFiles">REMOVE = "ALL"</Custom>
    </InstallExecuteSequence>
  </Product>
</Wix>
'''
    os.makedirs(os.path.dirname(out), exist_ok=True)
    wxs_path = os.path.splitext(out)[0] + ".wxs"
    with open(wxs_path, "w", encoding="utf-8") as f:
        f.write(wxs)
    print(f"wxs: {wxs_path} files: {len(comp_refs)} total: {total_bytes // 1048576} MB embedCab: {embed}")

    if args.no_build:
        return

    wix = find_wix_dir() or sys.exit("未找到 WiX Toolset 3.14，请设置 WIX3_DIR 环境变量指向含 candle.exe/light.exe 的目录")
    run = (lambda exe, *a: [os.path.join(wix, exe), *a]) if os.name == "nt" else (lambda exe, *a: ["wine", os.path.join(wix, exe), *a])
    env = dict(os.environ)
    if os.name != "nt":
        # Wine 必须用简体中文区域（ANSI 代码页 936）：否则 light 把中文的 UTF-8 字节按 cp1252 读入再转 GBK，生成乱码
        env.update({"WINEDEBUG": "-all", "LANG": "zh_CN.UTF-8", "LC_ALL": "zh_CN.UTF-8"})
        subprocess.call(["wineserver", "-k"])

    # 清理输出目录中可能残留的旧分卷 cab 文件
    for old_cab in glob.glob(os.path.join(os.path.dirname(out), "app*.cab")):
        os.remove(old_cab)

    # 将 WiX 临时目录放在输出文件所在磁盘，避免大体积分卷 CAB 写爆系统 C 盘 TEMP
    wix_tmp = os.path.join(os.path.dirname(out), "_wix_tmp")
    os.makedirs(wix_tmp, exist_ok=True)
    env["TEMP"] = wix_tmp
    env["TMP"] = wix_tmp

    obj = os.path.splitext(out)[0] + ".wixobj"
    try:
        subprocess.check_call(run("candle.exe", "-nologo", "-arch", "x64", winpath(wxs_path), "-out", winpath(obj)), env=env)
        # Windows 构建机上默认开启完整 ICE 校验（-sw1076 忽略 AllowSameVersionUpgrades 提示）；仅在 Linux/Wine 或显式 --skip-ice 时加 -sval
        light_args = ["-nologo", "-spdb", "-sw1076", winpath(obj), "-out", winpath(out)]
        if os.name != "nt" or args.skip_ice:
            light_args.insert(1, "-sval")
        subprocess.check_call(run("light.exe", *light_args), env=env)
    finally:
        if os.path.exists(obj):
            os.remove(obj)
        shutil.rmtree(wix_tmp, ignore_errors=True)

    if embed == "no":
        cabs = sorted(glob.glob(os.path.join(os.path.dirname(out), "app*.cab")))
        assert cabs and sum(os.path.getsize(c) for c in cabs) > 10 * 1024 * 1024, f"外置 app*.cab 缺失或过小: {cabs}"
        for cab in cabs:
            print(f"cab: {cab} {os.path.getsize(cab) / 1048576:.1f} MB（必须与 .msi 放在同一文件夹）")

    verify_msi(out, version, len(comp_refs))
    sign_file_if_configured(out, args.sign_cert, args.sign_pass, args.sign_sha1, args.sign_timestamp)
    print(f"msi: {out} {os.path.getsize(out) / 1048576:.2f} MB")


if __name__ == "__main__":
    main()
