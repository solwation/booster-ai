/// <summary>
/// Takes a tabN.term control file the way bs_pty does (read it, then delete it), tolerating Windows sharing violations (#587):
/// the app's writer may still have the file open for an instant, so a read or delete that hits an IOException is retried
/// briefly. The file is opened with FileShare.ReadWrite | Delete. Nothing is lost: the app only creates the file while it is
/// absent, so a file that could not be taken yet is simply taken on the next try.
/// </summary>
internal static class ControlFileTaker
{
    /// <summary>The lines of the file, which is then deleted; null when there is no file (or it vanished).</summary>
    public static List<string>? Take(string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var lines = new List<string>();
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream))
                    while (reader.ReadLine() is { } line) lines.Add(line);
                File.Delete(path);
                return lines;
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (DateTime.UtcNow >= deadline) throw new IOException($"{path} could not be taken after 5 s: {e.Message}", e);
                Thread.Sleep(5);
            }
        }
    }
}
