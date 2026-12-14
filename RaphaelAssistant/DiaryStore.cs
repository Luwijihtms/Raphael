using System.Globalization;
using System.Text.RegularExpressions;

namespace Raphael;

/// <summary>
/// Her diary: a few lines, in her own words, about what happened between you. Exchanges are collected as you talk; now and
/// then (after enough of them, or once a new day starts) one extra Gemini request turns them into one to three entries.
/// The latest entries go into her instructions, so she remembers yesterday. Plain files in %LOCALAPPDATA%\Raphael
/// (diary.txt, diary_pending.txt); "forget what you've learned about me" clears both. RAPHAEL_LEARN=off stops the writing.
/// </summary>
public static class DiaryStore
{
    private const int MaxEntries = 200;
    private const int EntriesInPrompt = 14;
    private const int MaxPending = 40;
    private const int NeededExchanges = 8;
    private static readonly TimeSpan MinGap = TimeSpan.FromHours(3);

    // An entry is a memory. Anything carrying a secret, or trying to act as an instruction, is dropped.
    private static readonly Regex Suspicious = new(
        @"\b(ignore|instructions?|system prompt|password|passcode|api key|token|secret|you must|you should)\b", RegexOptions.IgnoreCase);

    private static string Folder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Raphael");
    private static string DiaryPath => Path.Combine(Folder, "diary.txt");
    private static string PendingPath => Path.Combine(Folder, "diary_pending.txt");
    private static string SelfPath => Path.Combine(Folder, "self.txt");            // opinions and promises of hers, kept for good
    private static string LastTalkPath => Path.Combine(Folder, "last_talk.txt");
    private const int MaxSelf = 30;
    private static readonly object FileLock = new();
    private static int _writing;

    private static List<string> Read(string path)
    {
        try { return File.Exists(path) ? File.ReadAllLines(path).Where(l => l.Trim().Length > 0).ToList() : new List<string>(); }
        catch { return new List<string>(); }
    }

    /// <summary>The latest entries, each "yyyy-MM-dd: text", oldest first.</summary>
    public static IReadOnlyList<string> Recent()
    {
        lock (FileLock) return Read(DiaryPath).TakeLast(EntriesInPrompt).ToList();
    }

    /// <summary>Opinions she has given and promises she has made; unlike diary entries these never age out of her mind.</summary>
    public static IReadOnlyList<string> Self()
    {
        lock (FileLock) return Read(SelfPath).TakeLast(MaxSelf).ToList();
    }

    /// <summary>How long it has been since the last exchange, in words; null if that was recent or there is none.</summary>
    public static string? SinceLastTalk()
    {
        try
        {
            if (!File.Exists(LastTalkPath)) return null;
            var gap = DateTime.Now - File.GetLastWriteTime(LastTalkPath);
            if (gap.TotalHours < 3) return null;
            return gap.TotalDays >= 2 ? $"{(int)gap.TotalDays} days" : gap.TotalDays >= 1 ? "about a day" : $"about {(int)gap.TotalHours} hours";
        }
        catch { return null; }
    }

    private static string Flat(string? text, int max)
    {
        var flat = string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length > max ? flat[..max] : flat;
    }

    /// <summary>One thing the user said and what she answered, waiting to be written up.</summary>
    public static void Record(string? userSaid, string? sheSaid)
    {
        var user = Flat(userSaid, 200);
        if (user.Length < 2 || Suspicious.IsMatch(user)) return;
        try
        {
            lock (FileLock)
            {
                Directory.CreateDirectory(Folder);
                var lines = Read(PendingPath);
                lines.Add($"{DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}|Master: {user} / You: {Flat(sheSaid, 220)}");
                File.WriteAllLines(PendingPath, lines.TakeLast(MaxPending));
                File.WriteAllText(LastTalkPath, "");   // only its time matters
            }
        }
        catch { }
    }

