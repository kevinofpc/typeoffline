# -*- coding: utf-8 -*-
r"""
将 WiX MSI（及同目录外置 app*.cab）封装为单文件离线安装程序 typeoffline-<版本>-setup.exe。

  python installer/build_bundle.py <输入 .msi> <输出 -setup.exe> [版本号] [选项]

特性：
- 基于仓库内置 .tools\wix314 Burn（WixBalExtension），纯离线零联网（HC-1）：
  - 所有 MSI 与外置 app*.cab 均内嵌至单文件 AttachedContainer（无任何 DownloadUrl / UpdateUrl / 外链）；
  - 使用 -dcl:none 避免对已压缩的 app.cab 重复压缩，单文件封装快速且体积紧凑；
  - MsiPackage 使用 Cache="no"，安装完成后自动释放临时缓存，避免多占 1GB+ 系统盘空间。
- 图标与界面：
  - .exe 本身在资源管理器中显示产品话筒图标（src\VoiceInput.App\Assets\app.ico）；
  - 安装窗口内同步展示从 app.ico 提取的 64x64 话筒 Logo，全中文界面；
  - 保留标准安装 / 卸载 / 覆盖升级（兼容从旧版独立 MSI 或旧版 setup.exe 升级，保留用户词库与设置）；
  - 保留企业静默部署参数：/quiet InstallFolder=... POLICYFILE=... AUTOSTART=1。
- 构建后自动校验：PE 图标资源、零网络 DLL 导入、UX 清单零外链与完整内嵌校验。
"""
import argparse
import glob
import html
import os
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET


# 固定不变的 Burn Bundle UpgradeCode（须与 MSI UpgradeCode 区分，用于 Burn 跨版本覆盖升级）
BUNDLE_UPGRADE_CODE = "{9A4F6B28-7C13-4E91-B5D2-8E3A1C7F4D62}"

FORBIDDEN_NETWORK_DLLS = {
    "wininet.dll",
    "winhttp.dll",
    "ws2_32.dll",
    "wsock32.dll",
    "urlmon.dll",
    "dnsapi.dll",
    "iphlpapi.dll",
    "rasapi32.dll",
}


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


def extract_png_from_ico(ico_path, target_size=64):
    """从多分辨率 ICO 中直接提取 PNG 帧（优先 64x64），零第三方依赖。"""
    with open(ico_path, "rb") as f:
        data = f.read()
    reserved, typ, count = struct.unpack_from("<HHH", data, 0)
    if reserved != 0 or typ != 1 or count < 1:
        raise ValueError(f"无效的 ICO 文件: {ico_path}")

    png_frames = []
    for i in range(count):
        w, h, _, _, _, _, size, offset = struct.unpack_from("<BBBBHHII", data, 6 + i * 16)
        w = w or 256
        h = h or 256
        chunk = data[offset:offset + size]
        if chunk.startswith(b"\x89PNG\r\n\x1a\n"):
            png_frames.append((w, h, chunk))

    if not png_frames:
        raise ValueError(f"ICO 中未找到 PNG 编码帧: {ico_path}")

    for w, h, chunk in png_frames:
        if w == target_size and h == target_size:
            return chunk
    # 回退到最接近 target_size 且不小于它的帧
    png_frames.sort(key=lambda item: (abs(item[0] - target_size), -item[0]))
    return png_frames[0][2]


