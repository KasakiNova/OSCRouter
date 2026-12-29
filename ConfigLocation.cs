using System.Text.Json;

namespace OscRouter;

internal readonly record struct ConfigLocation(string FileName, string? Import = null)
{
    internal static bool IsWriteProtected(IOException error) =>
        error.HResult == unchecked((int)0x80070013); // HRESULT_FROM_WIN32(ERROR_WRITE_PROTECT)

    public static ConfigLocation Resolve(string programDirectory, string localDirectory)
    {
        string portable = Path.GetFullPath(Path.Combine(programDirectory, "router.json"));
        FileAttributes? attributes;
        try { attributes = File.GetAttributes(portable); }
        catch (FileNotFoundException) { attributes = null; }
        if (attributes.HasValue && (attributes.Value & FileAttributes.ReadOnly) == 0)
        {
            // Saving replaces the file by rename. A write handle here would race another launch reading it.
            try
            {
                using var probe = new FileStream(portable + $".{Guid.NewGuid():N}.tmp", FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
                return new(portable);
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException error) when (IsWriteProtected(error)) { }
        }
        if (string.IsNullOrWhiteSpace(localDirectory)) throw new IOException("找不到本地应用数据目录。");
        return new(Path.GetFullPath(Path.Combine(localDirectory, "OscRouter", "router.json")), attributes.HasValue ? portable : null);
    }

    // Called only by the owner of the destination configuration.
    public void Migrate()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
        if (Import == null || File.Exists(FileName)) return;
        string temp = FileName + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var source = File.OpenRead(Import))
            using (var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                source.CopyTo(target);
                target.Flush(true);
            }
            File.Move(temp, FileName);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.WriteLine(ex.GetType().Name); }
        }
    }

    public async Task<Router?> OpenRouterAsync(Func<string, Task<bool>> confirmReset)
    {
        try { return new Router(Settings.Load(FileName)); }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            if (!await confirmReset(error.Message)) return null;
            File.Move(FileName, $"{FileName}.corrupt.{DateTime.UtcNow:yyyyMMddHHmmssfffffff}");
            var defaults = Settings.Load(FileName);
            defaults.Save(FileName);
            return new Router(defaults);
        }
    }
}
