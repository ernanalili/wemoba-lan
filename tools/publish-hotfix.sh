#!/usr/bin/env bash
# ==============================================================================
# WeMOBA Mac 1 秒编译 + 过门禁 + 推送 ~266 KB 热更新补丁脚本 (publish-hotfix.sh)
#
# 用法：
#   SSH_KEY=~/.ssh/id_ed25519 HOTFIX_VERSION=v7.2-hf1 bash tools/publish-hotfix.sh [notes]
#
# 纯本机编译 + 门禁 + ABI 符号核验（不连腾讯云）：
#   DRY_RUN=1 HOTFIX_VERSION=v7.2-hf1 bash tools/publish-hotfix.sh [notes]
# ==============================================================================
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
WEMOBA_LAN_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"
WORKSPACE_ROOT="$(cd "${WEMOBA_LAN_DIR}/.." && pwd)"
CLIENT_PATCH_DIR="${WEMOBA_LAN_DIR}/client-patch"
OUT_DIR="${OUT_DIR:-${CLIENT_PATCH_DIR}/out/v20}"
CACHE_DIR="${OUT_DIR}/.hotfix-cache"

REMOTE_HOST="${REMOTE_HOST:-ubuntu@42.194.211.103}"
REMOTE_PORT="${REMOTE_PORT:-22}"
REMOTE_DIR="${REMOTE_DIR:-/home/ubuntu/wemoba-apk-builder}"
SSH_KEY="${SSH_KEY:-}"
DRY_RUN="${DRY_RUN:-0}"
OBFUSCATE_RUNTIME="${OBFUSCATE_RUNTIME:-1}"
case "${OBFUSCATE_RUNTIME}" in
  0|1) ;;
  *) echo "OBFUSCATE_RUNTIME must be 0 or 1" >&2; exit 1 ;;
esac
LOCAL_STAGE_OUT="${LOCAL_STAGE_OUT:-}"

HOTFIX_VERSION="${HOTFIX_VERSION:-}"
ABI_TXT_FILE="${ABI_TXT_FILE:-${OUT_DIR}/hotfix-abi.txt}"
ABI_SYMBOLS_FILE="${ABI_SYMBOLS_FILE:-${OUT_DIR}/hotfix-abi-symbols.txt}"

BASE_APK="${BASE_APK:-${WORKSPACE_ROOT}/game-adventure-v55-merged-a16.apk}"
MCS_BIN="${MCS_BIN:-/opt/homebrew/bin/mcs}"
MONO_BIN="${MONO_BIN:-/opt/homebrew/bin/mono}"
MONODIS_BIN="${MONODIS_BIN:-/opt/homebrew/bin/monodis}"
PYTHON_BIN="${PYTHON_BIN:-python3}"

usage() {
  cat >&2 << 'EOF'
Usage:
  SSH_KEY=/path/to/key HOTFIX_VERSION=v7.2-hf1 bash tools/publish-hotfix.sh [notes]

Local-only dry run (compiles DLL, runs Gates 1b/1c/2/3 & ABI check, generates hotfix-meta.json without SSH):
  DRY_RUN=1 HOTFIX_VERSION=v7.2-hf1 bash tools/publish-hotfix.sh [notes]
  HOTFIX_VERSION=v7.2-hf1 bash tools/publish-hotfix.sh --local-only [notes]

Environment variables:
  HOTFIX_VERSION   Required hotfix version tag (e.g. v7.2-hf1)
  SSH_KEY          Path to SSH private key file (space-safe; never hardcoded or printed)
  REMOTE_HOST      SSH user@host (default: ubuntu@42.194.211.103)
  REMOTE_PORT      SSH port (default: 22)
  REMOTE_DIR       Remote builder directory (default: /home/ubuntu/wemoba-apk-builder)
  DRY_RUN          Set to 1 to skip SSH/rsync upload after passing all local checks
  LOCAL_STAGE_OUT  Optional local directory to copy generated DLL + hotfix-meta.json into
EOF
}

if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
  usage
  exit 2
fi

if [[ "${1:-}" == "--local-only" ]]; then
  DRY_RUN="1"
  shift
fi

