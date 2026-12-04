using System.Collections.Generic;

namespace KMH.Sdk.Server.Apis
{
    /// <summary>A <c>!command</c> from a channel the KMH bot watches, hiding Discord.NET so extensions link no version of it.</summary>
    /// <remarks>Handlers run one at a time, in order, on a queue off the Discord gateway; past 64 waiting a command is dropped with a warning. <see cref="Reply"/> never blocks.</remarks>
    public interface IKmhDiscordCommand
    {
        /// <summary>The command word, lowercased, WITHOUT the bot prefix (e.g. "myext-foo" for "!myext-foo a b").</summary>
        string Command { get; }

        /// <summary>Whitespace-split arguments after the command word. Never null.</summary>
        IReadOnlyList<string> Args { get; }

        /// <summary>Everything after the command word as a single string. Empty when there were no args.</summary>
        string RawArgs { get; }

        /// <summary>Discord display (global) name of the author, or the username where there is none. Player text: escape it.</summary>
        string AuthorDisplay { get; }

        /// <summary>Discord snowflake id of the author. Stable across handle renames.</summary>
        ulong AuthorId { get; }

        /// <summary>Id of the channel the command was sent in.</summary>
        ulong ChannelId { get; }

        /// <summary>The linked KMH username; authorize account actions on this, never a display name.</summary>
        /// <remarks>Empty when the author is unlinked, or linked to an account that is banned or frozen on this server.</remarks>
        string LinkedUsername { get; }

        /// <summary>Post a reply to the same channel. Fire-and-forget; safe to call once per command.</summary>
        void Reply(string text);
    }
}