def parse_pe_info(pe_bytes):
    """解析 PE 节表与导入 DLL 列表（纯标准库，支持 32/64 位 PE）。"""
    if pe_bytes[:2] != b"MZ":
        raise AssertionError("不是有效的 MZ/PE 文件")
    e_lfanew = struct.unpack_from("<I", pe_bytes, 0x3C)[0]
    if pe_bytes[e_lfanew:e_lfanew + 4] != b"PE\x00\x00":
        raise AssertionError("缺少 PE 头签名")
    num_sections = struct.unpack_from("<H", pe_bytes, e_lfanew + 6)[0]
    opt_size = struct.unpack_from("<H", pe_bytes, e_lfanew + 20)[0]
    magic = struct.unpack_from("<H", pe_bytes, e_lfanew + 24)[0]

    sec_off = e_lfanew + 24 + opt_size
    sections = []
    pe_end = 0
    for i in range(num_sections):
        off = sec_off + i * 40
        name = pe_bytes[off:off + 8].rstrip(b"\x00").decode("ascii", "replace")
        vsize, vaddr, rsize, rptr = struct.unpack_from("<IIII", pe_bytes, off + 8)
        sections.append((name, vaddr, vsize, rptr, rsize))
        pe_end = max(pe_end, rptr + rsize)

    def rva_to_off(rva):
        for _, va, vs, rp, rs in sections:
            if va <= rva < va + max(vs, rs):
                return rp + (rva - va)
        return None

    dd_off = e_lfanew + 24 + (96 if magic == 0x10B else 112)
    imp_rva, _ = struct.unpack_from("<II", pe_bytes, dd_off + 8)
    imports = []
    if imp_rva:
        imp_off = rva_to_off(imp_rva)
        while imp_off is not None and imp_off + 20 <= len(pe_bytes):
            _, _, _, name_rva, _ = struct.unpack_from("<IIIII", pe_bytes, imp_off)
            if name_rva == 0:
                break
            noff = rva_to_off(name_rva)
            end = pe_bytes.index(b"\x00", noff)
            imports.append(pe_bytes[noff:end].decode("ascii", "replace"))
            imp_off += 20

    return sections, imports, pe_end


def sign_bundle_if_configured(out_path, wix_dir, cert_pfx, cert_pass, cert_sha1, timestamp_url):
    """按 WiX 官方 Burn 流程签名（先签 engine，再附加回 bundle 并签名）；未配置证书时跳过。"""
    if not cert_pfx and not cert_sha1:
        print(f"sign: 跳过代码签名（未提供签名证书，已预留步骤）: {os.path.basename(out_path)}")
        return
    if os.name != "nt":
        print("sign: 当前非 Windows 环境，跳过 signtool 代码签名")
        return

    signtool = find_signtool() or sys.exit("配置了代码签名证书，但未找到 signtool.exe（请安装 Windows SDK）")
    insignia = os.path.join(wix_dir, "insignia.exe")
    if not os.path.isfile(insignia):
        sys.exit(f"缺少 insignia.exe，无法签名 Burn 安装包: {insignia}")

    def sign_one(target):
        cmd = [signtool, "sign", "/fd", "SHA256", "/d", "typeoffline Setup"]
        if cert_pfx:
            cmd += ["/f", cert_pfx]
            if cert_pass:
                cmd += ["/p", cert_pass]
        else:
            cmd += ["/sha1", cert_sha1]
        if timestamp_url:
            cmd += ["/tr", timestamp_url, "/td", "SHA256"]
        cmd.append(os.path.abspath(target))
        subprocess.check_call(cmd)

    engine_tmp = out_path + ".engine.exe"
    try:
        subprocess.check_call([insignia, "-ib", out_path, "-o", engine_tmp])
        sign_one(engine_tmp)
        subprocess.check_call([insignia, "-ab", engine_tmp, out_path, "-o", out_path])
        sign_one(out_path)
        print(f"sign: 已完成 Burn 引擎与引导包双层签名: {os.path.basename(out_path)}")
    finally:
        if os.path.exists(engine_tmp):
            os.remove(engine_tmp)


