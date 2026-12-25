#!/usr/bin/env python3
"""
audit_desync_taint.py - Fast (< 5s) interprocedural static taint & determinism boundary scanner
backed directly by WeMOBA's raw IL cross-reference database (wemoba-lan/ref-xref.sqlite).

Capabilities:
  1. Automatic extraction of already-patched target methods from WemobaPatcher.cs
     (classifying findings as PATCHED vs UNPATCHED without hardcoding historical bug names).
  2. Bounded polymorphic virtual-dispatch (`callvirt` / `ldvirtftn`, <= 32 overrides) + compiler closure
     linking on top of raw `types`, `methods`, `fields`, `call_refs`, and `field_refs` IL tables.
  3. Four interprocedural BFS determinism boundary violation queries (default max_depth=6):
     - R1_RENDER_WRITE_AUTH      : Render/UI/HUD/Input/JoyStick/Picker/Camera/Indicator/Trigger -> Authoritative battle state write
     - R2_LOGIC_READ_NONDET      : MAMI_Logic / Moba.Skill / Moba.Battle* / Moba.AI* logic update -> Wall-clock / Render Transform / Visibility / Engine RNG
     - R3_LOCAL_ASYM_WRITE_AUTH  : Local player/team/slot asymmetric check -> Authoritative battle state write in same method or downstream
     - R4_SKILL_GRAPHIC_MUTATION : Moba.Skill.* OnGraphicUpate* -> Skill logic port (NodeOutPoint::Go) or authoritative state mutation
  4. CLI modes: human-readable concise report (default), --json, --only-unpatched, --max-depth, --top.
"""

import argparse
from collections import defaultdict, deque
import json
import os
import re
import sqlite3
import subprocess
import sys
import time
from typing import Any, Dict, List, Optional, Sequence, Set, Tuple


TOOLS_DIR = os.path.dirname(os.path.abspath(__file__))
WEMOBA_LAN_ROOT = os.path.dirname(TOOLS_DIR)
DEFAULT_DB_PATH = os.path.join(WEMOBA_LAN_ROOT, "ref-xref.sqlite")
DEFAULT_PATCHER_PATH = os.path.join(WEMOBA_LAN_ROOT, "client-patch", "patcher", "WemobaPatcher.cs")
MAX_POLY_OVERRIDES = 32


# ---------------------------------------------------------------------------
# 1. Source Line Locator (lazy, cached only for reported findings)
# ---------------------------------------------------------------------------

class CsLineResolver:
    def __init__(self, repo_root: str) -> None:
        self.repo_root = repo_root
        self._file_cache: Dict[str, Optional[List[str]]] = {}

    def _get_lines(self, cs_rel_path: str) -> Optional[List[str]]:
        if not cs_rel_path:
            return None
        if cs_rel_path in self._file_cache:
            return self._file_cache[cs_rel_path]
        full = os.path.join(self.repo_root, cs_rel_path)
        if not os.path.isfile(full):
            self._file_cache[cs_rel_path] = None
            return None
        try:
            with open(full, "r", encoding="utf-8", errors="replace") as f:
                lines = f.readlines()
            self._file_cache[cs_rel_path] = lines
            return lines
        except OSError:
            self._file_cache[cs_rel_path] = None
            return None

    def locate(self, cs_rel_path: str, method_name: str, enclosing_method: str = "", needle: str = "") -> Optional[int]:
        lines = _get_lines if False else self._get_lines(cs_rel_path)
        if not lines:
            return None
        scope = enclosing_method or method_name
        start_idx = 0
        end_idx = len(lines)
        if scope and scope not in (".ctor", ".cctor"):
            clean_m = scope[4:] if scope.startswith(("get_", "set_")) else scope
            decl_pat = re.compile(r"\b" + re.escape(clean_m) + r"\s*(\(|<|\{|$)")
            for i, line in enumerate(lines):
                s = line.lstrip()
                if s.startswith(("//", "/*", "*")):
                    continue
                if any(
                    kw in s
                    for kw in (
                        "public ",
                        "private ",
                        "protected ",
                        "internal ",
                        "virtual ",
                        "override ",
                        "static ",
                        "void ",
                        "bool ",
                        "int ",
                        "float ",
                        "IEnumerator ",
                    )
                ) and decl_pat.search(s):
                    start_idx = i
                    brace_depth = 0
                    entered = False
                    for j in range(i, min(len(lines), i + 600)):
                        for ch in lines[j]:
                            if ch == "{":
                                brace_depth += 1
                                entered = True
                            elif ch == "}":
                                brace_depth -= 1
                        if entered and brace_depth <= 0:
                            end_idx = j + 1
                            break
                    break

        if needle:
            clean_n = needle[4:] if needle.startswith(("get_", "set_")) else needle
            for idx in range(start_idx, end_idx):
                if clean_n in lines[idx] or needle in lines[idx]:
                    return idx + 1
        return (start_idx + 1) if start_idx > 0 else 1


# ---------------------------------------------------------------------------
# 2. Automatic WemobaPatcher.cs Whitelist Parser
# ---------------------------------------------------------------------------

_NON_PATCH_PATCHER_HELPERS = {
    "PromoteVisibility",
    "MakeTypeAndMembersPublic",
    "SanitizeConstantlessLiteralsForMcs",
    "VerifyNotSerializedOnPromotedFields",
    "CollectFieldsRecursive",
    "ResolveTypeSupportingNested",
    "FindTypeSupportingNested",
    "CollectPatcherAbiAndSymbols",
    "ScanTypeInstructionsForRuntimeSymbols",
    "VerifyHotfixAbiAgainstRuntimeModule",
    "VerifyHotfixAbiCli",
    "MarkRuntimeReferencingMethodsNoInlining",
    "IsTypePublicChain",
    "ResolveRuntimeTypeDef",
    "DumpEmbeddedResource",
    "RunPrepare",
}

_ENTRY_INTERCEPT_API_RE = re.compile(
    r"\b(?:PrependBoolInterceptVoid|PrependTriStateBoolOverride|PrependTriStateIntOverride|"
    r"PrependNonNegIntOverride|PrependSentinelIntOverride|SetReturnVoid|SetReturnConstInt|"
    r"SetReturnArg0|ForwardInstanceVoidTo)\s*\(\s*(?:mod\s*,\s*)?(\w+)"
)


