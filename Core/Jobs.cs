namespace NetVid;

public sealed record Options(string Folder, bool Audio = false, string Quality = "", string Video = "mp4",
    string Sound = "mp3", string AudioQuality = "0", bool Archive = true, bool Subs = false, bool Thumbnail = false,
    bool Open = true, bool Collection = false, string Items = "", bool Subfolder = false, string Rate = "", int Parallel = 1);
public sealed record Job(Uri Url, Options Options);
public sealed record Engine(string Yt, string Ffmpeg, string Deno);

public sealed class Jobs(Func<Job, CancellationToken, Task> run)
{
    private readonly List<Entry> entries = [];
    private bool ready;
    public sealed class Entry(Job job)
    {
        public Job Job { get; } = job;
        public CancellationTokenSource Cancellation { get; } = new();
        public bool Started { get; internal set; }
    }

    // The owner calls these methods from the UI synchronization context.
    public Entry Add(Job job)
    {
        var entry = new Entry(job);
        entries.Add(entry);
        Pump();
        return entry;
    }

    public void Ready()
    {
        ready = true;
        Pump();
    }

    public void Cancel(Entry entry)
    {
        if (!entries.Contains(entry)) return;
        entry.Cancellation.Cancel();
        if (!entry.Started)
        {
            entries.Remove(entry);
            entry.Cancellation.Dispose();
        }
    }

    public void CancelAll()
    {
        foreach (var entry in entries.ToArray()) Cancel(entry);
    }

    private void Pump()
    {
        if (!ready) return;
        var active = entries.Count(e => e.Started);
        foreach (var entry in entries.Where(e => !e.Started).ToArray())
        {
            if (active >= Math.Clamp(entry.Job.Options.Parallel, 1, 4)) break;
            entry.Started = true;
            active++;
            _ = RunAsync(entry);
        }
    }

    private async Task RunAsync(Entry entry)
    {
        try
        {
            await Task.Yield();
            await run(entry.Job, entry.Cancellation.Token);
        }
        finally
        {
            entries.Remove(entry);
            entry.Cancellation.Dispose();
            Pump();
        }
    }
}
