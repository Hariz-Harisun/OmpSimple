namespace OmpSimple;

public sealed class QueueLease : IDisposable
{
    private FileStream? _lock;

    internal QueueLease(string path, FileStream lockStream)
    {
        Path = path;
        _lock = lockStream;
    }

    public string Path { get; }

    public void Dispose()
    {
        var lockStream = Interlocked.Exchange(ref _lock, null);
        if (lockStream is null) return;
        lockStream.Dispose();
        try { File.Delete(Path + ".claim"); }
        catch (FileNotFoundException) { }
    }
}

public sealed class QueueManager
{
    private readonly string _inputFolder;
    private readonly string _pendingFolder;

    public QueueManager(string inputFolder, string pendingFolder)
    {
        _inputFolder = Path.GetFullPath(inputFolder);
        _pendingFolder = Path.GetFullPath(pendingFolder);
        Directory.CreateDirectory(_inputFolder);
        Directory.CreateDirectory(_pendingFolder);
    }

    public IReadOnlyList<string> GetAvailableFiles()
    {
        var pending = Directory.GetFiles(_pendingFolder, "*.xlsx")
            .Where(path => !File.Exists(path + ".claim"))
            .OrderBy(File.GetLastWriteTimeUtc);
        var input = Directory.GetFiles(_inputFolder, "*.xlsx")
            .Where(path => !File.Exists(path + ".claim"))
            .OrderBy(File.GetLastWriteTimeUtc);
        return pending.Concat(input).ToArray();
    }

    public bool TryAcquire(string path, out QueueLease? lease)
    {
        lease = null;
        var fullPath = Path.GetFullPath(path);
        var claimPath = fullPath + ".claim";
        try
        {
            var stream = new FileStream(claimPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            stream.Write(BitConverter.GetBytes(Environment.ProcessId));
            stream.Flush(true);
            lease = new QueueLease(fullPath, stream);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    public int RecoverOrphanedClaims()
    {
        var recovered = 0;
        foreach (var claimPath in Directory.GetFiles(_inputFolder, "*.xlsx.claim")
                     .Concat(Directory.GetFiles(_pendingFolder, "*.xlsx.claim")))
        {
            try
            {
                using var stream = new FileStream(claimPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                stream.Dispose();
                File.Delete(claimPath);
                recovered++;
            }
            catch (IOException)
            {
                // Another processor still owns this claim.
            }
        }
        return recovered;
    }
}
