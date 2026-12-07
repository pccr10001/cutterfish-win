#!/usr/bin/env python3
"""
Standalone Windows NDK + Ninja builder for AOSP external/angle (android17-qpr2-release).
Parses Android.bp directly and compiles libGLESv2_angle.so, libEGL_angle.so, and
libGLESv1_CM_angle.so for Android x86_64 and x86 (API 34) with zero private Android deps.
"""
import json
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

BUILDER_DIR = Path(__file__).resolve().parent
REPO_ROOT = BUILDER_DIR.parent.parent
ROOT = Path(os.environ.get("ANGLE_BUILD_ROOT", str(REPO_ROOT / "out" / "angle-build")))
SRC_DIR = Path(os.environ.get("ANGLE_SRC_DIR", str(REPO_ROOT / "repos" / "angle")))
ZLIB_GOOGLE_DIR = BUILDER_DIR / "zlib_google"


def _find_ndk() -> Path:
    for env_key in ("ANDROID_NDK_HOME", "ANDROID_NDK_ROOT", "NDK_HOME"):
        val = os.environ.get(env_key)
        if val and Path(val).is_dir():
            return Path(val)
    sdk_ndk = Path(os.environ.get("LOCALAPPDATA", "")) / "Android" / "Sdk" / "ndk"
    if sdk_ndk.is_dir():
        versions = sorted(p for p in sdk_ndk.iterdir() if p.is_dir())
        if versions:
            return versions[-1]
    raise RuntimeError("Android NDK not found. Set ANDROID_NDK_HOME or install NDK via Android SDK Manager.")


def _find_ninja() -> Path:
    found = shutil.which("ninja")
    if found:
        return Path(found)
    for edition in ("Community", "Professional", "Enterprise", "BuildTools"):
        cand = Path(rf"C:\Program Files\Microsoft Visual Studio\2022\{edition}\Common7\IDE\CommonExtensions\Microsoft\CMake\Ninja\ninja.exe")
        if cand.is_file():
            return cand
    raise RuntimeError("ninja.exe not found. Add ninja to PATH or install Visual Studio CMake tools.")


NDK_DIR = _find_ndk()
TOOLCHAIN_BIN = NDK_DIR / "toolchains" / "llvm" / "prebuilt" / "windows-x86_64" / "bin"
SYSROOT_LIB = NDK_DIR / "toolchains" / "llvm" / "prebuilt" / "windows-x86_64" / "sysroot" / "usr" / "lib"
CPUFEATURES_DIR = NDK_DIR / "sources" / "android" / "cpufeatures"
NINJA_EXE = _find_ninja()
PYTHON_EXE = Path(sys.executable)

ARCH_CONFIGS = {
    "x86_64": {
        "triple": "x86_64-linux-android34",
        "lib_triple": "x86_64-linux-android",
        "extra_cflags": ["-m64", "-fPIC"],
    },
    "x86": {
        "triple": "i686-linux-android34",
        "lib_triple": "i686-linux-android",
        "extra_cflags": ["-m32", "-fPIC"],
    },
}


def parse_android_bp(bp_path: Path) -> dict:
    text = bp_path.read_text(encoding="utf-8")
    tokens = re.findall(r'//[^\n]*|/\*.*?\*/|"(?:\\.|[^"\\])*"|[A-Za-z0-9_]+|[{}\[\]:,=+]', text, re.S)
    tokens = [t for t in tokens if not t.startswith("//") and not t.startswith("/*")]
    idx = 0

    def parse_val():
        nonlocal idx
        t = tokens[idx]
        if t == "{":
            idx += 1
            d = {}
            while tokens[idx] != "}":
                k = tokens[idx]
                idx += 1
                assert tokens[idx] == ":", f"Expected ':' got {tokens[idx]} near {tokens[idx-2:idx+3]}"
                idx += 1
                d[k] = parse_val()
                if tokens[idx] == ",":
                    idx += 1
            idx += 1
            return d
        if t == "[":
            idx += 1
            arr = []
            while tokens[idx] != "]":
                arr.append(parse_val())
                if tokens[idx] == ",":
                    idx += 1
            idx += 1
            return arr
        if t.startswith('"'):
            idx += 1
            return json.loads(t)
        if t in ("true", "false"):
            idx += 1
            return t == "true"
        idx += 1
        try:
            return int(t)
        except ValueError:
            return t

    modules = {}
    while idx < len(tokens):
        mtype = tokens[idx]
        idx += 1
        if tokens[idx] == "=":
            idx += 1
            parse_val()
            continue
        assert tokens[idx] == "{", f"Expected '{{' after {mtype}, got {tokens[idx]}"
        body = parse_val()
        body["_type"] = mtype
        if "name" in body:
            modules[body["name"]] = body
    return modules


