namespace KMHServerAddon.Extensibility
{
    internal static class ExtensionsReadme
    {
        public const string Content =
@"KMH: Colony Nexus Server Addon - extensions folder
==================================================

Drop *.dll files (or subfolders containing *.dll) into this folder
to load server-side extensions at next server startup.

Each extension is a .NET class library (net8.0 or later) that:
  - References KMH.Sdk.Server.dll (shipped beside KMHServerAddon.exe).
  - Defines at least one public class that implements
    KMH.Sdk.Server.IKmhServerExtension with a parameterless ctor.

The addon logs 'Extensions: loaded <name> v<ver>' for each one at
startup. A failed load is logged and skipped; if Register() throws,
its hooks, wire handlers, Discord commands and event subscriptions
are dropped.

Per-extension persistent state lives at:
  KMH-Data/extensions/<extension name, unsafe characters as _>/
created on first save. A failing extension save is logged but never
stops Colony Nexus's own economy.

Two ways to plug in:
  - host.Events (IKmhEvents) - OBSERVE what happened (a sale, a
    quest completed or expired, ...).
  - host.Hooks  (IKmhHooks)  - DECIDE what's allowed BEFORE it
    happens. With no hook registered, Colony Nexus behaves exactly
    as stock. Example - ban listing weapons:
      host.Hooks.OnMarketplaceListing(ctx =>
        ctx.ItemDefName.Contains(""Gun_"")
          ? KmhHookVerdict.Deny(""No weapons on this server."")
          : KmhHookVerdict.Allow);
    First hook to Deny wins (extensions load in file-name order); a
    hook that throws is treated as Allow. Keep hooks fast. Hook points:
    OnMarketplaceListing, OnMarketplaceVisibility, OnAuctionListing,
    OnWant, OnQuestPost, OnTreasuryWithdraw.

SDK value moves follow the same rules as a player's: refused during
maintenance, during Register()/Shutdown(), and for a banned or
frozen account.

SDK compatibility (optional but recommended):
  Also implement KMH.Sdk.Server.IKmhSdkTargeted and return
  KmhSdkContract.Version so Colony Nexus can skip an extension built
  for a different SDK with a clear message. Extensions that don't
  implement it are assumed to target the baseline (1). Run
  'kmh extensions' to see each one's contract.

See EXTENSIONS.md in the KMH-Server-Addon repo for the full SDK
reference + example extension code.
";
    }
}
