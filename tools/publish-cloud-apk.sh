#!/usr/bin/env bash
# ==============================================================================
# WeMOBA Mac 一键云端原地合包发布脚本 (publish-cloud-apk.sh)
#
# 模式 1：一次性初始化云端常驻底盘与打包脚本（严禁并自动拦截任何 *.pem/*.key/.env 上传）
#   SSH_KEY=/path/to/ssh_key bash wemoba-lan/tools/publish-cloud-apk.sh --init-chassis
#
# 模式 2：日常增量发布（自动比对云端 latest/Assembly-CSharp.dll.sha256）
#   - 若 Assembly-CSharp.dll 未变：仅上传 ~256 KB 的 WemobaLanRuntime.dll，全链路 ~15 秒出直链
#   - 若 Assembly-CSharp.dll 变化：自动 zstd -3 压缩上传并刷新云端缓存
#   SSH_KEY=/path/to/ssh_key bash wemoba-lan/tools/publish-cloud-apk.sh <tag> <apk_path_or_dll_dir>
# ==============================================================================
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
WEMOBA_LAN_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"
WORKSPACE_ROOT="$(cd "${WEMOBA_LAN_DIR}/.." && pwd)"
PATCHER_DIR="${WEMOBA_LAN_DIR}/client-patch/patcher"

REMOTE_HOST="${REMOTE_HOST:-ubuntu@42.194.211.103}"
REMOTE_PORT="${REMOTE_PORT:-22}"
REMOTE_DIR="${REMOTE_DIR:-/home/ubuntu/wemoba-apk-builder}"
PUBLIC_HOST="${PUBLIC_HOST:-${REMOTE_HOST#*@}}"
PUBLIC_PORT="${PUBLIC_PORT:-80}"
SSH_KEY="${SSH_KEY:-}"
PYTHON_BIN="${PYTHON_BIN:-python3}"

BASE_APK="${BASE_APK:-${WORKSPACE_ROOT}/game-adventure-v55-merged-a16.apk}"
V54_APK="${V54_APK:-${WORKSPACE_ROOT}/game-adventure-v54-android15.apk}"
OFFICIAL_HDSCENES="${OFFICIAL_HDSCENES:-${WORKSPACE_ROOT}/qmcs.hd.HDScenes.unity3d}"

EXPECTED_HD_BYTES="${EXPECTED_HD_BYTES:-54153897}"
EXPECTED_HD_SHA256="${EXPECTED_HD_SHA256:-afc8dab5df4a6319cb3c6556f773cc57a7001ffb0e2820142098fe04de956435}"
EXPECTED_V54_SA4_S0_MD5="${EXPECTED_V54_SA4_S0_MD5:-dfebde13a2e7b0d5069a315393bb0527}"
EXPECTED_V54_SA4_S1_MD5="${EXPECTED_V54_SA4_S1_MD5:-a821b8c25a5122fca595f2f22d009763}"

usage() {
  cat >&2 << 'EOF'
Usage:
  1) Initialize resident chassis & zero-secret packaging scripts on Tencent Cloud:
       SSH_KEY=/path/to/key bash tools/publish-cloud-apk.sh --init-chassis

  2) Incremental DLL upload + 15s cloud in-place repack & HTTP Range direct link:
       SSH_KEY=/path/to/key bash tools/publish-cloud-apk.sh <tag> <apk_path_or_dll_dir>

Examples:
  SSH_KEY=~/.ssh/id_ed25519 bash wemoba-lan/tools/publish-cloud-apk.sh v7.2 wemoba-lan/client-patch/out/wemoba-lan-v1-signed.apk
  SSH_KEY=~/.ssh/id_ed25519 bash wemoba-lan/tools/publish-cloud-apk.sh v7.2-hotfix /tmp/staging_dlls