def merge_list_unique(dst: list, items: list):
    seen = set(dst)
    for x in items:
        if x not in seen:
            dst.append(x)
            seen.add(x)


def resolve_module(modules: dict, name: str, arch_key: str) -> dict:
    """Recursively merge `defaults` and module fields for target Android + arch_key."""
    res = {
        "srcs": [],
        "exclude_srcs": [],
        "cflags": [],
        "cppflags": [],
        "local_include_dirs": [],
        "export_include_dirs": [],
        "static_libs": [],
        "whole_static_libs": [],
        "shared_libs": [],
        "header_libs": [],
        "generated_headers": [],
        "ldflags": [],
    }
    visited_defaults = set()

    def apply_dict(d: dict):
        for k in res:
            if k in d and isinstance(d[k], list):
                merge_list_unique(res[k], d[k])
        if "target" in d and isinstance(d["target"], dict):
            if "android" in d["target"] and isinstance(d["target"]["android"], dict):
                apply_dict(d["target"]["android"])
        if "arch" in d and isinstance(d["arch"], dict):
            if arch_key in d["arch"] and isinstance(d["arch"][arch_key], dict):
                apply_dict(d["arch"][arch_key])

    def apply_module(mname: str):
        if mname not in modules:
            return
        m = modules[mname]
        for dep in m.get("defaults", []):
            if dep not in visited_defaults:
                visited_defaults.add(dep)
                apply_module(dep)
        apply_dict(m)

    apply_module(name)
    # Remove excluded srcs
    excl = set(res["exclude_srcs"])
    res["srcs"] = [s for s in res["srcs"] if s not in excl]
    return res


def collect_exported_includes(modules: dict, name: str, arch_key: str) -> list:
    """Collect local_include_dirs + export_include_dirs from header_libs / static_libs / whole_static_libs."""
    m = resolve_module(modules, name, arch_key)
    inc = list(m["local_include_dirs"])
    merge_list_unique(inc, m["export_include_dirs"])

    seen_libs = set()
    queue = list(m["header_libs"]) + list(m["static_libs"]) + list(m["whole_static_libs"])
    while queue:
        lib = queue.pop(0)
        if lib in seen_libs:
            continue
        seen_libs.add(lib)
        if lib in modules:
            lm = resolve_module(modules, lib, arch_key)
            merge_list_unique(inc, lm["export_include_dirs"])
            queue.extend(lm["header_libs"])
            queue.extend(lm["static_libs"])
            queue.extend(lm["whole_static_libs"])
    return inc


