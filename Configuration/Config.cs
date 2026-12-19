using System.IO;
using System.Text.Json;
namespace Quaver.Steam.Deploy.Configuration
{
    public class Config
    {
        private static string ConfigPath { get; set; }

        /// <summary>
        ///     Steam Username
        /// </summary>
        public string SteamUsername { get; set; } = "";
        
        /// <summary>
        ///     Steam Password
        /// </summary>
        public string SteamPassword { get; set; } = "";
        
        /// <summary>
        ///     SSH URL of the repository
        /// </summary>
        public string Repository { get; set; } = "git@github.com:Quaver/Quaver.git";

        /// <summary>
        ///     When true, skips cloning and builds directly from <see cref="LocalRepositoryPath"/> for testing.
        /// </summary>
        public bool UseLocalRepository { get; set; }

        /// <summary>
        ///     Path to a local Quaver checkout used when <see cref="UseLocalRepository"/> is true.
        /// </summary>
        public string LocalRepositoryPath { get; set; } = "";
        
        /// <summary>
        ///     .NET Framework
        /// </summary>
        public string NetFramework { get; set; } = "net8.0";
        
        /// <summary>
        ///     .NET Framework
        /// </summary>
        public string NetConfiguration { get; set; } = "Public";
        
        /// <summary>
        ///     Path to .NET Reactor runnable
        /// </summary>
        public string NetReactor { get; set; } = "";
        
        /// <summary>
        ///     Quaver API JWT
        /// </summary>
        public string QuaverApijwt { get; set; } = "";
        
        /// <summary>
        ///     Whether or not the script will deploy the builds to Steam
        /// </summary>
        public bool DeployToSteam { get; set; }
        
        /// <summary>
        ///     Run .NET Reactor
        /// </summary>
        public bool RunReactor { get; set; }

        /// <summary>
        ///     Optional path to a macOS app icon file (.icon, .icns, .png, or .ico).
        /// </summary>
        public string MacAppIconPath { get; set; } = "";
        
        /// <summary>
        ///     The path of the config file.
        /// </summary>
        public static string Path => ConfigPath ?? System.IO.Path.Combine(Directory.GetCurrentDirectory(), "config.json");

        /// <summary>
        ///     Deserializes the config into an object.
        /// </summary>
        /// <returns></returns>
        public static Config Deserialize(string path = null)
        {
            ConfigPath = path ?? Path;

            // If the file doesn't exist, then we'll want to create the file, then throw a FileNotFoundException
            if (!File.Exists(ConfigPath))
            {
                var config = new Config();
                config.Save();

                throw new FileNotFoundException($"config.json file was not found at {ConfigPath}. A template has been created for you.");
            }

            Config parsedConfig;

            // Deserialize it if it already exists.
            using (var fileStream = File.OpenRead(ConfigPath))
            {
                parsedConfig = JsonSerializer.Deserialize<Config>(fileStream);
            }

            // Do an initial save on the config.
            parsedConfig.Save();

            return parsedConfig;
        }
        
        /// <summary>
        ///     Saves the configuration
        /// </summary>
        private void Save()
        {
            using (var sw = new StreamWriter(Path))
            {
                var options = new JsonSerializerOptions
                {
                    WriteIndented = true
                };
                var output = JsonSerializer.Serialize(this, options);
                sw.Write(output);
            }
        }
    }
}
