// Release gate: in every add-on image a package ships (the launcher and both embedded payloads), each admission hook in
// EnforcementAdmission.Install hands its result straight to Require, so a server whose RWT build lacks a hook refuses to
// start instead of admitting unsigned players. Read from metadata only, so any architecture, ReadyToRun or single-file.
//   admission-il-check <package.zip | KMHServerAddon[.dll|.exe] | KMHAddon.*.dll>...   exit 0 pass, 1 fail, 2 unreadable
//   admission-il-check --extract <file> <resource> <out>                                 an embedded payload, byte for byte
using System.IO.Compression;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

static class Program
{
    const string Launcher = "KMHServerAddon";
    static readonly string[] Payloads = { "KMHAddon.RTShared.dll", "KMHAddon.RTServer.dll" };
    // Known hooks; any other bool Install* helper found in the image is required too.
    static readonly string[] Known = { "InstallDenyHold", "InstallOldSessionHold", "InstallInboundGate" };
    static readonly byte[] BundleSig = { 0x8b, 0x12, 0x02, 0xb9, 0x6a, 0x61, 0x20, 0x38, 0x72, 0x7b, 0x93, 0x02, 0x14, 0xd7, 0xa0, 0x32,
                                         0x13, 0xf5, 0xb9, 0xe6, 0xef, 0xae, 0x33, 0x18, 0xee, 0x3b, 0x2d, 0xce, 0x24, 0xb3, 0x6a, 0xae };
    static readonly Dictionary<short, OpCode> Ops = typeof(OpCodes).GetFields().Select(f => (OpCode)f.GetValue(null))
        .Where(o => o.Size == 1 || o.Size == 2).ToDictionary(o => o.Value);

    static int Main(string[] args)
    {
        if (args.Length == 4 && args[0] == "--extract") return Extract(args[1], args[2], args[3]);
        if (args.Length == 0) { Console.WriteLine("usage: admission-il-check <file>... | --extract <file> <resource> <out>"); return 2; }
        int worst = 0;
        foreach (string a in args) worst = Math.Max(worst, CheckFile(a));
        Console.WriteLine(worst == 0 ? "IL REQUIRE PASS" : "IL REQUIRE FAIL");
        return worst;
    }

    static int CheckFile(string file)
    {
        if (!File.Exists(file)) { Console.WriteLine($"{file}: not found"); return 2; }
        byte[] image = file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? FromZip(file) : LauncherOrSelf(File.ReadAllBytes(file));
        if (image == null) { Console.WriteLine($"{Path.GetFileName(file)}: no add-on image"); return 2; }
        string name = AssemblyName(image);
        if (name == null) { Console.WriteLine($"{Path.GetFileName(file)}: no metadata"); return 2; }
        var images = new List<(string, byte[])> { (name, image) };
        if (name == Launcher)
            foreach (string p in Payloads)
            {
                byte[] x = Resource(image, p);
                if (x == null) { Console.WriteLine($"{Path.GetFileName(file)}: launcher carries no {p}"); return 1; }
                images.Add((p, x));
            }
        int bad = 0;
        foreach (var (label, bytes) in images)
        {
            Console.WriteLine($"{Path.GetFileName(file)} / {label}: {bytes.Length} bytes");
            bad += CheckImage(bytes);
        }
        return bad == 0 ? 0 : 1;
    }

    static int CheckImage(byte[] image)
    {
        using var pe = new PEReader(new MemoryStream(image));
        MetadataReader md = pe.GetMetadataReader();
        TypeDefinition? owner = null;
        foreach (TypeDefinitionHandle th in md.TypeDefinitions)
            if (md.GetString(md.GetTypeDefinition(th).Name) == "EnforcementAdmission") owner = md.GetTypeDefinition(th);
        if (owner == null) { Console.WriteLine("  no EnforcementAdmission"); return 1; }
        var required = new SortedSet<string>(Known, StringComparer.Ordinal);
        List<string> calls = null;
        foreach (MethodDefinitionHandle mh in owner.Value.GetMethods())
        {
            MethodDefinition m = md.GetMethodDefinition(mh);
            string n = md.GetString(m.Name);
            if (n == "Install" && m.RelativeVirtualAddress != 0) calls = Calls(pe, md, m);
            else if (n.StartsWith("Install", StringComparison.Ordinal) && ReturnsBool(md, m)) required.Add(n);
        }
        if (calls == null || calls.Count == 0) { Console.WriteLine("  no calls read from EnforcementAdmission.Install"); return 1; }
        int bad = 0;
        foreach (string hook in required)
        {
            int at = calls.IndexOf("EnforcementAdmission." + hook), n = calls.Count(c => c == "EnforcementAdmission." + hook);
            string next = at >= 0 && at + 1 < calls.Count ? calls[at + 1] : "none";
            if (n == 1 && next == "EnforcementAdmission.Require") Console.WriteLine($"  {hook}: result goes to Require");
            else { Console.WriteLine($"  {hook}: NOT REQUIRED (calls {n}, next call {next})"); bad++; }
        }
        return bad;
    }