def run_genrules(modules: dict, gen_dir: Path):
    gen_dir.mkdir(parents=True, exist_ok=True)
    needed_genrules = [
        "angle_program_version_id",
        "third_party_spirv_tools_src_spvtools_core_tables",
        "third_party_spirv_tools_src_spvtools_generators_inc",
        "third_party_spirv_tools_src_spvtools_language_header_armexperimentalmloperations",
        "third_party_spirv_tools_src_spvtools_language_header_cldebuginfo100",
        "third_party_spirv_tools_src_spvtools_language_header_debuginfo",
        "third_party_spirv_tools_src_spvtools_language_header_graphdebuginfo",
        "third_party_spirv_tools_src_spvtools_language_header_vkdebuginfo",
    ]
    for name in needed_genrules:
        m = modules[name]
        outs = [gen_dir / o for o in m["out"]]
        if all(p.exists() for p in outs):
            print(f"[genrule] {name}: up-to-date ({', '.join(m['out'])})")
            continue
        print(f"[genrule] Running {name} -> {m['out']}")
        if name == "angle_program_version_id":
            rsp = gen_dir / "gn_response_file"
            # program_serialize_data_version.py reads file paths relative to cwd
            rsp.write_text(" ".join(m["srcs"]), encoding="utf-8")
            script = SRC_DIR / m["tool_files"][0]
            subprocess.run(
                [str(PYTHON_EXE), str(script), str(gen_dir / "ANGLEShaderProgramVersion.h"), str(rsp)],
                cwd=str(SRC_DIR),
                check=True,
            )
            continue

        # Parse cmd of SPIRV-Tools python genrules
        cmd_str = m["cmd"]
        tool_py = None
        for tf in m.get("tool_files", []):
            if tf.endswith("ggt.py") or tf.endswith("generate_registry_tables.py") or tf.endswith("generate_language_headers.py"):
                tool_py = SRC_DIR / tf
                break
        assert tool_py is not None, f"No python tool found for {name}"

        def repl_loc(match):
            arg = (match.group(1) or "").strip()
            if not arg:
                return str(tool_py)
            if arg in m["out"]:
                return str(gen_dir / arg)
            return str(SRC_DIR / arg)

        expanded = re.sub(r"\$\(location(?:\s+([^)]+))?\)", repl_loc, cmd_str)
        parts = expanded.split()
        # First token is tool_py
        argv = [str(PYTHON_EXE), str(tool_py)] + parts[1:]
        subprocess.run(argv, cwd=str(SRC_DIR), check=True)
        for p in outs:
            assert p.exists(), f"Expected generated output missing: {p}"


def ninja_esc(s: str) -> str:
    return s.replace("$", "$$").replace(":", "$:").replace(" ", "$ ")


def filter_cflags(flags: list, is_c: bool) -> list:
    out = []
    skip_exact = {
        "-Wl,-plugin-opt,O2",
        "-Werror",
    }
    for f in flags:
        if f in skip_exact:
            continue
        if is_c and (f.startswith("-std=c++") or f in ("-fno-rtti", "-fno-exceptions")):
            continue
        # Escape quotes in -D flags like -DCR_CLANG_REVISION="..."
        if '"' in f:
            f = f.replace('"', r'\"')
            f = f'"{f}"'
        elif " " in f or "(" in f or ")" in f:
            f = f'"{f}"'
        out.append(f)
    return out


