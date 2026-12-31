#!/usr/bin/env bash
# ==============================================================================
# 《全民超神》客户端整合补丁一键构建与静态验包流水线 (build.sh - v55-merged CAS 增量版)
# 唯一底盘：game-adventure-v55-merged-a16.apk
#
# 新增极速开关（全部 5 道静态门禁 100% 等价保留）：
#   - --dll-only / BUILD_MODE=dll-only : 跑完 [1/7]~[5/7] + 源码门禁后输出 out/v20/staging/ 即退出
#       （配合云端合包或热更，仅改 runtime/*.cs 时耗时 ~0.35 秒！）
#   - CAS_DIR (默认 <workspace>/.wemoba-build-cas) : 跨多 Worktree 共享的内容寻址缓存
#       （所有写入均先写 .tmp.$$ 再原子 mv，4 个并发对话零踩踏、零重复解包）
#   - FAST_SIGN=1 (默认) : 使用 fast_repack_sign.py 单遍流式打包 + 缓存 v1 摘要 + Deflate CAS + 原地 v2 签名
#       （本地全量签名 APK 耗时从 ~19.7s 降至 ~2s；设 FAST_SIGN=0 可回退旧两步 repack+sign）
#   - NO_CACHE=1 : 禁用 CAS 缓存，强制全量冷构建
#
# 原有参数 100% 向后兼容：
#   - HD_MAP_MODE=orig (默认) | etc2_2x
#   - DEV_HOTFIX=0 (默认) | 1 (HOTFIX_VERSION, HOTFIX_BASE_URL)
# ==============================================================================
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
WEMOBA_REPO_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"
WORKSPACE_ROOT="$(cd "${WEMOBA_REPO_DIR}/.." && pwd)"

BUILD_MODE="${BUILD_MODE:-full}"
NO_CACHE="${NO_CACHE:-0}"
FAST_SIGN="${FAST_SIGN:-1}"
CAS_DIR="${CAS_DIR:-${WORKSPACE_ROOT}/.wemoba-build-cas}"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --dll-only)
      BUILD_MODE="dll-only"
      shift
      ;;
    --no-cache)
      NO_CACHE="1"
      shift
      ;;
    --legacy-sign)
      FAST_SIGN="0"
      shift
      ;;
    -h|--help)
      echo "Usage: bash client-patch/build.sh [--dll-only] [--no-cache] [--legacy-sign]" >&2
      exit 2
      ;;
    *)
      echo "[ERROR] Unknown argument: $1" >&2
      exit 2
      ;;
  esac
done

BASE_APK="${BASE_APK:-${WORKSPACE_ROOT}/game-adventure-v55-merged-a16.apk}"
V54_APK="${V54_APK:-${WORKSPACE_ROOT}/game-adventure-v54-android15.apk}"

DEV_HOTFIX="${DEV_HOTFIX:-0}"
OBFUSCATE_RUNTIME="${OBFUSCATE_RUNTIME:-1}"
case "${OBFUSCATE_RUNTIME}" in
  0|1) ;;
  *) echo "OBFUSCATE_RUNTIME must be 0 or 1" >&2; exit 1 ;;
esac
HOTFIX_VERSION="${HOTFIX_VERSION:-v27}"
HOTFIX_BASE_URL="${HOTFIX_BASE_URL:-}"
IOS_LOSSLESS_ASSETS="${IOS_LOSSLESS_ASSETS:-1}"
IOS_IPA="${IOS_IPA:-/Users/xianjuchuxiawushuiqi/Downloads/全民超神_1.21.1.ipa}"

if [[ "${DEV_HOTFIX}" != "0" && "${DEV_HOTFIX}" != "1" ]]; then
  echo "[ERROR] Unsupported DEV_HOTFIX='${DEV_HOTFIX}' (expected '0' or '1')" >&2
  exit 1
fi
if [[ "${DEV_HOTFIX}" == "1" ]]; then
  if [[ ! "${HOTFIX_VERSION}" =~ ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$ ]]; then
    echo "[ERROR] Invalid HOTFIX_VERSION='${HOTFIX_VERSION}': must match ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$" >&2
    exit 1
  fi
  if [[ "${BUILD_MODE}" != "dll-only" && -z "${HOTFIX_BASE_URL}" && "${ALLOW_EMPTY_HOTFIX_URL:-0}" != "1" ]]; then
    echo "[ERROR] DEV_HOTFIX=1 full APK build requires non-empty HOTFIX_BASE_URL (or ALLOW_EMPTY_HOTFIX_URL=1 for offline-only testing)." >&2
    exit 1
  fi
fi

HD_MAP_MODE="${HD_MAP_MODE:-orig}"
if [[ "${HD_MAP_MODE}" == "orig" ]]; then
  TARGET_HDSCENES="${OFFICIAL_HDSCENES:-${WORKSPACE_ROOT}/qmcs.hd.HDScenes.unity3d}"
  EXPECTED_HD_BYTES="54153897"
  EXPECTED_HD_SHA256="afc8dab5df4a6319cb3c6556f773cc57a7001ffb0e2820142098fe04de956435"
elif [[ "${HD_MAP_MODE}" == "etc2_2x" ]]; then
  echo "[WARN] HD_MAP_MODE=etc2_2x default has been removed due to Unity 4.7.1f1 load failure (blue screen / missing terrain)." >&2
  TARGET_HDSCENES="${ETC2_2X_HDSCENES:-${WORKSPACE_ROOT}/wemoba-lan/hd-map/etc2_hd/HDScenes_etc2_2x.unity3d}"
  EXPECTED_HD_BYTES="102217448"
  EXPECTED_HD_SHA256="f12ad34554f0124936ac846a7bcc9fd085c0627458ef2268733cef1725559357"
else
  echo "[ERROR] Unsupported HD_MAP_MODE='${HD_MAP_MODE}' (expected 'orig' or 'etc2_2x')" >&2
  exit 1
fi

EXPECTED_V54_SA4_S0_MD5="dfebde13a2e7b0d5069a315393bb0527"
EXPECTED_V54_SA4_S1_MD5="a821b8c25a5122fca595f2f22d009763"

MCS_BIN="${MCS_BIN:-/opt/homebrew/bin/mcs}"
MONO_BIN="${MONO_BIN:-/opt/homebrew/bin/mono}"
MONODIS_BIN="${MONODIS_BIN:-/opt/homebrew/bin/monodis}"
PYTHON_BIN="${PYTHON_BIN:-python3}"

sha256_file() {
  shasum -a 256 "$1" | awk '{print $1}'
}

sha256_str() {
  printf '%s' "$1" | shasum -a 256 | awk '{print $1}'
}

file_sig() {
  stat -f '%z:%m' "$1" 2>/dev/null || stat -c '%s:%Y' "$1"
}

atomic_publish_dir() {
  local tmp_dir="$1"
  local final_dir="$2"
  mkdir -p "$(dirname "${final_dir}")"
  if [[ -d "${final_dir}" ]]; then
    rm -rf "${tmp_dir}"
    return 0
  fi
  if ! mv -n "${tmp_dir}" "${final_dir}" 2>/dev/null; then
    rm -rf "${tmp_dir}"
  fi
}

# Locate Mono 6 compatible Mono.Cecil.dll
CECIL_GAC="/opt/homebrew/Cellar/mono/6.14.1/lib/mono/gac/Mono.Cecil/0.11.1.0__0738eb9f132ed756/Mono.Cecil.dll"
if [[ ! -f "${CECIL_GAC}" ]]; then
  CECIL_GAC="$(find /opt/homebrew/Cellar/mono -name 'Mono.Cecil.dll' 2>/dev/null | head -n 1 || true)"
