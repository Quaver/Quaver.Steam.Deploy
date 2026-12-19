using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Formats.Tar;
using Quaver.Steam.Deploy.Configuration;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Xml.Linq;

namespace Quaver.Steam.Deploy
{
    internal static class Program
    {
        private static readonly string CurrentDirectory = AppContext.BaseDirectory;

        private static string CompiledBuildPath => Path.Combine(CurrentDirectory, "build");

        private static string BuildLogsPath => Path.Combine(CurrentDirectory, "logs");

        private static string SourceCodePath => Configuration?.UseLocalRepository == true
            ? ResolveLocalRepositoryPath()
            : Path.Combine(CurrentDirectory, "quaver");

        private static string ClientProjectPath => Path.Combine(SourceCodePath, "Quaver", "Quaver.csproj");

        private static string SteamCmdPath => Path.Combine(CurrentDirectory, "steamcmd");

        private const double IconPaddingScale = 0.85;

        private static string Version { get; set; }

        private static string RepoBranch { get; set; }

        private static Config Configuration { get; set; }

        private static List<GameBuild> GameBuilds { get; set; } = new();

        private static string[] Platforms => new[] { "win-x64", "linux-x64", "osx-arm64" };

        private static string[] DeployPlatforms => Platforms;

        /// <summary>
        /// </summary>
        /// <param name="args"></param>
        static void Main(string[] args)
        {
            Directory.SetCurrentDirectory(CurrentDirectory);
            Configuration = Config.Deserialize(Path.Combine(CurrentDirectory, "config.json"));
            SetupSteamCMD();
            CleanUp();
            GameVersion();
            Branch();
            CloneProject();
            BuildProject();

            if (Configuration.UseLocalRepository)
            {
                Console.WriteLine("UseLocalRepository is enabled; skipping ObfuscateClient, HashProject, SubmitHashes, and Deploy.");
                MacAppPackager.Package(CurrentDirectory, CompiledBuildPath, SourceCodePath, Version, Configuration);
            }
            else
            {
                ObfuscateClient();
                HashProject();
                MacAppPackager.Package(CurrentDirectory, CompiledBuildPath, SourceCodePath, Version, Configuration);
                SubmitHashes();
                Deploy();
            }

            // Avoid closing console
            Console.WriteLine("Press any key to close");
            Console.ReadLine();
        }

        private static void CleanUp()
        {
            if (Configuration.UseLocalRepository)
            {
                Console.WriteLine($"Using local repository at {SourceCodePath}; skipping source cleanup.");
            }
            else
            {
                // Delete source code
                DeleteAndCreate(SourceCodePath);
            }

            // Delete builds
            DeleteAndCreate(CompiledBuildPath);
            // Delete app_build.vdf
            var appBuildPath = Path.Combine(CurrentDirectory, "Scripts", "app_build.vdf");
            if (File.Exists(appBuildPath))
                File.Delete(appBuildPath);
        }

        private static string ResolveLocalRepositoryPath()
        {
            if (string.IsNullOrWhiteSpace(Configuration.LocalRepositoryPath))
                throw new InvalidOperationException("UseLocalRepository is true, but LocalRepositoryPath is empty in config.json.");

            var resolvedPath = Path.IsPathRooted(Configuration.LocalRepositoryPath)
                ? Path.GetFullPath(Configuration.LocalRepositoryPath)
                : Path.GetFullPath(Path.Combine(CurrentDirectory, Configuration.LocalRepositoryPath));

            if (!Directory.Exists(resolvedPath))
                throw new DirectoryNotFoundException($"LocalRepositoryPath does not exist: {resolvedPath}");

            var projectPath = Path.Combine(resolvedPath, "Quaver", "Quaver.csproj");
            if (!File.Exists(projectPath))
                throw new FileNotFoundException($"Could not find Quaver.csproj inside LocalRepositoryPath: {projectPath}", projectPath);

            return resolvedPath;
        }

