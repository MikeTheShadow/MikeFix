using System;
using System.IO;
using System.Text;

namespace MikeFix.SmallWorlds;

internal enum Aim { Small, Normal }

/// <summary>
/// What a player wants to happen to a world at the next start, in a file beside it. A world can't be exchanged while the game has it open.
/// </summary>
internal static class Wish
{
    /// <summary>Behind the name of the world.</summary>
    public const string Name = ".mikefix-wish";

    const string Title = "MikeFix wish 1", Begun = "begun";

    /// <param name="id">Of the savegame, so that a file that is left beside another world does nothing to it</param>
    public static void Write(string world, Aim aim, string id, bool begun = false)
    {
        string file = SafeFiles.Real(world) + Name, unfinished = file + SafeFiles.Unfinished;
        using (var stream = new FileStream(unfinished, FileMode.Create, FileAccess.Write, FileShare.None, 0))
        {
            stream.Write(Encoding.UTF8.GetBytes(string.Join('\n', Title, aim, id, begun ? Begun : "", "This file belongs to MikeFix. Without it, the world simply stays as it is.", "")));
            SafeFiles.Flush(stream);
        }
        SafeFiles.Replace(unfinished, file);
    }

    /// <summary>Null if there is none, or if nobody knows what it says.</summary>
    public static (Aim aim, string id)? Read(string world) => Read(world, out _);

    /// <param name="begun">It was tried already, and the program was ended in the middle</param>
    public static (Aim aim, string id)? Read(string world, out bool begun)
    {
        begun = false;
        try
        {
            string file = SafeFiles.Real(world) + Name;
            if (!File.Exists(file) || File.ReadAllText(file).Split('\n') is not [Title, var word, var id, var state, ..] || !Enum.TryParse(word, out Aim aim)) return null;
            begun = state == Begun;
            return (aim, id);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool Exists(string world) => File.Exists(SafeFiles.Real(world) + Name);

    public static void Remove(string world)
    {
        string file = SafeFiles.Real(world) + Name;
        SafeFiles.Delete(file + SafeFiles.Unfinished);
        SafeFiles.Delete(file);
        SafeFiles.FlushFolderOf(file);
    }
}