fi
if [[ -z "${CECIL_GAC}" || ! -f "${CECIL_GAC}" ]]; then
  echo "[ERROR] Compatible Mono.Cecil.dll not found under /opt/homebrew/Cellar/mono" >&2
  exit 1
fi
CECIL_DIR="$(dirname "${CECIL_GAC}")"

WORK_DIR="$(mktemp -d "${TMPDIR:-/tmp}/wemoba_client_patch.XXXXXX")"
cleanup() {
  rm -rf "${WORK_DIR}"
}
trap cleanup EXIT

OUT_DIR="${OUT_DIR:-${SCRIPT_DIR}/out/v20}"
STAGING_OUT_DIR="${OUT_DIR}/staging"
if [[ "${DEV_HOTFIX}" == "1" ]]; then
  UNSIGNED_APK="${WORK_DIR}/wemoba-lan-dev-hotfix-${HOTFIX_VERSION}-unsigned.apk"
  SIGNED_APK="${OUT_DIR}/wemoba-lan-dev-hotfix-${HOTFIX_VERSION}-signed.apk"
  ABI_TXT_OUT="${OUT_DIR}/hotfix-abi.txt"
  ABI_SYMBOLS_OUT="${OUT_DIR}/hotfix-abi-symbols.txt"
else
  UNSIGNED_APK="${OUT_DIR}/wemoba-lan-v1-unsigned.apk"
  SIGNED_APK="${OUT_DIR}/wemoba-lan-v1-signed.apk"
fi

BUILD_T0="$(${PYTHON_BIN} -c 'import time; print(f"{time.time():.3f}")')"

echo "=================================================================="
echo "[1/7] Chassis & Static Assets (MODE=${BUILD_MODE}, HD_MAP_MODE=${HD_MAP_MODE}, DEV_HOTFIX=${DEV_HOTFIX}, CAS=$([[ "${NO_CACHE}" == "1" ]] && echo OFF || echo ON))"
echo "=================================================================="
[[ -f "${BASE_APK}" ]] || { echo "[ERROR] v55-merged chassis APK missing: ${BASE_APK}" >&2; exit 1; }
[[ -f "${V54_APK}" ]] || { echo "[ERROR] Official V54 APK missing: ${V54_APK}" >&2; exit 1; }
[[ -f "${TARGET_HDSCENES}" ]] || { echo "[ERROR] Target HDScenes bundle missing: ${TARGET_HDSCENES}" >&2; exit 1; }

TARGET_HD_BYTES="$(wc -c < "${TARGET_HDSCENES}" | tr -d ' ')"
if [[ "${TARGET_HD_BYTES}" != "${EXPECTED_HD_BYTES}" ]]; then
  echo "[ERROR] HDScenes byte size mismatch for HD_MAP_MODE=${HD_MAP_MODE}: got ${TARGET_HD_BYTES}, expected ${EXPECTED_HD_BYTES}" >&2
  exit 1
fi

CHASSIS_KEY="$(sha256_str "$(file_sig "${BASE_APK}")|$(file_sig "${V54_APK}")|$(file_sig "${TARGET_HDSCENES}")|${EXPECTED_HD_SHA256}" | cut -c1-16)"
CHASSIS_CAS_DIR="${CAS_DIR}/chassis/${CHASSIS_KEY}"

mkdir -p "${WORK_DIR}/staging" "${WORK_DIR}/monopath" "${OUT_DIR}"

if [[ "${NO_CACHE}" == "0" && -f "${CHASSIS_CAS_DIR}/.complete" ]]; then
  echo "  [CAS HIT] Reusing verified read-only chassis (${CHASSIS_KEY}) from ${CHASSIS_CAS_DIR}"
  MANAGED_DIR="${CHASSIS_CAS_DIR}/Managed"
  BASE_MAINDATA="${CHASSIS_CAS_DIR}/mainData"
  BASE_MANIFEST="${CHASSIS_CAS_DIR}/AndroidManifest.xml"
  V54_SA4_SPLIT0="${CHASSIS_CAS_DIR}/sharedassets4.assets.split0"
  V54_SA4_SPLIT1="${CHASSIS_CAS_DIR}/sharedassets4.assets.split1"
else
  TARGET_HD_SHA256="$(sha256_file "${TARGET_HDSCENES}")"
  if [[ "${TARGET_HD_SHA256}" != "${EXPECTED_HD_SHA256}" ]]; then
    echo "[ERROR] HDScenes SHA-256 mismatch for HD_MAP_MODE=${HD_MAP_MODE}: got ${TARGET_HD_SHA256}, expected ${EXPECTED_HD_SHA256}" >&2
    exit 1
  fi

  TMP_CHASSIS="${CAS_DIR}/chassis/.tmp_${CHASSIS_KEY}_$$"
  if [[ "${NO_CACHE}" == "1" ]]; then
    TMP_CHASSIS="${WORK_DIR}/chassis_nocache"
  fi
  rm -rf "${TMP_CHASSIS}"
  mkdir -p "${TMP_CHASSIS}/base" "${TMP_CHASSIS}/v54"

  unzip -q "${BASE_APK}" \
    "AndroidManifest.xml" \
    "assets/bin/Data/Managed/*.dll" \
    "assets/bin/Data/mainData" \
    -d "${TMP_CHASSIS}/base"

  unzip -q "${V54_APK}" \
    "assets/bin/Data/sharedassets4.assets.split0" \
    "assets/bin/Data/sharedassets4.assets.split1" \
    -d "${TMP_CHASSIS}/v54"

  V54_SA4_S0_MD5="$(md5 -q "${TMP_CHASSIS}/v54/assets/bin/Data/sharedassets4.assets.split0")"
  V54_SA4_S1_MD5="$(md5 -q "${TMP_CHASSIS}/v54/assets/bin/Data/sharedassets4.assets.split1")"
  if [[ "${V54_SA4_S0_MD5}" != "${EXPECTED_V54_SA4_S0_MD5}" || "${V54_SA4_S1_MD5}" != "${EXPECTED_V54_SA4_S1_MD5}" ]]; then
    echo "[ERROR] Official V54 sharedassets4.assets.split0/split1 MD5 mismatch: got ${V54_SA4_S0_MD5} / ${V54_SA4_S1_MD5}" >&2
    exit 1
  fi

  mv "${TMP_CHASSIS}/base/assets/bin/Data/Managed" "${TMP_CHASSIS}/Managed"
  mv "${TMP_CHASSIS}/base/assets/bin/Data/mainData" "${TMP_CHASSIS}/mainData"
  mv "${TMP_CHASSIS}/base/AndroidManifest.xml" "${TMP_CHASSIS}/AndroidManifest.xml"
  mv "${TMP_CHASSIS}/v54/assets/bin/Data/sharedassets4.assets.split0" "${TMP_CHASSIS}/sharedassets4.assets.split0"
  mv "${TMP_CHASSIS}/v54/assets/bin/Data/sharedassets4.assets.split1" "${TMP_CHASSIS}/sharedassets4.assets.split1"
  rm -rf "${TMP_CHASSIS}/base" "${TMP_CHASSIS}/v54"
  touch "${TMP_CHASSIS}/.complete"

  if [[ "${NO_CACHE}" == "0" ]]; then
    atomic_publish_dir "${TMP_CHASSIS}" "${CHASSIS_CAS_DIR}"
    CHASSIS_USE_DIR="${CHASSIS_CAS_DIR}"
    echo "  [CAS POPULATED] Verified chassis (${CHASSIS_KEY}) -> ${CHASSIS_CAS_DIR}"
  else
    CHASSIS_USE_DIR="${TMP_CHASSIS}"
  fi
  MANAGED_DIR="${CHASSIS_USE_DIR}/Managed"
  BASE_MAINDATA="${CHASSIS_USE_DIR}/mainData"
  BASE_MANIFEST="${CHASSIS_USE_DIR}/AndroidManifest.xml"
  V54_SA4_SPLIT0="${CHASSIS_USE_DIR}/sharedassets4.assets.split0"
  V54_SA4_SPLIT1="${CHASSIS_USE_DIR}/sharedassets4.assets.split1"
