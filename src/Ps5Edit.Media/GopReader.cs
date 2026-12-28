using Ps5Edit.Core.Webm;

namespace Ps5Edit.Media;

/// <summary>Reads GOPs ahead of the decoder on the thread pool. Used by one thread; it owns the GOPs it returns.</summary>
internal sealed class GopReader : IDisposable
{
    private readonly Dictionary<(WebmFile, int), Task<Gop>> _reads = [];

    /// <summary>Starts reading what is new in the list and gives back the memory of everything not in it.</summary>
    public void Want(IReadOnlyCollection<(WebmFile File, int Gop)> wanted)
    {
        foreach (var key in _reads.Keys.Where(k => !wanted.Contains(k)).ToList())
        {
            Discard(_reads[key]);
            _reads.Remove(key);
        }
        foreach (var key in wanted)
            if (!_reads.ContainsKey(key)) _reads[key] = Task.Run(() => key.File.ReadGop(key.Gop));
    }

    /// <summary>Waits for a GOP. It stays valid until a later <see cref="Want"/> leaves it out.</summary>
    public Gop Get(WebmFile file, int gop)
    {
        if (!_reads.TryGetValue((file, gop), out var read)) _reads[(file, gop)] = read = Task.Run(() => file.ReadGop(gop));
        try { return read.GetAwaiter().GetResult(); }
        catch { _reads.Remove((file, gop)); throw; }   // so that a later attempt reads again
    }

    private static void Discard(Task<Gop> read) => read.ContinueWith(t =>
    {
        if (t.IsCompletedSuccessfully) t.Result.Dispose();
        else _ = t.Exception;   // observed: the file may have been closed meanwhile
    }, TaskScheduler.Default);

    public void Dispose() => Want([]);
}
