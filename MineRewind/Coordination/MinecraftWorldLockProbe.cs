namespace MineRewind;

internal enum WorldLockState { Released, InUse, Unknown }

internal sealed record WorldLockProbeResult(WorldLockState State, string LockPath, Exception? Error = null)
{
    public string? ExceptionType => Error?.GetType().FullName;
    public string? HResult => Error is null ? null : $"0x{Error.HResult:X8}";
    public string? Message => Error?.Message;
}

internal static class MinecraftWorldLockProbe
{
    internal static WorldLockProbeResult Inspect(string worldPath, Func<string, Stream>? open = null)
        => InspectFile(worldPath, "session.lock", open);

    internal static WorldLockProbeResult InspectBedrock(string worldPath)
        => InspectFile(Path.Combine(worldPath, "db"), "LOCK", null, rejectLinks: true);

    // A missing lock is only meaningful if its containing directory still exists.
    private static WorldLockProbeResult InspectFile(string directory, string fileName, Func<string, Stream>? open, bool rejectLinks = false)
    {
        var lockPath = Path.Combine(directory, fileName);
        try
        {
            if (rejectLinks && ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0
                || (File.GetAttributes(lockPath) & FileAttributes.ReparsePoint) != 0))
                return new(WorldLockState.Unknown, lockPath);
            using var stream = open is null
                ? new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.None) : open(lockPath);
            return new(WorldLockState.Released, lockPath);
        }
        catch (FileNotFoundException ex)
        {
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.Directory) == 0)
                    return new(WorldLockState.Unknown, lockPath, ex);
                return new(WorldLockState.Released, lockPath);
            }
            catch (Exception rootError) when (rootError is IOException or UnauthorizedAccessException)
            { return new(WorldLockState.Unknown, lockPath, rootError); }
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
        { return new(WorldLockState.InUse, lockPath, ex); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return new(WorldLockState.Unknown, lockPath, ex); }
    }
}