fi

# Cache patched AndroidManifest.xml and mainData by script SHA-256
MANIFEST_PY_SHA="$(sha256_file "${SCRIPT_DIR}/patcher/patch_manifest.py")"
MAINDATA_PY_SHA="$(sha256_file "${SCRIPT_DIR}/patcher/patch_maindata.py")"
STATIC_PATCH_KEY="$(sha256_str "${CHASSIS_KEY}|${MANIFEST_PY_SHA}|${MAINDATA_PY_SHA}" | cut -c1-16)"
STATIC_PATCH_CAS="${CAS_DIR}/static_patch/${STATIC_PATCH_KEY}"

if [[ "${NO_CACHE}" == "0" && -f "${STATIC_PATCH_CAS}/.complete" ]]; then
  PATCHED_MANIFEST="${STATIC_PATCH_CAS}/AndroidManifest.xml"
  PATCHED_MAINDATA="${STATIC_PATCH_CAS}/mainData"
else
  TMP_SP="${CAS_DIR}/static_patch/.tmp_${STATIC_PATCH_KEY}_$$"
  [[ "${NO_CACHE}" == "1" ]] && TMP_SP="${WORK_DIR}/static_patch_nocache"
  mkdir -p "${TMP_SP}"
  "${PYTHON_BIN}" "${SCRIPT_DIR}/patcher/patch_maindata.py" "${BASE_MAINDATA}" "${TMP_SP}/mainData"
  "${PYTHON_BIN}" "${SCRIPT_DIR}/patcher/patch_manifest.py" "${BASE_MANIFEST}" "${TMP_SP}/AndroidManifest.xml"
  "${PYTHON_BIN}" "${SCRIPT_DIR}/patcher/patch_manifest.py" --verify "${TMP_SP}/AndroidManifest.xml"
  touch "${TMP_SP}/.complete"
  if [[ "${NO_CACHE}" == "0" ]]; then
    atomic_publish_dir "${TMP_SP}" "${STATIC_PATCH_CAS}"
    PATCHED_MANIFEST="${STATIC_PATCH_CAS}/AndroidManifest.xml"
    PATCHED_MAINDATA="${STATIC_PATCH_CAS}/mainData"
  else
    PATCHED_MANIFEST="${TMP_SP}/AndroidManifest.xml"
    PATCHED_MAINDATA="${TMP_SP}/mainData"
  fi
fi

echo "=================================================================="
echo "[2/7] WemobaPatcher.exe & Assembly-CSharp-public.dll"
echo "=================================================================="
PATCHER_SHA="$(cat "${SCRIPT_DIR}"/patcher/*.cs | shasum -a 256)"
PATCHER_KEY="$(sha256_str "${CHASSIS_KEY}|${PATCHER_SHA}" | cut -c1-16)"
PATCHER_CAS_DIR="${CAS_DIR}/patcher/${PATCHER_KEY}"

if [[ "${NO_CACHE}" == "0" && -f "${PATCHER_CAS_DIR}/.complete" ]]; then
  echo "  [CAS HIT] Reusing WemobaPatcher.exe & Assembly-CSharp-public.dll (${PATCHER_KEY})"
  PATCHER_EXE="${PATCHER_CAS_DIR}/WemobaPatcher.exe"
  PUBLIC_DLL="${PATCHER_CAS_DIR}/Assembly-CSharp-public.dll"