class PatchWhitelist:
    def __init__(self) -> None:
        self.entry_intercepted_specs: Set[Tuple[str, str]] = set()
        self.site_patched_specs: Set[Tuple[str, str]] = set()
        self.whole_type_clock_specs: Set[str] = set()
        self.random_ctor_type_specs: Set[str] = set()
        self.unity_range_type_specs: Set[str] = set()
        self.switch_dist_type_specs: Set[str] = set()

        self.entry_intercepted_mids: Set[int] = set()
        self.site_patched_mids: Set[int] = set()
        self.all_patched_mids: Set[int] = set()

    @staticmethod
    def from_patcher_cs(patcher_path: str) -> "PatchWhitelist":
        wl = PatchWhitelist()
        if not os.path.isfile(patcher_path):
            return wl
        with open(patcher_path, "r", encoding="utf-8") as f:
            code = f.read()

        blocks = re.split(r"\n\s*private static ", code)
        for blk in blocks[1:]:
            m_hdr = re.match(r"(?:[\w<>.\[\]]+)\s+(\w+)\s*\(", blk)
            if not m_hdr:
                continue
            helper_name = m_hdr.group(1)
            if helper_name in _NON_PATCH_PATCHER_HELPERS:
                continue

            arr_vars: Dict[str, List[str]] = {}
            for m_arr in re.finditer(r"string\[\]\s+(\w+)\s*=\s*new\s+string\[\]\s*\{([^}]*)\}", blk):
                items = re.findall(r'"([^"]+)"', m_arr.group(2))
                if items:
                    arr_vars[m_arr.group(1)] = items

            for m_arr2 in re.finditer(r"string\[\]\[\]\s+(\w+)\s*=\s*new\s+string\[\]\[\]\s*\{(.*?)\};", blk, re.S):
                tuples = re.findall(r'new\s+string\[\]\s*\{\s*"([^"]+)"\s*,\s*"([^"]+)"', m_arr2.group(2))
                for t_str, m_str in tuples:
                    wl.site_patched_specs.add((t_str, m_str))

            loop_var_types: Dict[str, List[str]] = {}
            for m_fe in re.finditer(
                r"foreach\s*\(\s*string\s+(\w+)\s+in\s+(?:(\w+)|new\s+string\[\]\s*\{([^}]*)\})\s*\)", blk
            ):
                lvar, arr_ref, inline_items = m_fe.group(1), m_fe.group(2), m_fe.group(3)
                if arr_ref and arr_ref in arr_vars:
                    loop_var_types[lvar] = arr_vars[arr_ref]
                elif inline_items:
                    loop_var_types[lvar] = re.findall(r'"([^"]+)"', inline_items)

            var_types: Dict[str, List[str]] = {}
            for m_idx in re.finditer(
                r"TypeDefinition\s+(\w+)\s*=\s*(?:RequireType|ResolveTypeSupportingNested)\(\s*mod\s*,\s*(\w+)\[\w+\]\s*\)",
                blk,
            ):
                if m_idx.group(2) in arr_vars:
                    var_types[m_idx.group(1)] = list(arr_vars[m_idx.group(2)])

            for m_td in re.finditer(
                r"TypeDefinition\s+(\w+)\s*=\s*(?:RequireType|ResolveTypeSupportingNested|FindTypeSupportingNested)\(\s*mod\s*,\s*(?:\"([^\"]+)\"|(\w+))\s*\)",
                blk,
            ):
                vname, lit_t, ref_v = m_td.group(1), m_td.group(2), m_td.group(3)
                if lit_t:
                    var_types.setdefault(vname, []).append(lit_t)
                elif ref_v and ref_v in loop_var_types:
                    var_types.setdefault(vname, []).extend(loop_var_types[ref_v])

            for m_td2 in re.finditer(r'TypeDefinition\s+(\w+)\s*=\s*mod\.GetType\(\s*"([^"]+)"\s*\)', blk):
                var_types.setdefault(m_td2.group(1), []).append(m_td2.group(2))

            md_vars: Dict[str, List[Tuple[str, str]]] = {}

            for line in blk.splitlines():
                s = line.strip()
                if not s or s.startswith("//"):
                    continue
                if re.match(r"MethodReference\s+\w+\s*=\s*(?:RequireMethod|FindMethod)", s):
                    continue

                is_inline_entry = bool(
                    re.search(
                        r"\b(?:PrependBoolInterceptVoid|PrependTriStateBoolOverride|PrependTriStateIntOverride|"
                        r"PrependNonNegIntOverride|PrependSentinelIntOverride|SetReturnVoid|SetReturnConstInt|"
                        r"SetReturnArg0|ForwardInstanceVoidTo)\s*\(",
                        s,
                    )
                )

                for m_inl in re.finditer(
                    r"(?:RequireMethod|FindMethod|RequireMethodByFirstParam)\(\s*(?:RequireType|ResolveTypeSupportingNested)\(\s*mod\s*,\s*\"([^\"]+)\"\s*\)\s*,\s*(?:\"([^\"]+)\"|(\w+))",
                    s,
                ):
                    t_lit, m_lit, m_var = m_inl.group(1), m_inl.group(2), m_inl.group(3)
                    pairs: List[Tuple[str, str]] = []
                    if m_lit:
                        pairs.append((t_lit, m_lit))
                    elif m_var and m_var in loop_var_types:
                        pairs.extend((t_lit, mv) for mv in loop_var_types[m_var])
                    m_assign = re.match(r"MethodDefinition\s+(\w+)\s*=", s)
                    if m_assign:
                        md_vars.setdefault(m_assign.group(1), []).extend(pairs)
                    for pair in pairs:
                        if is_inline_entry:
                            wl.entry_intercepted_specs.add(pair)
                        else:
                            wl.site_patched_specs.add(pair)

                for m_vm in re.finditer(
                    r"(?:RequireMethod|FindMethod|RequireMethodByFirstParam)\(\s*(\w+)\s*,\s*(?:\"([^\"]+)\"|(\w+)(?:\[\w+\])?)",
                    s,
                ):
                    t_var, m_lit, m_var = m_vm.group(1), m_vm.group(2), m_vm.group(3)
                    t_list = var_types.get(t_var, [])
                    if not t_list:
                        continue
                    pairs = []
                    if m_lit:
                        pairs.extend((tv, m_lit) for tv in t_list)
                    elif m_var:
                        m_cands = loop_var_types.get(m_var) or arr_vars.get(m_var) or []
                        pairs.extend((tv, mv) for tv in t_list for mv in m_cands)
                    m_assign = re.match(r"MethodDefinition\s+(\w+)\s*=", s)
                    if m_assign:
                        md_vars.setdefault(m_assign.group(1), []).extend(pairs)
                    for pair in pairs:
                        if is_inline_entry:
                            wl.entry_intercepted_specs.add(pair)
                        else:
                            wl.site_patched_specs.add(pair)

            for m_ei in _ENTRY_INTERCEPT_API_RE.finditer(blk):
                v = m_ei.group(1)
                for pair in md_vars.get(v, []):
                    wl.entry_intercepted_specs.add(pair)

            for m_clr in re.finditer(r"\b(\w+)\.Body\.Instructions\.Clear\(\)", blk):
                v = m_clr.group(1)
                for pair in md_vars.get(v, []):
                    wl.entry_intercepted_specs.add(pair)

            for v, pairs in md_vars.items():
                if re.search(rf"\b{re.escape(v)}\.Body\.Instructions\[0\]", blk) and re.search(
                    r"OpCodes\.Ret", blk
                ):
                    for pair in pairs:
                        wl.entry_intercepted_specs.add(pair)

            for m_fm in re.finditer(r"foreach\s*\(\s*MethodDefinition\s+(\w+)\s+in\s+(\w+)\.Methods\s*\)\s*\{", blk):
                mvar, tvar = m_fm.group(1), m_fm.group(2)
                t_list = var_types.get(tvar, [])
                if not t_list:
                    continue
                sub = blk[m_fm.end() : m_fm.end() + 550]
                name_checks = re.findall(rf'\b{re.escape(mvar)}\.Name\s*==\s*"([^"]+)"', sub)
                if name_checks:
                    for tv in t_list:
                        for nc in name_checks:
                            wl.site_patched_specs.add((tv, nc))
                elif "ReplaceServerTimeCurrentTimeCalls" in sub or "ReplaceTimeGetTimeCalls" in sub:
                    for tv in t_list:
                        wl.whole_type_clock_specs.add(tv)

            for m_rc in re.finditer(r"ReplaceParameterlessSystemRandomCtorsInType\(\s*(\w+)\s*,", blk):
                for tv in var_types.get(m_rc.group(1), []):
                    wl.random_ctor_type_specs.add(tv)

            for m_ur in re.finditer(r"ReplaceUnityRandomRangeIntInType\(\s*(\w+)\s*,", blk):
                for tv in var_types.get(m_ur.group(1), []):
                    wl.unity_range_type_specs.add(tv)

            for m_sd in re.finditer(r"ReplaceIsSwitchByDistFieldReadsInType\(\s*(\w+)\s*,", blk):
                for tv in var_types.get(m_sd.group(1), []):
                    wl.switch_dist_type_specs.add(tv)

            for m_nt in re.finditer(
                r'foreach\s*\(\s*TypeDefinition\s+\w+\s+in\s+(\w+)\.NestedTypes\s*\)\s*\{[^}]*StartsWith\(\s*"<([^>]+)>"\s*\)',
                blk,
            ):
                for tv in var_types.get(m_nt.group(1), []):
                    wl.entry_intercepted_specs.add((tv, m_nt.group(2)))

        wl.site_patched_specs -= wl.entry_intercepted_specs
        return wl

    def bind_to_db(
        self,
        methods_by_id: Dict[int, Dict[str, Any]],
        methods_by_full_type_name: Dict[Tuple[str, str], List[int]],
        methods_by_root_enclosing: Dict[Tuple[str, str], List[int]],
        call_edges_raw: Dict[int, List[Tuple[Optional[int], str, str, int, str]]],
        field_reads_by_caller: Dict[int, Set[Tuple[str, str]]],
    ) -> None:
        def resolve_type_candidates(tspec: str) -> List[str]:
            if "." in tspec:
                return [tspec]
            return [tspec, "Moba." + tspec]

        def resolve_pair(tspec: str, mname: str) -> List[int]:
            out: List[int] = []
            for tc in resolve_type_candidates(tspec):
                out.extend(methods_by_full_type_name.get((tc, mname), []))
                short_root = tc.split(".")[-1].split("/")[0]
                out.extend(methods_by_root_enclosing.get((short_root, mname), []))
            return out

        for tspec, mname in self.entry_intercepted_specs:
            for mid in resolve_pair(tspec, mname):
                self.entry_intercepted_mids.add(mid)

        for tspec, mname in self.site_patched_specs:
            for mid in resolve_pair(tspec, mname):
                if mid not in self.entry_intercepted_mids:
                    self.site_patched_mids.add(mid)

        clock_types = {tc for ts in self.whole_type_clock_specs for tc in resolve_type_candidates(ts)}
        rand_ctor_types = {tc for ts in self.random_ctor_type_specs for tc in resolve_type_candidates(ts)}
        unity_range_types = {tc for ts in self.unity_range_type_specs for tc in resolve_type_candidates(ts)}
        switch_dist_types = {tc for ts in self.switch_dist_type_specs for tc in resolve_type_candidates(ts)}

        for mid, m in methods_by_id.items():
            tfull = m["type_full_name"]
            root_prefix = tfull.split("/")[0]
            calls = call_edges_raw.get(mid, [])
            if tfull in clock_types or root_prefix in clock_types:
                if any(
                    (ct == "ServerTime" and cn == "get_CurrentTime")
                    or (ct == "UnityEngine.Time" and cn == "get_time")
                    for (_, ct, cn, _, _) in calls
                ):
                    self.site_patched_mids.add(mid)
            if tfull in rand_ctor_types or root_prefix in rand_ctor_types:
                if any(ct == "System.Random" and cn == ".ctor" for (_, ct, cn, _, _) in calls):
                    self.site_patched_mids.add(mid)
            if tfull in unity_range_types or root_prefix in unity_range_types:
                if any(ct == "UnityEngine.Random" and cn == "Range" for (_, ct, cn, _, _) in calls):
                    self.site_patched_mids.add(mid)
            if tfull in switch_dist_types or root_prefix in switch_dist_types:
                if ("SkillHandlerMgr", "isSwitchByDist") in field_reads_by_caller.get(mid, set()):
                    self.site_patched_mids.add(mid)

        self.site_patched_mids -= self.entry_intercepted_mids
        self.all_patched_mids = self.entry_intercepted_mids | self.site_patched_mids


# ---------------------------------------------------------------------------
# 3. Domain Specifications for Rules 1..4 (Zero Hardcoded Benchmark Names!)
# ---------------------------------------------------------------------------

LOGIC_LOOP_BOUNDARY_METHODS = {
    "OnLogicUpdate",
    "DoLogicUpdate",
    "GameOverLogicUpdate",
    "LogicUpdate",
    "FrameTick",
    "BeforeFrameTick",
    "GrassMarkTick",
    "OnFrame",
    "OnFrameUpdate",
    "OnFrameUpdateFly",
    "OnFrameUpdateBack",
    "OnFrameUpdateWaitRsp",
    "OnFrameUpdateDisappear",
    "OnFrameUpdateEndWait",
    "FlyStateFrameUpdate",
    "FrameFixedUpdate",
    "UpdateLogic",
    "DoLogicFrame",
    "HalveFramTick",
    "HalveFramTick2",
    "HandleInput",
}

LOCKSTEP_CMD_BOUNDARY_TYPES = {
    "Moba.BattleInputHander",
    "Moba.BattleInputCollection",
    "Moba.BattleInput",
}

LIFECYCLE_INIT_TEARDOWN_METHODS = {
    "Awake",
    "Start",
    "OnInit",
    "Init",
    "InitBattle",
    "BeginCreateBattle",
    "CreateBattle",
    "CreateActor",
    "DeInit",
    "OnDeInit",
    "UnInit",
    "Release",
    "Destroy",
    "OnDestroy",
    "Clear",
    "OnBeforePushPool",
    "OnReset",
    "OnReuseInit",
}

RENDER_CALLBACK_METHOD_NAMES = {
    "Update",
    "LateUpdate",
    "OnUpdate",
    "OnLateUpdate",
    "OnGraphicUpate",
    "OnGraphicUpdate",
    "GraphicUpdate",
    "OnGraphicUpateBack",
    "OnGraphicUpateFly",
    "FlyStateGraphicUpdate",
    "DoGraphicUpdate",
    "GameOverGraphicUpdate",
    "SF_GraphicUpdate",
    "OnTriggerEnter",
    "OnTriggerExit",
    "OnTriggerStay",
    "OnCollisionEnter",
    "OnCollisionExit",
    "OnCollisionStay",
}

