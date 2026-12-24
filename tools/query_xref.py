#!/usr/bin/env python3
"""
query_xref.py - Millisecond-level offline IL XRef query CLI for WeMOBA (全民超神).

Subcommands:
  callers <Target>   Find all methods calling/referencing <Type::Method> or <Method>
  callees <Source>   Find all methods called/referenced by <Type::Method> or <Method>
  chain   <Target>   Show both incoming callers and outgoing callees for <Target>
  field   <Target>   Find field definition and all IL read/write/addr sites
  str     <Literal>  Find all methods/fields/attributes referencing a string literal
  type    <TypeName> Inspect type hierarchy, mapped .cs path, fields, and methods
  stats              Show database summary metrics and table row counts
"""

import argparse
import json
import os
import re
import sqlite3
import sys
import time
from typing import Any, Dict, List, Optional, Sequence, Set, Tuple


DEFAULT_DB_REL = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "ref-xref.sqlite")
REPO_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
_CS_FILE_CACHE: Dict[str, List[str]] = {}


def open_db(db_path: str) -> sqlite3.Connection:
    if not os.path.exists(db_path):
        sys.stderr.write(f"[XRef] ERROR: Database not found: {db_path}\n")
        sys.stderr.write("Run build_xref_db.cs first to generate ref-xref.sqlite.\n")
        sys.exit(1)
    uri = f"file:{os.path.abspath(db_path)}?mode=ro"
    conn = sqlite3.connect(uri, uri=True)
    conn.row_factory = sqlite3.Row
    return conn


def split_member_spec(spec: str) -> Tuple[Optional[str], str]:
    """Parse 'Namespace.Type::Member', 'Type::Member', 'Type.Member', or 'Member'."""
    spec = spec.strip()
    if "::" in spec:
        t, m = spec.split("::", 1)
        return (t.strip() or None), m.strip()
    if "." in spec and not spec.startswith("."):
        if spec in (".ctor", ".cctor"):
            return None, spec
        if spec.endswith("..ctor"):
            return spec[:-6], ".ctor"
        if spec.endswith("..cctor"):
            return spec[:-7], ".cctor"
        idx = spec.rfind(".")
        return spec[:idx].strip(), spec[idx + 1 :].strip()
    return None, spec


def extract_param_sig(cecil_method_sig: str) -> str:
    """Extract '(ParamType1,ParamType2)' from a Cecil method FullName for virtual slot matching."""
    idx = cecil_method_sig.find("(")
    return cecil_method_sig[idx:] if idx >= 0 else "()"


def format_caller_label(row: Any) -> str:
    t_full = row["type_full_name"]
    m_name = row["name"]
    enc = row["enclosing_method"]
    root_short = row["root_type_short"]
    base = f"{t_full}::{m_name}"
    if enc:
        return f"{base} [enclosing: {root_short}::{enc}]"
    return base


def _read_cs_lines(cs_rel_path: str) -> Optional[List[str]]:
    if not cs_rel_path:
        return None
    if cs_rel_path in _CS_FILE_CACHE:
        return _CS_FILE_CACHE[cs_rel_path]
    full_path = os.path.join(REPO_ROOT, cs_rel_path)
    if not os.path.isfile(full_path):
        return None
    try:
        with open(full_path, "r", encoding="utf-8", errors="replace") as f:
            lines = f.readlines()
        _CS_FILE_CACHE[cs_rel_path] = lines
        return lines
    except OSError:
        return None


def locate_line_in_cs(
    cs_rel_path: str,
    needle: str,
    method_scope: str = "",
    fallback_needle: str = "",
) -> Optional[int]:
    lines = _read_cs_lines(cs_rel_path)
    if not lines:
        return None

    start_idx = 0
    if method_scope and method_scope not in (".ctor", ".cctor"):
        clean_m = method_scope
        if clean_m.startswith(("get_", "set_")):
            clean_m = clean_m[4:]
        decl_pat = re.compile(r"\b" + re.escape(clean_m) + r"\s*(\(|<|\{|$)")
        for i, line in enumerate(lines):
            s = line.lstrip()
            if s.startswith(("//", "/*", "*")):
                continue
            if any(kw in s for kw in ("public ", "private ", "protected ", "internal ", "virtual ", "override ", "static ", "void ", "IEnumerator ")) and decl_pat.search(s):
                start_idx = i
                break

    if needle:
        for idx in range(start_idx, len(lines)):
            if needle in lines[idx]:
                return idx + 1
        if start_idx > 0:
            for idx in range(0, start_idx):
                if needle in lines[idx]:
                    return idx + 1

    if fallback_needle:
        for idx in range(start_idx, len(lines)):
            if fallback_needle in lines[idx]:
                return idx + 1
    return (start_idx + 1) if start_idx > 0 else None


def resolve_methods(conn: sqlite3.Connection, spec: str, use_like: bool = False) -> List[sqlite3.Row]:
    type_part, member_part = split_member_spec(spec)
    cur = conn.cursor()

    if use_like or "*" in spec or "%" in spec:
        pat_m = member_part.replace("*", "%")
        if type_part:
            pat_t = type_part.replace("*", "%")
            return cur.execute(
                """
                SELECT * FROM methods
                WHERE (type_full_name LIKE ? OR type_short_name LIKE ? OR root_type_short LIKE ?)
                  AND name LIKE ?
                ORDER BY type_full_name, name, id
                """,
                (pat_t, pat_t, pat_t, pat_m),
            ).fetchall()
        return cur.execute(
            "SELECT * FROM methods WHERE name LIKE ? ORDER BY type_full_name, name, id",
            (pat_m,),
        ).fetchall()

    if type_part:
        if "." in type_part:
            rows = cur.execute(
                "SELECT * FROM methods WHERE type_full_name = ? AND name = ? ORDER BY id",
                (type_part, member_part),
            ).fetchall()
            if rows:
                return rows
        return cur.execute(
            """
            SELECT * FROM methods
            WHERE type_short_name = ? AND name = ?
            UNION
            SELECT * FROM methods
            WHERE root_type_short = ? AND type_short_name = ? AND name = ?
            ORDER BY id
            """,
            (type_part, member_part, type_part, type_part, member_part),
        ).fetchall()

    return cur.execute(
        "SELECT * FROM methods WHERE name = ? ORDER BY type_full_name, id",
        (member_part,),
    ).fetchall()


