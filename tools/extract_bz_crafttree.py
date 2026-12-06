#!/usr/bin/env python3
"""Export Below Zero's craft trees and blueprint/builder groups for the plugin's BzCraftTree module, so BZ-only items
can be crafted in Subnautica in the BZ-equivalent fabricator and menu path.

Below Zero defines its craft trees in code, not in data: CraftTree.<X>Scheme() methods build CraftNode trees
(new CraftNode(id, TreeAction, TechType).AddNode(...)), CraftTree.Initialize() binds them to tree ids and
CraftTree.GetTree(CraftTree.Type) to tree types. Blueprint/builder groups are the static initializer of
CraftData.groups (TechGroup -> TechCategory -> TechTypes). This tool parses those three things from the ilspycmd
decompile of BZ's Assembly-CSharp.dll (decomp/bz, see CLAUDE.md "First tasks"), resolves every TechType / TechGroup /
TechCategory name against the enums in the BZ and SN DLLs (tools/dotnet_types.py; a name the DLL lacks means the
decompile is stale -> error), and adds what the runtime needs to decide:
  * which crafted TechTypes are BZ-only (data/bz_items/bz_items.json "techTypes", tools/extract_bz_items.py),
  * whether each has a BZ recipe there ("techData") and whether every ingredient resolves in SN (SN value, or a
    BZ-only value that BzItems registers) -- nodes without a recipe are flagged,
  * how BZ unlocks it: PDADataV2 defaultTech / compoundTech (read from BZ's main scene bundle, same reader as
    extract_bz_items.py), scanner blueprints and analysisTech unlocks (bz_pda.json),
  * for BZ-only items in builder groups: classId (bz_items.json), BZ prefab key (BZ prefabs.db), its bundle (BZ
    catalog decoded by tools/decode_bz_catalog.py -> data/bz_aa/bz_catalog.json.gz) and whether SN loads it
    (data/bz_aa/bundle_map.json "refused", converted.json classes_stripped),
  * BZ's English names of craft-tree tabs (<treeId>Menu_<tab>, BZ LanguageFiles/English.json) for tabs SN lacks.

This file contains no game content: it only knows the shape of the C# the decompiler emits. Output (game data,
never tracked): <SN>/BepInEx/plugins/TaleOfTwoWaters/data/bz_items/bz_crafttree.json and a manifest in
reports/bz_crafttree/. Read-only on both installs. Python stdlib only.

usage:
  python tools/extract_bz_crafttree.py --sn "<Subnautica dir>" --bz "<SubnauticaZero dir>" [--decomp decomp/bz]
         [--no-pda] [--dry-run]
"""
from __future__ import annotations

import argparse
import gzip
import hashlib
import json
import re
import sys
from collections import Counter
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from decode_bz_catalog import read_prefabs_db  # noqa: E402
from dotnet_types import enum_values  # noqa: E402
from t2w_common import die, find_data_dir, is_inside  # noqa: E402

PLUGIN_REL = Path("BepInEx/plugins/TaleOfTwoWaters")
BUILDER_GROUPS = ("BasePieces", "ExteriorModules", "InteriorPieces", "InteriorModules", "Miscellaneous")

# ------------------------------------------------------------------ C# expression parser (decompiler output shape)

TOKEN = re.compile(r'"(?:[^"\\]|\\.)*"|[A-Za-z_][A-Za-z_0-9]*|\S')


class Unsupported(Exception):
    pass


class Parser:
    def __init__(self, text: str):
        self.t = TOKEN.findall(text)
        self.i = 0

    def peek(self, k: int = 0):
        j = self.i + k
        return self.t[j] if j < len(self.t) else None

    def take(self, want: str | None = None) -> str:
        tok = self.peek()
        if tok is None or (want is not None and tok != want):
            raise Unsupported(f"expected {want!r}, got {tok!r} at token {self.i}")
        self.i += 1
        return tok

    def expr(self):
        if self.peek() == "new":
            node = self.craft_node()
            while self.peek() == ".":
                self.take(".")
                if self.take() != "AddNode":
                    raise Unsupported("only .AddNode(...) chains are understood")
                self.take("(")
                node["nodes"].append(self.expr())
                while self.peek() == ",":
                    self.take(",")
                    node["nodes"].append(self.expr())
                self.take(")")
            return node
        # call of another scheme method without arguments: return FooScheme();
        name = self.take()
        if re.fullmatch(r"[A-Za-z_]\w*", name) and self.peek() == "(" and self.peek(1) == ")":
            self.take("(")
            self.take(")")
            return {"alias": name}
        raise Unsupported(f"unexpected token {name!r}")

    def craft_node(self):
        self.take("new")
        self.take("CraftNode")
        self.take("(")
        tok = self.take()
        if not tok.startswith('"'):
            raise Unsupported("CraftNode id is not a string literal (parameterized scheme)")
        node = {"id": json.loads(tok), "action": "None", "techTypeName": None, "nodes": []}
        while self.peek() == ",":
            self.take(",")
            kind = self.take()
            self.take(".")
            val = self.take()
            if kind == "TreeAction":
                node["action"] = val
            elif kind == "TechType":
                node["techTypeName"] = val
            else:
                raise Unsupported(f"CraftNode argument {kind}.{val}")
        self.take(")")
        return node


