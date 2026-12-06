using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using FMOD;
using FMOD.Studio;

namespace TaleOfTwoWaters.BzAudioParts
{
    /// <summary>
    /// What BzAudio needs to know about an FMOD 2.1 bank file without loading it: a bank is RIFF "FEV " with a
    /// small metadata part (FMT + LIST PROJ, at most ~2 MB in BZ) followed by one "SND " chunk with the sample
    /// data (FSB). Only the metadata part is ever read into memory or patched. Layout facts: docs/FACTS.md
    /// (FMOD banks), measured with tools/fmod_banks.py.
    /// </summary>
    internal static class BankFile
    {
        /// <summary>Leaf chunks whose body starts with the GUID of the object they define.</summary>
        private static readonly HashSet<string> ObjectChunks = new HashSet<string>
        {
            "BNKI", "WAIB", "GBSB", "MBSB", "EVTB", "TLNB", "IBSB", "CURV", "CTRL", "MODB", "BEFB", "SEFB",
            "EVIB", "PMLB", "MUIB", "TRNB", "MAP ", "PRMB", "SNAB", "SPIB", "RBSB", "VCAB", "SCEF",
        };

        /// <summary>MODB ids must keep their value: FMOD refuses the bank (ERR_FILE_BAD) when one is rewritten.</summary>
        private const string NoRemap = "MODB";