def find_polymorphic_ancestor_method_ids(
    conn: sqlite3.Connection,
    target_defs: Sequence[sqlite3.Row],
) -> Dict[int, str]:
    """For virtual/override methods, locate matching virtual/interface slot definitions on base types."""
    poly_ids: Dict[int, str] = {}
    if not target_defs:
        return poly_ids

    cur = conn.cursor()
    direct_ids = {d["id"] for d in target_defs}

    for d in target_defs:
        if "virtual" not in d["attrs"]:
            continue
        m_name = d["name"]
        param_sig = extract_param_sig(d["signature"])

        # Climb base_type chain + implemented interfaces
        visited_types: Set[str] = set()
        queue: List[str] = []
        trow = cur.execute("SELECT base_type, interfaces FROM types WHERE id = ?", (d["type_id"],)).fetchone()
        if trow:
            if trow["base_type"]:
                queue.append(trow["base_type"])
            if trow["interfaces"]:
                queue.extend([x for x in trow["interfaces"].split(",") if x])

        while queue:
            anc_full = queue.pop(0)
            if not anc_full or anc_full in visited_types or anc_full in ("System.Object", "System.ValueType"):
                continue
            visited_types.add(anc_full)

            anc_methods = cur.execute(
                "SELECT id, type_full_name, name, signature, attrs FROM methods WHERE type_full_name = ? AND name = ?",
                (anc_full, m_name),
            ).fetchall()
            for am in anc_methods:
                if am["id"] not in direct_ids and extract_param_sig(am["signature"]) == param_sig:
                    poly_ids[am["id"]] = f"{am['type_full_name']}::{am['name']}"

            anc_t = cur.execute("SELECT base_type, interfaces FROM types WHERE full_name = ?", (anc_full,)).fetchone()
            if anc_t:
                if anc_t["base_type"]:
                    queue.append(anc_t["base_type"])
                if anc_t["interfaces"]:
                    queue.extend([x for x in anc_t["interfaces"].split(",") if x])

    return poly_ids


def query_callers_data(
    conn: sqlite3.Connection,
    target: str,
    use_like: bool = False,
    include_poly: bool = True,
    limit: int = 500,
) -> Tuple[List[sqlite3.Row], List[Dict[str, Any]]]:
    target_defs = resolve_methods(conn, target, use_like=use_like)
    type_part, member_part = split_member_spec(target)
    cur = conn.cursor()

    if use_like or "*" in target or "%" in target:
        pat_m = member_part.replace("*", "%")
        if type_part:
            pat_t = type_part.replace("*", "%")
            rows = cur.execute(
                """
                SELECT cr.id AS ref_id, cr.il_offset, cr.opcode, cr.callee_type, cr.callee_type_short,
                       cr.callee_name, cr.callee_sig, cr.callee_method_id,
                       m.id AS caller_id, m.type_full_name, m.type_short_name, m.root_type_short,
                       m.name, m.enclosing_method, m.signature AS caller_sig, m.cs_path
                FROM call_refs cr
                JOIN methods m ON m.id = cr.caller_method_id
                WHERE (cr.callee_type LIKE ? OR cr.callee_type_short LIKE ?) AND cr.callee_name LIKE ?
                ORDER BY m.type_full_name, m.name, cr.il_offset
                LIMIT ?
                """,
                (pat_t, pat_t, pat_m, limit),
            ).fetchall()
        else:
            rows = cur.execute(
                """
                SELECT cr.id AS ref_id, cr.il_offset, cr.opcode, cr.callee_type, cr.callee_type_short,
                       cr.callee_name, cr.callee_sig, cr.callee_method_id,
                       m.id AS caller_id, m.type_full_name, m.type_short_name, m.root_type_short,
                       m.name, m.enclosing_method, m.signature AS caller_sig, m.cs_path
                FROM call_refs cr
                JOIN methods m ON m.id = cr.caller_method_id
                WHERE cr.callee_name LIKE ?
                ORDER BY m.type_full_name, m.name, cr.il_offset
                LIMIT ?
                """,
                (pat_m, limit),
            ).fetchall()
        return target_defs, [dict(r, poly_via="") for r in rows]

    queries: List[str] = []
    params: List[Any] = []

    if target_defs:
        placeholders = ",".join("?" for _ in target_defs)
        queries.append(
            f"""
            SELECT cr.id AS ref_id, cr.il_offset, cr.opcode, cr.callee_type, cr.callee_type_short,
                   cr.callee_name, cr.callee_sig, cr.callee_method_id,
                   m.id AS caller_id, m.type_full_name, m.type_short_name, m.root_type_short,
                   m.name, m.enclosing_method, m.signature AS caller_sig, m.cs_path,
                   '' AS poly_via
            FROM call_refs cr
            JOIN methods m ON m.id = cr.caller_method_id
            WHERE cr.callee_method_id IN ({placeholders})
            """
        )
        params.extend([r["id"] for r in target_defs])

    if type_part:
        col = "callee_type" if "." in type_part else "callee_type_short"
        queries.append(
            f"""
            SELECT cr.id AS ref_id, cr.il_offset, cr.opcode, cr.callee_type, cr.callee_type_short,
                   cr.callee_name, cr.callee_sig, cr.callee_method_id,
                   m.id AS caller_id, m.type_full_name, m.type_short_name, m.root_type_short,
                   m.name, m.enclosing_method, m.signature AS caller_sig, m.cs_path,
                   '' AS poly_via
            FROM call_refs cr
            JOIN methods m ON m.id = cr.caller_method_id
            WHERE cr.{col} = ? AND cr.callee_name = ?
            """
        )
        params.extend([type_part, member_part])
    else:
        queries.append(
            """
            SELECT cr.id AS ref_id, cr.il_offset, cr.opcode, cr.callee_type, cr.callee_type_short,
                   cr.callee_name, cr.callee_sig, cr.callee_method_id,
                   m.id AS caller_id, m.type_full_name, m.type_short_name, m.root_type_short,
                   m.name, m.enclosing_method, m.signature AS caller_sig, m.cs_path,
                   '' AS poly_via
            FROM call_refs cr
            JOIN methods m ON m.id = cr.caller_method_id
            WHERE cr.callee_name = ?
            """
        )
        params.append(member_part)

    # Virtual / interface polymorphic dispatch callers (only callvirt / ldvirtftn, excluding sibling base.Foo() `call`)
    if include_poly and type_part and target_defs:
        poly_map = find_polymorphic_ancestor_method_ids(conn, target_defs)
        for anc_mid, anc_label in poly_map.items():
            queries.append(
                """
                SELECT cr.id AS ref_id, cr.il_offset, cr.opcode, cr.callee_type, cr.callee_type_short,
                       cr.callee_name, cr.callee_sig, cr.callee_method_id,
                       m.id AS caller_id, m.type_full_name, m.type_short_name, m.root_type_short,
                       m.name, m.enclosing_method, m.signature AS caller_sig, m.cs_path,
                       ? AS poly_via
                FROM call_refs cr
                JOIN methods m ON m.id = cr.caller_method_id
                WHERE cr.callee_method_id = ? AND cr.opcode IN ('callvirt', 'ldvirtftn')
                """
            )
            params.extend([anc_label, anc_mid])

    sql = " UNION ".join(queries) + " ORDER BY type_full_name, name, il_offset LIMIT ?"
    params.append(limit)
    raw_rows = cur.execute(sql, params).fetchall()

    # Deduplicate by ref_id (prefer direct over poly_via)
    dedup: Dict[int, Dict[str, Any]] = {}
    for r in raw_rows:
        rid = r["ref_id"]
        d = dict(r)
        if rid not in dedup or (dedup[rid]["poly_via"] and not d["poly_via"]):
            dedup[rid] = d
    return target_defs, list(dedup.values())


