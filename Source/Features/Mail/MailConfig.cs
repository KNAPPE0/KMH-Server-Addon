using KMHServerAddon.Persistence;
using KMHServerAddon.Util;

namespace KMHServerAddon.Features.Mail
{
    internal sealed class MailConfig
    {
        public int SchemaVersion { get; set; } = 1;

        public int MaxSubjectLength  { get; set; } = 64;
        public int MaxBodyLength     { get; set; } = 1024;
        public int MaxInboxPerUser   { get; set; } = 100;
        public int MaxSendsPerWindow { get; set; } = 10;
        public int SendWindowSeconds { get; set; } = 60;
        public int RetentionDays     { get; set; } = 30;   // read mail is pruned after this

        // 0 disables the auto-return, and goods sent to a mistyped or never-returning player then strand forever.
        public int UnclaimedAttachmentDays { get; set; } = 14;

        public int  MaxAttachItemTypes { get; set; } = 12;
        public int  MaxAttachGearTypes { get; set; } = 12;
        public int  MaxAttachItemQty   { get; set; } = 1_000_000;
        public long MaxAttachSilver    { get; set; } = 500_000;

        // The flat part applies to item-only gifts too, and the fee is charged on top of the attachment, not out of it.
        public double AttachmentFeePercent { get; set; } = 0.0;
        public int    AttachmentFeeFlat    { get; set; } = 0;

        // Checked before escrow, so a refused letter never takes goods out of the sender's treasury.
        public bool BlockAppliesToMail { get; set; } = true;

        private static MailConfig _current;
        public static MailConfig Current => _current ?? (_current = LoadOrDefault());
        public static void Reload() { _current = null; }

        public static MailConfig LoadOrDefault()
        {
            MailConfig cfg = JsonFileStore.TryLoad(KmhDataPaths.MailConfigFile, out MailConfig loaded) && loaded != null ? loaded : new MailConfig();
            cfg.Clamp();
            return cfg;
        }

        // Clamped so a hand-edited config cannot disable the guards or strand value.
        public void Clamp()
        {
            MaxSubjectLength  = KmhSafe.Clamp(MaxSubjectLength,   8, 256);
            MaxBodyLength     = KmhSafe.Clamp(MaxBodyLength,     16, 8000);
            MaxInboxPerUser   = KmhSafe.Clamp(MaxInboxPerUser,    5, 1000);
            MaxSendsPerWindow = KmhSafe.Clamp(MaxSendsPerWindow,  1, 240);
            SendWindowSeconds = KmhSafe.Clamp(SendWindowSeconds,  1, 3600);
            RetentionDays     = KmhSafe.Clamp(RetentionDays,      1, 3650);

            UnclaimedAttachmentDays = KmhSafe.Clamp(UnclaimedAttachmentDays, 0, 3650);

            MaxAttachItemTypes = KmhSafe.Clamp(MaxAttachItemTypes, 1, 100);
            MaxAttachGearTypes = KmhSafe.Clamp(MaxAttachGearTypes, 1, 100);
            MaxAttachItemQty   = KmhSafe.Clamp(MaxAttachItemQty,   1, 10_000_000);
            MaxAttachSilver    = KmhSafe.Clamp(MaxAttachSilver, 1L, 1_000_000_000L);

            AttachmentFeePercent = KmhSafe.Clamp(AttachmentFeePercent, 0.0, 50.0);   // never let a fee swallow the gift
            AttachmentFeeFlat    = KmhSafe.Clamp(AttachmentFeeFlat, 0, 1_000_000);
        }

        // Asked only for mail that carries something; a plain letter never reaches this.
        public long FeeFor(long attachedSilver)
        {
            long pct = AttachmentFeePercent <= 0 || attachedSilver <= 0
                ? 0
                : (long)System.Math.Floor(attachedSilver * (AttachmentFeePercent / 100.0));
            return pct + AttachmentFeeFlat;
        }

        public static void EnsureGenerated() => JsonFileStore.SaveIfMissing(KmhDataPaths.MailConfigFile, () => new MailConfig());
    }
}