    static List<string> Calls(PEReader pe, MetadataReader md, MethodDefinition m)
    {
        var list = new List<string>();
        byte[] il = pe.GetMethodBody(m.RelativeVirtualAddress).GetILBytes();
        for (int i = 0; i < il.Length;)
        {
            short v = il[i] == 0xFE ? (short)(0xFE00 | il[i + 1]) : il[i];
            OpCode op = Ops[v]; i += op.Size;
            int len = op.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i),
                _ => 4
            };
            if (op.OperandType == OperandType.InlineMethod) list.Add(Name(md, MetadataTokens.EntityHandle(BitConverter.ToInt32(il, i))));
            i += len;
        }
        return list;
    }

    static bool ReturnsBool(MetadataReader md, MethodDefinition m)
    {
        BlobReader r = md.GetBlobReader(m.Signature);
        SignatureHeader h = r.ReadSignatureHeader();
        if (h.IsGeneric) r.ReadCompressedInteger();
        r.ReadCompressedInteger();
        return r.ReadSignatureTypeCode() == SignatureTypeCode.Boolean;
    }

    static string Name(MetadataReader md, EntityHandle h)
    {
        switch (h.Kind)
        {
            case HandleKind.MethodDefinition:
                var d = md.GetMethodDefinition((MethodDefinitionHandle)h);
                return md.GetString(md.GetTypeDefinition(d.GetDeclaringType()).Name) + "." + md.GetString(d.Name);
            case HandleKind.MemberReference:
                var r = md.GetMemberReference((MemberReferenceHandle)h);
                string owner = r.Parent.Kind switch
                {
                    HandleKind.TypeReference => md.GetString(md.GetTypeReference((TypeReferenceHandle)r.Parent).Name),
                    HandleKind.TypeDefinition => md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)r.Parent).Name),
                    _ => "?"
                };
                return owner + "." + md.GetString(r.Name);
            case HandleKind.MethodSpecification:
                return Name(md, md.GetMethodSpecification((MethodSpecificationHandle)h).Method);
            default: return "?";
        }
    }

    // The launcher inside a package: a plain or ReadyToRun KMHServerAddon.dll, or a single-file KMHServerAddon host.
    static byte[] FromZip(string zip)
    {
        using ZipArchive z = ZipFile.OpenRead(zip);
        foreach (string want in new[] { Launcher + ".dll", Launcher + ".exe", Launcher })
            foreach (ZipArchiveEntry e in z.Entries.Where(e => e.Name == want))
            {
                using var s = e.Open(); var ms = new MemoryStream(); s.CopyTo(ms);
                byte[] image = LauncherOrSelf(ms.ToArray());
                if (AssemblyName(image) == Launcher) return image;
            }
        return null;
    }

    static byte[] LauncherOrSelf(byte[] bytes) => FromBundle(bytes, Launcher + ".dll") ?? bytes;

    static string AssemblyName(byte[] image)
    {
        try
        {
            using var pe = new PEReader(new MemoryStream(image));
            if (!pe.HasMetadata) return null;
            MetadataReader md = pe.GetMetadataReader();
            return md.IsAssembly ? md.GetString(md.GetAssemblyDefinition().Name) : null;
        }
        catch (BadImageFormatException) { return null; }
    }

    static byte[] Resource(byte[] image, string name)
    {
        using var pe = new PEReader(new MemoryStream(image));
        MetadataReader md = pe.GetMetadataReader();
        foreach (ManifestResourceHandle h in md.ManifestResources)
        {
            ManifestResource r = md.GetManifestResource(h);
            if (md.GetString(r.Name) != name || !r.Implementation.IsNil) continue;
            PEMemoryBlock block = pe.GetSectionData(pe.PEHeaders.CorHeader.ResourcesDirectory.RelativeVirtualAddress);
            BlobReader br = block.GetReader((int)r.Offset, block.Length - (int)r.Offset);
            return br.ReadBytes(br.ReadInt32());
        }
        return null;
    }

    static int Extract(string file, string name, string outPath)
    {
        byte[] image = file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? FromZip(file) : LauncherOrSelf(File.ReadAllBytes(file));
        byte[] x = image == null || AssemblyName(image) == null ? null : Resource(image, name);
        if (x == null) { Console.WriteLine($"no {name} in {Path.GetFileName(file)}"); return 1; }
        File.WriteAllBytes(outPath, x);
        Console.WriteLine($"{name}: {x.Length} bytes");
        return 0;
    }

    // A single-file host: the header offset sits just before the bundle signature; entries are offset, size, compressed
    // size (bundle v6+), type, path.
    static byte[] FromBundle(byte[] host, string entry)
    {
        int s = IndexOf(host, BundleSig);
        if (s < 8) return null;
        long headerOffset = BitConverter.ToInt64(host, s - 8);
        if (headerOffset <= 0 || headerOffset >= host.Length) return null;
        using var br = new BinaryReader(new MemoryStream(host) { Position = headerOffset });
        uint major = br.ReadUInt32(); br.ReadUInt32();
        int count = br.ReadInt32(); br.ReadString();
        if (major >= 2) { br.ReadInt64(); br.ReadInt64(); br.ReadInt64(); br.ReadInt64(); br.ReadUInt64(); }
        for (int k = 0; k < count; k++)
        {
            long off = br.ReadInt64(), size = br.ReadInt64(), packed = major >= 6 ? br.ReadInt64() : 0;
            br.ReadByte(); string path = br.ReadString();
            if (!string.Equals(Path.GetFileName(path), entry, StringComparison.OrdinalIgnoreCase)) continue;
            if (packed == 0) return host.AsSpan((int)off, (int)size).ToArray();
            using var z = new DeflateStream(new MemoryStream(host, (int)off, (int)packed), CompressionMode.Decompress);
            var o = new MemoryStream(); z.CopyTo(o);
            return o.Length == size ? o.ToArray() : null;
        }
        return null;
    }

    static int IndexOf(byte[] a, byte[] b)
    {
        for (int i = 0; i <= a.Length - b.Length; i++)
        {
            int j = 0; while (j < b.Length && a[i + j] == b[j]) j++;
            if (j == b.Length) return i;
        }
        return -1;
    }
}
