using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;

// Median and p95 over repeated samples at several scales, so a change is judged on a distribution, not one run.
class B
{
    static string[] _probe;
    static Assembly _asm;

    static int Main(string[] a)
    {
        if (a.Length < 1) { Console.WriteLine("usage: bench <addon.dll> <probe dirs...>"); return 2; }
        string target = Path.GetFullPath(a[0]);
        _probe = a.Skip(1).Select(Path.GetFullPath).ToArray();
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);

        _asm = Assembly.LoadFrom(target);
        Console.WriteLine($"assembly: {_asm.GetName().Name} v{_asm.GetName().Version}");
        Console.WriteLine($"runtime:  {Environment.Version}, {(Environment.Is64BitProcess ? "x64" : "x86")}, "
                        + $"server-gc={System.Runtime.GCSettings.IsServerGC}");
        Console.WriteLine();

        Ready();

        // BENCH_COMPACT=1 writes every store without indentation, to price the whitespace.
        if (Environment.GetEnvironmentVariable("BENCH_COMPACT") == "1")
        {
            object settings = T("JsonFileStore")?.GetField("Settings", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
            settings?.GetType().GetProperty("Formatting")?.SetValue(settings, Enum.ToObject(settings.GetType().GetProperty("Formatting").PropertyType, 0));
            Console.WriteLine($"note: stores written compact ({settings != null})");
        }

        var rows = new List<Row>();
        // BENCH_ONLY=<part of a section name> runs just those sections, for a quick look at one path.
        string only = Environment.GetEnvironmentVariable("BENCH_ONLY");
        void Add(string name, Func<IEnumerable<Row>> section)
        {
            if (string.IsNullOrEmpty(only) || only.Split(',').Any(o => name.IndexOf(o.Trim(), StringComparison.OrdinalIgnoreCase) >= 0))
                rows.AddRange(section());
        }
        Add(nameof(FrameCodecScales), FrameCodecScales);
        Add(nameof(ItemKeyScales), ItemKeyScales);
        Add(nameof(SeenGuardScales), SeenGuardScales);
        Add(nameof(IntegrityScanScales), IntegrityScanScales);
        Add(nameof(EnvelopeScales), EnvelopeScales);
        Add(nameof(EncodeScales), EncodeScales);
        Add(nameof(DisplayTextScales), DisplayTextScales);
        Add(nameof(JsonStrategyProbe), JsonStrategyProbe);
        Add(nameof(PersistenceScales), PersistenceScales);
        Add(nameof(TreasuryCommitScales), TreasuryCommitScales);
        Add(nameof(SiteBroadcastScales), SiteBroadcastScales);
        Add(nameof(PlayerStatsScales), PlayerStatsScales);
        Add(nameof(StatusExportScales), StatusExportScales);
        Add(nameof(TxRepositoryScales), TxRepositoryScales);
        Add(nameof(BuyCostScales), BuyCostScales);
        Add(nameof(SiteCycleScales), SiteCycleScales);
        Add(nameof(ColonistSaveScales), ColonistSaveScales);
        Add(nameof(NoticeScales), NoticeScales);
        Add(nameof(ContributionScales), ContributionScales);
        Add(nameof(TreasurySnapshotScales), TreasurySnapshotScales);
        Add(nameof(WorldContributeScales), WorldContributeScales);
        Add(nameof(DonationScales), DonationScales);
        Add(nameof(MarketRequestScales), MarketRequestScales);
        Add(nameof(ReputationScales), ReputationScales);
        Add(nameof(WorldBroadcastScales), WorldBroadcastScales);
        Add(nameof(JoinPushScales), JoinPushScales);
        Add(nameof(CatalogFingerprintScales), CatalogFingerprintScales);
        Add(nameof(RefreshReplyScales), RefreshReplyScales);
        Add(nameof(RefreshCoverage), RefreshCoverage);

        Console.WriteLine($"{"scenario",-46}{"n",8}{"median",12}{"p95",12}{"per-op",14}");
        Console.WriteLine(new string('-', 92));
        foreach (Row r in rows) Console.WriteLine(r);
        Console.WriteLine();
        Console.WriteLine($"rows: {rows.Count}");
        return 0;
    }

    // Best effort: the paths timed here are pure, so a host assembly this harness cannot load must not stop the run.
    static void Ready()
    {
        try
        {
            Type t = Types().FirstOrDefault(x => x.Name == "KmhReadiness");
            t?.GetMethod("Ready", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.Invoke(null, null);
        }
        catch (Exception) { Console.WriteLine("note: readiness not faked (host assembly absent); pure paths unaffected"); }
    }

    static Type[] Types()
    {
        try { return _asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(x => x != null).ToArray(); }
    }

    static Type T(string name) => Types().FirstOrDefault(x => x.Name == name);

    static MethodInfo M(Type t, string name, int argc) => t?.GetMethods(BindingFlags.Public | BindingFlags.Static)
        .FirstOrDefault(m => m.Name == name && m.GetParameters().Length == argc);

    // Bound, not reflected: MethodInfo.Invoke's ~0.1us is the small ops' whole budget, so it would time the harness.
    static TDel Bind<TDel>(MethodInfo m) where TDel : class
        => m == null ? null : Delegate.CreateDelegate(typeof(TDel), m, false) as TDel;

    sealed class Row
    {
        public string Name; public int N; public double Median, P95; public string Unit = "us/op";
        public double PerOp;
        public override string ToString()
            => $"{Name,-46}{N,8}{Median,10:0.000}ms{P95,10:0.000}ms{PerOp,11:0.000} {Unit}";
    }

    // Samples is deliberately plural: one timing is noise, and a p95 is what a player feels as a stutter.
    static Row Measure(string name, int n, int opsPerSample, Action body, int samples = 9, int warmup = 3)
    {
        for (int i = 0; i < warmup; i++) body();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();

        var ms = new double[samples];
        for (int i = 0; i < samples; i++)
        {
            Stopwatch sw = Stopwatch.StartNew();
            body();
            sw.Stop();
            ms[i] = sw.Elapsed.TotalMilliseconds;
        }
        Array.Sort(ms);
        double median = ms[samples / 2];
        double p95 = ms[(int)Math.Min(samples - 1, Math.Ceiling(0.95 * samples) - 1)];
        return new Row { Name = name, N = n, Median = median, P95 = p95, PerOp = median * 1000.0 / opsPerSample };
    }

    // A save is a deep copy under the store lock, then serialize and write outside it; timed apart so each part shows.
    static IEnumerable<Row> PersistenceScales()
    {
        Type copy = T("KmhDeepCopy"), store = T("JsonFileStore"), vault = T("TreasurySnapshot"), entry = T("PlayerLeaderboardEntry");
        if (copy == null || store == null || vault == null) yield break;
        MethodInfo ofList = copy.GetMethod("OfList", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo toJson = store.GetMethod("ToJson", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(typeof(object));
        MethodInfo save = store.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .First(m => m.Name == "Save" && m.GetParameters().Length == 3).MakeGenericMethod(typeof(object));
        string dir = Path.Combine(Path.GetTempPath(), "kmh-bench-persist");
        Directory.CreateDirectory(dir);
        long seq = 1;

        foreach (int n in new[] { 50, 200, 1000 })
        {
            IList vaults = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(vault));
            for (int i = 0; i < n; i++) vaults.Add(Fill(vault, 0, i, 20, 40));
            MethodInfo copyVaults = ofList.MakeGenericMethod(vault);
            object copied = copyVaults.Invoke(null, new object[] { vaults });
            string json = (string)toJson.Invoke(null, new object[] { copied });
            string path = Path.Combine(dir, "vaults-" + n + ".json");
            yield return Measure($"persist: deep copy {n} vaults (lock held)", n, 1, () => copyVaults.Invoke(null, new object[] { vaults }));
            yield return Measure($"persist: serialize {n} vaults ({json.Length / 1024}KB)", n, 1, () => toJson.Invoke(null, new object[] { copied }));
            yield return Measure($"persist: durable write {n} vaults", n, 1, () => save.Invoke(null, new object[] { path, copied, seq++ }), samples: 7, warmup: 2);
        }

        if (entry != null)
            foreach (int n in new[] { 50, 200 })
            {
                IList entries = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(entry));
                for (int i = 0; i < n; i++) entries.Add(Fill(entry, 0, i, 4, 4));
                MethodInfo copyEntries = ofList.MakeGenericMethod(entry);
                string path = Path.Combine(dir, "stats-" + n + ".json");
                yield return Measure($"persist: one PlayerStats save, {n} players", n, 1,
                    () => save.Invoke(null, new object[] { path, copyEntries.Invoke(null, new object[] { entries }), seq++ }), samples: 7, warmup: 2);
            }
        try { Directory.Delete(dir, true); } catch (Exception) { }
    }

    // Every public member filled, collections sized as asked, so a size sweep scales the real shape of the DTO.
    static object Fill(Type t, int depth, int seed, int dictSize, int listSize)
    {
        if (t == typeof(string)) return "v" + seed + "-" + depth;
        Type nullable = Nullable.GetUnderlyingType(t);
        if (nullable != null) return Fill(nullable, depth, seed, dictSize, listSize);
        if (t.IsEnum) return Enum.GetValues(t).GetValue(0);
        if (t == typeof(bool)) return true;
        if (t.IsPrimitive) return Convert.ChangeType(seed % 100 + 1, t);
        if (t == typeof(decimal)) return 7m;
        if (t == typeof(DateTime)) return new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        if (t == typeof(DateTimeOffset)) return new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        if (t == typeof(TimeSpan)) return TimeSpan.FromMinutes(7);
        if (t == typeof(Guid)) return Guid.Empty;
        if (depth > 3 || t.IsArray) return null;
        if (t.IsGenericType)
        {
            Type def = t.GetGenericTypeDefinition(); Type[] args = t.GetGenericArguments();
            if (def == typeof(List<>) || def == typeof(HashSet<>))
            {
                object c = Activator.CreateInstance(t);
                MethodInfo add = t.GetMethod("Add");
                // Sized only on the DTO itself: nested collections stay small, as they are in real stores.
                for (int i = 0, count = depth <= 1 ? listSize : 2; i < count; i++) add.Invoke(c, new[] { Key(args[0], i) ?? Fill(args[0], depth + 1, i, dictSize, listSize) });
                return c;
            }
            if (def == typeof(Dictionary<,>))
            {
                IDictionary d = (IDictionary)Activator.CreateInstance(t);
                for (int i = 0, count = depth <= 1 ? dictSize : 2; i < count; i++) { object k = Key(args[0], i); if (k != null) d[k] = Fill(args[1], depth + 1, i, dictSize, listSize); }
                return d;
            }
            return null;
        }
        if (!t.IsClass) return Activator.CreateInstance(t);
        object o;
        try { o = Activator.CreateInstance(t, true); } catch (Exception) { return null; }
        foreach (PropertyInfo p in t.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            if (p.CanWrite && p.GetIndexParameters().Length == 0)
                try { p.SetValue(o, Fill(p.PropertyType, depth + 1, seed, dictSize, listSize)); } catch (Exception) { }
        return o;
    }

    static object Key(Type t, int i)
        => t == typeof(string) ? "Item" + i : t.IsPrimitive && t != typeof(bool) ? Convert.ChangeType(i + 1, t) : null;

    // The frame codec sits under every message on the wire, so its cost is paid by every feature.
    static IEnumerable<Row> FrameCodecScales()
    {
        Type codec = T("KmhFrameCodec");
        var deflate = Bind<Func<byte[], byte[]>>(M(codec, "Deflate", 1));
        var inflate = Bind<Func<byte[], int, byte[]>>(M(codec, "Inflate", 2));
        if (deflate == null || inflate == null) yield break;

        foreach (int rows in new[] { 25, 200, 2000 })
        {
            byte[] raw = System.Text.Encoding.UTF8.GetBytes(SnapshotJson(rows));
            byte[] packed = deflate(raw);
            const int ops = 200;

            yield return Measure($"frame codec: deflate a {rows}-row snapshot ({raw.Length / 1024}KB)", rows, ops,
                () => { for (int i = 0; i < ops; i++) deflate(raw); });

            if (packed != null)
                yield return Measure($"frame codec: inflate it back", rows, ops,
                    () => { for (int i = 0; i < ops; i++) inflate(packed, 8 * 1024 * 1024); });
        }
    }

    // Every vault row, marketplace row and want is keyed through this on both sides of the wire.
    static IEnumerable<Row> ItemKeyScales()
    {
        Type k = T("ItemKey");
        var compose = Bind<Func<string, string, int, string>>(M(k, "Compose", 3));
        var matches = Bind<Func<string, string, string, int, bool>>(M(k, "Matches", 4));
        if (compose == null) yield break;

        string[] defs = { "Steel", "MedicineHerbal", "MealSimple", "Cloth", "Plasteel", "ComponentIndustrial" };
        string[] stuff = { null, "Steel", "Plasteel", "WoodLog" };
        const int ops = 200000;

        yield return Measure("item key: compose", ops, ops, () =>
        {
            for (int i = 0; i < ops; i++) compose(defs[i % defs.Length], stuff[i % stuff.Length], i % 6);
        });

        if (matches != null)
        {
            string key = compose("Steel", "Plasteel", 3);
            yield return Measure("item key: match against a want", ops, ops,
                () => { for (int i = 0; i < ops; i++) matches(key, "Steel", "Plasteel", 3); });
        }
    }

    // The boot scan reads every data file; Unit is MB allocated per scan, the time is in the median column.
    static IEnumerable<Row> IntegrityScanScales()
    {
        Type integrity = T("KmhDataIntegrity"), paths = T("KmhDataPaths"), store = T("JsonFileStore"), vault = T("TreasurySnapshot");
        Type dataFile = paths?.GetNestedType("DataFile", BindingFlags.Public | BindingFlags.NonPublic);
        MethodInfo scan = integrity?.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .FirstOrDefault(m => m.Name == "Scan" && m.GetParameters().Length == 2);
        if (scan == null || dataFile == null || store == null || vault == null) yield break;
        MethodInfo toJson = store.GetMethod("ToJson", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(typeof(object));
        string dir = Path.Combine(Path.GetTempPath(), "kmh-bench-scan");
        Directory.CreateDirectory(dir);
        foreach (int n in new[] { 25, 250 })
        {
            IList vaults = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(vault));
            for (int i = 0; i < n; i++) vaults.Add(Fill(vault, 0, i, 20, 40));
            string path = Path.Combine(dir, "store-" + n + ".json");
            File.WriteAllText(path, (string)toJson.Invoke(null, new object[] { vaults }));
            IList files = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(dataFile));
            files.Add(Activator.CreateInstance(dataFile, "bench", path, false, false, 0));
            long mb = new FileInfo(path).Length / (1024 * 1024);
            Row row = Measure($"integrity: boot scan of one {mb}MB store", 1, 1, () => scan.Invoke(null, new object[] { files, 99 }), samples: 5, warmup: 1);
            long before = GC.GetAllocatedBytesForCurrentThread();
            scan.Invoke(null, new object[] { files, 99 });
            row.PerOp = (GC.GetAllocatedBytesForCurrentThread() - before) / (1024.0 * 1024.0);
            row.Unit = "MB alloc";
            yield return row;
        }
        try { Directory.Delete(dir, true); } catch (Exception) { }
    }

    // Every value request claims its op id here; a burst of fresh ids inside one window is the flood shape.
    static IEnumerable<Row> SeenGuardScales()
    {
        Type g = T("KmhSeenGuard");
        ConstructorInfo ctor = g?.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(c => c.GetParameters().Length >= 1 && c.GetParameters()[0].ParameterType == typeof(TimeSpan));
        MethodInfo mark = g?.GetMethod("MarkIfNew", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(string), typeof(long) }, null);
        if (ctor == null || mark == null) yield break;
        object[] ctorArgs = ctor.GetParameters().Length == 1 ? new object[] { TimeSpan.FromMinutes(10) } : new object[] { TimeSpan.FromMinutes(10), 4096 };
        foreach (int n in new[] { 5000, 20000, 50000 })
        {
            string[] ids = Enumerable.Range(0, n).Select(i => "op-" + i).ToArray();
            yield return Measure($"seen guard: {n} fresh ids in one window", n, n, () =>
            {
                object guard = ctor.Invoke(ctorArgs);
                var claim = (Func<string, long, bool>)Delegate.CreateDelegate(typeof(Func<string, long, bool>), guard, mark);
                long now = TimeSpan.FromHours(1).Ticks;
                for (int i = 0; i < ids.Length; i++) claim(ids[i], now + i);
            }, samples: 5, warmup: 1);
        }
    }

