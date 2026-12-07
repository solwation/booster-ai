/// <summary>
/// Deletes a test's temporary folder. A view-model start or save can still be finishing on a thread-pool thread when a
/// test ends (a fire-and-forget start saves the config after its last observable effect), and on Windows a file that
/// is open, such as config.json.tmp, cannot be deleted (#400). The delete is retried briefly and fails clearly with the
/// files that remain.
/// </summary>
internal static class TestFolder
{
    public static void Delete(string root)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (DateTime.UtcNow < deadline) { Thread.Sleep(50); continue; }
                var left = Directory.Exists(root) ? string.Join(", ", Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) : "";
                throw new IOException($"The test folder {root} could not be deleted after 10 s: {e.Message} Left: {left}", e);
            }
        }
    }
}
