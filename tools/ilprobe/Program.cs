using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

namespace TinyHeader;

/// <summary>
/// Decoding and validation for ECMA-335 method bodies that use a TINY header.
///
/// A tiny header packs the method-body size into the top six bits of one byte:
///     header = (codeSize << 2) | 0x02
/// so codeSize must be within 1..63 and states exactly how many IL bytes follow.
/// That header is the only place the runtime learns the body length: there is no
/// terminator and no length field inside the IL itself.
///
/// This makes one specific corruption both easy to introduce and invisible in a
/// hex dump. If a patch shortens a method body but leaves the header declaring the
/// old, larger size, the trailing bytes still get handed to the JIT as part of the
/// body. Padding with 0x00 does not help, because 0x00 is nop: the CLR rejects a
/// body that keeps executing after a terminal instruction (ret / throw / jmp) and
/// raises InvalidProgramException.
/// </summary>
static class Il
{
    /// <summary>Operand size in bytes for a single-byte opcode; -1 means variable length (switch).</summary>
    public static int OperandSize(byte op)
    {
        if (op <= 0x0D) return 0;
        if (op >= 0x0E && op <= 0x13) return 1;
        if (op >= 0x14 && op <= 0x1E) return 0;
        switch (op)
        {
            case 0x1F: return 1;
            case 0x20: case 0x22: return 4;
            case 0x21: case 0x23: return 8;
            case 0x25: case 0x26: return 0;
            case 0x27: return 4;
            case 0x28: case 0x29: return 4;
            case 0x2A: return 0;
            case 0x2B: case 0x2C: case 0x2D: return 1;
        }
        if (op >= 0x2E && op <= 0x37) return 1;
        if (op >= 0x38 && op <= 0x44) return 4;
        if (op == 0x45) return -1;
        if (op >= 0x46 && op <= 0x6E) return 0;
        switch (op)
        {
            case 0x6F: case 0x70: case 0x71: return 4;
            case 0x72: case 0x73: case 0x74: case 0x75: return 4;
            case 0x76: return 0;
            case 0x79: return 4;
            case 0x7A: return 0;
            case 0x7B: case 0x7C: case 0x7D: return 4;
            case 0x7E: case 0x7F: case 0x80: case 0x81: return 4;
        }
        if (op >= 0x82 && op <= 0x8B) return 0;
        switch (op)
        {
            case 0x8C: case 0x8D: return 4;
            case 0x8E: return 0;
            case 0x8F: return 4;
        }
        if (op >= 0x90 && op <= 0xA2) return 0;
        switch (op)
        {
            case 0xA3: case 0xA4: case 0xA5: return 4;
        }
        if (op >= 0xB3 && op <= 0xBA) return 0;
        switch (op)
        {
            case 0xC2: return 4;
            case 0xC3: return 0;
            case 0xC6: return 4;
            case 0xD0: return 4;
        }
        if (op >= 0xD1 && op <= 0xDC) return 0;
        switch (op)
        {
            case 0xDD: return 4;
            case 0xDE: return 1;
            case 0xDF: case 0xE0: return 0;
        }
        return 0;
    }

    /// <summary>Operand size for the two-byte 0xFE prefix.</summary>
    public static int OperandSizeFE(byte op)
    {
        switch (op)
        {
            case 0x06: case 0x07: return 4;
            case 0x09: case 0x0A: case 0x0B: case 0x0C: case 0x0D: case 0x0E: return 2;
            case 0x12: case 0x19: return 1;
            case 0x15: case 0x16: case 0x1C: return 4;
            default: return 0;
        }
    }

    public static bool IsTerminal(byte op) => op == 0x2A || op == 0x7A || op == 0x27;

    public sealed class Walk
    {
        public int Declared;
        public int TotalDecoded = -1;
        public bool Undecoded;
        public string UndecodedReason = "";
        public int FirstTerminalEnd = -1;
        public int TerminalCount;
        public bool TailAllNop;
    }