def query_callees_for_method_ids(
    conn: sqlite3.Connection,
    method_rows: Sequence[sqlite3.Row],
    include_closures: bool = True,
    include_system: bool = True,
) -> List[sqlite3.Row]:
    if not method_rows:
        return []
    cur = conn.cursor()
    mids = [r["id"] for r in method_rows]

    if include_closures:
        for r in method_rows:
            if not r["enclosing_method"] and r["name"] not in (".ctor", ".cctor"):
                closure_rows = cur.execute(
                    """
                    SELECT id FROM methods
                    WHERE root_type_short = ? AND enclosing_method = ?
                    """,
                    (r["root_type_short"], r["name"]),
                ).fetchall()
                for cr in closure_rows:
                    if cr["id"] not in mids:
                        mids.append(cr["id"])

    placeholders = ",".join("?" for _ in mids)
    rows = cur.execute(
        f"""
        SELECT cr.id AS ref_id, cr.caller_method_id, cr.il_offset, cr.opcode,
               cr.callee_method_id, cr.callee_type, cr.callee_type_short,
               cr.callee_name, cr.callee_sig,
               src.type_full_name AS caller_type_full, src.name AS caller_name,
               src.enclosing_method AS caller_enclosing,
               dst.cs_path AS callee_cs_path, dst.signature AS resolved_sig
        FROM call_refs cr
        JOIN methods src ON src.id = cr.caller_method_id
        LEFT JOIN methods dst ON dst.id = cr.callee_method_id
        WHERE cr.caller_method_id IN ({placeholders})
        ORDER BY cr.caller_method_id, cr.il_offset
        """,
        mids,
    ).fetchall()

    if not include_system:
        rows = [
            r
            for r in rows
            if not r["callee_type"].startswith(("System.", "UnityEngine."))
            and r["callee_type"] not in ("System.Object", "System.String", "System.Math")
        ]
    return rows


def cmd_callers(conn: sqlite3.Connection, args: argparse.Namespace, t0: float) -> None:
    t_sql0 = time.perf_counter()
    include_poly = not getattr(args, "no_poly", False)
    target_defs, rows = query_callers_data(
        conn, args.target, use_like=args.like, include_poly=include_poly, limit=args.limit
    )

    hop_tree: Dict[int, List[Tuple[str, List[Dict[str, Any]]]]] = {}
    if args.depth > 1 and rows:
        seen_specs = {args.target}
        for d in target_defs:
            seen_specs.add(f"{d['type_full_name']}::{d['name']}")
        frontier = []
        for r in rows:
            caller_spec = (
                f"{r['root_type_short']}::{r['enclosing_method']}"
                if r["enclosing_method"]
                else f"{r['type_full_name']}::{r['name']}"
            )
            if caller_spec not in seen_specs:
                seen_specs.add(caller_spec)
                frontier.append(caller_spec)

        for depth in range(2, args.depth + 1):
            if not frontier:
                break
            level_entries = []
            next_frontier = []
            for spec in frontier:
                _, sub_rows = query_callers_data(
                    conn, spec, use_like=False, include_poly=include_poly, limit=args.limit
                )
                level_entries.append((spec, sub_rows))
                for sr in sub_rows:
                    c_spec = (
                        f"{sr['root_type_short']}::{sr['enclosing_method']}"
                        if sr["enclosing_method"]
                        else f"{sr['type_full_name']}::{sr['name']}"
                    )
                    if c_spec not in seen_specs:
                        seen_specs.add(c_spec)
                        next_frontier.append(c_spec)
            hop_tree[depth] = level_entries
            frontier = next_frontier

    sql_ms = (time.perf_counter() - t_sql0) * 1000.0

    if args.json:
        out = {
            "query": args.target,
            "mode": "callers",
            "target_definitions": [dict(d) for d in target_defs],
            "results": [
                {
                    "caller": format_caller_label(r),
                    "caller_sig": r["caller_sig"],
                    "il_offset": f"IL_{r['il_offset']:04x}",
                    "opcode": r["opcode"],
                    "poly_via": r["poly_via"],
                    "callee_sig": r["callee_sig"],
                    "cs_path": r["cs_path"],
                    "line": locate_line_in_cs(
                        r["cs_path"],
                        r["callee_name"],
                        method_scope=r["enclosing_method"] or r["name"],
                    )
                    if args.line
                    else None,
                }
                for r in rows
            ],
            "sqlite_ms": round(sql_ms, 3),
        }
        print(json.dumps(out, ensure_ascii=False, indent=2))
        return

    print(f"=== Callers of `{args.target}` ===")
    if target_defs:
        for d in target_defs:
            print(f"  [Def] {d['signature']}  ->  {d['cs_path'] or '(compiler-generated)'}")
    for r in rows:
        loc = r["cs_path"] or "(no .cs)"
        if args.line and r["cs_path"]:
            ln = locate_line_in_cs(
                r["cs_path"],
                r["callee_name"],
                method_scope=r["enclosing_method"] or r["name"],
            )
            if ln:
                loc = f"{loc}:{ln}"
        poly_tag = f" [poly via {r['poly_via']}]" if r["poly_via"] else ""
        print(f"  <- {format_caller_label(r)}  [{r['opcode']} @ IL_{r['il_offset']:04x}]{poly_tag}  ({loc})")

    for depth, entries in sorted(hop_tree.items()):
        print(f"\n--- Upstream Hop {depth} ---")
        for spec, sub_rows in entries:
            if not sub_rows:
                print(f"  [Hop {depth}] {spec}: (0 callers - root entry / event callback)")
            else:
                for sr in sub_rows:
                    poly_tag = f" [poly via {sr['poly_via']}]" if sr["poly_via"] else ""
                    print(
                        f"  [Hop {depth}] {spec}  <-  {format_caller_label(sr)}  "
                        f"[{sr['opcode']} @ IL_{sr['il_offset']:04x}]{poly_tag}  ({sr['cs_path']})"
                    )

    total_ms = (time.perf_counter() - t0) * 1000.0
    print(f"\n[XRef] {len(rows)} direct caller site(s) | sqlite={sql_ms:.2f} ms | total={total_ms:.2f} ms")