def parse_craft_tree(text: str):
    schemes, unsupported = {}, {}
    for m in re.finditer(r"private static CraftNode (\w+)\(([^)]*)\)\s*\{\s*return (.*?);\s*\}", text, re.S):
        name, params, body = m.group(1), m.group(2).strip(), m.group(3)
        if params:
            unsupported[name] = "takes parameters: " + params
            continue
        try:
            p = Parser(body)
            schemes[name] = p.expr()
            if p.peek() is not None:
                raise Unsupported("trailing tokens")
        except Unsupported as e:
            unsupported[name] = str(e)
    fields = {}
    for m in re.finditer(r"(\w+) = new CraftTree\(\"([^\"]*)\", (\w+)\(([^)]*)\)\);", text):
        fields[m.group(1)] = {"id": m.group(2), "scheme": m.group(3), "arg": m.group(4).strip() or None}
    m = re.search(r"public static CraftTree GetTree\(Type treeType\)(.*?)\n\t\}", text, re.S)
    if not m:
        die("CraftTree.GetTree(Type) not found in the decompile")
    types = dict(re.findall(r"Type\.(\w+) => (\w+)", m.group(1)))
    em = re.search(r"public enum Type\s*\{(.*?)\}", text, re.S)
    type_names = [x.strip() for x in em.group(1).split(",") if x.strip()] if em else []
    return schemes, unsupported, fields, types, type_names


def parse_groups(text: str):
    start = text.find("groups = new Dictionary<TechGroup")
    end = text.find("};", start)
    if start < 0 or end < 0:
        die("CraftData.groups initializer not found in the decompile")
    out, g, c = [], None, None
    for m in re.finditer(r"\bTechGroup\.(\w+)|\bTechCategory\.(\w+)|\bTechType\.(\w+)", text[start:end]):
        if m.group(1):
            g, c = m.group(1), None
        elif m.group(2):
            c = m.group(2)
            out.append({"group": g, "category": c, "techTypes": []})
        else:
            if not out or out[-1]["category"] != c:
                die("CraftData.groups: TechType outside a category")
            out[-1]["techTypes"].append(m.group(3))
    return out


# ------------------------------------------------------------------ helpers

def sha256(p: Path) -> str:
    return hashlib.sha256(p.read_bytes()).hexdigest()


def read_language_tabs(path: Path) -> dict[str, str]:
    """<tree>Menu_<tab> keys of a BZ language file (LitJson with // comments; only these simple lines are read)."""
    out = {}
    if not path.is_file():
        return out
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        m = re.match(r'\s*"(\w+Menu_\w+)"\s*:\s*"((?:[^"\\]|\\.)*)"', line)
        if m:
            out[m.group(1)] = json.loads('"' + m.group(2) + '"')
    return out


def read_pda_unlocks(bz_data: Path, layouts: Path, index: Path):
    """defaultTech and compoundTech of BZ's PDADataV2 (needs reports/layouts/bz.json and reports/bz_convert/index_bz.json)."""
    from extract_bz_items import BundleObjects, find_pda_v2  # noqa: E402  (heavy imports only when needed)
    from unity_layouts import Layouts  # noqa: E402
    lay = Layouts(layouts)
    idx = json.loads(index.read_text(encoding="utf-8"))
    aa = bz_data / "StreamingAssets" / "aa" / "StandaloneWindows64"
    bo = BundleObjects(aa, lay, idx)
    _, _, val = find_pda_v2(aa, bo)
    compound = [{"techType": e["techType"], "dependencies": list(e["dependencies"])} for e in val.get("compoundTech", [])]
    return list(val.get("defaultTech", [])), compound


