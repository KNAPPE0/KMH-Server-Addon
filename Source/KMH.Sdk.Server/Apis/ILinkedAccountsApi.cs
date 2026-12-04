namespace KMH.Sdk.Server.Apis
{
    /// <summary>Read the in-game username ↔ Discord identity link map.</summary>
    /// <remarks>Answers follow the server's link rules for acting as a player: a link not confirmed lately reads as
    /// unlinked until <see cref="ConfirmForEconomyAsync"/> (or a core Discord command) has re-checked it.</remarks>
    public interface ILinkedAccountsApi
    {
        /// <summary>True if the username has a Discord link it may act through right now.</summary>
        bool IsLinked(string username);

        /// <summary>Discord display name for a linked username, null otherwise.</summary>
        string DiscordDisplayFor(string username);

        /// <summary>Discord snowflake id the username may act through right now, 0 otherwise.</summary>
        ulong DiscordIdFor(string username);

        /// <summary>Reverse lookup by snowflake id (rename-resilient): the player that Discord account may act as, or null.</summary>
        string UsernameByDiscordId(ulong discordId);

        /// <summary>Re-checks the link with Colony Nexus Global when it is due, then returns the player that Discord account may
        /// move value as, or null. Call it before any value-moving action taken for a Discord user.</summary>
        System.Threading.Tasks.Task<string> ConfirmForEconomyAsync(ulong discordId);
    }
}