def cmd_callees(conn: sqlite3.Connection, args: argparse.Namespace, t0: float) -> None:
    t_sql0 = time.perf_counter()
    src_defs = resolve_methods(conn, args.source, use_like=args.like)
    rows = query_callees_for_method_ids(
        conn,
        src_defs,
        include_closures=True,
        include_system=not args.app_only,
    )

    hop_tree: Dict[int, List[Tuple[str, List[sqlite3.Row]]]] = {}
    if args.depth > 1 and rows:
        seen_ids = {d["id"] for d in src_defs}
        frontier_ids: List[int] = []
        for r in rows:
            cid = r["callee_method_id"]
            if cid and cid not in seen_ids:
                seen_ids.add(cid)
                frontier_ids.append(cid)

        cur = conn.cursor()
        for depth in range(2, args.depth + 1):
            if not frontier_ids:
                break
            placeholders = ",".join("?" for _ in frontier_ids)
            f_defs = cur.execute(f"SELECT * FROM methods WHERE id IN ({placeholders})", frontier_ids).fetchall()
            def_by_id = {d["id"]: d for d in f_defs}
            level_entries = []
            next_frontier: List[int] = []
            for fid in frontier_ids:
                drow = def_by_id.get(fid)
                if not drow:
                    continue
                sub_rows = query_callees_for_method_ids(
                    conn, [drow], include_closures=True, include_system=not args.app_only
                )
                label = f"{drow['type_full_name']}::{drow['name']}"
                level_entries.append((label, sub_rows))
                for sr in sub_rows:
                    scid = sr["callee_method_id"]
                    if scid and scid not in seen_ids:
                        seen_ids.add(scid)
                        next_frontier.append(scid)
            hop_tree[depth] = level_entries
            frontier_ids = next_frontier

    sql_ms = (time.perf_counter() - t_sql0) * 1000.0

    if args.json:
        out = {
            "query": args.source,
            "mode": "callees",
            "source_definitions": [dict(d) for d in src_defs],
            "results": [
                {
                    "caller": f"{r['caller_type_full']}::{r['caller_name']}",
                    "il_offset": f"IL_{r['il_offset']:04x}",
                    "opcode": r["opcode"],
                    "callee": f"{r['callee_type']}::{r['callee_name']}",
                    "callee_sig": r["callee_sig"],
                    "callee_cs_path": r["callee_cs_path"] or "",
                }
                for r in rows[: args.limit]
            ],
            "sqlite_ms": round(sql_ms, 3),
        }
        print(json.dumps(out, ensure_ascii=False, indent=2))
        return

    print(f"=== Callees of `{args.source}` ===")
    if not src_defs:
        print("  (No matching source method definition found)")
    else:
        for d in src_defs:
            print(f"  [Src] {d['signature']} (IL={d['il_size']}B)  ->  {d['cs_path'] or '(compiler-generated)'}")

    shown = rows[: args.limit]
    for r in shown:
        cpath = r["callee_cs_path"] or "[external]"
        via = ""
        if r["caller_enclosing"]:
            via = f" (via {r['caller_type_full']}::{r['caller_name']})"
        print(
            f"  -> {r['callee_type']}::{r['callee_name']}  [{r['opcode']} @ IL_{r['il_offset']:04x}]{via}  ({cpath})"
        )

    for depth, entries in sorted(hop_tree.items()):
        print(f"\n--- Downstream Hop {depth} ---")
        for label, sub_rows in entries:
            for sr in sub_rows:
                cpath = sr["callee_cs_path"] or "[external]"
                print(
                    f"  [Hop {depth}] {label}  ->  {sr['callee_type']}::{sr['callee_name']}  "
                    f"[{sr['opcode']} @ IL_{sr['il_offset']:04x}]  ({cpath})"
                )

    total_ms = (time.perf_counter() - t0) * 1000.0
    print(f"\n[XRef] {len(shown)} callee site(s) | sqlite={sql_ms:.2f} ms | total={total_ms:.2f} ms")


def cmd_chain(conn: sqlite3.Connection, args: argparse.Namespace, t0: float) -> None:
    ns_in = argparse.Namespace(
        target=args.target,
        depth=args.depth,
        no_poly=args.no_poly,
        like=args.like,
        limit=args.limit,
        line=args.line,
        json=False,
    )
    ns_out = argparse.Namespace(
        source=args.target,
        depth=args.depth,
        app_only=args.app_only,
        like=args.like,
        limit=args.limit,
        line=args.line,
        json=False,
    )
    cmd_callers(conn, ns_in, t0)
    print("")
    cmd_callees(conn, ns_out, time.perf_counter())


