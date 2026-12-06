"""Offline FMOD bank survey for BzAudio (Subnautica base + Below Zero banks).

Uses Subnautica's own fmodstudio.dll (FMOD 2.1.15) through ctypes with the NOSOUND output, so nothing is
played and neither game is started. Reads banks straight from both installs (read-only) and writes JSON
reports under reports/fmod/ (git-ignored).

  python tools/fmod_banks.py dump      # per game: bank GUIDs, events, buses, VCAs, strings (path -> GUID)
  python tools/fmod_banks.py compare   # collisions between the two games (needs dump)
  python tools/fmod_banks.py merge [--banks=Env.bank,...] [--every=N] [--mmap]
                                       # load SN banks, then BZ banks with the same rewrites BzAudio does, start
                                       # every BZ-only event, unload, release (needs dump). --mmap loads through a
                                       # copy-on-write mapping instead of the file callbacks.
"""
import ctypes as C
import json
import os
import sys
import uuid

SN = r"C:\Program Files (x86)\Steam\steamapps\common\Subnautica"
BZ = r"C:\Program Files (x86)\Steam\steamapps\common\SubnauticaZero"
SN_SA = os.path.join(SN, "Subnautica_Data", "StreamingAssets")
BZ_SA = os.path.join(BZ, "SubnauticaZero_Data", "StreamingAssets")
DLL = os.path.join(SN, "Subnautica_Data", "Plugins", "x86_64", "fmodstudio.dll")
OUT = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "reports", "fmod")
HEADER_VERSION = 0x00020115

fm = C.WinDLL(DLL)
P = C.c_void_p


class GUID(C.Structure):
    _fields_ = [("d", C.c_ubyte * 16)]

    def s(self):
        return str(uuid.UUID(bytes_le=bytes(self.d)))


def g(s):
    x = GUID()
    C.memmove(x.d, uuid.UUID(s).bytes_le, 16)
    return x


def ck(r, what):
    if r != 0:
        raise RuntimeError(f"{what}: FMOD error {r}")


def new_system():
    s = P()
    ck(fm.FMOD_Studio_System_Create(C.byref(s), HEADER_VERSION), "create")
    core = P()
    ck(fm.FMOD_Studio_System_GetCoreSystem(s, C.byref(core)), "core")
    ck(fm.FMOD_System_SetOutput(core, 2), "nosound")  # FMOD_OUTPUTTYPE_NOSOUND
    ck(fm.FMOD_Studio_System_Initialize(s, 256, 0, 0, None), "init")
    return s


def load_file(s, path):
    b = P()
    r = fm.FMOD_Studio_System_LoadBankFile(s, path.encode("utf-8"), 0, C.byref(b))
    return r, b


def path_of(fn, h):
    buf = C.create_string_buffer(512)
    n = C.c_int()
    r = fn(h, buf, 512, C.byref(n))
    return buf.value.decode("utf-8", "replace") if r == 0 else None


def id_of(fn, h):
    x = GUID()
    fn(h, C.byref(x))
    return x.s()


def handle_list(count_fn, list_fn, bank):
    n = C.c_int()
    count_fn(bank, C.byref(n))
    arr = (P * max(n.value, 1))()
    got = C.c_int()
    list_fn(bank, arr, n.value, C.byref(got))
    return [P(arr[i]) for i in range(got.value)]  # wrap: a bare int would be passed as 32-bit


def describe_bank(bank):
    d = {"id": id_of(fm.FMOD_Studio_Bank_GetID, bank), "path": path_of(fm.FMOD_Studio_Bank_GetPath, bank)}
    d["events"] = {id_of(fm.FMOD_Studio_EventDescription_GetID, e): path_of(fm.FMOD_Studio_EventDescription_GetPath, e)
                   for e in handle_list(fm.FMOD_Studio_Bank_GetEventCount, fm.FMOD_Studio_Bank_GetEventList, bank)}
    d["buses"] = {id_of(fm.FMOD_Studio_Bus_GetID, e): path_of(fm.FMOD_Studio_Bus_GetPath, e)
                  for e in handle_list(fm.FMOD_Studio_Bank_GetBusCount, fm.FMOD_Studio_Bank_GetBusList, bank)}
    d["vcas"] = {id_of(fm.FMOD_Studio_VCA_GetID, e): path_of(fm.FMOD_Studio_VCA_GetPath, e)
                 for e in handle_list(fm.FMOD_Studio_Bank_GetVCACount, fm.FMOD_Studio_Bank_GetVCAList, bank)}
    n = C.c_int()
    fm.FMOD_Studio_Bank_GetStringCount(bank, C.byref(n))
    strings = {}
    for i in range(n.value):
        x = GUID()
        buf = C.create_string_buffer(512)
        got = C.c_int()
        if fm.FMOD_Studio_Bank_GetStringInfo(bank, i, C.byref(x), buf, 512, C.byref(got)) == 0:
            strings[buf.value.decode("utf-8", "replace")] = x.s()
    if strings:
        d["strings"] = strings
    return d