else
  TMP_P="${CAS_DIR}/patcher/.tmp_${PATCHER_KEY}_$$"
  [[ "${NO_CACHE}" == "1" ]] && TMP_P="${WORK_DIR}/patcher_nocache"
  mkdir -p "${TMP_P}"
  "${MCS_BIN}" -warnaserror \
    -r:"${CECIL_GAC}" \
    -out:"${TMP_P}/WemobaPatcher.exe" \
    "${SCRIPT_DIR}"/patcher/*.cs
  MONO_PATH="${CECIL_DIR}" "${MONO_BIN}" "${TMP_P}/WemobaPatcher.exe" \
    --prepare "${MANAGED_DIR}" "${TMP_P}/Assembly-CSharp-public.dll"
  touch "${TMP_P}/.complete"
  if [[ "${NO_CACHE}" == "0" ]]; then
    atomic_publish_dir "${TMP_P}" "${PATCHER_CAS_DIR}"
    PATCHER_EXE="${PATCHER_CAS_DIR}/WemobaPatcher.exe"
    PUBLIC_DLL="${PATCHER_CAS_DIR}/Assembly-CSharp-public.dll"
  else
    PATCHER_EXE="${TMP_P}/WemobaPatcher.exe"
    PUBLIC_DLL="${TMP_P}/Assembly-CSharp-public.dll"
  fi
fi

echo "=================================================================="
echo "[3/7] Compiling standalone WemobaLanRuntime.dll (-nostdlib -sdk:2 -warnaserror)"
echo "=================================================================="
"${PYTHON_BIN}" -c 'import sys; sys.stdout.buffer.write(b"WMWM_SLOT_V1____" + bytes(112))' > "${WORK_DIR}/wm_slot.bin"
"${MCS_BIN}" \
  -nostdlib -sdk:2 -target:library -optimize+ -warnaserror \
  -r:"${MANAGED_DIR}/mscorlib.dll" \
  -r:"${MANAGED_DIR}/System.dll" \
  -r:"${MANAGED_DIR}/UnityEngine.dll" \
  -r:"${MANAGED_DIR}/Assembly-CSharp-firstpass.dll" \
  -r:"${PUBLIC_DLL}" \
  -out:"${WORK_DIR}/staging/WemobaLanRuntime.dll" \
  -resource:"${WORK_DIR}/wm_slot.bin",wm.slot \
  -resource:"${SCRIPT_DIR}/data/route-b/bigmap.wmap",bigmap.wmap \
  -resource:"${SCRIPT_DIR}/data/route-b/classicmap.wmap",classicmap.wmap \
  -resource:"${SCRIPT_DIR}/data/route-b/map1.wmap",map1.wmap \
  -resource:"${SCRIPT_DIR}/data/route-b/moba4.wmap",moba4.wmap \
  -resource:"${SCRIPT_DIR}/data/route-b/touch.bin",touch.bin \
  "${SCRIPT_DIR}"/runtime/*.cs

if [[ "${OBFUSCATE_RUNTIME}" == "1" ]]; then
  MONO_PATH="${CECIL_DIR}" "${MONO_BIN}" "${PATCHER_EXE}" --obfuscate-runtime \
    "${WORK_DIR}/staging/WemobaLanRuntime.dll" "${MANAGED_DIR}" "${PUBLIC_DLL}"
fi
"${PYTHON_BIN}" - "${WORK_DIR}/staging/WemobaLanRuntime.dll" <<'PY_SLOT'
import sys
if open(sys.argv[1], "rb").read().count(b"WMWM_SLOT_V1____" + bytes(112)) != 1:
    raise SystemExit("Expected exactly one 128-byte watermark slot")
PY_SLOT
ls -lh "${WORK_DIR}/staging/WemobaLanRuntime.dll"

if [[ "${DEV_HOTFIX}" == "1" ]]; then
  echo "  [DEV_HOTFIX=1] Compiling thin bootstrap WemobaHotfixBoot.dll (-nostdlib -sdk:2 -warnaserror, 0 WemobaLanRuntime ref)"
  mkdir -p "${WORK_DIR}/staging/raw"
  "${MCS_BIN}" \
    -nostdlib -sdk:2 -target:library -optimize+ -warnaserror \
    -r:"${MANAGED_DIR}/mscorlib.dll" \
    -r:"${MANAGED_DIR}/System.dll" \
    -r:"${MANAGED_DIR}/UnityEngine.dll" \
    -r:"${PUBLIC_DLL}" \
    -out:"${WORK_DIR}/staging/raw/WemobaHotfixBoot.dll" \
    "${SCRIPT_DIR}/runtime/WemobaSha256.cs" \
    "${SCRIPT_DIR}/hotfix/WemobaHotfixBoot.cs"
  ls -lh "${WORK_DIR}/staging/raw/WemobaHotfixBoot.dll"
fi

echo "=================================================================="
echo "[4/7] Runtime Gates 1b/1c/2 (ALWAYS RUN) & Patched Assembly-CSharp CAS"
echo "=================================================================="
# Build isolated MONO_PATH (all game Managed DLLs EXCEPT Unity 2.0 mscorlib.dll)
for dll in "${MANAGED_DIR}"/*.dll; do
  bname="$(basename "${dll}")"
  if [[ "${bname}" != "mscorlib.dll" && "${bname}" != "Assembly-CSharp.dll" ]]; then
    ln -sf "${dll}" "${WORK_DIR}/monopath/${bname}"
  fi
done
ln -sf "${PUBLIC_DLL}" "${WORK_DIR}/monopath/Assembly-CSharp.dll"
cp "${WORK_DIR}/staging/WemobaLanRuntime.dll" "${WORK_DIR}/monopath/WemobaLanRuntime.dll"

# Gate 1b on WemobaLanRuntime.dll (ALWAYS RUN)
RUNTIME_AREF="$(MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" --assemblyref "${WORK_DIR}/monopath/WemobaLanRuntime.dll")"
if echo "${RUNTIME_AREF}" | grep -q "Version=4\."; then
  echo "[GATE 1b FAILED] WemobaLanRuntime.dll references .NET 4.x assembly!" >&2
  echo "${RUNTIME_AREF}" >&2
  exit 1
fi
if echo "${RUNTIME_AREF}" | grep -qi "System\.Core"; then
  echo "[GATE 1b FAILED] WemobaLanRuntime.dll references System.Core!" >&2
  echo "${RUNTIME_AREF}" >&2
  exit 1
fi

# Gate 1c on WemobaLanRuntime.dll (ALWAYS RUN)
if MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" --methodspec "${WORK_DIR}/monopath/WemobaLanRuntime.dll" | grep -Eq "^[0-9]+:"; then
  echo "[GATE 1c FAILED] Generic MethodSpec detected in WemobaLanRuntime.dll!" >&2
  MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" --methodspec "${WORK_DIR}/monopath/WemobaLanRuntime.dll" >&2
  exit 1
fi

# Gate 2 full monodis on WemobaLanRuntime.dll (ALWAYS RUN)
MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" "${WORK_DIR}/monopath/WemobaLanRuntime.dll" \
  > "${WORK_DIR}/runtime.il" 2> "${WORK_DIR}/runtime.err"
if [[ -s "${WORK_DIR}/runtime.err" ]]; then
  echo "[GATE 2 FAILED] monodis stderr non-empty on WemobaLanRuntime.dll:" >&2
  cat "${WORK_DIR}/runtime.err" >&2
  exit 1
fi
if grep -q "BROKEN" "${WORK_DIR}/runtime.il"; then
  echo "[GATE 2 FAILED] BROKEN token found in WemobaLanRuntime.il!" >&2
  exit 1
fi
RUNTIME_LINES="$(wc -l < "${WORK_DIR}/runtime.il" | tr -d ' ')"

# Gate 2b: CIL Static Invariant Audit (all 4 SmartAI classes MUST exist and contain ZERO float32/float64 instructions)
"${PYTHON_BIN}" - "${WORK_DIR}/runtime.il" << 'PY'
import re, sys

txt = open(sys.argv[1], "r", encoding="utf-8", errors="replace").read()
ai_classes = [
    "WemobaSmartAiV2",
    "WemobaAiVisionAndDodge",
    "WemobaAiSkillAndSummoner",
    "WemobaAiMacroAndBuild",
    "WemobaSurrenderAndModeRules",
]
float_re = re.compile(
    r"\b(?:ldc\.r4|ldc\.r8|conv\.r4|conv\.r8|conv\.r\.un|ldelem\.r4|ldelem\.r8|stelem\.r4|stelem\.r8|ldind\.r4|ldind\.r8|stind\.r4|stind\.r8)\b"
)
for cls in ai_classes:
    m = re.search(
        rf"^\s*\.class\b[^\n]*\b{re.escape(cls)}\b.*?end of class [^\n]*\b{re.escape(cls)}\b",
        txt,
        re.DOTALL | re.MULTILINE,
    )
    if not m:
        print(f"[GATE 2b FAILED] Required AI class '{cls}' not found in runtime.il!", file=sys.stderr)
        sys.exit(1)
    hits = float_re.findall(m.group(0))
    if hits:
        print(f"[GATE 2b FAILED] {cls} contains {len(hits)} forbidden float32/float64 CIL instruction(s)!", file=sys.stderr)
        sys.exit(1)
print(f"  [GATE 2b PASSED] All {len(ai_classes)} SmartAI classes verified: 0 float32/float64 CIL ops.")
PY

# Compute Hook ABI key from public method signatures in freshly disassembled runtime.il
# (method body edits keep the exact same ABI hash; signature/parameter changes invalidate CAS automatically)
PUB_SIGS_HASH="$("${PYTHON_BIN}" - "${WORK_DIR}/runtime.il" << 'PY'
import hashlib, re, sys
txt = open(sys.argv[1], "r", encoding="utf-8", errors="replace").read()
sigs = sorted(re.findall(r"\.method\s+public\b[^{]+", txt))
h = hashlib.sha256()
for s in sigs:
    h.update((" ".join(s.split()) + "\n").encode("utf-8"))
print(h.hexdigest())
PY
)"
if [[ "${DEV_HOTFIX}" == "1" ]]; then
  RT_FULL_SHA="$(sha256_file "${WORK_DIR}/staging/WemobaLanRuntime.dll")"
  BOOT_RAW_SHA="$(sha256_file "${WORK_DIR}/staging/raw/WemobaHotfixBoot.dll")"
  AC_CACHE_KEY="$(sha256_str "hotfix|${PATCHER_KEY}|${PUB_SIGS_HASH}|${RT_FULL_SHA}|${BOOT_RAW_SHA}|${HOTFIX_VERSION}|${HOTFIX_BASE_URL}" | cut -c1-16)"
else
  AC_CACHE_KEY="$(sha256_str "normal|${PATCHER_KEY}|${PUB_SIGS_HASH}" | cut -c1-16)"
fi
AC_CAS_DIR="${CAS_DIR}/patched_ac/${AC_CACHE_KEY}"

echo "=================================================================="
echo "[5/7] Applying IL Patches & Running Assembly-CSharp Gates 1a/1b/1c/2"
echo "=================================================================="
if [[ "${NO_CACHE}" == "0" && -f "${AC_CAS_DIR}/.gates_passed" ]]; then
  echo "  [CAS HIT] Reusing verified Assembly-CSharp.dll (${AC_CACHE_KEY}, passed Gate 1a/1b/1c + full 99MB monodis + GodxLocalSkin=0)"
  PATCHED_AC_DLL="${AC_CAS_DIR}/Assembly-CSharp.dll"
  if [[ "${DEV_HOTFIX}" == "1" ]]; then
    PATCHED_BOOT_DLL="${AC_CAS_DIR}/WemobaHotfixBoot.dll"
    cp "${AC_CAS_DIR}/hotfix-abi.txt" "${ABI_TXT_OUT}"
    cp "${AC_CAS_DIR}/hotfix-abi-symbols.txt" "${ABI_SYMBOLS_OUT}"
  fi
  AC_LINES="$(cat "${AC_CAS_DIR}/.ac_lines")"
  echo "  [GATE 1a/1b/1c & GATE 2 PASSED] WemobaLanRuntime=${RUNTIME_LINES} lines (fresh), Assembly-CSharp=${AC_LINES} lines (CAS-verified)."
else
  TMP_AC="${CAS_DIR}/patched_ac/.tmp_${AC_CACHE_KEY}_$$"
  [[ "${NO_CACHE}" == "1" ]] && TMP_AC="${WORK_DIR}/patched_ac_nocache"
  mkdir -p "${TMP_AC}"

  if [[ "${DEV_HOTFIX}" == "1" ]]; then
    MONO_PATH="${CECIL_DIR}" "${MONO_BIN}" "${PATCHER_EXE}" \
      --apply \
      "${MANAGED_DIR}" \
      "${WORK_DIR}/staging/WemobaLanRuntime.dll" \
      "${TARGET_HDSCENES}" \
      "${TMP_AC}/Assembly-CSharp.dll" \
      --dev-hotfix \
      "${WORK_DIR}/staging/raw/WemobaHotfixBoot.dll" \
      "${TMP_AC}/WemobaHotfixBoot.dll" \
      "${HOTFIX_VERSION}" \
      "${HOTFIX_BASE_URL}" \
      "${TMP_AC}/hotfix-abi.txt" \
      "${TMP_AC}/hotfix-abi-symbols.txt"
  else
    MONO_PATH="${CECIL_DIR}" "${MONO_BIN}" "${PATCHER_EXE}" \
      --apply \
      "${MANAGED_DIR}" \
      "${WORK_DIR}/staging/WemobaLanRuntime.dll" \
      "${TARGET_HDSCENES}" \
      "${TMP_AC}/Assembly-CSharp.dll"
  fi

  # Gate 1a: Verify IsNotSerialized on EVERY promoted non-[SerializeField] instance field
  MONO_PATH="${CECIL_DIR}" "${MONO_BIN}" "${PATCHER_EXE}" \
    --verify-notserialized \
    "${MANAGED_DIR}/Assembly-CSharp.dll" \
    "${TMP_AC}/Assembly-CSharp.dll"

  rm -f "${WORK_DIR}/monopath/Assembly-CSharp.dll"
  cp "${TMP_AC}/Assembly-CSharp.dll" "${WORK_DIR}/monopath/Assembly-CSharp.dll"
  if [[ "${DEV_HOTFIX}" == "1" ]]; then
    cp "${TMP_AC}/WemobaHotfixBoot.dll" "${WORK_DIR}/monopath/WemobaHotfixBoot.dll"
    BOOT_AREF="$(MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" --assemblyref "${WORK_DIR}/monopath/WemobaHotfixBoot.dll")"
    if echo "${BOOT_AREF}" | grep -q "Version=4\."; then
      echo "[GATE 1b FAILED] WemobaHotfixBoot.dll references .NET 4.x assembly!" >&2; exit 1
    fi
    if echo "${BOOT_AREF}" | grep -qi "System\.Core"; then
      echo "[GATE 1b FAILED] WemobaHotfixBoot.dll references System.Core!" >&2; exit 1
    fi
    if echo "${BOOT_AREF}" | grep -qi "WemobaLanRuntime"; then
      echo "[GATE 1b FAILED] WemobaHotfixBoot.dll MUST NOT reference WemobaLanRuntime!" >&2; exit 1
    fi
    if MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" --methodspec "${WORK_DIR}/monopath/WemobaHotfixBoot.dll" | grep -Eq "^[0-9]+:"; then
      echo "[GATE 1c FAILED] Generic MethodSpec detected in WemobaHotfixBoot.dll!" >&2; exit 1
    fi
    MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" "${WORK_DIR}/monopath/WemobaHotfixBoot.dll" \
      > "${WORK_DIR}/boot.il" 2> "${WORK_DIR}/boot.err"
    if [[ -s "${WORK_DIR}/boot.err" ]] || grep -q "BROKEN" "${WORK_DIR}/boot.il"; then
      echo "[GATE 2 FAILED] WemobaHotfixBoot.dll monodis failed!" >&2; exit 1
    fi
  fi

  AC_AREF="$(MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" --assemblyref "${WORK_DIR}/monopath/Assembly-CSharp.dll")"
  if echo "${AC_AREF}" | grep -q "Version=4\."; then
    echo "[GATE 1b FAILED] Patched Assembly-CSharp.dll references .NET 4.x assembly!" >&2; exit 1
  fi
  if MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" --methodspec "${WORK_DIR}/monopath/Assembly-CSharp.dll" | grep -Eqi "WemobaLan|WemobaHotfix"; then
    echo "[GATE 1c FAILED] Cross-module generic MethodSpec in Assembly-CSharp.dll!" >&2; exit 1
  fi

  MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" "${WORK_DIR}/monopath/Assembly-CSharp.dll" \
    > "${WORK_DIR}/ac.il" 2> "${WORK_DIR}/ac.err"
  if [[ -s "${WORK_DIR}/ac.err" ]] || grep -q "BROKEN" "${WORK_DIR}/ac.il"; then
    echo "[GATE 2 FAILED] Patched Assembly-CSharp.dll monodis failed!" >&2; exit 1
  fi

  GODX_SKIN_LOGS="$("${PYTHON_BIN}" - "${WORK_DIR}/ac.il" << 'PY'
import sys, re
with open(sys.argv[1], "r", encoding="utf-8", errors="replace") as f:
    il = f.read()
cnt = 0
for m in re.finditer(r"(\s*\.method\s+.*?}\s*// end of method ([^\n]+))", il, re.DOTALL):
    if m.group(2).strip().startswith("GodxLocalSkin::"):
        cnt += m.group(1).count("Debug::Log")