def cmd_field(conn: sqlite3.Connection, args: argparse.Namespace, t0: float) -> None:
    t_sql0 = time.perf_counter()
    type_part, field_part = split_member_spec(args.target)
    cur = conn.cursor()

    if args.like or "*" in args.target or "%" in args.target:
        pat_f = field_part.replace("*", "%")
        if type_part:
            pat_t = type_part.replace("*", "%")
            fdefs = cur.execute(
                """
                SELECT * FROM fields
                WHERE (type_full_name LIKE ? OR type_short_name LIKE ? OR root_type_short LIKE ?)
                  AND name LIKE ?
                ORDER BY type_full_name, name
                """,
                (pat_t, pat_t, pat_t, pat_f),
            ).fetchall()
        else:
            fdefs = cur.execute(
                "SELECT * FROM fields WHERE name LIKE ? ORDER BY type_full_name, name",
                (pat_f,),
            ).fetchall()
    else:
        if type_part:
            if "." in type_part:
                fdefs = cur.execute(
                    "SELECT * FROM fields WHERE type_full_name = ? AND name = ? ORDER BY id",
                    (type_part, field_part),
                ).fetchall()
            else:
                fdefs = cur.execute(
                    "SELECT * FROM fields WHERE type_short_name = ? AND name = ? ORDER BY id",
                    (type_part, field_part),
                ).fetchall()
        else:
            fdefs = cur.execute(
                "SELECT * FROM fields WHERE name = ? ORDER BY type_full_name, id",
                (field_part,),
            ).fetchall()

    queries: List[str] = []
    params: List[Any] = []
    access_clause = ""
    if args.access != "all":
        access_clause = " AND fr.access_kind = ?"

    if args.like or "*" in args.target or "%" in args.target:
        pat_f = field_part.replace("*", "%")
        if type_part:
            pat_t = type_part.replace("*", "%")
            sql = f"""
                SELECT fr.id AS ref_id, fr.il_offset, fr.opcode, fr.access_kind,
                       fr.field_type_owner, fr.field_name, fr.field_sig,
                       m.type_full_name, m.type_short_name, m.root_type_short,
                       m.name, m.enclosing_method, m.signature AS caller_sig, m.cs_path
                FROM field_refs fr
                JOIN methods m ON m.id = fr.caller_method_id
                WHERE (fr.field_type_owner LIKE ? OR fr.field_type_short LIKE ?)
                  AND fr.field_name LIKE ? {access_clause}
                ORDER BY fr.field_type_owner, fr.field_name, m.type_full_name, m.name, fr.il_offset
                LIMIT ?
            """
            params.extend([pat_t, pat_t, pat_f])
            if args.access != "all":
                params.append(args.access)
            params.append(args.limit)
            rows = cur.execute(sql, params).fetchall()
        else:
            sql = f"""
                SELECT fr.id AS ref_id, fr.il_offset, fr.opcode, fr.access_kind,
                       fr.field_type_owner, fr.field_name, fr.field_sig,
                       m.type_full_name, m.type_short_name, m.root_type_short,
                       m.name, m.enclosing_method, m.signature AS caller_sig, m.cs_path
                FROM field_refs fr
                JOIN methods m ON m.id = fr.caller_method_id
                WHERE fr.field_name LIKE ? {access_clause}
                ORDER BY fr.field_type_owner, fr.field_name, m.type_full_name, m.name, fr.il_offset
                LIMIT ?
            """
            params.append(pat_f)
            if args.access != "all":
                params.append(args.access)
            params.append(args.limit)
            rows = cur.execute(sql, params).fetchall()
    else:
        if fdefs:
            placeholders = ",".join("?" for _ in fdefs)
            queries.append(
                f"""
                SELECT fr.id AS ref_id, fr.il_offset, fr.opcode, fr.access_kind,
                       fr.field_type_owner, fr.field_name, fr.field_sig,
                       m.type_full_name, m.type_short_name, m.root_type_short,
                       m.name, m.enclosing_method, m.signature AS caller_sig, m.cs_path
                FROM field_refs fr
                JOIN methods m ON m.id = fr.caller_method_id
                WHERE fr.target_field_id IN ({placeholders}) {access_clause}
                """
            )
            params.extend([d["id"] for d in fdefs])
            if args.access != "all":
                params.append(args.access)

        if type_part:
            col = "field_type_owner" if "." in type_part else "field_type_short"
            queries.append(
                f"""
                SELECT fr.id AS ref_id, fr.il_offset, fr.opcode, fr.access_kind,
                       fr.field_type_owner, fr.field_name, fr.field_sig,
                       m.type_full_name, m.type_short_name, m.root_type_short,
                       m.name, m.enclosing_method, m.signature AS caller_sig, m.cs_path
                FROM field_refs fr
                JOIN methods m ON m.id = fr.caller_method_id
                WHERE fr.{col} = ? AND fr.field_name = ? {access_clause}
                """
            )
            params.extend([type_part, field_part])
            if args.access != "all":
                params.append(args.access)
        else:
            queries.append(
                f"""
                SELECT fr.id AS ref_id, fr.il_offset, fr.opcode, fr.access_kind,
                       fr.field_type_owner, fr.field_name, fr.field_sig,
                       m.type_full_name, m.type_short_name, m.root_type_short,
                       m.name, m.enclosing_method, m.signature AS caller_sig, m.cs_path
                FROM field_refs fr
                JOIN methods m ON m.id = fr.caller_method_id
                WHERE fr.field_name = ? {access_clause}
                """
            )
            params.append(field_part)
            if args.access != "all":
                params.append(args.access)

        sql = " UNION ".join(queries) + " ORDER BY field_type_owner, field_name, type_full_name, name, il_offset LIMIT ?"
        params.append(args.limit)
        rows = cur.execute(sql, params).fetchall()

    # Check if any matched field is a compile-time `const string` inlined as `ldstr`
    const_str_inlines: List[sqlite3.Row] = []
    if not rows and fdefs:
        for d in fdefs:
            if "const" in d["attrs"] and d["field_type"] == "System.String" and d["const_value"]:
                const_str_inlines = cur.execute(
                    """
                    SELECT sr.il_offset, sr.ref_kind, sr.value, sr.sink_hint,
                           m.type_full_name, m.type_short_name, m.root_type_short,
                           m.name, m.enclosing_method, m.cs_path
                    FROM string_refs sr
                    JOIN methods m ON m.id = sr.caller_method_id
                    WHERE sr.value = ?
                    ORDER BY m.type_full_name, m.name, sr.il_offset
                    LIMIT ?
                    """,
                    (d["const_value"], args.limit),
                ).fetchall()
                break

    sql_ms = (time.perf_counter() - t_sql0) * 1000.0

    if args.json:
        print(
            json.dumps(
                {
                    "query": args.target,
                    "mode": "field",
                    "definitions": [dict(d) for d in fdefs],
                    "results": [
                        {
                            "access": r["access_kind"],
                            "opcode": r["opcode"],
                            "il_offset": f"IL_{r['il_offset']:04x}",
                            "field": f"{r['field_type_owner']}::{r['field_name']}",
                            "caller": format_caller_label(r),
                            "cs_path": r["cs_path"],
                        }
                        for r in rows
                    ],
                    "const_string_ldstr_sites": [
                        {
                            "caller": format_caller_label(sr),
                            "il_offset": f"IL_{sr['il_offset']:04x}",
                            "sink_hint": sr["sink_hint"],
                            "cs_path": sr["cs_path"],
                        }
                        for sr in const_str_inlines
                    ],
                    "sqlite_ms": round(sql_ms, 3),
                },
                ensure_ascii=False,
                indent=2,
            )
        )
        return

    print(f"=== Field XRefs for `{args.target}` (filter={args.access}) ===")
    for d in fdefs:
        cval = f" = {d['const_value']!r}" if d["const_value"] is not None else ""
        print(
            f"  [Def] {d['attrs']} {d['field_type']} {d['type_full_name']}::{d['name']}{cval}  ->  {d['cs_path']}"
        )

    for r in rows:
        tag = r["access_kind"].upper().ljust(5)
        loc = r["cs_path"] or "(no .cs)"
        if args.line and r["cs_path"]:
            ln = locate_line_in_cs(
                r["cs_path"],
                r["field_name"],
                method_scope=r["enclosing_method"] or r["name"],
            )
            if ln:
                loc = f"{loc}:{ln}"
        print(
            f"  [{tag}] {r['field_type_owner']}::{r['field_name']}  in  {format_caller_label(r)}  "
            f"({r['opcode']} @ IL_{r['il_offset']:04x})  ->  {loc}"
        )

    if const_str_inlines:
        print(f"  [Note] C# `const string` is inlined into `ldstr` at compile time ({len(const_str_inlines)} IL site(s)):")
        for sr in const_str_inlines:
            sink = f"  [sink: {sr['sink_hint']}]" if sr["sink_hint"] else ""
            print(f"    [ldstr @ IL_{sr['il_offset']:04x}] {format_caller_label(sr)}{sink}  ->  {sr['cs_path']}")

    total_ms = (time.perf_counter() - t0) * 1000.0
    print(f"\n[XRef] {len(rows)} field access site(s) | sqlite={sql_ms:.2f} ms | total={total_ms:.2f} ms")