def banks_in(folder):
    return sorted(f for f in os.listdir(folder) if f.endswith(".bank"))


def dump():
    os.makedirs(OUT, exist_ok=True)
    for game, folder in (("sn", SN_SA), ("bz", BZ_SA)):
        s = new_system()
        names = banks_in(folder)
        # strings first, then master, then the rest (the game's own order)
        names.sort(key=lambda n: (0 if n.endswith(".strings.bank") else 1 if n.startswith("Master Bank") else 2, n))
        res = {}
        for n in names:
            r, b = load_file(s, os.path.join(folder, n))
            if r != 0:
                res[n] = {"load_error": r}
                continue
            d = describe_bank(b)
            d["size"] = os.path.getsize(os.path.join(folder, n))
            res[n] = d
        fm.FMOD_Studio_System_Release(s)
        with open(os.path.join(OUT, f"{game}_banks.json"), "w", encoding="utf-8") as f:
            json.dump(res, f, indent=1)
        print(game, {n: (v.get("id"), len(v.get("events", {})), len(v.get("buses", {})), len(v.get("vcas", {})),
                         len(v.get("strings", {}))) for n, v in res.items()})


def read(game):
    with open(os.path.join(OUT, f"{game}_banks.json"), encoding="utf-8") as f:
        return json.load(f)


def compare():
    sn, bz = read("sn"), read("bz")
    sn_ids = {v["id"]: n for n, v in sn.items() if "id" in v}
    sn_events = {k: p for v in sn.values() for k, p in v.get("events", {}).items()}
    sn_buses = {k: p for v in sn.values() for k, p in v.get("buses", {}).items()}
    sn_vcas = {k: p for v in sn.values() for k, p in v.get("vcas", {}).items()}
    sn_strings = sn["Master Bank.strings.bank"]["strings"]
    bz_strings = bz["Master Bank.strings.bank"]["strings"]
    sn_path_by_guid = {v: k for k, v in sn_strings.items()}
    rep = {"banks": {}, "bus_missing_in_sn": {}, "vca_missing_in_sn": {}}
    for n, v in bz.items():
        if "id" not in v:
            continue
        evs = v.get("events", {})
        same_guid = [k for k in evs if k in sn_events]
        same_guid_diff_path = [(k, evs[k], sn_events[k]) for k in same_guid if evs[k] != sn_events[k]]
        path_in_sn = [p for p in evs.values() if p in sn_strings]
        path_in_sn_diff_guid = [p for k, p in evs.items() if p in sn_strings and sn_strings[p] != k]
        rep["banks"][n] = {
            "bank_id": v["id"],
            "bank_id_collides_with": sn_ids.get(v["id"]),
            "size": v.get("size"),
            "events": len(evs),
            "event_guid_also_in_sn": len(same_guid),
            "event_guid_also_in_sn_other_path": same_guid_diff_path[:20],
            "event_path_also_in_sn": len(path_in_sn),
            "event_path_also_in_sn_other_guid": len(path_in_sn_diff_guid),
            "bz_only_events": len(evs) - len(path_in_sn),
        }
    for k, p in bz["Master Bank.bank"].get("buses", {}).items():
        if k not in sn_buses:
            rep["bus_missing_in_sn"][k] = p
    for k, p in bz["Master Bank.bank"].get("vcas", {}).items():
        if k not in sn_vcas:
            rep["vca_missing_in_sn"][k] = p
    # bus paths that exist in both but with different GUIDs
    sn_bus_by_path = {p: k for k, p in sn_buses.items()}
    rep["bus_same_path_other_guid"] = {p: [k, sn_bus_by_path[p]] for k, p in bz["Master Bank.bank"]["buses"].items()
                                       if p in sn_bus_by_path and sn_bus_by_path[p] != k}
    rep["strings"] = {"sn": len(sn_strings), "bz": len(bz_strings),
                      "bz_paths_not_in_sn": sum(1 for p in bz_strings if p not in sn_strings),
                      "same_path_other_guid": sum(1 for p, k in bz_strings.items() if p in sn_strings and sn_strings[p] != k),
                      "bz_guid_used_by_sn_for_other_path": sum(1 for p, k in bz_strings.items()
                                                               if k in sn_path_by_guid and sn_path_by_guid[k] != p)}
    with open(os.path.join(OUT, "compare.json"), "w", encoding="utf-8") as f:
        json.dump(rep, f, indent=1)
    print(json.dumps({k: v for k, v in rep.items() if k != "banks"}, indent=1)[:6000])
    for n, b in rep["banks"].items():
        print(n, {k: v for k, v in b.items() if k != "event_guid_also_in_sn_other_path"})