        /// <summary>Offset of the "SND " chunk, or the file length when the bank has none (strings banks).</summary>
        internal static long MetadataEnd(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096))
            {
                var hd = new byte[8];
                long size = fs.Length, pos = 12;
                while (pos + 8 <= size)
                {
                    fs.Position = pos;
                    if (fs.Read(hd, 0, 8) != 8) break;
                    uint cs = BitConverter.ToUInt32(hd, 4);
                    if (hd[0] == 'S' && hd[1] == 'N' && hd[2] == 'D' && hd[3] == ' ') return pos;
                    pos += 8 + cs + (cs & 1);
                }
                return size;
            }
        }

        /// <summary>The metadata part of a bank (everything before the sample data).</summary>
        internal static byte[] ReadMetadata(string path)
        {
            long end = MetadataEnd(path);
            var buf = new byte[end];
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
            {
                int got = 0;
                while (got < buf.Length)
                {
                    int n = fs.Read(buf, got, buf.Length - got);
                    if (n <= 0) throw new EndOfStreamException(path);
                    got += n;
                }
            }
            return buf;
        }

        /// <summary>GUIDs of the objects a bank defines. <paramref name="remappable"/> leaves out ids that must keep their value.</summary>
        internal static HashSet<Guid> ObjectIds(byte[] buf, bool remappable = false)
        {
            var set = new HashSet<Guid>();
            Walk(buf, 12, buf.Length, (cid, body, size) =>
            {
                if (size >= 16 && ObjectChunks.Contains(cid) && !(remappable && cid == NoRemap))
                    set.Add(ReadGuid(buf, body));
            });
            return set;
        }

        /// <summary>GUIDs of every leaf chunk of one type, e.g. "RBSB" (return buses) in a master bank.</summary>
        internal static List<Guid> ChunkIds(byte[] buf, string kind)
        {
            var list = new List<Guid>();
            Walk(buf, 12, buf.Length, (cid, body, size) => { if (size >= 16 && cid == kind) list.Add(ReadGuid(buf, body)); });
            return list;
        }

        private static void Walk(byte[] b, int pos, int end, Action<string, int, int> leaf)
        {
            while (pos + 8 <= end)
            {
                string cid = Encoding.ASCII.GetString(b, pos, 4);
                long cs = BitConverter.ToUInt32(b, pos + 4);
                long next = pos + 8 + cs + (cs & 1);
                if (cid == "LIST") Walk(b, pos + 12, (int)Math.Min(end, pos + 8 + cs), leaf);
                else if (pos + 8 + cs <= end) leaf(cid, pos + 8, (int)cs);
                if (next > end) break;
                pos = (int)next;
            }
        }

        private static Guid ReadGuid(byte[] b, int at)
        {
            var g = new byte[16];
            Buffer.BlockCopy(b, at, g, 0, 16);
            return new Guid(g); // FMOD_GUID has .NET's Guid byte layout
        }

        /// <summary>
        /// Rewrites 16-byte GUIDs in one pass: each match is replaced once, so a target that is also a source
        /// doesn't chain (BZ's vca:/SFX has SN's vca:/Master GUID). Same idea as SeatruckPort's FmodBankPatcher.
        /// Returns the number of GUIDs rewritten.
        /// </summary>
        internal static int Patch(byte[] buf, Dictionary<Guid, Guid> pairs)
        {
            if (pairs.Count == 0) return 0;
            var table = new Dictionary<Guid, byte[]>(pairs.Count);
            var first = new bool[256];
            foreach (var kv in pairs)
            {
                if (kv.Key == kv.Value) continue;
                table[kv.Key] = kv.Value.ToByteArray();
                first[kv.Key.ToByteArray()[0]] = true;
            }
            int n = 0, last = buf.Length - 16;
            var probe = new byte[16];
            for (int i = 0; i <= last; i++)
            {
                if (!first[buf[i]]) continue;
                Buffer.BlockCopy(buf, i, probe, 0, 16);
                if (!table.TryGetValue(new Guid(probe), out var to)) continue;
                Buffer.BlockCopy(to, 0, buf, i, 16);
                n++;
                i += 15;
            }
            return n;
        }

        /// <summary>
        /// Stable replacement id for a BZ object whose GUID Subnautica already uses: MD5("TaleOfTwoWaters:" + guid),
        /// RFC 4122 version-3 bits. Same function as derived_guid in tools/fmod_banks.py.
        /// </summary>
        internal static Guid Derive(Guid orig)
        {
            byte[] h;
            using (var md5 = MD5.Create()) h = md5.ComputeHash(Encoding.UTF8.GetBytes("TaleOfTwoWaters:" + orig.ToString("D").ToLowerInvariant()));
            h[6] = (byte)((h[6] & 0x0F) | 0x30);
            h[8] = (byte)((h[8] & 0x3F) | 0x80);
            // h is big-endian RFC order; Guid's constructor takes the first three fields as integers.
            int a = (h[0] << 24) | (h[1] << 16) | (h[2] << 8) | h[3];
            short b = (short)((h[4] << 8) | h[5]);
            short c = (short)((h[6] << 8) | h[7]);
            return new Guid(a, b, c, h[8], h[9], h[10], h[11], h[12], h[13], h[14], h[15]);
        }
    }

    /// <summary>
    /// Loads BZ banks into a Studio system that already holds Subnautica's banks. No Unity or BepInEx calls, so
    /// tools can drive it outside the game. The rules (measured offline, docs/FACTS.md "FMOD banks"):
    /// a BZ object id that SN also defines is rewritten to <see cref="BankFile.Derive"/>, except ids BZ's Master
    /// Bank defines (references to the mixer, which stays SN's) and named buses/VCAs/global parameters; a BZ bus
    /// SN lacks goes to SN's nearest ancestor bus, a BZ-only return bus to SN's closest return bus, a bus/VCA
    /// SN has under the same path to SN's GUID.
    /// </summary>
    internal sealed class BankMerger
    {
        // BZ voice buses SN lacks: routed to SN's VO buses so vca:/VO (Voice slider) controls them; checked offline with
        // tools/fmod_banks.py (288/290 BZ voice events follow vca:/VO, before 14). 2026-12-06.
        private static readonly string[,] VoiceRoutes = {
            { "bus:/master/SFX_for_pause/vo_no_pda_pause", "bus:/master/SFX_for_pause/all_no_pda_pause/all_voice_no_pda_pause/VOs" },
            { "bus:/master/SFX_for_pause/vo_for_filter", "bus:/master/SFX_for_pause/all_no_pda_pause/all_voice_no_pda_pause/VOs" },
            { "bus:/master/SFX_for_pause/PDA_events_for_mix", "bus:/master/SFX_for_pause/all_no_pda_pause/all_voice_no_pda_pause/aI_voice" },
            { "bus:/master/SFX_for_pause/2D_voiceover_for_distance", "bus:/master/SFX_for_pause/all_no_pda_pause/VO_send" },
            { "bus:/master/SFX_for_pause/ui_no_pda_pause", "bus:/master/SFX_for_pause/interface_no_pda_pause" },
        };

        private static string VoiceRoute(string p)
        {
            for (int i = 0; i < VoiceRoutes.GetLength(0); i++)
            {
                string pre = VoiceRoutes[i, 0];
                if (p.Equals(pre, StringComparison.OrdinalIgnoreCase) || p.StartsWith(pre + "/", StringComparison.OrdinalIgnoreCase)) return VoiceRoutes[i, 1];
            }
            return null;
        }

        internal readonly FMOD.Studio.System Studio;
        internal readonly Dictionary<Guid, Guid> Named = new Dictionary<Guid, Guid>();
        internal readonly HashSet<Guid> SnObjects = new HashSet<Guid>();
        internal readonly HashSet<Guid> BzMasterObjects;
        internal readonly HashSet<Guid> NamedIds = new HashSet<Guid>();
        internal readonly HashSet<string> SnBankFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal readonly List<string> Notes = new List<string>();

        internal struct Outcome
        {
            internal RESULT Result;
            internal bool AlreadyLoaded;
            internal int Events, Clashing, Patched, MetadataBytes;
            internal Bank Bank;
        }

        /// <summary>
        /// BZ's strings bank, loaded with its bank GUID rewritten (it equals SN's), read, and unloaded. The unload is
        /// only carried out at the Studio system's next update, and until then lookupID also resolves BZ's paths:
        /// wait for <see cref="StringsGone"/> before planning.
        /// </summary>
        internal static Dictionary<string, Guid> ReadStrings(FMOD.Studio.System studio, string path, out Bank bank, out int source)
        {
            byte[] head = BankFile.ReadMetadata(path); // the whole file: strings banks have no sample data
            var ids = BankFile.ChunkIds(head, "BNKI");
            if (ids.Count > 0 && studio.getBankByID(ids[0], out _) == RESULT.OK)
                BankFile.Patch(head, new Dictionary<Guid, Guid> { { ids[0], BankFile.Derive(ids[0]) } });
            var r = BankFileSystem.Load(studio, path, head, out bank, out source);
            if (r != RESULT.OK) { BankFileSystem.Forget(source); throw new Exception("loading " + System.IO.Path.GetFileName(path) + " failed: " + r); }
            var map = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            try
            {
                bank.getStringCount(out int n);
                for (int i = 0; i < n; i++)
                    if (bank.getStringInfo(i, out Guid id, out string p) == RESULT.OK && p != null && !map.ContainsKey(p)) map[p] = id;
            }
            finally { bank.unload(); }
            return map;
        }

        /// <summary>True once the unloaded BZ strings bank no longer answers lookups: no BZ-only bank name resolves.</summary>
        internal static bool StringsGone(FMOD.Studio.System studio, Bank bank, Dictionary<string, Guid> bzStrings, string snStreamingAssets)
        {
            if (bank.isValid()) return false;
            foreach (var kv in bzStrings)
            {
                if (!kv.Key.StartsWith("bank:/", StringComparison.Ordinal)) continue;
                string file = System.IO.Path.Combine(snStreamingAssets, kv.Key.Substring(6) + ".bank");
                if (!File.Exists(file) && studio.lookupID(kv.Key, out _) == RESULT.OK) return false;
            }
            return true;
        }

        internal BankMerger(FMOD.Studio.System studio, Dictionary<string, Guid> bzStrings, string snStreamingAssets, string bzStreamingAssets)
        {
            Studio = studio;
            foreach (var f in Directory.GetFiles(snStreamingAssets, "*.bank"))
            {
                SnBankFiles.Add(System.IO.Path.GetFileName(f));
                SnObjects.UnionWith(BankFile.ObjectIds(BankFile.ReadMetadata(f)));
            }
            byte[] bzMaster = BankFile.ReadMetadata(System.IO.Path.Combine(bzStreamingAssets, "Master Bank.bank"));
            BzMasterObjects = BankFile.ObjectIds(bzMaster);
            var bzReturns = new HashSet<Guid>(BankFile.ChunkIds(bzMaster, "RBSB"));
            var snReturns = new List<KeyValuePair<string, Guid>>();
            foreach (var id in BankFile.ChunkIds(BankFile.ReadMetadata(System.IO.Path.Combine(snStreamingAssets, "Master Bank.bank")), "RBSB"))
                if (studio.lookupPath(id, out string p) == RESULT.OK) snReturns.Add(new KeyValuePair<string, Guid>(p, id));
            studio.lookupID("bus:/", out Guid snMaster);

            foreach (var kv in bzStrings)
            {
                string p = kv.Key;
                bool bus = p.StartsWith("bus:/", StringComparison.Ordinal), vca = p.StartsWith("vca:/", StringComparison.Ordinal);
                if (bus || vca || p.StartsWith("parameter:/", StringComparison.Ordinal)) NamedIds.Add(kv.Value);
                if (!bus && !vca) continue;
                bool known = studio.lookupID(p, out Guid sn) == RESULT.OK;
                if (known && sn == kv.Value) continue;
                if (known) { Named[kv.Value] = sn; continue; }
                if (vca) continue; // no SN VCA of that name: left as it is
                string routed = VoiceRoute(p);
                if (routed != null && studio.lookupID(routed, out Guid rv) == RESULT.OK) { Named[kv.Value] = rv; continue; }
                if (bzReturns.Contains(kv.Value) && snReturns.Count > 0)
                {
                    // A send must land on a return bus: pointing it at a group ancestor of the event's own output
                    // makes a feedback loop (FMOD crashed offline).
                    KeyValuePair<string, Guid> best = snReturns[0];
                    foreach (var r in snReturns) if (CommonPrefix(r.Key, p) > CommonPrefix(best.Key, p)) best = r;
                    Named[kv.Value] = best.Value;
                    Notes.Add($"{p} -> {best.Key} (return)");
                    continue;
                }
                string q = p;
                Guid target = Guid.Empty;
                while (target == Guid.Empty)
                {
                    int cut = q.TrimEnd('/').LastIndexOf('/');
                    if (cut < "bus:".Length) break;
                    q = q.Substring(0, cut);
                    if (studio.lookupID(q.Length > "bus:".Length ? q : "bus:/", out Guid up) == RESULT.OK) target = up;
                }
                Named[kv.Value] = target != Guid.Empty ? target : snMaster;
                Notes.Add($"{p} -> {(target != Guid.Empty && q.Length > "bus:".Length ? q : "bus:/")}");
            }
        }

        private static int CommonPrefix(string a, string b)
        {
            int n = Math.Min(a.Length, b.Length), i = 0;
            while (i < n && char.ToLowerInvariant(a[i]) == char.ToLowerInvariant(b[i])) i++;
            return i;
        }

        /// <summary>Patches one BZ bank's metadata and loads it (blocking metadata load; samples load on demand).</summary>
        internal Outcome Load(string file)
        {
            var o = new Outcome();
            byte[] head = BankFile.ReadMetadata(file);
            o.MetadataBytes = head.Length;
            var bankIds = BankFile.ChunkIds(head, "BNKI");
            if (bankIds.Count > 0 && Studio.getBankByID(bankIds[0], out _) == RESULT.OK && !SnBankFiles.Contains(System.IO.Path.GetFileName(file)))
            {
                o.AlreadyLoaded = true;
                return o;
            }
            var clash = BankFile.ObjectIds(head, remappable: true);
            clash.IntersectWith(SnObjects);
            clash.ExceptWith(BzMasterObjects);
            clash.ExceptWith(NamedIds);
            var pairs = new Dictionary<Guid, Guid>(Named);
            foreach (var id in clash) pairs[id] = BankFile.Derive(id);
            o.Clashing = clash.Count;
            o.Patched = BankFile.Patch(head, pairs);
            o.Result = BankFileSystem.Load(Studio, file, head, out o.Bank, out int src);
            if (o.Result != RESULT.OK) { BankFileSystem.Forget(src); return o; }
            o.Bank.getEventCount(out o.Events);
            return o;
        }
    }

    /// <summary>
    /// FMOD file callbacks for Studio.System.loadBankCustom: reads before <see cref="Source.Head"/>'s end come from
    /// the patched metadata in memory, everything after it straight from the BZ file (read-only, shared). FMOD
    /// calls these from its loading and streaming threads, possibly several at once: no Unity API, no logging,
    /// nothing may throw. Each open gets its own FileStream.
    /// </summary>
    internal static class BankFileSystem
    {
        internal sealed class Source
        {
            internal string Path;
            internal byte[] Head;
        }

        private sealed class Reader
        {
            internal FileStream File;
            internal byte[] Head;
            internal long Pos;
            internal byte[] Buffer = new byte[0];
        }

        // Read-only after a source is added (the index is the userdata FMOD passes back).
        private static readonly List<Source> Sources = new List<Source>();
        private static readonly object SourcesLock = new object();

        // Kept alive for the life of the process: FMOD stores the function pointers.
        private static readonly FILE_OPEN_CALLBACK OpenCb = Open;
        private static readonly FILE_CLOSE_CALLBACK CloseCb = Close;
        private static readonly FILE_READ_CALLBACK ReadCb = Read;
        private static readonly FILE_SEEK_CALLBACK SeekCb = Seek;

        internal static int OpenFailures, ReadFailures;

        internal static RESULT Load(FMOD.Studio.System studio, string path, byte[] head, out Bank bank) =>
            Load(studio, path, head, out bank, out _);

        internal static RESULT Load(FMOD.Studio.System studio, string path, byte[] head, out Bank bank, out int id)
        {
            lock (SourcesLock)
            {
                Sources.Add(new Source { Path = path, Head = head });
                id = Sources.Count; // 1-based so userdata is never null
            }
            var info = new BANK_INFO
            {
                userdata = new IntPtr(id),
                userdatalength = 0, // passed through as-is
                opencallback = OpenCb,
                closecallback = CloseCb,
                readcallback = ReadCb,
                seekcallback = SeekCb,
            };
            return studio.loadBankCustom(info, LOAD_BANK_FLAGS.NORMAL, out bank);
        }

        /// <summary>Drops the metadata of a source whose bank was unloaded (the slot stays so ids don't shift).</summary>
        internal static void Forget(int id)
        {
            lock (SourcesLock) if (id >= 1 && id <= Sources.Count) Sources[id - 1] = null;
        }

        internal static long HeadBytes()
        {
            long n = 0;
            lock (SourcesLock) foreach (var s in Sources) if (s != null) n += s.Head.Length;
            return n;
        }

        private static RESULT Open(IntPtr name, ref uint filesize, ref IntPtr handle, IntPtr userdata)
        {
            try
            {
                Source src;
                lock (SourcesLock)
                {
                    int i = userdata.ToInt32() - 1;
                    src = i >= 0 && i < Sources.Count ? Sources[i] : null;
                }
                if (src == null) { OpenFailures++; return RESULT.ERR_FILE_NOTFOUND; }
                var fs = new FileStream(src.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
                filesize = (uint)fs.Length;
                var r = new Reader { File = fs, Head = src.Head };
                handle = GCHandle.ToIntPtr(GCHandle.Alloc(r));
                return RESULT.OK;
            }
            catch { OpenFailures++; return RESULT.ERR_FILE_NOTFOUND; }
        }

        private static RESULT Close(IntPtr handle, IntPtr userdata)
        {
            try
            {
                var gh = GCHandle.FromIntPtr(handle);
                if (gh.Target is Reader r) r.File.Dispose();
                gh.Free();
                return RESULT.OK;
            }
            catch { return RESULT.ERR_INVALID_HANDLE; }
        }

        private static RESULT Read(IntPtr handle, IntPtr buffer, uint sizebytes, ref uint bytesread, IntPtr userdata)
        {
            bytesread = 0;
            try
            {
                var r = (Reader)GCHandle.FromIntPtr(handle).Target;
                long want = sizebytes, done = 0;
                if (r.Pos < r.Head.Length)
                {
                    int n = (int)Math.Min(want, r.Head.Length - r.Pos);
                    Marshal.Copy(r.Head, (int)r.Pos, buffer, n);
                    done = n;
                }
                if (done < want)
                {
                    int rest = (int)(want - done);
                    if (r.Buffer.Length < rest) r.Buffer = new byte[Math.Max(rest, 65536)];
                    long at = r.Pos + done;
                    if (r.File.Position != at) r.File.Position = at; // a no-op seek can drop FileStream's read buffer on sequential reads
                    int got = 0;
                    while (got < rest)
                    {
                        int n = r.File.Read(r.Buffer, got, rest - got);
                        if (n <= 0) break;
                        got += n;
                    }
                    if (got > 0) Marshal.Copy(r.Buffer, 0, new IntPtr(buffer.ToInt64() + done), got);
                    done += got;
                }
                r.Pos += done;
                bytesread = (uint)done;
                return done < want ? RESULT.ERR_FILE_EOF : RESULT.OK;
            }
            catch { ReadFailures++; return RESULT.ERR_FILE_BAD; }
        }

        private static RESULT Seek(IntPtr handle, uint pos, IntPtr userdata)
        {
            try
            {
                ((Reader)GCHandle.FromIntPtr(handle).Target).Pos = pos;
                return RESULT.OK;
            }
            catch { return RESULT.ERR_FILE_COULDNOTSEEK; }
        }
    }
}
