#!/usr/bin/env python3
"""
Strict fixed-size binary patcher for Unity 4.6.7p3 QualitySettings inside assets/bin/Data/mainData.

Verified byte layout in pure V54 assets/bin/Data/mainData (7,458,780 bytes):
  609,728: int32 m_CurrentQuality = 0  --> 1 (boot directly into Fantastic tier)
  609,732: int32 m_QualitySettings.size = 2
  609,736..609,807: [0] "Fastest" Kirin tier (4 bones, full resolution, AF/MSAA/vSync off, LOD bias 2)
  609,808: int32 nameLen = 9
  609,812..609,823: "Fantastic\\0\\0\\0" (12-byte 4-aligned string)
  609,824 (+0 ): int32 pixelLightCount = 1
  609,828 (+4 ): int32 shadows = 1 (HardOnly)
  609,832 (+8 ): int32 shadowResolution = 0 (Low)     --> 2 (High)
  609,836 (+12): int32 shadowProjection = 0
  609,840 (+16): int32 shadowCascades = 1
  609,844 (+20): float32 shadowDistance = 20.0f       --> 35.0f (0x420c0000)
  609,848 (+24): int32 blendWeights = 4 (4 Bones)     --> KEEP 4!
  609,852 (+28): int32 textureQuality = 0 (Full Res)  --> KEEP 0!
  609,856 (+32): int32 anisotropicFiltering = 0       --> 2 (ForceEnable 16xAF)
  609,860 (+36): int32 antiAliasing = 0               --> 2 (2x MSAA for locked 60fps at 3192x1368)
  609,864 (+40): uint8 softParticles=0, softVegetation=1
  609,868 (+44): int32 vSyncCount = 0                 --> 0 (explicitly locked to 0, no 30fps half-sync)
  609,872 (+48): float32 lodBias = 2.0f
"""

import struct
import sys


def read_i32(buf: bytearray, off: int) -> int:
    return struct.unpack_from("<i", buf, off)[0]


def read_f32(buf: bytearray, off: int) -> float:
    return struct.unpack_from("<f", buf, off)[0]


def write_i32(buf: bytearray, off: int, val: int) -> None:
    struct.pack_into("<i", buf, off, val)


def write_f32(buf: bytearray, off: int, val: float) -> None:
    struct.pack_into("<f", buf, off, val)


def main() -> int:
    if len(sys.argv) != 3:
        sys.stderr.write("Usage: patch_maindata.py <in_mainData> <out_mainData>\n")
        return 2

    in_path, out_path = sys.argv[1], sys.argv[2]
    with open(in_path, "rb") as f:
        data = bytearray(f.read())

    orig_len = len(data)
    if orig_len != 7458780:
        raise RuntimeError(f"Unexpected V54 mainData file size: {orig_len} (expected 7458780)")

    # Strict pre-assertions of expected original bytes before touching anything
    assert read_i32(data, 609728) == 0, f"609728 m_CurrentQuality expected 0, got {read_i32(data, 609728)}"
    assert read_i32(data, 609732) == 2, f"609732 array count expected 2, got {read_i32(data, 609732)}"
    # Fastest has a 12-byte aligned name header followed by 60 bytes of settings.
    fastest = struct.Struct("<I8s5if6if2i")
    assert fastest.size == 72
    assert data[609736:609808] == fastest.pack(
        7, b"Fastest", 0, 0, 0, 0, 1, 15.0, 2, 1, 0, 0, 0, 0, 0.3, 0, 4
    ), "Unexpected V54 Fastest entry"
    assert read_i32(data, 609808) == 9, f"609808 Fantastic len expected 9, got {read_i32(data, 609808)}"
    assert data[609812:609824] == b"Fantastic\x00\x00\x00", (
        f"609812 expected Fantastic\\0\\0\\0, got {data[609812:609824]!r}"
    )

    assert read_i32(data, 609824) == 1, "609824 pixelLightCount expected 1"
    assert read_i32(data, 609828) == 1, "609828 shadows expected 1"
    assert read_i32(data, 609832) == 0, "609832 shadowResolution expected 0"
    assert abs(read_f32(data, 609844) - 20.0) < 1e-4, f"609844 shadowDistance expected 20.0, got {read_f32(data, 609844)}"
    assert read_i32(data, 609848) == 4, f"609848 blendWeights expected 4, got {read_i32(data, 609848)}"
    assert read_i32(data, 609852) == 0, f"609852 textureQuality expected 0, got {read_i32(data, 609852)}"
    assert read_i32(data, 609856) == 0, f"609856 anisotropicFiltering expected 0, got {read_i32(data, 609856)}"
    assert read_i32(data, 609860) == 0, f"609860 antiAliasing expected 0, got {read_i32(data, 609860)}"
    assert read_i32(data, 609868) == 0, f"609868 vSyncCount expected 0, got {read_i32(data, 609868)}"
    assert abs(read_f32(data, 609872) - 2.0) < 1e-4, f"609872 lodBias expected 2.0, got {read_f32(data, 609872)}"

    # Apply exact in-place patches (160-byte object size 100% unchanged)
    write_i32(data, 609728, 1)      # m_CurrentQuality = 1 (Fantastic on frame 0)
    # Fastest AF, MSAA and vSync are already zero in V54.
    write_i32(data, 609772, 4)      # blendWeights
    write_i32(data, 609776, 0)      # textureQuality
    write_f32(data, 609796, 2.0)    # lodBias
    write_i32(data, 609832, 2)      # shadowResolution = 2 (High)
    write_f32(data, 609844, 35.0)   # shadowDistance = 35.0f
    write_i32(data, 609856, 2)      # anisotropicFiltering = 2 (ForceEnable 16xAF)
    write_i32(data, 609860, 2)      # antiAliasing = 2 (2x MSAA: sharp edges + locked 60fps bandwidth)
    write_i32(data, 609868, 0)      # Fantastic.vSyncCount = 0

    assert len(data) == orig_len
    assert data[609736:609808] == fastest.pack(
        7, b"Fastest", 0, 0, 0, 0, 1, 15.0, 4, 0, 0, 0, 0, 0, 2.0, 0, 4
    ), "Fastest verification failed"
    assert data[609808:609888] == struct.pack(
        "<I12s5if6if3i", 9, b"Fantastic", 1, 1, 2, 0, 1, 35.0, 4, 0, 2, 2, 256, 0, 2.0, 0, 4, 0
    ), "Fantastic verification failed"
    assert read_i32(data, 609848) == 4  # blendWeights preserved
    assert read_i32(data, 609852) == 0  # textureQuality Full Res preserved
    assert read_i32(data, 609860) == 2  # 2x MSAA verified
    assert read_i32(data, 609868) == 0  # vSyncCount=0 verified

    with open(out_path, "wb") as f:
        f.write(data)

    print(
        "[patch_maindata] Fastest: blendWeights=4, textureQuality=0, AF=0, MSAA=0, vSyncCount=0, lodBias=2.0\n"
        "[patch_maindata] Patched V54 QualitySettings[Fantastic]: "
        "m_CurrentQuality=1, shadowResolution=2(High), shadowDistance=35.0, "
        "anisotropicFiltering=2(ForceEnable 16xAF), antiAliasing=2(2x MSAA), vSyncCount=0"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
