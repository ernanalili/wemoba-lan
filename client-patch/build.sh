#!/usr/bin/env bash
# ==============================================================================
# 《全民超神》客户端整合补丁一键构建与静态验包流水线 (build.sh - v55-merged 统一终版)
# 唯一底盘：game-adventure-v55-merged-a16.apk
# 高清地图双模式一键切换（环境变量 HD_MAP_MODE，默认 orig）：
#   - HD_MAP_MODE=orig (默认)   : qmcs.hd.HDScenes.unity3d
#       精确大小 54153897 字节，SHA-256 afc8dab5df4a6319cb3c6556f773cc57a7001ffb0e2820142098fe04de956435
#   - [已移除默认启用] HD_MAP_MODE=etc2_2x: 旧版 UnityPy 重打包产物存在 215 字节未对齐偏移及 LZMA 头 size=-1 问题，
#       真机 Unity 4.7.1f1 加载失败导致战斗蓝屏无地形，默认已回退为官方原版 orig。
# 热更测试底包模式（环境变量 DEV_HOTFIX，默认 0）：
#   - DEV_HOTFIX=0 (默认) : 正式包构建，与历史行为 100% 一致，不包含任何热更引导或请求逻辑。
#   - DEV_HOTFIX=1        : 编译薄引导 WemobaHotfixBoot.dll，将兜底 WemobaLanRuntime.dll 内嵌为
#                           Assembly-CSharp.dll 的 .mresource (WemobaLanRuntime.fallback.dll)，
#                           不把 WemobaLanRuntime.dll 放入 Managed/，输出并归档：
#                           out/wemoba-lan-dev-hotfix-${HOTFIX_VERSION}-signed.apk
#                           out/hotfix-abi.txt + out/hotfix-abi-symbols.txt
# ==============================================================================
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"

BASE_APK="${BASE_APK:-/Users/xianjuchuxiawushuiqi/全民超神/game-adventure-v55-merged-a16.apk}"
V54_APK="${V54_APK:-/Users/xianjuchuxiawushuiqi/全民超神/game-adventure-v54-android15.apk}"

DEV_HOTFIX="${DEV_HOTFIX:-0}"
HOTFIX_VERSION="${HOTFIX_VERSION:-v7.2}"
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
fi

HD_MAP_MODE="${HD_MAP_MODE:-orig}"
if [[ "${HD_MAP_MODE}" == "orig" ]]; then
  TARGET_HDSCENES="${OFFICIAL_HDSCENES:-/Users/xianjuchuxiawushuiqi/全民超神/qmcs.hd.HDScenes.unity3d}"
  EXPECTED_HD_BYTES="54153897"
  EXPECTED_HD_SHA256="afc8dab5df4a6319cb3c6556f773cc57a7001ffb0e2820142098fe04de956435"
elif [[ "${HD_MAP_MODE}" == "etc2_2x" ]]; then
  echo "[WARN] HD_MAP_MODE=etc2_2x default has been removed due to Unity 4.7.1f1 load failure (blue screen / missing terrain)." >&2
  TARGET_HDSCENES="${ETC2_2X_HDSCENES:-/Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan/hd-map/etc2_hd/HDScenes_etc2_2x.unity3d}"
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

OUT_DIR="${SCRIPT_DIR}/out"
if [[ "${DEV_HOTFIX}" == "1" ]]; then
  UNSIGNED_APK="${WORK_DIR}/wemoba-lan-dev-hotfix-${HOTFIX_VERSION}-unsigned.apk"
  SIGNED_APK="${OUT_DIR}/wemoba-lan-dev-hotfix-${HOTFIX_VERSION}-signed.apk"
  ABI_TXT_OUT="${OUT_DIR}/hotfix-abi.txt"
  ABI_SYMBOLS_OUT="${OUT_DIR}/hotfix-abi-symbols.txt"
else
  UNSIGNED_APK="${OUT_DIR}/wemoba-lan-v1-unsigned.apk"
  SIGNED_APK="${OUT_DIR}/wemoba-lan-v1-signed.apk"
fi

echo "=================================================================="
echo "[1/7] Checking read-only v55-merged chassis, official V54 home & HD map (HD_MAP_MODE=${HD_MAP_MODE}, DEV_HOTFIX=${DEV_HOTFIX})"
echo "=================================================================="
[[ -f "${BASE_APK}" ]] || { echo "[ERROR] v55-merged chassis APK missing: ${BASE_APK}" >&2; exit 1; }
[[ -f "${V54_APK}" ]] || { echo "[ERROR] Official V54 APK missing: ${V54_APK}" >&2; exit 1; }
[[ -f "${TARGET_HDSCENES}" ]] || { echo "[ERROR] Target HDScenes bundle missing: ${TARGET_HDSCENES}" >&2; exit 1; }

