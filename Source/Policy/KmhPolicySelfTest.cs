using System.Collections.Generic;
using K = KMHServerAddon.Policy.KmhPolicyKeys;

namespace KMHServerAddon.Policy
{
    internal static class KmhPolicySelfTest
    {
        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();

            var hardcore = KmhPolicyBook.Resolve(K.System.Marketplace, KmhProfiles.Hardcore);
            r.Add(("Policy: profile overrides default",
                (double)hardcore.Get(K.FeePercent) == 12.0 && hardcore.OriginOf(K.FeePercent) == ValueOrigin.Profile,
                $"marketplace fee {hardcore.Get(K.FeePercent)} from {hardcore.OriginOf(K.FeePercent)}"));

            var balanced = KmhPolicyBook.Resolve(K.System.Marketplace, KmhProfiles.Balanced);
            r.Add(("Policy: balanced uses default fee",
                (double)balanced.Get(K.FeePercent) == 5.0 && balanced.OriginOf(K.FeePercent) == ValueOrigin.Default,
                $"fee {balanced.Get(K.FeePercent)} from {balanced.OriginOf(K.FeePercent)}"));

            var owner = new Dictionary<string, object> { [K.FeePercent] = 2.0 };
            var withOwner = KmhPolicyBook.Resolve(K.System.Marketplace, KmhProfiles.Hardcore, owner);
            r.Add(("Policy: owner overrides profile",
                (double)withOwner.Get(K.FeePercent) == 2.0 && withOwner.OriginOf(K.FeePercent) == ValueOrigin.Owner,
                $"fee {withOwner.Get(K.FeePercent)} from {withOwner.OriginOf(K.FeePercent)}"));

            var badOwner = new Dictionary<string, object> { [K.FeePercent] = 500.0 };
            var clamped = KmhPolicyBook.Resolve(K.System.Marketplace, KmhProfiles.Balanced, badOwner);
            r.Add(("Policy: safety clamps unsafe owner value",
                (double)clamped.Get(K.FeePercent) == 50.0 && clamped.OriginOf(K.FeePercent) == ValueOrigin.Safety,
                $"fee {clamped.Get(K.FeePercent)} from {clamped.OriginOf(K.FeePercent)}"));

            var okOwner = new Dictionary<string, object> { [K.FeePercent] = 10.0 };
            var notClamped = KmhPolicyBook.Resolve(K.System.Marketplace, KmhProfiles.Balanced, okOwner);
            r.Add(("Policy: safety leaves in-range owner value alone",
                (double)notClamped.Get(K.FeePercent) == 10.0 && notClamped.OriginOf(K.FeePercent) == ValueOrigin.Owner,
                $"fee {notClamped.Get(K.FeePercent)} from {notClamped.OriginOf(K.FeePercent)}"));

            var mig = new Dictionary<string, object> { [K.CooldownSeconds] = 120 };
            var own = new Dictionary<string, object> { [K.CooldownSeconds] = 30 };
            var both = KmhPolicyBook.Resolve(K.System.Marketplace, KmhProfiles.Balanced, own, mig);
            r.Add(("Policy: owner beats migration",
                (int)both.Get(K.CooldownSeconds) == 30 && both.OriginOf(K.CooldownSeconds) == ValueOrigin.Owner,
                $"cooldown {both.Get(K.CooldownSeconds)} from {both.OriginOf(K.CooldownSeconds)}"));

            var migOnly = KmhPolicyBook.Resolve(K.System.Marketplace, KmhProfiles.Balanced, null, mig);
            r.Add(("Policy: migration kept when owner silent",
                (int)migOnly.Get(K.CooldownSeconds) == 120 && migOnly.OriginOf(K.CooldownSeconds) == ValueOrigin.Migration,
                $"cooldown {migOnly.Get(K.CooldownSeconds)} from {migOnly.OriginOf(K.CooldownSeconds)}"));

