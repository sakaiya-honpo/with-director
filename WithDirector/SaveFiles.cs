using System.Globalization;
using System.Text;
using System.Text.Json;

namespace WithDirector;

internal static class SaveFiles
{
    // --data <folder>: settings and records of their own, for trying things beside the real ones
    internal static string Root { get; private set; } = Environment.GetCommandLineArgs().SkipWhile(arg => arg != "--data").Skip(1).FirstOrDefault()
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WithDirector");

    internal static string For(string save, string name) => Path.Combine(Root, "saves", save, name);

    internal static string ReadFrom(string save, string name, string previousName)
    {
        string path = For(save, name);
        return File.Exists(path) ? path : Path.Combine(Root, previousName);
    }

    internal static void EnsureManifest(Ctx.SaveIdentity save, string club)
    {
        string path = For(save.Key, "save.json");
        try
        {
            // written again when the club's name had been read wrong
            if (File.Exists(path) && JsonSerializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(path))?.GetValueOrDefault("club")?.ToString() == club) return;
            WriteText(path, JsonSerializer.Serialize(new
            {
                name = save.Name,
                careerCreated = save.Created.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                club,
                teamId = save.TeamId,
                key = save.Key,
            }, new JsonSerializerOptions { WriteIndented = true, Encoder = Game.Json.Encoder }));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Error("セーブ情報の保存：", error);
        }
    }

    internal static void WriteText(string path, string value, bool overwrite = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(value));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