def verify_bundle(exe_path, expected_logo_png, expected_msi_name, expected_cabs, version):
    """构建后自动校验：图标资源、HC-1 零网络 DLL、UX 清单零外链与完整内嵌载荷。"""
    with open(exe_path, "rb") as f:
        # 前 4MB 完整覆盖 Burn PE 头（~0.5MB）+ UX CAB 容器（~0.3MB）
        head = f.read(4 * 1024 * 1024)

    sections, exe_imports, pe_end = parse_pe_info(head)
    sec_map = {s[0]: s for s in sections}
    assert ".wixburn" in sec_map, "缺少 .wixburn 节，不是合法的 WiX Burn 安装程序"
    assert ".rsrc" in sec_map, "缺少 .rsrc 资源节"

    # 1) 校验 PE 图标资源包含产品话筒图标（app.ico）
    _, _, _, rsrc_ptr, rsrc_sz = sec_map[".rsrc"]
    rsrc_bytes = head[rsrc_ptr:rsrc_ptr + rsrc_sz]
    assert expected_logo_png in rsrc_bytes, "安装程序 .rsrc 资源节未包含产品话筒图标（app.ico）"

    # 2) HC-1 校验：Burn 引导引擎零网络 DLL 导入
    bad_exe_dlls = [d for d in exe_imports if d.lower() in FORBIDDEN_NETWORK_DLLS]
    assert not bad_exe_dlls, f"HC-1 失败：setup.exe 导入了网络 DLL: {bad_exe_dlls}"

    # 3) 提取并校验紧随 PE 后的 UX CAB（无需解压 1GB+ 主载荷，毫秒级完成）
    ux_cab_off = head.find(b"MSCF", pe_end)
    assert ux_cab_off >= 0, "未在 PE 尾部找到 Burn UX 容器（MSCF）"
    ux_cab_size = struct.unpack_from("<I", head, ux_cab_off + 8)[0]
    assert ux_cab_off + ux_cab_size <= len(head), f"UX CAB 超过预期大小: {ux_cab_size}"

    tmp = tempfile.mkdtemp(prefix="bundle-verify-")
    try:
        ux_cab_path = os.path.join(tmp, "ux.cab")
        ux_out = os.path.join(tmp, "ux")
        os.makedirs(ux_out, exist_ok=True)
        with open(ux_cab_path, "wb") as f:
            f.write(head[ux_cab_off:ux_cab_off + ux_cab_size])
        subprocess.check_call(
            ["expand.exe", ux_cab_path, "-F:*", ux_out],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )

        # 读取 manifest.xml（Burn UX CAB 中固定名为 0）
        manifest_path = os.path.join(ux_out, "0")
        assert os.path.isfile(manifest_path), "UX 容器缺少 Burn manifest（文件 0）"
        manifest_text = open(manifest_path, "r", encoding="utf-8").read()

        # 校验零外链/零下载 URL（排除 XML 命名空间声明 xmlns="http://schemas.microsoft.com/wix/2008/Burn"）
        ns = {"b": "http://schemas.microsoft.com/wix/2008/Burn"}
        root = ET.fromstring(manifest_text)
        assert root.find("b:Update", ns) is None, "HC-1 失败：Burn 清单包含 <Update> 联网更新配置"
        for elem in root.iter():
            for attr_k, attr_v in elem.attrib.items():
                kl = attr_k.lower()
                vl = attr_v.lower()
                assert kl not in {"downloadurl", "updateurl", "abouturl", "helpurl"}, (
                    f"HC-1 失败：Burn 清单包含外链属性 {attr_k}={attr_v}"
                )
                assert "http://" not in vl and "https://" not in vl, (
                    f"HC-1 失败：Burn 清单包含 HTTP/HTTPS 外链 {attr_k}={attr_v}"
                )

        # 校验 UX 载荷（wixstdba.dll 零网络导入 + logo.png 与 app.ico 一致 + 中文 wxl）
        ux_payloads = {p.attrib["FilePath"]: p.attrib["SourcePath"] for p in root.findall("b:UX/b:Payload", ns)}
        assert "wixstdba.dll" in ux_payloads, "UX 缺少 wixstdba.dll"
        ba_bytes = open(os.path.join(ux_out, ux_payloads["wixstdba.dll"]), "rb").read()
        _, ba_imports, _ = parse_pe_info(ba_bytes)
        bad_ba_dlls = [d for d in ba_imports if d.lower() in FORBIDDEN_NETWORK_DLLS]
        assert not bad_ba_dlls, f"HC-1 失败：wixstdba.dll 导入了网络 DLL: {bad_ba_dlls}"

        assert "logo.png" in ux_payloads, "UX 缺少 logo.png"
        actual_logo = open(os.path.join(ux_out, ux_payloads["logo.png"]), "rb").read()
        assert actual_logo == expected_logo_png, "安装界面 logo.png 与 app.ico 64x64 图标不一致"

        assert "thm.wxl" in ux_payloads, "UX 缺少 thm.wxl"
        wxl_text = open(os.path.join(ux_out, ux_payloads["thm.wxl"]), "r", encoding="utf-8").read()
        assert 'Culture="zh-cn"' in wxl_text and "纯离线" in wxl_text, "UX 语言包不是预期的简体中文配置"

        # 校验所有安装载荷均完整内嵌在 WixAttachedContainer
        payloads = {p.attrib["FilePath"]: p.attrib for p in root.findall("b:Payload", ns)}
        expected_files = [expected_msi_name] + [os.path.basename(c) for c in expected_cabs]
        for fname in expected_files:
            assert fname in payloads, f"Burn 清单缺少内嵌文件: {fname}"
            assert payloads[fname].get("Packaging") == "embedded", f"{fname} 未内嵌到单文件 exe"
            assert payloads[fname].get("Container") == "WixAttachedContainer", f"{fname} 未归入 AttachedContainer"

        # 校验 UpgradeCode 与 MSI 关键属性
        rel_bundle = root.find("b:RelatedBundle", ns)
        assert rel_bundle is not None and rel_bundle.attrib.get("Id") == BUNDLE_UPGRADE_CODE
        msi_el = root.find("b:Chain/b:MsiPackage", ns)
        assert msi_el is not None and msi_el.attrib.get("Cache") == "no"
        assert msi_el.attrib.get("Version") == version, f"MSI 版本不匹配: {msi_el.attrib.get('Version')} != {version}"
        msi_props = {mp.attrib["Id"]: mp.attrib["Value"] for mp in msi_el.findall("b:MsiProperty", ns)}
        assert msi_props.get("ARPSYSTEMCOMPONENT") == "1", "未隐藏独立 MSI 卸载项（可能导致控制面板重复条目）"
        assert msi_props.get("INSTALLDIR") == "[InstallFolder]"
        assert msi_props.get("POLICYFILE") == "[POLICYFILE]"
        assert msi_props.get("AUTOSTART") == "[AUTOSTART]"

        # 校验 BootstrapperApplicationData.xml 中 LicenseUrl 为空（无外链弹窗）
        ba_data_path = os.path.join(ux_out, ux_payloads["BootstrapperApplicationData.xml"])
        ba_data_text = open(ba_data_path, "r", encoding="utf-16").read()
        assert 'LicenseUrl=""' in ba_data_text, "BootstrapperApplicationData.xml 的 LicenseUrl 非空"

        print(
            f"check: 通过（图标已内嵌，HC-1 零网络 DLL [engine={len(exe_imports)}, ba={len(ba_imports)}]，"
            f"零外链，已完整封装 {', '.join(expected_files)}）"
        )
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