    // A snapshot is serialized once per share key, but a chat line is serialized per message.
    static IEnumerable<Row> EnvelopeScales()
    {
        Type env = T("KmhEnvelope");
        ConstructorInfo ctor = env?.GetConstructors()
            .FirstOrDefault(c => c.GetParameters().Length >= 2 && c.GetParameters()[0].ParameterType == typeof(string));
        MethodInfo ser = env?.GetMethod("Serialize", BindingFlags.Public | BindingFlags.Instance);
        var parse = Bind<Func<string, object>>(M(env, "TryParse", 1));
        if (ctor == null || ser == null) yield break;
        int argc = ctor.GetParameters().Length;
        object[] Args(object payload) => argc == 2 ? new[] { "kmh.bench", payload }
                                                   : new object[] { "kmh.bench", payload, -1 };

        foreach (int rows in new[] { 25, 200, 2000 })
        {
            object payload = Rows(rows);
            object one = ctor.Invoke(Args(payload));
            int ops = rows >= 2000 ? 50 : 400;

            // The envelope is built once and serialized once per share key, so the build is inside the timing.
            yield return Measure($"envelope: build + serialize {rows} rows", rows, ops,
                () => { for (int i = 0; i < ops; i++) ser.Invoke(ctor.Invoke(Args(payload)), null); });

            if (parse != null)
            {
                string wire = (string)ser.Invoke(one, null);
                yield return Measure($"envelope: parse {rows} rows back", rows, ops,
                    () => { for (int i = 0; i < ops; i++) parse(wire); });
            }
        }
    }

    // Allocation beside time: an intermediate copy of a large payload is garbage the GC pays for.
    static IEnumerable<Row> EncodeScales()
    {
        Type api = T("KmhApiServer");
        Type env = T("KmhEnvelope");
        MethodInfo encode = api?.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m => m.Name == "Encode" && m.GetParameters().Length == 2);
        ConstructorInfo ctor = env?.GetConstructors()
            .FirstOrDefault(c => c.GetParameters().Length >= 2 && c.GetParameters()[0].ParameterType == typeof(string));
        if (encode == null || ctor == null) yield break;
        int argc = ctor.GetParameters().Length;