def cmd_str(conn: sqlite3.Connection, args: argparse.Namespace, t0: float) -> None:
    t_sql0 = time.perf_counter()
    cur = conn.cursor()

    base_select = """
        SELECT sr.id AS ref_id, sr.il_offset, sr.ref_kind, sr.value, sr.sink_hint,
               m.id AS method_id, m.type_full_name, m.type_short_name, m.root_type_short,
               m.name, m.enclosing_method, m.signature AS caller_sig, m.cs_path AS method_cs_path,
               f.type_full_name AS field_owner, f.name AS field_name, f.attrs AS field_attrs, f.cs_path AS field_cs_path
        FROM string_refs sr
        LEFT JOIN methods m ON m.id = sr.caller_method_id
        LEFT JOIN fields f ON f.id = sr.owner_field_id
    """

    if args.contains:
        rows = cur.execute(
            base_select + " WHERE sr.value LIKE ? ORDER BY m.type_full_name, m.name, sr.il_offset LIMIT ?",
            (f"%{args.pattern}%", args.limit),
        ).fetchall()
    elif args.prefix:
        rows = cur.execute(
            base_select + " WHERE sr.value >= ? AND sr.value < ? ORDER BY sr.value, m.type_full_name LIMIT ?",
            (args.pattern, args.pattern + "\uffff", args.limit),
        ).fetchall()
    elif args.like:
        pat = args.pattern.replace("*", "%")
        rows = cur.execute(
            base_select + " WHERE sr.value LIKE ? ORDER BY m.type_full_name, m.name, sr.il_offset LIMIT ?",
            (pat, args.limit),
        ).fetchall()
    else:
        rows = cur.execute(
            base_select + " WHERE sr.value = ? ORDER BY m.type_full_name, m.name, sr.il_offset LIMIT ?",
            (args.pattern, args.limit),
        ).fetchall()

    sql_ms = (time.perf_counter() - t_sql0) * 1000.0

    if args.json:
        items = []
        for r in rows:
            cs_path = r["method_cs_path"] or r["field_cs_path"] or ""
            m_scope = (r["enclosing_method"] or r["name"]) if r["method_id"] is not None else ""
            owner = (
                format_caller_label(r)
                if r["method_id"] is not None
                else (f"{r['field_owner']}::{r['field_name']}" if r["field_owner"] else r["sink_hint"])
            )
            items.append(
                {
                    "ref_kind": r["ref_kind"],
                    "value": r["value"],
                    "owner": owner,
                    "il_offset": f"IL_{r['il_offset']:04x}" if r["il_offset"] >= 0 else None,
                    "sink_hint": r["sink_hint"],
                    "cs_path": cs_path,
                    "line": locate_line_in_cs(cs_path, f'"{r["value"]}"', method_scope=m_scope)
                    if args.line and cs_path
                    else None,
                }
            )
        print(
            json.dumps(
                {"query": args.pattern, "mode": "str", "results": items, "sqlite_ms": round(sql_ms, 3)},
                ensure_ascii=False,
                indent=2,
            )
        )
        return

    print(f"=== String XRefs for {args.pattern!r} ===")
    for r in rows:
        cs_path = r["method_cs_path"] or r["field_cs_path"] or "(no .cs)"
        m_scope = (r["enclosing_method"] or r["name"]) if r["method_id"] is not None else ""
        if args.line and cs_path != "(no .cs)":
            ln = locate_line_in_cs(cs_path, f'"{r["value"]}"', method_scope=m_scope)
            if ln:
                cs_path = f"{cs_path}:{ln}"

        if r["method_id"] is not None:
            owner = format_caller_label(r)
            il_str = f"IL_{r['il_offset']:04x}" if r["il_offset"] >= 0 else r["ref_kind"]
            sink = f"  [sink: {r['sink_hint']}]" if r["sink_hint"] else ""
            val_preview = f"  val={r['value']!r}" if (args.contains or args.prefix or args.like) else ""
            print(f"  [{r['ref_kind']} @ {il_str}] {owner}{sink}{val_preview}  ->  {cs_path}")
        elif r["field_owner"]:
            print(
                f"  [{r['ref_kind']}] {r['field_attrs']} {r['field_owner']}::{r['field_name']} = {r['value']!r}  ->  {cs_path}"
            )
        else:
            print(f"  [{r['ref_kind']}] {r['sink_hint']} = {r['value']!r}")

    total_ms = (time.perf_counter() - t0) * 1000.0
    print(f"\n[XRef] {len(rows)} string reference(s) | sqlite={sql_ms:.2f} ms | total={total_ms:.2f} ms")