def build_arch(modules: dict, arch: str, gen_dir: Path):
    cfg = ARCH_CONFIGS[arch]
    build_dir = ROOT / f"build-{arch}"
    obj_dir = build_dir / "obj"
    out_dir = build_dir / "out"
    unstripped_dir = build_dir / "unstripped"
    for d in (build_dir, obj_dir, out_dir, unstripped_dir):
        d.mkdir(parents=True, exist_ok=True)

    clang = (TOOLCHAIN_BIN / "clang.exe").as_posix()
    clangxx = (TOOLCHAIN_BIN / "clang++.exe").as_posix()
    ar = (TOOLCHAIN_BIN / "llvm-ar.exe").as_posix()
    strip = (TOOLCHAIN_BIN / "llvm-strip.exe").as_posix()
    libz_a = (SYSROOT_LIB / cfg["lib_triple"] / "libz.a").as_posix()

    # Static libraries to build
    static_targets = [
        "angle_common",
        "angle_common_shader_state",
        "angle_gpu_info_util",
        "angle_image_util",
        "angle_preprocessor",
        "angle_translator",
        "third_party_spirv_tools_src_spvtools",
        "third_party_spirv_tools_src_spvtools_val",
    ]
    shared_targets = [
        "libGLESv2_angle",
        "libEGL_angle",
        "libGLESv1_CM_angle",
    ]

    ninja = [
        "ninja_required_version = 1.7",
        f"cc = \"{clang}\"",
        f"cxx = \"{clangxx}\"",
        f"ar = \"{ar}\"",
        f"target = --target={cfg['triple']}",
        "",
        "rule cc",
        "  command = $cc $target -MMD -MF $out.d $cflags -c $in -o $out",
        "  depfile = $out.d",
        "  deps = gcc",
        "  description = CC $out",
        "",
        "rule cxx",
        "  command = $cxx $target -MMD -MF $out.d $cflags -c $in -o $out",
        "  depfile = $out.d",
        "  deps = gcc",
        "  description = CXX $out",
        "",
        "rule ar",
        "  command = $ar rcs $out @$out.rsp",
        "  rspfile = $out.rsp",
        "  rspfile_content = $in_newline",
        "  description = AR $out",
        "",
        "rule link_so",
        "  command = $cxx $target -shared @$out.rsp $ldflags -o $out",
        "  rspfile = $out.rsp",
        "  rspfile_content = $in_newline",
        "  description = LINK $out",
        "",
    ]

    # 1. External helper static libs: cpufeatures + zlib_google_compression_utils_portable
    helper_libs = {}

    # cpufeatures
    cpu_src = (CPUFEATURES_DIR / "cpu-features.c").as_posix()
    cpu_obj = (obj_dir / "cpufeatures" / "cpu-features.o").as_posix()
    cpu_lib = (build_dir / "libcpufeatures.a").as_posix()
    ninja.append(f"build {ninja_esc(cpu_obj)}: cc {ninja_esc(cpu_src)}")
    ninja.append(f"  cflags = -O2 -fPIC -fvisibility=hidden -I\"{CPUFEATURES_DIR.as_posix()}\"")
    ninja.append(f"build {ninja_esc(cpu_lib)}: ar {ninja_esc(cpu_obj)}")
    helper_libs["cpufeatures"] = cpu_lib

    # zlib_google_compression_utils_portable
    z_src = (ZLIB_GOOGLE_DIR / "compression_utils_portable.cc").as_posix()
    z_obj = (obj_dir / "zlib_google" / "compression_utils_portable.o").as_posix()
    z_lib = (build_dir / "libzlib_google_compression_utils_portable.a").as_posix()
    ninja.append(f"build {ninja_esc(z_obj)}: cxx {ninja_esc(z_src)}")
    ninja.append(f"  cflags = -O2 -std=c++20 -fno-exceptions -fno-rtti -fPIC -fvisibility=hidden -I\"{ZLIB_GOOGLE_DIR.as_posix()}\"")
    ninja.append(f"build {ninja_esc(z_lib)}: ar {ninja_esc(z_obj)}")
    helper_libs["zlib_google_compression_utils_portable"] = z_lib

    # Helper to emit compile rules for a module
    def emit_module_objs(mod_name: str, extra_inc_dirs: list) -> list:
        m = resolve_module(modules, mod_name, arch)
        incs = collect_exported_includes(modules, mod_name, arch)
        inc_flags = [f'-I"{gen_dir.as_posix()}"', f'-I"{ZLIB_GOOGLE_DIR.as_posix()}"', f'-I"{CPUFEATURES_DIR.as_posix()}"']
        seen_i = set()
        for d in incs + extra_inc_dirs:
            full = (SRC_DIR / d).resolve().as_posix() if d else SRC_DIR.resolve().as_posix()
            if full not in seen_i:
                seen_i.add(full)
                inc_flags.append(f'-I"{full}"')

        base_c = cfg["extra_cflags"] + ["-fPIC", "-Wno-everything"]
        base_cxx = cfg["extra_cflags"] + ["-fPIC", "-std=c++20", "-fno-exceptions", "-fno-rtti", "-Wno-everything"]
        mod_cflags = [f for f in m["cflags"] if f != "-Werror"]
        mod_cppflags = [f for f in m["cppflags"] if f != "-Werror"]

        objs = []
        for rel_src in m["srcs"]:
            src_path = (SRC_DIR / rel_src).resolve()
            assert src_path.exists(), f"Missing source file in {mod_name}: {src_path}"
            is_c = src_path.suffix == ".c"
            obj_rel = Path(mod_name) / (rel_src.replace("/", "_").replace("\\", "_") + ".o")
            obj_path = (obj_dir / obj_rel).as_posix()
            objs.append(obj_path)
            if is_c:
                all_flags = base_c + filter_cflags(mod_cflags, is_c=True) + inc_flags
                rule = "cc"
            else:
                all_flags = base_cxx + filter_cflags(mod_cflags + mod_cppflags, is_c=False) + inc_flags
                rule = "cxx"
            ninja.append(f"build {ninja_esc(obj_path)}: {rule} {ninja_esc(src_path.as_posix())}")
            ninja.append(f"  cflags = {' '.join(all_flags)}")
        return objs

    # 2. Emit 8 ANGLE static libs
    static_lib_paths = dict(helper_libs)
    for st in static_targets:
        objs = emit_module_objs(st, extra_inc_dirs=["third_party/spirv-tools/src/", "third_party/spirv-headers/src/include/"])
        ar_path = (build_dir / f"lib{st}.a").as_posix()
        ninja.append(f"build {ninja_esc(ar_path)}: ar {' '.join(ninja_esc(o) for o in objs)}")
        static_lib_paths[st] = ar_path

    # 3. Emit 3 shared libraries (libGLESv2_angle first so libEGL_angle & libGLESv1_CM_angle can link to it)
    shared_out_paths = {}
    for sh in shared_targets:
        m = resolve_module(modules, sh, arch)
        objs = emit_module_objs(sh, extra_inc_dirs=[])
        unstripped_so = (unstripped_dir / f"{sh}.so").as_posix()

        inputs = list(objs)
        link_libs = []
        for sl in m["static_libs"]:
            if sl in static_lib_paths:
                inputs.append(static_lib_paths[sl])
        # Always link static libz.a after zlib_google_compression_utils_portable
        inputs.append(libz_a)

        order_deps = []
        for dep_sh in m["shared_libs"]:
            if dep_sh in shared_out_paths:
                inputs.append(shared_out_paths[dep_sh])
            elif dep_sh == "liblog":
                link_libs.append("-llog")
            elif dep_sh == "libnativewindow":
                link_libs.append("-lnativewindow")
            elif dep_sh == "libandroid":
                link_libs.append("-landroid")
            elif dep_sh == "libdl":
                link_libs.append("-ldl")
            elif dep_sh == "libm":
                link_libs.append("-lm")

        ldflags = [
            f"-Wl,-soname,{sh}.so",
            "-static-libstdc++",
            "-Wl,--gc-sections",
            "-Wl,--exclude-libs,ALL",
            "-Wl,--no-undefined",
            "-Wl,--build-id=sha1",
        ] + link_libs

        ninja.append(f"build {ninja_esc(unstripped_so)}: link_so {' '.join(ninja_esc(p) for p in inputs)}")
        ninja.append(f"  ldflags = {' '.join(ldflags)}")
        shared_out_paths[sh] = unstripped_so

    ninja.append(f"default {' '.join(ninja_esc(shared_out_paths[s]) for s in shared_targets)}")

    ninja_file = build_dir / "build.ninja"
    ninja_file.write_text("\n".join(ninja) + "\n", encoding="utf-8")
    print(f"[{arch}] Generated {ninja_file} ({len(ninja)} lines), compiling with Ninja...")
    subprocess.run([str(NINJA_EXE), "-C", str(build_dir), "-j", "32"], check=True)

    # Strip into out/
    for sh in shared_targets:
        src_so = Path(shared_out_paths[sh])
        dst_so = out_dir / f"{sh}.so"
        shutil.copy2(src_so, dst_so)
        subprocess.run([strip, "--strip-unneeded", str(dst_so)], check=True)
        print(f"[{arch}] Built {dst_so} ({dst_so.stat().st_size:,} bytes)")


def main():
    ROOT.mkdir(parents=True, exist_ok=True)
    for fn in ("compression_utils_portable.h", "compression_utils_portable.cc"):
        if not (ZLIB_GOOGLE_DIR / fn).is_file():
            raise FileNotFoundError(f"Missing {ZLIB_GOOGLE_DIR / fn}")

    modules = parse_android_bp(SRC_DIR / "Android.bp")
    print(f"Parsed {len(modules)} modules from Android.bp")
    gen_dir = ROOT / "build-gen"
    run_genrules(modules, gen_dir)

    arches = sys.argv[1:] if len(sys.argv) > 1 else ["x86_64", "x86"]
    for arch in arches:
        build_arch(modules, arch, gen_dir)
    print("ALL ANGLE ANDROID BUILDS SUCCEEDED!")


if __name__ == "__main__":
    main()