            var guild = KmhPolicyBook.Resolve(K.System.GuildTreasury, KmhProfiles.Balanced);
            r.Add(("Policy: system-specific default (guild access)",
                (string)guild.Get(K.Access) == KmhAccessMode.GuildOnly,
                $"access {guild.Get(K.Access)}"));

            var unknown = KmhPolicyBook.Resolve(K.System.Marketplace, "Nonsense");
            r.Add(("Policy: unknown profile falls back to Balanced",
                (double)unknown.Get(K.FeePercent) == 5.0,
                $"fee {unknown.Get(K.FeePercent)}"));

            // One vocabulary rule for every enum-like setting: the known spelling, case and spaces ignored, else the fallback.
            string spaced = Util.KmhVocabulary.Canonical(" HardCore ", KmhProfiles.All, KmhProfiles.Balanced);
            bool vocab = spaced == KmhProfiles.Hardcore
                      && Util.KmhVocabulary.Canonical(" ", KmhProfiles.All, KmhProfiles.Balanced) == KmhProfiles.Balanced
                      && Util.KmhVocabulary.Canonical("Hardcorex", KmhProfiles.All, KmhProfiles.Balanced) == KmhProfiles.Balanced
                      && (double)KmhPolicyBook.Resolve(K.System.Marketplace, " hardcore ").Get(K.FeePercent) == 12.0;
            r.Add(("Policy: a profile or mode name matches its known spelling whatever its case or spaces, and nothing else does",
                vocab, $"' HardCore ' -> '{spaced}'"));

            var report = KmhPolicyReport.Describe(KmhProfiles.Hardcore);
            int systemLines = report.FindAll(l => l.StartsWith("  ") && l.EndsWith(":")).Count;
            bool reportOk = systemLines == 10
                && report.Exists(l => l.Contains(K.FeePercent) && l.Contains("[Profile]"))
                && report.Exists(l => l.Contains("[Default]"));
            r.Add(("Policy: report shows 10 systems with origins", reportOk, $"{systemLines} systems listed"));

            bool coerceFee  = KmhPolicyStore.TryCoerce(K.System.Marketplace, K.FeePercent, "3.5", out object fv, out _) && fv is double d35 && d35 == 3.5;
            bool coerceBool = KmhPolicyStore.TryCoerce(K.System.Marketplace, K.AllowRemote, "no", out object bv, out _) && bv is bool bb && bb == false;
            bool coerceRoundTrip = KmhPolicyStore.TryCoerce(K.System.Marketplace, K.AllowRemote, "True", out object rv, out _) && rv is bool rb && rb == true;
            bool rejectKey  = !KmhPolicyStore.TryCoerce(K.System.Marketplace, "bogusKey", "1", out _, out _);
            bool rejectVal  = !KmhPolicyStore.TryCoerce(K.System.Marketplace, K.FeePercent, "notanumber", out _, out _);
            r.Add(("Policy: store coerces + validates types", coerceFee && coerceBool && coerceRoundTrip && rejectKey && rejectVal, "double/bool/roundtrip ok, bad key+value rejected"));

            KmhPolicyStore.ClearSystem(K.System.Auctions);
            KmhPolicyStore.Set(K.System.Auctions, K.FeePercent, "1.5", out _);
            var withStore = KmhPolicyBook.Resolve(K.System.Auctions, KmhProfiles.Balanced, KmhPolicyStore.Overrides(K.System.Auctions) as Dictionary<string, object>);
            bool setOk = (double)withStore.Get(K.FeePercent) == 1.5 && withStore.OriginOf(K.FeePercent) == ValueOrigin.Owner;
            KmhPolicyStore.Clear(K.System.Auctions, K.FeePercent);
            var afterClear = KmhPolicyBook.Resolve(K.System.Auctions, KmhProfiles.Balanced, KmhPolicyStore.Overrides(K.System.Auctions) as Dictionary<string, object>);
            bool clearOk = (double)afterClear.Get(K.FeePercent) == 5.0 && afterClear.OriginOf(K.FeePercent) == ValueOrigin.Default;
            r.Add(("Policy: store override sets then clears", setOk && clearOk, "owner override applied then reverted"));