UI_INTERACTION_METHOD_NAMES = {
    "OnClick",
    "OnDoubleClick",
    "OnPress",
    "OnPressDown",
    "OnPressUp",
    "OnDrag",
    "OnDragStart",
    "OnDragEnd",
    "OnDragOver",
    "OnDragOut",
    "OnFingerDown",
    "OnFingerUp",
    "OnFingerMove",
    "OnTap",
    "OnLongPress",
    "OnJoystickMove",
    "OnJoystickMoveStart",
    "OnJoystickMoveEnd",
}

READONLY_STRUCT_CALLEES = {
    "ToFloat",
    "ToVector3",
    "ToVector2",
    "ToString",
    "GetHashCode",
    "Equals",
    "get_magnitude",
    "get_sqrMagnitude",
    "get_normalized",
    "get_x",
    "get_y",
    "get_z",
}

CORE_AUTH_EXACT_FIELDS: Set[Tuple[str, str]] = {
    ("Moba.OperationMgr", "currOperation"),
    ("Moba.PlayerOperation", "skill"),
    ("Moba.PlayerOperation", "targetPosition"),
    ("Moba.PlayerOperation", "isAutoCast"),
    ("Moba.PlayerOperation", "canSeekTarget"),
    ("Moba.PlayerOperation", "bloodPriority"),
    ("Moba.PlayerOperation", "distancePriority"),
    ("Moba.PlayerOperation", "singleClick"),
    ("Moba.BattleActor", "curAim"),
    ("Moba.BattleActor", "lastSelAim"),
    ("Moba.BattleActor", "lastSelCount"),
    ("Moba.BattleActor", "mTargetList"),
    ("Moba.BattleActor/TargetInfo", "_bIsUsed"),
    ("Moba.BattleActor/TargetInfo", "selectedTime"),
    ("Moba.BattleActor/TargetInfo", "mActorInfo"),
    ("MAMI_Logic.LogicTransform", "position"),
    ("MAMI_Logic.LogicTransform", "faceToD4"),
    ("Moba.BattleActor", "isCmdMoving"),
    ("Moba.BattleActor", "isCtrlByExternal"),
    ("Moba.BattleActor", "isLockMoveDir"),
    ("Moba.BattleActor", "skillInMove"),
    ("MAMI_Logic.ActorAttribute", "mAttr"),
    ("MAMI_Logic.ActorAttribute", "bIsDead"),
    ("MAMI_Logic.ActorAttribute", "bIsReborn"),
    ("MAMI_Logic.ActorAttribute", "bIsDyingSkill"),
    ("MAMI_Logic.ActorAttribute", "mSetMoveSpeed"),
    ("MAMI_Logic.ActorAttribute", "mStateMgr"),
    ("MAMI_Logic.ActorInfo", "gold"),
    ("MAMI_Logic.ActorInfo", "consumeMoney"),
    ("MAMI_Logic.ActorInfo", "mAllMoney"),
    ("MAMI_Logic.ActorInfo", "OriginMP"),
    ("MAMI_Logic.ActorInfo", "attLv"),
    ("MAMI_Logic.ActorInfo", "attakPowerMulti"),
    ("MAMI_Logic.ActorInfo", "AILVLRatio"),
    ("MAMI_Logic.ActorInfo", "god"),
    ("MAMI_Logic.ActorInfo", "iEyeSight"),
    ("MAMI_Logic.ActorInfo", "isForgetMe"),
    ("MAMI_Logic.ActorInfo", "lastDeadTime"),
    ("MAMI_Logic.ActorBehavior", "bDead"),
    ("MAMI_Logic.ActorBehavior", "bKillSelf"),
    ("MAMI_Logic.ActorBehavior", "iStiffFrames"),
    ("MAMI_Logic.ActorBehavior", "mDieReason"),
    ("Moba.BattleActor", "firing"),
    ("Moba.BattleActor", "hasRebornBuff"),
    ("Moba.BattleActor", "iDmg"),
    ("Moba.BattleActor", "dmgcri"),
    ("Moba.BattleActor", "isAttackCrit"),
    ("Moba.BattleActor", "magecoe"),
    ("Moba.BattleActor", "noMagicHurt"),
    ("Moba.BattleActor", "normalAttDist"),
    ("Moba.BattleActor", "m_bPassiveAI"),
    ("Moba.BattleActor", "m_bPVPMobaHostAI"),
    ("Moba.BattleActor", "randomNum"),
    ("Moba.Grass.ActorGrassInfo", "mTriggerId"),
    ("Moba.Grass.ActorGrassInfo", "mGrassMap"),
    ("MAMI_Logic.HideController", "sendAI"),
    ("Moba.AISystem", "isDownMoved"),
    ("Moba.Skill.SkillVar", "transform"),
}


def is_authoritative_sink_call(callee_type: str, callee_name: str) -> Optional[str]:
    if callee_type == "MAMI_Logic.ActorAttribute":
        if (
            callee_name.startswith(("SetAttr", "IncAttr"))
            or callee_name in ("SetHookAttrValue", "SetState", "SetStateBy", "AddHookNode", "DelHookNode")
        ):
            return f"Call:{callee_type}::{callee_name}"
    elif callee_type == "Moba.BattleActor":
        if callee_name in ("SetActorPosition", "set_LastSelAim", "OnAILockTargetCmdTarget"):
            return f"Call:{callee_type}::{callee_name}"
    elif callee_type == "Moba.BattleActorPicker":
        if callee_name in ("SetTarget", "ResetTargetList", "ResetTargetListUsed"):
            return f"Call:{callee_type}::{callee_name}"
    elif callee_type == "Moba.BattleActor/TargetInfo":
        if callee_name == "set_bIsUsed":
            return f"Call:{callee_type}::{callee_name}"
    elif callee_type == "MAMI_Logic.ActorBehavior":
        if callee_name in (
            "SetTransform",
            "SetDead",
            "PureDead",
            "DealWithZeroHp",
            "Addbuff",
            "AddBuffImp",
            "AddBuffWithPos",
            "RemoveBuff",
            "ClearBuff",
            "CleanUpAllBuff",
            "SkillJiaXue",
        ):
            return f"Call:{callee_type}::{callee_name}"
    elif callee_type == "Moba.Grass.ActorGrassInfo":
        if callee_name in ("EnterGrass", "ExitGrass", "CleanGrass"):
            return f"Call:{callee_type}::{callee_name}"
    elif callee_type == "Moba.Skill.NodeOutPoint":
        if callee_name == "Go":
            return f"Call:{callee_type}::{callee_name}"
    elif callee_type in ("Moba.Skill.SkillVar", "Moba.Skill.SkillVarDomain"):
        if callee_name in ("SetVar", "SetVarNoCreate", "AddVar"):
            return f"Call:{callee_type}::{callee_name}"
    return None


def is_authoritative_field_write(owner_type: str, field_name: str) -> bool:
    if (owner_type, field_name) in CORE_AUTH_EXACT_FIELDS:
        return True
    if owner_type in ("MAMI_Logic.Buff", "MAMI_Logic.BuffEffect") and field_name in (
        "bFinished",
        "iLayer",
        "fTime",
        "timeCounter",
    ):
        return True
    if owner_type.startswith("Moba.Move.") and field_name in (
        "m_TargetPos",
        "m_CurPos",
        "m_Speed",
        "m_bMoving",
        "position",
    ):
        return True
    if owner_type == "Moba.Skill.POS_ROT_INFO" and field_name in ("pos", "dir", "bValid"):
        return True
    return False


RULE2_TIME_METHODS = {
    "get_deltaTime",
    "get_time",
    "get_realtimeSinceStartup",
    "get_frameCount",
    "get_fixedTime",
    "get_unscaledTime",
    "get_unscaledDeltaTime",
    "get_smoothDeltaTime",
    "get_timeSinceLevelLoad",
}


def classify_rule2_nondet_call(callee_type: str, callee_name: str) -> Optional[str]:
    if callee_type == "UnityEngine.Time" and callee_name in RULE2_TIME_METHODS:
        return f"Time:{callee_type}::{callee_name}"
    if callee_type in ("ServerTime", "MAMI.ServerTime") and callee_name == "get_CurrentTime":
        return "Time:ServerTime::get_CurrentTime"
    if callee_type == "UnityEngine.Transform" and callee_name in (
        "get_position",
        "get_localPosition",
        "get_rotation",
        "get_forward",
    ):
        return f"RenderTrans:{callee_type}::{callee_name}"
    if callee_type == "ActorMovement" and callee_name == "GetTrans":
        return "RenderTrans:ActorMovement::GetTrans"
    if callee_type == "MAMI_Logic.ActorInfo" and callee_name == "get_sceneObjTransform":
        return "RenderTrans:MAMI_Logic.ActorInfo::get_sceneObjTransform"
    if callee_type == "Mediator" and callee_name in ("IsVisible", "get_IsVisible"):
        return "CameraVis:Mediator::IsVisible(V.M.IsVisible)"
    if callee_type == "Moba.Skill.LineEffect" and callee_name in ("IsVisible", "get_IsVisible"):
        return "CameraVis:Moba.Skill.LineEffect::IsVisible(V.M.IsVisible)"
    if callee_type == "UnityEngine.NavMesh" and callee_name in (
        "SamplePosition",
        "Raycast",
    ):
        return f"NavMesh:{callee_type}::{callee_name}"
    if callee_type == "UnityEngine.Random" and callee_name in (
        "Range",
        "get_value",
        "get_insideUnitCircle",
        "get_insideUnitSphere",
        "get_onUnitSphere",
    ):
        return f"EngineRNG:{callee_type}::{callee_name}"
    return None


RULE3_LOCAL_ASYM_CALLS: Set[Tuple[str, str]] = {
    ("Moba.BattleUitls", "GetOwnerControlledActor"),
    ("Moba.BattleUitls", "GetControlPlayer"),
    ("Moba.BattleUitls", "isPlayer"),
    ("Moba.BattleUitls", "IsPlayer"),
    ("Moba.BattleUitls", "IsPlayerTeam"),
    ("Moba.BattlePlayerManager", "GetControlPlayerId"),
    ("Moba.BattlePlayerManager", "GetControlPlayer"),
    ("Moba.PVCMobaBattle", "get_OwnerControlledActorID"),
    ("Moba.Battle", "GetPlayerTeam"),
    ("Moba.Battle", "IsInMyTeam"),
    ("Moba.BattleRecordSystem", "isPlayer"),
    ("Moba.BattleRecordSystem", "isPlayerTeam"),
    ("MAMI_Logic.BattleUtils", "IsActorInMyTeam"),
    ("MAMI.GameUIUtil", "isPlayer"),
    ("MAMI.GameUIUtil", "isMyTeam"),
    ("MAMI.GameUIUtil", "isMyTeamType"),
    ("Moba.BattleCreator", "IsLocalHero"),
}