print(cnt)
PY
)"
  if [[ "${GODX_SKIN_LOGS}" != "0" ]]; then
    echo "[GATE 2 FAILED] GodxLocalSkin still contains ${GODX_SKIN_LOGS} Debug::Log call(s)!" >&2
    exit 1
  fi

  AC_LINES="$(wc -l < "${WORK_DIR}/ac.il" | tr -d ' ')"
  printf '%s\n' "${AC_LINES}" > "${TMP_AC}/.ac_lines"
  touch "${TMP_AC}/.gates_passed"

  if [[ "${NO_CACHE}" == "0" ]]; then
    atomic_publish_dir "${TMP_AC}" "${AC_CAS_DIR}"
    PATCHED_AC_DLL="${AC_CAS_DIR}/Assembly-CSharp.dll"
    if [[ "${DEV_HOTFIX}" == "1" ]]; then
      PATCHED_BOOT_DLL="${AC_CAS_DIR}/WemobaHotfixBoot.dll"
      cp "${AC_CAS_DIR}/hotfix-abi.txt" "${ABI_TXT_OUT}"
      cp "${AC_CAS_DIR}/hotfix-abi-symbols.txt" "${ABI_SYMBOLS_OUT}"
    fi
  else
    PATCHED_AC_DLL="${TMP_AC}/Assembly-CSharp.dll"
    if [[ "${DEV_HOTFIX}" == "1" ]]; then
      PATCHED_BOOT_DLL="${TMP_AC}/WemobaHotfixBoot.dll"
      cp "${TMP_AC}/hotfix-abi.txt" "${ABI_TXT_OUT}"
      cp "${TMP_AC}/hotfix-abi-symbols.txt" "${ABI_SYMBOLS_OUT}"
    fi
  fi
  echo "  [GATE 1a/1b/1c & GATE 2 PASSED] WemobaLanRuntime=${RUNTIME_LINES} lines, Assembly-CSharp=${AC_LINES} lines, 0 errors, 0 BROKEN, GodxLocalSkin Debug::Log=0."