        foreach (int rows in new[] { 25, 200, 2000 })
        {
            object[] args = argc == 2 ? new object[] { "kmh.bench", Rows(rows) } : new object[] { "kmh.bench", Rows(rows), -1 };
            object one = ctor.Invoke(args);
            int ops = rows >= 2000 ? 50 : 400;
            foreach (bool compress in new[] { false, true })
            {
                object[] call = { one, compress };
                string what = compress ? "deflated" : "plain";
                yield return Measure($"encode: {rows} rows to a {what} frame", rows, ops,
                    () => { for (int i = 0; i < ops; i++) encode.Invoke(null, call); });
                yield return Allocated($"encode: {rows} rows to a {what} frame", rows, ops,
                    () => { for (int i = 0; i < ops; i++) encode.Invoke(null, call); });
            }
        }
    }

    static Row Allocated(string name, int n, int ops, Action body)
    {
        body();
        var kb = new double[5];
        for (int i = 0; i < kb.Length; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            body();
            kb[i] = (GC.GetAllocatedBytesForCurrentThread() - before) / 1024.0 / ops;
        }
        Array.Sort(kb);
        return new Row { Name = name + " (alloc)", N = n, PerOp = kb[kb.Length / 2], Unit = "KB/op" };
    }

    // Runs per drawn chat line and per drawn browser row, so it is frame cost, not request cost.
    static IEnumerable<Row> DisplayTextScales()
    {
        var inert = Bind<Func<string, int, string>>(M(T("KmhDisplayText"), "Inert", 2));
        if (inert == null) yield break;

        string plain = "a perfectly ordinary chat line with nothing special in it at all";
        string nasty = "<color=#ff0000><size=40>shout</size></color> and <b>more</b> " + new string('x', 200);
        const int ops = 200000;

        yield return Measure("display text: inert a plain line", ops, ops,
            () => { for (int i = 0; i < ops; i++) inert(plain, 512); });
        yield return Measure("display text: inert a rich-text line", ops, ops,
            () => { for (int i = 0; i < ops; i++) inert(nasty, 512); });
    }

    // Not a KMH path: splits an envelope parse into per-call serializer setup versus reading the bytes.
    static IEnumerable<Row> JsonStrategyProbe()
    {
        string json = SnapshotJson(200);
        var cached = Newtonsoft.Json.JsonSerializer.CreateDefault();
        const int ops = 400;

        yield return Measure("probe: JsonConvert.DeserializeObject<JObject>", 200, ops,
            () => { for (int i = 0; i < ops; i++) Newtonsoft.Json.JsonConvert.DeserializeObject<Newtonsoft.Json.Linq.JObject>(json); });

        yield return Measure("probe: cached JsonSerializer + JsonTextReader", 200, ops, () =>
        {
            for (int i = 0; i < ops; i++)
                using (var sr = new StringReader(json))
                using (var jr = new Newtonsoft.Json.JsonTextReader(sr))
                    cached.Deserialize<Newtonsoft.Json.Linq.JObject>(jr);
        });

        yield return Measure("probe: JObject.Parse", 200, ops,
            () => { for (int i = 0; i < ops; i++) Newtonsoft.Json.Linq.JObject.Parse(json); });

        // A size sweep, because one size cannot tell a fixed per-call cost from a per-byte one.
        foreach (int r in new[] { 1, 5, 25, 100, 500 })
        {
            string small = SnapshotJson(r);
            int n = small.Length;
            yield return Measure($"probe: JObject.Parse {r,4} rows ({n,6} bytes)", r, ops,
                () => { for (int i = 0; i < ops; i++) Newtonsoft.Json.Linq.JObject.Parse(small); });
        }
    }

    // One player's deposit while others hold saved gear: the commit holds the treasury lock throughout.
    static IEnumerable<Row> TreasuryCommitScales()
    {
        Type store = T("TreasuryStore"), vaultT = T("TreasurySnapshot"), payloadT = T("KmhThingPayload");
        if (store == null || vaultT == null || payloadT == null) yield break;
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        object vaults = store.GetField("_vaults", S).GetValue(null);
        PropertyInfo item = vaults.GetType().GetProperty("Item");
        MethodInfo clear = vaults.GetType().GetMethod("Clear", Type.EmptyTypes);
        object gate = store.GetField("_lock", S).GetValue(null);
        Func<bool> save = Bind<Func<bool>>(store.GetMethod("SaveToDisk", S, null, Type.EmptyTypes, null));
        Func<string, int, string, bool> deposit = Bind<Func<string, int, string, bool>>(store.GetMethod("DepositSilver", S));
        Func<string, string> personal = Bind<Func<string, string>>(store.GetMethod("PersonalKeyFor", S));
        PropertyInfo payloadsP = vaultT.GetProperty("ItemPayloads");

        foreach ((int players, int stacks, int blobChars) in new[] { (50, 20, 0), (4, 128, 64 * 1024), (16, 128, 64 * 1024), (200, 40, 4 * 1024) })
        {
            lock (gate)
            {
                clear.Invoke(vaults, null);
                for (int p = 0; p < players; p++)
                {
                    string key = personal("bench_holder_" + p);
                    object v = Activator.CreateInstance(vaultT);
                    vaultT.GetProperty("OwnerKey").SetValue(v, key);
                    IList list = (IList)payloadsP.GetValue(v);
                    for (int s = 0; s < stacks; s++)
                    {
                        object pl = Activator.CreateInstance(payloadT);
                        payloadT.GetProperty("DefName").SetValue(pl, "Gun_Revolver");
                        payloadT.GetProperty("StackCount").SetValue(pl, 1);
                        payloadT.GetProperty("Fingerprint").SetValue(pl, $"fp{p}-{s}");
                        payloadT.GetProperty("Fidelity").SetValue(pl, "full");
                        if (blobChars > 0)
                        {
                            string head = $"<thing><def>Gun_Revolver</def><id>Gun_Revolver{p * 100000 + s}</id><pad>";
                            payloadT.GetProperty("ScribeXml").SetValue(pl, head + new string('x', blobChars - head.Length - 18) + "</pad></thing>");
                        }
                        list.Add(pl);
                    }
                    item.SetValue(vaults, v, new object[] { key });
                }
            }
            // Pre-written so the seed save skips their durable writes; seeding is not what is timed.
            if (blobChars > 0)
                lock (gate)
                    foreach (object v in (IEnumerable)vaults.GetType().GetProperty("Values").GetValue(vaults))
                        foreach (object pl in (IList)payloadsP.GetValue(v))
                        {
                            string blob = (string)payloadT.GetProperty("ScribeXml").GetValue(pl);
                            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(blob))).ToLowerInvariant();
                            string path = Path.Combine(AppContext.BaseDirectory, "KMH-Data", "Treasury", "Blobs", hash.Substring(0, 2), hash + ".xml");
                            Directory.CreateDirectory(Path.GetDirectoryName(path));
                            if (!File.Exists(path)) File.WriteAllText(path, blob, new System.Text.UTF8Encoding(false));
                        }
            if (!save()) { Console.WriteLine("note: treasury seed save failed"); yield break; }
            long held = (long)players * stacks * blobChars;
            int n = 0;
            yield return Measure($"treasury: other's deposit, {players}x{stacks} held, {held / (1024 * 1024)}M chars", players, 1,
                () => { if (!deposit("bench_depositor", 1, "bench")) throw new InvalidOperationException("deposit refused"); n++; },
                samples: 9, warmup: 2);
        }
        lock (gate) clear.Invoke(vaults, null);
        save();
    }

    // One site broadcast without sockets: every verified player's board built and deflated, as the router would send it.
    static IEnumerable<Row> SiteBroadcastScales()
    {
        Type store = T("SiteStore"), entryT = T("SiteEntry"), api = T("KmhApiServer"), envT = T("KmhEnvelope");
        if (store == null || entryT == null || api == null || envT == null) yield break;
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var byTile = (IDictionary)store.GetField("_byTile", S).GetValue(null);
        object gate = store.GetField("_lock", S).GetValue(null);
        MethodInfo perUser = store.GetMethod("BuildSnapshotFor", S, null, new[] { typeof(string) }, null);
        MethodInfo shared = store.GetMethod("BoardsForBroadcast", S);
        MethodInfo encode = api.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m => m.Name == "Encode" && m.GetParameters().Length == 2);
        ConstructorInfo ctor = envT.GetConstructors()
            .FirstOrDefault(c => c.GetParameters().Length >= 2 && c.GetParameters()[0].ParameterType == typeof(string));
        if (perUser == null || encode == null || ctor == null) yield break;
        object Env(object data) => ctor.GetParameters().Length == 2 ? ctor.Invoke(new[] { "kmh.site.snapshot", data })
                                                                   : ctor.Invoke(new[] { "kmh.site.snapshot", data, -1 });

        foreach ((int sites, int players) in new[] { (40, 10), (150, 40), (400, 60) })
        {
            FillSites(sites, players);
            string[] users = Enumerable.Range(0, players).Select(p => p % 2 == 0 ? "bench_owner_" + (p / 2) : "bench_player_" + p).ToArray();

            string label = $"sites: board per player, {sites} sites x {players}";
            Action today = () => { foreach (string u in users) encode.Invoke(null, new[] { Env(perUser.Invoke(null, new object[] { u })), (object)true }); };
            yield return Measure(label, players, 1, today, samples: 9, warmup: 2);
            yield return Allocated(label, players, 1, today);

            if (shared != null)
            {
                Action once = () =>
                {
                    var build = (Delegate)shared.Invoke(null, null);
                    var frames = new Dictionary<object, object>(ReferenceEqualityComparer.Instance);
                    foreach (string u in users)
                    {
                        object snap = build.DynamicInvoke(u);
                        if (!frames.ContainsKey(snap)) frames[snap] = encode.Invoke(null, new[] { Env(snap), (object)true });
                    }
                };
                string label2 = $"sites: shared boards, {sites} sites x {players}";
                yield return Measure(label2, players, 1, once, samples: 9, warmup: 2);
                yield return Allocated(label2, players, 1, once);
            }
        }
        lock (gate) byTile.Clear();
    }

    static void FillSites(int sites, int players)
    {
        Type store = T("SiteStore"), entryT = T("SiteEntry");
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var byTile = (IDictionary)store.GetField("_byTile", S).GetValue(null);
        object gate = store.GetField("_lock", S).GetValue(null);
        PropertyInfo P(string n) => entryT.GetProperty(n);
        string[] modes = { "public", "public", "public", "guild_only", "guild_only", "public", "private", "public", "guild_only", "public" };
        lock (gate)
        {
            byTile.Clear();
            for (int i = 0; i < sites; i++)
            {
                object s = Activator.CreateInstance(entryT);
                string owner = "bench_owner_" + (i % Math.Max(1, players / 2));
                P("Tile").SetValue(s, 100000 + i);
                P("OwnerUsername").SetValue(s, owner);
                P("SiteName").SetValue(s, "Bench site " + i);
                P("AccessMode").SetValue(s, modes[i % modes.Length]);
                P("ItemDefName").SetValue(s, "Steel");
                P("BaseAmountPerCycle").SetValue(s, 5);
                P("MarketValuePerUnit").SetValue(s, 2f);
                P("Archetype").SetValue(s, "quarry");
                var workers = (IList)Activator.CreateInstance(P("Workers").PropertyType);
                // Real worker keys are "username#<pawn id>"; a non-numeric tail reads as an account of its own in v1.4.0.
                for (int w = 0; w < 4; w++) workers.Add($"{owner}#{1000 + i * 4 + w}");
                P("Workers").SetValue(s, workers);
                var stored = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["Steel"] = 40 + i, ["WoodLog"] = 12, ["Plasteel"] = 3 };
                P("StoredItems").SetValue(s, stored);
                if (i % 20 == 7)
                {
                    P("OutpostState").SetValue(s, "claimable");
                    P("ClaimEligibleUsername").SetValue(s, "bench_player_" + (i % players));
                }
                byTile[100000 + i] = s;
            }
        }
    }

    // One standings and one Colonist Records reply as a request is answered: build, filter, hash and deflate.
    static IEnumerable<Row> PlayerStatsScales()
    {
        Type store = T("PlayerStatsStore"), handler = T("PlayerStatsHandler"), entryT = T("PlayerLeaderboardEntry"),
             fallenT = T("FallenRecord"), rosterT = T("RosterState"), colT = T("ColonistEntry"),
             api = T("KmhApiServer"), envT = T("KmhEnvelope"), siteStore = T("SiteStore");
        if (store == null || handler == null || entryT == null || fallenT == null || rosterT == null || colT == null) yield break;
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var entries = (IDictionary)store.GetField("_entries", S).GetValue(null);
        var rosters = (IDictionary)store.GetField("_rosters", S).GetValue(null);
        var fallen = (IList)store.GetField("_fallen", S).GetValue(null);
        object gate = store.GetField("_lock", S).GetValue(null);
        MethodInfo statsReply = handler.GetMethod("ClientSnapshot", S);
        MethodInfo rosterBuild = store.GetMethod("BuildColonistRoster", S, null, Type.EmptyTypes, null);
        MethodInfo rosterFor = handler.GetMethod("ColonistRosterForClients", S);
        MethodInfo hash = handler.GetMethod("HashOf", S);
        MethodInfo encode = api.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m => m.Name == "Encode" && m.GetParameters().Length == 2);
        ConstructorInfo ctor = envT.GetConstructors()
            .FirstOrDefault(c => c.GetParameters().Length >= 2 && c.GetParameters()[0].ParameterType == typeof(string));
        if (statsReply == null || rosterBuild == null || rosterFor == null || hash == null || encode == null || ctor == null) yield break;
        object Env(string kind, object data) => ctor.GetParameters().Length == 2 ? ctor.Invoke(new[] { kind, data })
                                                                               : ctor.Invoke(new[] { kind, data, -1 });
        void Set(object o, string n, object v) => o.GetType().GetProperty(n).SetValue(o, v);

        foreach ((int players, int sites) in new[] { (100, 40), (400, 150), (1000, 400) })
        {
            FillSites(sites, Math.Min(players, 60));
            lock (gate)
            {
                entries.Clear(); rosters.Clear(); fallen.Clear();
                for (int p = 0; p < players; p++)
                {
                    string u = p % 2 == 0 ? "bench_owner_" + (p / 2) : "bench_player_" + p;
                    object e = Activator.CreateInstance(entryT);
                    Set(e, "Username", u); Set(e, "ColonyName", "Colony " + p); Set(e, "Wealth", 10000L + p * 37);
                    Set(e, "Kills", p % 90); Set(e, "ActiveSeconds", 3600L * (p % 50)); Set(e, "TopColonistName", "Hero " + p);
                    entries[u] = e;
                    object r = Activator.CreateInstance(rosterT);
                    var cols = (IList)rosterT.GetProperty("Colonists").GetValue(r);
                    for (int c = 0; c < 10; c++)
                    {
                        object col = Activator.CreateInstance(colT);
                        Set(col, "Id", $"Pawn{p}_{c}"); Set(col, "Name", $"Col {c}"); Set(col, "Title", "Miner"); Set(col, "Kills", c);
                        cols.Add(col);
                    }
                    rosters[u] = r;
                    for (int f = 0; f < 25; f++)
                    {
                        object rec = Activator.CreateInstance(fallenT);
                        Set(rec, "Username", u); Set(rec, "SaveId", "s1"); Set(rec, "ColonyDay", f);
                        object col = Activator.CreateInstance(colT);
                        Set(col, "Id", $"Dead{p}_{f}"); Set(col, "Name", $"Gone {f}"); Set(col, "Kills", f);
                        Set(rec, "Colonist", col);
                        fallen.Add(rec);
                    }
                }
            }

            Dump($"standings-{players}", "kmh.player_stats.snapshot", statsReply.Invoke(null, null));
            MethodInfo rosterDump = handler.GetMethod("ColonistRosterReply", S);
            if (rosterDump != null) Dump($"records-{players}", "kmh.records.colonists", rosterDump.Invoke(null, null));
            Action stats = () => { object s = statsReply.Invoke(null, null); hash.Invoke(null, new[] { s }); encode.Invoke(null, new[] { Env("kmh.player_stats.snapshot", s), (object)true }); };
            string l1 = $"stats: one standings reply, {players} players";
            yield return Measure(l1, players, 1, stats, samples: 9, warmup: 2);
            yield return Allocated(l1, players, 1, stats);

            MethodInfo rosterReply = handler.GetMethod("ColonistRosterReply", S);
            Func<object> records = rosterReply != null ? () => rosterReply.Invoke(null, null) : () => rosterFor.Invoke(null, new[] { rosterBuild.Invoke(null, null) });
            Action roster = () => { object s = records(); hash.Invoke(null, new[] { s }); encode.Invoke(null, new[] { Env("kmh.colonist_roster", s), (object)true }); };
            string l2 = $"stats: one records reply, {players} players";
            yield return Measure(l2, players, 1, roster, samples: 9, warmup: 2);
            yield return Allocated(l2, players, 1, roster);
        }
        lock (gate) { entries.Clear(); rosters.Clear(); fallen.Clear(); }
        lock (siteStore.GetField("_lock", S).GetValue(null)) ((IDictionary)siteStore.GetField("_byTile", S).GetValue(null)).Clear();
    }

    // What every buy pays to write its transaction row: the whole repository, at the size its pruning allows.
    static IEnumerable<Row> TxRepositoryScales()
    {
        Type repo = T("KmhTransactionRepository"), txT = T("KmhTransaction"), stateT = T("KmhTxState");
        if (repo == null || txT == null || stateT == null) yield break;
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        object index = repo.GetField("_index", S).GetValue(null);
        MethodInfo load = index.GetType().GetMethod("Load");
        Func<bool> save = Bind<Func<bool>>(repo.GetMethod("SaveToDisk", S, null, Type.EmptyTypes, null));
        if (load == null || save == null) yield break;
        foreach ((int rows, int keys) in new[] { (100, 500), (750, 5000) })
        {
            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(txT));
            for (int i = 0; i < rows; i++)
            {
                object t = Activator.CreateInstance(txT);
                txT.GetProperty("Id").SetValue(t, "tx" + i.ToString("D8"));
                txT.GetProperty("RequestKey").SetValue(t, "rk" + i);
                txT.GetProperty("Player").SetValue(t, "bench_player_" + (i % 60));
                txT.GetProperty("State").SetValue(t, Enum.Parse(stateT, "Confirmed"));
                txT.GetProperty("CreatedUtc").SetValue(t, DateTime.UtcNow.AddHours(-2).ToString("o"));
                txT.GetProperty("UpdatedUtc").SetValue(t, DateTime.UtcNow.AddHours(-2).ToString("o"));
                txT.GetProperty("EscrowSilver").SetValue(t, 250L + i);
                ((IDictionary)txT.GetProperty("EscrowItems").GetValue(t))["Steel"] = 10 + i % 40;
                list.Add(t);
            }
            var spent = new List<KeyValuePair<string, long>>();
            for (int k = 0; k < keys; k++) spent.Add(new KeyValuePair<string, long>("spent" + k, DateTime.UtcNow.Ticks));
            load.Invoke(index, new object[] { list, spent });
            yield return Measure($"tx repository: one save, {rows} rows + {keys} keys", rows, 1, () => save(), samples: 9, warmup: 2);
        }
        load.Invoke(index, new object[] { Activator.CreateInstance(typeof(List<>).MakeGenericType(txT)), null });
        save();
    }

    // One marketplace buy end to end: its time, and every file it writes durably on the way.
    static IEnumerable<Row> BuyCostScales()
    {
        Type ms = T("MarketplaceStore"), ts = T("TreasuryStore"), jfs = T("JsonFileStore");
        if (ms == null || ts == null || jfs == null) yield break;
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        MethodInfo post = ms.GetMethods(S).FirstOrDefault(m => m.Name == "Post" && m.GetParameters().Length == 8 && !m.GetParameters().Any(p => p.IsOut));
        MethodInfo buy = ms.GetMethods(S).FirstOrDefault(m => m.Name == "Buy" && m.GetParameters().Length == 4);
        MethodInfo depItem = ts.GetMethod("DepositItem", S), depSilver = ts.GetMethod("DepositSilver", S);
        MethodInfo stats = jfs.GetMethod("StatsSnapshot", S);
        if (post == null || buy == null || depItem == null || depSilver == null || stats == null) yield break;
        Dictionary<string, long> Saves()
        {
            var d = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (object s in (IEnumerable)stats.Invoke(null, null))
                d[(string)s.GetType().GetField("File").GetValue(s)] = (long)s.GetType().GetField("Saves").GetValue(s);
            return d;
        }
        string seller = "bench_seller", buyer = "bench_buyer";
        if (!(bool)depItem.Invoke(null, new object[] { seller, "Steel", 400, "bench" }) || !(bool)depSilver.Invoke(null, new object[] { buyer, 200000, "bench" }))
        { Console.WriteLine("note: buy seed refused"); yield break; }
        // 10 silver rounds the 5% tax to nothing; BENCH_BUY_PRICE=100 prices the buy that pays the house pool.
        int price = int.TryParse(Environment.GetEnvironmentVariable("BENCH_BUY_PRICE"), out int p0) && p0 > 0 ? p0 : 10;
        long id = (long)post.Invoke(null, new object[] { seller, "Steel", 400, price, "public", 0, "", 0 });
        if (id <= 0) { Console.WriteLine("note: buy listing refused"); yield break; }
        bool Buy() => (bool)buy.Invoke(null, new object[] { buyer, id, 1, null });
        Dictionary<string, long> before = Saves();
        FieldInfo hook = ms.GetField("AtBuyPhaseForTest", S);
        var phases = new List<string>();
        var clock = Stopwatch.StartNew();
        double last = 0;
        hook?.SetValue(null, (Action<string>)(p => { double now = clock.Elapsed.TotalMilliseconds; phases.Add($"{p} +{now - last:0}ms"); last = now; }));
        bool bought = Buy();
        hook?.SetValue(null, null);
        phases.Add($"end +{clock.Elapsed.TotalMilliseconds - last:0}ms");
        Dictionary<string, long> after = Saves();
        var wrote = after.Where(kv => kv.Value > (before.TryGetValue(kv.Key, out long b) ? b : 0))
                         .Select(kv => $"{kv.Key} x{kv.Value - (before.TryGetValue(kv.Key, out long b) ? b : 0)}").ToList();
        Console.WriteLine($"one buy ({(bought ? "bought" : "REFUSED")}): {wrote.Count} file(s) saved - {string.Join(", ", wrote)}");
        Console.WriteLine($"one buy, time by phase: {string.Join(" | ", phases)}");
        yield return Measure($"marketplace: one buy of one unit at {price}", 1, 1, () => { if (!Buy()) throw new InvalidOperationException("buy refused"); }, samples: 9, warmup: 2);
    }

    // A reward cycle with every site due at once, as the first sweep after downtime runs it: time, and every file saved.
    static IEnumerable<Row> SiteCycleScales()
    {
        Type store = T("SiteStore"), jfs = T("JsonFileStore");
        if (store == null || jfs == null) yield break;
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        MethodInfo cycle = store.GetMethod("RunRewardCycle", S);
        MethodInfo stats = jfs.GetMethod("StatsSnapshot", S);
        if (cycle == null || stats == null) yield break;
        long Saves(string file)
        {
            foreach (object s in (IEnumerable)stats.Invoke(null, null))
                if (string.Equals((string)s.GetType().GetField("File").GetValue(s), file, StringComparison.OrdinalIgnoreCase))
                    return (long)s.GetType().GetField("Saves").GetValue(s);
            return 0;
        }
        foreach (int sites in new[] { 40, 150 })
        {
            FillSites(sites, 40);
            var byTile = (IDictionary)store.GetField("_byTile", S).GetValue(null);
            Type wpT = T("WorkerProgressDto");
            foreach (object s in byTile.Values)
            {
                s.GetType().GetProperty("LastRewardUtcTicks").SetValue(s, 0L);
                s.GetType().GetProperty("BaseCycleTimeMs").SetValue(s, 60000.0);
                var progress = (IDictionary)s.GetType().GetProperty("WorkerProgress").GetValue(s);
                int load = 1;
                foreach (string w in (IEnumerable)s.GetType().GetProperty("Workers").GetValue(s))
                {
                    object wp = Activator.CreateInstance(wpT);
                    wpT.GetProperty("PawnLoadId").SetValue(wp, load++);
                    progress[w] = wp;
                }
            }
            long before = Saves("Sites.json");
            var sw = Stopwatch.StartNew();
            int payees = ((IEnumerable)cycle.Invoke(null, null)).Cast<object>().Count();
            sw.Stop();
            Console.WriteLine($"site cycle, {sites} sites due: {payees} payee(s), Sites.json saved {Saves("Sites.json") - before}x, {sw.Elapsed.TotalMilliseconds:0} ms");
            yield return new Row { Name = $"sites: one cycle, all {sites} due", N = sites, Median = sw.Elapsed.TotalMilliseconds, P95 = sw.Elapsed.TotalMilliseconds, PerOp = sw.Elapsed.TotalMilliseconds * 1000.0 / sites };
        }
        lock (store.GetField("_lock", S).GetValue(null)) ((IDictionary)store.GetField("_byTile", S).GetValue(null)).Clear();
    }

    // The colonist file the playerstats job rewrites every 30 s while anyone reports: every player's card, roster and fallen.
    static IEnumerable<Row> ColonistSaveScales()
    {
        Type store = T("PlayerStatsStore"), profT = T("ColonistProfile"), skillT = T("ColonistSkill"), capT = T("ColonistCapacity"),
             rosterT = T("RosterState"), colT = T("ColonistEntry"), fallenT = T("FallenRecord");
        if (store == null || profT == null || skillT == null || capT == null) yield break;
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var colonists = (IDictionary)store.GetField("_colonists", S).GetValue(null);
        var rosters = (IDictionary)store.GetField("_rosters", S).GetValue(null);
        var fallen = (IList)store.GetField("_fallen", S).GetValue(null);
        object gate = store.GetField("_lock", S).GetValue(null);
        Func<bool> save = Bind<Func<bool>>(store.GetMethod("SaveColonistsToDisk", S));
        if (save == null) yield break;
        void Set(object o, string n, object v) => o.GetType().GetProperty(n).SetValue(o, v);
        foreach (int players in new[] { 100, 400, 1000 })
        {
            lock (gate)
            {
                colonists.Clear(); rosters.Clear(); fallen.Clear();
                for (int p = 0; p < players; p++)
                {
                    string u = "player_" + p;
                    object c = Activator.CreateInstance(profT);
                    Set(c, "Name", "Colonist " + p); Set(c, "Title", "Miner"); Set(c, "GenderAge", "Male, 34"); Set(c, "Descriptor", "Steady");
                    Set(c, "Childhood", "Vatgrown soldier"); Set(c, "Adulthood", "Mechanoid hunter"); Set(c, "HealthPct", 90); Set(c, "Weapon", "Charge rifle");
                    var skills = (IList)profT.GetProperty("Skills").GetValue(c);
                    foreach (string sk in new[] { "Shooting", "Melee", "Construction", "Mining", "Cooking", "Plants", "Animals", "Crafting", "Artistic", "Medical", "Social", "Intellectual" })
                    { object s = Activator.CreateInstance(skillT); Set(s, "Name", sk); Set(s, "Level", p % 20); Set(s, "Passion", p % 3); skills.Add(s); }
                    var caps = (IList)profT.GetProperty("Capacities").GetValue(c);
                    foreach (string cp in new[] { "Consciousness", "Moving", "Manipulation", "Sight", "Hearing", "Talking", "Breathing", "BloodFiltration" })
                    { object s = Activator.CreateInstance(capT); Set(s, "Name", cp); Set(s, "Pct", 100); caps.Add(s); }
                    var traits = (IList)profT.GetProperty("Traits").GetValue(c);
                    foreach (string t in new[] { "Tough", "Industrious", "Iron-willed" }) traits.Add(t);
                    var combat = (IList)profT.GetProperty("RecentCombat").GetValue(c);
                    for (int k = 0; k < 5; k++) combat.Add($"Shot a raider ({k})");
                    colonists[u] = c;
                    object r = Activator.CreateInstance(rosterT);
                    var cols = (IList)rosterT.GetProperty("Colonists").GetValue(r);
                    for (int k = 0; k < 10; k++) { object e = Activator.CreateInstance(colT); Set(e, "Id", $"Pawn{p}_{k}"); Set(e, "Name", $"Col {k}"); Set(e, "Title", "Miner"); Set(e, "Kills", k); cols.Add(e); }
                    rosters[u] = r;
                    for (int f = 0; f < 25; f++)
                    {
                        object rec = Activator.CreateInstance(fallenT); object e = Activator.CreateInstance(colT);
                        Set(e, "Id", $"Dead{p}_{f}"); Set(e, "Name", $"Gone {f}"); Set(rec, "Username", u); Set(rec, "SaveId", "s1"); Set(rec, "Colonist", e);
                        fallen.Add(rec);
                    }
                }
            }
            yield return Measure($"stats: one Colonists.json save, {players} players", players, 1, () => save(), samples: 7, warmup: 1);
        }
        lock (gate) { colonists.Clear(); rosters.Clear(); fallen.Clear(); }
    }

    // One notice queued, and one acknowledged, with everyone else's queue already on file.
    static IEnumerable<Row> NoticeScales()
    {
        Type store = T("NotificationStore"), dtoT = T("NotificationDto");
        if (store == null || dtoT == null) yield break;
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var byUser = (IDictionary)store.GetField("_byUser", S).GetValue(null);
        object gate = store.GetField("_lock", S).GetValue(null);
        var enqueue = Bind<Action<string, string, string, string>>(store.GetMethod("Enqueue", S));
        var peek = store.GetMethod("PeekForUser", S);
        var ack = store.GetMethod("AckDelivered", S);
        Func<bool> save = Bind<Func<bool>>(store.GetMethod("SaveToDisk", S));
        if (enqueue == null || peek == null || ack == null || save == null) yield break;
        Type listT = typeof(List<>).MakeGenericType(dtoT);
        foreach ((int users, int each) in new[] { (100, 10), (1000, 10), (1000, 40) })
        {
            lock (gate)
            {
                byUser.Clear();
                for (int u = 0; u < users; u++)
                {
                    var list = (IList)Activator.CreateInstance(listT);
                    for (int k = 0; k < each; k++)
                    {
                        object n = Activator.CreateInstance(dtoT);
                        dtoT.GetProperty("Id").SetValue(n, Guid.NewGuid().ToString("N"));
                        dtoT.GetProperty("Title").SetValue(n, "Marketplace sale");
                        dtoT.GetProperty("Body").SetValue(n, "One of your marketplace listings sold - the silver is in your treasury.");
                        dtoT.GetProperty("UtcTicks").SetValue(n, DateTime.UtcNow.Ticks);
                        list.Add(n);
                    }
                    byUser["player_" + u] = list;
                }
            }
            yield return Measure($"notice: save the file, {users} users x {each}", users * each, 1, () => save(), samples: 7, warmup: 1);
            MethodInfo ofList = T("KmhDeepCopy")?.GetMethod("OfList", S)?.MakeGenericMethod(dtoT);
            if (ofList != null)
                yield return Measure($"notice: deep copy only, {users} users x {each}", users * each, 1, () =>
                {
                    lock (gate) foreach (DictionaryEntry kv in byUser) ofList.Invoke(null, new[] { kv.Value });
                }, samples: 7, warmup: 1);
            yield return Measure($"notice: queue one, {users} users x {each}", users * each, 1,
                () => enqueue("player_0", "positive", "Marketplace sale", "One of your marketplace listings sold."), samples: 7, warmup: 1);
            yield return Measure($"notice: queue one and ack it, {users} users x {each}", users * each, 1, () =>
            {
                enqueue("player_1", "positive", "Marketplace sale", "One of your marketplace listings sold.");
                var held = (IList)peek.Invoke(null, new object[] { "player_1" });
                object last = held[held.Count - 1];
                ack.Invoke(null, new object[] { "player_1", new List<string> { (string)dtoT.GetProperty("Id").GetValue(last) } });
            }, samples: 7, warmup: 1);
            // A sweep that expires ten listings for ten offline sellers: each notice written alone, then the ten gathered.
            Type notify = T("KmhNotify");
            MethodInfo toUser = notify?.GetMethod("ToUser", S), gather = notify?.GetMethod("GatherOnThisThread", S);
            if (toUser == null) continue;
            void Ten() { for (int k = 0; k < 10; k++) toUser.Invoke(null, new object[] { "player_" + (2 + k), "neutral", "Listing expired", "Your marketplace listing expired." }); }
            yield return Measure($"notice: a sweep raising 10, one write each, {users} users x {each}", users * each, 1, Ten, samples: 5, warmup: 1);
            if (gather != null)
                yield return Measure($"notice: a sweep raising 10, gathered, {users} users x {each}", users * each, 1,
                    () => { using ((IDisposable)gather.Invoke(null, null)) Ten(); }, samples: 5, warmup: 1);
        }
        lock (gate) byUser.Clear();
        save();
    }

    // The treasury snapshot each value push builds, under the treasury's one lock.
    static IEnumerable<Row> TreasurySnapshotScales()
    {
        Type ts = T("TreasuryStore"), payT = T("KmhThingPayload"), txT = T("TreasuryTransaction");
        if (ts == null || payT == null || txT == null) yield break;
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        MethodInfo depSilver = ts.GetMethod("DepositSilver", S);
        var snap = Bind<Func<string, object>>(ts.GetMethod("GetSnapshotFor", S));
        object vaults = ts.GetField("_vaults", S).GetValue(null);
        object gate = ts.GetField("_lock", S).GetValue(null);
        MethodInfo peek = vaults.GetType().GetMethod("Peek", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (depSilver == null || snap == null || peek == null) yield break;
        foreach ((int kinds, int payloads) in new[] { (40, 10), (300, 200) })
        {
            string user = $"bench_vault_{kinds}";
            if (!(bool)depSilver.Invoke(null, new object[] { user, 1000, "bench" })) { Console.WriteLine("note: vault seed refused"); yield break; }
            string key = (string)ts.GetMethod("PersonalKeyFor", S).Invoke(null, new object[] { user });
            lock (gate)
            {
                object v = peek.Invoke(vaults, new object[] { key });
                var items = (IDictionary)v.GetType().GetProperty("Items").GetValue(v);
                for (int i = 0; i < kinds; i++) items["Def_" + i] = 10 + i;
                var recent = (IList)v.GetType().GetProperty("RecentTransactions").GetValue(v);
                for (int i = 0; i < 100; i++)
                {
                    object t = Activator.CreateInstance(txT);
                    txT.GetProperty("Kind").SetValue(t, "deposit"); txT.GetProperty("Amount").SetValue(t, i); txT.GetProperty("Note").SetValue(t, "bench note " + i);
                    recent.Add(t);
                }
                var pl = (IList)v.GetType().GetProperty("ItemPayloads").GetValue(v);
                for (int i = 0; i < payloads; i++)
                {
                    object p = Activator.CreateInstance(payT);
                    payT.GetProperty("DefName").SetValue(p, "Gun_" + (i % 50)); payT.GetProperty("Quality").SetValue(p, i % 7);
                    payT.GetProperty("HitPoints").SetValue(p, 100 - i % 30); payT.GetProperty("ScribeXml").SetValue(p, new string('x', 2000));
                    payT.GetProperty("Fingerprint").SetValue(p, "fp" + i);
                    pl.Add(p);
                }
            }
            yield return Measure($"treasury: one snapshot, {kinds} kinds + {payloads} gear", kinds, 1, () => snap(user), samples: 9, warmup: 3);
        }
    }

    // One hunt tally reported to a global quest: the world file save and the snapshot broadcast it triggers.
    static IEnumerable<Row> WorldContributeScales()
    {
        Type store = T("WorldStore"), engine = T("WorldEngine");
        if (store == null || engine == null) yield break;
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        MethodInfo create = store.GetMethod("CreateQuest", S);
        var apply = Bind<Action<string, long, int>>(engine.GetMethod("ApplyContribution", S));
        if (create == null || apply == null) yield break;
        object[] Args(string title) => new object[] { "cooperative", "hunt", "Megasloth", title, "Hunt them down", 1_000_000, 0L, 600, 0L, null, null, -1, null };
        long id = 0;
        for (int q = 0; q < 5; q++) id = (long)create.ReturnType.GetProperty("Id").GetValue(create.Invoke(null, Args("Bench hunt " + q)));
        for (int p = 0; p < 40; p++) apply("player_" + p, id, 1);
        int tally = 1;
        yield return Measure("world: one hunt tally, 5 quests x 40 players", 40, 1, () => apply("player_0", id, ++tally), samples: 9, warmup: 2);
    }

    // A confirmed guild donation's bookkeeping: audit row, contribution record, member summary.
    static IEnumerable<Row> DonationScales()
    {
        Type gs = T("GuildStore");
        if (gs == null) yield break;
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        MethodInfo create = gs.GetMethod("CreateGuildAndJoinAsAdmin", S), fin = gs.GetMethod("FinalizeDonation", S), inc = gs.GetMethod("IncarnationOf", S);
        if (create == null || fin == null || inc == null) yield break;
        object[] args = { "bench_donor", "Bench Guild", null, -1 };
        if (!(bool)create.Invoke(null, args)) { Console.WriteLine($"note: guild seed refused ({args[2]})"); yield break; }
        string identity = (string)inc.Invoke(null, new object[] { "Bench Guild" });
        yield return Measure("guild: one donation's bookkeeping", 1, 1, () => fin.Invoke(null, new object[] { "bench_donor", "Bench Guild", 10, identity }), samples: 9, warmup: 2);
    }

    // What one marketplace window's 12 s refresh costs the server: the snapshot build, then the deflated frame.
    static IEnumerable<Row> MarketRequestScales()
    {
        Type ms = T("MarketplaceStore"), listingT = T("MarketplaceListing"), api = T("KmhApiServer"), env = T("KmhEnvelope");
        if (ms == null || listingT == null || api == null || env == null) yield break;
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var byId = (IDictionary)ms.GetField("_byId", S).GetValue(null);
        object gate = ms.GetField("_lock", S).GetValue(null);
        MethodInfo build = ms.GetMethod("BuildSnapshot", S, null, new[] { typeof(string) }, null);
        MethodInfo encode = api.GetMethods(BindingFlags.Public | BindingFlags.Static).FirstOrDefault(m => m.Name == "Encode" && m.GetParameters().Length == 2);
        ConstructorInfo ctor = env.GetConstructors().FirstOrDefault(c => c.GetParameters().Length >= 2 && c.GetParameters()[0].ParameterType == typeof(string));
        if (build == null || encode == null || ctor == null) yield break;
        string[] defs = { "Steel", "ComponentIndustrial", "MealSimple", "Plasteel", "Gold", "MedicineIndustrial", "Cloth", "WoodLog" };
        long now = DateTime.UtcNow.Ticks;
        foreach (int n in new[] { 300, 1000, 3000 })
        {
            lock (gate)
            {
                byId.Clear();
                for (int i = 1; i <= n; i++)
                {
                    object l = Activator.CreateInstance(listingT);
                    void Set(string p, object v) => listingT.GetProperty(p).SetValue(l, v);
                    Set("Id", (long)i); Set("SellerUsername", "seller_" + (i % 200)); Set("SellerTreasuryKey", "seller_" + (i % 200));
                    Set("ItemDefName", defs[i % defs.Length]); Set("RemainingQty", 10 + i % 90); Set("OriginalQty", 100);
                    Set("UnitPriceSilver", 5 + i % 40); Set("UnitPriceMilli", (5 + i % 40) * 1000);
                    Set("ListedUtcTicks", now - i * TimeSpan.TicksPerMinute); Set("ExpiresUtcTicks", now + TimeSpan.TicksPerDay);
                    byId[(long)i] = l;
                }
            }
            ms.GetMethod("NoteChanged", S)?.Invoke(null, null);
            object[] viewer = { "bench_viewer" };
            object Frame()
            {
                object snap = build.Invoke(null, viewer);
                object e = ctor.GetParameters().Length == 2 ? ctor.Invoke(new[] { "kmh.marketplace.snapshot", snap }) : ctor.Invoke(new[] { "kmh.marketplace.snapshot", snap, -1 });
                return encode.Invoke(null, new[] { e, (object)true });
            }
            yield return Measure($"marketplace: one snapshot build, {n} listings", n, 1, () => build.Invoke(null, viewer), samples: 9, warmup: 3);
            yield return Measure($"marketplace: one refresh answered (build + deflated frame), {n} listings", n, 1, () => Frame(), samples: 9, warmup: 3);
            yield return Allocated($"marketplace: one refresh answered, {n} listings", n, 1, () => Frame());
            MethodInfo kept = T("MarketplaceHandler")?.GetMethod("KeptReply", S);
            if (kept != null)
            {
                object[] ask = { "bench_viewer", DateTime.UtcNow.Ticks };
                yield return Measure($"marketplace: one refresh answered from the kept frame, {n} listings", n, 1, () => kept.Invoke(null, ask), samples: 9, warmup: 3);
                yield return Allocated($"marketplace: one refresh answered from the kept frame, {n} listings", n, 1, () => kept.Invoke(null, ask));
            }
        }
        lock (gate) byId.Clear();
    }

    // The reputation list every client is sent: per-row ban lookups (the old rule) against one name set per list.
    static IEnumerable<Row> ReputationScales()
    {
        Type rs = T("ReputationStore"), entryT = rs?.GetNestedType("Entry", BindingFlags.NonPublic), bans = T("BanStore"), banT = T("BanEntry"),
             fileT = T("BanFile"), engine = T("LeaderboardEngine"), guard = T("KmhEconomyGuard"), handler = T("ReputationHandler"),
             api = T("KmhApiServer"), env = T("KmhEnvelope");
        if (rs == null || entryT == null || bans == null || banT == null || fileT == null || engine == null || guard == null || handler == null) yield break;
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var entries = (IDictionary)rs.GetField("_entries", S).GetValue(null);
        MethodInfo buildSnap = rs.GetMethod("BuildSnapshot", S), forClients = engine.GetMethods(S).First(m => m.Name == "ForClients" && m.GetParameters()[0].ParameterType.Name == "ReputationSnapshot");
        MethodInfo bannedNow = engine.GetMethod("BannedNow", S), find = bans.GetMethod("Find", S), frozen = guard.GetMethod("IsFrozen", S);
        MethodInfo broadcast = handler.GetMethod("BroadcastSnapshot", S), forget = handler.GetMethod("ForgetHeldForTest", S);
        MethodInfo encode = api?.GetMethods(BindingFlags.Public | BindingFlags.Static).FirstOrDefault(m => m.Name == "Encode" && m.GetParameters().Length == 2);
        ConstructorInfo ctor = env?.GetConstructors().FirstOrDefault(c => c.GetParameters().Length >= 2 && c.GetParameters()[0].ParameterType == typeof(string));
        FieldInfo banFile = bans.GetField("_file", S);
        foreach (int players in new[] { 100, 1000 })
            foreach (int banned in new[] { 0, 50, 500 })
            {
                entries.Clear();
                for (int i = 0; i < players; i++)
                {
                    object e = Activator.CreateInstance(entryT);
                    entryT.GetProperty("Username").SetValue(e, "player_" + i); entryT.GetProperty("Score").SetValue(e, i % 40);
                    entries["player_" + i] = e;
                }
                object file = Activator.CreateInstance(fileT);
                var list = (IList)fileT.GetProperty("Bans").GetValue(file);
                for (int i = 0; i < banned; i++)
                {
                    object b = Activator.CreateInstance(banT);
                    banT.GetProperty("Username").SetValue(b, "cheater_" + i); banT.GetProperty("Ip").SetValue(b, "10.0.0." + (i % 250));
                    list.Add(b);
                }
                banFile.SetValue(null, file);
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                Func<string, bool> perRow = n => !string.IsNullOrEmpty(n) && (find.Invoke(null, new object[] { n, "", "", now }) != null || (bool)frozen.Invoke(null, new object[] { n }));
                yield return Measure($"reputation: client list, {players} players, {banned} bans, per-row lookups", players, 1,
                    () => forClients.Invoke(null, new[] { buildSnap.Invoke(null, null), perRow }), samples: 9, warmup: 2);
                yield return Measure($"reputation: client list, {players} players, {banned} bans, one name set", players, 1,
                    () => forClients.Invoke(null, new[] { buildSnap.Invoke(null, null), bannedNow.Invoke(null, null) }), samples: 9, warmup: 2);
                if (banned != 0) continue;
                if (encode != null && ctor != null)
                    yield return Measure($"reputation: encode one broadcast frame, {players} players", players, 1, () =>
                    {
                        object snap = forClients.Invoke(null, new[] { buildSnap.Invoke(null, null), bannedNow.Invoke(null, null) });
                        object e = ctor.GetParameters().Length == 2 ? ctor.Invoke(new[] { "kmh.reputation.snapshot", snap }) : ctor.Invoke(new[] { "kmh.reputation.snapshot", snap, -1 });
                        encode.Invoke(null, new[] { e, (object)true });
                    }, samples: 9, warmup: 2);
                if (forget != null)
                {
                    forget.Invoke(null, null);
                    broadcast.Invoke(null, null);
                    yield return Measure($"reputation: a broadcast every client already holds, {players} players", players, 1, () => broadcast.Invoke(null, null), samples: 9, warmup: 2);
                }
            }
        entries.Clear();
        banFile.SetValue(null, null);
    }

    // Frames one login's hello acks send, through the real handler: three acks (full hello, API link, a Comms reload).
    static readonly List<(string Kind, object Data)> _sentFrames = new List<(string, object)>();
    static void Capture<TClient>(TClient c, string kind, object data) { lock (_sentFrames) _sentFrames.Add((kind, data)); }

    static IEnumerable<Row> JoinPushScales()
    {
        Type hs = T("KmhHandshakeHandler"), router = T("KmhRouter"), envT = T("KmhEnvelope"), api = T("KmhApiServer"), proto = T("KmhProtocol"),
             rs = T("ReputationStore"), entryT = rs?.GetNestedType("Entry", BindingFlags.NonPublic), links = T("LinkedAccountsStore"),
             mp = T("ModProfile"), snapT = T("ModProfileSnapshot"), enf = T("EnforcementConfig"), store = T("WorldStore"), engine = T("WorldEngine");
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        Type clientT = hs?.GetMethod("HelloAckForTest", S)?.GetParameters()[0].ParameterType;
        Type userT = AppDomain.CurrentDomain.GetAssemblies().Select(x => { try { return x.GetTypes().FirstOrDefault(t => t.Name == "UserFile"); } catch { return null; } }).FirstOrDefault(x => x != null);
        var missing = new[] { ("handshake", hs), ("router", router), ("envelope", envT), ("api", api), ("client", clientT), ("user", userT), ("reputation", rs), ("links", links), ("modprofile", mp), ("snapshot", snapT) }
            .Where(x => x.Item2 == null).Select(x => x.Item1).ToList();
        if (missing.Count > 0) { Console.WriteLine("note: join bench skipped, missing " + string.Join(", ", missing)); yield break; }
        MethodInfo ack = hs.GetMethod("HelloAckForTest", S), parse = envT.GetMethod("ParseForTest", S);
        MethodInfo encode = api.GetMethods(BindingFlags.Public | BindingFlags.Static).FirstOrDefault(m => m.Name == "Encode" && m.GetParameters().Length == 2);
        ConstructorInfo envCtor = envT.GetConstructors().FirstOrDefault(c => c.GetParameters().Length >= 2 && c.GetParameters()[0].ParameterType == typeof(string));
        FieldInfo outbound = router.GetField("OutboundForTest", S);
        if (ack == null || parse == null || encode == null || envCtor == null || outbound == null)
        { Console.WriteLine($"note: join bench skipped, ack={ack != null} parse={parse != null} encode={encode != null} ctor={envCtor != null} hook={outbound != null}"); yield break; }
        int version = (int)proto.GetField("CurrentVersion", S).GetValue(null);
        string rimworld = (string)T("GlobalStatusProbe")?.GetMethod("RimWorldVersion", S)?.Invoke(null, null);
        object enfCfg = enf?.GetProperty("Current", S)?.GetValue(null);
        enfCfg?.GetType().GetProperty("Enabled")?.SetValue(enfCfg, false);
        var joinKinds = new HashSet<string> { "kmh.linked.snapshot", "kmh.reputation.snapshot", "kmh.enforcement.snapshot", "kmh.world.snapshot", "kmh.auction.snapshot", "kmh.want.snapshot" };
        foreach (FieldInfo f in T("KmhProtocol")?.GetNestedType("Kind")?.GetFields(S) ?? Array.Empty<FieldInfo>())
            if (f.Name is "LinkedAccountsSnapshot" or "ReputationSnapshot" or "EnforcementSnapshot" or "WorldSnapshot" or "AuctionSnapshot" or "WantSnapshot")
                joinKinds.Add((string)f.GetValue(null));
        var entries = (IDictionary)rs.GetField("_entries", S).GetValue(null);
        var linkMap = (IDictionary)links.GetField("_links", S).GetValue(null);
        object order = Activator.CreateInstance(snapT);
        var names = (IList)snapT.GetField("Order").GetValue(order);
        for (int i = 0; i < 268; i++) names.Add("author" + (i % 40) + ".somemod" + i);
        snapT.GetField("OrderHash").SetValue(order, "bench");
        mp.GetMethod("ApplyForTest", S).Invoke(null, new[] { order, (object)1L });
        outbound.SetValue(null, Delegate.CreateDelegate(outbound.FieldType, typeof(B).GetMethod(nameof(Capture), BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(clientT)));
        FieldInfo verified = clientT.GetField("<IsVerified>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo setData = clientT.GetMethods().First(m => m.Name == "GetData" && m.GetParameters().Length == 1).MakeGenericMethod(userT);
        try
        {
            foreach (int players in new[] { 50, 500 })
            {
                entries.Clear(); linkMap.Clear();
                for (int i = 0; i < players; i++)
                {
                    object e = Activator.CreateInstance(entryT);
                    entryT.GetProperty("Username").SetValue(e, "player_" + i); entryT.GetProperty("Score").SetValue(e, i % 40);
                    entries["player_" + i] = e;
                    if (i % 2 == 0) linkMap["player_" + i] = "discord_user_" + i;
                }
                if (store != null && engine != null)
                {
                    MethodInfo create = store.GetMethod("CreateQuest", S), apply = engine.GetMethod("ApplyContribution", S);
                    object[] Args(string title) => new object[] { "cooperative", "hunt", "Megasloth", title, "Hunt them down", 1_000_000, 0L, 600, 0L, null, null, -1, null };
                    for (int q = 0; q < 3; q++)
                    {
                        long id = (long)create.ReturnType.GetProperty("Id").GetValue(create.Invoke(null, Args($"Bench join {players}-{q}")));
                        for (int p = 0; p < Math.Min(players, 60); p++) apply.Invoke(null, new object[] { "player_" + p, id, 1 });
                    }
                }
                foreach ((string label, string[] caps) in new[] { ("before: no client capability", new string[0]), ("self_hydrates", new[] { "self_hydrates" }) })
                {
                    object client = Activator.CreateInstance(clientT, new object[] { null, null, false });
                    verified.SetValue(client, true);
                    object user = Activator.CreateInstance(userT); userT.GetProperty("Username")?.SetValue(user, "bench_joiner"); userT.GetField("Username")?.SetValue(user, "bench_joiner");
                    setData.Invoke(client, new[] { user });
                    object env = parse.Invoke(null, new object[] { new Dictionary<string, object> { ["v"] = version, ["rimworld"] = rimworld, ["client_build"] = "1.4.0", ["client_capabilities"] = caps } });
                    envT.GetProperty("Kind")?.SetValue(env, (string)T("KmhProtocol").GetNestedType("Kind").GetField("HelloAck").GetValue(null));
                    lock (_sentFrames) _sentFrames.Clear();
                    for (int a = 0; a < 3; a++) ack.Invoke(null, new[] { client, env });
                    long raw = 0, deflated = 0; int frames = 0;
                    foreach ((string kind, object data) in _sentFrames.ToArray())
                    {
                        if (!joinKinds.Contains(kind)) continue;
                        object e = envCtor.GetParameters().Length == 2 ? envCtor.Invoke(new[] { kind, data }) : envCtor.Invoke(new[] { kind, data, -1 });
                        raw += BodyBytes(encode.Invoke(null, new[] { e, (object)false }));
                        deflated += BodyBytes(encode.Invoke(null, new[] { e, (object)true }));
                        frames++;
                    }
                    Console.WriteLine($"join push, {players} players, 3 acks, {label}: {frames} snapshot frame(s), {raw / 1024.0:0.0} KB raw, {deflated / 1024.0:0.0} KB deflated");
                    yield return Measure($"join: three hello acks, {players} players, {label}", players, 1, () => { lock (_sentFrames) _sentFrames.Clear(); object c2 = Activator.CreateInstance(clientT, new object[] { null, null, false }); verified.SetValue(c2, true); setData.Invoke(c2, new[] { user }); for (int a = 0; a < 3; a++) ack.Invoke(null, new[] { c2, env }); }, samples: 7, warmup: 2);
                }
            }
        }
        finally { outbound.SetValue(null, null); entries.Clear(); linkMap.Clear(); }
    }

    // The fingerprint a client computes before each catalog push (same algorithm both sides), at Fantasy's sizes.
    static IEnumerable<Row> CatalogFingerprintScales()
    {
        MethodInfo fp = T("ItemLabelCache")?.GetMethod("FingerprintOf", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        if (fp == null) yield break;
        foreach (int n in new[] { 640, 5_000, 20_000 })
        {
            var entries = new Dictionary<string, string>();
            var flagged = new List<string>();
            for (int i = 0; i < n; i++)
            {
                string key = "ModDef_" + (i * 7919 % 100_003) + "_" + i;
                entries[key] = i % 3 == 0 ? (100 + i % 900).ToString() : "a medieval thing number " + i;
                if (i % 15 == 0) flagged.Add(key);
            }
            object[] args = { entries, flagged };
            yield return Measure($"catalog: fingerprint, {n} entries", n, 1, () => fp.Invoke(null, args), samples: 9, warmup: 2);
        }
    }

    static readonly List<(string Kind, string Hash, bool Same)> _replies = new List<(string, string, bool)>();
    static void Replied<TClient, TEnv>(TClient c, TEnv e, bool same)
    {
        lock (_replies) _replies.Add(((string)typeof(TEnv).GetProperty("Kind").GetValue(e), (string)typeof(TEnv).GetProperty("Hash").GetValue(e), same));
    }

    // Every refresh request through the real router and handlers, twice: which boards can answer "unchanged" at all.
    static IEnumerable<Row> RefreshCoverage()
    {
        Type router = T("KmhRouter"), envT = T("KmhEnvelope"), hs = T("KmhHandshakeHandler"), proto = T("KmhProtocol")?.GetNestedType("Kind");
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        Type clientT = hs?.GetMethod("MarkCompatible", S)?.GetParameters()[0].ParameterType;
        Type userT = AppDomain.CurrentDomain.GetAssemblies().Select(x => { try { return x.GetTypes().FirstOrDefault(t => t.Name == "UserFile"); } catch { return null; } }).FirstOrDefault(x => x != null);
        if (router == null || envT == null || clientT == null || userT == null || proto == null) { Console.WriteLine("note: coverage skipped"); yield break; }
        var wanted = new HashSet<string> { "AuctionHandler", "ChatHandler", "ChatRosterHandler", "EnforcementHandler", "FederationHandler", "ConnectedGuildHandler",
            "ConnectedTreasuryHandler", "GuildHandler", "LeaderboardHandler", "LinkedAccountsHandler", "MailHandler", "MarketplaceHandler", "PlayerStatsHandler",
            "QuestHandler", "ReputationHandler", "RoadworksHandler", "SeasonHandler", "SiteHandler", "TreasuryHandler", "WantHandler", "WorldHandler" };
        foreach (Type h in Types().Where(t => wanted.Contains(t.Name) && t.GetMethod("Register", S, null, Type.EmptyTypes, null) != null))
            try { h.GetMethod("Register", S, null, Type.EmptyTypes, null).Invoke(null, null); } catch { }
        object enfCfg = T("EnforcementConfig")?.GetProperty("Current", S)?.GetValue(null);
        enfCfg?.GetType().GetProperty("Enabled")?.SetValue(enfCfg, false);
        FieldInfo outbound = router.GetField("OutboundForTest", S), replyHook = router.GetField("ReplyForTest", S);
        // A build before the refresh replies has no reply hook to measure through.
        if (outbound == null || replyHook == null) { Console.WriteLine("note: coverage skipped (no reply hook in this build)"); yield break; }
        outbound.SetValue(null, Delegate.CreateDelegate(outbound.FieldType, typeof(B).GetMethod(nameof(Capture), BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(clientT)));
        replyHook.SetValue(null, Delegate.CreateDelegate(replyHook.FieldType, typeof(B).GetMethod(nameof(Replied), BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(clientT, envT)));
        MethodInfo handle = router.GetMethods(S).First(m => m.Name == "HandleInbound" && m.GetParameters().Length == 2 && m.GetParameters()[1].ParameterType == envT);
        MethodInfo parse = envT.GetMethod("TryParse", S);
        var kinds = proto.GetFields(S).Where(f => f.IsLiteral).ToDictionary(f => f.Name, f => (string)f.GetRawConstantValue());
        var requests = kinds.Values.Where(v => v.EndsWith(".request")).OrderBy(v => v).ToList();
        string ReplyKindOf(string request)
        {
            string stem = request.Substring(0, request.Length - ".request".Length);
            if (kinds.ContainsValue(stem)) return stem;
            return kinds.ContainsValue(stem + ".snapshot") ? stem + ".snapshot" : null;
        }
        int seq = 0;
        try
        {
            foreach (string request in requests)
            {
                string reply = ReplyKindOf(request);
                if (reply == null) { Console.WriteLine($"coverage {request}: no reply kind - names nothing"); continue; }
                object client = Activator.CreateInstance(clientT, new object[] { null, null, false });
                object user = Activator.CreateInstance(userT); userT.GetProperty("Username")?.SetValue(user, "bench_cov_" + (seq++)); userT.GetField("Username")?.SetValue(user, "bench_cov_" + seq);
                clientT.GetMethods().First(m => m.Name == "GetData" && m.GetParameters().Length == 1).MakeGenericMethod(userT).Invoke(client, new[] { user });
                hs.GetMethod("MarkCompatible", S).Invoke(null, new[] { client });
                (string kind, string hash, long bytes) Ask(string have)
                {
                    lock (_sentFrames) _sentFrames.Clear();
                    lock (_replies) _replies.Clear();
                    string json = "{\"kind\":\"" + request + "\",\"v\":3,\"have\":{\"" + reply + "\":\"" + have + "\"},\"data\":{}}";
                    handle.Invoke(null, new[] { client, parse.Invoke(null, new object[] { json }) });
                    (string Kind, object Data) sent = _sentFrames.FirstOrDefault(f => f.Kind == reply || f.Kind == "kmh.unchanged");
                    string hash = _replies.FirstOrDefault(r => r.Kind == reply).Hash;
                    long size = sent.Data == null ? 0 : ((string)envT.GetProperty("DataJsonForTest", BindingFlags.Instance | BindingFlags.NonPublic)
                                    .GetValue(envT.GetMethod("Hashed", S).Invoke(null, new[] { sent.Kind, sent.Data }))).Length;
                    return (sent.Kind, hash, size);
                }
                var first = Ask("");
                (string kind, string hash, long bytes) second = first.hash == null ? (null, null, 0L) : Ask(first.hash);
                string verdict = first.kind == null ? "no reply in the handler (async or nothing to send)"
                               : first.hash == null ? "replied outside the request's thread - always full"
                               : second.kind == "kmh.unchanged" ? "answers unchanged" : "content moved between two builds - always full";
                Console.WriteLine($"coverage {request} -> {reply}: {verdict}; first {first.kind ?? "none"} {first.bytes:N0} chars, second {second.kind ?? "none"}");
            }
        }
        finally { outbound.SetValue(null, null); replyHook.SetValue(null, null); }
        yield break;
    }

    // An open board window re-asks every 12 s: a full reply against "unchanged" when the client already holds that copy.
    static IEnumerable<Row> RefreshReplyScales()
    {
        Type envT = T("KmhEnvelope"), api = T("KmhApiServer"), router = T("KmhRouter");
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        MethodInfo hashed = envT?.GetMethod("Hashed", S), payload = router?.GetMethod("UnchangedPayload", S);
        MethodInfo hashOf = envT?.GetMethods(S).FirstOrDefault(m => m.Name == "HashOf" && m.GetParameters().Length == 2);
        MethodInfo encode = api?.GetMethods(BindingFlags.Public | BindingFlags.Static).FirstOrDefault(m => m.Name == "Encode" && m.GetParameters().Length == 2);
        ConstructorInfo ctor = envT?.GetConstructors().FirstOrDefault(c => c.GetParameters().Length >= 2 && c.GetParameters()[0].ParameterType == typeof(string));
        if (hashed == null || payload == null || hashOf == null || encode == null || ctor == null)
        { Console.WriteLine($"note: refresh bench skipped (hashed={hashed != null} payload={payload != null} encode={encode != null})"); yield break; }
        object Env(string kind, object data) => ctor.GetParameters().Length == 2 ? ctor.Invoke(new[] { kind, data }) : ctor.Invoke(new[] { kind, data, -1 });
        PropertyInfo hashP = envT.GetProperty("Hash"), revP = envT.GetProperty("BoardRevision", BindingFlags.Instance | BindingFlags.NonPublic);
        PropertyInfo jsonP = envT.GetProperty("DataJsonForTest", BindingFlags.Instance | BindingFlags.NonPublic);
        long now = DateTime.UtcNow.Ticks;

        IEnumerable<Row> Board(string board, string kind, int n, Func<object> build, int ops)
        {
            object data = build();
            object full = hashed.Invoke(null, new[] { kind, data });
            Dump($"{board}-{n}", kind, data);
            string h = (string)hashP.GetValue(full);
            object again = hashed.Invoke(null, new[] { kind, build() });
            bool stable = h == (string)hashP.GetValue(again);
            object unchanged = Env("kmh.unchanged", payload.Invoke(null, new[] { full }));
            long fullRaw = BodyBytes(encode.Invoke(null, new[] { full, (object)false })), fullDef = BodyBytes(encode.Invoke(null, new[] { full, (object)true }));
            long plainRaw = BodyBytes(encode.Invoke(null, new[] { Env(kind, data), (object)false }));
            long unRaw = BodyBytes(encode.Invoke(null, new[] { unchanged, (object)false })), unDef = BodyBytes(encode.Invoke(null, new[] { unchanged, (object)true }));
            string json = (string)jsonP.GetValue(full);
            Console.WriteLine($"refresh {board} {n}: full {fullRaw:N0} B raw ({plainRaw:N0} B before the hash field) / {fullDef:N0} B deflated; "
                            + $"unchanged {unRaw:N0} B raw / {unDef:N0} B deflated; two builds hash equal: {stable}; revision skipped: {revP.GetValue(full) != null}; data {json.Length:N0} chars");
            yield return Measure($"{board} {n}: build the reply", n, ops, () => { for (int i = 0; i < ops; i++) build(); }, samples: 9, warmup: 2);
            yield return Measure($"{board} {n}: before: frame full reply, deflated", n, ops, () => { for (int i = 0; i < ops; i++) encode.Invoke(null, new[] { Env(kind, data), (object)true }); }, samples: 9, warmup: 2);
            yield return Measure($"{board} {n}: after, changed: hash + frame, deflated", n, ops, () => { for (int i = 0; i < ops; i++) encode.Invoke(null, new[] { hashed.Invoke(null, new[] { kind, data }), (object)true }); }, samples: 9, warmup: 2);
            yield return Measure($"{board} {n}: after, unchanged: hash + 'unchanged' frame", n, ops, () =>
            {
                for (int i = 0; i < ops; i++)
                {
                    object e = hashed.Invoke(null, new[] { kind, data });
                    encode.Invoke(null, new[] { Env("kmh.unchanged", payload.Invoke(null, new[] { e })), (object)true });
                }
            }, samples: 9, warmup: 2);
            yield return Measure($"{board} {n}: chat before: serialize full reply", n, ops, () => { for (int i = 0; i < ops; i++) envT.GetMethod("Serialize").Invoke(Env(kind, data), null); }, samples: 9, warmup: 2);
            object[] hashArgs = { kind, json };
            Row hashRow = Measure($"{board} {n}: SHA-256 of the data alone", n, ops, () => { for (int i = 0; i < ops; i++) hashOf.Invoke(null, hashArgs); }, samples: 9, warmup: 2);
            Console.WriteLine($"  hash throughput {board} {n}: {hashRow.PerOp * 1000.0 / Math.Max(1, json.Length):0.00} ns per char");
            yield return hashRow;
        }

        Type ms = T("MarketplaceStore"), listingT = T("MarketplaceListing");
        if (ms != null && listingT != null)
        {
            var byId = (IDictionary)ms.GetField("_byId", S).GetValue(null);
            object gate = ms.GetField("_lock", S).GetValue(null);
            MethodInfo build = ms.GetMethod("BuildSnapshot", S, null, new[] { typeof(string) }, null);
            string[] defs = { "Steel", "ComponentIndustrial", "MealSimple", "Plasteel", "Gold", "MedicineIndustrial", "Cloth", "WoodLog" };
            foreach (int n in (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BENCH_DUMP")) ? new[] { 100, 1000 } : new[] { 100, 1000, 3000 }))
            {
                lock (gate)
                {
                    byId.Clear();
                    for (int i = 1; i <= n; i++)
                    {
                        object l = Activator.CreateInstance(listingT);
                        void Set(string p, object v) => listingT.GetProperty(p).SetValue(l, v);
                        Set("Id", (long)i); Set("SellerUsername", "seller_" + (i % 200)); Set("SellerTreasuryKey", "seller_" + (i % 200));
                        Set("ItemDefName", defs[i % defs.Length]); Set("RemainingQty", 10 + i % 90); Set("OriginalQty", 100);
                        Set("UnitPriceSilver", 5 + i % 40); Set("UnitPriceMilli", (5 + i % 40) * 1000);
                        Set("ListedUtcTicks", now - i * TimeSpan.TicksPerMinute); Set("ExpiresUtcTicks", now + TimeSpan.TicksPerDay);
                        byId[(long)i] = l;
                    }
                }
                foreach (Row r in Board("marketplace", "kmh.marketplace.snapshot", n, () => build.Invoke(null, new object[] { "bench_viewer" }), n >= 1000 ? 5 : 20)) yield return r;
                MethodInfo kept = T("MarketplaceHandler")?.GetMethod("KeptReply", S), holds = router.GetMethod("Holds", S);
                PropertyInfo keptHash = kept?.ReturnType.GetProperty("HashForTest", BindingFlags.Instance | BindingFlags.NonPublic);
                if (kept != null && holds != null && keptHash != null)
                {
                    ms.GetMethod("NoteChanged", S)?.Invoke(null, null);
                    long at = DateTime.UtcNow.Ticks;
                    object first = kept.Invoke(null, new object[] { "bench_viewer", at });
                    string have = "0123456789abcdef0123456789abcdef " + (string)keptHash.GetValue(first);
                    yield return Measure($"marketplace {n}: unchanged from the kept frame: lookup + hash compare", n, 1000, () =>
                    {
                        for (int i = 0; i < 1000; i++)
                        {
                            object rep = kept.Invoke(null, new object[] { "bench_viewer", at });
                            holds.Invoke(null, new object[] { have, keptHash.GetValue(rep) });
                        }
                    }, samples: 9, warmup: 2);
                    var compare = Bind<Func<string, string, bool>>(holds);
                    string mine = (string)keptHash.GetValue(first);
                    yield return Measure($"marketplace {n}: the hash compare alone (bound, no reflection)", n, 100_000, () => { for (int i = 0; i < 100_000; i++) compare(have, mine); }, samples: 9, warmup: 2);
                }
            }
            lock (gate) byId.Clear();
        }

        foreach ((string storeName, string dtoName, string kind, string board) in new[]
                 { ("AuctionStore", "AuctionDto", "kmh.auction.snapshot", "auctions"), ("WantStore", "WantDto", "kmh.want.snapshot", "wants") })
        {
            Type st = T(storeName), dto = T(dtoName);
            if (st == null || dto == null) continue;
            var byId = (IDictionary)st.GetField("_byId", S).GetValue(null);
            object gate = st.GetField("_lock", S).GetValue(null);
            MethodInfo build = st.GetMethod("BuildSnapshot", S);
            foreach (int n in new[] { 50, 300 })
            {
                lock (gate)
                {
                    byId.Clear();
                    for (int i = 1; i <= n; i++)
                    {
                        object d = Activator.CreateInstance(dto);
                        void Set(string p, object v) { PropertyInfo pi = dto.GetProperty(p); if (pi != null) pi.SetValue(d, v); }
                        Set("Id", (long)i); Set("SellerUsername", "seller_" + (i % 60)); Set("SellerTreasuryKey", "seller_" + (i % 60));
                        Set("BuyerUsername", "buyer_" + (i % 60)); Set("BuyerTreasuryKey", "buyer_" + (i % 60));
                        Set("ItemDefName", "Steel"); Set("Qty", 10 + i % 90); Set("QtyWanted", 100); Set("QtyFilled", i % 50);
                        Set("StartingBid", 100L + i); Set("CurrentBid", 150L + i); Set("HighBidder", "bidder_" + (i % 30)); Set("BidCount", i % 9);
                        Set("UnitPriceSilver", 5 + i % 40); Set("UnitPriceMilli", (long)(5 + i % 40) * 1000); Set("EscrowRemaining", 500L + i);
                        Set("ListedUtcTicks", now - i * TimeSpan.TicksPerMinute); Set("EndsUtcTicks", now + TimeSpan.TicksPerDay);
                        byId[(long)i] = d;
                    }
                }
                foreach (Row r in Board(board, kind, n, () => build.Invoke(null, new object[] { "bench_viewer" }), 20)) yield return r;
            }
            lock (gate) byId.Clear();
        }

        Type ws = T("WorldStore"), engine = T("WorldEngine");
        if (ws != null && engine != null)
        {
            MethodInfo create = ws.GetMethod("CreateQuest", S), build = ws.GetMethod("BuildSnapshot", S), apply = engine.GetMethod("ApplyContribution", S);
            if (create != null && build != null && apply != null)
            {
                object[] Args(string title) => new object[] { "cooperative", "hunt", "Megasloth", title, "Hunt them down", 1_000_000, 0L, 600, 0L, null, null, -1, null };
                foreach (int players in new[] { 40, 200 })
                {
                    for (int q = 0; q < 5; q++)
                    {
                        long id = (long)create.ReturnType.GetProperty("Id").GetValue(create.Invoke(null, Args($"Bench refresh {players}-{q}")));
                        for (int p = 0; p < players; p++) apply.Invoke(null, new object[] { "player_" + p, id, 1 });
                    }
                    foreach (Row r in Board("world", "kmh.world.snapshot", players, () => build.Invoke(null, null), 20)) yield return r;
                }
            }
        }

        Type rs = T("ReputationStore"), entryT = rs?.GetNestedType("Entry", BindingFlags.NonPublic), rh = T("ReputationHandler");
        MethodInfo client = rh?.GetMethod("ClientSnapshot", S);
        if (rs != null && entryT != null && client != null)
        {
            var entries = (IDictionary)rs.GetField("_entries", S).GetValue(null);
            foreach (int players in new[] { 100, 1000 })
            {
                entries.Clear();
                for (int i = 0; i < players; i++)
                {
                    object e = Activator.CreateInstance(entryT);
                    entryT.GetProperty("Username").SetValue(e, "player_" + i); entryT.GetProperty("Score").SetValue(e, i % 40);
                    entries["player_" + i] = e;
                }
                foreach (Row r in Board("reputation", "kmh.reputation.snapshot", players, () => client.Invoke(null, null), 20)) yield return r;
            }
            entries.Clear();
        }
    }

    // BENCH_DUMP=<dir> writes each board's envelope as the client receives it, for timing the client's side in game.
    static void Dump(string name, string kind, object data)
    {
        string dir = Environment.GetEnvironmentVariable("BENCH_DUMP");
        if (string.IsNullOrEmpty(dir)) return;
        Type envT = T("KmhEnvelope");
        object env = envT.GetMethod("Hashed", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new[] { kind, data });
        string text = (string)envT.GetMethod("Serialize").Invoke(env, null);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".json"), text);
        Console.WriteLine($"dumped {name}: {text.Length:N0} chars");
    }

    static long BodyBytes(object framed)
    {
        if (framed == null) return 0;
        Type t = framed.GetType();
        object b = t.GetProperty("BodyBytes", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(framed);
        if (b is int i) return i;
        if (b is long l) return l;
        object arr = t.GetField("Bytes")?.GetValue(framed) ?? t.GetProperty("Bytes")?.GetValue(framed);
        return arr is byte[] bytes ? bytes.Length : 0;
    }

    // What one world snapshot broadcast costs to build and frame: pacing tallies saves this per skipped tally.
    static IEnumerable<Row> WorldBroadcastScales()
    {
        Type store = T("WorldStore"), engine = T("WorldEngine"), api = T("KmhApiServer"), env = T("KmhEnvelope");
        if (store == null || engine == null || api == null || env == null) yield break;
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        MethodInfo create = store.GetMethod("CreateQuest", S), build = store.GetMethod("BuildSnapshot", S);
        MethodInfo apply = engine.GetMethod("ApplyContribution", S);
        MethodInfo encode = api.GetMethods(BindingFlags.Public | BindingFlags.Static).FirstOrDefault(m => m.Name == "Encode" && m.GetParameters().Length == 2);
        ConstructorInfo ctor = env.GetConstructors().FirstOrDefault(c => c.GetParameters().Length >= 2 && c.GetParameters()[0].ParameterType == typeof(string));
        if (create == null || build == null || apply == null || encode == null || ctor == null) yield break;
        object[] Args(string title) => new object[] { "cooperative", "hunt", "Megasloth", title, "Hunt them down", 1_000_000, 0L, 600, 0L, null, null, -1, null };
        foreach (int players in new[] { 40, 200 })
        {
            long id = 0;
            for (int q = 0; q < 5; q++)
            {
                id = (long)create.ReturnType.GetProperty("Id").GetValue(create.Invoke(null, Args($"Bench broadcast {players}-{q}")));
                for (int p = 0; p < players; p++) apply.Invoke(null, new object[] { "player_" + p, id, 1 });
            }
            yield return Measure($"world: build + frame one snapshot, 5 quests x {players} players", players, 1, () =>
            {
                object snap = build.Invoke(null, null);
                object e = ctor.GetParameters().Length == 2 ? ctor.Invoke(new[] { "kmh.world.snapshot", snap }) : ctor.Invoke(new[] { "kmh.world.snapshot", snap, -1 });
                encode.Invoke(null, new[] { e, (object)true });
            }, samples: 9, warmup: 2);
        }
    }

    // One guild donation recorded, with the whole contribution history already on file.
    static IEnumerable<Row> ContributionScales()
    {
        Type ledger = T("KmhGuildContributionLedger"), recT = T("KmhGuildContribution");
        if (ledger == null || recT == null) yield break;
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        object state = ledger.GetField("_state", S).GetValue(null);
        var records = (IList)state.GetType().GetProperty("Records").GetValue(state);
        object gate = ledger.GetField("_lock", S).GetValue(null);
        var record = Bind<Action<string, string, long, string>>(ledger.GetMethod("RecordSilver", S));
        if (record == null) yield break;
        foreach (int n in new[] { 1_000, 10_000, 50_000 })
        {
            lock (gate)
            {
                records.Clear();
                for (int i = 0; i < n; i++)
                {
                    object r = Activator.CreateInstance(recT);
                    recT.GetProperty("Id").SetValue(r, Guid.NewGuid().ToString("N"));
                    recT.GetProperty("GuildId").SetValue(r, "guild_" + (i % 30));
                    recT.GetProperty("PlayerId").SetValue(r, "player_" + (i % 400));
                    recT.GetProperty("TransactionId").SetValue(r, "tx" + i.ToString("D10"));
                    recT.GetProperty("SilverValue").SetValue(r, (long)(100 + i % 5000));
                    recT.GetProperty("TimestampUtc").SetValue(r, DateTime.UtcNow.ToString("o"));
                    records.Add(r);
                }
            }
            yield return Measure($"guild: record one donation, {n} on file", n, 1,
                () => record("guild_1", "player_1", 250, "txbench"), samples: 7, warmup: 1);
        }
        lock (gate) records.Clear();
    }

    // The minute's status file: every store's count plus every backup's size.
    static IEnumerable<Row> StatusExportScales()
    {
        Type export = T("KmhStatusExport"), paths = T("KmhDataPaths");
        MethodInfo build = export?.GetMethod("Build", BindingFlags.Public | BindingFlags.Static);
        PropertyInfo rootP = paths?.GetProperty("BackupRoot", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        string root = rootP?.GetValue(null) as string ?? paths?.GetField("BackupRoot", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as string;
        if (build == null || string.IsNullOrEmpty(root)) yield break;
        FillSites(150, 40);
        foreach ((int backups, int files) in new[] { (12, 60), (48, 300) })
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
            for (int b = 0; b < backups; b++)
            {
                string dir = Path.Combine(root, $"20261111-{b:000000}-scheduled");
                Directory.CreateDirectory(Path.Combine(dir, "TreasuryVaults"));
                for (int f = 0; f < files; f++) File.WriteAllText(Path.Combine(dir, f % 3 == 0 ? "TreasuryVaults" : "", $"f{f}.json"), new string('x', 200 + f));
                File.WriteAllText(Path.Combine(dir, ".kmh-backup-manifest.txt"), "KMH-Data backup\n");
            }
            yield return Measure($"status: export, {backups} backups x {files} files", backups, 1, () => build.Invoke(null, null), samples: 9, warmup: 2);
        }
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    // Shaped like a real marketplace snapshot: repeated keys, short values, a few long strings.
    static string SnapshotJson(int rows)
    {
        var sb = new System.Text.StringBuilder("{\"kind\":\"kmh.marketplace\",\"data\":{\"listings\":[");
        for (int i = 0; i < rows; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"id\":").Append(i)
              .Append(",\"def\":\"Steel\",\"stuff\":null,\"qty\":").Append(i % 997)
              .Append(",\"seller\":\"player_").Append(i % 23)
              .Append("\",\"price\":\"12.50\",\"quality\":\"Normal\",\"posted\":\"2026-09-18T02:00:00Z\"}");
        }
        return sb.Append("]}}").ToString();
    }

    static object Rows(int n)
    {
        var list = new List<object>(n);
        for (int i = 0; i < n; i++)
            list.Add(new { id = i, def = "Steel", qty = i % 997, seller = "player_" + (i % 23), price = "12.50" });
        return new { listings = list };
    }

    static Assembly Resolve(object s, ResolveEventArgs e)
    {
        string name = new AssemblyName(e.Name).Name + ".dll";
        foreach (string dir in _probe)
        {
            string p = Path.Combine(dir, name);
            if (File.Exists(p)) { try { return Assembly.LoadFrom(p); } catch { } }
        }
        return null;
    }
}
