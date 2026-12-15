using Shiny;
namespace SentenceStudio.Abstractions;

/// <summary>
/// The app's files without MAUI Essentials: package files are the prompt templates embedded in Core
/// (Resources/Raw, logical name "Raw/&lt;file&gt;"), and app data lives in LocalApplicationData/SentenceStudio
/// (the same folder the heads keep the database in).
/// </summary>
[Singleton(Type = typeof(IFileSystemService), TryAdd = true)]
public class EmbeddedFileSystemService : IFileSystemService
{
    public string AppDataDirectory
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SentenceStudio");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public Task<Stream> OpenAppPackageFileAsync(string filename)
    {
        var name = "Raw/" + filename.Replace('\\', '/').TrimStart('/');
        var stream = typeof(EmbeddedFileSystemService).Assembly.GetManifestResourceStream(name)
            ?? throw new FileNotFoundException($"'{filename}' is not an embedded package file of SentenceStudio.Core.", filename);
        return Task.FromResult(stream);
    }
}
