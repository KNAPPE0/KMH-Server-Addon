namespace KMH.Sdk.Server.Apis
{
    /// <summary>Per-extension persistence under <c>KMH-Data/extensions/&lt;extension-name&gt;/</c>, created on first use.</summary>
    /// <remarks>Writes are atomic: a save interrupted mid-write leaves the previous file intact. In the folder name every
    /// character other than a letter, digit, '-', '_' or '.' becomes '_', outer dots are dropped, and an empty name is
    /// "unnamed". A file name that resolves outside the folder is refused (false), and is case-sensitive off Windows.</remarks>
    public interface IExtensionStorage
    {
        /// <summary>Absolute path to this extension's folder.</summary>
        string RootPath { get; }

        /// <summary>Save as JSON at <c>{RootPath}/{filename}</c>. Returns false for a null value, a name outside the folder,
        /// or a disk failure, which is logged.</summary>
        bool Save<T>(string filename, T value) where T : class;

        /// <summary>Load and deserialise. Returns false with a null out-value for a missing file, malformed JSON or a name
        /// outside the folder.</summary>
        bool TryLoad<T>(string filename, out T value) where T : class;

        /// <summary>List the json files in the extension's folder. Empty when the folder doesn't exist yet.</summary>
        System.Collections.Generic.IReadOnlyList<string> ListFiles();

        /// <summary>Delete a file in the extension's folder; the delete survives a crash. Returns false on a disk failure
        /// or a name outside the folder.</summary>
        bool Delete(string filename);
    }
}