    public static Walk WalkBytes(byte[] il, int declared)
    {
        var w = new Walk { Declared = declared };
        int p = 0;
        while (p < declared)
        {
            if (p >= il.Length)
            {
                w.Undecoded = true;
                w.UndecodedReason = "IL array shorter than the declared size";
                return w;
            }
            byte op = il[p];
            int sz;
            if (op == 0xFE)
            {
                if (p + 1 >= declared)
                {
                    w.Undecoded = true;
                    w.UndecodedReason = "truncated 0xFE prefix";
                    return w;
                }
                sz = 2 + OperandSizeFE(il[p + 1]);
            }
            else if (op == 0x45)
            {
                if (p + 4 >= declared)
                {
                    w.Undecoded = true;
                    w.UndecodedReason = "truncated switch";
                    return w;
                }
                int n = BitConverter.ToInt32(il, p + 1);
                if (n < 0)
                {
                    w.Undecoded = true;
                    w.UndecodedReason = "negative switch count";
                    return w;
                }
                sz = 5 + 4 * n;
            }
            else
            {
                sz = 1 + OperandSize(op);
            }
            if (p + sz > declared)
            {
                w.Undecoded = true;
                w.UndecodedReason = $"instruction at IL+{p} (opcode 0x{op:X2}) overruns declared size {declared}";
                w.TotalDecoded = p;
                return w;
            }
            if (op != 0xFE && IsTerminal(op))
            {
                w.TerminalCount++;
                if (w.FirstTerminalEnd < 0) w.FirstTerminalEnd = p + sz;
            }
            p += sz;
        }
        w.TotalDecoded = p;
        if (w.FirstTerminalEnd >= 0 && w.FirstTerminalEnd < declared)
        {
            bool allNop = true;
            for (int i = w.FirstTerminalEnd; i < declared; i++)
                if (il[i] != 0x00) { allNop = false; break; }
            w.TailAllNop = allNop;
        }
        return w;
    }

    /// <summary>
    /// The specific defect this tool exists for: the body has exactly one terminal
    /// instruction, that instruction is not the last one, and every byte after it is
    /// nop. A compiler cannot emit this - there would be no way to reach the tail.
    /// </summary>
    public static bool IsDeadTailDefect(Walk w) =>
        !w.Undecoded && w.TerminalCount == 1 &&
        w.FirstTerminalEnd >= 0 && w.FirstTerminalEnd < w.Declared && w.TailAllNop;
}

static class Program
{
    const string Help = @"ilprobe - inspect and repair ECMA-335 TINY method headers

USAGE
  ilprobe inspect <assembly> [--type <Full.Type.Name>] [--method <name>]
      Show header kind, declared IL size, raw IL bytes and a walk verdict.

  ilprobe scan <assembly> [--json <out.json>]
      Walk every method body and report dead-tail defects.
      Exit 0 = clean, 1 = findings, 2 = error.

  ilprobe probe <assembly> --type <T> --method <M> [--arcgis-bin <dir>] [--args <csv>]
      Ground truth: build the instance with GetUninitializedObject and invoke M.
      InvalidProgramException means the JIT genuinely rejects the body.
      Exit 0 = ran, 1 = InvalidProgramException, 3 = other exception, 2 = error.

  ilprobe shrink <assembly> <file-offset-hex> [--write]
      Recompute the tiny header so it matches the reachable length.
      Dry run by default; --write applies it and keeps a .bak-ilprobe copy.

  ilprobe retitle <assembly> <file-offset-hex> [--write]
      Keep the declared size, move the terminal opcode to the end and fill the
      gap with nop. Use when the body must keep its original length.
";

    static string Arg(string[] a, string n)
    {
        for (int i = 0; i < a.Length - 1; i++) if (a[i] == n) return a[i + 1];
        return null;
    }

    static bool Flag(string[] a, string n) => a.Any(x => x == n);