RULE3_LOCAL_ASYM_FIELDS: Set[Tuple[str, str]] = {
    ("MAMI.GameContext", "battleTeamType"),
    ("MAMI.GameContext", "OwnerPlayerObjID"),
}


# ---------------------------------------------------------------------------
# 4. In-Memory Graph Loader & BFS Scanner
# ---------------------------------------------------------------------------

def extract_param_sig(sig: str) -> str:
    idx = sig.find("(")
    return sig[idx:] if idx >= 0 else "()"


def is_non_online_pvp_mode_only(type_full_name: str, method_name: str) -> bool:
    low = type_full_name.lower()
    if any(
        tok in low
        for tok in (
            "debug",
            "gizmo",
            "testscene",
            "editor",
            "replaybattle",
            "obbattle",
            "moba.ob.",
            "guidebattle",
            "battleguide",
            "sysguider",
            "xiaoshimei",
            "pvemainland",
            "pvesingle",
            "pverecord",
            "pvemoba",
            "story",
            "localarena18",
        )
    ):
        return True
    if "onDrawGizmos" in method_name or method_name == "OnGUI":
        return True
    return False


def is_ui_or_input_callback_type(type_full_name: str, base_type: str, method_sig: str = "") -> bool:
    if type_full_name in LOCKSTEP_CMD_BOUNDARY_TYPES or type_full_name.startswith("Moba.BattleInputArgs"):
        return False
    if type_full_name in ("MAMI_Logic.BattleInputUtl", "MAMI_Logic.DamageCalculator/Input", "Moba.BevNodeInputParam"):
        return False

    # Picker service class: only screen/camera raycast entry points (taking UnityEngine.Camera or screen Vector2)
    # are local UI touch callbacks; `(BattleActor, ...)` search/lock utilities are shared logic helpers!
    if type_full_name == "Moba.BattleActorPicker":
        if not method_sig:
            return False
        psig = extract_param_sig(method_sig)
        return ("UnityEngine.Camera" in psig) or ("UnityEngine.Vector2" in psig)

    short = type_full_name.split(".")[-1]
    if base_type in ("BaseUI", "GestureHandle", "FingerGestureBaseUI", "UIInput"):
        return True
    if any(
        kw in type_full_name
        for kw in (
            "BattleIndicator",
            "Indicator",
            "JoyStick",
            "Joystick",
            "Camera",
            "HUD",
            "Hud",
            "UI",
            "TapHandle",
            "PressHandle",
            "UpDownLock",
            "AdjustDirSpecialHandle",
            "SkillHandlerMgr",
            "SkillListCtrl",
            "EnemyListCtrl",
            "EnemyItem",
            "AllyHeroInfo",
        )
    ):
        if type_full_name.startswith("Moba.Skill.") and short not in ("IndicatorCtrl",):
            return False
        return True
    if short in ("PlaySkill", "EasyTouchInput", "FGInputProvider", "FGMouseInputProvider", "FGTouchInputProvider"):
        return True
    return False


def is_logic_domain_type(type_full_name: str) -> bool:
    if type_full_name.startswith(("MAMI_Logic.", "Moba.Skill.", "Moba.Move.", "Moba.Grass.")):
        return True
    if type_full_name.startswith(
        (
            "Moba.Battle",
            "Moba.AI",
            "Moba.ActorAI",
            "Moba.Bev",
            "Moba.PVC",
            "Moba.Pvc",
            "Moba.PlayerOperation",
            "Moba.AreaOperation",
            "Moba.DirOperation",
            "Moba.OperationMgr",
            "Moba.ShieldMgr",
            "Moba.WuDiMgr",
            "Moba.XSpaceMgr",
            "Moba.ABMgr.",
        )
    ):
        if type_full_name.startswith(("Moba.BattleIndicator", "Moba.BattleTips", "Moba.BattleResultEfx")):
            return False
        if "Debug" in type_full_name:
            return False
        return True
    return False


def is_rule2_logic_source_method(type_full_name: str, method_name: str) -> bool:
    if not is_logic_domain_type(type_full_name):
        return False
    if method_name in (".ctor", ".cctor") or method_name in RENDER_CALLBACK_METHOD_NAMES:
        return False
    if "Graphic" in method_name or method_name in ("OnGUI", "OnDrawGizmos", "DrawDebugPath"):
        return False
    if type_full_name == "Moba.BattleTimer" and method_name == "Update":
        return False
    if method_name in (
        "FrameTick",
        "BeforeFrameTick",
        "GrassMarkTick",
        "OnFrame",
        "OnFrameUpdate",
        "OnFrameUpdateFly",
        "OnFrameUpdateWaitRsp",
        "OnFrameUpdateDisappear",
        "OnFrameUpdateEndWait",
        "FlyStateFrameUpdate",
        "FrameFixedUpdate",
        "OnLogicUpdate",
        "DoLogicUpdate",
        "LogicUpdate",
        "OnFixedUpdate",
        "OnStart",
        "OnEnter",
        "OnLeave",
        "OnEnd",
        "Exit",
        "Run",
        "PlaySkill",
        "SetDead",
        "OnDead",
        "HurtCallback",
        "OnActorHit",
        "OnActorDie",
    ):
        return True
    if method_name.startswith(("_Do", "Do", "Handle", "Apply", "Execute", "Check", "Calc", "Process", "Trigger", "Init")):
        return True
    return False


SHARED_LOGIC_MUTATOR_METHODS: Set[Tuple[str, str]] = {
    ("Moba.BattleActorPicker", "SetTarget"),
    ("Moba.BattleActorPicker", "ResetTargetList"),
    ("Moba.BattleActorPicker", "ResetTargetListUsed"),
    ("Moba.BattleActorPicker", "TargetSearchByDistance"),
    ("Moba.Skill.MobaSkill", "PlaySkill"),
    ("MAMI_Logic.ActorBehavior", "SetDead"),
    ("MAMI_Logic.ActorBehavior", "HurtCallback"),
}


def compute_severity_score(
    rule_id: str,
    path_mids: Sequence[int],
    sink_desc: str,
    methods_by_id: Dict[int, Dict[str, Any]],
) -> Tuple[int, str]:
    src_m = methods_by_id[path_mids[0]]
    leaf_m = methods_by_id[path_mids[-1]]
    hops = len(path_mids) - 1

    if is_non_online_pvp_mode_only(src_m["type_full_name"], src_m["name"]) or is_non_online_pvp_mode_only(
        leaf_m["type_full_name"], leaf_m["name"]
    ):
        return (20 - min(hops, 6), "LOW (Non-Online-PVP / PVE-Guide-OB-Debug)")

    score = 75 - hops * 4

    if any(
        k in sink_desc
        for k in (
            "SetAttr",
            "IncAttr",
            "SetHookAttrValue",
            "mAttr",
            "Addbuff",
            "AddBuff",
            "RemoveBuff",
            "SetDead",
            "DealWithZeroHp",
            "NodeOutPoint::Go",
        )
    ):
        score += 18
    elif any(
        k in sink_desc
        for k in (
            "SetActorPosition",
            "LogicTransform::position",
            "LogicTransform::faceToD4",
            "SetTransform",
            "curAim",
            "currOperation",
            "PlayerOperation::",
            "mTargetList",
            "TargetInfo::",
            "SetTarget",
            "SkillVar",
            "EnterGrass",
            "ExitGrass",
        )
    ):
        score += 15
    elif any(k in sink_desc for k in ("get_deltaTime", "get_time", "GetTrans", "get_position", "Random::Range")):
        score += 12

    for m in (src_m, leaf_m):
        tf = m["type_full_name"]
        if tf.startswith(("Moba.Skill.", "MAMI_Logic.", "Moba.Battle", "Moba.PlayerOperation", "Moba.AreaOperation")):
            score += 4
        if any(
            k in tf
            for k in ("BattleIndicator", "JoyStick", "TapHandle", "LongPress", "UpDownLock", "AdjustDir", "Picker")
        ):
            score += 5

    score = max(1, min(99, score))
    tier = "CRITICAL" if score >= 85 else ("HIGH" if score >= 70 else ("MEDIUM" if score >= 50 else "LOW"))
    return score, tier