        private static void DeleteAndCreate(string path)
        {
            if (Directory.Exists(path))
            {
                // This resolves not allowing us to delete git
                var directory = new DirectoryInfo(path) { Attributes = FileAttributes.Normal };

                foreach (var info in directory.GetFileSystemInfos("*", SearchOption.AllDirectories))
                {
                    info.Attributes = FileAttributes.Normal;
                }
                
                Directory.Delete(path, true);
            }

            if (path != null) Directory.CreateDirectory(path);
        }

        private static void GameVersion()
        {
            Console.Write("Enter a version number for the client (e.g. 1.5.1.1): ");

            while (string.IsNullOrEmpty(Version))
                Version = Console.ReadLine();
        }

        private static void Branch()
        {
            if (Configuration.UseLocalRepository)
            {
                Console.WriteLine("UseLocalRepository is enabled; skipping branch prompt.");
                return;
            }

            Console.Write("Enter which branch we are building: ");

            while (string.IsNullOrEmpty(RepoBranch))
                RepoBranch = Console.ReadLine();
        }

        private static void CloneProject()
        {
            if (Configuration.UseLocalRepository)
            {
                Console.WriteLine($"Skipping clone; using local repository: {SourceCodePath}");
                return;
            }

            var scriptContent =
                $"git clone --recurse-submodules -b {RepoBranch} --single-branch {Configuration.Repository} {SourceCodePath}";
            
            RunCommandInNewTerminal(scriptContent);
            
            Console.WriteLine("Press enter when it finishes to continue!");
            Console.ReadLine();
        }

        private static void BuildProject()
        {
            // Update project version only for freshly cloned repos so local checkouts stay clean
            // Temporary fix until we ship Monogame dll instead of submodule
            if (!Configuration.UseLocalRepository)
                UpdateProjectVersion(ClientProjectPath, Version);
            PrepareMacAppIcons();
            Directory.CreateDirectory(BuildLogsPath);

            foreach (var platform in Platforms)
            {
                var logFilePath = Path.Combine(BuildLogsPath, $"build-{platform}.log");
                Console.WriteLine($"Starting compiling {platform}! Log file: {logFilePath}");
                var dir = Path.Combine(CompiledBuildPath, $"content-{platform}");

                var publishArgs = new List<string>
                {
                    "publish",
                    ClientProjectPath,
                    "-f",
                    Configuration.NetFramework,
                    "-r",
                    platform,
                    "-c",
                    Configuration.NetConfiguration,
                    "-o",
                    dir,
                    // "-p:PublishSingleFile=true",
                    "--self-contained",
                    "-clp:ErrorsOnly"
                };

                if (Configuration.UseLocalRepository)
                    publishArgs.Add($"-p:Version={Version}");

                var succeeded = RunCommand("dotnet", publishArgs, true, logFilePath);

                if (!succeeded)
                    throw new InvalidOperationException($"Failed to compile {platform}. See the full build log at: {logFilePath}");

                Console.WriteLine($"Finished compiling {platform}. Full log saved to: {logFilePath}");
            }

            Console.WriteLine("Successfully finished compiling for all platforms!");
        }

        private static void PrepareMacAppIcons()
        {
            var iconsetPath = Path.Combine(CurrentDirectory, "Images", "Quaver.iconset");

            if (!Directory.Exists(iconsetPath))
            {
                Console.WriteLine($"No iconset was found at {iconsetPath}. Skipping macOS app icon preparation.");
                return;
            }

            var paddedIconsetPath = Path.Combine(CurrentDirectory, "Images", "Quaver.padded.iconset");
            CreatePaddedIconset(iconsetPath, paddedIconsetPath);
            CreatePaddedIcns(paddedIconsetPath, Path.Combine(CurrentDirectory, "Images", "Quaver.padded.icns"));
            Console.WriteLine("Prepared padded macOS app icons.");
        }

        private static void CreatePaddedIconset(string sourceIconsetPath, string paddedIconsetPath)
        {
            DeleteAndCreate(paddedIconsetPath);

            foreach (var sourcePng in Directory.EnumerateFiles(sourceIconsetPath, "*.png", SearchOption.TopDirectoryOnly))
            {
                var targetPng = Path.Combine(paddedIconsetPath, Path.GetFileName(sourcePng));
                var size = GetIconsetImageSize(sourcePng);

                if (size <= 0)
                    continue;

                CreatePaddedPng(sourcePng, targetPng, size);
            }
        }