    static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] == "-h" || args[0] == "--help") { Console.WriteLine(Help); return 0; }
        try
        {
            switch (args[0])
            {
                case "inspect": return Inspect(args);
                case "scan": return Scan(args);
                case "probe": return Probe(args);
                case "shrink": return Rewrite(args, true);
                case "retitle": return Rewrite(args, false);
                default: Console.WriteLine(Help); return 2;
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("error: " + e.Message);
            return 2;
        }
    }

    static long RvaToOffset(PEReader pe, int rva)
    {
        foreach (var s in pe.PEHeaders.SectionHeaders)
        {
            int lo = s.VirtualAddress;
            int hi = s.VirtualAddress + Math.Max(s.VirtualSize, s.SizeOfRawData);
            if (rva >= lo && rva < hi) return s.PointerToRawData + (rva - lo);
        }
        return -1;
    }

    static string TypeName(MetadataReader md, TypeDefinition td)
    {
        var ns = md.GetString(td.Namespace);
        var tn = md.GetString(td.Name);
        return string.IsNullOrEmpty(ns) ? tn : ns + "." + tn;
    }

    static int Inspect(string[] args)
    {
        var dll = args[1];
        var wantType = Arg(args, "--type");
        var wantMethod = Arg(args, "--method");
        using var fs = File.OpenRead(dll);
        using var pe = new PEReader(fs);
        var md = pe.GetMetadataReader();
        int shown = 0;

        foreach (var th in md.TypeDefinitions)
        {
            var td = md.GetTypeDefinition(th);
            var full = TypeName(md, td);
            if (wantType != null && full != wantType) continue;
            Console.WriteLine("type " + full);
            foreach (var mh in td.GetMethods())
            {
                var m = md.GetMethodDefinition(mh);
                var mn = md.GetString(m.Name);
                if (wantMethod != null && mn != wantMethod) continue;
                int rva = m.RelativeVirtualAddress;
                if (rva == 0) { Console.WriteLine($"  {mn,-34} (no body)"); shown++; continue; }
                long off = RvaToOffset(pe, rva);
                fs.Position = off;
                int hb = fs.ReadByte();
                bool tiny = (hb & 0x03) == 0x02;
                var il = pe.GetMethodBody(rva).GetILBytes() ?? Array.Empty<byte>();
                string ilHex = string.Join(" ", il.Select(b => b.ToString("x2")));
                string kind = tiny ? "tiny declared=" + (hb >> 2) : "fat";
                Console.WriteLine($"  {mn,-34} RVA=0x{rva:X8} file=0x{off:X} header=0x{hb:X2} {kind}");
                Console.WriteLine($"  {"",-34} IL=[{ilHex}]");
                if (tiny)
                {
                    var w = Il.WalkBytes(il, hb >> 2);
                    if (w.Undecoded)
                        Console.WriteLine($"  {"",-34} verdict: UNDECODED ({w.UndecodedReason})");
                    else if (Il.IsDeadTailDefect(w))
                        Console.WriteLine($"  {"",-34} verdict: DEAD-TAIL DEFECT - single terminal at IL+{w.FirstTerminalEnd}, then {w.Declared - w.FirstTerminalEnd} nop byte(s)");
                    else
                        Console.WriteLine($"  {"",-34} verdict: clean ({w.TerminalCount} terminal(s), {w.TotalDecoded} byte(s) walked)");
                }
                shown++;
            }
        }
        if (shown == 0) Console.Error.WriteLine("no matching methods");
        return 0;
    }

    static int Scan(string[] args)
    {
        var dll = args[1];
        var jsonOut = Arg(args, "--json");
        using var fs = File.OpenRead(dll);
        using var pe = new PEReader(fs);
        var md = pe.GetMetadataReader();

        int total = 0, tiny = 0, bad = 0, undec = 0;
        var hits = new List<string[]>();

        foreach (var th in md.TypeDefinitions)
        {
            var td = md.GetTypeDefinition(th);
            var full = TypeName(md, td);
            foreach (var mh in td.GetMethods())
            {
                var m = md.GetMethodDefinition(mh);
                int rva = m.RelativeVirtualAddress;
                if (rva == 0) continue;
                total++;
                long off = RvaToOffset(pe, rva);
                if (off < 0) continue;
                fs.Position = off;
                int hb = fs.ReadByte();
                if ((hb & 0x03) != 0x02) continue;
                tiny++;
                byte[] il;
                try { il = pe.GetMethodBody(rva).GetILBytes() ?? Array.Empty<byte>(); }
                catch { continue; }
                var w = Il.WalkBytes(il, hb >> 2);
                if (w.Undecoded) { undec++; continue; }
                if (Il.IsDeadTailDefect(w))
                {
                    bad++;
                    hits.Add(new[]
                    {
                        full + "::" + md.GetString(m.Name),
                        "0x" + off.ToString("X"),
                        "0x" + hb.ToString("X2"),
                        w.Declared.ToString(),
                        (w.Declared - w.FirstTerminalEnd).ToString()
                    });
                }
            }
        }

        Console.WriteLine($"method bodies: {total}   tiny headers: {tiny}   dead-tail defects: {bad}   undecoded: {undec}");
        foreach (var h in hits)
            Console.WriteLine($"  {h[0],-62} file={h[1]} header={h[2]} declared={h[3]} tail={h[4]}");

        if (jsonOut != null)
        {
            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine("  \"assembly\": " + System.Text.Json.JsonSerializer.Serialize(dll) + ",");
            sb.AppendLine("  \"methodBodies\": " + total + ",");
            sb.AppendLine("  \"tinyHeaders\": " + tiny + ",");
            sb.AppendLine("  \"deadTailDefects\": " + bad + ",");
            sb.AppendLine("  \"undecoded\": " + undec + ",");
            sb.AppendLine("  \"findings\": [");
            for (int i = 0; i < hits.Count; i++)
            {
                var h = hits[i];
                string comma = i + 1 < hits.Count ? "," : "";
                sb.AppendLine("    {\"method\":" + System.Text.Json.JsonSerializer.Serialize(h[0]) +
                              ",\"fileOffset\":\"" + h[1] + "\",\"headerByte\":\"" + h[2] +
                              "\",\"declaredIlSize\":" + h[3] + ",\"deadTailBytes\":" + h[4] + "}" + comma);
            }
            sb.AppendLine("  ]");
            sb.AppendLine("}");
            File.WriteAllText(jsonOut, sb.ToString());
            Console.WriteLine("json: " + jsonOut);
        }

        return bad > 0 ? 1 : 0;
    }

    static int Probe(string[] args)
    {
        var dll = Path.GetFullPath(args[1]);
        var type = Arg(args, "--type");
        var meth = Arg(args, "--method");
        var proBin = Arg(args, "--arcgis-bin");
        if (type == null || meth == null)
        {
            Console.Error.WriteLine("probe needs --type and --method");
            return 2;
        }

        var dirs = new List<string> { Path.GetDirectoryName(dll) };
        if (proBin != null && Directory.Exists(proBin))
        {
            dirs.Add(proBin);
            foreach (var sub in new[] { "Core", "Mapping", "Layout", "Catalog", "Editing", "DesktopExtensions", "GeoProcessing" })
            {
                var p = Path.Combine(proBin, "Extensions", sub);
                if (Directory.Exists(p)) dirs.Add(p);
            }
        }

        var alc = new System.Runtime.Loader.AssemblyLoadContext("ilprobe", true);
        alc.Resolving += (ctx, nm) =>
        {
            foreach (var d in dirs)
            {
                var p = Path.Combine(d, nm.Name + ".dll");
                if (File.Exists(p))
                {
                    try { return ctx.LoadFromAssemblyPath(p); }
                    catch { }
                }
            }
            return null;
        };
        Directory.SetCurrentDirectory(Path.GetDirectoryName(dll));

        System.Reflection.Assembly asm;
        try { asm = alc.LoadFromAssemblyPath(dll); }
        catch (Exception e)
        {
            Console.Error.WriteLine("assembly load failed: " + e.GetType().Name + ": " + e.Message);
            return 2;
        }

        var t = asm.GetType(type);
        if (t == null)
        {
            Console.Error.WriteLine("type not found: " + type);
            return 2;
        }
        var m = t.GetMethod(meth, System.Reflection.BindingFlags.Public |
                                  System.Reflection.BindingFlags.NonPublic |
                                  System.Reflection.BindingFlags.Instance |
                                  System.Reflection.BindingFlags.Static);
        if (m == null)
        {
            Console.Error.WriteLine("method not found: " + meth);
            return 2;
        }

        object inst = null;
        if (!m.IsStatic)
        {
            try { inst = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(t); }
            catch (Exception e)
            {
                Console.Error.WriteLine("cannot create instance: " + e.Message);
                return 2;
            }
        }

        object[] callArgs = null;
        var ps = m.GetParameters();
        if (ps.Length > 0)
        {
            var csv = Arg(args, "--args");
            if (csv == null)
            {
                Console.Error.WriteLine("method takes " + ps.Length + " parameter(s); pass --args");
                return 2;
            }
            var vals = csv.Split(',');
            callArgs = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++) callArgs[i] = Convert.ChangeType(vals[i], ps[i].ParameterType);
        }

        try
        {
            var v = m.Invoke(inst, callArgs);
            Console.WriteLine($"OK    {type}.{meth}() -> {(v == null ? "null" : v.ToString())}");
            return 0;
        }
        catch (System.Reflection.TargetInvocationException tie)
        {
            var ie = tie.InnerException;
            Console.WriteLine($"THROW {type}.{meth}() -> {ie.GetType().FullName}: {ie.Message}");
            return ie is InvalidProgramException ? 1 : 3;
        }
        catch (Exception e)
        {
            Console.WriteLine($"THROW {type}.{meth}() -> {e.GetType().FullName}: {e.Message}");
            return e is InvalidProgramException ? 1 : 3;
        }
    }

    static int Rewrite(string[] args, bool shrink)
    {
        var dll = args[1];
        long off = Convert.ToInt64(args[2].Replace("0x", "").Replace("0X", ""), 16);
        bool write = Flag(args, "--write");
        var bytes = File.ReadAllBytes(dll);
        if (off < 0 || off >= bytes.Length)
        {
            Console.Error.WriteLine("offset out of range");
            return 2;
        }
        int hb = bytes[off];
        if ((hb & 0x03) != 0x02)
        {
            Console.Error.WriteLine($"header at 0x{off:X} is not tiny (0x{hb:X2})");
            return 2;
        }
        int declared = hb >> 2;
        var il = new byte[declared];
        Array.Copy(bytes, off + 1, il, 0, declared);
        var w = Il.WalkBytes(il, declared);
        if (w.Undecoded)
        {
            Console.Error.WriteLine("cannot decode: " + w.UndecodedReason);
            return 2;
        }
        if (!Il.IsDeadTailDefect(w))
        {
            Console.WriteLine("body is not a dead-tail defect; nothing to do");
            return 0;
        }

        Console.WriteLine($"body at file offset 0x{off:X}, header 0x{hb:X2} (declared {declared})");
        Console.WriteLine($"  terminal ends at IL+{w.FirstTerminalEnd}, dead tail = {declared - w.FirstTerminalEnd} nop byte(s)");

        var patched = (byte[])bytes.Clone();
        if (shrink)
        {
            int n = w.FirstTerminalEnd;
            patched[off] = (byte)((n << 2) | 0x02);
            for (int i = 1 + n; i < 1 + declared; i++) patched[off + i] = 0x00;
            Console.WriteLine($"  fix: header -> 0x{patched[off]:X2} (declared {n})");
        }
        else
        {
            byte term = il[w.FirstTerminalEnd - 1];
            for (int i = 0; i < declared; i++) patched[off + 1 + i] = 0x00;
            for (int i = 0; i < w.FirstTerminalEnd - 1; i++) patched[off + 1 + i] = il[i];
            patched[off + declared] = term;
            Console.WriteLine($"  fix: keep header 0x{hb:X2}, terminal 0x{term:X2} moved to IL+{declared - 1}");
        }

        if (!write)
        {
            Console.WriteLine();
            Console.WriteLine("dry run; add --write to apply");
            return 0;
        }
        var bak = dll + ".bak-ilprobe";
        if (!File.Exists(bak)) File.Copy(dll, bak);
        File.WriteAllBytes(dll, patched);
        Console.WriteLine();
        Console.WriteLine("written; backup at " + bak);
        return 0;
    }
}