def run_audit(
    db_path: str,
    patcher_path: str,
    max_depth: int = 6,
    resolve_lines_top: int = 40,
    patched_dir: Optional[str] = None,
) -> Dict[str, Any]:
    t_start = time.perf_counter()

    if not os.path.isfile(db_path):
        raise FileNotFoundError(f"Database not found: {db_path}")

    uri = f"file:{os.path.abspath(db_path)}?mode=ro"
    conn = sqlite3.connect(uri, uri=True)
    cur = conn.cursor()

    # 1) Bulk load types, methods, call_refs, field_refs
    t_db0 = time.perf_counter()
    types_by_id: Dict[int, Tuple[str, str, str, str]] = {}
    base_type_by_full: Dict[str, str] = {}
    interfaces_by_full: Dict[str, List[str]] = {}
    for tid, full_name, base_type, ifaces, cs_path in cur.execute(
        "SELECT id, full_name, base_type, interfaces, cs_path FROM types"
    ).fetchall():
        types_by_id[tid] = (full_name, base_type, ifaces, cs_path)
        base_type_by_full[full_name] = base_type
        if ifaces:
            interfaces_by_full[full_name] = [x for x in ifaces.split(",") if x]

    methods_by_id: Dict[int, Dict[str, Any]] = {}
    methods_by_full_type_name: Dict[Tuple[str, str], List[int]] = defaultdict(list)
    methods_by_root_enclosing: Dict[Tuple[str, str], List[int]] = defaultdict(list)

    for mid, tid, tfull, tshort, rshort, name, enc, sig, attrs, il_size, cs_path in cur.execute(
        """
        SELECT id, type_id, type_full_name, type_short_name, root_type_short,
               name, enclosing_method, signature, attrs, il_size, cs_path
        FROM methods
        """
    ).fetchall():
        base_t = types_by_id.get(tid, ("", "", "", ""))[1]
        methods_by_id[mid] = {
            "id": mid,
            "type_id": tid,
            "type_full_name": tfull,
            "type_short_name": tshort,
            "root_type_short": rshort,
            "name": name,
            "enclosing_method": enc,
            "signature": sig,
            "param_sig": extract_param_sig(sig),
            "attrs": attrs,
            "il_size": il_size,
            "cs_path": cs_path,
            "base_type": base_t,
        }
        methods_by_full_type_name[(tfull, name)].append(mid)
        if enc:
            methods_by_root_enclosing[(rshort, enc)].append(mid)

    # Precompute MonoBehaviour inheritance & bounded virtual override map (base_mid -> [override_mids])
    def inherits_from(tfull: str, target_anc: str) -> bool:
        cur_t = tfull
        seen: Set[str] = set()
        while cur_t and cur_t not in seen:
            if cur_t == target_anc:
                return True
            seen.add(cur_t)
            cur_t = base_type_by_full.get(cur_t, "")
        return False

    monobehaviour_types: Set[str] = {
        tf for tf in base_type_by_full if inherits_from(tf, "UnityEngine.MonoBehaviour")
    }
    skill_node_types: Set[str] = {
        tf for tf in base_type_by_full if tf.startswith("Moba.Skill.") or inherits_from(tf, "Moba.Skill.SkillNode")
    }

    poly_overrides_by_slot: Dict[int, List[int]] = defaultdict(list)
    for mid, m in methods_by_id.items():
        if "virtual" not in m["attrs"] or m["il_size"] <= 2:
            continue
        mname = m["name"]
        psig = m["param_sig"]
        # Climb base_type + interfaces to register `mid` as a concrete override of ancestor virtual/interface slots
        q_anc: List[str] = []
        tfull = m["type_full_name"]
        bt = base_type_by_full.get(tfull, "")
        if bt:
            q_anc.append(bt)
        q_anc.extend(interfaces_by_full.get(tfull, ()))
        seen_anc: Set[str] = set()
        while q_anc:
            anc = q_anc.pop(0)
            if not anc or anc in seen_anc or anc.startswith(("System.", "UnityEngine.")):
                continue
            seen_anc.add(anc)
            for anc_mid in methods_by_full_type_name.get((anc, mname), ()):
                if anc_mid != mid and methods_by_id[anc_mid]["param_sig"] == psig:
                    poly_overrides_by_slot[anc_mid].append(mid)
            abt = base_type_by_full.get(anc, "")
            if abt:
                q_anc.append(abt)
            q_anc.extend(interfaces_by_full.get(anc, ()))

    adj: Dict[int, List[int]] = defaultdict(list)
    rev_adj: Dict[int, List[int]] = defaultdict(list)
    call_edges_raw: Dict[int, List[Tuple[Optional[int], str, str, int, str]]] = defaultdict(list)
    call_at_offset: Dict[Tuple[int, int], Tuple[str, str]] = {}
    total_call_refs = 0
    poly_edge_count = 0

    for caller_id, il_off, opcode, callee_id, callee_type, callee_name in cur.execute(
        "SELECT caller_method_id, il_offset, opcode, callee_method_id, callee_type, callee_name FROM call_refs"
    ).fetchall():
        total_call_refs += 1
        call_edges_raw[caller_id].append((callee_id, callee_type, callee_name, il_off, opcode))
        call_at_offset[(caller_id, il_off)] = (callee_type, callee_name)
        if callee_id is not None and callee_id != caller_id and callee_id in methods_by_id:
            adj[caller_id].append(callee_id)
            rev_adj[callee_id].append(caller_id)
            if opcode in ("callvirt", "ldvirtftn"):
                ovr = poly_overrides_by_slot.get(callee_id)
                if ovr and len(ovr) <= MAX_POLY_OVERRIDES:
                    for omid in ovr:
                        if omid != caller_id:
                            adj[caller_id].append(omid)
                            rev_adj[omid].append(caller_id)
                            poly_edge_count += 1

    closure_edge_count = 0
    for mid, m in methods_by_id.items():
        if not m["enclosing_method"] and m["name"] not in (".ctor", ".cctor"):
            closures = methods_by_root_enclosing.get((m["root_type_short"], m["name"]), [])
            for cid in closures:
                if cid != mid:
                    adj[mid].append(cid)
                    rev_adj[cid].append(mid)
                    closure_edge_count += 1

    for k, lst in list(adj.items()):
        if len(lst) > 1:
            adj[k] = list(dict.fromkeys(lst))

    # Load field_refs with 5-byte `ldflda` struct read-only filter
    direct_auth_sinks: Dict[int, List[Tuple[str, str]]] = defaultdict(list)
    field_reads_by_caller: Dict[int, Set[Tuple[str, str]]] = defaultdict(set)
    rule3_asym_triggers: Dict[int, List[str]] = defaultdict(list)
    total_field_refs = 0

    for caller_id, il_off, access_kind, owner_type, field_name in cur.execute(
        "SELECT caller_method_id, il_offset, access_kind, field_type_owner, field_name FROM field_refs"
    ).fetchall():
        total_field_refs += 1
        if access_kind == "read":
            field_reads_by_caller[caller_id].add((owner_type, field_name))
            if (owner_type, field_name) in RULE3_LOCAL_ASYM_FIELDS:
                rule3_asym_triggers[caller_id].append(f"FieldRead:{owner_type}::{field_name}")
            continue

        if access_kind not in ("write", "addr"):
            continue

        if not is_authoritative_field_write(owner_type, field_name):
            continue

        if access_kind == "addr":
            nxt = call_at_offset.get((caller_id, il_off + 5))
            if nxt is not None and nxt[1] in READONLY_STRUCT_CALLEES:
                continue

        sink_key = f"FieldWrite({access_kind}):{owner_type}::{field_name}"
        direct_auth_sinks[caller_id].append((sink_key, field_name))

    conn.close()
    t_db_ms = (time.perf_counter() - t_db0) * 1000.0

    # 2) Pre-index direct method-call sinks
    t_idx0 = time.perf_counter()
    direct_rule2_sinks: Dict[int, List[Tuple[str, str]]] = defaultdict(list)
    direct_rule4_extra_sinks: Dict[int, List[Tuple[str, str]]] = defaultdict(list)

    for caller_id, calls in call_edges_raw.items():
        for callee_id, ctype, cname, _, _ in calls:
            auth_sink = is_authoritative_sink_call(ctype, cname)
            if auth_sink:
                direct_auth_sinks[caller_id].append((auth_sink, cname))

            r2_sink = classify_rule2_nondet_call(ctype, cname)
            if r2_sink:
                direct_rule2_sinks[caller_id].append((r2_sink, cname))

            if (ctype, cname) in RULE3_LOCAL_ASYM_CALLS:
                rule3_asym_triggers[caller_id].append(f"Call:{ctype}::{cname}")

            if ctype == "Moba.Skill.SkillNode" and cname == "SetFinished":
                direct_rule4_extra_sinks[caller_id].append(("Call:Moba.Skill.SkillNode::SetFinished", "SetFinished"))
            elif cname == "GoFinish" and ctype.startswith("Moba.Skill."):
                direct_rule4_extra_sinks[caller_id].append((f"Call:{ctype}::GoFinish", "GoFinish"))

    for dmap in (direct_auth_sinks, direct_rule2_sinks, direct_rule4_extra_sinks):
        for mid in list(dmap.keys()):
            seen_s: Set[str] = set()
            uniq: List[Tuple[str, str]] = []
            for sk, nd in dmap[mid]:
                if sk not in seen_s:
                    seen_s.add(sk)
                    uniq.append((sk, nd))
            dmap[mid] = uniq

    for mid in list(rule3_asym_triggers.keys()):
        rule3_asym_triggers[mid] = list(dict.fromkeys(rule3_asym_triggers[mid]))

    # 3) Parse WemobaPatcher.cs whitelist & bind to method IDs
    whitelist = PatchWhitelist.from_patcher_cs(patcher_path)
    whitelist.bind_to_db(
        methods_by_id,
        methods_by_full_type_name,
        methods_by_root_enclosing,
        call_edges_raw,
        field_reads_by_caller,
    )

    t_idx_ms = (time.perf_counter() - t_idx0) * 1000.0

    # 4) Execute the 4 Interprocedural BFS Queries
    t_bfs0 = time.perf_counter()

    def format_method(mid: int) -> str:
        m = methods_by_id[mid]
        lbl = f"{m['type_full_name']}::{m['name']}"
        if m["enclosing_method"]:
            lbl += f" [in {m['root_type_short']}::{m['enclosing_method']}]"
        return lbl

    def is_rule1_blocked_callee(mid: int) -> bool:
        m = methods_by_id[mid]
        tf, mn = m["type_full_name"], m["name"]
        if mn in (".ctor", ".cctor"):
            return True
        if mn in LOGIC_LOOP_BOUNDARY_METHODS or mn in LIFECYCLE_INIT_TEARDOWN_METHODS:
            return True
        if tf in LOCKSTEP_CMD_BOUNDARY_TYPES or tf.startswith("Moba.BattleInputArgs"):
            return True
        if tf in ("Moba.Battle", "Moba.PVCMobaBattle", "Moba.LocalBattleDriver", "Moba.BattleDriver") and mn == "OnFixedUpdate":
            return True
        if tf in ("Moba.BattleCreator", "Moba.ArenaBattleCreator", "Moba.PVESingleBattleCreator"):
            return True
        if tf == "Moba.Battle" and mn.startswith("SendCmd_"):
            return True
        if tf == "Mediator" and mn in ("CreateLockInput", "CreatePickInput"):
            return True
        return False

    def is_rule1_patched(path: Sequence[int]) -> Tuple[bool, List[str]]:
        reasons: List[str] = []
        for idx, mid in enumerate(path):
            m = methods_by_id[mid]
            pair = (m["type_full_name"], m["name"])
            if mid in whitelist.entry_intercepted_mids:
                if pair not in SHARED_LOGIC_MUTATOR_METHODS:
                    reasons.append(f"ENTRY_INTERCEPT:{pair[0]}::{pair[1]}")
            elif mid in whitelist.site_patched_mids:
                if idx == 0 or pair not in SHARED_LOGIC_MUTATOR_METHODS:
                    reasons.append(f"SITE_PATCH:{pair[0]}::{pair[1]}")
        return (len(reasons) > 0), reasons

    def is_rule2_patched(path: Sequence[int]) -> Tuple[bool, List[str]]:
        reasons: List[str] = []
        for idx, mid in enumerate(path):
            m = methods_by_id[mid]
            lbl = f"{m['type_full_name']}::{m['name']}"
            if mid in whitelist.entry_intercepted_mids:
                reasons.append(f"ENTRY_INTERCEPT:{lbl}")
            elif idx == len(path) - 1 and mid in whitelist.site_patched_mids:
                reasons.append(f"SITE_PATCH:{lbl}")
        return (len(reasons) > 0), reasons

    def is_rule3_patched(path: Sequence[int]) -> Tuple[bool, List[str]]:
        reasons: List[str] = []
        src_mid = path[0]
        if src_mid in whitelist.all_patched_mids:
            m = methods_by_id[src_mid]
            kind = "ENTRY_INTERCEPT" if src_mid in whitelist.entry_intercepted_mids else "SITE_PATCH"
            reasons.append(f"{kind}:{m['type_full_name']}::{m['name']}")
        for mid in path[1:]:
            if mid in whitelist.entry_intercepted_mids:
                m = methods_by_id[mid]
                if (m["type_full_name"], m["name"]) not in SHARED_LOGIC_MUTATOR_METHODS:
                    reasons.append(f"ENTRY_INTERCEPT:{m['type_full_name']}::{m['name']}")
        return (len(reasons) > 0), reasons

    def is_rule4_patched(path: Sequence[int]) -> Tuple[bool, List[str]]:
        reasons: List[str] = []
        for mid in path:
            if mid in whitelist.all_patched_mids:
                m = methods_by_id[mid]
                kind = "ENTRY_INTERCEPT" if mid in whitelist.entry_intercepted_mids else "SITE_PATCH"
                reasons.append(f"{kind}:{m['type_full_name']}::{m['name']}")
        return (len(reasons) > 0), reasons

    findings_by_rule: Dict[str, List[Dict[str, Any]]] = {
        "R1_RENDER_WRITE_AUTH": [],
        "R2_LOGIC_READ_NONDET": [],
        "R3_LOCAL_ASYM_WRITE_AUTH": [],
        "R4_SKILL_GRAPHIC_MUTATION": [],
    }

    r1_candidate_set: Set[int] = set()
    r2_sources: List[int] = []
    r3_sources: List[int] = sorted(rule3_asym_triggers.keys())
    r4_sources: List[int] = []

    for mid, m in methods_by_id.items():
        if m["enclosing_method"]:
            continue
        tf, mn, bt, sig = m["type_full_name"], m["name"], m["base_type"], m["signature"]
        if mn in (".ctor", ".cctor"):
            continue

        if tf in skill_node_types and mn in ("OnGraphicUpate", "OnGraphicUpdate"):
            if tf != "Moba.Skill.SkillNode":
                r4_sources.append(mid)

        is_r1 = False
        if mn in RENDER_CALLBACK_METHOD_NAMES or mn in UI_INTERACTION_METHOD_NAMES:
            if not (tf in skill_node_types and ("GraphicUpate" in mn or "GraphicUpdate" in mn)):
                is_r1 = True
        elif is_ui_or_input_callback_type(tf, bt, sig):
            if mn not in LIFECYCLE_INIT_TEARDOWN_METHODS and (tf, mn) not in SHARED_LOGIC_MUTATOR_METHODS:
                is_r1 = True
        if is_r1 and not is_rule1_blocked_callee(mid):
            r1_candidate_set.add(mid)

        if is_rule2_logic_source_method(tf, mn):
            r2_sources.append(mid)

    # Filter out non-MonoBehaviour subordinate `Update(...)` methods whose incoming callers are exclusively
    # other Rule 1 `Update` candidates (so traversal starts at the true owning component/MonoBehaviour root
    # rather than skipping an upstream entry-intercepted owner!)
    r1_sources: List[int] = []
    for mid in sorted(r1_candidate_set):
        m = methods_by_id[mid]
        tf, mn = m["type_full_name"], m["name"]
        if mn in ("Update", "OnUpdate", "LateUpdate", "OnLateUpdate") and tf not in monobehaviour_types:
            inc = [
                c
                for c in rev_adj.get(mid, ())
                if methods_by_id[c]["type_full_name"] != tf
            ]
            if inc and all(c in r1_candidate_set for c in inc):
                # Keep as source ONLY if it is a top-level entity/buff component directly patched or owning logic
                # and not a subordinate leaf whose callers are already in r1_candidate_set, UNLESS its callers are generic containers (BattleTeam/ActorBuffMgr/Buff)
                if not any(
                    methods_by_id[c]["type_full_name"]
                    in ("Moba.LocalBattleDriver", "Moba.Battle", "Moba.BattleTeam", "Moba.ABMgr.ActorBuffMgr", "MAMI_Logic.Buff")
                    for c in inc
                ):
                    continue
        r1_sources.append(mid)

    GENERIC_CONTAINER_TYPES = {
        "Moba.LocalBattleDriver",
        "Moba.BattleDriver",
        "Moba.Battle",
        "Moba.PVCMobaBattle",
        "Moba.BattleTeam",
        "Moba.ABMgr.ActorBuffMgr",
        "MAMI_Logic.Buff",
        "Moba.Skill.SkillFlowMgr",
        "Moba.Skill.SkillFlow",
    }

    def bfs_collect(
        rule_id: str,
        sources: Sequence[int],
        sink_map: Dict[int, List[Tuple[str, str]]],
        patch_checker: Any,
        callee_blocker: Any,
        extra_meta_fn: Optional[Any] = None,
    ) -> None:
        best_by_key: Dict[Tuple[str, int, str], Dict[str, Any]] = {}

        for src_mid in sources:
            src_tf = methods_by_id[src_mid]["type_full_name"]
            # Skip generic top-level loop dispatchers in R1/R2 when individual components are already sources
            if rule_id in ("R1_RENDER_WRITE_AUTH", "R2_LOGIC_READ_NONDET") and src_tf in GENERIC_CONTAINER_TYPES:
                continue

            q: deque[Tuple[int, Tuple[int, ...]]] = deque([(src_mid, (src_mid,))])
            visited: Set[int] = {src_mid}

            while q:
                cur_mid, path = q.popleft()
                sinks_here = sink_map.get(cur_mid)
                if sinks_here:
                    patched, patch_reasons = patch_checker(path)
                    for sink_key, needle in sinks_here:
                        dedup_key = (src_tf, cur_mid, sink_key)
                        prev = best_by_key.get(dedup_key)
                        if prev is None or len(path) < len(prev["path_mids"]):
                            score, tier = compute_severity_score(rule_id, path, sink_key, methods_by_id)
                            rec: Dict[str, Any] = {
                                "rule": rule_id,
                                "status": "PATCHED" if patched else "UNPATCHED",
                                "patch_reasons": patch_reasons,
                                "severity_score": score,
                                "severity_tier": tier,
                                "hops": len(path) - 1,
                                "source": format_method(src_mid),
                                "leaf_site": format_method(cur_mid),
                                "sink": sink_key,
                                "sink_needle": needle,
                                "path_mids": list(path),
                                "chain": [format_method(x) for x in path] + [f"[{sink_key}]"],
                                "source_cs_path": methods_by_id[src_mid]["cs_path"],
                                "leaf_cs_path": methods_by_id[cur_mid]["cs_path"],
                            }
                            if extra_meta_fn is not None:
                                rec.update(extra_meta_fn(src_mid))
                            best_by_key[dedup_key] = rec

                cur_m = methods_by_id[cur_mid]
                if len(path) > 1 and (cur_m["type_full_name"], cur_m["name"]) in SHARED_LOGIC_MUTATOR_METHODS:
                    continue

                if len(path) - 1 >= max_depth:
                    continue

                for nxt_mid in adj.get(cur_mid, ()):
                    if nxt_mid in visited:
                        continue
                    if callee_blocker(nxt_mid):
                        continue
                    visited.add(nxt_mid)
                    q.append((nxt_mid, path + (nxt_mid,)))

        # Group by (source_root_type if R1/R3/R4 else leaf_mid, leaf_mid, sink, status)
        # For R2 (many logic callers reaching a single unpatched helper reading Time/GetTrans), group by (leaf_mid, sink, status)
        # For R1/R3/R4 (distinct UI/Render/Asym/SkillNode components triggering a shared mutator), preserve each distinct source component!
        canonical_map: Dict[Tuple[Any, ...], Dict[str, Any]] = {}
        for rec in best_by_key.values():
            src_root = methods_by_id[rec["path_mids"][0]]["type_full_name"].split("/")[0]
            leaf_mid = rec["path_mids"][-1]
            if rule_id == "R2_LOGIC_READ_NONDET":
                ck: Tuple[Any, ...] = (leaf_mid, rec["sink"], rec["status"])
            else:
                ck = (src_root, leaf_mid, rec["sink"], rec["status"])
            prev = canonical_map.get(ck)
            if prev is None or (rec["hops"], -rec["severity_score"], rec["source"]) < (
                prev["hops"],
                -prev["severity_score"],
                prev["source"],
            ):
                canonical_map[ck] = dict(rec, upstream_entry_count=1, sample_entries=[rec["source"]])
            else:
                prev["upstream_entry_count"] += 1
                if len(prev["sample_entries"]) < 5 and rec["source"] not in prev["sample_entries"]:
                    prev["sample_entries"].append(rec["source"])

        items = sorted(
            canonical_map.values(),
            key=lambda r: (-r["severity_score"], r["hops"], r["source"], r["sink"]),
        )
        findings_by_rule[rule_id] = items

    bfs_collect(
        "R1_RENDER_WRITE_AUTH",
        r1_sources,
        direct_auth_sinks,
        is_rule1_patched,
        is_rule1_blocked_callee,
    )

    def is_rule2_blocked_callee(mid: int) -> bool:
        m = methods_by_id[mid]
        tf, mn, sig = m["type_full_name"], m["name"], m["signature"]
        if mn in (".ctor", ".cctor") or mn in RENDER_CALLBACK_METHOD_NAMES:
            return True
        if "Graphic" in mn or mn in ("OnGUI", "OnDrawGizmos", "DrawDebugPath"):
            return True
        if is_ui_or_input_callback_type(tf, m["base_type"], sig):
            return True
        if tf in ("TipsMgr", "FmodMgr", "Moba.BattleTips", "HUDRoot", "Messenger", "MAMI.UIManager"):
            return True
        return False

    bfs_collect(
        "R2_LOGIC_READ_NONDET",
        r2_sources,
        direct_rule2_sinks,
        is_rule2_patched,
        is_rule2_blocked_callee,
    )

    r3_filtered_sources = [
        mid
        for mid in r3_sources
        if is_logic_domain_type(methods_by_id[mid]["type_full_name"])
        or methods_by_id[mid]["type_full_name"] in ("Moba.BattleIndicator", "Mediator", "UpDownLock")
    ]

    def is_rule3_blocked_callee(mid: int) -> bool:
        m = methods_by_id[mid]
        tf, mn, sig = m["type_full_name"], m["name"], m["signature"]
        if mn in (".ctor", ".cctor"):
            return True
        if tf in ("TipsMgr", "FmodMgr", "Moba.BattleTips", "HUDRoot", "Messenger", "MAMI.UIManager"):
            return True
        if is_ui_or_input_callback_type(tf, m["base_type"], sig) and tf != "Moba.BattleIndicator":
            return True
        return False

    bfs_collect(
        "R3_LOCAL_ASYM_WRITE_AUTH",
        r3_filtered_sources,
        direct_auth_sinks,
        is_rule3_patched,
        is_rule3_blocked_callee,
        extra_meta_fn=lambda smid: {"asym_checks": rule3_asym_triggers.get(smid, [])},
    )

    r4_sink_map: Dict[int, List[Tuple[str, str]]] = defaultdict(list)
    for mid, lst in direct_auth_sinks.items():
        r4_sink_map[mid].extend(lst)
    for mid, lst in direct_rule4_extra_sinks.items():
        r4_sink_map[mid].extend(lst)

    def is_rule4_blocked_callee(mid: int) -> bool:
        m = methods_by_id[mid]
        if m["name"] in (".ctor", ".cctor") or m["name"] in LOGIC_LOOP_BOUNDARY_METHODS:
            return True
        return False

    bfs_collect(
        "R4_SKILL_GRAPHIC_MUTATION",
        r4_sources,
        r4_sink_map,
        is_rule4_patched,
        is_rule4_blocked_callee,
    )

    t_bfs_ms = (time.perf_counter() - t_bfs0) * 1000.0

    # 5) Lazy file:line resolution
    t_line0 = time.perf_counter()
    resolver = CsLineResolver(WEMOBA_LAN_ROOT)
    for rule_id, items in findings_by_rule.items():
        unpatched_resolved = 0
        for idx, rec in enumerate(items):
            if idx < resolve_lines_top or (rec["status"] == "UNPATCHED" and unpatched_resolved < resolve_lines_top * 2):
                src_mid = rec["path_mids"][0]
                leaf_mid = rec["path_mids"][-1]
                sm = methods_by_id[src_mid]
                lm = methods_by_id[leaf_mid]
                s_line = resolver.locate(sm["cs_path"], sm["name"], sm["enclosing_method"])
                l_line = resolver.locate(lm["cs_path"], lm["name"], lm["enclosing_method"], rec["sink_needle"])
                rec["source_loc"] = f"{sm['cs_path']}:{s_line}" if (sm["cs_path"] and s_line) else (sm["cs_path"] or "(no .cs)")
                rec["leaf_loc"] = f"{lm['cs_path']}:{l_line}" if (lm["cs_path"] and l_line) else (lm["cs_path"] or "(no .cs)")
                if rec["status"] == "UNPATCHED":
                    unpatched_resolved += 1
            else:
                rec["source_loc"] = rec["source_cs_path"] or "(no .cs)"
                rec["leaf_loc"] = rec["leaf_cs_path"] or "(no .cs)"
    t_line_ms = (time.perf_counter() - t_line0) * 1000.0

    total_ms = (time.perf_counter() - t_start) * 1000.0

    runtime_dll_info: Optional[Dict[str, Any]] = None
    if patched_dir:
        runtime_dll_info = scan_runtime_dll_rule2(patched_dir, max_depth=max_depth)
        findings_by_rule["R2_RUNTIME_DLL_AUTH"] = runtime_dll_info["findings"]

    rule_summaries: Dict[str, Dict[str, int]] = {}
    grand_total = 0
    grand_patched = 0
    grand_unpatched = 0
    for rule_id, items in findings_by_rule.items():
        tot = len(items)
        pat = sum(1 for r in items if r["status"] == "PATCHED")
        unp = tot - pat
        crit_high_unp = sum(
            1 for r in items if r["status"] == "UNPATCHED" and r["severity_tier"] in ("CRITICAL", "HIGH")
        )
        rule_summaries[rule_id] = {
            "total": tot,
            "patched": pat,
            "unpatched": unp,
            "critical_or_high_unpatched": crit_high_unp,
        }
        grand_total += tot
        grand_patched += pat
        grand_unpatched += unp

    sources_scanned = {
        "R1_RENDER_WRITE_AUTH": len(r1_sources),
        "R2_LOGIC_READ_NONDET": len(r2_sources),
        "R3_LOCAL_ASYM_WRITE_AUTH": len(r3_filtered_sources),
        "R4_SKILL_GRAPHIC_MUTATION": len(r4_sources),
    }
    if runtime_dll_info is not None:
        sources_scanned["R2_RUNTIME_DLL_AUTH"] = runtime_dll_info["sources_count"]

    return {
        "metrics": {
            "total_ms": round(total_ms, 2),
            "sqlite_load_ms": round(t_db_ms, 2),
            "index_and_patcher_ms": round(t_idx_ms, 2),
            "bfs_ms": round(t_bfs_ms, 2),
            "line_resolve_ms": round(t_line_ms, 2),
            "max_depth": max_depth,
            "graph_types": len(types_by_id),
            "graph_methods": len(methods_by_id),
            "graph_call_refs": total_call_refs,
            "graph_poly_edges": poly_edge_count,
            "graph_closure_edges": closure_edge_count,
            "graph_field_refs": total_field_refs,
            "patcher_entry_intercepted_methods": len(whitelist.entry_intercepted_mids),
            "patcher_site_patched_methods": len(whitelist.site_patched_mids),
            "patcher_total_patched_methods": len(whitelist.all_patched_mids),
            "sources_scanned": sources_scanned,
            "summary_by_rule": rule_summaries,
            "grand_total_paths": grand_total,
            "grand_patched_paths": grand_patched,
            "grand_unpatched_paths": grand_unpatched,
        },
        "findings": findings_by_rule,
    }