# ---- merge test: the same rules as BzAudio (src/TaleOfTwoWaters/Systems/BzAudioBanks.cs) ----------------------------------------------------
import hashlib
import struct

OPEN_CB = C.CFUNCTYPE(C.c_int, C.c_char_p, C.POINTER(C.c_uint), C.POINTER(C.c_void_p), C.c_void_p)
CLOSE_CB = C.CFUNCTYPE(C.c_int, C.c_void_p, C.c_void_p)
READ_CB = C.CFUNCTYPE(C.c_int, C.c_void_p, C.c_void_p, C.c_uint, C.POINTER(C.c_uint), C.c_void_p)
SEEK_CB = C.CFUNCTYPE(C.c_int, C.c_void_p, C.c_uint, C.c_void_p)


class BANK_INFO(C.Structure):
    _fields_ = [("size", C.c_int), ("userdata", C.c_void_p), ("userdatalength", C.c_int),
                ("open", OPEN_CB), ("close", CLOSE_CB), ("read", READ_CB), ("seek", SEEK_CB)]


def derived_guid(orig):
    """Same as BzAudio.Derive: MD5("TaleOfTwoWaters:" + guid "D" lower), RFC 4122 version 3 bits."""
    h = bytearray(hashlib.md5(("TaleOfTwoWaters:" + orig.lower()).encode("utf-8")).digest())
    h[6] = (h[6] & 0x0F) | 0x30
    h[8] = (h[8] & 0x3F) | 0x80
    return str(uuid.UUID(bytes=bytes(h)))


def metadata_end(path):
    """Offset of the SND chunk (sample data); everything before it is metadata that GUID patching touches."""
    with open(path, "rb") as f:
        size = os.path.getsize(path)
        pos = 12
        while pos + 8 <= size:
            f.seek(pos)
            cid, cs = f.read(4), struct.unpack("<I", f.read(4))[0]
            if cid == b"SND ":
                return pos
            pos += 8 + cs + (cs & 1)
    return size


# Leaf chunks whose body starts with the object's own GUID (surveyed over all 43 banks of both games).
OBJECT_CHUNKS = {b"BNKI", b"WAIB", b"GBSB", b"MBSB", b"EVTB", b"TLNB", b"IBSB", b"CURV", b"CTRL", b"MODB",
                 b"BEFB", b"SEFB", b"EVIB", b"PMLB", b"MUIB", b"TRNB", b"MAP ", b"PRMB", b"SNAB", b"SPIB", b"RBSB",
                 b"VCAB", b"SCEF"}


# Object chunks whose GUID must not be rewritten: MODB ids look computed (not random v4); rewriting one makes
# FMOD refuse the bank (ERR_FILE_BAD), measured on Secret.bank.
NO_REMAP = {b"MODB"}


def object_ids(buf, remappable=False):
    """GUIDs of the objects a bank's metadata defines (strings in bytes_le form)."""
    out = set()

    def walk(pos, end):
        while pos + 8 <= end:
            cid = bytes(buf[pos:pos + 4])
            cs = struct.unpack("<I", buf[pos + 4:pos + 8])[0]
            if cid == b"LIST":
                walk(pos + 12, min(end, pos + 8 + cs))
            elif cid in OBJECT_CHUNKS and cs >= 16 and not (remappable and cid in NO_REMAP):
                out.add(bytes(buf[pos + 8:pos + 24]))
            pos += 8 + cs + (cs & 1)
    walk(12, len(buf))
    return out


