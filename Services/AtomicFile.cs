using System.Text.Json;

namespace QuickTranslate.Services;

internal static class AtomicFile
{
    public static void WriteAllText(string path, string content) =>
        WriteAtomically(path, temporaryPath => File.WriteAllText(temporaryPath, content));

    public static void WriteJson<T>(string path, T value, JsonSerializerOptions? options = null) =>
        WriteAtomically(path, temporaryPath =>
        {
            using var stream = File.Create(temporaryPath);
            JsonSerializer.Serialize(stream, value, options);
        });

    private static void WriteAtomically(string path, Action<string> write)
    {
        var directory = Path.GetDirectoryName(path)
            ?? throw new ArgumentException("文件路径必须包含目录。", nameof(path));
        Directory.CreateDirectory(directory);

        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            write(temporaryPath);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