# ---------------------------------------------------------------------------
# 5. CLI Presentation
# ---------------------------------------------------------------------------

RULE_TITLES = {
    "R1_RENDER_WRITE_AUTH": "规则 1：渲染/UI/输入/触发器回调写入权威战斗状态",
    "R2_LOGIC_READ_NONDET": "规则 2：逻辑层非法读取真实时间/帧数/渲染位置/可见性/引擎随机数",
    "R2_RUNTIME_DLL_AUTH": "规则 2 (Runtime DLL)：WemobaLanRuntime.dll 权威逻辑非法读取非确定性 API",
    "R3_LOCAL_ASYM_WRITE_AUTH": "规则 3：本地玩家/阵营/槽位非对称分支写入权威战斗状态",
    "R4_SKILL_GRAPHIC_MUTATION": "规则 4：SkillNode::OnGraphicUpate 触发逻辑端口输出或权威状态变更",
}


# ---------------------------------------------------------------------------
# 4.5 Patched Runtime DLL (monodis) Real IL Scanner for R2_RUNTIME_DLL_AUTH
# ---------------------------------------------------------------------------

RUNTIME_AUTH_EXACT_SOURCES: Set[Tuple[str, str]] = {
    ("WemobaLan.WemobaLanLockstepDriver", "TickAuthoritativeFrame"),
    ("WemobaLan.WemobaLanLockstepDriver", "ExecuteExtendedFrameCommand"),
    ("WemobaLan.LanHooks", "TickAuthoritativeBattleTimer"),
}