NOTES="${1:-}"
if [[ $# -gt 1 ]]; then
  echo "[ERROR] Too many positional arguments (wrap notes in quotes if it contains spaces)." >&2
  usage
  exit 2
fi

if [[ -z "${HOTFIX_VERSION}" ]]; then
  echo "[ERROR] HOTFIX_VERSION environment variable is required (e.g. HOTFIX_VERSION=v7.2-hf1)." >&2
  usage
  exit 2
fi
if [[ ! "${HOTFIX_VERSION}" =~ ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$ ]]; then
  echo "[ERROR] Invalid HOTFIX_VERSION='${HOTFIX_VERSION}': must match ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$" >&2
  exit 1
fi

CLIENT_HOTFIX_VERSION="$(sed -n 's/^[[:space:]]*public const string CLIENT_HOTFIX_VERSION = "\([^"]*\)";[[:space:]]*$/\1/p' "${CLIENT_PATCH_DIR}/runtime/WemobaLanSession.cs")"
if [[ "${HOTFIX_VERSION}" != "${CLIENT_HOTFIX_VERSION}" ]]; then
  echo "[ERROR] HOTFIX_VERSION=${HOTFIX_VERSION} differs from CLIENT_HOTFIX_VERSION=${CLIENT_HOTFIX_VERSION}. Update WemobaLanSession.cs before publishing." >&2
  exit 1
fi

if [[ ! -f "${ABI_TXT_FILE}" || ! -f "${ABI_SYMBOLS_FILE}" ]]; then
  echo "[ERROR] Base APK ABI snapshot missing: ${ABI_TXT_FILE} or ${ABI_SYMBOLS_FILE}" >&2
  echo "        Build the DEV_HOTFIX=1 base APK once first so hotfix-abi.txt matches installed devices." >&2
  exit 1
fi

PATCHER_ABI="$(tr -d '\r\n ' < "${ABI_TXT_FILE}")"
if [[ ! "${PATCHER_ABI}" =~ ^[0-9a-f]{16}$ ]]; then
  echo "[ERROR] Malformed PATCHER_ABI in ${ABI_TXT_FILE}: '${PATCHER_ABI}'" >&2
  exit 1
fi

sha256_file() {
  if command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "$1" | awk '{print $1}'
  else
    sha256sum "$1" | awk '{print $1}'
  fi
}

assert_zero_secrets_in_dir() {
  local dir="$1"
  local forbidden
  forbidden="$(find "${dir}" \( -name '*.pem' -o -name '*.key' -o -name '.env' -o -name '.env.*' -o -name '*.jks' -o -name '*.keystore' \) -print 2>/dev/null || true)"
  if [[ -n "${forbidden}" ]]; then
    echo "[SECURITY ABORT] Forbidden secret/key file detected in upload staging directory:" >&2
    echo "${forbidden}" >&2
    exit 1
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

LOCAL_TMP="$(mktemp -d "${TMPDIR:-/tmp}/wemoba_hotfix_pub.XXXXXX")"
SSH_CTL_SOCKET="/tmp/whf_$$.sock"
cleanup() {
  if [[ -S "${SSH_CTL_SOCKET}" ]]; then
    ssh -S "${SSH_CTL_SOCKET}" -O exit "${REMOTE_HOST}" >/dev/null 2>&1 || true
  fi
  rm -rf "${LOCAL_TMP}" "${SSH_CTL_SOCKET}"
}
trap cleanup EXIT

TOTAL_START="$(date +%s)"

echo "=================================================================="
echo "[Hotfix 1/5] Preparing cached Unity 2.0 references & compiling WemobaLanRuntime.dll"
echo "=================================================================="
[[ -f "${BASE_APK}" ]] || { echo "[ERROR] Base APK missing: ${BASE_APK}" >&2; exit 1; }

mkdir -p "${CACHE_DIR}" "${LOCAL_TMP}/monopath" "${LOCAL_TMP}/upload"

PATCHER_SHA="$(cat "${CLIENT_PATCH_DIR}"/patcher/*.cs | shasum -a 256)"
BASE_SIG="$(stat -f '%z:%m' "${BASE_APK}" 2>/dev/null || stat -c '%s:%Y' "${BASE_APK}")"
EXPECTED_CACHE_KEY="${BASE_SIG}|${PATCHER_SHA}"
ACTUAL_CACHE_KEY=""
if [[ -f "${CACHE_DIR}/cache.key" ]]; then
  ACTUAL_CACHE_KEY="$(cat "${CACHE_DIR}/cache.key" 2>/dev/null || true)"
fi

CACHED_MANAGED="${CACHE_DIR}/managed"
CACHED_PATCHER_EXE="${CACHE_DIR}/WemobaPatcher.exe"
CACHED_PUBLIC_DLL="${CACHE_DIR}/Assembly-CSharp-public.dll"

if [[ "${ACTUAL_CACHE_KEY}" == "${EXPECTED_CACHE_KEY}" && \
      -f "${CACHED_MANAGED}/mscorlib.dll" && \
      -f "${CACHED_PATCHER_EXE}" && \
      -f "${CACHED_PUBLIC_DLL}" ]]; then
  echo "  [CACHE HIT] Reusing Assembly-CSharp-public.dll & WemobaPatcher.exe from ${CACHE_DIR}"
else
  echo "  [CACHE REFRESH] Extracting Managed DLLs & preparing Assembly-CSharp-public.dll..."
  rm -rf "${CACHE_DIR}/extract_tmp" "${CACHED_MANAGED}"
  mkdir -p "${CACHE_DIR}/extract_tmp"
  unzip -q "${BASE_APK}" "assets/bin/Data/Managed/*.dll" -d "${CACHE_DIR}/extract_tmp"
  mv "${CACHE_DIR}/extract_tmp/assets/bin/Data/Managed" "${CACHED_MANAGED}"
  rm -rf "${CACHE_DIR}/extract_tmp"

  "${MCS_BIN}" -warnaserror \
    -r:"${CECIL_GAC}" \
    -out:"${CACHED_PATCHER_EXE}" \
    "${CLIENT_PATCH_DIR}"/patcher/*.cs

  MONO_PATH="${CECIL_DIR}" "${MONO_BIN}" "${CACHED_PATCHER_EXE}" \
    --prepare "${CACHED_MANAGED}" "${CACHED_PUBLIC_DLL}"

  printf '%s' "${EXPECTED_CACHE_KEY}" > "${CACHE_DIR}/cache.key"
fi

BUILT_RT_DLL="${LOCAL_TMP}/WemobaLanRuntime.dll"
"${PYTHON_BIN}" -c 'import sys; sys.stdout.buffer.write(b"WMWM_SLOT_V1____" + bytes(112))' > "${LOCAL_TMP}/wm_slot.bin"
"${MCS_BIN}" \
  -nostdlib -sdk:2 -target:library -optimize+ -warnaserror \
  -r:"${CACHED_MANAGED}/mscorlib.dll" \
  -r:"${CACHED_MANAGED}/System.dll" \
  -r:"${CACHED_MANAGED}/UnityEngine.dll" \
  -r:"${CACHED_MANAGED}/Assembly-CSharp-firstpass.dll" \
  -r:"${CACHED_PUBLIC_DLL}" \
  -out:"${BUILT_RT_DLL}" \
  -resource:"${LOCAL_TMP}/wm_slot.bin",wm.slot \
  -resource:"${CLIENT_PATCH_DIR}/data/route-b/bigmap.wmap",bigmap.wmap \
  -resource:"${CLIENT_PATCH_DIR}/data/route-b/classicmap.wmap",classicmap.wmap \
  -resource:"${CLIENT_PATCH_DIR}/data/route-b/map1.wmap",map1.wmap \
  -resource:"${CLIENT_PATCH_DIR}/data/route-b/moba4.wmap",moba4.wmap \
  -resource:"${CLIENT_PATCH_DIR}/data/route-b/touch.bin",touch.bin \
  "${CLIENT_PATCH_DIR}"/runtime/*.cs

if [[ "${OBFUSCATE_RUNTIME}" == "1" ]]; then
  MONO_PATH="${CECIL_DIR}" "${MONO_BIN}" "${CACHED_PATCHER_EXE}" --obfuscate-runtime \
    "${BUILT_RT_DLL}" "${CACHED_MANAGED}" "${CACHED_PUBLIC_DLL}"
fi
"${PYTHON_BIN}" - "${BUILT_RT_DLL}" <<'PY_SLOT'
import sys
if open(sys.argv[1], "rb").read().count(b"WMWM_SLOT_V1____" + bytes(112)) != 1:
    raise SystemExit("Expected exactly one 128-byte watermark slot")
PY_SLOT
RT_BYTES="$(wc -c < "${BUILT_RT_DLL}" | tr -d ' ')"
RT_SHA256="$(sha256_file "${BUILT_RT_DLL}")"
echo "  Compiled WemobaLanRuntime.dll : ${RT_BYTES} bytes (SHA-256: ${RT_SHA256})"

echo "=================================================================="
echo "[Hotfix 2/5] Running Static Gates 1b / 1c / 2 / 3 (0 APK repack)"
echo "=================================================================="
for dll in "${CACHED_MANAGED}"/*.dll; do
  bname="$(basename "${dll}")"
  if [[ "${bname}" != "mscorlib.dll" ]]; then
    ln -sf "${dll}" "${LOCAL_TMP}/monopath/${bname}"
  fi
done
cp "${BUILT_RT_DLL}" "${LOCAL_TMP}/monopath/WemobaLanRuntime.dll"

# Gate 1b: Unity 2.0 AssemblyRef check
RUNTIME_AREF="$(MONO_PATH="${LOCAL_TMP}/monopath" "${MONODIS_BIN}" --assemblyref "${LOCAL_TMP}/monopath/WemobaLanRuntime.dll")"
if echo "${RUNTIME_AREF}" | grep -q "Version=4\."; then
  echo "[GATE 1b FAILED] WemobaLanRuntime.dll references .NET 4.x assembly!" >&2
  exit 1
fi
if echo "${RUNTIME_AREF}" | grep -qi "System\.Core"; then
  echo "[GATE 1b FAILED] WemobaLanRuntime.dll references System.Core!" >&2
  exit 1
fi

# Gate 1c: Zero generic MethodSpec check
if MONO_PATH="${LOCAL_TMP}/monopath" "${MONODIS_BIN}" --methodspec "${LOCAL_TMP}/monopath/WemobaLanRuntime.dll" | grep -Eq "^[0-9]+:"; then
  echo "[GATE 1c FAILED] Generic MethodSpec detected in WemobaLanRuntime.dll!" >&2
  MONO_PATH="${LOCAL_TMP}/monopath" "${MONODIS_BIN}" --methodspec "${LOCAL_TMP}/monopath/WemobaLanRuntime.dll" >&2
  exit 1
fi

# Gate 2: Full monodis CIL disassembly check
MONO_PATH="${LOCAL_TMP}/monopath" "${MONODIS_BIN}" "${LOCAL_TMP}/monopath/WemobaLanRuntime.dll" \
  > "${LOCAL_TMP}/runtime.il" 2> "${LOCAL_TMP}/runtime.err"
if [[ -s "${LOCAL_TMP}/runtime.err" ]]; then
  echo "[GATE 2 FAILED] monodis stderr non-empty on WemobaLanRuntime.dll:" >&2
  cat "${LOCAL_TMP}/runtime.err" >&2
  exit 1
fi
if grep -q "BROKEN" "${LOCAL_TMP}/runtime.il"; then
  echo "[GATE 2 FAILED] BROKEN token found in WemobaLanRuntime.il!" >&2
  exit 1
fi
RUNTIME_LINES="$(wc -l < "${LOCAL_TMP}/runtime.il" | tr -d ' ')"

# Gate 3: Source OnGUI & secret leak scan
SCAN_DIRS=("${CLIENT_PATCH_DIR}/runtime/")
if [[ -d "${CLIENT_PATCH_DIR}/hotfix" ]]; then
  SCAN_DIRS+=("${CLIENT_PATCH_DIR}/hotfix/")
fi
if grep -rn "OnGUI(" "${SCAN_DIRS[@]}" >/dev/null 2>&1; then
  echo "[GATE 3 FAILED] Forbidden OnGUI( found in C# sources!" >&2
  grep -rn "OnGUI(" "${SCAN_DIRS[@]}" >&2
  exit 1
fi
FORBIDDEN_SECRET="chuxia""0621"
if grep -rn "${FORBIDDEN_SECRET}" "${SCAN_DIRS[@]}" "${CLIENT_PATCH_DIR}/patcher/" >/dev/null 2>&1; then
  echo "[GATE 3 FAILED] Forbidden plaintext secret found in client-patch!" >&2
  exit 1
fi
echo "  [GATES 1b/1c/2/3 PASSED] 0 .NET 4.x/System.Core, 0 MethodSpec, ${RUNTIME_LINES} IL lines clean, 0 OnGUI, 0 secret leak."

echo "=================================================================="
echo "[Hotfix 3/5] Verifying base-APK ABI hook compatibility (PATCHER_ABI=${PATCHER_ABI})"
echo "=================================================================="
SYMBOLS_COMPUTED_ABI="$("${PYTHON_BIN}" - "${ABI_SYMBOLS_FILE}" << 'PY'
import hashlib, sys
with open(sys.argv[1], "r", encoding="utf-8") as f:
    syms = [l.strip() for l in f if l.strip() and not l.strip().startswith("#")]
payload = ("\n".join(syms) + "\n").encode("utf-8")
print(hashlib.sha256(payload).hexdigest()[:16])
PY
)"
if [[ "${SYMBOLS_COMPUTED_ABI}" != "${PATCHER_ABI}" ]]; then
  echo "[ABI ABORT] ${ABI_TXT_FILE} (${PATCHER_ABI}) does not match ${ABI_SYMBOLS_FILE} hash (${SYMBOLS_COMPUTED_ABI})!" >&2
  exit 1
fi

MONO_PATH="${CECIL_DIR}" "${MONO_BIN}" "${CACHED_PATCHER_EXE}" \
  --verify-hotfix-abi \
  "${BUILT_RT_DLL}" \
  "${ABI_SYMBOLS_FILE}"

echo "=================================================================="
echo "[Hotfix 4/5] Generating WemobaLanRuntime-${HOTFIX_VERSION}.dll & hotfix-meta.json"
echo "=================================================================="
DLL_FILENAME="WemobaLanRuntime-${HOTFIX_VERSION}.dll"
UPLOAD_DLL="${LOCAL_TMP}/upload/${DLL_FILENAME}"
UPLOAD_META="${LOCAL_TMP}/upload/hotfix-meta.json"

cp "${BUILT_RT_DLL}" "${UPLOAD_DLL}"
UPDATED_AT="$(date -u '+%Y-%m-%dT%H:%M:%SZ')"

"${PYTHON_BIN}" - "${UPLOAD_META}" "${HOTFIX_VERSION}" "${PATCHER_ABI}" "${DLL_FILENAME}" "${RT_SHA256}" "${RT_BYTES}" "${NOTES}" "${UPDATED_AT}" << 'PY'
import json, sys
out_path, ver, abi, dll_fn, sha, byte_str, notes, updated_at = sys.argv[1:9]
meta = {
    "version": ver,
    "patcher_abi": abi,
    "dll_filename": dll_fn,
    "sha256": sha,
    "bytes": int(byte_str),
    "notes": notes,
    "updated_at": updated_at,
}
with open(out_path, "w", encoding="utf-8") as f:
    json.dump(meta, f, ensure_ascii=False, indent=2)
    f.write("\n")
PY

assert_zero_secrets_in_dir "${LOCAL_TMP}/upload"

if [[ -n "${LOCAL_STAGE_OUT}" ]]; then
  mkdir -p "${LOCAL_STAGE_OUT}"
  cp "${UPLOAD_DLL}" "${LOCAL_STAGE_OUT}/${DLL_FILENAME}"
  cp "${UPLOAD_META}" "${LOCAL_STAGE_OUT}/hotfix-meta.json"
  echo "  Staged local copies to: ${LOCAL_STAGE_OUT}"
fi

cat "${UPLOAD_META}"

if [[ "${DRY_RUN}" == "1" ]]; then
  ELAPSED="$(( $(date +%s) - TOTAL_START ))"
  echo "=================================================================="
  echo "[HOTFIX DRY_RUN SUCCEEDED in ${ELAPSED}s — SSH upload skipped]"
  echo "  Version      : ${HOTFIX_VERSION}"
  echo "  PATCHER_ABI  : ${PATCHER_ABI}"
  echo "  DLL Payload  : ${DLL_FILENAME} (${RT_BYTES} bytes, SHA-256=${RT_SHA256})"
  echo "=================================================================="
  exit 0
fi

echo "=================================================================="
echo "[Hotfix 5/5] Atomic rsync upload to ${REMOTE_HOST}:${REMOTE_DIR}/dist/"
echo "=================================================================="
SSH_OPTS=(
  -p "${REMOTE_PORT}"
  -o "ControlMaster=auto"
  -o "ControlPersist=60s"
  -o "ControlPath=${SSH_CTL_SOCKET}"
  -o "ServerAliveInterval=15"
  -o "ServerAliveCountMax=4"
)
if [[ -n "${SSH_KEY}" ]]; then
  if [[ ! -f "${SSH_KEY}" ]]; then
    echo "[ERROR] SSH_KEY file does not exist: ${SSH_KEY}" >&2
    exit 1
  fi
  SSH_KEY_REF="${SSH_KEY}"
  if [[ "${SSH_KEY}" == *[[:space:]]* ]]; then
    SSH_KEY_REF="${LOCAL_TMP}/ssh_identity_link"
    ln -s "${SSH_KEY}" "${SSH_KEY_REF}"
  fi
  SSH_OPTS+=(-i "${SSH_KEY_REF}" -o "IdentitiesOnly=yes")
fi

build_rsync_rsh() {
  local cmd="ssh"
  local arg
  for arg in "${SSH_OPTS[@]}"; do
    cmd+=" $(printf '%q' "${arg}")"
  done
  printf '%s' "${cmd}"
}
RSYNC_RSH="$(build_rsync_rsh)"

run_ssh() {
  ssh "${SSH_OPTS[@]}" "${REMOTE_HOST}" "$@"
}

run_rsync() {
  rsync -az --partial \
    --exclude='*.pem' \
    --exclude='*.key' \
    --exclude='.env' \
    --exclude='.env.*' \
    --exclude='*.jks' \
    --exclude='*.keystore' \
    -e "${RSYNC_RSH}" \
    "$@"
}

run_ssh "mkdir -p '${REMOTE_DIR}/dist' && chmod 755 '${REMOTE_DIR}/dist'"

# Step 5a: Upload DLL payload FIRST and verify remote SHA-256 before exposing hotfix-meta.json
run_rsync "${UPLOAD_DLL}" "${REMOTE_HOST}:${REMOTE_DIR}/dist/${DLL_FILENAME}"
REMOTE_DLL_SHA="$(run_ssh "sha256sum '${REMOTE_DIR}/dist/${DLL_FILENAME}' | awk '{print \$1}'" | tr -d '\r\n ')"
if [[ "${REMOTE_DLL_SHA}" != "${RT_SHA256}" ]]; then
  echo "[UPLOAD ABORT] Remote DLL SHA-256 mismatch: got '${REMOTE_DLL_SHA}', expected '${RT_SHA256}'" >&2
  exit 1
fi

# Step 5b: Upload hotfix-meta.json to hidden temp file & atomically rename into place, then retain latest 5 hotfix DLLs
run_rsync "${UPLOAD_META}" "${REMOTE_HOST}:${REMOTE_DIR}/dist/.hotfix-meta.json.tmp"
run_ssh "chmod 644 '${REMOTE_DIR}/dist/${DLL_FILENAME}' '${REMOTE_DIR}/dist/.hotfix-meta.json.tmp' && \
  mv -f '${REMOTE_DIR}/dist/.hotfix-meta.json.tmp' '${REMOTE_DIR}/dist/hotfix-meta.json' && \
  cd '${REMOTE_DIR}/dist' && \
  ls -1t WemobaLanRuntime-*.dll 2>/dev/null | awk 'NR>5' | xargs -r rm -f --"

TOTAL_ELAPSED="$(( $(date +%s) - TOTAL_START ))"
echo "=================================================================="
echo "[HOTFIX PUBLISHED in ${TOTAL_ELAPSED}s]"
echo "  Version      : ${HOTFIX_VERSION}"
echo "  PATCHER_ABI  : ${PATCHER_ABI}"
echo "  DLL Payload  : ${DLL_FILENAME} (${RT_BYTES} bytes)"
echo "  DLL SHA-256  : ${RT_SHA256}"
echo "  Remote Dist  : ${REMOTE_HOST}:${REMOTE_DIR}/dist/hotfix-meta.json"
echo "=================================================================="