        private static void CreatePaddedPng(string sourcePng, string targetPng, int canvasSize)
        {
            var scriptPath = Path.Combine(Path.GetTempPath(), "quaver-pad-icon.swift");
            File.WriteAllText(scriptPath, """
                                         import AppKit

                                         let sourcePath = CommandLine.arguments[1]
                                         let targetPath = CommandLine.arguments[2]
                                         let canvasSize = Double(CommandLine.arguments[3])!
                                         let scale = Double(CommandLine.arguments[4])!

                                         guard let image = NSImage(contentsOfFile: sourcePath) else {
                                             fatalError("Could not load source image")
                                         }

                                         let bitmap = NSBitmapImageRep(
                                             bitmapDataPlanes: nil,
                                             pixelsWide: Int(canvasSize),
                                             pixelsHigh: Int(canvasSize),
                                             bitsPerSample: 8,
                                             samplesPerPixel: 4,
                                             hasAlpha: true,
                                             isPlanar: false,
                                             colorSpaceName: .deviceRGB,
                                             bytesPerRow: 0,
                                             bitsPerPixel: 0)!

                                         bitmap.size = NSSize(width: canvasSize, height: canvasSize)
                                         NSGraphicsContext.saveGraphicsState()
                                         NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: bitmap)
                                         NSColor.clear.set()
                                         NSRect(x: 0, y: 0, width: canvasSize, height: canvasSize).fill()

                                         let imageSize = canvasSize * scale
                                         let origin = (canvasSize - imageSize) / 2.0
                                         image.draw(in: NSRect(x: origin, y: origin, width: imageSize, height: imageSize),
                                                    from: NSRect(x: 0, y: 0, width: image.size.width, height: image.size.height),
                                                    operation: .sourceOver,
                                                    fraction: 1.0)
                                         NSGraphicsContext.restoreGraphicsState()

                                         let data = bitmap.representation(using: .png, properties: [:])!
                                         try data.write(to: URL(fileURLWithPath: targetPath))
                                         """);

            var succeeded = RunCommand("xcrun", new[] { "swift", scriptPath, sourcePng, targetPng, canvasSize.ToString(), IconPaddingScale.ToString(System.Globalization.CultureInfo.InvariantCulture) });

            if (!succeeded)
                throw new InvalidOperationException($"Failed to create padded icon: {targetPng}");
        }

        private static void CreatePaddedIcns(string paddedIconsetPath, string paddedIcnsPath)
        {
            var succeeded = RunCommand("iconutil", new[] { "-c", "icns", paddedIconsetPath, "-o", paddedIcnsPath });

            if (!succeeded)
                throw new InvalidOperationException($"Failed to create padded macOS app icon: {paddedIcnsPath}");
        }

        private static int GetIconsetImageSize(string path)
        {
            var fileName = Path.GetFileNameWithoutExtension(path);
            var sizePart = fileName.Split('_').FirstOrDefault(part => part.Contains('x', StringComparison.OrdinalIgnoreCase));

            if (string.IsNullOrEmpty(sizePart))
                return 0;

            var dimensions = sizePart.Split('x');

            if (dimensions.Length == 0 || !int.TryParse(dimensions[0], out var size))
                return 0;

            return fileName.Contains("@2x", StringComparison.OrdinalIgnoreCase) ? size * 2 : size;
        }