RUNTIME_AUTH_TYPE_PREFIXES: Tuple[str, ...] = (
    "WemobaLan.WemobaSurrenderAndModeRules",
)

RUNTIME_UI_OR_LOG_WHITELIST_METHODS: Set[str] = {
    "Update",
    "LateUpdate",
    "OnGUI",
    "OnEnable",
    "OnDisable",
    "Awake",
    "Start",
    "OnDestroy",
    "Log",
    "LogInfo",
    "LogWarn",
    "LogError",
    "WriteLog",
    "AppendLog",
}

RUNTIME_LOG_WHITELIST_TYPES: Set[str] = {
    "UnityEngine.Debug",
    "WemobaLan.LanLog",
}

_MONODIS_CALL_RE = re.compile(
    r"\b(?:call|callvirt)\b.*?\s+([^\s(]+)::([^\s(]+)\s*\("
)
_MONODIS_FIELD_RE = re.compile(
    r"\b(ldfld|ldsfld|stfld|stsfld)\b.*?\s+([^\s]+)::([^\s]+)\s*$"
)


def _clean_il_type(raw_type: str) -> str:
    t = raw_type.strip()
    t = re.sub(r"^\[[^\]]+\]", "", t)
    t = t.replace("'", "")
    t = re.sub(r"<.*>$", "", t)
    return t.strip()


def _clean_il_member(raw_name: str) -> str:
    n = raw_name.strip().replace("'", "")
    n = re.sub(r"<.*>$", "", n)
    return n.strip()