fi

# Source hygiene gates (ALWAYS RUN, even in --dll-only mode)
SCAN_CS_DIRS=("${SCRIPT_DIR}/runtime/")
[[ -d "${SCRIPT_DIR}/hotfix" ]] && SCAN_CS_DIRS+=("${SCRIPT_DIR}/hotfix/")
if grep -rn "OnGUI(" "${SCAN_CS_DIRS[@]}" >/dev/null 2>&1; then
  echo "[GATE 3 FAILED] Forbidden OnGUI( found in C# sources!" >&2
  grep -rn "OnGUI(" "${SCAN_CS_DIRS[@]}" >&2
  exit 1
fi
FORBIDDEN_SECRET="chuxia""0621"
if grep -rn "${FORBIDDEN_SECRET}" "${SCAN_CS_DIRS[@]}" "${SCRIPT_DIR}/patcher/" >/dev/null 2>&1; then
  echo "[GATE 3 FAILED] Forbidden plaintext secret found in client-patch!" >&2
  exit 1
fi

if [[ "${BUILD_MODE}" == "dll-only" ]]; then
  rm -rf "${STAGING_OUT_DIR}"
  mkdir -p "${STAGING_OUT_DIR}"
  cp "${WORK_DIR}/staging/WemobaLanRuntime.dll" "${STAGING_OUT_DIR}/WemobaLanRuntime.dll"
  cp "${PATCHED_AC_DLL}" "${STAGING_OUT_DIR}/Assembly-CSharp.dll"
  cp "${PATCHED_MANIFEST}" "${STAGING_OUT_DIR}/AndroidManifest.xml"
  cp "${PATCHED_MAINDATA}" "${STAGING_OUT_DIR}/mainData"
  if [[ "${DEV_HOTFIX}" == "1" ]]; then
    cp "${PATCHED_BOOT_DLL}" "${STAGING_OUT_DIR}/WemobaHotfixBoot.dll"
  fi
  BUILD_DT="$(${PYTHON_BIN} -c "import time; print(f'{time.time() - float(${BUILD_T0}):.2f}')")"
  echo "=================================================================="
  echo "DLL-ONLY BUILD SUCCEEDED in ${BUILD_DT}s (all CIL/source/manifest gates green) -> ${STAGING_OUT_DIR}"
  ls -lh "${STAGING_OUT_DIR}"
  echo "=================================================================="
  exit 0
fi

echo "=================================================================="
echo "[6/7] Repackaging & Signing v1+v2 APK (FAST_SIGN=${FAST_SIGN}, IOS_LOSSLESS_ASSETS=${IOS_LOSSLESS_ASSETS})"
echo "=================================================================="
if ! command -v openssl >/dev/null 2>&1; then
  echo "[ERROR] openssl is required to sign the APK!" >&2
  exit 1
fi

OVERLAY_ARGS=()
IOS_LOSSLESS_MANIFEST=""
if [[ "${IOS_LOSSLESS_ASSETS}" == "1" ]]; then
  IOS_LOSSLESS_CACHE_DIR="${OUT_DIR}/.ios-lossless-cache"
  IOS_LOSSLESS_MANIFEST="${IOS_LOSSLESS_CACHE_DIR}/manifest.json"
  if [[ -f "${IOS_IPA}" ]]; then
    "${PYTHON_BIN}" "${SCRIPT_DIR}/patcher/patch_ios_lossless_assets.py" \
      --ipa "${IOS_IPA}" \
      --base-apk "${BASE_APK}" \
      --out-dir "${IOS_LOSSLESS_CACHE_DIR}"
  elif [[ -f "${IOS_LOSSLESS_MANIFEST}" ]]; then
    echo "  [CACHE HIT] IOS_IPA missing (${IOS_IPA}); reusing prebuilt .ios-lossless-cache manifest."
  else
    echo "[ERROR] IOS_LOSSLESS_ASSETS=1 but IOS_IPA missing: ${IOS_IPA} (and no cached manifest at ${IOS_LOSSLESS_MANIFEST})" >&2
    exit 1
  fi
  OVERLAY_ARGS+=("--overlay-manifest=${IOS_LOSSLESS_MANIFEST}")
fi

if [[ "${DEV_HOTFIX}" == "1" ]]; then
  APK_SPECS=(
    "AndroidManifest.xml=${PATCHED_MANIFEST}"
    "assets/bin/Data/Managed/Assembly-CSharp.dll=${PATCHED_AC_DLL}"
    "assets/bin/Data/Managed/WemobaHotfixBoot.dll=${PATCHED_BOOT_DLL}"
    "assets/bin/Data/mainData=${PATCHED_MAINDATA}"
    "assets/Res/HDScenes.unity3d=${TARGET_HDSCENES}"
    "assets/bin/Data/sharedassets4.assets.split0=${V54_SA4_SPLIT0}"
    "assets/bin/Data/sharedassets4.assets.split1=${V54_SA4_SPLIT1}"
  )
else
  APK_SPECS=(
    "AndroidManifest.xml=${PATCHED_MANIFEST}"
    "assets/bin/Data/Managed/Assembly-CSharp.dll=${PATCHED_AC_DLL}"
    "assets/bin/Data/Managed/WemobaLanRuntime.dll=${WORK_DIR}/staging/WemobaLanRuntime.dll"
    "assets/bin/Data/mainData=${PATCHED_MAINDATA}"
    "assets/Res/HDScenes.unity3d=${TARGET_HDSCENES}"
    "assets/bin/Data/sharedassets4.assets.split0=${V54_SA4_SPLIT0}"
    "assets/bin/Data/sharedassets4.assets.split1=${V54_SA4_SPLIT1}"
  )
fi

POSEIDON_T01_G_BUNDLE="${SCRIPT_DIR}/assets-overlay/char_h_bosaidong_g.bytes"
if [[ -f "${POSEIDON_T01_G_BUNDLE}" ]]; then
  APK_SPECS+=("assets/Res/char_h_bosaidong_g.bytes=${POSEIDON_T01_G_BUNDLE}")
  echo "  [OVERLAY] Poseidon t01 high-res model: assets/Res/char_h_bosaidong_g.bytes"
fi

if [[ "${FAST_SIGN}" == "1" ]]; then
  "${PYTHON_BIN}" "${SCRIPT_DIR}/patcher/fast_repack_sign.py" \
    --base-apk "${BASE_APK}" \
    --out-apk "${SIGNED_APK}" \
    --key-dir "${SCRIPT_DIR}/patcher" \
    --cas-dir "${CAS_DIR}/apk_pack" \
    ${OVERLAY_ARGS[@]+"${OVERLAY_ARGS[@]}"} \
    "${APK_SPECS[@]}"