def main():
    repo_root = os.path.abspath(os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
    default_icon = os.path.join(repo_root, "src", "VoiceInput.App", "Assets", "app.ico")

    parser = argparse.ArgumentParser(description="使用 WiX 3.14 Burn 构建 typeoffline 单文件离线安装程序 (.exe)")
    parser.add_argument("msi", help="输入 MSI 路径（如 dist/typeoffline-2.4.0-win-x64.msi）")
    parser.add_argument("out", help="输出单文件安装程序路径（如 dist/typeoffline-2.4.0-setup.exe）")
    parser.add_argument("version", nargs="?", default="2.4.0", help="版本号（默认 2.4.0）")
    parser.add_argument("--icon", default=default_icon, help="产品图标 .ico 路径（默认 src/VoiceInput.App/Assets/app.ico）")
    parser.add_argument("--no-build", action="store_true", help="仅生成 .wxs，不编译 .exe")
    parser.add_argument("--verify-only", action="store_true", help="仅校验已生成的 -setup.exe，不重新编译")
    parser.add_argument("--sign-cert", default=os.environ.get("SIGN_CERT_PFX", ""), help="PFX 签名证书路径")
    parser.add_argument("--sign-pass", default=os.environ.get("SIGN_CERT_PASSWORD", ""), help="PFX 证书密码")
    parser.add_argument("--sign-sha1", default=os.environ.get("SIGN_CERT_SHA1", ""), help="证书库 SHA1 指纹")
    parser.add_argument("--sign-timestamp", default=os.environ.get("SIGN_TIMESTAMP_URL", ""), help="RFC3161 时间戳 URL")
    args = parser.parse_args()

    msi_path = os.path.abspath(args.msi)
    out_path = os.path.abspath(args.out)
    icon_path = os.path.abspath(args.icon)
    version = args.version

    if not os.path.isfile(msi_path):
        sys.exit(f"缺少输入 MSI 文件: {msi_path}")
    if not os.path.isfile(icon_path):
        sys.exit(f"缺少产品图标文件: {icon_path}")

    installer_dir = os.path.dirname(os.path.abspath(__file__))
    theme_path = os.path.join(installer_dir, "bundle_theme.xml")
    loc_path = os.path.join(installer_dir, "bundle_zh-cn.wxl")
    if not os.path.isfile(theme_path) or not os.path.isfile(loc_path):
        sys.exit(f"缺少 Burn 主题或中文语言文件: {theme_path}, {loc_path}")

    msi_dir = os.path.dirname(msi_path)
    cabs = sorted(glob.glob(os.path.join(msi_dir, "app*.cab")))
    total_payload_bytes = os.path.getsize(msi_path) + sum(os.path.getsize(c) for c in cabs)
    if total_payload_bytes > 1950 * 1024 * 1024:
        sys.exit(
            f"MSI + CAB 总大小 {total_payload_bytes / 1048576:.1f} MB 接近 MS-CAB 2048 MB 单容器上限，"
            f"请精简模型或使用外置 MSI + 分卷 CAB 交付。"
        )

    os.makedirs(os.path.dirname(out_path), exist_ok=True)
    wix_tmp = os.path.join(os.path.dirname(out_path), "_wix_burn_tmp")
    os.makedirs(wix_tmp, exist_ok=True)

    logo_png_bytes = extract_png_from_ico(icon_path, target_size=64)
    if args.verify_only:
        shutil.rmtree(wix_tmp, ignore_errors=True)
        if not os.path.isfile(out_path):
            sys.exit(f"缺少待校验的 setup.exe: {out_path}")
        verify_bundle(out_path, logo_png_bytes, os.path.basename(msi_path), cabs, version)
        print(f"setup: {out_path} {os.path.getsize(out_path) / 1048576:.2f} MB")
        return

    logo_png_path = os.path.join(wix_tmp, "logo.png")
    with open(logo_png_path, "wb") as f:
        f.write(logo_png_bytes)

    wxs_path = os.path.splitext(out_path)[0] + ".wxs"
    wxs = f'''<?xml version="1.0" encoding="utf-8"?>
<Wix xmlns="http://schemas.microsoft.com/wix/2006/wi"
     xmlns:bal="http://schemas.microsoft.com/wix/BalExtension">
  <Bundle Name="typeoffline"
          Version="{html.escape(version)}"
          Manufacturer="typeoffline"
          UpgradeCode="{BUNDLE_UPGRADE_CODE}"
          IconSourceFile="{html.escape(icon_path)}"
          Compressed="yes"
          DisableModify="yes">
    <BootstrapperApplicationRef Id="WixStandardBootstrapperApplication.HyperlinkLargeLicense">
      <bal:WixStandardBootstrapperApplication
        LicenseUrl=""
        LogoFile="{html.escape(logo_png_path)}"
        ThemeFile="{html.escape(theme_path)}"
        LocalizationFile="{html.escape(loc_path)}"
        SuppressOptionsUI="no"
        SuppressRepair="yes"
        ShowVersion="yes"
        LaunchTarget="[InstallFolder]\\typeoffline.exe" />
    </BootstrapperApplicationRef>

    <Variable Name="InstallFolder" Type="string" Value="[ProgramFiles64Folder]typeoffline" bal:Overridable="yes" Persisted="yes" />
    <Variable Name="POLICYFILE" Type="string" Value="-" bal:Overridable="yes" />
    <Variable Name="AUTOSTART" Type="string" Value="0" bal:Overridable="yes" />

    <Chain>
      <MsiPackage Id="TypeOfflineMsi"
                  SourceFile="{html.escape(msi_path)}"
                  Compressed="yes"
                  Vital="yes"
                  ForcePerMachine="yes"
                  Visible="no"
                  Cache="no">
        <MsiProperty Name="INSTALLDIR" Value="[InstallFolder]" />
        <MsiProperty Name="POLICYFILE" Value="[POLICYFILE]" />
        <MsiProperty Name="AUTOSTART" Value="[AUTOSTART]" />
      </MsiPackage>
    </Chain>
  </Bundle>
</Wix>
'''
    with open(wxs_path, "w", encoding="utf-8") as f:
        f.write(wxs)
    print(
        f"wxs: {wxs_path} msi: {os.path.basename(msi_path)} "
        f"cabs: {len(cabs)} total: {total_payload_bytes / 1048576:.1f} MB"
    )

    if args.no_build:
        shutil.rmtree(wix_tmp, ignore_errors=True)
        return

    wix = find_wix_dir() or sys.exit("未找到 WiX Toolset 3.14，请设置 WIX3_DIR 或确保 .tools\\wix314 完整")
    bal_ext = os.path.join(wix, "WixBalExtension.dll")
    if not os.path.isfile(bal_ext):
        sys.exit(f"缺少 WixBalExtension.dll: {bal_ext}")

    env = dict(os.environ)
    env["WIX_TEMP"] = wix_tmp
    env["TEMP"] = wix_tmp
    env["TMP"] = wix_tmp

    obj_path = os.path.splitext(out_path)[0] + ".wixobj"
    try:
        subprocess.check_call(
            [os.path.join(wix, "candle.exe"), "-nologo", "-ext", bal_ext, wxs_path, "-out", obj_path],
            env=env,
        )
        # app.cab 已压缩，使用 -dcl:none 避免二次压缩浪费时间与体积
        subprocess.check_call(
            [
                os.path.join(wix, "light.exe"),
                "-nologo",
                "-spdb",
                "-dcl:none",
                "-ext",
                bal_ext,
                obj_path,
                "-out",
                out_path,
            ],
            env=env,
        )
    finally:
        if os.path.exists(obj_path):
            os.remove(obj_path)
        shutil.rmtree(wix_tmp, ignore_errors=True)

    verify_bundle(out_path, logo_png_bytes, os.path.basename(msi_path), cabs, version)
    sign_bundle_if_configured(out_path, wix, args.sign_cert, args.sign_pass, args.sign_sha1, args.sign_timestamp)
    print(f"setup: {out_path} {os.path.getsize(out_path) / 1048576:.2f} MB")


if __name__ == "__main__":
    main()