class Bundles:
    """BZ prefab key -> own bundle, and whether SN loads it (shipped / converted with stripped classes / refused)."""

    def __init__(self, aa_data: Path):
        self.ok = False
        cat_f, map_f, conv_f = aa_data / "bz_catalog.json.gz", aa_data / "bundle_map.json", aa_data / "converted.json"
        if not (cat_f.is_file() and map_f.is_file() and conv_f.is_file()):
            return
        cat = json.load(gzip.open(cat_f, "rt", encoding="utf-8"))
        self.keys = {k: i for i, k in enumerate(cat["keys"]) if isinstance(k, str)}
        self.key_locs, self.locs = cat["keyLocations"], cat["locations"]
        self.refused = set(json.loads(map_f.read_text(encoding="utf-8")).get("refused", []))
        conv = json.loads(conv_f.read_text(encoding="utf-8"))
        self.converted = conv.get("bundles", {})
        self.ok = True

    def info(self, key: str) -> dict:
        if not self.ok:
            return {"bundleState": "unknown (data/bz_aa missing)"}
        i = self.keys.get(key)
        if i is None:
            return {"bundleState": "not in BZ catalog"}
        stem = Path(key).stem.lower() + ".prefab_"
        bundle = None
        for li in self.key_locs[i]:
            loc = self.locs[li]
            deps = [self.locs[d]["id"].replace("\\", "/").rsplit("/", 1)[-1] for d in loc.get("d", [])]
            bundle = next((b for b in deps if b.lower().startswith(stem)), deps[0] if deps else None)
            if bundle:
                break
        if bundle is None:
            return {"bundleState": "no bundle"}
        if bundle in self.converted:
            c = self.converted[bundle]
            return {"bundle": bundle, "bundleState": "converted", "stripped": sorted(set(c.get("classes_stripped", [])))}
        if bundle in self.refused:
            return {"bundle": bundle, "bundleState": "refused"}
        return {"bundle": bundle, "bundleState": "shipped"}


# ------------------------------------------------------------------ main

