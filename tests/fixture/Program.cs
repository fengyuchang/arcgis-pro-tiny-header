using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Fixture;

/// <summary>
/// Subject class for the fixture. <see cref="Flag"/> compiles to a small getter with a
/// tiny method header, which is all the fixture generator needs.
/// </summary>
public class Sample
{
    private readonly bool _flag = true;
    public bool Flag => _flag;
}

/// <summary>
/// Produces two real, loadable assemblies that differ in exactly one thing: the tiny
/// header byte of one method body.
///
///   defective.dll  header 0x1E (declared 7)  IL = 17 2a 00 00 00 00 00   -> JIT rejects
///   repaired.dll   header 0x0A (declared 2)  IL = 17 2a 00 00 00 00 00   -> runs fine
///
/// That is the shape of the real-world bug this repository documents: a patch shortened
/// the IL but left the header declaring the old, larger size, and padded the gap with nop.
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        var outDir = args.Length > 0 ? args[0] : "out";
        Directory.CreateDirectory(outDir);

        var self = Assembly.GetExecutingAssembly().Location;
        var good = Path.Combine(outDir, "repaired.dll");
        var bad = Path.Combine(outDir, "defective.dll");
        File.Copy(self, good, true);
        File.Copy(self, bad, true);

        var (off, header, ilSize) = FindFlagBody(good);
        Console.WriteLine("Fixture.Sample::get_Flag at file offset 0x" + off.ToString("X"));
        Console.WriteLine("  original header = 0x" + header.ToString("X2") + " (declared " + ilSize + ")");
        Console.WriteLine("  original IL     = " + Hex(File.ReadAllBytes(good), off + 1, ilSize));

        if (ilSize < 2)
        {
            Console.Error.WriteLine("getter body is too small to build the fixture");
            return 2;
        }

        // Rewrite the body to "ldc.i4.1; ret" followed by nop padding, keeping the slot size.
        // This is byte-for-byte the shape the real patch produced.
        var body = new byte[ilSize];
        body[0] = 0x17; // ldc.i4.1
        body[1] = 0x2A; // ret
        for (int i = 2; i < ilSize; i++) body[i] = 0x00; // nop

        Patch(bad, off, header, body, repair: false);
        Patch(good, off, header, body, repair: true);

        Console.WriteLine();
        Console.WriteLine("defective.dll : header 0x" + header.ToString("X2") + " (declared " + ilSize + "), body " + Hex(body, 0, body.Length));
        Console.WriteLine("                -> single ret at IL+2 then " + (ilSize - 2) + " nop; JIT rejects it");
        Console.WriteLine("repaired.dll  : header 0x" + ((2 << 2) | 0x02).ToString("X2") + " (declared 2), body " + Hex(body, 0, body.Length));
        Console.WriteLine("                -> header matches the reachable length; JIT accepts it");
        return 0;
    }

    static void Patch(string path, long off, int originalHeader, byte[] body, bool repair)
    {
        var bytes = File.ReadAllBytes(path);
        for (int i = 0; i < body.Length; i++) bytes[off + 1 + i] = body[i];
        if (repair)
        {
            // count the reachable length: everything up to and including the first terminal
            int reachable = 0;
            for (int i = 0; i < body.Length; i++)
            {
                reachable = i + 1;
                if (body[i] == 0x2A || body[i] == 0x7A || body[i] == 0x27) break;
            }
            bytes[off] = (byte)((reachable << 2) | 0x02);
        }
        else
        {
            bytes[off] = (byte)originalHeader;
        }
        File.WriteAllBytes(path, bytes);
    }

    static string Hex(byte[] b, long start, int len) =>
        string.Join(" ", b.Skip((int)start).Take(len).Select(x => x.ToString("x2")));

    static (long off, int header, int ilSize) FindFlagBody(string dll)
    {
        using var fs = File.OpenRead(dll);
        using var pe = new PEReader(fs);
        var md = pe.GetMetadataReader();
        foreach (var th in md.TypeDefinitions)
        {
            var td = md.GetTypeDefinition(th);
            if (md.GetString(td.Name) != "Sample") continue;
            foreach (var mh in td.GetMethods())
            {
                var m = md.GetMethodDefinition(mh);
                if (md.GetString(m.Name) != "get_Flag") continue;
                int rva = m.RelativeVirtualAddress;
                long off = RvaToOffset(pe, rva);
                fs.Position = off;
                int hb = fs.ReadByte();
                if ((hb & 0x03) != 0x02)
                    throw new InvalidOperationException("get_Flag did not get a tiny header (0x" + hb.ToString("X2") + ")");
                var il = pe.GetMethodBody(rva).GetILBytes();
                return (off, hb, il.Length);
            }
        }
        throw new InvalidOperationException("Fixture.Sample::get_Flag not found");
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
}