TARGET_HD_BYTES="$(wc -c < "${TARGET_HDSCENES}" | tr -d ' ')"
if [[ "${TARGET_HD_BYTES}" != "${EXPECTED_HD_BYTES}" ]]; then
  echo "[ERROR] HDScenes byte size mismatch for HD_MAP_MODE=${HD_MAP_MODE}: got ${TARGET_HD_BYTES}, expected ${EXPECTED_HD_BYTES}" >&2
  exit 1
fi

TARGET_HD_SHA256="$(shasum -a 256 "${TARGET_HDSCENES}" | awk '{print $1}')"
if [[ "${TARGET_HD_SHA256}" != "${EXPECTED_HD_SHA256}" ]]; then
  echo "[ERROR] HDScenes SHA-256 mismatch for HD_MAP_MODE=${HD_MAP_MODE}: got ${TARGET_HD_SHA256}, expected ${EXPECTED_HD_SHA256}" >&2
  exit 1
fi

mkdir -p "${WORK_DIR}/base" "${WORK_DIR}/v54" "${WORK_DIR}/staging" "${WORK_DIR}/monopath" "${OUT_DIR}"

unzip -q "${BASE_APK}" \
  "AndroidManifest.xml" \
  "assets/bin/Data/Managed/*.dll" \
  "assets/bin/Data/mainData" \
  -d "${WORK_DIR}/base"

unzip -q "${V54_APK}" \
  "assets/bin/Data/sharedassets4.assets.split0" \
  "assets/bin/Data/sharedassets4.assets.split1" \
  -d "${WORK_DIR}/v54"

MANAGED_DIR="${WORK_DIR}/base/assets/bin/Data/Managed"
V54_SA4_SPLIT0="${WORK_DIR}/v54/assets/bin/Data/sharedassets4.assets.split0"
V54_SA4_SPLIT1="${WORK_DIR}/v54/assets/bin/Data/sharedassets4.assets.split1"

V54_SA4_S0_MD5="$(md5 -q "${V54_SA4_SPLIT0}")"
V54_SA4_S1_MD5="$(md5 -q "${V54_SA4_SPLIT1}")"
if [[ "${V54_SA4_S0_MD5}" != "${EXPECTED_V54_SA4_S0_MD5}" || "${V54_SA4_S1_MD5}" != "${EXPECTED_V54_SA4_S1_MD5}" ]]; then
  echo "[ERROR] Official V54 sharedassets4.assets.split0/split1 MD5 mismatch: got ${V54_SA4_S0_MD5} / ${V54_SA4_S1_MD5}" >&2
  exit 1
fi

echo "  Verified chassis APK                             = ${BASE_APK}"
echo "  HD_MAP_MODE                                      = ${HD_MAP_MODE} (${TARGET_HD_BYTES} bytes)"
echo "  Target HDScenes SHA-256                          = ${TARGET_HD_SHA256}"
echo "  Official V54 sharedassets4.split0 MD5            = ${V54_SA4_S0_MD5}"
echo "  Official V54 sharedassets4.split1 MD5            = ${V54_SA4_S1_MD5}"

echo "=================================================================="
echo "[2/7] Compiling WemobaPatcher.exe (0 warnings) & staging public DLL"
echo "=================================================================="
"${MCS_BIN}" -warnaserror \
  -r:"${CECIL_GAC}" \
  -out:"${WORK_DIR}/staging/WemobaPatcher.exe" \
  "${SCRIPT_DIR}/patcher/WemobaPatcher.cs"

MONO_PATH="${CECIL_DIR}" "${MONO_BIN}" "${WORK_DIR}/staging/WemobaPatcher.exe" \
  --prepare "${MANAGED_DIR}" "${WORK_DIR}/staging/Assembly-CSharp-public.dll"