def head_of(path):
    with open(path, "rb") as f:
        return bytearray(f.read(metadata_end(path)))


def patch(buf, pairs):
    """One pass over buf; each 16-byte match is rewritten once (no chaining when a target is also a source,
    e.g. BZ vca:/SFX has SN's vca:/Master GUID). Same algorithm as SeatruckPort's FmodBankPatcher."""
    table = {uuid.UUID(a).bytes_le: uuid.UUID(b).bytes_le for a, b in pairs}
    counts = {a: 0 for a, _ in pairs}
    first = {k[0] for k in table}
    i, last = 0, len(buf) - 16
    names = {uuid.UUID(a).bytes_le: a for a, _ in pairs}
    while i <= last:
        if buf[i] in first:
            k = bytes(buf[i:i + 16])
            t = table.get(k)
            if t is not None:
                buf[i:i + 16] = t
                counts[names[k]] += 1
                i += 16
                continue
        i += 1
    return counts


def chunk_ids(buf, kind):
    """GUIDs of every leaf chunk of one type, e.g. b"RBSB" (return buses) in a master bank."""
    out = []

    def walk(pos, end):
        while pos + 8 <= end:
            cid = bytes(buf[pos:pos + 4])
            cs = struct.unpack("<I", buf[pos + 4:pos + 8])[0]
            if cid == b"LIST":
                walk(pos + 12, min(end, pos + 8 + cs))
            elif cid == kind and cs >= 16:
                out.append(str(uuid.UUID(bytes_le=bytes(buf[pos + 8:pos + 24]))))
            pos += 8 + cs + (cs & 1)
    walk(12, len(buf))
    return out


class CustomBanks:
    def __init__(self):
        self.files = {}   # userdata id -> (path, header bytes)
        self.handles = {}
        self.next = 1
        self.reads = 0
        self.info_keep = []

        def op(name, size, handle, ud):
            path, head = self.files[ud]
            h = self.next
            self.next += 1
            self.handles[h] = [open(path, "rb"), 0, head]
            size[0] = os.path.getsize(path)
            handle[0] = h
            return 0

        def cl(h, ud):
            self.handles.pop(h)[0].close()
            return 0

        def rd(h, buf, n, got, ud):
            try:
                return rd2(h, buf, n, got, ud)
            except Exception as e:
                print("read callback error", repr(e), h, n, flush=True)
                return 13

        def rd2(h, buf, n, got, ud):
            st = self.handles[h]
            f, pos, head = st
            out = bytearray()
            if pos < len(head):
                out += head[pos:pos + n]
            if len(out) < n:
                f.seek(pos + len(out))
                out += f.read(n - len(out))
            C.memmove(buf, bytes(out), len(out))
            got[0] = len(out)
            st[1] = pos + len(out)
            self.reads += 1
            return 0 if len(out) == n else 16  # FMOD_ERR_FILE_EOF

        def sk(h, pos, ud):
            self.handles[h][1] = pos
            return 0

        self.cbs = (OPEN_CB(op), CLOSE_CB(cl), READ_CB(rd), SEEK_CB(sk))

    def load(self, s, path, head):
        if "--mmap" in sys.argv:
            import mmap
            f = open(path, "rb")
            m = mmap.mmap(f.fileno(), 0, access=mmap.ACCESS_COPY)
            m[:len(head)] = bytes(head)
            self.info_keep.append((f, m))
            addr = C.addressof(C.c_char.from_buffer(m))
            b = P()
            r = fm.FMOD_Studio_System_LoadBankMemory(s, C.c_void_p(addr), len(m), 1, 0, C.byref(b))  # LOAD_MEMORY_POINT
            return r, b
        uid = len(self.files) + 1
        self.files[uid] = (path, bytes(head))
        info = BANK_INFO(C.sizeof(BANK_INFO), uid, 0, *self.cbs)
        self.info_keep.append(info)
        b = P()
        r = fm.FMOD_Studio_System_LoadBankCustom(s, C.byref(info), 0, C.byref(b))
        return r, b


def lookup_path(s, gid):
    buf = C.create_string_buffer(512)
    n = C.c_int()
    r = fm.FMOD_Studio_System_LookupPath(s, C.byref(g(gid)), buf, 512, C.byref(n))
    return buf.value.decode("utf-8", "replace") if r == 0 else ""


