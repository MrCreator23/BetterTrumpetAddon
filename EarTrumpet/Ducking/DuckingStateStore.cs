using EarTrumpet.DataModel.Storage;
using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace EarTrumpet.Ducking
{
    /// <summary>
    /// Keeps the original volumes of ducked sessions on disk, so the next start can
    /// restore them if BetterTrumpet crashed or was killed while ducking.
    /// Installed builds write to %APPDATA%\BetterTrumpet (next to the logs), portable builds to .\config.
    /// </summary>
    public sealed class DuckingStateStore
    {
        private const string FileName = "ducking-state.json";
        private readonly string _path;

        public DuckingStateStore()
            : this(GetDefaultPath())
        {
        }

        public DuckingStateStore(string path)
        {
            _path = path;
        }

        public string FilePath => _path;

        public DuckingState Load()
        {
            try
            {
                if (!File.Exists(_path))
                {
                    return null;
                }

                var json = File.ReadAllText(_path, Encoding.UTF8);
                return Newtonsoft.Json.JsonConvert.DeserializeObject<DuckingState>(json);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"DuckingStateStore Load failed: {ex.Message}");
                return null;
            }
        }

        public void Save(DuckingState state)
        {
            try
            {
                if (state == null || state.IsEmpty)
                {
                    if (File.Exists(_path))
                    {
                        File.Delete(_path);
                    }

                    return;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(_path));
                var json = Newtonsoft.Json.JsonConvert.SerializeObject(state, Newtonsoft.Json.Formatting.Indented);

                // Write-then-replace, so a crash mid-write never leaves a truncated file.
                var temp = _path + ".tmp";
                File.WriteAllText(temp, json, Encoding.UTF8);
                File.Copy(temp, _path, overwrite: true);
                File.Delete(temp);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"DuckingStateStore Save failed: {ex.Message}");
            }
        }

        private static string GetDefaultPath()
        {
            if (StorageFactory.IsPortableMode)
            {
                var exeDir = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
                return Path.Combine(exeDir, "config", FileName);
            }

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "BetterTrumpet",
                FileName);
        }
    }
}
