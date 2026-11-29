namespace LingCat_Desktop.Services;

internal static class SingleInstance
{
    public static FileStream? TryAcquire()
    {
        // Use a fixed per-user location, independent of --data-dir and the executable path.
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root))
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        var directory = Path.Combine(root, "LingCat");
        Directory.CreateDirectory(directory);

        try
        {
            // Keep the file in place: deleting it would let another Unix process lock a different inode.
            // The OS releases the exclusive handle when the process exits, including after a crash.
            return new FileStream(Path.Combine(directory, "desktop.instance.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 32 or 33 or 35)
        {
            // Unix EAGAIN/EWOULDBLOCK, or Windows sharing/lock violation.
            return null;
        }
    }
}