def lookup(s, path):
    x = GUID()
    r = fm.FMOD_Studio_System_LookupID(s, path.encode("utf-8"), C.byref(x))
    return x.s() if r == 0 else None


class Planner:
    """Decides the GUID rewrites for each BZ bank, from BZ's strings table, SN's loaded system and the metadata of
    both games' banks. Mirrors BankMerger in src/TaleOfTwoWaters/Systems/BzAudioBanks.cs."""

    def __init__(self, s, bz_strings):
        self.s = s
        self.bz_strings = bz_strings
        self.named_pairs, self.notes = [], {}
        master = lookup(s, "bus:/")
        # Return buses must stay return buses: a send pointed at a group ancestor of the event's own output
        # makes a feedback loop (FMOD crashed in update, measured with Env.bank). BZ-only returns go to the SN
        # return bus with the longest common path prefix.
        sn_returns = [(lookup_path(s, gid), gid) for gid in chunk_ids(head_of(os.path.join(SN_SA, "Master Bank.bank")), b"RBSB")]
        bz_returns = set(chunk_ids(head_of(os.path.join(BZ_SA, "Master Bank.bank")), b"RBSB"))
        for p, gid in bz_strings.items():
            if not p.startswith(("bus:/", "vca:/")):
                continue
            sn_id = lookup(s, p)
            if sn_id == gid:
                continue
            if sn_id:
                self.named_pairs.append((gid, sn_id)); self.notes[p] = "same path, SN guid"; continue
            if p.startswith("vca:/"):
                self.notes[p] = "no SN vca, kept"; continue
            if gid in bz_returns:
                best = max(sn_returns, key=lambda r: len(os.path.commonprefix([r[0], p])))
                self.named_pairs.append((gid, best[1])); self.notes[p] = "return -> " + best[0]; continue
            q = p
            while sn_id is None and len(q) > len("bus:/"):
                q = q[:q.rstrip("/").rfind("/")]
                sn_id = lookup(s, q if len(q) > len("bus:") else "bus:/")
            self.named_pairs.append((gid, sn_id or master)); self.notes[p] = "-> " + q
        self.sn_objects = set()
        for n in banks_in(SN_SA):
            self.sn_objects |= object_ids(head_of(os.path.join(SN_SA, n)))
        self.bz_master_objects = object_ids(head_of(os.path.join(BZ_SA, "Master Bank.bank")))
        self.named = {uuid.UUID(gid).bytes_le for p, gid in bz_strings.items()
                      if p.startswith(("bus:/", "vca:/", "parameter:/"))}

    def head(self, name):
        head = head_of(os.path.join(BZ_SA, name))
        clash = (object_ids(head, True) & self.sn_objects) - self.bz_master_objects - self.named
        pairs = self.named_pairs + [(str(uuid.UUID(bytes_le=x)), derived_guid(str(uuid.UUID(bytes_le=x)))) for x in clash]
        counts = patch(head, pairs)
        return head, len(clash), sum(counts.values())


SKIP = {"master bank.bank", "master bank.strings.bank", "seatruck.bank"}


def sn_system():
    s = new_system()
    names = banks_in(SN_SA)
    names.sort(key=lambda n: (0 if n.endswith(".strings.bank") else 1 if n.startswith("Master Bank") else 2, n))
    for n in names:
        r, _ = load_file(s, os.path.join(SN_SA, n))
        assert r == 0, (n, r)
    return s


def play(s, guids, settle=10):
    """Start each event; returns {guid: playback state} (0 PLAYING 1 SUSTAINING 2 STOPPED 3 STARTING 4 STOPPING,
    or 'getEventByID n' / 'createInstance n')."""
    import time
    out, insts = {}, []
    for gid in guids:
        d = P()
        r = fm.FMOD_Studio_System_GetEventByID(s, C.byref(g(gid)), C.byref(d))
        if r != 0:
            out[gid] = f"getEventByID {r}"; continue
        i = P()
        r = fm.FMOD_Studio_EventDescription_CreateInstance(d, C.byref(i))
        if r != 0:
            out[gid] = f"createInstance {r}"; continue
        fm.FMOD_Studio_EventInstance_Start(i)
        insts.append((gid, i))
    for _ in range(3):
        fm.FMOD_Studio_System_Update(s)
    fm.FMOD_Studio_System_FlushSampleLoading(s)
    for _ in range(settle):
        fm.FMOD_Studio_System_Update(s); time.sleep(0.02)
    for gid, i in insts:
        st = C.c_int()
        fm.FMOD_Studio_EventInstance_GetPlaybackState(i, C.byref(st))
        out[gid] = st.value
        fm.FMOD_Studio_EventInstance_Stop(i, 1)
        fm.FMOD_Studio_EventInstance_Release(i)
    fm.FMOD_Studio_System_Update(s)
    return out


