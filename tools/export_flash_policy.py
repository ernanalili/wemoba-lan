"""Compile the reviewed v23 allowlist against the original, path-qualified SkillFlow graphs."""
import json
import struct
import sys
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

sys.dont_write_bytecode = True
import dump_game_assets as assets

ROOT = Path(__file__).resolve().parents[1]
GROUPS = {
    "A1": (14303, 14602, 14702, 15103, 15902, 16802, 16902, 17302, 17602, 18203, 18802, 19403),
    "A2": (12202, 14001, 14003, 14802, 16201, 16403, 16503, 16906, 17102, 18503, 19702),
    "A3": (12802, 12803, 14401, 15301, 15303, 15803, 16402, 16601, 16603, 17201, 17501, 18102, 19302, 19601),
    "B": (12102, 13803, 14102, 15203, 18601, 18603, 19101, 19102, 20202),
    "C": (12301, 12902, 13501, 13802, 14002, 15202, 15402, 16803, 16905, 18201, 18502, 19001, 19201),
    "Hook": (15501,),
}
REQUIRED = {"A1": "RangeHit", "A2": "RangeHit", "B": "MoveAttack", "C": "HeroTimeMove", "Hook": "AllocSerialArrow"}


def read_graphs():
    with zipfile.ZipFile(ROOT.parent / "game-adventure-v55-merged-a16.apk") as apk:
        bundle = assets.extract_unity_bundle(apk.read("assets/Res/skillflow.bytes"))
    sf = assets.SerializedFileV9("skillflow", next(iter(bundle.values())))
    kind, data = sf.objects[1]
    if kind != 142 or sf.fmt != "<":
        raise ValueError("Unexpected AssetBundle directory")
    # v9 preload table followed by path, preload range and PPtr<TextAsset>.
    offset = 8 + 8 * struct.unpack_from("<I", data, 4)[0]
    count = struct.unpack_from("<I", data, offset)[0]
    offset += 4
    graphs = {}
    for _ in range(count):
        path, offset = assets.read_aligned_str(data, offset, "<")
        obj = struct.unpack_from("<i", data, offset + 12)[0]
        offset += 16
        kind, raw = sf.objects[obj]
        if kind != 49 or path in graphs:
            raise ValueError(path)
        _, start = assets.read_aligned_str(raw, 0, "<")
        size = struct.unpack_from("<I", raw, start)[0]
        graphs[path] = ET.fromstring(raw[start + 4:start + 4 + size])
    return graphs


def base(graphs, path):
    seen = set()
    while graphs[path].get("type") == "template":
        if path in seen:
            raise ValueError(path)
        seen.add(path)
        path = graphs[path].find("RefPath").attrib["path"].lower().replace(chr(92), "/").removesuffix(".xml")
    return path


def validate(root, tier, path):
    nodes = {n.attrib["ID"]: n.tag for n in root.find("Nodes")}
    reached = {i for i, tag in nodes.items() if tag == "StartNode"}
    edges = [(a.attrib["node_id"], b.attrib["node_id"]) for a, b in root.find("Connections")]
    while True:
        new = {b for a, b in edges if a in reached} - reached
        if not new:
            break
        reached.update(new)
    tags = {nodes[i] for i in reached}
    if tier == "Hook":
        block = root.find("Nodes/ActorStateNode[@ID='35']")
        if block is None or "35" not in reached or "CreateFlyArrow" not in tags:
            raise ValueError((path, "missing hook lock or projectile"))
        values = {v.get("name"): v.get("val") for v in block.findall("var")}
        if (values["mActorName"] != "Attacker" or values["VarName"] != "IsCanMove" or
                any(values[k] != "True" for k in ("bDefaultBlock", "bCanNotNormalAttack", "bCanNotSkill"))):
            raise ValueError((path, "unexpected hook lock"))
    if tier == "C":
        moves = [n for n in root.find("Nodes") if n.tag == "HeroTimeMove" and n.attrib["ID"] in reached]
        if len(moves) != 1:
            raise ValueError((path, "ambiguous landing"))
        values = {v.attrib["name"]: v.attrib["val"] for v in moves[0].findall("var")}
        if values["targetLogic"] != "Attacker" or values["mActorName"] != "Attacker" or values["mWaitEndTime"] != "0":
            raise ValueError((path, "not an immediate caster landing"))
    banned = {"SNSpell", "TeleportNode", "HeroTrackMove", "SwapPosition"}
    if tier != "C":
        banned.add("HeroTimeMove")
    required = {"AllocArrow", "AllocSerialArrow"} if tier == "A3" else {REQUIRED[tier]}
    if tags & banned or not tags & required or (tier != "B" and "NormalAttack" not in tags):
        raise ValueError((path, tier, tags))


def main():
    graphs = read_graphs()
    rows = json.loads((ROOT / "ref-assets-dump/tables/SkillDesc.json").read_text())["records"]
    catalog = json.loads((ROOT / "server/assets/balance_base_catalog.json").read_text())["skills"]
    if {str(r["iId"]) for r in rows} != set(catalog):
        raise ValueError("SkillDesc/catalog mismatch")
    bases = {}
    cases = []
    for tier, groups in GROUPS.items():
        ids = []
        for row in rows:
            sid = row["iId"]
            mode = 1 if sid == 1760204 else row["iUseMode"]
            if sid // 100 not in groups or mode not in (1, 2) or (sid // 100 == 12202 and mode != 1):
                continue
            path = base(graphs, row["szDisplay"].lower().replace(chr(92), "/"))
            validate(graphs[path], tier, path)
            bases[path] = tier
            ids.append(sid)
        if {i // 100 for i in ids} != set(groups):
            raise ValueError(tier)
        print(tier, len(groups), "groups", len(ids), "skills")
        for group in groups:
            cases.append("                " + " ".join("case %d:" % i for i in sorted(ids) if i // 100 == group))
        cases.append("                    return " + tier + ";")
    skins = 0
    for path, graph in graphs.items():
        if graph.get("type") != "template":
            continue
        origin = base(graphs, path)
        if origin in bases:
            validate(graphs[origin], bases[origin], path)
            if any(v.get("type") != "System.String" for v in graph.findall("Modify/value")):
                raise ValueError((path, "review gameplay overrides"))
            skins += 1
        elif path.split("_pifu")[0] in bases:
            # Explicitly excluded by FlashComboWindow even for PVP skill IDs.
            if (path, origin) != ("skillflow/skilla/bingnv_skilla03_fire_pifu02", "skillflow/pve/bingnv_skilla03_fire"):
                raise ValueError((path, origin))
            print("excluded PVE template", path)
    print(len(graphs), "graphs", len(bases), "approved paths", skins, "linked templates")
    output = """// Generated by tools/export_flash_policy.py
namespace WemobaLan
{
    internal static class WemobaFlashPolicy
    {
        internal const int A1 = 1, A2 = 2, A3 = 3, B = 4, C = 5, Hook = 6;

        internal static int Tier(int skillId)
        {
            switch (skillId)
            {
""" + "\n".join(cases) + """
                default: return 0;
            }
        }
    }
}
"""
    (ROOT / "client-patch/runtime/WemobaFlashPolicy.generated.cs").write_text(output)


if __name__ == "__main__":
    main()