        private static void ObfuscateClient()
        {
            if (!Configuration.RunReactor)
            {                
                Console.WriteLine("Obfuscating client is disabled in the config file. Skipping...");
                return;
            }
            
            Console.WriteLine("Starting obfuscating client");
            var contentPath = Path.Combine(CompiledBuildPath, "content-osx-arm64");
            var quaverDll = Path.Combine(contentPath, "Quaver.dll");
            var quaverServerClientDll = Path.Combine(contentPath, "Quaver.Server.Client.dll");

            var commandline =
                $"-licensed -file {quaverDll} -files {quaverServerClientDll} -antitamp 1 -anti_debug 1 -hide_calls 1 -control_flow 1 -flow_level 9 -mapping_file 1";

            if (!RunCommand(Configuration.NetReactor, commandline))
                throw new InvalidOperationException("Failed to obfuscate client for osx. See the .NET Reactor output above.");

            var protectedQuaverServerClientDll =
                Path.Combine(contentPath, "Quaver.Server.Client_Secure", "Quaver.Server.Client.dll");

            foreach (var platform in DeployPlatforms)
            {
                var platformContentPath = Path.Combine(CompiledBuildPath, $"content-{platform}");
                File.Copy(protectedQuaverServerClientDll, Path.Combine(platformContentPath, "Quaver.Server.Client.dll"), true);
                DeleteFileIfExists(Path.Combine(platformContentPath, "Quaver.Server.Client.pdb"));
            }

            DeleteReactorOutputFolders(contentPath);
            
            Console.WriteLine("Finished obfuscating");
        }

        private static void DeleteReactorOutputFolders(string contentPath)
        {
            DeleteDirectoryIfExists(Path.Combine(contentPath, "Quaver_Secure"));
            DeleteDirectoryIfExists(Path.Combine(contentPath, "Quaver.Server.Client_Secure"));
        }

        private static void DeleteDirectoryIfExists(string path)
        {
            if (Directory.Exists(path))
                Directory.Delete(path, true);
        }

        private static void DeleteFileIfExists(string path)
        {
            if (File.Exists(path))
                File.Delete(path);
        }

        private static void HashProject()
        {
            foreach (var platform in DeployPlatforms)
            {
                var gameBuild = new GameBuild
                {
                    Platform = platform,
                    Name = Version,
                    QuaverSharedMd5 = GetHash(Path.Combine(CompiledBuildPath, $"content-{platform}", "Quaver.Shared.dll")),
                    QuaverApiMd5 = GetHash(Path.Combine(CompiledBuildPath, $"content-{platform}", "Quaver.API.dll")),
                    QuaverServerClientMd5 = GetHash(Path.Combine(CompiledBuildPath, $"content-{platform}", "Quaver.Server.Client.dll"))
                };
                GameBuilds.Add(gameBuild);
            }
        }

        private static string GetHash(string path)
        {
            using var md5 = MD5.Create();
            using var stream = File.OpenRead(path);
            var hash = md5.ComputeHash(stream);
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }

        private static void SubmitHashes()
        {
            Console.WriteLine("Submitting hashes");
            
            if(!Configuration.DeployToSteam)
            {
                Console.WriteLine("Deploying to Steam is disabled in the config file. Skipping...");
                return;
            }
            
            var submittedHashes =
                new Dictionary<(string QuaverSharedMd5, string QuaverApiMd5, string QuaverServerClientMd5), string>();

            foreach (var gameBuild in GameBuilds)
            {
                if (submittedHashes.TryGetValue(gameBuild.Hashes, out var matchingPlatform))
                {
                    Console.WriteLine(
                        $"Skipping hash submission for {gameBuild.Platform}: all hashes match {matchingPlatform}.");
                    continue;
                }

                Console.WriteLine($"{gameBuild.Platform}: {gameBuild}");

                if (gameBuild.SendBuild(Configuration.QuaverApijwt))
                    submittedHashes.Add(gameBuild.Hashes, gameBuild.Platform);
            }
        }

        private static void Deploy()
        {
            if(!Configuration.DeployToSteam)
            {
                Console.WriteLine("Deploying to Steam is disabled in the config file. Skipping...");
                return;
            }
            
            // Create app_build.vdf
            var scriptsPath = Path.Combine(CurrentDirectory, "Scripts");
            var appBuildPath = Path.Combine(scriptsPath, "app_build.vdf");
            var appBuildTemplate = File.ReadAllText(Path.Combine(scriptsPath, "app_build.template.vdf"));
            var appBuild = CreateAppBuild(appBuildTemplate, Version);
            File.Create(appBuildPath).Dispose();
            File.WriteAllText(appBuildPath, appBuild);
            
            Console.Write("Enter Steam Two Factor Authentication Code: ");
            var code = Console.ReadLine();
            Console.WriteLine("Deploying to Steam...");
            
            // Deploy to Steam
            RunCommand(Path.Combine(SteamCmdPath, GetSteamCmdExecutableName()), new[]
            {
                "+login",
                Configuration.SteamUsername,
                Configuration.SteamPassword,
                code,
                "+run_app_build_http",
                appBuildPath,
                "+quit"
            }, true);

            Console.WriteLine("Finished deploying!");
        }

