# Lock-order guard. A cycle in the "who calls whom while holding a lock" graph deadlocks the whole server, and it
# only shows under load. Sinks (Treasury, ItemLabelCache, ContributionLedger, JsonFileStore) never call upstream.
# Usage: .\tools\lock-order-check.ps1 [-SelfTest] [-List]   (-SelfTest proves the scanner, -List prints every edge)
param([switch]$SelfTest, [switch]$List)

$ErrorActionPreference = "Stop"
$src = Join-Path $PSScriptRoot "..\Source"

# Callees that take a lock of their own; anything else called under a lock cannot extend the graph. Derived from every
# file that takes a lock(), so a store added later cannot be missed: the hand list it replaced had left out the
# transaction ledger and the delivery store, so their nesting was invisible here.
$LockTakers = @{}
foreach ($f in (Get-ChildItem -Path $src -Recurse -Filter *.cs -File |
                Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' -and $_.Name -notmatch 'SelfTest' })) {
    $code = (Get-Content -Raw -LiteralPath $f.FullName) -replace '(?s)/\*.*?\*/', '' -replace '(?m)//.*$', ''
    if ($code -match '(?m)^\s*lock\s*\(') { $LockTakers[$f.BaseName] = $f.BaseName }
}
# Takes no lock itself but delegates straight into TreasuryStore.DepositPayload/DepositItem.
$LockTakers["KmhPayloadEscrow"] = "TreasuryStore"

# Members of those types that take NO lock, each read to confirm: false edges are noise that gets a guard ignored.
$PureMembers = @(
    "ResolveOwnerKeyFor"   # TreasuryStore -> PersonalKeyFor, a string concat
    "PersonalKeyFor"       # string concat
    "StateNote"            # KmhPayloadEscrow -> KmhItemSafety.DescribeStateForLedger, pure
    "IsSplittable"         # KmhPayloadEscrow: reads ScribeXml/Mergeable on the payload, no store access
    "DeliverableUnits"     # KmhPayloadEscrow: counts over the passed list using IsSplittable, no store access
)

# holder -> callee edges that exist today and are known acyclic.
$Baseline = @(
    "SiteStore -> GuildStore"
    "SiteStore -> ItemLabelCache"
    "GuildStore -> TreasuryStore"
    # Visible once the taker list was derived (2026-11-14); each read, and the graph is checked for cycles below.
    "AuctionStore -> KmhEconomyGuard"            # freeze check while listing/bidding
    "AuctionStore -> KmhTransactionRepository"   # Abort of a purged lot's rows under the auction lock
    "MarketplaceStore -> KmhTransactionRepository"
    "SiteStore -> SiteCatalogStore"              # reclassification reads the catalog
    "TreasuryStore -> EconomyAccess"             # policy read for a vault rule
    "KmhOwedPayouts -> KmhEconomyReset"          # reset barrier read
    "KmhSeasonReset -> KmhMaintenanceGate"       # gate release inside the reset's own lock
    "KmhGlobalService -> KmhGlobalRegistrar"     # sequence resume at start
    "KmhRouter -> KmhApiServer"                  # frame encoding for a prepared broadcast
    "KmhRouter -> KmhFragments"                  # assembler construction (no lock taken)
    "PlayerStatsHandler -> KmhRouter"            # snapshot send under the handler's own lock
    "DiscordLeaderboardPoster -> LeaderboardPng" # PNG render (no lock taken)
    "FederationBenefits -> FederatedGuildStore"  # rebuild serialised (B11); Rebuild is only ever called outside both stores' locks
    "FederationBenefits -> GuildStore"           # same rebuild: incarnation read per link
    "GuildStore -> ConnectedTreasuryStore"       # last-member leave asks for an open guild op (C2); that store calls no other store under its lock
    "WorldStore -> WorldEngine"                  # IsSelfReportedObjective only: a pure rule on the objective name, takes no lock (C4)
    "TreasuryAccess -> TreasuryStore"            # T-D13 open lock around check, debit and grant; TreasuryStore never calls TreasuryAccess (C16)
)

# A sink holds only its own locks and calls no other taker while holding one, so an edge into it cannot close a
# cycle; re-checked every run below rather than assumed.
$Sinks = @("JsonFileStore", "ServerLog")   # ServerLog: WarnOnce's key set only, written to the log after the lock (C15)

function Get-LockedCalls([string]$path) {
    $lines = [System.IO.File]::ReadAllLines($path)
    $out = @()
    for ($i = 0; $i -lt $lines.Count; $i++) {
        # Anywhere on the line: a property such as "{ get { lock (_lock) { ... } } }" was invisible at line start only.
        $at = [regex]::Match(($lines[$i] -replace '//.*$',''), '\block\s*\(')
        if (-not $at.Success) { continue }
        $depth = 0; $started = $false; $body = @()
        for ($j = $i; $j -lt $lines.Count; $j++) {
            $l = $lines[$j] -replace '//.*$',''
            if ($j -eq $i) { $l = $l.Substring($at.Index) }
            $opens = ([regex]::Matches($l, '\{')).Count; $closes = ([regex]::Matches($l, '\}')).Count
            if ($j -gt $i) { $body += $l } elseif ($opens -gt 0) { $body += ($l -replace '^\s*lock\s*\([^)]*\)\s*','') }
            $depth += $opens - $closes
            if ($opens -gt 0) { $started = $true }
            if (-not $started -and $j -eq $i -and $l -match '\)\s*\S') { $body += $l; break }
            if ($started -and $depth -le 0) { break }
        }
        foreach ($b in $body) {
            foreach ($m in [regex]::Matches($b, '\b([A-Z]\w*)\.([A-Za-z]\w*)\s*\(')) {
                $t = $m.Groups[1].Value
                if ($PureMembers -contains $m.Groups[2].Value) { continue }
                if ($LockTakers.ContainsKey($t)) {
                    $out += [pscustomobject]@{ Holder = [System.IO.Path]::GetFileNameWithoutExtension($path)
                                               Callee = $LockTakers[$t]; Line = $i + 1; Member = $m.Groups[2].Value }
                }
            }
        }
    }
    return $out
}

if ($SelfTest) {
    $tmp = Join-Path ([System.IO.Path]::GetTempPath()) "lockorder-probe.cs"
    @'
class SiteStore {
    void Braced() {
        lock (_lock)
        {
            GuildStore.WorkerXpMultiplierFor("g");
        }
    }
    void Nested() {
        lock (_lock)
        {
            if (x) { TreasuryStore.GetGuildSilver("g"); }
        }
    }
    void Unlocked() {
        MarketplaceStore.Buy(1);
    }
    int Inline { get { lock (_lock) { return QuestStore.OpenCount(1); } } }
    void PureHelper() {
        lock (_lock)
        {
            SilverFmt.Format(1);
            TreasuryStore.ResolveOwnerKeyFor("u");
        }
    }
}
'@ | Set-Content $tmp -Encoding ascii
    $hits = Get-LockedCalls $tmp
    $names = (($hits | ForEach-Object { $_.Callee }) | Sort-Object) -join ","
    [System.IO.File]::Delete($tmp)
    Write-Host "  detected: $names"
    $ok = ($names -match 'Guild') -and ($names -match 'Treasury') -and ($names -match 'Quest') -and ($names -notmatch 'Marketplace')
    if (-not $ok) { Write-Host "  SELF-TEST FAILED"; exit 1 }
    Write-Host "  self-test OK - finds braced, nested and inline locks, ignores unlocked calls and pure helpers"
    exit 0
}

# This scanner only sees lock(); each other primitive is allowed by name and printed every run so none goes silent.
$allowedPrims = @{
    'KmhGlobalRegistration.cs' = 'SetupGate: an async gate over the owner-link flow, which awaits HTTP - lock() cannot be held across await. Guards no store, and both holders release in finally.'
    'KmhIdentityChange.cs'     = 'Gate: an async gate over a key rotation, recovery or rebind, which awaits HTTP. Its holders release in finally; the heartbeat path only tries it (Wait(0)) and never blocks. Store locks are taken inside it (the federated links, the key file), never the other way round.'
    'KmhMediaTranscode.cs'     = 'decode slots: a counting semaphore that bounds concurrent image decodes. Guards no store, takes no other lock while held, released in finally.'
    'DiscordLive.cs'           = 'Gate: an async gate so the live-message tick and the activity-log flush take turns on their state file while awaiting Discord. Store locks are only taken inside it (snapshots, the state save), never the other way round, and every holder releases in finally.'
    'DiscordGuildRoleSync.cs'  = '_one: an async gate so role reconciles run one at a time while awaiting Discord REST (two at once created the same guild role). Taken only on its own tasks, never while a store lock is held; store locks (guilds, linked accounts) are taken briefly inside it, and the holder releases in finally.'
    'DiscordCoordinatorLink.cs' = '_wake: a wake-up signal for the coordinator send loop, not a lock. It guards nothing, is released without being held, and the loop waits on it with a timeout while holding no lock.'
}

# Comments are stripped first: an explanation of why a primitive is NOT used would otherwise fail the scan.
$primPattern = 'Monitor\.(Enter|TryEnter)|SemaphoreSlim|ReaderWriterLock|Mutex\b|SpinLock'
$otherPrims = @()
foreach ($f in (Get-ChildItem -Path $src -Recurse -Filter *.cs -File |
                Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' })) {
    $code = (Get-Content -Raw -LiteralPath $f.FullName) `
                -replace '(?s)/\*.*?\*/', '' -replace '(?m)//.*$', ''
    $n = 0
    foreach ($line in ($code -split "`r?`n")) {
        $n++
        if ($line -match $primPattern) {
            $otherPrims += [pscustomobject]@{ Filename = $f.Name; LineNumber = $n; Line = $line.Trim() }
        }
    }
}

foreach ($name in $allowedPrims.Keys | Sort-Object) {
    if (-not ($otherPrims | Where-Object { $_.Filename -eq $name })) {
        Write-Host "FAIL - $name is allowed a non-lock() primitive but no longer uses one. Drop the allowance." -ForegroundColor Red
        exit 1
    }
    Write-Host "  allowed: $name - $($allowedPrims[$name])"
}

$unexpected = $otherPrims | Where-Object { -not $allowedPrims.ContainsKey($_.Filename) }
if ($unexpected) {
    Write-Host "FAIL - a non-lock() primitive is in use; this scanner cannot see it:"
    $unexpected | ForEach-Object { Write-Host "  $($_.Filename):$($_.LineNumber)" }
    exit 1
}

$edges = @()
Get-ChildItem -Path $src -Recurse -Filter *.cs -File |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' -and $_.Name -notmatch 'SelfTest' } |
    ForEach-Object { $edges += Get-LockedCalls $_.FullName }

$found = $edges | ForEach-Object { "$($_.Holder) -> $($_.Callee)" } | Sort-Object -Unique |
         Where-Object { $_ -notmatch '^(\w+) -> \1$' }   # a store taking its own lock is not an edge

if ($List) { $edges | Sort-Object Holder, Line | ForEach-Object { "  {0,-24}:{1,-5} -> {2}.{3}" -f $_.Holder, $_.Line, $_.Callee, $_.Member } }

# Found, not asserted: any cycle among the edges fails, baselined or not.
$adj = @{}
foreach ($e in $found) { $p = $e -split ' -> '; if (-not $adj.ContainsKey($p[0])) { $adj[$p[0]] = @() }; $adj[$p[0]] += $p[1] }
$script:color = @{}; $script:cycle = $null
function Visit([string]$n, [string[]]$trail) {
    if ($script:cycle) { return }
    $script:color[$n] = 1
    foreach ($m in @($adj[$n])) {
        if (-not $m) { continue }
        if ($script:color[$m] -eq 1) { $script:cycle = (@($trail) + $n + $m) -join ' -> '; return }
        if (-not $script:color[$m]) { Visit $m (@($trail) + $n) }
    }
    $script:color[$n] = 2
}
foreach ($k in @($adj.Keys)) { if (-not $script:color[$k]) { Visit $k @() } }
if ($script:cycle) {
    Write-Host "FAIL - a lock cycle: $($script:cycle). Two threads taking these in opposite order deadlock." -ForegroundColor Red
    exit 1
}

$sinkOut = $found | Where-Object { $Sinks -contains ($_ -split ' -> ')[0] }
if ($sinkOut) {
    Write-Host "FAIL - a sink calls another lock taker while holding a lock: $($sinkOut -join ', ')" -ForegroundColor Red
    exit 1
}
$new = $found | Where-Object { $Baseline -notcontains $_ -and $Sinks -notcontains ($_ -split ' -> ')[1] }
Write-Host ""
Write-Host "=== RESULT ==="
if ($new) {
    Write-Host "  New cross-store call(s) made while holding a lock:"
    $new | ForEach-Object { Write-Host "    $_" }
    Write-Host "  Check this cannot close a cycle, then add it to `$Baseline with a note."
    exit 1
}
$missing = $Baseline | Where-Object { $found -notcontains $_ }
if ($missing) { $missing | ForEach-Object { Write-Host "  (baseline edge no longer present: $_)" } }
Write-Host "  Lock order holds - $($found.Count) edge(s), all baselined, no cycles."