            // NaN fails every comparison, so a plain clamp passed it straight into the fee maths.
            var nanFee = KmhPolicyBook.Resolve(K.System.Marketplace, KmhProfiles.Balanced,
                new Dictionary<string, object> { [K.FeePercent] = double.NaN });
            bool notTyped = !KmhPolicyStore.TryCoerce(K.System.Marketplace, K.FeePercent, "NaN", out _, out _)
                         && !KmhPolicyStore.TryCoerce(K.System.Marketplace, K.FeePercent, "Infinity", out _, out _)
                         && !AdminCommands.KmhConfigApply.TryParse(typeof(double), "NaN", out _, out _)
                         && !AdminCommands.KmhConfigApply.TryParse(typeof(float), "-Infinity", out _, out _);
            r.Add(("Policy: a NaN owner fee is held to the safe range, and NaN or Infinity cannot be typed in",
                nanFee.Get(K.FeePercent) is double nf && nf == 0.0 && nanFee.OriginOf(K.FeePercent) == ValueOrigin.Safety && notTyped,
                $"fee {nanFee.Get(K.FeePercent)} from {nanFee.OriginOf(K.FeePercent)}, typed NaN refused {notTyped}"));

            var eco = new Features.Economy.EconomyConfig();
            eco.Custom.DepositFeePercent = double.NaN;
            eco.Custom.WithdrawFeePercent = double.NaN;
            eco.Marketplace.MinUnitPrice = double.NaN;
            Features.Economy.EconomyConfig.ClampForTest(eco);
            var mail = new Features.Mail.MailConfig { AttachmentFeePercent = double.NaN, AttachmentFeeFlat = 3 };
            mail.Clamp();
            bool held = eco.Custom.DepositFeePercent == 0 && eco.Custom.WithdrawFeePercent == 0 && eco.Marketplace.MinUnitPrice == 0.001
                     && mail.AttachmentFeePercent == 0 && mail.FeeFor(1000) == 3;
            r.Add(("Economy: a NaN fee or price floor in a hand-edited config clamps to its floor instead of passing through", held,
                $"deposit {eco.Custom.DepositFeePercent}, withdraw {eco.Custom.WithdrawFeePercent}, min price {eco.Marketplace.MinUnitPrice}, "
                + $"mail fee {mail.AttachmentFeePercent} (fee on 1000 = {mail.FeeFor(1000)})"));

            // A host whose culture writes "2,5" read the stored 2.5 back as text the invariant parse refused, and dropped it.
            string policies = Persistence.KmhDataPaths.PoliciesFile;
            string hadPolicies = System.IO.File.Exists(policies) ? System.IO.File.ReadAllText(policies) : null;
            var culture = System.Threading.Thread.CurrentThread.CurrentCulture;
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(policies));
                System.IO.File.WriteAllText(policies, "{\"Systems\":{\"marketplace\":{\"" + K.FeePercent + "\":2.5}}}");
                System.Threading.Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
                KmhPolicyStore.LoadFromDisk();
                object stored = KmhPolicyStore.All().TryGetValue("marketplace", out var sys) && sys.TryGetValue(K.FeePercent, out object v) ? v : null;
                r.Add(("Policy: a stored decimal override survives a reload on a host that writes decimals with a comma",
                       stored is double x && x == 2.5, $"read back {stored ?? "nothing"} under {System.Threading.Thread.CurrentThread.CurrentCulture.Name}"));
            }
            finally
            {
                System.Threading.Thread.CurrentThread.CurrentCulture = culture;
                if (hadPolicies != null) System.IO.File.WriteAllText(policies, hadPolicies);
                else if (System.IO.File.Exists(policies)) System.IO.File.Delete(policies);
                KmhPolicyStore.LoadFromDisk();
            }

            return r;
        }
    }
}
