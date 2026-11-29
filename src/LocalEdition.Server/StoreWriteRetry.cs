namespace LocalEdition.Server;

// Thrown only when Windows refused to replace a save file (another process holds it open,
// e.g. an antivirus scan, a backup tool or a manual copy) and the file is still the previous
// snapshot. Nothing was replaced and the open store keeps its previous state, so only the
// write that hit it fails; the host keeps serving.
public sealed class StoreWriteUnavailableException(string path, Exception inner)
    : IOException($"Save file replacement was refused and nothing was replaced: {path}", inner)
{
    public string SavePath { get; } = path;
}

internal static class StoreWriteRetry
{
    // About two seconds in total, so short antivirus or indexer opens clear without a visible failure.
    private static readonly int[] DelaysMs = [25, 50, 100, 200, 300, 400, 450, 475];

    // Replaces a whole save in one step. Exhausted retries raise StoreWriteUnavailableException.
    internal static void Replace(string path, Action replace)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                replace();
                return;
            }
            catch (Exception error) when (IsRefused(error) && File.Exists(path))
            {
                if (attempt == DelaysMs.Length) throw new StoreWriteUnavailableException(path, error);
                Thread.Sleep(DelaysMs[attempt]);
            }
        }
    }

    // One step of an already published cross-store batch. Other files of the batch may already be
    // replaced, so exhausted retries rethrow the original error and the batch stays pending recovery.
    internal static void ContinueBatch(Action step)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                step();
                return;
            }
            catch (Exception error) when (IsRefused(error) && attempt < DelaysMs.Length)
            {
                Thread.Sleep(DelaysMs[attempt]);
            }
        }
    }

    // Background settlement: a refused save write skips only this tick; the next tick settles again.
    // Every other failure still propagates to the host as before.
    internal static void Tick(ILogger logger, string worker, Action tick)
    {
        try { tick(); }
        catch (StoreWriteUnavailableException error)
        {
            logger.LogError(error, "{Worker} skipped one tick because the save write was refused; store unchanged, settles again next tick", worker);
        }
    }

    // ERROR_SHARING_VIOLATION (32), ERROR_LOCK_VIOLATION (33) and ERROR_UNABLE_TO_REMOVE_REPLACED (1175)
    // surface as IOException; MoveFileEx over a file opened without delete sharing reports access denied.
    private static bool IsRefused(Exception error) => error switch
    {
        UnauthorizedAccessException => true,
        IOException io when (io.HResult & 0xFFFF) is 32 or 33 or 1175 => true,
        _ => false
    };
}