def cmd_type(conn: sqlite3.Connection, args: argparse.Namespace, t0: float) -> None:
    t_sql0 = time.perf_counter()
    cur = conn.cursor()
    q = args.target.strip()

    if args.like or "*" in q or "%" in q:
        pat = q.replace("*", "%")
        types = cur.execute(
            """
            SELECT * FROM types
            WHERE full_name LIKE ? OR name LIKE ?
            ORDER BY assembly, full_name
            LIMIT ?
            """,
            (pat, pat, args.limit),
        ).fetchall()
    else:
        if "." in q:
            types = cur.execute("SELECT * FROM types WHERE full_name = ? ORDER BY id", (q,)).fetchall()
        else:
            types = cur.execute(
                """
                SELECT * FROM types WHERE name = ?
                UNION
                SELECT * FROM types WHERE root_name = ? AND name = ?
                ORDER BY id
                """,
                (q, q, q),
            ).fetchall()

    payload = []
    for t in types:
        tid = t["id"]
        fields = cur.execute("SELECT * FROM fields WHERE type_id = ? ORDER BY id", (tid,)).fetchall()
        methods = cur.execute("SELECT * FROM methods WHERE type_id = ? ORDER BY id", (tid,)).fetchall()
        subtypes = cur.execute(
            "SELECT full_name, cs_path FROM types WHERE base_type = ? ORDER BY full_name",
            (t["full_name"],),
        ).fetchall()
        nested = cur.execute(
            "SELECT full_name, kind FROM types WHERE root_name = ? AND id != ? AND name LIKE ? ORDER BY id",
            (t["root_name"], tid, t["name"] + "/%"),
        ).fetchall()
        payload.append((t, fields, methods, subtypes, nested))

    sql_ms = (time.perf_counter() - t_sql0) * 1000.0

    if args.json:
        print(
            json.dumps(
                {
                    "query": q,
                    "mode": "type",
                    "types": [
                        {
                            "type": dict(t),
                            "subtypes": [dict(s) for s in subtypes],
                            "nested_types": [dict(n) for n in nested],
                            "fields": [dict(f) for f in fields],
                            "methods": [dict(m) for m in methods],
                        }
                        for (t, fields, methods, subtypes, nested) in payload
                    ],
                    "sqlite_ms": round(sql_ms, 3),
                },
                ensure_ascii=False,
                indent=2,
            )
        )
        return

    print(f"=== Type Inspection for `{q}` ===")
    if not payload:
        print("  (No matching type found)")

    for t, fields, methods, subtypes, nested in payload:
        print(f"\n[{t['kind']}] {t['full_name']}  (assembly: {t['assembly']})")
        print(f"  CS File   : {t['cs_path'] or '(compiler-generated)'}")
        if t["base_type"]:
            print(f"  Base Type : {t['base_type']}")
        if t["interfaces"]:
            print(f"  Interfaces: {t['interfaces']}")
        if subtypes:
            sub_names = ", ".join(s["full_name"] for s in subtypes[:12])
            extra = f" (+{len(subtypes) - 12} more)" if len(subtypes) > 12 else ""
            print(f"  Derived({len(subtypes)}): {sub_names}{extra}")
        if nested:
            print(
                f"  Nested ({len(nested)}): "
                + ", ".join(n["full_name"] for n in nested[:8])
                + (" ..." if len(nested) > 8 else "")
            )

        if not args.summary:
            print(f"  Fields ({len(fields)}):")
            for f in fields:
                cval = f" = {f['const_value']!r}" if f["const_value"] is not None else ""
                print(f"    - {f['attrs']} {f['field_type']} {f['name']}{cval}")
            print(f"  Methods ({len(methods)}):")
            for m in methods:
                print(f"    - [{m['attrs']}] {m['signature']}  (IL={m['il_size']}B)")

    total_ms = (time.perf_counter() - t0) * 1000.0
    print(f"\n[XRef] {len(payload)} type(s) matched | sqlite={sql_ms:.2f} ms | total={total_ms:.2f} ms")