echo "=================================================================="
echo "[3/7] Compiling standalone WemobaLanRuntime.dll (-nostdlib -sdk:2 -warnaserror)"
echo "=================================================================="
"${MCS_BIN}" \
  -nostdlib -sdk:2 -target:library -optimize+ -warnaserror \
  -r:"${MANAGED_DIR}/mscorlib.dll" \
  -r:"${MANAGED_DIR}/System.dll" \
  -r:"${MANAGED_DIR}/UnityEngine.dll" \
  -r:"${MANAGED_DIR}/Assembly-CSharp-firstpass.dll" \
  -r:"${WORK_DIR}/staging/Assembly-CSharp-public.dll" \
  -out:"${WORK_DIR}/staging/WemobaLanRuntime.dll" \
  "${SCRIPT_DIR}"/runtime/*.cs

ls -lh "${WORK_DIR}/staging/WemobaLanRuntime.dll"

if [[ "${DEV_HOTFIX}" == "1" ]]; then
  echo "  [DEV_HOTFIX=1] Compiling thin bootstrap WemobaHotfixBoot.dll (-nostdlib -sdk:2 -warnaserror, 0 WemobaLanRuntime ref)"
  mkdir -p "${WORK_DIR}/staging/raw"
  "${MCS_BIN}" \
    -nostdlib -sdk:2 -target:library -optimize+ -warnaserror \
    -r:"${MANAGED_DIR}/mscorlib.dll" \
    -r:"${MANAGED_DIR}/System.dll" \
    -r:"${MANAGED_DIR}/UnityEngine.dll" \
    -r:"${WORK_DIR}/staging/Assembly-CSharp-public.dll" \
    -out:"${WORK_DIR}/staging/raw/WemobaHotfixBoot.dll" \
    "${SCRIPT_DIR}/hotfix/WemobaHotfixBoot.cs"
  ls -lh "${WORK_DIR}/staging/raw/WemobaHotfixBoot.dll"
fi

echo "=================================================================="
echo "[4/7] Applying v55-merged IL patches (8 fixes + HD_MAP_MODE=${HD_MAP_MODE}, DEV_HOTFIX=${DEV_HOTFIX})"
echo "=================================================================="
if [[ "${DEV_HOTFIX}" == "1" ]]; then
  MONO_PATH="${CECIL_DIR}" "${MONO_BIN}" "${WORK_DIR}/staging/WemobaPatcher.exe" \
    --apply \
    "${MANAGED_DIR}" \
    "${WORK_DIR}/staging/WemobaLanRuntime.dll" \
    "${TARGET_HDSCENES}" \
    "${WORK_DIR}/staging/Assembly-CSharp.dll" \
    --dev-hotfix \
    "${WORK_DIR}/staging/raw/WemobaHotfixBoot.dll" \
    "${WORK_DIR}/staging/WemobaHotfixBoot.dll" \
    "${HOTFIX_VERSION}" \
    "${HOTFIX_BASE_URL}" \
    "${ABI_TXT_OUT}" \
    "${ABI_SYMBOLS_OUT}"
else
  MONO_PATH="${CECIL_DIR}" "${MONO_BIN}" "${WORK_DIR}/staging/WemobaPatcher.exe" \
    --apply \
    "${MANAGED_DIR}" \
    "${WORK_DIR}/staging/WemobaLanRuntime.dll" \
    "${TARGET_HDSCENES}" \
    "${WORK_DIR}/staging/Assembly-CSharp.dll"
fi

"${PYTHON_BIN}" "${SCRIPT_DIR}/patcher/patch_maindata.py" \
  "${WORK_DIR}/base/assets/bin/Data/mainData" \
  "${WORK_DIR}/staging/mainData"

"${PYTHON_BIN}" "${SCRIPT_DIR}/patcher/patch_manifest.py" \
  "${WORK_DIR}/base/AndroidManifest.xml" \
  "${WORK_DIR}/staging/AndroidManifest.xml"

echo "=================================================================="
echo "[5/7] Running Static Gates 1a/1b/1c & Gate 2 (NotSerialized + AssemblyRef + MethodSpec + Full monodis)"
echo "=================================================================="
# Gate 1a: Verify IsNotSerialized on EVERY promoted non-[SerializeField] instance field
MONO_PATH="${CECIL_DIR}" "${MONO_BIN}" "${WORK_DIR}/staging/WemobaPatcher.exe" \
  --verify-notserialized \
  "${MANAGED_DIR}/Assembly-CSharp.dll" \
  "${WORK_DIR}/staging/Assembly-CSharp.dll"

# Build isolated MONO_PATH (all game Managed DLLs EXCEPT Unity 2.0 mscorlib.dll so host monodis runs cleanly)
for dll in "${MANAGED_DIR}"/*.dll; do
  bname="$(basename "${dll}")"
  if [[ "${bname}" != "mscorlib.dll" && "${bname}" != "Assembly-CSharp.dll" ]]; then
    cp "${dll}" "${WORK_DIR}/monopath/${bname}"
  fi
done
cp "${WORK_DIR}/staging/WemobaLanRuntime.dll" "${WORK_DIR}/monopath/WemobaLanRuntime.dll"
cp "${WORK_DIR}/staging/Assembly-CSharp.dll" "${WORK_DIR}/monopath/Assembly-CSharp.dll"
if [[ "${DEV_HOTFIX}" == "1" ]]; then
  cp "${WORK_DIR}/staging/WemobaHotfixBoot.dll" "${WORK_DIR}/monopath/WemobaHotfixBoot.dll"
fi

# Gate 1b: Verify mscorlib 2.0.5.0 / System 2.0.5.0, NO .NET 4.x / System.Core reference
RUNTIME_AREF="$(MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" --assemblyref "${WORK_DIR}/monopath/WemobaLanRuntime.dll")"
echo "${RUNTIME_AREF}"
if echo "${RUNTIME_AREF}" | grep -q "Version=4\."; then
  echo "[GATE 1b FAILED] WemobaLanRuntime.dll references .NET 4.x assembly!" >&2
  exit 1
fi
if echo "${RUNTIME_AREF}" | grep -qi "System\.Core"; then
  echo "[GATE 1b FAILED] WemobaLanRuntime.dll references System.Core!" >&2
  exit 1
fi

if [[ "${DEV_HOTFIX}" == "1" ]]; then
  BOOT_AREF="$(MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" --assemblyref "${WORK_DIR}/monopath/WemobaHotfixBoot.dll")"
  echo "${BOOT_AREF}"
  if echo "${BOOT_AREF}" | grep -q "Version=4\."; then
    echo "[GATE 1b FAILED] WemobaHotfixBoot.dll references .NET 4.x assembly!" >&2
    exit 1
  fi
  if echo "${BOOT_AREF}" | grep -qi "System\.Core"; then
    echo "[GATE 1b FAILED] WemobaHotfixBoot.dll references System.Core!" >&2
    exit 1
  fi
  if echo "${BOOT_AREF}" | grep -qi "WemobaLanRuntime"; then
    echo "[GATE 1b FAILED] WemobaHotfixBoot.dll MUST NOT reference WemobaLanRuntime!" >&2
    exit 1
  fi
fi

AC_AREF="$(MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" --assemblyref "${WORK_DIR}/monopath/Assembly-CSharp.dll")"
if echo "${AC_AREF}" | grep -q "Version=4\."; then
  echo "[GATE 1b FAILED] Patched Assembly-CSharp.dll references .NET 4.x assembly!" >&2
  exit 1
fi

# Gate 1c: Verify ZERO cross-module generic MethodSpec on Assembly-CSharp.dll, WemobaLanRuntime.dll (and WemobaHotfixBoot.dll)
if MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" --methodspec "${WORK_DIR}/monopath/Assembly-CSharp.dll" | grep -Eqi "WemobaLan|WemobaHotfix"; then
  echo "[GATE 1c FAILED] Cross-module generic MethodSpec to WemobaLanRuntime/WemobaHotfixBoot detected in Assembly-CSharp.dll!" >&2
  exit 1
fi
if MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" --methodspec "${WORK_DIR}/monopath/WemobaLanRuntime.dll" | grep -Eq "^[0-9]+:"; then
  echo "[GATE 1c FAILED] Generic MethodSpec detected in WemobaLanRuntime.dll!" >&2
  MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" --methodspec "${WORK_DIR}/monopath/WemobaLanRuntime.dll" >&2
  exit 1
fi
if [[ "${DEV_HOTFIX}" == "1" ]]; then
  if MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" --methodspec "${WORK_DIR}/monopath/WemobaHotfixBoot.dll" | grep -Eq "^[0-9]+:"; then
    echo "[GATE 1c FAILED] Generic MethodSpec detected in WemobaHotfixBoot.dll!" >&2
    MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" --methodspec "${WORK_DIR}/monopath/WemobaHotfixBoot.dll" >&2
    exit 1
  fi
fi
echo "  [GATE 1a/1b/1c PASSED] IsNotSerialized safety, Unity 2.0 AssemblyRef & 0 cross-module MethodSpec verified."

# Gate 2: Full monodis CIL disassembly on WemobaLanRuntime.dll, (WemobaHotfixBoot.dll), and Assembly-CSharp.dll + GodxLocalSkin 0 Debug::Log check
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

BOOT_LINES_SUMMARY=""
if [[ "${DEV_HOTFIX}" == "1" ]]; then
  MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" "${WORK_DIR}/monopath/WemobaHotfixBoot.dll" \
    > "${WORK_DIR}/boot.il" 2> "${WORK_DIR}/boot.err"
  if [[ -s "${WORK_DIR}/boot.err" ]]; then
    echo "[GATE 2 FAILED] monodis stderr non-empty on WemobaHotfixBoot.dll:" >&2
    cat "${WORK_DIR}/boot.err" >&2
    exit 1
  fi
  if grep -q "BROKEN" "${WORK_DIR}/boot.il"; then
    echo "[GATE 2 FAILED] BROKEN token found in WemobaHotfixBoot.il!" >&2
    exit 1
  fi
  BOOT_LINES="$(wc -l < "${WORK_DIR}/boot.il" | tr -d ' ')"
  BOOT_LINES_SUMMARY="WemobaHotfixBoot=${BOOT_LINES} lines, "
fi

MONO_PATH="${WORK_DIR}/monopath" "${MONODIS_BIN}" "${WORK_DIR}/monopath/Assembly-CSharp.dll" \
  > "${WORK_DIR}/ac.il" 2> "${WORK_DIR}/ac.err"
if [[ -s "${WORK_DIR}/ac.err" ]]; then
  echo "[GATE 2 FAILED] monodis stderr non-empty on patched Assembly-CSharp.dll:" >&2
  cat "${WORK_DIR}/ac.err" >&2
  exit 1
fi
if grep -q "BROKEN" "${WORK_DIR}/ac.il"; then
  echo "[GATE 2 FAILED] BROKEN token found in patched Assembly-CSharp.il!" >&2
  exit 1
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

RUNTIME_LINES="$(wc -l < "${WORK_DIR}/runtime.il" | tr -d ' ')"
AC_LINES="$(wc -l < "${WORK_DIR}/ac.il" | tr -d ' ')"
echo "  [GATE 2 PASSED] Full monodis disassembly clean (${BOOT_LINES_SUMMARY}WemobaLanRuntime=${RUNTIME_LINES} lines, Assembly-CSharp=${AC_LINES} lines, 0 errors, 0 BROKEN, GodxLocalSkin Debug::Log=${GODX_SKIN_LOGS})."

echo "=================================================================="
echo "[6/7] Repackaging $(basename "${UNSIGNED_APK}") from v55-merged chassis & signing v1+v2 APK"
echo "=================================================================="
OVERLAY_ARGS=()
IOS_LOSSLESS_MANIFEST=""
if [[ "${IOS_LOSSLESS_ASSETS}" == "1" ]]; then
  if [[ ! -f "${IOS_IPA}" ]]; then
    echo "[ERROR] IOS_LOSSLESS_ASSETS=1 but IOS_IPA missing: ${IOS_IPA}" >&2
    exit 1
  fi
  IOS_LOSSLESS_CACHE_DIR="${OUT_DIR}/.ios-lossless-cache"
  "${PYTHON_BIN}" "${SCRIPT_DIR}/patcher/patch_ios_lossless_assets.py" \
    --ipa "${IOS_IPA}" \
    --base-apk "${BASE_APK}" \
    --out-dir "${IOS_LOSSLESS_CACHE_DIR}"
  IOS_LOSSLESS_MANIFEST="${IOS_LOSSLESS_CACHE_DIR}/manifest.json"
  OVERLAY_ARGS+=("--overlay-manifest=${IOS_LOSSLESS_MANIFEST}")
fi

if [[ "${DEV_HOTFIX}" == "1" ]]; then
  "${PYTHON_BIN}" "${SCRIPT_DIR}/patcher/repack_apk.py" \
    "${BASE_APK}" \
    "${UNSIGNED_APK}" \
    ${OVERLAY_ARGS[@]+"${OVERLAY_ARGS[@]}"} \
    "AndroidManifest.xml=${WORK_DIR}/staging/AndroidManifest.xml" \
    "assets/bin/Data/Managed/Assembly-CSharp.dll=${WORK_DIR}/staging/Assembly-CSharp.dll" \
    "assets/bin/Data/Managed/WemobaHotfixBoot.dll=${WORK_DIR}/staging/WemobaHotfixBoot.dll" \
    "assets/bin/Data/mainData=${WORK_DIR}/staging/mainData" \
    "assets/Res/HDScenes.unity3d=${TARGET_HDSCENES}" \
    "assets/bin/Data/sharedassets4.assets.split0=${V54_SA4_SPLIT0}" \
    "assets/bin/Data/sharedassets4.assets.split1=${V54_SA4_SPLIT1}"
else
  "${PYTHON_BIN}" "${SCRIPT_DIR}/patcher/repack_apk.py" \
    "${BASE_APK}" \
    "${UNSIGNED_APK}" \
    ${OVERLAY_ARGS[@]+"${OVERLAY_ARGS[@]}"} \
    "AndroidManifest.xml=${WORK_DIR}/staging/AndroidManifest.xml" \
    "assets/bin/Data/Managed/Assembly-CSharp.dll=${WORK_DIR}/staging/Assembly-CSharp.dll" \
    "assets/bin/Data/Managed/WemobaLanRuntime.dll=${WORK_DIR}/staging/WemobaLanRuntime.dll" \
    "assets/bin/Data/mainData=${WORK_DIR}/staging/mainData" \
    "assets/Res/HDScenes.unity3d=${TARGET_HDSCENES}" \
    "assets/bin/Data/sharedassets4.assets.split0=${V54_SA4_SPLIT0}" \
    "assets/bin/Data/sharedassets4.assets.split1=${V54_SA4_SPLIT1}"
fi

if ! command -v openssl >/dev/null 2>&1; then
  echo "[ERROR] openssl is required to sign the APK!" >&2
  exit 1
fi
"${PYTHON_BIN}" "${SCRIPT_DIR}/patcher/sign_apk.py" \
  "${UNSIGNED_APK}" \
  "${SIGNED_APK}" \
  "${SCRIPT_DIR}/patcher"

echo "=================================================================="
echo "[7/7] Running Static Gate Check 3 on final signed APK & runtime sources"
echo "=================================================================="
SCAN_CS_DIRS=("${SCRIPT_DIR}/runtime/")
if [[ -d "${SCRIPT_DIR}/hotfix" ]]; then
  SCAN_CS_DIRS+=("${SCRIPT_DIR}/hotfix/")
fi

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

mkdir -p "${WORK_DIR}/apk_verify"
if [[ "${DEV_HOTFIX}" == "1" ]]; then
  # Assert Managed/WemobaLanRuntime.dll is strictly ABSENT and Managed/WemobaHotfixBoot.dll is PRESENT
  "${PYTHON_BIN}" - "${SIGNED_APK}" << 'PY'
import sys, zipfile
apk_path = sys.argv[1]
with zipfile.ZipFile(apk_path, "r") as zf:
    names = set(zf.namelist())
if "assets/bin/Data/Managed/WemobaLanRuntime.dll" in names:
    raise SystemExit("[GATE 3 FAILED] DEV_HOTFIX=1 APK MUST NOT contain assets/bin/Data/Managed/WemobaLanRuntime.dll!")
if "assets/bin/Data/Managed/WemobaHotfixBoot.dll" not in names:
    raise SystemExit("[GATE 3 FAILED] DEV_HOTFIX=1 APK missing assets/bin/Data/Managed/WemobaHotfixBoot.dll!")
print("  [GATE 3] DEV_HOTFIX=1 Managed layout verified: WemobaLanRuntime.dll ABSENT, WemobaHotfixBoot.dll PRESENT.")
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

"${PYTHON_BIN}" "${SCRIPT_DIR}/patcher/patch_manifest.py" --verify \
  "${WORK_DIR}/apk_verify/AndroidManifest.xml"

# Verify resources.arsc is ZIP_STORED (compress_type == 0) and 4-byte payload aligned
"${PYTHON_BIN}" - "${SIGNED_APK}" << 'PY'
import struct, sys, zipfile
apk_path = sys.argv[1]
with zipfile.ZipFile(apk_path, "r") as zf:
    info = zf.getinfo("resources.arsc")
    if info.compress_type != zipfile.ZIP_STORED:
        raise SystemExit(f"[GATE 3 FAILED] resources.arsc compress_type={info.compress_type}, expected 0 (ZIP_STORED)")
with open(apk_path, "rb") as f:
    f.seek(info.header_offset)
    hdr = f.read(30)
    sig, _, _, _, _, _, _, _, _, fname_len, extra_len = struct.unpack("<IHHHHHIIIHH", hdr)
    if sig != 0x04034B50:
        raise SystemExit(f"[GATE 3 FAILED] Bad local file header signature for resources.arsc: {hex(sig)}")
    data_off = info.header_offset + 30 + fname_len + extra_len
    if data_off % 4 != 0:
        raise SystemExit(f"[GATE 3 FAILED] resources.arsc payload offset {data_off} is NOT 4-byte aligned (mod 4 = {data_off % 4})")
    print(f"  [GATE 3] resources.arsc: ZIP_STORED, data_offset={data_off} (4-byte aligned OK), extra_len={extra_len}")
PY

# Verify APK Signature Scheme v2 block magic ("APK Sig Block 42") in signed APK
"${PYTHON_BIN}" - "${SIGNED_APK}" << 'PY'
import os, sys
sz = os.path.getsize(sys.argv[1])
window = min(sz, 8 * 1024 * 1024)
with open(sys.argv[1], "rb") as f:
    f.seek(sz - window)
    tail = f.read(window)
if b"APK Sig Block 42" not in tail:
    raise SystemExit("[GATE 3 FAILED] APK Signature Scheme v2 block missing in signed APK!")
PY

MONO_PATH="${CECIL_DIR}" "${MONO_BIN}" "${WORK_DIR}/staging/WemobaPatcher.exe" \
  --dump-mresource \
  "${WORK_DIR}/apk_verify/assets/bin/Data/Managed/Assembly-CSharp.dll" \
  "qmcs.hd.HDScenes.unity3d" \
  "${WORK_DIR}/apk_verify/embedded_qmcs.hd.HDScenes.unity3d"

if [[ "${DEV_HOTFIX}" == "1" ]]; then
  MONO_PATH="${CECIL_DIR}" "${MONO_BIN}" "${WORK_DIR}/staging/WemobaPatcher.exe" \
    --dump-mresource \
    "${WORK_DIR}/apk_verify/assets/bin/Data/Managed/Assembly-CSharp.dll" \
    "WemobaLanRuntime.fallback.dll" \
    "${WORK_DIR}/apk_verify/embedded_WemobaLanRuntime.fallback.dll"

  EXPECTED_RT_SHA="$(shasum -a 256 "${WORK_DIR}/staging/WemobaLanRuntime.dll" | awk '{print $1}')"
  EMBEDDED_RT_SHA="$(shasum -a 256 "${WORK_DIR}/apk_verify/embedded_WemobaLanRuntime.fallback.dll" | awk '{print $1}')"
  if [[ "${EMBEDDED_RT_SHA}" != "${EXPECTED_RT_SHA}" ]]; then
    echo "[GATE 3 FAILED] Embedded WemobaLanRuntime.fallback.dll SHA-256 (${EMBEDDED_RT_SHA}) != built WemobaLanRuntime.dll (${EXPECTED_RT_SHA})!" >&2
    exit 1
  fi

  MONO_PATH="${CECIL_DIR}" "${MONO_BIN}" "${WORK_DIR}/staging/WemobaPatcher.exe" \
    --verify-hotfix-abi \
    "${WORK_DIR}/apk_verify/embedded_WemobaLanRuntime.fallback.dll" \
    "${ABI_SYMBOLS_OUT}"

  PATCHER_ABI_VAL="$(tr -d '\r\n ' < "${ABI_TXT_OUT}")"
  if [[ ! "${PATCHER_ABI_VAL}" =~ ^[0-9a-f]{16}$ ]]; then
    echo "[GATE 3 FAILED] Invalid PATCHER_ABI in ${ABI_TXT_OUT}: '${PATCHER_ABI_VAL}'" >&2
    exit 1
  fi
  echo "  [GATE 3] Embedded WemobaLanRuntime.fallback.dll verified (SHA-256=${EMBEDDED_RT_SHA}, PATCHER_ABI=${PATCHER_ABI_VAL})."
fi

APK_HD_BYTES="$(wc -c < "${WORK_DIR}/apk_verify/assets/Res/HDScenes.unity3d" | tr -d ' ')"
EMBEDDED_HD_BYTES="$(wc -c < "${WORK_DIR}/apk_verify/embedded_qmcs.hd.HDScenes.unity3d" | tr -d ' ')"
APK_HD_SHA="$(shasum -a 256 "${WORK_DIR}/apk_verify/assets/Res/HDScenes.unity3d" | awk '{print $1}')"
EMBEDDED_HD_SHA="$(shasum -a 256 "${WORK_DIR}/apk_verify/embedded_qmcs.hd.HDScenes.unity3d" | awk '{print $1}')"
APK_SA4_S0_MD5="$(md5 -q "${WORK_DIR}/apk_verify/assets/bin/Data/sharedassets4.assets.split0")"
APK_SA4_S1_MD5="$(md5 -q "${WORK_DIR}/apk_verify/assets/bin/Data/sharedassets4.assets.split1")"

echo "  APK assets/Res/HDScenes.unity3d (${APK_HD_BYTES}B) SHA-256         = ${APK_HD_SHA}"
echo "  DLL .mresource qmcs.hd.HDScenes.unity3d (${EMBEDDED_HD_BYTES}B) SHA-256 = ${EMBEDDED_HD_SHA}"
echo "  APK sharedassets4.assets.split0 MD5                = ${APK_SA4_S0_MD5}"
echo "  APK sharedassets4.assets.split1 MD5                = ${APK_SA4_S1_MD5}"

if [[ "${APK_HD_BYTES}" != "${EXPECTED_HD_BYTES}" || "${APK_HD_SHA}" != "${EXPECTED_HD_SHA256}" ]]; then
  echo "[GATE 3 FAILED] APK assets/Res/HDScenes.unity3d (${APK_HD_BYTES}B, ${APK_HD_SHA}) != expected (${EXPECTED_HD_BYTES}B, ${EXPECTED_HD_SHA256})!" >&2
  exit 1
fi
if [[ "${EMBEDDED_HD_BYTES}" != "${EXPECTED_HD_BYTES}" || "${EMBEDDED_HD_SHA}" != "${EXPECTED_HD_SHA256}" ]]; then
  echo "[GATE 3 FAILED] Assembly-CSharp.dll .mresource 'qmcs.hd.HDScenes.unity3d' (${EMBEDDED_HD_BYTES}B, ${EMBEDDED_HD_SHA}) != expected (${EXPECTED_HD_BYTES}B, ${EXPECTED_HD_SHA256})!" >&2
  exit 1
fi
if [[ "${APK_SA4_S0_MD5}" != "${EXPECTED_V54_SA4_S0_MD5}" || "${APK_SA4_S1_MD5}" != "${EXPECTED_V54_SA4_S1_MD5}" ]]; then
  echo "[GATE 3 FAILED] sharedassets4.assets.split0/split1 MD5 (${APK_SA4_S0_MD5} / ${APK_SA4_S1_MD5}) != official V54 (${EXPECTED_V54_SA4_S0_MD5} / ${EXPECTED_V54_SA4_S1_MD5})!" >&2
  exit 1
fi
if [[ "${IOS_LOSSLESS_ASSETS}" == "1" && -n "${IOS_LOSSLESS_MANIFEST}" ]]; then
  "${PYTHON_BIN}" - "${SIGNED_APK}" "${IOS_LOSSLESS_MANIFEST}" << 'PY'
import hashlib, json, struct, sys, zipfile
apk_path, manifest_path = sys.argv[1], sys.argv[2]
m = json.loads(open(manifest_path, "r", encoding="utf-8").read())
with zipfile.ZipFile(apk_path, "r") as zf:
    for b in m["bundles"]:
        raw = zf.read(b["arcname"])
        sha = hashlib.sha256(raw).hexdigest()
        if sha != b["sha256"]:
            raise SystemExit(f"[GATE 3 FAILED] {b['arcname']} SHA-256 mismatch in signed APK!")
        if b.get("asset_kind") == "bindata_sf9":
            _, fsz, ver, _ = struct.unpack_from(">IIII", raw, 0)
            if ver != 9 or fsz != len(raw):
                raise SystemExit(f"[GATE 3 FAILED] {b['arcname']} bad SerializedFile v9 header: ver={ver}, fsz={fsz}, len={len(raw)}")
        else:
            # Assert explicit 8-byte LZMA uncompressed size != -1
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
    f"{m['texture_count']} textures, +{m['total_bundle_delta_bytes']/1024/1024:.2f} MB, all SHA-256 & headers OK."
)
PY
fi
echo "  [GATE 3 PASSED] Final v1+v2 signed APK verified HD_MAP_MODE=${HD_MAP_MODE} (${EXPECTED_HD_BYTES} bytes, ${EXPECTED_HD_SHA256}) in BOTH assets/Res & Assembly-CSharp .mresource, official V54 sharedassets4.split0/1 (dfebde13... / a821b8c2...), 0 OnGUI, 0 secret leak."
echo "=================================================================="
echo "BUILD SUCCEEDED (0 errors, 0 warnings, all 5 static gates green, HD_MAP_MODE=${HD_MAP_MODE}, DEV_HOTFIX=${DEV_HOTFIX})!"
if [[ "${DEV_HOTFIX}" == "1" ]]; then
  ls -lh "${SIGNED_APK}" "${ABI_TXT_OUT}" "${ABI_SYMBOLS_OUT}"
else
  ls -lh "${OUT_DIR}"/wemoba-lan-v1-*.apk
fi
echo "=================================================================="