Environment variables:
  SSH_KEY        Path to SSH private key file (passed via ssh -i; never hardcoded or printed)
  REMOTE_HOST    SSH user@host (default: ubuntu@42.194.211.103)
  REMOTE_PORT    SSH port (default: 22)
  REMOTE_DIR     Remote builder directory (default: /home/ubuntu/wemoba-apk-builder)
  PUBLIC_HOST    Public download IP/domain (default: host part of REMOTE_HOST)
  PUBLIC_PORT    Public HTTP port (default: 80)
EOF
}

if [[ $# -lt 1 || "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
  usage
  exit 2
fi

sha256_file() {
  if command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "$1" | awk '{print $1}'
  else
    sha256sum "$1" | awk '{print $1}'
  fi
}

md5_file() {
  if command -v md5 >/dev/null 2>&1; then
    md5 -q "$1"
  else
    md5sum "$1" | awk '{print $1}'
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

LOCAL_TMP="$(mktemp -d "${TMPDIR:-/tmp}/wemoba_cloud_pub.XXXXXX")"
SSH_CTL_SOCKET="${LOCAL_TMP}/ssh_mux.sock"
cleanup() {
  if [[ -S "${SSH_CTL_SOCKET}" ]]; then
    ssh -S "${SSH_CTL_SOCKET}" -O exit "${REMOTE_HOST}" >/dev/null 2>&1 || true
  fi
  rm -rf "${LOCAL_TMP}"
}
trap cleanup EXIT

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

# Quote SSH command safely for rsync -e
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

# ==============================================================================
# Mode 1: --init-chassis
# ==============================================================================
if [[ "$1" == "--init-chassis" ]]; then
  if [[ $# -ne 1 ]]; then
    echo "[ERROR] --init-chassis takes no extra positional arguments" >&2
    exit 2
  fi
  INIT_START="$(date +%s)"
  echo "=================================================================="
  echo "[Init 1/3] Validating local read-only chassis & staging patched defaults"
  echo "=================================================================="
  for req in \
    "${BASE_APK}" \
    "${V54_APK}" \
    "${OFFICIAL_HDSCENES}" \
    "${PATCHER_DIR}/repack_apk.py" \
    "${PATCHER_DIR}/sign_apk.py" \
    "${PATCHER_DIR}/patch_manifest.py" \
    "${PATCHER_DIR}/patch_maindata.py" \
    "${SCRIPT_DIR}/cloud-repack-remote.sh" \
    "${SCRIPT_DIR}/cloud-apk-server.py" \
    "${SCRIPT_DIR}/wemoba-apk-dl.service"; do
    if [[ ! -f "${req}" ]]; then
      echo "[ERROR] Required local file missing: ${req}" >&2
      exit 1
    fi
  done

  HD_BYTES="$(wc -c < "${OFFICIAL_HDSCENES}" | tr -d ' ')"
  HD_SHA="$(sha256_file "${OFFICIAL_HDSCENES}")"
  if [[ "${HD_BYTES}" != "${EXPECTED_HD_BYTES}" || "${HD_SHA}" != "${EXPECTED_HD_SHA256}" ]]; then
    echo "[ERROR] HDScenes mismatch: got (${HD_BYTES}B, ${HD_SHA}), expected (${EXPECTED_HD_BYTES}B, ${EXPECTED_HD_SHA256})" >&2
    exit 1
  fi

  STAGE_CHASSIS="${LOCAL_TMP}/chassis"
  STAGE_TOOLS="${LOCAL_TMP}/tools"
  RAW_EXTRACT="${LOCAL_TMP}/raw"
  mkdir -p "${STAGE_CHASSIS}" "${STAGE_TOOLS}" "${RAW_EXTRACT}"

  unzip -q "${V54_APK}" \
    "assets/bin/Data/sharedassets4.assets.split0" \
    "assets/bin/Data/sharedassets4.assets.split1" \
    -d "${RAW_EXTRACT}/v54"
  cp "${RAW_EXTRACT}/v54/assets/bin/Data/sharedassets4.assets.split0" "${STAGE_CHASSIS}/sharedassets4.assets.split0"
  cp "${RAW_EXTRACT}/v54/assets/bin/Data/sharedassets4.assets.split1" "${STAGE_CHASSIS}/sharedassets4.assets.split1"

  S0_MD5="$(md5_file "${STAGE_CHASSIS}/sharedassets4.assets.split0")"
  S1_MD5="$(md5_file "${STAGE_CHASSIS}/sharedassets4.assets.split1")"
  if [[ "${S0_MD5}" != "${EXPECTED_V54_SA4_S0_MD5}" || "${S1_MD5}" != "${EXPECTED_V54_SA4_S1_MD5}" ]]; then
    echo "[ERROR] V54 sharedassets4.split0/1 MD5 mismatch: got ${S0_MD5} / ${S1_MD5}" >&2
    exit 1
  fi

  unzip -q "${BASE_APK}" \
    "AndroidManifest.xml" \
    "assets/bin/Data/mainData" \
    -d "${RAW_EXTRACT}/base"

  "${PYTHON_BIN}" "${PATCHER_DIR}/patch_manifest.py" \
    "${RAW_EXTRACT}/base/AndroidManifest.xml" \
    "${STAGE_CHASSIS}/AndroidManifest.xml"
  "${PYTHON_BIN}" "${PATCHER_DIR}/patch_manifest.py" --verify \
    "${STAGE_CHASSIS}/AndroidManifest.xml"

  "${PYTHON_BIN}" "${PATCHER_DIR}/patch_maindata.py" \
    "${RAW_EXTRACT}/base/assets/bin/Data/mainData" \
    "${STAGE_CHASSIS}/mainData"

  sha256_file "${STAGE_CHASSIS}/AndroidManifest.xml" > "${STAGE_CHASSIS}/AndroidManifest.xml.sha256"
  sha256_file "${STAGE_CHASSIS}/mainData" > "${STAGE_CHASSIS}/mainData.sha256"

  # Whitelist copy ONLY the 4 Python packagers (explicitly excluding *.pem) + 3 cloud runtime scripts
  for py_tool in repack_apk.py sign_apk.py patch_manifest.py patch_maindata.py; do
    cp "${PATCHER_DIR}/${py_tool}" "${STAGE_TOOLS}/${py_tool}"
  done
  for cloud_tool in cloud-repack-remote.sh cloud-apk-server.py wemoba-apk-dl.service; do
    cp "${SCRIPT_DIR}/${cloud_tool}" "${STAGE_TOOLS}/${cloud_tool}"
  done
  chmod 755 "${STAGE_TOOLS}/"*.py "${STAGE_TOOLS}/"*.sh

  assert_zero_secrets_in_dir "${STAGE_CHASSIS}"
  assert_zero_secrets_in_dir "${STAGE_TOOLS}"

  echo "=================================================================="
  echo "[Init 2/3] Creating remote workspace on ${REMOTE_HOST}:${REMOTE_DIR}"
  echo "=================================================================="
  run_ssh "mkdir -p '${REMOTE_DIR}/chassis' '${REMOTE_DIR}/tools' '${REMOTE_DIR}/keys' '${REMOTE_DIR}/incoming' '${REMOTE_DIR}/latest' '${REMOTE_DIR}/dist' && chmod 700 '${REMOTE_DIR}/keys' && chmod 755 '${REMOTE_DIR}/dist'"

  echo "=================================================================="
  echo "[Init 3/3] Syncing resident chassis (~816 MB once) & zero-secret packager scripts"
  echo "=================================================================="
  rsync -av --partial --progress \
    --exclude='*.pem' --exclude='*.key' --exclude='.env*' \
    -e "${RSYNC_RSH}" \
    "${BASE_APK}" \
    "${OFFICIAL_HDSCENES}" \
    "${STAGE_CHASSIS}/" \
    "${REMOTE_HOST}:${REMOTE_DIR}/chassis/"

  run_rsync "${STAGE_TOOLS}/" "${REMOTE_HOST}:${REMOTE_DIR}/tools/"

  run_ssh "chmod 755 '${REMOTE_DIR}/tools/'*.py '${REMOTE_DIR}/tools/'*.sh && \
    if [ ! -s '${REMOTE_DIR}/dl_token.txt' ]; then python3 -c 'import secrets; print(secrets.token_urlsafe(18))' > '${REMOTE_DIR}/dl_token.txt' && chmod 600 '${REMOTE_DIR}/dl_token.txt'; fi && \
    echo -n '  Remote Python  : ' && python3 --version && \
    echo -n '  Remote OpenSSL : ' && openssl version && \
    echo -n '  Remote zstd    : ' && (zstd --version || echo 'NOT INSTALLED (optional: sudo apt-get update && sudo apt-get install -y zstd)')"

  INIT_ELAPSED="$(( $(date +%s) - INIT_START ))"
  echo "=================================================================="
  echo "[CHASSIS INIT COMPLETED in ${INIT_ELAPSED}s]"
  echo "  Remote Builder : ${REMOTE_HOST}:${REMOTE_DIR}"
  echo "  To enable port 80 HTTP Range download service once on Tencent Cloud:"
  echo "    sudo cp ${REMOTE_DIR}/tools/wemoba-apk-dl.service /etc/systemd/system/"
  echo "    sudo systemctl daemon-reload && sudo systemctl enable --now wemoba-apk-dl.service"
  echo "=================================================================="
  exit 0
fi

# ==============================================================================
# Mode 2: Incremental publish <tag> <apk_path_or_dll_dir>
# ==============================================================================
if [[ $# -ne 2 ]]; then
  usage
  exit 2
fi

TAG="$1"
INPUT_SRC="$2"

if [[ ! "${TAG}" =~ ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$ ]]; then
  echo "[ERROR] Invalid tag '${TAG}': must match ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$" >&2
  exit 1
fi

TOTAL_START="$(date +%s)"
EXTRACT_DIR="${LOCAL_TMP}/extracted"
UPLOAD_DIR="${LOCAL_TMP}/upload"
mkdir -p "${EXTRACT_DIR}" "${UPLOAD_DIR}"

echo "=================================================================="
echo "[Publish 1/4] Preparing local build artifacts for tag='${TAG}'"
echo "=================================================================="
LOCAL_RT_DLL=""
LOCAL_AC_DLL=""
LOCAL_MANIFEST=""
LOCAL_MAINDATA=""

if [[ -f "${INPUT_SRC}" ]]; then
  echo "  Extracting DLLs & metadata from local APK: ${INPUT_SRC}"
  unzip -q "${INPUT_SRC}" \
    "assets/bin/Data/Managed/WemobaLanRuntime.dll" \
    "assets/bin/Data/Managed/Assembly-CSharp.dll" \
    "AndroidManifest.xml" \
    "assets/bin/Data/mainData" \
    -d "${EXTRACT_DIR}"
  LOCAL_RT_DLL="${EXTRACT_DIR}/assets/bin/Data/Managed/WemobaLanRuntime.dll"
  LOCAL_AC_DLL="${EXTRACT_DIR}/assets/bin/Data/Managed/Assembly-CSharp.dll"
  LOCAL_MANIFEST="${EXTRACT_DIR}/AndroidManifest.xml"
  LOCAL_MAINDATA="${EXTRACT_DIR}/assets/bin/Data/mainData"
elif [[ -d "${INPUT_SRC}" ]]; then
  echo "  Reading DLLs from local directory: ${INPUT_SRC}"
  if [[ -f "${INPUT_SRC}/WemobaLanRuntime.dll" ]]; then
    LOCAL_RT_DLL="${INPUT_SRC}/WemobaLanRuntime.dll"
  elif [[ -f "${INPUT_SRC}/assets/bin/Data/Managed/WemobaLanRuntime.dll" ]]; then
    LOCAL_RT_DLL="${INPUT_SRC}/assets/bin/Data/Managed/WemobaLanRuntime.dll"
  fi

  if [[ -f "${INPUT_SRC}/Assembly-CSharp.dll" ]]; then
    LOCAL_AC_DLL="${INPUT_SRC}/Assembly-CSharp.dll"
  elif [[ -f "${INPUT_SRC}/assets/bin/Data/Managed/Assembly-CSharp.dll" ]]; then
    LOCAL_AC_DLL="${INPUT_SRC}/assets/bin/Data/Managed/Assembly-CSharp.dll"
  fi

  if [[ -f "${INPUT_SRC}/AndroidManifest.xml" ]]; then
    LOCAL_MANIFEST="${INPUT_SRC}/AndroidManifest.xml"
  fi
  if [[ -f "${INPUT_SRC}/mainData" ]]; then
    LOCAL_MAINDATA="${INPUT_SRC}/mainData"
  elif [[ -f "${INPUT_SRC}/assets/bin/Data/mainData" ]]; then
    LOCAL_MAINDATA="${INPUT_SRC}/assets/bin/Data/mainData"
  fi
else
  echo "[ERROR] Input path does not exist as an APK file or DLL directory: ${INPUT_SRC}" >&2
  exit 1
fi

if [[ -z "${LOCAL_RT_DLL}" || ! -f "${LOCAL_RT_DLL}" ]]; then
  echo "[ERROR] WemobaLanRuntime.dll not found in ${INPUT_SRC}" >&2
  exit 1
fi
if [[ -z "${LOCAL_AC_DLL}" || ! -f "${LOCAL_AC_DLL}" ]]; then
  echo "[ERROR] Assembly-CSharp.dll not found in ${INPUT_SRC}" >&2
  exit 1
fi

# Pre-verify local AndroidManifest.xml if present so unpatched AXML is caught before upload
if [[ -n "${LOCAL_MANIFEST}" && -f "${LOCAL_MANIFEST}" && -f "${PATCHER_DIR}/patch_manifest.py" ]]; then
  "${PYTHON_BIN}" "${PATCHER_DIR}/patch_manifest.py" --verify "${LOCAL_MANIFEST}" >/dev/null
fi

RT_BYTES="$(wc -c < "${LOCAL_RT_DLL}" | tr -d ' ')"
AC_BYTES="$(wc -c < "${LOCAL_AC_DLL}" | tr -d ' ')"
RT_SHA256="$(sha256_file "${LOCAL_RT_DLL}")"
AC_SHA256="$(sha256_file "${LOCAL_AC_DLL}")"

cp "${LOCAL_RT_DLL}" "${UPLOAD_DIR}/WemobaLanRuntime.dll"
printf '%s\n' "${RT_SHA256}" > "${UPLOAD_DIR}/WemobaLanRuntime.dll.sha256"
printf '%s\n' "${AC_SHA256}" > "${UPLOAD_DIR}/Assembly-CSharp.dll.sha256"

echo "  Local WemobaLanRuntime.dll : ${RT_BYTES} bytes (SHA-256: ${RT_SHA256})"
echo "  Local Assembly-CSharp.dll  : ${AC_BYTES} bytes (SHA-256: ${AC_SHA256})"

echo "=================================================================="
echo "[Publish 2/4] Probing cloud SHA-256 cache on ${REMOTE_HOST}"
echo "=================================================================="
REMOTE_PROBE="$(run_ssh "
  if [ ! -f '${REMOTE_DIR}/chassis/game-adventure-v55-merged-a16.apk' ]; then
    echo 'CHASSIS_READY=0'
  else
    echo 'CHASSIS_READY=1'
  fi
  if [ -f '${REMOTE_DIR}/latest/Assembly-CSharp.dll' ] && [ -f '${REMOTE_DIR}/latest/Assembly-CSharp.dll.sha256' ]; then
    echo \"REMOTE_AC_SHA=\$(awk '{print \$1}' '${REMOTE_DIR}/latest/Assembly-CSharp.dll.sha256' | tr -d '\r\n')\"
  else
    echo 'REMOTE_AC_SHA='
  fi
  if [ -f '${REMOTE_DIR}/chassis/AndroidManifest.xml' ]; then
    echo \"REMOTE_MANIFEST_SHA=\$(sha256sum '${REMOTE_DIR}/chassis/AndroidManifest.xml' | awk '{print \$1}')\"
  else
    echo 'REMOTE_MANIFEST_SHA='
  fi
  if [ -f '${REMOTE_DIR}/chassis/mainData' ]; then
    echo \"REMOTE_MAINDATA_SHA=\$(sha256sum '${REMOTE_DIR}/chassis/mainData' | awk '{print \$1}')\"
  else
    echo 'REMOTE_MAINDATA_SHA='
  fi
  if command -v zstd >/dev/null 2>&1; then
    echo 'REMOTE_HAS_ZSTD=1'
  else
    echo 'REMOTE_HAS_ZSTD=0'
  fi
  mkdir -p '${REMOTE_DIR}/incoming/${TAG}' '${REMOTE_DIR}/tools'
")"

CHASSIS_READY="$(printf '%s\n' "${REMOTE_PROBE}" | awk -F= '/^CHASSIS_READY=/{print $2}')"
REMOTE_AC_SHA="$(printf '%s\n' "${REMOTE_PROBE}" | awk -F= '/^REMOTE_AC_SHA=/{print $2}')"
REMOTE_MANIFEST_SHA="$(printf '%s\n' "${REMOTE_PROBE}" | awk -F= '/^REMOTE_MANIFEST_SHA=/{print $2}')"
REMOTE_MAINDATA_SHA="$(printf '%s\n' "${REMOTE_PROBE}" | awk -F= '/^REMOTE_MAINDATA_SHA=/{print $2}')"
REMOTE_HAS_ZSTD="$(printf '%s\n' "${REMOTE_PROBE}" | awk -F= '/^REMOTE_HAS_ZSTD=/{print $2}')"

if [[ "${CHASSIS_READY}" != "1" ]]; then
  echo "[ERROR] Remote chassis not initialized at ${REMOTE_HOST}:${REMOTE_DIR}/chassis!" >&2
  echo "        Run: bash tools/publish-cloud-apk.sh --init-chassis" >&2
  exit 1
fi

UPLOAD_PLAN_DESC="WemobaLanRuntime.dll (${RT_BYTES}B)"
if [[ -n "${REMOTE_AC_SHA}" && "${REMOTE_AC_SHA}" == "${AC_SHA256}" ]]; then
  echo "  [CACHE HIT] Remote latest/Assembly-CSharp.dll matches SHA-256 (${AC_SHA256:0:16}...)."
  echo "              Skipping Assembly-CSharp.dll upload (runtime-only fast path)!"
else
  echo "  [CACHE MISS] Assembly-CSharp.dll changed or cold cache (remote='${REMOTE_AC_SHA:0:16}', local='${AC_SHA256:0:16}')."
  if command -v zstd >/dev/null 2>&1 && [[ "${REMOTE_HAS_ZSTD}" == "1" ]]; then
    zstd -3 -q -f "${LOCAL_AC_DLL}" -o "${UPLOAD_DIR}/Assembly-CSharp.dll.zst"
    ZST_BYTES="$(wc -c < "${UPLOAD_DIR}/Assembly-CSharp.dll.zst" | tr -d ' ')"
    echo "              Compressed Assembly-CSharp.dll with zstd -3: ${AC_BYTES}B -> ${ZST_BYTES}B"
    UPLOAD_PLAN_DESC+=" + Assembly-CSharp.dll.zst (${ZST_BYTES}B)"
  else
    cp "${LOCAL_AC_DLL}" "${UPLOAD_DIR}/Assembly-CSharp.dll"
    echo "              zstd unavailable on local or remote; staging raw Assembly-CSharp.dll (${AC_BYTES}B)"
    UPLOAD_PLAN_DESC+=" + Assembly-CSharp.dll (${AC_BYTES}B)"
  fi
fi

# Only upload AndroidManifest.xml / mainData when they actually differ from resident chassis/
if [[ -n "${LOCAL_MANIFEST}" && -f "${LOCAL_MANIFEST}" ]]; then
  LOCAL_MANIFEST_SHA="$(sha256_file "${LOCAL_MANIFEST}")"
  if [[ "${LOCAL_MANIFEST_SHA}" != "${REMOTE_MANIFEST_SHA}" ]]; then
    cp "${LOCAL_MANIFEST}" "${UPLOAD_DIR}/AndroidManifest.xml"
    printf '%s\n' "${LOCAL_MANIFEST_SHA}" > "${UPLOAD_DIR}/AndroidManifest.xml.sha256"
    UPLOAD_PLAN_DESC+=" + AndroidManifest.xml"
  fi
fi

if [[ -n "${LOCAL_MAINDATA}" && -f "${LOCAL_MAINDATA}" ]]; then
  LOCAL_MAINDATA_SHA="$(sha256_file "${LOCAL_MAINDATA}")"
  if [[ "${LOCAL_MAINDATA_SHA}" != "${REMOTE_MAINDATA_SHA}" ]]; then
    cp "${LOCAL_MAINDATA}" "${UPLOAD_DIR}/mainData"
    printf '%s\n' "${LOCAL_MAINDATA_SHA}" > "${UPLOAD_DIR}/mainData.sha256"
    UPLOAD_PLAN_DESC+=" + mainData"
  fi
fi

assert_zero_secrets_in_dir "${UPLOAD_DIR}"

echo "=================================================================="
echo "[Publish 3/4] Uploading delta payload: ${UPLOAD_PLAN_DESC}"
echo "=================================================================="
UPLOAD_START="$(date +%s)"
# Keep remote repack & patcher scripts up to date alongside delta upload
run_rsync \
  "${SCRIPT_DIR}/cloud-repack-remote.sh" \
  "${PATCHER_DIR}/repack_apk.py" \
  "${PATCHER_DIR}/patch_manifest.py" \
  "${PATCHER_DIR}/sign_apk.py" \
  "${REMOTE_HOST}:${REMOTE_DIR}/tools/"
run_rsync --delete "${UPLOAD_DIR}/" "${REMOTE_HOST}:${REMOTE_DIR}/incoming/${TAG}/"
UPLOAD_ELAPSED="$(( $(date +%s) - UPLOAD_START ))"
echo "  Delta upload finished in ${UPLOAD_ELAPSED}s."

echo "=================================================================="
echo "[Publish 4/4] Triggering remote in-place repack, v1/v2 sign & Gate 3 check"
echo "=================================================================="
REPACK_START="$(date +%s)"
REMOTE_OUT="$(run_ssh "chmod 755 '${REMOTE_DIR}/tools/cloud-repack-remote.sh' && PUBLIC_HOST='${PUBLIC_HOST}' PUBLIC_PORT='${PUBLIC_PORT}' BUILDER_ROOT='${REMOTE_DIR}' bash '${REMOTE_DIR}/tools/cloud-repack-remote.sh' '${TAG}'")"
printf '%s\n' "${REMOTE_OUT}"
REPACK_ELAPSED="$(( $(date +%s) - REPACK_START ))"
TOTAL_ELAPSED="$(( $(date +%s) - TOTAL_START ))"

DOWNLOAD_URL="$(printf '%s\n' "${REMOTE_OUT}" | awk '/DOWNLOAD_URL : /{print $3}' | tail -n 1)"
APK_SHA256="$(printf '%s\n' "${REMOTE_OUT}" | awk '/APK_SHA256   : /{print $3}' | tail -n 1)"
APK_BYTES="$(printf '%s\n' "${REMOTE_OUT}" | awk '/APK_BYTES    : /{print $3}' | tail -n 1)"

echo "=================================================================="
echo "[PUBLISH SUMMARY — tag=${TAG}]"
echo "  Uploaded     : ${UPLOAD_PLAN_DESC}"
echo "  Timings      : upload=${UPLOAD_ELAPSED}s | cloud_repack_sign_verify=${REPACK_ELAPSED}s | total=${TOTAL_ELAPSED}s"
echo "  APK Size     : ${APK_BYTES} bytes"
echo "  APK SHA-256  : ${APK_SHA256}"
echo "  Direct Link  : ${DOWNLOAD_URL}"
echo "=================================================================="