def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", required=True, type=Path)
    ap.add_argument("--bz", required=True, type=Path)
    ap.add_argument("--decomp", type=Path, default=Path("decomp/bz"), help="ilspycmd -p output of BZ's Assembly-CSharp.dll")
    ap.add_argument("--out", type=Path, help="output folder; default <SN>/" + str(PLUGIN_REL / "data/bz_items"))
    ap.add_argument("--converted", type=Path,
                    help="convert_bz_bundles.py output folder (default <SN>/" + str(PLUGIN_REL / "data/bz_aa") + ")")
    ap.add_argument("--report", type=Path, default=Path("reports/bz_crafttree"))
    ap.add_argument("--layouts", type=Path, default=Path("reports/layouts/bz.json"))
    ap.add_argument("--index", type=Path, default=Path("reports/bz_convert/index_bz.json"))
    ap.add_argument("--no-pda", action="store_true", help="skip PDADataV2 defaultTech/compoundTech (no layouts/index needed)")
    ap.add_argument("--dry-run", action="store_true")
    a = ap.parse_args()

    sn_data, bz_data = find_data_dir(a.sn), find_data_dir(a.bz)
    out = a.out or (a.sn / PLUGIN_REL / "data" / "bz_items")
    for p in (out, a.report):
        for root in (a.sn, a.bz):
            if is_inside(p, root) and not is_inside(p, a.sn / PLUGIN_REL):
                die(f"refusing to write into a game install outside {a.sn / PLUGIN_REL}: {p}")
    ct_f, cd_f = a.decomp / "CraftTree.cs", a.decomp / "CraftData.cs"
    for f in (ct_f, cd_f):
        if not f.is_file():
            die(f"{f} missing: decompile BZ's Assembly-CSharp.dll first (CLAUDE.md, ilspycmd -p -o decomp/bz ...)")
    items_f, pda_f = out / "bz_items.json", out / "bz_pda.json"
    if not items_f.is_file():
        die(f"{items_f} missing: run tools/extract_bz_items.py first")
    items = json.loads(items_f.read_text(encoding="utf-8"))
    pda = json.loads(pda_f.read_text(encoding="utf-8")) if pda_f.is_file() else {"scanner": [], "analysisTech": []}

    bz_dll, sn_dll = bz_data / "Managed" / "Assembly-CSharp.dll", sn_data / "Managed" / "Assembly-CSharp.dll"
    bz_tech, sn_tech = enum_values(bz_dll, "TechType"), enum_values(sn_dll, "TechType")
    bz_groups_enum, bz_cats_enum = enum_values(bz_dll, "TechGroup"), enum_values(bz_dll, "TechCategory")
    sn_vals = set(sn_tech.values())
    bz_only = {n: int(v) for n, v in items["techTypes"].items()}
    bz_only_vals = set(bz_only.values())
    recipes = {e["techType"]: e for e in items["techData"]["entries"]}
    class_ids = items.get("classIds", {})
    st = Counter()

    def tech(name: str) -> int:
        if name not in bz_tech:
            die(f"TechType.{name} from the decompile is not in BZ's Assembly-CSharp.dll (stale decompile?)")
        return bz_tech[name]

    def source(v: int) -> str:
        return "bz" if v in bz_only_vals else "sn" if v in sn_vals else "missing"

    # ---- unlock sources ----
    default_tech, compound = ([], []) if a.no_pda else read_pda_unlocks(bz_data, a.layouts, a.index) \
        if a.layouts.is_file() and a.index.is_file() else (None, None)
    if default_tech is None:
        print(f"warning: {a.layouts} or {a.index} missing: defaultTech/compoundTech not exported (use --no-pda to silence)")
        default_tech, compound = [], []
    default_set = set(default_tech)
    unlock_by = {}
    for e in pda.get("scanner", []):
        if e.get("blueprint"):
            unlock_by.setdefault(e["blueprint"], []).append(f"scan:{e.get('keyName')}")
    for e in pda.get("analysisTech", []):
        for v in e.get("unlockTechTypes", []):
            unlock_by.setdefault(v, []).append(f"analysis:{e.get('techTypeName')}")
    for e in compound:
        unlock_by.setdefault(e["techType"], []).append("compound")

    def unlocks(v: int) -> list:
        u = (["default"] if v in default_set else []) + unlock_by.get(v, [])
        return u

    # ---- craft trees ----
    ct_text = ct_f.read_text(encoding="utf-8-sig")
    schemes, unsupported, fields, types, type_names = parse_craft_tree(ct_text)
    trees, crafts, tabs = [], [], []
    lang = read_language_tabs(bz_data / "StreamingAssets" / "SNUnmanagedData" / "LanguageFiles" / "English.json")
    seen_scheme = {}
    for tname in type_names:
        field = types.get(tname)
        if not field or field not in fields:
            continue
        f = fields[field]
        scheme = f["scheme"]
        if f["arg"] is not None or scheme not in schemes:
            trees.append({"type": tname, "id": f["id"], "scheme": scheme,
                          "skipped": unsupported.get(scheme, "parameterized scheme")})
            st["trees skipped"] += 1
            continue
        root = schemes[scheme]
        alias = None
        while "alias" in root:
            alias = root["alias"]
            if alias not in schemes:
                break
            root = schemes[alias]
        if "alias" in root:
            trees.append({"type": tname, "id": f["id"], "scheme": scheme, "skipped": "alias of unknown scheme"})
            continue
        same_as = seen_scheme.get(alias or scheme)
        seen_scheme.setdefault(alias or scheme, tname)
        trees.append({"type": tname, "id": f["id"], "scheme": scheme, "sameAs": same_as, "root": root})
        st["trees"] += 1

        def walk(node, path):
            for ch in node["nodes"]:
                if ch["action"] == "Expand":
                    key = f"{f['id']}Menu_{ch['id']}"
                    tabs.append({"tree": tname, "path": path, "id": ch["id"], "text": lang.get(key)})
                    walk(ch, path + [ch["id"]])
                elif ch["action"] == "Craft" and ch["techTypeName"]:
                    v = tech(ch["techTypeName"])
                    ch["techType"] = v
                    r = recipes.get(v)
                    ings = [{"techType": i["techType"], "amount": i.get("amount", 1),
                             "name": next((n for n, x in bz_tech.items() if x == i["techType"]), str(i["techType"])),
                             "source": source(i["techType"])} for i in (r or {}).get("ingredients", [])]
                    crafts.append({"tree": tname, "treeId": f["id"], "sameAs": same_as, "path": path, "nodeId": ch["id"],
                                   "techType": v, "name": ch["techTypeName"], "bzOnly": v in bz_only_vals,
                                   "recipe": r is not None, "ingredients": ings,
                                   "ingredientsOk": all(i["source"] != "missing" for i in ings),
                                   "unlock": unlocks(v)})
        walk(root, [])

    # ---- groups ----
    cd_text = cd_f.read_text(encoding="utf-8-sig")
    groups = parse_groups(cd_text)
    group_out, buildables = [], []
    bz_prefabs = read_prefabs_db(bz_data / "StreamingAssets" / "SNUnmanagedData" / "prefabs.db")
    bundles = Bundles(a.converted or (a.sn / PLUGIN_REL / "data" / "bz_aa"))
    for g in groups:
        if g["group"] not in bz_groups_enum or g["category"] not in bz_cats_enum:
            die(f"TechGroup.{g['group']} / TechCategory.{g['category']} not in BZ's DLL (stale decompile?)")
        entries = []
        for n in g["techTypes"]:
            v = tech(n)
            e = {"name": n, "techType": v, "bzOnly": v in bz_only_vals}
            entries.append(e)
            if e["bzOnly"] and g["group"] in BUILDER_GROUPS:
                r = recipes.get(v)
                cid = class_ids.get(str(v))
                b = {"name": n, "techType": v, "group": g["group"], "category": g["category"],
                     "recipe": r is not None, "buildableFlag": bool(r and r.get("buildable")),
                     "ingredientsOk": all(source(i["techType"]) != "missing" for i in (r or {}).get("ingredients", [])),
                     "classId": cid, "prefab": bz_prefabs.get(cid) if cid else None, "unlock": unlocks(v)}
                if b["prefab"]:
                    b.update(bundles.info(b["prefab"]))
                buildables.append(b)
        group_out.append({"group": g["group"], "category": g["category"], "techTypes": entries})

    bz_crafts = [c for c in crafts if c["bzOnly"]]
    st["craft nodes"] = len(crafts)
    st["craft nodes BZ-only"] = len(bz_crafts)
    st["craft nodes BZ-only without recipe"] = sum(1 for c in bz_crafts if not c["recipe"])
    st["craft nodes BZ-only with unresolved ingredients"] = sum(1 for c in bz_crafts if not c["ingredientsOk"])
    st["craft nodes BZ-only without a known unlock path"] = sum(1 for c in bz_crafts if not c["unlock"])
    st["craft nodes BZ-only unlocked at start in BZ"] = sum(1 for c in bz_crafts if "default" in c["unlock"])
    st["tabs"] = len(tabs)
    st["tabs without BZ English name"] = sum(1 for t in tabs if not t["text"])
    st["groups"] = len(group_out)
    st["group entries BZ-only"] = sum(1 for g in group_out for e in g["techTypes"] if e["bzOnly"])
    st["buildables BZ-only"] = len(buildables)
    for b in buildables:
        st[f"buildables bundle {b.get('bundleState', 'no classId/prefab')}"] += 1
    st["defaultTech"] = len(default_tech)
    st["defaultTech BZ-only"] = sum(1 for v in default_tech if v in bz_only_vals)
    st["compoundTech"] = len(compound)

    doc = {
        "format": 1,
        "notes": "BZ craft trees (CraftTree.<X>Scheme), CraftData.groups, PDADataV2 defaultTech/compoundTech and "
                 "per-node recipe/ingredient/unlock checks. Built by tools/extract_bz_crafttree.py; game data, never tracked.",
        "trees": trees,
        "tabs": tabs,
        "crafts": crafts,
        "groups": group_out,
        "buildables": buildables,
        "defaultTech": default_tech,
        "compoundTech": compound,
    }
    manifest = {
        "inputs": {"CraftTree.cs": sha256(ct_f), "CraftData.cs": sha256(cd_f), "bz Assembly-CSharp.dll": sha256(bz_dll),
                   "bz_items.json": sha256(items_f), "bz_pda.json": sha256(pda_f) if pda_f.is_file() else None},
        "stats": dict(st),
        "unsupportedSchemes": unsupported,
        "bzOnlyCraftsWithoutUnlock": [f"{c['tree']}:{'/'.join(c['path'])}/{c['name']}" for c in bz_crafts if not c["unlock"]],
        "bzOnlyCraftsWithProblems": [f"{c['tree']}:{c['name']} recipe={c['recipe']} ingredientsOk={c['ingredientsOk']}"
                                     for c in bz_crafts if not c["recipe"] or not c["ingredientsOk"]],
    }
    if not a.dry_run:
        for d in (out, a.report):
            d.mkdir(parents=True, exist_ok=True)
            (d / "bz_crafttree.json").write_text(json.dumps(doc, indent=1), encoding="utf-8")
        (a.report / "manifest.json").write_text(json.dumps(manifest, indent=1), encoding="utf-8")
    print(f"trees: {', '.join(t['type'] + ('' if 'root' in t else ' (skipped)') for t in trees)}")
    for k, v in sorted(st.items()):
        print(f"  {k}: {v}")
    if unsupported:
        print(f"  schemes not parsed: {unsupported}")
    print("dry run, nothing written" if a.dry_run else f"wrote {out / 'bz_crafttree.json'} and {a.report}")


if __name__ == "__main__":
    main()