        private static string CreateAppBuild(string template, string version)
        {
            return template.Replace("{build_desc}", version);
        }

        private static string GetSteamCmdExecutableName()
        {
            return RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "steamcmd.exe" : "steamcmd.sh";
        }

        private static (string Url, string ArchiveName, bool IsZip) GetSteamCmdPackage()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return ("https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip", "steamcmd.zip", true);

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                return ("https://steamcdn-a.akamaihd.net/client/installer/steamcmd_osx.tar.gz", "steamcmd_osx.tar.gz", false);

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                return ("https://steamcdn-a.akamaihd.net/client/installer/steamcmd_linux.tar.gz", "steamcmd_linux.tar.gz", false);

            throw new PlatformNotSupportedException("SteamCMD is only supported on Windows, macOS, and Linux.");
        }

        private static bool RunCommand(string command, string args, bool showOutput = true, string logFilePath = null)
        {
            var processStartInfo = new ProcessStartInfo(command, args)
            {
                WorkingDirectory = CurrentDirectory,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            return RunProcess(processStartInfo, showOutput, logFilePath);
        }

        private static bool RunCommand(string command, IEnumerable<string> args, bool showOutput = true, string logFilePath = null)
        {
            var processStartInfo = new ProcessStartInfo(command)
            {
                WorkingDirectory = CurrentDirectory,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            foreach (var arg in args)
                processStartInfo.ArgumentList.Add(arg);

            return RunProcess(processStartInfo, showOutput, logFilePath);
        }

        private static bool RunProcess(ProcessStartInfo processStartInfo, bool showOutput, string logFilePath = null)
        {
            StreamWriter logWriter = null;

            if (!string.IsNullOrWhiteSpace(logFilePath))
            {
                var logDirectory = Path.GetDirectoryName(logFilePath);
                if (!string.IsNullOrEmpty(logDirectory))
                    Directory.CreateDirectory(logDirectory);

                logWriter = new StreamWriter(logFilePath, false, new UTF8Encoding(false))
                {
                    AutoFlush = true
                };

                logWriter.WriteLine($"Started: {DateTimeOffset.Now:O}");
                logWriter.WriteLine($"WorkingDirectory: {processStartInfo.WorkingDirectory}");
                logWriter.WriteLine($"Command: {FormatCommandForLog(processStartInfo)}");
                logWriter.WriteLine(new string('-', 80));
            }

            try
            {
                var outputBuilder = new StringBuilder();
                var syncRoot = new object();

                using var process = new Process { StartInfo = processStartInfo };
                using var outputWaitHandle = new ManualResetEventSlim(!processStartInfo.RedirectStandardOutput);
                using var errorWaitHandle = new ManualResetEventSlim(!processStartInfo.RedirectStandardError);

                void HandleOutputLine(DataReceivedEventArgs args, ManualResetEventSlim waitHandle)
                {
                    if (args.Data == null)
                    {
                        waitHandle.Set();
                        return;
                    }

                    lock (syncRoot)
                    {
                        outputBuilder.AppendLine(args.Data);
                        logWriter?.WriteLine(args.Data);
                    }
                }

                if (processStartInfo.RedirectStandardOutput)
                    process.OutputDataReceived += (_, args) => HandleOutputLine(args, outputWaitHandle);

                if (processStartInfo.RedirectStandardError)
                    process.ErrorDataReceived += (_, args) => HandleOutputLine(args, errorWaitHandle);

                if (!process.Start())
                {
                    logWriter?.WriteLine("Failed to start process.");
                    return false;
                }

                if (processStartInfo.RedirectStandardOutput)
                    process.BeginOutputReadLine();

                if (processStartInfo.RedirectStandardError)
                    process.BeginErrorReadLine();

                process.WaitForExit();
                outputWaitHandle.Wait();
                errorWaitHandle.Wait();

                if (logWriter != null)
                {
                    logWriter.WriteLine(new string('-', 80));
                    logWriter.WriteLine($"ExitCode: {process.ExitCode}");
                    logWriter.WriteLine($"Finished: {DateTimeOffset.Now:O}");
                }

                if (process.ExitCode == 0)
                    return true;

                if (showOutput)
                    Console.WriteLine(outputBuilder.ToString());

                return false;
            }
            catch (Exception ex)
            {
                logWriter?.WriteLine($"Process execution failed: {ex}");
                if (showOutput)
                    Console.WriteLine(ex);

                return false;
            }
            finally
            {
                logWriter?.Dispose();
            }
        }

        private static string FormatCommandForLog(ProcessStartInfo processStartInfo)
        {
            if (processStartInfo.ArgumentList.Count > 0)
                return $"{processStartInfo.FileName} {string.Join(" ", processStartInfo.ArgumentList)}";

            return string.IsNullOrEmpty(processStartInfo.Arguments)
                ? processStartInfo.FileName
                : $"{processStartInfo.FileName} {processStartInfo.Arguments}";
        }

        private static void RunCommandInNewTerminal(string command)
        {
            ProcessStartInfo processStartInfo;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                processStartInfo = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    WorkingDirectory = CurrentDirectory,
                    UseShellExecute = true,
                    CreateNoWindow = false
                };
                processStartInfo.ArgumentList.Add("/K");
                processStartInfo.ArgumentList.Add(command);
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                processStartInfo = new ProcessStartInfo
                {
                    FileName = "osascript",
                    WorkingDirectory = CurrentDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = false
                };
                processStartInfo.ArgumentList.Add("-e");
                processStartInfo.ArgumentList.Add($"tell application \"Terminal\" to do script \"{EscapeAppleScriptString(GetUnixTerminalCommand(command))}\"");
            }
            else
            {
                processStartInfo = CreateLinuxTerminalStartInfo(command);
            }

            using var process = new Process();
            process.StartInfo = processStartInfo;
            process.Start();
        }