def mem():
    cur, mx = C.c_int(), C.c_int()
    fm.FMOD_Memory_GetStats(C.byref(cur), C.byref(mx), 1)
    return cur.value // (1024 * 1024)


def merge():
    """python tools/fmod_banks.py merge [--banks=Env.bank,...] [--every=N] [--mmap]"""
    bz = read("bz")
    sn_strings = read("sn")["Master Bank.strings.bank"]["strings"]
    bz_strings = bz["Master Bank.strings.bank"]["strings"]
    only = next((a[8:].split(",") for a in sys.argv if a.startswith("--banks=")), None)
    every = int(next((a[8:] for a in sys.argv if a.startswith("--every=")), "1"))
    s = sn_system()
    print("FMOD memory with SN banks:", mem(), "MB")
    plan = Planner(s, bz_strings)
    print("bus/vca rewrites", len(plan.named_pairs))
    cb = CustomBanks()
    report = {"banks": {}, "bus_notes": plan.notes}
    loaded = []
    for n in banks_in(BZ_SA):
        if n.lower() in SKIP or (only and n not in only):
            continue
        head, clash, patched = plan.head(n)
        r, b = cb.load(s, os.path.join(BZ_SA, n), head)
        ec = C.c_int()
        if r == 0:
            fm.FMOD_Studio_Bank_GetEventCount(b, C.byref(ec))
            loaded.append((n, b))
        report["banks"][n] = {"load": r, "events": ec.value, "metadata": len(head), "clash_rewrites": clash,
                              "bytes_patched": patched}
        print(f"{n}: load {r}, events {ec.value}, metadata {len(head)} B, {clash} clashing ids rewritten, {patched} GUIDs patched")
    fm.FMOD_Studio_System_Update(s)
    print("FMOD memory after BZ banks (metadata only):", mem(), "MB")
    report["memory_mb_after_bz_banks"] = mem()
    # BZ-only events of the loaded banks (SN-first: paths SN knows are never played from BZ)
    bz_only = [gid for p, gid in bz_strings.items() if p.startswith("event:/") and p not in sn_strings]
    by_guid = {v: k for k, v in bz_strings.items()}
    states = play(s, bz_only[::every])
    ok = [k for k, v in states.items() if v in (0, 1, 3)]
    ended = [k for k, v in states.items() if v in (2, 4)]
    missing = [k for k, v in states.items() if isinstance(v, str)]
    print(f"BZ-only events tried {len(states)}: playing {len(ok)}, stopped/ended {len(ended)}, not loaded {len(missing)}")
    print("FMOD memory after starting every BZ-only event once:", mem(), "MB")
    report["memory_mb_after_play_all"] = mem()
    report["play"] = {"tried": len(states), "playing": len(ok), "ended": [by_guid[k] for k in ended],
                      "not_loaded": [by_guid[k] for k in missing]}
    for p in ["event:/bz/creature/iceworm/new/vo_disappear", "event:/bz/env/gen/ice_bubble_single"]:
        if bz_strings[p] in states:
            print("  ", p, states[bz_strings[p]])
    for p in ["event:/player/access_granted", "event:/sub/seamoth/crush_depth_warning", "bus:/master/SFX_for_pause"]:
        assert lookup(s, p) == sn_strings[p], p
    print("SN paths still resolve to SN GUIDs")
    for n, b in loaded:
        fm.FMOD_Studio_Bank_Unload(b)
    fm.FMOD_Studio_System_Update(s)
    print("unloaded BZ banks")
    with open(os.path.join(OUT, "merge.json"), "w", encoding="utf-8") as f:
        json.dump(report, f, indent=1)
    fm.FMOD_Studio_System_Release(s)
    print("released")

if __name__ == "__main__":
    {"dump": dump, "compare": compare, "merge": lambda: merge()}[sys.argv[1]]()