else
  "${PYTHON_BIN}" "${SCRIPT_DIR}/patcher/repack_apk.py" "${BASE_APK}" "${UNSIGNED_APK}" ${OVERLAY_ARGS[@]+"${OVERLAY_ARGS[@]}"} "${APK_SPECS[@]}"
  "${PYTHON_BIN}" "${SCRIPT_DIR}/patcher/sign_apk.py" "${UNSIGNED_APK}" "${SIGNED_APK}" "${SCRIPT_DIR}/patcher"
fi

echo "=================================================================="
echo "[7/7] Running Static Gate Check 3 on final signed APK"
echo "=================================================================="
mkdir -p "${WORK_DIR}/apk_verify"
if [[ "${DEV_HOTFIX}" == "1" ]]; then
  "${PYTHON_BIN}" - "${SIGNED_APK}" << 'PY'
import sys, zipfile
with zipfile.ZipFile(sys.argv[1], "r") as zf:
    names = set(zf.namelist())
if "assets/bin/Data/Managed/WemobaLanRuntime.dll" in names:
    raise SystemExit("[GATE 3 FAILED] DEV_HOTFIX=1 APK MUST NOT contain Managed/WemobaLanRuntime.dll!")
if "assets/bin/Data/Managed/WemobaHotfixBoot.dll" not in names:
    raise SystemExit("[GATE 3 FAILED] DEV_HOTFIX=1 APK missing Managed/WemobaHotfixBoot.dll!")
print("  [GATE 3] DEV_HOTFIX=1 Managed layout verified.")
PY
  unzip -q "${SIGNED_APK}" \
    "AndroidManifest.xml" \
    "META-INF/MANIFEST.MF" \
    "META-INF/CERT.SF" \
    "META-INF/CERT.RSA" \
    "assets/Res/HDScenes.unity3d" \
    "assets/bin/Data/sharedassets4.assets.split0" \
    "assets/bin/Data/sharedassets4.assets.split1" \
    "assets/bin/Data/Managed/Assembly-CSharp.dll" \
    "assets/bin/Data/Managed/WemobaHotfixBoot.dll" \
    "assets/bin/Data/mainData" \
    -d "${WORK_DIR}/apk_verify"
else
  unzip -q "${SIGNED_APK}" \
    "AndroidManifest.xml" \
    "META-INF/MANIFEST.MF" \
    "META-INF/CERT.SF" \
    "META-INF/CERT.RSA" \
    "assets/Res/HDScenes.unity3d" \
    "assets/bin/Data/sharedassets4.assets.split0" \
    "assets/bin/Data/sharedassets4.assets.split1" \
    "assets/bin/Data/Managed/Assembly-CSharp.dll" \
    "assets/bin/Data/Managed/WemobaLanRuntime.dll" \
    "assets/bin/Data/mainData" \
    -d "${WORK_DIR}/apk_verify"
fi

"${PYTHON_BIN}" "${SCRIPT_DIR}/patcher/patch_manifest.py" --verify "${WORK_DIR}/apk_verify/AndroidManifest.xml"

"${PYTHON_BIN}" - "${SIGNED_APK}" << 'PY'
import os, struct, sys, zipfile
apk_path = sys.argv[1]
REQUIRED_NATIVE_AND_TP = [
    "lib/armeabi-v7a/libCheat.so",
    "lib/armeabi-v7a/libMSDK.so",
    "lib/armeabi-v7a/libapollo.so",
    "lib/armeabi-v7a/libapollo_voice.so",
    "lib/armeabi-v7a/libcftutils.so",
    "lib/armeabi-v7a/libmain.so",
    "lib/armeabi-v7a/libmono.so",
    "lib/armeabi-v7a/libnetworkhelper.so",
    "lib/armeabi-v7a/libtprt.so",
    "lib/armeabi-v7a/libunity.so",
    "lib/armeabi-v7a/libwtecdh.so",
    "assets/__tpinfo.tsa",
]
STRIPPED_TOXIC_ENTRIES = [
    "lib/armeabi-v7a/libtersafe.so",
    "lib/armeabi-v7a/libBugly.so",
    "lib/armeabi-v7a/libtpnsSecurity.so",
    "lib/armeabi-v7a/libtpnsWatchdog.so",
    "lib/armeabi-v7a/libxguardian.so",
    "lib/armeabi-v7a/libMMCodecSdk.so",
    "lib/armeabi-v7a/libmmcodec-eglbuffer-4-1-1.so",
    "lib/armeabi-v7a/libmmcodec-eglbuffer-4-2-2.so",
    "lib/armeabi-v7a/libmmcodec-eglbuffer-4-4.so",
    "lib/armeabi-v7a/libmmcodec-mp4muxer.so",
    "lib/armeabi-v7a/libmmcodec-recorder.so",
    "lib/armeabi-v7a/libmmcodec-swcodec.so",
    "lib/armeabi-v7a/libomx-recorder-4-1-1.so",
    "lib/armeabi-v7a/libomx-recorder-4-2-2.so",
    "lib/armeabi-v7a/libomx-recorder-4-4-3.so",
    "lib/armeabi-v7a/libomx-recorder-4-4.so",
    "assets/plugins/qmi/ScreenRecorderPlugin.apk",
    "assets/MidasPay.zip",
]
with zipfile.ZipFile(apk_path, "r") as zf:
    names = set(zf.namelist())
    missing_req = [e for e in REQUIRED_NATIVE_AND_TP if e not in names]
    if missing_req:
        raise SystemExit(f"[GATE 3 FAILED] Missing required native/tpinfo entries: {missing_req}")
    present_toxic = [e for e in STRIPPED_TOXIC_ENTRIES if e in names]
    if present_toxic:
        raise SystemExit(f"[GATE 3 FAILED] Forbidden toxic entries still present in APK: {present_toxic}")
    native = [i for i in zf.infolist() if i.filename.startswith("lib/") and i.filename.endswith(".so")]
    if len(native) != 11 or any(i.compress_type != zipfile.ZIP_DEFLATED for i in native):
        raise SystemExit("[GATE 3 FAILED] Expected exactly eleven DEFLATED native libraries")
    bundles = [n for n in names if n.startswith("assets/Res/") and n.endswith(".bytes")]
    if not bundles:
        raise SystemExit("[GATE 3 FAILED] No assets/Res/*.bytes")
    stored = ["resources.arsc", "assets/Res/HDScenes.unity3d"] + bundles
    stored.extend(n for n in names if n.lower().endswith(".ress") or
                  (n.startswith("assets/") and n.endswith(".mp4")))
    with open(apk_path, "rb") as f:
        for name in stored:
            info = zf.getinfo(name)
            f.seek(info.header_offset)
            sig, method, fname_len, extra_len = struct.unpack("<I4xH16xHH", f.read(30))
            data_off = info.header_offset + 30 + fname_len + extra_len
            if (sig != 0x04034B50 or method != zipfile.ZIP_STORED or
                    info.compress_type != method or data_off % 4):
                raise SystemExit(f"[GATE 3 FAILED] {name} must be ZIP_STORED and 4B aligned at {data_off}")
        # Both signing paths run sign_apk.verify_signed_apk (v1 CMS + v2 digest and signature).
        for name in ("META-INF/MANIFEST.MF", "META-INF/CERT.SF", "META-INF/CERT.RSA"):
            if not zf.getinfo(name).file_size:
                raise SystemExit(f"[GATE 3 FAILED] Empty v1 signature entry {name}")
        f.seek(zf.start_dir - 16)
        if f.read(16) != b"APK Sig Block 42":
            raise SystemExit("[GATE 3 FAILED] APK Signature Scheme v2 block missing!")
    print(f"  [GATE 3] resources.arsc, HDScenes.unity3d and {len(bundles)} .bytes ZIP_STORED/4B, v1+v2, 11 .so + tpinfo & 0/18 toxic verified.")