        private static ProcessStartInfo CreateLinuxTerminalStartInfo(string command)
        {
            string[] terminalCommands =
            {
                "x-terminal-emulator",
                "gnome-terminal",
                "konsole",
                "xfce4-terminal",
                "xterm"
            };

            foreach (var terminalCommand in terminalCommands)
            {
                if (!CommandExists(terminalCommand))
                    continue;

                var processStartInfo = new ProcessStartInfo
                {
                    FileName = terminalCommand,
                    WorkingDirectory = CurrentDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = false
                };

                var terminalCommandLine = $"{GetUnixTerminalCommand(command)}; exec bash";

                switch (terminalCommand)
                {
                    case "gnome-terminal":
                        processStartInfo.ArgumentList.Add("--");
                        processStartInfo.ArgumentList.Add("bash");
                        processStartInfo.ArgumentList.Add("-lc");
                        processStartInfo.ArgumentList.Add(terminalCommandLine);
                        break;
                    case "konsole":
                    case "xfce4-terminal":
                        processStartInfo.ArgumentList.Add("-e");
                        processStartInfo.ArgumentList.Add("bash");
                        processStartInfo.ArgumentList.Add("-lc");
                        processStartInfo.ArgumentList.Add(terminalCommandLine);
                        break;
                    case "xterm":
                    case "x-terminal-emulator":
                        processStartInfo.ArgumentList.Add("-e");
                        processStartInfo.ArgumentList.Add("bash");
                        processStartInfo.ArgumentList.Add("-lc");
                        processStartInfo.ArgumentList.Add(terminalCommandLine);
                        break;
                }

                return processStartInfo;
            }

            throw new PlatformNotSupportedException("Could not find a supported terminal emulator. Install x-terminal-emulator, gnome-terminal, konsole, xfce4-terminal, or xterm.");
        }