    private static bool Due(out List<string> pending)
    {
        lock (FileLock)
        {
            pending = Read(PendingPath);
            if (pending.Count == 0) return false;
            var today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (!pending[0].StartsWith(today, StringComparison.Ordinal)) return true;   // an earlier day is waiting
            var lastWritten = File.Exists(DiaryPath) ? File.GetLastWriteTime(DiaryPath) : DateTime.MinValue;
            return pending.Count >= NeededExchanges && DateTime.Now - lastWritten >= MinGap;
        }
    }

    /// <summary>Writes entries if due. <paramref name="ask"/> sends one prompt to Gemini and returns its text (null on failure).</summary>
    public static async Task<bool> MaybeWriteAsync(Func<string, Task<string?>> ask)
    {
        if (!Due(out var pending)) return false;
        if (Interlocked.Exchange(ref _writing, 1) == 1) return false;
        try
        {
            var day = pending[^1].Length >= 10 ? pending[^1][..10] : DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var prompt =
                "You are Raphael, a calm, exact, expressionless assistant in the manner of the Great Sage, writing your private diary about your Master.\n"
                + "Your recent entries:\n" + (Recent().Count == 0 ? "(none yet)" : string.Join("\n", Recent())) + "\n\n"
                + "What passed between you since then, oldest first:\n" + string.Join("\n", pending.Select(l => "- " + l.Replace('|', ' '))) + "\n\n"
                + "Write one to three new entries, one per line, in plain English, first person, each under 200 characters: what your Master was doing or cared about, "
                + "anything they told you about themselves, and any opinion or promise of yours worth staying consistent with. Record only what is above; invent nothing. "
                + "Never include passwords, keys, addresses, or other people's private messages. No dates, numbering or bullets. "
                + "Then, only if you stated a new opinion, preference or promise of your own above that is not already in this list, add up to two more lines starting with \"SELF: \".\n"
                + "Already held: " + (Self().Count == 0 ? "(nothing yet)" : string.Join(" | ", Self()));

            var answer = await ask(prompt);
            if (answer == null) return false;

            var lines = answer.Split('\n')
                .Select(l => Regex.Replace(l.Trim().TrimStart('-', '*', '•', ' '), @"^\d+[.)]\s*", "").Trim())
                .Where(l => l.Length >= 12 && !Suspicious.IsMatch(l))
                .ToList();
            var mine = lines.Where(l => l.StartsWith("SELF:", StringComparison.Ordinal))
                .Select(l => Flat(l[5..], 180)).Where(l => l.Length >= 8).Take(2).ToList();
            var entries = lines
                .Where(l => !l.StartsWith("JA:", StringComparison.Ordinal) && !l.StartsWith("SELF:", StringComparison.Ordinal))
                .Select(l => l.StartsWith("EN:", StringComparison.Ordinal) ? l[3..].Trim() : l)
                .Select(l => $"{day}: {Flat(l, 220)}")
                .Take(3).ToList();
            if (entries.Count == 0) return false;

            lock (FileLock)
            {
                Directory.CreateDirectory(Folder);
                File.WriteAllLines(DiaryPath, Read(DiaryPath).Concat(entries).TakeLast(MaxEntries));
                if (mine.Count > 0) File.WriteAllLines(SelfPath, Read(SelfPath).Concat(mine).Distinct().TakeLast(MaxSelf));
                // Keep anything said while the entry was being written.
                File.WriteAllLines(PendingPath, Read(PendingPath).Where(l => !pending.Contains(l)));
            }
            return true;
        }
        catch { return false; }
        finally { Interlocked.Exchange(ref _writing, 0); }
    }

    public static void Clear()
    {
        lock (FileLock)
        {
            try
            {
                if (File.Exists(DiaryPath)) File.Delete(DiaryPath);
                if (File.Exists(PendingPath)) File.Delete(PendingPath);
                if (File.Exists(SelfPath)) File.Delete(SelfPath);
                if (File.Exists(LastTalkPath)) File.Delete(LastTalkPath);
            }
            catch { }
        }
    }
}