def cmd_stats(conn: sqlite3.Connection, db_path: str, t0: float) -> None:
    cur = conn.cursor()
    meta = {r["key"]: r["value"] for r in cur.execute("SELECT key, value FROM meta").fetchall()}
    size_bytes = os.path.getsize(db_path)
    mapped_types = cur.execute("SELECT COUNT(*) FROM types WHERE cs_path != ''").fetchone()[0]
    total_types = cur.execute("SELECT COUNT(*) FROM types").fetchone()[0]
    distinct_cs = cur.execute("SELECT COUNT(DISTINCT cs_path) FROM types WHERE cs_path != ''").fetchone()[0]

    print("=== WeMOBA Offline XRef SQLite Summary ===")
    print(f"  DB File         : {db_path}")
    print(f"  DB Size         : {size_bytes / (1024 * 1024):.2f} MB ({size_bytes:,} bytes)")
    print(f"  Build Duration  : {meta.get('build_seconds', '?')} s")
    print(f"  APK Source      : {meta.get('apk_source', '?')}")
    print(f"  Types           : {total_types:,} (mapped to .cs: {mapped_types:,}, distinct .cs files: {distinct_cs:,})")
    for tbl in ("methods", "fields", "call_refs", "field_refs", "string_refs"):
        cnt = cur.execute(f"SELECT COUNT(*) FROM {tbl}").fetchone()[0]
        print(f"  {tbl.ljust(15)} : {cnt:,}")
    total_ms = (time.perf_counter() - t0) * 1000.0
    print(f"\n[XRef] stats queried in {total_ms:.2f} ms")


def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(description="WeMOBA static IL XRef query tool (backed by ref-xref.sqlite)")
    p.add_argument("--db", default=DEFAULT_DB_REL, help="Path to ref-xref.sqlite")
    sub = p.add_subparsers(dest="cmd", required=True)

    p_callers = sub.add_parser("callers", help="Find incoming callers of a method (incl. polymorphic callvirt)")
    p_callers.add_argument("target", help="Type::Method, Namespace.Type::Method, Type.Method, or Method")
    p_callers.add_argument("--depth", type=int, default=1, help="Upstream call chain depth (default: 1)")
    p_callers.add_argument("--no-poly", action="store_true", help="Disable base-type/interface virtual callvirt resolution")
    p_callers.add_argument("--like", action="store_true", help="Enable SQL LIKE / * wildcard matching")
    p_callers.add_argument("--line", action="store_true", help="Resolve line number in mapped .cs file")
    p_callers.add_argument("--limit", type=int, default=500, help="Max rows to return")
    p_callers.add_argument("--json", action="store_true", help="Output JSON")

    p_callees = sub.add_parser("callees", help="Find outgoing callees of a method")
    p_callees.add_argument("source", help="Type::Method, Namespace.Type::Method, Type.Method, or Method")
    p_callees.add_argument("--depth", type=int, default=1, help="Downstream call chain depth (default: 1)")
    p_callees.add_argument("--app-only", action="store_true", help="Filter out System.* / UnityEngine.* callees")
    p_callees.add_argument("--like", action="store_true", help="Enable SQL LIKE / * wildcard matching")
    p_callees.add_argument("--line", action="store_true", help="Resolve line number in mapped .cs file")
    p_callees.add_argument("--limit", type=int, default=500, help="Max rows to return")
    p_callees.add_argument("--json", action="store_true", help="Output JSON")

    p_chain = sub.add_parser("chain", help="Show both incoming callers and outgoing callees")
    p_chain.add_argument("target", help="Type::Method or Method")
    p_chain.add_argument("--depth", type=int, default=2, help="Call chain depth in both directions (default: 2)")
    p_chain.add_argument("--no-poly", action="store_true", help="Disable base-type/interface virtual callvirt resolution")
    p_chain.add_argument("--app-only", action="store_true", help="Filter out System.* / UnityEngine.* callees")
    p_chain.add_argument("--like", action="store_true", help="Enable SQL LIKE / * wildcard matching")
    p_chain.add_argument("--line", action="store_true", help="Resolve line number in mapped .cs file")
    p_chain.add_argument("--limit", type=int, default=500, help="Max rows to return")

    p_field = sub.add_parser("field", help="Find field definition and read/write/addr sites")
    p_field.add_argument("target", help="Type::Field, Type.Field, or Field")
    p_field.add_argument("--access", choices=["all", "read", "write", "addr"], default="all", help="Filter access type")
    p_field.add_argument("--like", action="store_true", help="Enable SQL LIKE / * wildcard matching")
    p_field.add_argument("--line", action="store_true", help="Resolve line number in mapped .cs file")
    p_field.add_argument("--limit", type=int, default=500, help="Max rows to return")
    p_field.add_argument("--json", action="store_true", help="Output JSON")

    p_str = sub.add_parser("str", help="Find string constant references (ldstr, const fields, attributes)")
    p_str.add_argument("pattern", help="Exact string literal (or substring/wildcard with --contains/--like)")
    p_str.add_argument("--contains", action="store_true", help="Substring match (LIKE %pattern%)")
    p_str.add_argument("--prefix", action="store_true", help="Indexed prefix match")
    p_str.add_argument("--like", action="store_true", help="Wildcard match (* or %)")
    p_str.add_argument("--line", action="store_true", help="Locate line number in mapped .cs file")
    p_str.add_argument("--limit", type=int, default=500, help="Max rows to return")
    p_str.add_argument("--json", action="store_true", help="Output JSON")

    p_type = sub.add_parser("type", help="Inspect type hierarchy, fields, methods, and mapped .cs file")
    p_type.add_argument("target", help="Type short name or full name (e.g. BattleHero or Moba.BattleHero)")
    p_type.add_argument("--summary", action="store_true", help="Show only type header and hierarchy without member list")
    p_type.add_argument("--like", action="store_true", help="Wildcard match (* or %)")
    p_type.add_argument("--limit", type=int, default=50, help="Max types when using --like")
    p_type.add_argument("--json", action="store_true", help="Output JSON")

    sub.add_parser("stats", help="Display XRef database statistics")
    return p


def main() -> None:
    t0 = time.perf_counter()
    parser = build_parser()
    args = parser.parse_args()
    conn = open_db(args.db)
    try:
        if args.cmd == "callers":
            cmd_callers(conn, args, t0)
        elif args.cmd == "callees":
            cmd_callees(conn, args, t0)
        elif args.cmd == "chain":
            cmd_chain(conn, args, t0)
        elif args.cmd == "field":
            cmd_field(conn, args, t0)
        elif args.cmd == "str":
            cmd_str(conn, args, t0)
        elif args.cmd == "type":
            cmd_type(conn, args, t0)
        elif args.cmd == "stats":
            cmd_stats(conn, args.db, t0)
    finally:
        conn.close()


if __name__ == "__main__":
    main()