def parse_monodis_dll(dll_path: str) -> Dict[str, Any]:
    """Parse a compiled .NET DLL via `monodis` into method definitions and call/field edges."""
    if not os.path.isfile(dll_path):
        raise FileNotFoundError(f"Patched DLL not found: {dll_path}")
    proc = subprocess.run(
        ["monodis", dll_path],
        capture_output=True,
        text=True,
        errors="replace",
    )
    il_text = proc.stdout or ""
    if proc.returncode != 0 and not il_text.strip():
        raise RuntimeError(f"monodis failed on {dll_path}: {proc.stderr.strip()}")

    methods: Dict[str, Dict[str, Any]] = {}
    call_edges: Dict[str, List[Tuple[str, str]]] = defaultdict(list)
    field_edges: Dict[str, List[Tuple[str, str, str]]] = defaultdict(list)

    ns_stack: List[str] = []
    cls_stack: List[str] = []
    brace_depth = 0
    ns_depths: List[int] = []
    cls_depths: List[int] = []

    in_method = False
    cur_method_key: Optional[str] = None
    pending_ns: Optional[str] = None
    pending_cls: Optional[str] = None
    in_method_header = False
    method_header_buf: List[str] = []

    for raw_line in il_text.splitlines():
        line = raw_line.strip()
        if not line:
            continue

        if not in_method:
            m_ns = re.match(r"^\.namespace\s+([^\s{]+)", line)
            if m_ns:
                pending_ns = m_ns.group(1).replace("'", "")
            m_cls = re.match(r"^\.class\b.*?\s+([^\s{]+)\s*$", line)
            if m_cls and not line.startswith(".class extern"):
                pending_cls = m_cls.group(1).replace("'", "")
            if line.startswith(".method "):
                in_method_header = True
                method_header_buf = [line]

            if in_method_header and not line.startswith(".method "):
                method_header_buf.append(line)

            if "{" in line:
                brace_depth += line.count("{")
                if pending_ns is not None:
                    ns_stack.append(pending_ns)
                    ns_depths.append(brace_depth)
                    pending_ns = None
                elif pending_cls is not None:
                    cls_stack.append(pending_cls)
                    cls_depths.append(brace_depth)
                    pending_cls = None
                elif in_method_header:
                    hdr = " ".join(method_header_buf)
                    m_mname = re.search(r"([^\s(]+)\s*\(", hdr)
                    mname = _clean_il_member(m_mname.group(1)) if m_mname else "unknown"
                    ns_prefix = ".".join(ns_stack)
                    cls_full = "/".join(cls_stack)
                    tfull = f"{ns_prefix}.{cls_full}" if (ns_prefix and cls_full) else (cls_full or ns_prefix)
                    cur_method_key = f"{tfull}::{mname}"
                    methods[cur_method_key] = {
                        "type_full_name": tfull,
                        "name": mname,
                    }
                    in_method = True
                    in_method_header = False
                    method_header_buf = []

            if "}" in line:
                brace_depth -= line.count("}")
                while cls_depths and brace_depth < cls_depths[-1]:
                    cls_depths.pop()
                    cls_stack.pop()
                while ns_depths and brace_depth < ns_depths[-1]:
                    ns_depths.pop()
                    ns_stack.pop()
        else:
            if line.startswith("} // end of method"):
                in_method = False
                cur_method_key = None
                brace_depth -= 1
                continue
            if cur_method_key is not None:
                m_call = _MONODIS_CALL_RE.search(line)
                if m_call:
                    ctype = _clean_il_type(m_call.group(1))
                    cname = _clean_il_member(m_call.group(2))
                    call_edges[cur_method_key].append((ctype, cname))
                else:
                    m_fld = _MONODIS_FIELD_RE.search(line)
                    if m_fld:
                        op = m_fld.group(1)
                        ftype = _clean_il_type(m_fld.group(2))
                        fname = _clean_il_member(m_fld.group(3))
                        kind = "write" if op.startswith("st") else "read"
                        field_edges[cur_method_key].append((kind, ftype, fname))

    return {
        "methods": methods,
        "call_edges": call_edges,
        "field_edges": field_edges,
    }


def scan_runtime_dll_rule2(patched_dir: str, max_depth: int = 6) -> Dict[str, Any]:
    dll_path = os.path.join(patched_dir, "WemobaLanRuntime.dll")
    parsed = parse_monodis_dll(dll_path)
    methods: Dict[str, Dict[str, Any]] = parsed["methods"]
    call_edges: Dict[str, List[Tuple[str, str]]] = parsed["call_edges"]

    def is_whitelisted_runtime_method(tfull: str, mname: str) -> bool:
        if mname in (".ctor", ".cctor") or mname in RUNTIME_UI_OR_LOG_WHITELIST_METHODS:
            return True
        if tfull in RUNTIME_LOG_WHITELIST_TYPES or tfull.endswith(".LanLog"):
            return True
        return False

    sources: List[str] = []
    for mkey, meta in sorted(methods.items()):
        tf, mn = meta["type_full_name"], meta["name"]
        if is_whitelisted_runtime_method(tf, mn):
            continue
        if (tf, mn) in RUNTIME_AUTH_EXACT_SOURCES or any(
            tf == pref or tf.startswith(pref + "/") for pref in RUNTIME_AUTH_TYPE_PREFIXES
        ):
            sources.append(mkey)

    findings: List[Dict[str, Any]] = []
    seen_canonical: Set[Tuple[str, str, str]] = set()

    for src in sources:
        q: deque[Tuple[str, Tuple[str, ...]]] = deque([(src, (src,))])
        visited: Set[str] = {src}

        while q:
            cur, path = q.popleft()
            for ctype, cname in call_edges.get(cur, ()):
                if is_whitelisted_runtime_method(ctype, cname):
                    continue
                sink = classify_rule2_nondet_call(ctype, cname)
                if sink:
                    ck = (src, cur, sink)
                    if ck not in seen_canonical:
                        seen_canonical.add(ck)
                        hops = len(path) - 1
                        score = max(1, min(99, 87 - hops * 4))
                        tier = "CRITICAL" if score >= 85 else ("HIGH" if score >= 70 else "MEDIUM")
                        findings.append(
                            {
                                "rule": "R2_RUNTIME_DLL_AUTH",
                                "status": "UNPATCHED",
                                "patch_reasons": [],
                                "severity_score": score,
                                "severity_tier": tier,
                                "hops": hops,
                                "source": src,
                                "leaf_site": cur,
                                "sink": sink,
                                "chain": list(path) + [f"[{sink}]"],
                                "source_loc": dll_path,
                                "leaf_loc": dll_path,
                                "upstream_entry_count": 1,
                                "sample_entries": [src],
                            }
                        )
                nxt = f"{ctype}::{cname}"
                if nxt in methods and nxt not in visited and len(path) - 1 < max_depth:
                    visited.add(nxt)
                    q.append((nxt, path + (nxt,)))

    findings.sort(key=lambda r: (-r["severity_score"], r["hops"], r["source"], r["sink"]))
    return {
        "dll_path": dll_path,
        "methods_parsed": len(methods),
        "sources_count": len(sources),
        "findings": findings,
    }


def print_human_report(report: Dict[str, Any], only_unpatched: bool, top_n: int) -> None:
    m = report["metrics"]
    print("================================================================================")
    print(" WeMOBA Lockstep Determinism Boundary & Static Taint Audit (ref-xref.sqlite)")
    print("================================================================================")
    print(
        f"  Runtime        : {m['total_ms']:.2f} ms "
        f"(sqlite={m['sqlite_load_ms']:.1f}ms, index+patcher={m['index_and_patcher_ms']:.1f}ms, "
        f"bfs={m['bfs_ms']:.1f}ms, lines={m['line_resolve_ms']:.1f}ms)"
    )
    print(
        f"  Graph Scale    : {m['graph_types']:,} types | {m['graph_methods']:,} methods | "
        f"{m['graph_call_refs']:,} call_refs (+{m['graph_poly_edges']:,} poly, +{m['graph_closure_edges']:,} closure) | "
        f"{m['graph_field_refs']:,} field_refs"
    )
    print(
        f"  WemobaPatcher  : {m['patcher_total_patched_methods']:,} patched IL methods "
        f"(entry/body-intercepted={m['patcher_entry_intercepted_methods']:,}, "
        f"site-patched={m['patcher_site_patched_methods']:,})"
    )
    print(
        f"  Total Hits     : {m['grand_total_paths']:,} canonical violation paths "
        f"(PATCHED={m['grand_patched_paths']:,}, UNPATCHED={m['grand_unpatched_paths']:,}) | max_depth={m['max_depth']}"
    )
    print("--------------------------------------------------------------------------------")
    for rid, s in m["summary_by_rule"].items():
        srcs = m["sources_scanned"][rid]
        print(
            f"  [{rid}] srcs={srcs:4d} | total={s['total']:4d} | "
            f"PATCHED={s['patched']:3d} | UNPATCHED={s['unpatched']:3d} "
            f"(CRIT/HIGH={s['critical_or_high_unpatched']:3d})"
        )
    print("================================================================================")

    for rid, items in report["findings"].items():
        filtered = [r for r in items if (not only_unpatched or r["status"] == "UNPATCHED")]
        print(f"\n### {RULE_TITLES[rid]} (showing top {min(top_n, len(filtered))}/{len(filtered)})")
        if not filtered:
            print("  (none)")
            continue
        for idx, rec in enumerate(filtered[:top_n], 1):
            asym = f" | asym={','.join(rec['asym_checks'])}" if rec.get("asym_checks") else ""
            up_cnt = f" (+{rec['upstream_entry_count'] - 1} more entries)" if rec["upstream_entry_count"] > 1 else ""
            p_note = f" | via {rec['patch_reasons'][0]}" if rec["patch_reasons"] else ""
            print(
                f"  {idx:2d}. [{rec['status']}] [{rec['severity_tier']} {rec['severity_score']}] "
                f"(hops={rec['hops']}){asym}{p_note}"
            )
            print(f"      Chain : {' -> '.join(rec['chain'])}{up_cnt}")
            print(f"      Site  : {rec['leaf_loc']}  (Entry: {rec['source_loc']})")


def build_arg_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(description="WeMOBA static IL taint & determinism boundary scanner")
    p.add_argument("--db", default=DEFAULT_DB_PATH, help="Path to ref-xref.sqlite")
    p.add_argument("--patcher", default=DEFAULT_PATCHER_PATH, help="Path to WemobaPatcher.cs")
    p.add_argument("--patched-dir", default=None, help="Optional directory containing compiled WemobaLanRuntime.dll & Assembly-CSharp.dll")
    p.add_argument("--max-depth", type=int, default=6, help="Max interprocedural BFS depth (default: 6)")
    p.add_argument("--only-unpatched", action="store_true", help="Report only UNPATCHED findings")
    p.add_argument("--top", type=int, default=20, help="Max items shown per rule in human-readable mode (default: 20)")
    p.add_argument("--json", action="store_true", help="Emit full machine-readable JSON output")
    return p


def main() -> None:
    args = build_arg_parser().parse_args()
    report = run_audit(
        db_path=args.db,
        patcher_path=args.patcher,
        max_depth=args.max_depth,
        resolve_lines_top=max(args.top, 60),
        patched_dir=args.patched_dir,
    )
    if args.only_unpatched:
        for rid in list(report["findings"].keys()):
            report["findings"][rid] = [r for r in report["findings"][rid] if r["status"] == "UNPATCHED"]

    if args.json:
        clean_findings = {}
        for rid, lst in report["findings"].items():
            clean_findings[rid] = [
                {k: v for k, v in rec.items() if k not in ("path_mids", "sink_needle")} for rec in lst
            ]
        print(json.dumps({"metrics": report["metrics"], "findings": clean_findings}, ensure_ascii=False, indent=2))
    else:
        print_human_report(report, only_unpatched=args.only_unpatched, top_n=args.top)


if __name__ == "__main__":
    main()