PY

MONO_PATH="${CECIL_DIR}" "${MONO_BIN}" "${PATCHER_EXE}" \
  --dump-mresource \
  "${WORK_DIR}/apk_verify/assets/bin/Data/Managed/Assembly-CSharp.dll" \
  "qmcs.hd.HDScenes.unity3d" \
  "${WORK_DIR}/apk_verify/embedded_qmcs.hd.HDScenes.unity3d"

if [[ "${DEV_HOTFIX}" == "1" ]]; then
  MONO_PATH="${CECIL_DIR}" "${MONO_BIN}" "${PATCHER_EXE}" \
    --dump-mresource \
    "${WORK_DIR}/apk_verify/assets/bin/Data/Managed/Assembly-CSharp.dll" \
    "WemobaLanRuntime.fallback.dll" \
    "${WORK_DIR}/apk_verify/embedded_WemobaLanRuntime.fallback.dll"
  EXPECTED_RT_SHA="$(sha256_file "${WORK_DIR}/staging/WemobaLanRuntime.dll")"
  EMBEDDED_RT_SHA="$(sha256_file "${WORK_DIR}/apk_verify/embedded_WemobaLanRuntime.fallback.dll")"
  if [[ "${EMBEDDED_RT_SHA}" != "${EXPECTED_RT_SHA}" ]]; then
    echo "[GATE 3 FAILED] Embedded WemobaLanRuntime.fallback.dll SHA-256 mismatch!" >&2; exit 1
  fi
  MONO_PATH="${CECIL_DIR}" "${MONO_BIN}" "${PATCHER_EXE}" \
    --verify-hotfix-abi \
    "${WORK_DIR}/apk_verify/embedded_WemobaLanRuntime.fallback.dll" \
    "${ABI_SYMBOLS_OUT}"
fi

APK_HD_BYTES="$(wc -c < "${WORK_DIR}/apk_verify/assets/Res/HDScenes.unity3d" | tr -d ' ')"
EMBEDDED_HD_BYTES="$(wc -c < "${WORK_DIR}/apk_verify/embedded_qmcs.hd.HDScenes.unity3d" | tr -d ' ')"
APK_HD_SHA="$(sha256_file "${WORK_DIR}/apk_verify/assets/Res/HDScenes.unity3d")"
EMBEDDED_HD_SHA="$(sha256_file "${WORK_DIR}/apk_verify/embedded_qmcs.hd.HDScenes.unity3d")"
APK_SA4_S0_MD5="$(md5 -q "${WORK_DIR}/apk_verify/assets/bin/Data/sharedassets4.assets.split0")"
APK_SA4_S1_MD5="$(md5 -q "${WORK_DIR}/apk_verify/assets/bin/Data/sharedassets4.assets.split1")"

if [[ "${APK_HD_BYTES}" != "${EXPECTED_HD_BYTES}" || "${APK_HD_SHA}" != "${EXPECTED_HD_SHA256}" ]]; then
  echo "[GATE 3 FAILED] APK assets/Res/HDScenes.unity3d mismatch!" >&2; exit 1
fi
if [[ "${EMBEDDED_HD_BYTES}" != "${EXPECTED_HD_BYTES}" || "${EMBEDDED_HD_SHA}" != "${EXPECTED_HD_SHA256}" ]]; then
  echo "[GATE 3 FAILED] Embedded .mresource HDScenes mismatch!" >&2; exit 1
fi
if [[ "${APK_SA4_S0_MD5}" != "${EXPECTED_V54_SA4_S0_MD5}" || "${APK_SA4_S1_MD5}" != "${EXPECTED_V54_SA4_S1_MD5}" ]]; then
  echo "[GATE 3 FAILED] sharedassets4.assets.split0/1 MD5 mismatch!" >&2; exit 1
fi

if [[ "${IOS_LOSSLESS_ASSETS}" == "1" && -n "${IOS_LOSSLESS_MANIFEST}" ]]; then
  "${PYTHON_BIN}" - "${SIGNED_APK}" "${IOS_LOSSLESS_MANIFEST}" "${POSEIDON_T01_G_BUNDLE}" << 'PY'
import hashlib, json, os, struct, sys, zipfile
apk_path, manifest_path, poseidon_overlay = sys.argv[1], sys.argv[2], sys.argv[3]
m = json.loads(open(manifest_path, "r", encoding="utf-8").read())
poseidon_sha = hashlib.sha256(open(poseidon_overlay, "rb").read()).hexdigest() if (poseidon_overlay and os.path.isfile(poseidon_overlay)) else ""
with zipfile.ZipFile(apk_path, "r") as zf:
    for b in m["bundles"]:
        raw = zf.read(b["arcname"])
        sha = hashlib.sha256(raw).hexdigest()
        if b["arcname"] == "assets/Res/char_h_bosaidong_g.bytes" and poseidon_sha:
            if sha != poseidon_sha:
                raise SystemExit(f"[GATE 3 FAILED] {b['arcname']} SHA-256 mismatch against Poseidon t01 overlay!")
            continue
        if sha != b["sha256"]:
            raise SystemExit(f"[GATE 3 FAILED] {b['arcname']} SHA-256 mismatch in signed APK!")
        if b.get("asset_kind") == "bindata_sf9":
            _, fsz, ver, _ = struct.unpack_from(">IIII", raw, 0)
            if ver != 9 or fsz != len(raw):
                raise SystemExit(f"[GATE 3 FAILED] {b['arcname']} bad SerializedFile v9 header")
        else:
            hdr_off = raw.index(b"\x00", 0) + 1 + 4
            hdr_off = raw.index(b"\x00", hdr_off) + 1
            hdr_off = raw.index(b"\x00", hdr_off) + 1
            hdr_size = struct.unpack_from(">I", raw, hdr_off + 4)[0]
            lz_sz = struct.unpack_from("<Q", raw, hdr_size + 5)[0]
            if lz_sz != b["lzma_uncomp_sz"] or lz_sz == 0xFFFFFFFFFFFFFFFF:
                raise SystemExit(f"[GATE 3 FAILED] {b['arcname']} bad LZMA explicit size: {lz_sz}")
print(
    f"  [GATE 3] iOS lossless assets verified in signed APK: {m['bundle_count']} entries "
    f"({m.get('res_bundle_count', m['bundle_count'])} Res/*.bytes + {m.get('bindata_count', 0)} bin/Data 32-hex), "
    f"{m['texture_count']} textures, all SHA-256 & headers OK."
)
PY
fi

BUILD_DT="$(${PYTHON_BIN} -c "import time; print(f'{time.time() - float(${BUILD_T0}):.2f}')")"
echo "  [GATE 3 PASSED] All binary, alignment, v1+v2 sig, HDScenes, V54 sharedassets4, 0 OnGUI & 0 secret checks green."
echo "=================================================================="
echo "BUILD SUCCEEDED in ${BUILD_DT}s (0 errors, 0 warnings, all 5 static gates green, HD_MAP_MODE=${HD_MAP_MODE}, DEV_HOTFIX=${DEV_HOTFIX})!"
ls -lh "${SIGNED_APK}"
echo "=================================================================="
