#!/usr/bin/env bash
# ==============================================================================
# WeMOBA 腾讯云原地合包 + v1/v2 双签名 + Gate 3 等价终包校验脚本 (cloud-repack-remote.sh)
# 部署路径：/home/ubuntu/wemoba-apk-builder/tools/cloud-repack-remote.sh
#
# 目录约定 (/home/ubuntu/wemoba-apk-builder/):
#   chassis/   常驻只读底盘 (game-adventure-v55-merged-a16.apk, qmcs.hd.HDScenes.unity3d,
#              sharedassets4.assets.split0/1, AndroidManifest.xml, mainData)
#   incoming/  单次上传目录 incoming/<tag>/ (WemobaLanRuntime.dll + 可选 Assembly-CSharp.dll.zst)
#   latest/    上次已校验通过的 Assembly-CSharp.dll 及其 .sha256 缓存
#   keys/      云端本地首次自动生成的签名密钥目录 (chmod 700, 零外部私钥上传)
#   dist/      对外提供 HTTP Range 下载的终包目录 (自动原子替换并仅保留最近 3 个版本)
#   dl_token.txt 随机下载口令文件 (chmod 600)
# ==============================================================================
set -euo pipefail

if [[ $# -lt 1 || "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
  cat >&2 << 'EOF'
Usage: cloud-repack-remote.sh <tag>

Environment overrides:
  BUILDER_ROOT        Root workspace (default: /home/ubuntu/wemoba-apk-builder)
  PUBLIC_HOST         Public IP/domain in DOWNLOAD_URL (default: 42.194.211.103)
  PUBLIC_PORT         Public HTTP port in DOWNLOAD_URL (default: 80)
  KEEP_APK_COUNT      Number of recent signed APKs to retain in dist/ (default: 3)
  EXPECTED_HD_BYTES   Expected HDScenes byte size (default: 54153897)
  EXPECTED_HD_SHA256  Expected HDScenes SHA-256 (default: orig afc8dab5...)
EOF
  exit 2
fi

TAG="$1"
if [[ ! "${TAG}" =~ ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$ ]]; then
  echo "[ERROR] Invalid tag '${TAG}': must match ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$" >&2
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DEFAULT_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
BUILDER_ROOT="${BUILDER_ROOT:-${DEFAULT_ROOT}}"

CHASSIS_DIR="${BUILDER_ROOT}/chassis"
TOOLS_DIR="${BUILDER_ROOT}/tools"
INCOMING_DIR="${BUILDER_ROOT}/incoming/${TAG}"
LATEST_DIR="${BUILDER_ROOT}/latest"
KEYS_DIR="${BUILDER_ROOT}/keys"
DIST_DIR="${BUILDER_ROOT}/dist"
TOKEN_FILE="${BUILDER_ROOT}/dl_token.txt"

PUBLIC_HOST="${PUBLIC_HOST:-42.194.211.103}"
PUBLIC_PORT="${PUBLIC_PORT:-80}"
KEEP_APK_COUNT="${KEEP_APK_COUNT:-3}"
PYTHON_BIN="${PYTHON_BIN:-python3}"

EXPECTED_HD_BYTES="${EXPECTED_HD_BYTES:-54153897}"
EXPECTED_HD_SHA256="${EXPECTED_HD_SHA256:-afc8dab5df4a6319cb3c6556f773cc57a7001ffb0e2820142098fe04de956435}"
EXPECTED_V54_SA4_S0_MD5="${EXPECTED_V54_SA4_S0_MD5:-dfebde13a2e7b0d5069a315393bb0527}"
EXPECTED_V54_SA4_S1_MD5="${EXPECTED_V54_SA4_S1_MD5:-a821b8c25a5122fca595f2f22d009763}"

sha256_file() {
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$1" | awk '{print $1}'
  else
    shasum -a 256 "$1" | awk '{print $1}'
  fi
}

md5_file() {
  if command -v md5sum >/dev/null 2>&1; then
    md5sum "$1" | awk '{print $1}'
  else
    md5 -q "$1"
  fi
}

verify_expected_sha256_file() {
  local target_file="$1"
  local sha_file="$2"
  local label="$3"
  local actual expected
  actual="$(sha256_file "${target_file}")"
  if [[ -f "${sha_file}" ]]; then
    expected="$(awk '{print $1}' "${sha_file}" | tr -d '\r\n')"
    if [[ -z "${expected}" || "${actual}" != "${expected}" ]]; then
      echo "[ERROR] SHA-256 mismatch for ${label}: got ${actual}, expected ${expected}" >&2
      exit 1
    fi
  fi
  printf '%s' "${actual}"
}

START_TS="$(date +%s)"

mkdir -p "${LATEST_DIR}" "${DIST_DIR}" "${KEYS_DIR}"
chmod 700 "${KEYS_DIR}"
chmod 755 "${DIST_DIR}"

# Serialize concurrent repack runs so latest/ and dist/ stay consistent
if command -v flock >/dev/null 2>&1; then
  exec 9>"${BUILDER_ROOT}/.repack.lock"
  if ! flock -w 180 9; then
    echo "[ERROR] Timed out waiting for ${BUILDER_ROOT}/.repack.lock" >&2
    exit 1
  fi
fi

# Keep temporary build files on the same disk partition as BUILDER_ROOT (avoids /tmp tmpfs RAM exhaustion & enables atomic rename)
WORK_DIR="$(mktemp -d "${BUILDER_ROOT}/.work.${TAG}.XXXXXX")"
cleanup() {
  rm -rf "${WORK_DIR}"
}
trap cleanup EXIT

echo "=================================================================="
echo "[Cloud 1/4] Verifying resident chassis & incoming payload (tag=${TAG})"
echo "=================================================================="
CHASSIS_APK="${CHASSIS_DIR}/game-adventure-v55-merged-a16.apk"
CHASSIS_HD="${CHASSIS_DIR}/qmcs.hd.HDScenes.unity3d"
CHASSIS_SA4_0="${CHASSIS_DIR}/sharedassets4.assets.split0"
CHASSIS_SA4_1="${CHASSIS_DIR}/sharedassets4.assets.split1"
CHASSIS_MANIFEST="${CHASSIS_DIR}/AndroidManifest.xml"
CHASSIS_MAINDATA="${CHASSIS_DIR}/mainData"

for req in \
  "${CHASSIS_APK}" \
  "${CHASSIS_HD}" \
  "${CHASSIS_SA4_0}" \
  "${CHASSIS_SA4_1}" \
  "${CHASSIS_MANIFEST}" \
  "${CHASSIS_MAINDATA}" \
  "${TOOLS_DIR}/repack_apk.py" \
  "${TOOLS_DIR}/sign_apk.py" \
  "${TOOLS_DIR}/patch_manifest.py"; do
  if [[ ! -f "${req}" ]]; then
    echo "[ERROR] Missing required chassis/tool file: ${req} (run publish-cloud-apk.sh --init-chassis first)" >&2
    exit 1
  fi
done

if ! command -v openssl >/dev/null 2>&1; then
  echo "[ERROR] /usr/bin/openssl is required on cloud host for v1+v2 APK signing" >&2
  exit 1
fi

if [[ ! -d "${INCOMING_DIR}" ]]; then
  echo "[ERROR] Incoming payload directory missing: ${INCOMING_DIR}" >&2
  exit 1
fi

# Fast chassis asset sanity check
HD_BYTES="$(wc -c < "${CHASSIS_HD}" | tr -d ' ')"
if [[ "${HD_BYTES}" != "${EXPECTED_HD_BYTES}" ]]; then
  echo "[ERROR] Chassis HDScenes size mismatch: got ${HD_BYTES}, expected ${EXPECTED_HD_BYTES}" >&2
  exit 1
fi

# 1) WemobaLanRuntime.dll (required every build)
IN_RUNTIME="${INCOMING_DIR}/WemobaLanRuntime.dll"
if [[ ! -f "${IN_RUNTIME}" ]]; then
  echo "[ERROR] Missing ${IN_RUNTIME}" >&2
  exit 1
fi
RT_SHA256="$(verify_expected_sha256_file "${IN_RUNTIME}" "${INCOMING_DIR}/WemobaLanRuntime.dll.sha256" "WemobaLanRuntime.dll")"
USE_RUNTIME_DLL="${IN_RUNTIME}"

# 2) Assembly-CSharp.dll (either newly uploaded .zst / raw .dll, or reused from latest/)
USE_AC_DLL=""
AC_SOURCE_MODE=""
if [[ -f "${INCOMING_DIR}/Assembly-CSharp.dll.zst" ]]; then
  if ! command -v zstd >/dev/null 2>&1; then
    echo "[ERROR] Incoming Assembly-CSharp.dll.zst uploaded, but 'zstd' is not installed on cloud host" >&2
    exit 1
  fi
  zstd -d -q -f "${INCOMING_DIR}/Assembly-CSharp.dll.zst" -o "${WORK_DIR}/Assembly-CSharp.dll"
  USE_AC_DLL="${WORK_DIR}/Assembly-CSharp.dll"
  AC_SHA256="$(verify_expected_sha256_file "${USE_AC_DLL}" "${INCOMING_DIR}/Assembly-CSharp.dll.sha256" "Assembly-CSharp.dll (from .zst)")"
  cp -f "${USE_AC_DLL}" "${LATEST_DIR}/Assembly-CSharp.dll.tmp.$$"
  mv -f "${LATEST_DIR}/Assembly-CSharp.dll.tmp.$$" "${LATEST_DIR}/Assembly-CSharp.dll"
  printf '%s\n' "${AC_SHA256}" > "${LATEST_DIR}/Assembly-CSharp.dll.sha256.tmp.$$"
  mv -f "${LATEST_DIR}/Assembly-CSharp.dll.sha256.tmp.$$" "${LATEST_DIR}/Assembly-CSharp.dll.sha256"
  AC_SOURCE_MODE="uploaded zstd -> updated latest/ cache"
elif [[ -f "${INCOMING_DIR}/Assembly-CSharp.dll" ]]; then
  USE_AC_DLL="${INCOMING_DIR}/Assembly-CSharp.dll"
  AC_SHA256="$(verify_expected_sha256_file "${USE_AC_DLL}" "${INCOMING_DIR}/Assembly-CSharp.dll.sha256" "Assembly-CSharp.dll")"
  cp -f "${USE_AC_DLL}" "${LATEST_DIR}/Assembly-CSharp.dll.tmp.$$"
  mv -f "${LATEST_DIR}/Assembly-CSharp.dll.tmp.$$" "${LATEST_DIR}/Assembly-CSharp.dll"
  printf '%s\n' "${AC_SHA256}" > "${LATEST_DIR}/Assembly-CSharp.dll.sha256.tmp.$$"
  mv -f "${LATEST_DIR}/Assembly-CSharp.dll.sha256.tmp.$$" "${LATEST_DIR}/Assembly-CSharp.dll.sha256"
  AC_SOURCE_MODE="uploaded raw -> updated latest/ cache"
elif [[ -f "${LATEST_DIR}/Assembly-CSharp.dll" ]]; then
  USE_AC_DLL="${LATEST_DIR}/Assembly-CSharp.dll"
  AC_SHA256="$(verify_expected_sha256_file "${USE_AC_DLL}" "${LATEST_DIR}/Assembly-CSharp.dll.sha256" "cached latest/Assembly-CSharp.dll")"
  if [[ -f "${INCOMING_DIR}/Assembly-CSharp.dll.sha256" ]]; then
    EXPECTED_INCOMING_AC="$(awk '{print $1}' "${INCOMING_DIR}/Assembly-CSharp.dll.sha256" | tr -d '\r\n')"
    if [[ -n "${EXPECTED_INCOMING_AC}" && "${AC_SHA256}" != "${EXPECTED_INCOMING_AC}" ]]; then
      echo "[ERROR] Cached latest/Assembly-CSharp.dll (${AC_SHA256}) != incoming expected SHA-256 (${EXPECTED_INCOMING_AC})" >&2
      exit 1
    fi
  fi
  AC_SOURCE_MODE="reused cached latest/Assembly-CSharp.dll"
else
  echo "[ERROR] No Assembly-CSharp.dll(.zst) in ${INCOMING_DIR} and no cached ${LATEST_DIR}/Assembly-CSharp.dll!" >&2
  exit 1
fi

# 3) Optional overrides for AndroidManifest.xml and mainData (default to resident chassis/)
if [[ -f "${INCOMING_DIR}/AndroidManifest.xml" ]]; then
  USE_MANIFEST="${INCOMING_DIR}/AndroidManifest.xml"
  MANIFEST_SHA256="$(verify_expected_sha256_file "${USE_MANIFEST}" "${INCOMING_DIR}/AndroidManifest.xml.sha256" "incoming AndroidManifest.xml")"
else
  USE_MANIFEST="${CHASSIS_MANIFEST}"
  MANIFEST_SHA256="$(sha256_file "${USE_MANIFEST}")"
fi

if [[ -f "${INCOMING_DIR}/mainData" ]]; then
  USE_MAINDATA="${INCOMING_DIR}/mainData"
  MAINDATA_SHA256="$(verify_expected_sha256_file "${USE_MAINDATA}" "${INCOMING_DIR}/mainData.sha256" "incoming mainData")"
else
  USE_MAINDATA="${CHASSIS_MAINDATA}"
  MAINDATA_SHA256="$(sha256_file "${USE_MAINDATA}")"
fi

cp -f "${USE_RUNTIME_DLL}" "${LATEST_DIR}/WemobaLanRuntime.dll.tmp.$$"
mv -f "${LATEST_DIR}/WemobaLanRuntime.dll.tmp.$$" "${LATEST_DIR}/WemobaLanRuntime.dll"
printf '%s\n' "${RT_SHA256}" > "${LATEST_DIR}/WemobaLanRuntime.dll.sha256.tmp.$$"
mv -f "${LATEST_DIR}/WemobaLanRuntime.dll.sha256.tmp.$$" "${LATEST_DIR}/WemobaLanRuntime.dll.sha256"

echo "  WemobaLanRuntime.dll SHA-256 : ${RT_SHA256}"
echo "  Assembly-CSharp.dll SHA-256  : ${AC_SHA256} (${AC_SOURCE_MODE})"
echo "  AndroidManifest.xml SHA-256  : ${MANIFEST_SHA256}"
echo "  mainData SHA-256             : ${MAINDATA_SHA256}"

echo "=================================================================="
echo "[Cloud 2/4] Repackaging unsigned APK & signing v1+v2 (keys/ mode 700)"
echo "=================================================================="
UNSIGNED_APK="${WORK_DIR}/wemoba-lan-${TAG}-unsigned.apk"
SIGNED_TMP_APK="${WORK_DIR}/wemoba-lan-${TAG}-signed.apk"

"${PYTHON_BIN}" "${TOOLS_DIR}/repack_apk.py" \
  "${CHASSIS_APK}" \
  "${UNSIGNED_APK}" \
  "AndroidManifest.xml=${USE_MANIFEST}" \
  "assets/bin/Data/Managed/Assembly-CSharp.dll=${USE_AC_DLL}" \
  "assets/bin/Data/Managed/WemobaLanRuntime.dll=${USE_RUNTIME_DLL}" \
  "assets/bin/Data/mainData=${USE_MAINDATA}" \
  "assets/Res/HDScenes.unity3d=${CHASSIS_HD}" \
  "assets/bin/Data/sharedassets4.assets.split0=${CHASSIS_SA4_0}" \
  "assets/bin/Data/sharedassets4.assets.split1=${CHASSIS_SA4_1}"

"${PYTHON_BIN}" "${TOOLS_DIR}/sign_apk.py" \
  "${UNSIGNED_APK}" \
  "${SIGNED_TMP_APK}" \
  "${KEYS_DIR}"

# Enforce strict 700/600 permissions on cloud-generated signing keys without ever reading key contents
chmod 700 "${KEYS_DIR}"
for kfile in "${KEYS_DIR}"/*.pem; do
  if [[ -e "${kfile}" ]]; then
    chmod 600 "${kfile}"
  fi
done
rm -f "${UNSIGNED_APK}"

echo "=================================================================="
echo "[Cloud 3/4] Running Gate 3 equivalent verification on final signed APK"
echo "=================================================================="
VERIFY_MANIFEST="${WORK_DIR}/verify_AndroidManifest.xml"

"${PYTHON_BIN}" - \
  "${SIGNED_TMP_APK}" \
  "${VERIFY_MANIFEST}" \
  "${EXPECTED_HD_BYTES}" \
  "${EXPECTED_HD_SHA256}" \
  "${EXPECTED_V54_SA4_S0_MD5}" \
  "${EXPECTED_V54_SA4_S1_MD5}" \
  "${RT_SHA256}" \
  "${AC_SHA256}" << 'PY'
import hashlib
import os
import struct
import sys
import zipfile

(
    apk_path,
    out_manifest_path,
    exp_hd_bytes_s,
    exp_hd_sha,
    exp_s0_md5,
    exp_s1_md5,
    exp_rt_sha,
    exp_ac_sha,
) = sys.argv[1:9]
exp_hd_bytes = int(exp_hd_bytes_s)

def stream_digest(zf: zipfile.ZipFile, arcname: str, alg: str) -> tuple[int, str]:
    h = hashlib.new(alg)
    total = 0
    with zf.open(arcname, "r") as fp:
        while True:
            buf = fp.read(1024 * 1024)
            if not buf:
                break
            total += len(buf)
            h.update(buf)
    return total, h.hexdigest()

with zipfile.ZipFile(apk_path, "r") as zf:
    names = set(zf.namelist())
    required_entries = [
        "AndroidManifest.xml",
        "resources.arsc",
        "META-INF/MANIFEST.MF",
        "META-INF/CERT.SF",
        "META-INF/CERT.RSA",
        "assets/Res/HDScenes.unity3d",
        "assets/bin/Data/sharedassets4.assets.split0",
        "assets/bin/Data/sharedassets4.assets.split1",
        "assets/bin/Data/Managed/Assembly-CSharp.dll",
        "assets/bin/Data/Managed/WemobaLanRuntime.dll",
        "assets/bin/Data/mainData",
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
    missing = [e for e in required_entries if e not in names]
    if missing:
        raise SystemExit(f"[GATE 3 FAILED] Missing required APK entries: {missing}")

    stripped_toxic_entries = [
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
    present_toxic = [e for e in stripped_toxic_entries if e in names]
    if present_toxic:
        raise SystemExit(f"[GATE 3 FAILED] Forbidden toxic entries still present in APK: {present_toxic}")

    # Extract AndroidManifest.xml for patch_manifest.py --verify
    with open(out_manifest_path, "wb") as mf_out:
        mf_out.write(zf.read("AndroidManifest.xml"))

    # 1) resources.arsc ZIP_STORED + 4-byte alignment
    arsc_info = zf.getinfo("resources.arsc")
    if arsc_info.compress_type != zipfile.ZIP_STORED:
        raise SystemExit(
            f"[GATE 3 FAILED] resources.arsc compress_type={arsc_info.compress_type}, expected 0 (ZIP_STORED)"
        )

    # 2) Verify HDScenes in assets/Res/HDScenes.unity3d
    hd_sz, hd_sha = stream_digest(zf, "assets/Res/HDScenes.unity3d", "sha256")
    if hd_sz != exp_hd_bytes or hd_sha != exp_hd_sha:
        raise SystemExit(
            f"[GATE 3 FAILED] assets/Res/HDScenes.unity3d ({hd_sz}B, {hd_sha}) != expected ({exp_hd_bytes}B, {exp_hd_sha})"
        )

    # 3) Verify V54 Winter Festival sharedassets4.assets.split0/1 MD5
    _, s0_md5 = stream_digest(zf, "assets/bin/Data/sharedassets4.assets.split0", "md5")
    _, s1_md5 = stream_digest(zf, "assets/bin/Data/sharedassets4.assets.split1", "md5")
    if s0_md5 != exp_s0_md5 or s1_md5 != exp_s1_md5:
        raise SystemExit(
            f"[GATE 3 FAILED] sharedassets4 split0/1 MD5 ({s0_md5} / {s1_md5}) != expected ({exp_s0_md5} / {exp_s1_md5})"
        )

    # 4) Verify mainData Fantastic QualitySettings (7,458,780 bytes, m_CurrentQuality=1, 2x MSAA, vSync=0)
    maindata = zf.read("assets/bin/Data/mainData")
    if len(maindata) != 7458780:
        raise SystemExit(f"[GATE 3 FAILED] mainData length={len(maindata)}, expected 7458780")
    cur_q = struct.unpack_from("<i", maindata, 609728)[0]
    msaa = struct.unpack_from("<i", maindata, 609860)[0]
    vsync = struct.unpack_from("<i", maindata, 609868)[0]
    if cur_q != 1 or msaa != 2 or vsync != 0:
        raise SystemExit(
            f"[GATE 3 FAILED] mainData QualitySettings unexpected: m_CurrentQuality={cur_q}, msaa={msaa}, vSync={vsync}"
        )

    # 5) Verify WemobaLanRuntime.dll & Assembly-CSharp.dll SHA-256 + embedded .mresource HDScenes
    _, rt_sha = stream_digest(zf, "assets/bin/Data/Managed/WemobaLanRuntime.dll", "sha256")
    if rt_sha != exp_rt_sha:
        raise SystemExit(f"[GATE 3 FAILED] APK WemobaLanRuntime.dll SHA-256 {rt_sha} != {exp_rt_sha}")

    ac_bytes = zf.read("assets/bin/Data/Managed/Assembly-CSharp.dll")
    ac_sha = hashlib.sha256(ac_bytes).hexdigest()
    if ac_sha != exp_ac_sha:
        raise SystemExit(f"[GATE 3 FAILED] APK Assembly-CSharp.dll SHA-256 {ac_sha} != {exp_ac_sha}")

    # ECMA-335 embedded ManifestResource starts with 4-byte LE byte length followed by raw resource bytes
    len_prefix = struct.pack("<I", exp_hd_bytes)
    pos = ac_bytes.find(len_prefix)
    embedded_ok = False
    while pos >= 0:
        candidate = ac_bytes[pos + 4 : pos + 4 + exp_hd_bytes]
        if len(candidate) == exp_hd_bytes and hashlib.sha256(candidate).hexdigest() == exp_hd_sha:
            embedded_ok = True
            break
        pos = ac_bytes.find(len_prefix, pos + 1)
    if not embedded_ok:
        raise SystemExit(
            f"[GATE 3 FAILED] Embedded .mresource qmcs.hd.HDScenes.unity3d ({exp_hd_bytes}B, {exp_hd_sha}) not found in Assembly-CSharp.dll!"
        )

with open(apk_path, "rb") as fp:
    fp.seek(arsc_info.header_offset)
    hdr = fp.read(30)
    sig, _, _, _, _, _, _, _, _, fname_len, extra_len = struct.unpack("<IHHHHHIIIHH", hdr)
    if sig != 0x04034B50:
        raise SystemExit(f"[GATE 3 FAILED] Bad local header signature for resources.arsc: {hex(sig)}")
    data_off = arsc_info.header_offset + 30 + fname_len + extra_len
    if data_off % 4 != 0:
        raise SystemExit(
            f"[GATE 3 FAILED] resources.arsc payload offset {data_off} is NOT 4-byte aligned (mod 4 = {data_off % 4})"
        )

    sz = os.path.getsize(apk_path)
    window = min(sz, 8 * 1024 * 1024)
    fp.seek(sz - window)
    tail = fp.read(window)
    if b"APK Sig Block 42" not in tail:
        raise SystemExit("[GATE 3 FAILED] APK Signature Scheme v2 'APK Sig Block 42' missing in signed APK!")

print(f"  [GATE 3] resources.arsc: ZIP_STORED, data_offset={data_off} (4-byte aligned OK)")
print(f"  [GATE 3] HDScenes dual-verified (assets/Res + Assembly-CSharp .mresource): {exp_hd_bytes}B, {exp_hd_sha[:16]}...")
print(f"  [GATE 3] V54 sharedassets4.split0/1 MD5: {s0_md5} / {s1_md5}")
print("  [GATE 3] APK Signature Scheme v1 + v2 ('APK Sig Block 42') verified OK")
PY

"${PYTHON_BIN}" "${TOOLS_DIR}/patch_manifest.py" --verify "${VERIFY_MANIFEST}"

echo "=================================================================="
echo "[Cloud 4/4] Atomic publish to dist/ & pruning old versions (keep=${KEEP_APK_COUNT})"
echo "=================================================================="
if [[ ! -s "${TOKEN_FILE}" ]]; then
  "${PYTHON_BIN}" -c 'import secrets; print(secrets.token_urlsafe(18))' > "${TOKEN_FILE}.tmp.$$"
  chmod 600 "${TOKEN_FILE}.tmp.$$"
  mv -f "${TOKEN_FILE}.tmp.$$" "${TOKEN_FILE}"
fi
chmod 600 "${TOKEN_FILE}"
DL_TOKEN="$(tr -d ' \t\r\n' < "${TOKEN_FILE}")"

FINAL_FILENAME="wemoba-lan-${TAG}-signed.apk"
FINAL_PATH="${DIST_DIR}/${FINAL_FILENAME}"
STAGE_DIST_PATH="${DIST_DIR}/.${FINAL_FILENAME}.tmp.$$"

mv -f "${SIGNED_TMP_APK}" "${STAGE_DIST_PATH}"
chmod 644 "${STAGE_DIST_PATH}"
mv -f "${STAGE_DIST_PATH}" "${FINAL_PATH}"

# Clean consumed incoming/<tag>/ staging payload
rm -rf "${INCOMING_DIR}"

# Prune older wemoba-lan-*-signed.apk files in dist/, keeping the newest KEEP_APK_COUNT builds
"${PYTHON_BIN}" - "${DIST_DIR}" "${FINAL_FILENAME}" "${KEEP_APK_COUNT}" << 'PY'
import os
import sys

dist_dir, current_name, keep_s = sys.argv[1], sys.argv[2], int(sys.argv[3])
keep = max(1, keep_s)
entries = []
for fn in os.listdir(dist_dir):
    if not (fn.startswith("wemoba-lan-") and fn.endswith("-signed.apk")):
        continue
    full = os.path.join(dist_dir, fn)
    if os.path.isfile(full):
        entries.append((os.path.getmtime(full), fn, full))

entries.sort(key=lambda item: (1 if item[1] == current_name else 0, item[0]), reverse=True)
for _, fn, full in entries[keep:]:
    try:
        os.remove(full)
        print(f"  [Retention] Removed old APK: {fn}")
    except OSError as exc:
        print(f"  [Retention] WARN failed to remove {fn}: {exc}", file=sys.stderr)
PY

FINAL_BYTES="$(wc -c < "${FINAL_PATH}" | tr -d ' ')"
FINAL_SHA256="$(sha256_file "${FINAL_PATH}")"
END_TS="$(date +%s)"
ELAPSED="$((END_TS - START_TS))"

if [[ "${PUBLIC_PORT}" == "80" ]]; then
  PORT_PART=""
else
  PORT_PART=":${PUBLIC_PORT}"
fi
DOWNLOAD_URL="http://${PUBLIC_HOST}${PORT_PART}/dl/${DL_TOKEN}/${FINAL_FILENAME}"

echo "=================================================================="
echo "[CLOUD REPACK SUCCEEDED in ${ELAPSED}s]"
echo "  APK_FILE     : ${FINAL_PATH}"
echo "  APK_BYTES    : ${FINAL_BYTES}"
echo "  APK_SHA256   : ${FINAL_SHA256}"
echo "  DOWNLOAD_URL : ${DOWNLOAD_URL}"
echo "=================================================================="
