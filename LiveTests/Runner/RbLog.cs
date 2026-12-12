using System.Text.RegularExpressions;

namespace LiveTests.Runner;

/// <summary>
/// Realistic Bases' log events in a game's log, written as "[RealisticBases:Pn] event=NAME tick=T key=value ...", with
/// their key=value facts. A value with spaces in it, such as a rejection summary, splits into words; the first value of
/// a key wins.
/// </summary>
internal static class RbLog
{
    /// <summary>The facts of the last event of that name for the map.</summary>
    public static Dictionary<string, string> Event(Peer peer, string name, int? map) =>
        Find(peer, name, map) ?? throw new CaseFailure($"No {name} event for map {map} in the {peer.Role}'s log");

    public static Dictionary<string, string>? Find(Peer peer, string name, int? map)
    {
        var pattern = new Regex($@"\[RealisticBases:P\d\] event={name} tick=\d+ map={map} (.*)$");
        var line = Lines(peer).Select(l => pattern.Match(l)).LastOrDefault(m => m.Success);
        return line == null ? null : Facts(line.Groups[1].Value);
    }

    /// <summary>The events of the given names, in order.</summary>
    public static List<(string Name, Dictionary<string, string> Facts)> Events(Peer peer, params string[] names)
    {
        var pattern = new Regex($@"\[RealisticBases:P\d\] event=({string.Join("|", names)}) tick=\d+ (.*)$");
        return Lines(peer).Select(l => pattern.Match(l)).Where(m => m.Success)
            .Select(m => (m.Groups[1].Value, Facts(m.Groups[2].Value))).ToList();
    }

    private static IEnumerable<string> Lines(Peer peer)
    {
        // Shared read: the log is still open for writing.
        using var stream = new FileStream(peer.LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(stream).ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).ToList();
    }

    private static Dictionary<string, string> Facts(string text)
    {
        var facts = new Dictionary<string, string>();
        foreach (var pair in text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)))
            facts.TryAdd(pair[0], pair.Length > 1 ? pair[1] : "");
        return facts;
    }
}
