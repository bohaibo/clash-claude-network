namespace NetworkManager.Core;

// Preserve the destination through sharing violations. The caller retains ownership of staging files.
public static class AtomicReplacement
{
    public static void Retry(Action move, Action<int>? delay = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { move(); return; }
            catch (Exception error) when (attempt < 4 && (error is UnauthorizedAccessException ||
                error is IOException && (error.HResult & 0xffff) is 5 or 32 or 33))
            {
                (delay ?? Thread.Sleep)(50 << attempt);
            }
        }
    }
}
