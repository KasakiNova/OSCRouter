using System.Text.Json;

namespace OscRouter;

internal readonly record struct ConfigLocation(string FileName, string? Import = null)
{
    public static ConfigLocation Resolve(string programDirectory, string localDirectory)
    {
        string portable = Path.GetFullPath(Path.Combine(programDirectory, "router.json"));
        string? import = null;
        try
        {
            // Saving replaces the file by rename. A write handle here would race another launch reading it.
            if ((File.GetAttributes(portable) & FileAttributes.ReadOnly) == 0)
            {
                using var probe = new FileStream(portable + $".{Guid.NewGuid():N}.tmp", FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
                return new(portable);
            }
            import = portable;
        }
        catch (FileNotFoundException) { }
        catch (UnauthorizedAccessException) { import = portable; }
        if (string.IsNullOrWhiteSpace(localDirectory)) throw new IOException("找不到本地应用数据目录。");
        return new(Path.GetFullPath(Path.Combine(localDirectory, "OscRouter", "router.json")), import);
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

    public Router? OpenRouter(Func<string, bool> confirmReset)
    {
        try { return new Router(Settings.Load(FileName)); }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            if (!confirmReset(error.Message)) return null;
            File.Move(FileName, $"{FileName}.corrupt.{DateTime.UtcNow:yyyyMMddHHmmssfffffff}");
            var defaults = Settings.Load(FileName);
            defaults.Save(FileName);
            return new Router(defaults);
        }
    }
}