        private static bool CommandExists(string command)
        {
            var processStartInfo = new ProcessStartInfo
            {
                FileName = "which",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            processStartInfo.ArgumentList.Add(command);

            using var process = Process.Start(processStartInfo);
            if (process == null)
                return false;

            process.WaitForExit();
            return process.ExitCode == 0;
        }

        private static string EscapeAppleScriptString(string value)
        {
            return value.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        private static string GetUnixTerminalCommand(string command)
        {
            return $"cd {QuoteUnixShellArgument(CurrentDirectory)}; {command}";
        }

        private static string QuoteUnixShellArgument(string value)
        {
            return $"'{value.Replace("'", "'\\''")}'";
        }
        
        private static void UpdateProjectVersion(string projectFilePath, string newVersion)
        {
            try
            {
                // Load the project file
                XDocument projFile = XDocument.Load(projectFilePath);

                // Find the <Version> element and update its value
                XElement versionElement = projFile.Descendants()
                    .FirstOrDefault(d => d.Name.LocalName == "Version");

                if (versionElement != null)
                {
                    versionElement.Value = newVersion;
                }
                else
                {
                    // If <Version> element doesn't exist, create it under the <PropertyGroup> node
                    XElement propertyGroup = projFile.Descendants()
                        .FirstOrDefault(d => d.Name.LocalName == "PropertyGroup");

                    if (propertyGroup != null)
                    {
                        propertyGroup.Add(new XElement("Version", newVersion));
                    }
                    else
                    {
                        throw new InvalidOperationException("No <PropertyGroup> found in the .csproj file.");
                    }
                }

                // Save the modified project file
                projFile.Save(projectFilePath);
                Console.WriteLine($"Version updated successfully to {newVersion} in {projectFilePath}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error updating version: {ex.Message}");
            }
        }
        
        private static void SetupSteamCMD()
        {
            var steamCmdPackage = GetSteamCmdPackage();
            var steamCmdArchivePath = Path.Combine(CurrentDirectory, steamCmdPackage.ArchiveName);
            var steamCmdExecutable = Path.Combine(SteamCmdPath, GetSteamCmdExecutableName());

            if (!File.Exists(steamCmdExecutable))
            {
                Console.WriteLine("Downloading SteamCMD...");
                DownloadFile(steamCmdPackage.Url, steamCmdArchivePath);
                Directory.CreateDirectory(SteamCmdPath);

                if (steamCmdPackage.IsZip)
                    ZipFile.ExtractToDirectory(steamCmdArchivePath, SteamCmdPath, true);
                else
                    ExtractTarGzToDirectory(steamCmdArchivePath, SteamCmdPath);

                EnsureSteamCmdIsExecutable(steamCmdExecutable);

                Console.WriteLine("Installing SteamCMD...");
                RunCommand(steamCmdExecutable, "+quit", false);
            }

            EnsureSteamCmdIsExecutable(steamCmdExecutable);

            if (File.Exists(steamCmdArchivePath))
            {
                File.Delete(steamCmdArchivePath);
            }
        }

        private static void EnsureSteamCmdIsExecutable(string steamCMDExecutable)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            var mode = File.GetUnixFileMode(steamCMDExecutable);
            File.SetUnixFileMode(steamCMDExecutable, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }

        private static void ExtractTarGzToDirectory(string archivePath, string destinationDirectory)
        {
            using var archiveStream = File.OpenRead(archivePath);
            using var gzipStream = new GZipStream(archiveStream, CompressionMode.Decompress);
            TarFile.ExtractToDirectory(gzipStream, destinationDirectory, true);
        }
        
        static void DownloadFile(string url, string filePath)
        {
            using HttpClient client = new HttpClient();
            using HttpResponseMessage response = client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).Result;
            response.EnsureSuccessStatusCode();

            using Stream stream = response.Content.ReadAsStream();
            using FileStream fileStream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
            stream.CopyTo(fileStream);
        }
    }
}
