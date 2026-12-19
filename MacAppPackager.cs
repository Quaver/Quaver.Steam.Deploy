using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Xml.Linq;
using Quaver.Steam.Deploy.Configuration;

namespace Quaver.Steam.Deploy;

internal static class MacAppPackager
{
    private const string AppName = "Quaver.app";

    private const string VersionPlaceholder = "__QUAVER_VERSION__";

    private const string AppIconNamePlaceholder = "__QUAVER_APP_ICON_NAME__";

    private const string AppIconFilePlaceholder = "__QUAVER_APP_ICON_FILE__";

    private const string DocumentIconFilePlaceholder = "__QUAVER_DOCUMENT_ICON_FILE__";

    internal static void Package(string currentDirectory, string compiledBuildPath, string sourceCodePath, string version,
        Config configuration, bool includeIntelBuild)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            throw new PlatformNotSupportedException("macOS packaging requires Xcode command-line tools and must be run on macOS.");

        var compiledLauncherPath = CompileAppLauncher(currentDirectory, compiledBuildPath);

        try
        {
            PackageArchitecture(currentDirectory, compiledBuildPath, sourceCodePath, version, configuration,
                compiledLauncherPath, "osx-arm64", "arm64");

            if (includeIntelBuild)
            {
                PackageArchitecture(currentDirectory, compiledBuildPath, sourceCodePath, version, configuration,
                    compiledLauncherPath, "osx-x64", "x86_64");
            }
        }
        finally
        {
            if (File.Exists(compiledLauncherPath))
                File.Delete(compiledLauncherPath);
        }
    }

    private static void PackageArchitecture(string currentDirectory, string compiledBuildPath, string sourceCodePath,
        string version, Config configuration, string compiledLauncherPath, string runtimeIdentifier, string architecture)
    {
        Console.WriteLine($"Creating {runtimeIdentifier} macOS app...");

        var macAppBuildPath = Path.Combine(compiledBuildPath, $"content-{runtimeIdentifier}");

        if (!Directory.Exists(macAppBuildPath))
            throw new DirectoryNotFoundException($"Could not find the {runtimeIdentifier} publish: {macAppBuildPath}");

        var appPath = Path.Combine(macAppBuildPath, AppName);
        DeleteDirectoryIfExists(appPath);

        var contentsPath = Path.Combine(appPath, "Contents");
        var macOsPath = Path.Combine(contentsPath, "MacOS");
        var resourcesPath = Path.Combine(contentsPath, "Resources");

        Directory.CreateDirectory(macOsPath);
        Directory.CreateDirectory(resourcesPath);

        var iconName = CopyIconComposerAppIcon(resourcesPath, currentDirectory, configuration);
        var iconFileName = CopyAppIcon(resourcesPath, currentDirectory, sourceCodePath, configuration);
        var documentIconFileName = CopyDocumentIcon(resourcesPath, currentDirectory, sourceCodePath, configuration, iconFileName);
        ReplaceRuntimeDockIcons(macAppBuildPath, currentDirectory);

        var launcherPath = Path.Combine(macOsPath, "Quaver");
        File.Copy(compiledLauncherPath, launcherPath, true);
        RunCommand("chmod", new[] { "+x", launcherPath }, currentDirectory);
        RunCommand("chmod", new[] { "+x", Path.Combine(macAppBuildPath, "Quaver") }, currentDirectory);

        RenderInfoPlist(currentDirectory, Path.Combine(contentsPath, "Info.plist"), version, iconFileName, iconName,
            documentIconFileName);

        ValidatePackage(macAppBuildPath, launcherPath, runtimeIdentifier, architecture, currentDirectory);

        Console.WriteLine($"Created {runtimeIdentifier} macOS app at {appPath}");
    }

    private static void DeleteDirectoryIfExists(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, true);
    }

    private static string CompileAppLauncher(string currentDirectory, string compiledBuildPath)
    {
        var sourcePath = Path.Combine(currentDirectory, "MacOS", "QuaverLauncher.m");

        if (!File.Exists(sourcePath))
            throw new FileNotFoundException($"Could not find the macOS launcher source: {sourcePath}", sourcePath);

        var launcherPath = Path.Combine(compiledBuildPath, "QuaverLauncher");

        RunCommand("xcrun", new[]
        {
            "clang",
            "-fobjc-arc",
            "-framework",
            "Cocoa",
            "-mmacosx-version-min=10.15",
            "-arch",
            "arm64",
            "-arch",
            "x86_64",
            sourcePath,
            "-o",
            launcherPath
        }, currentDirectory);

        RequireMachOArchitecture(launcherPath, "arm64", currentDirectory);
        RequireMachOArchitecture(launcherPath, "x86_64", currentDirectory);

        return launcherPath;
    }

    private static void RenderInfoPlist(string currentDirectory, string destinationPath, string version,
        string iconFileName, string iconName, string documentIconFileName)
    {
        var templatePath = Path.Combine(currentDirectory, "MacOS", "Info.plist");

        if (!File.Exists(templatePath))
            throw new FileNotFoundException($"Could not find the macOS Info.plist template: {templatePath}", templatePath);

        File.Copy(templatePath, destinationPath, true);

        var plist = XDocument.Load(destinationPath, LoadOptions.PreserveWhitespace);
        ReplacePlistPlaceholder(plist, VersionPlaceholder, version, false);
        ReplacePlistPlaceholder(plist, AppIconNamePlaceholder, iconName, true);
        ReplacePlistPlaceholder(plist, AppIconFilePlaceholder, GetPlistIconName(iconFileName), true);
        ReplacePlistPlaceholder(plist, DocumentIconFilePlaceholder, GetPlistIconName(documentIconFileName), true);

        var unresolvedPlaceholders = plist.Descendants("string")
            .Select(element => element.Value)
            .Where(value => value.StartsWith("__QUAVER_", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (unresolvedPlaceholders.Length > 0)
        {
            throw new InvalidOperationException(
                $"The macOS Info.plist contains unresolved placeholders: {string.Join(", ", unresolvedPlaceholders)}.");
        }

        var documentType = plist.DocumentType;

        if (documentType != null && string.IsNullOrEmpty(documentType.InternalSubset))
        {
            documentType.ReplaceWith(
                new XDocumentType(documentType.Name, documentType.PublicId, documentType.SystemId, null));
        }

        plist.Save(destinationPath, SaveOptions.DisableFormatting);
    }

    private static string GetPlistIconName(string iconFileName)
    {
        if (string.IsNullOrWhiteSpace(iconFileName))
            return "";

        return Path.GetFileNameWithoutExtension(iconFileName);
    }

    private static void ReplacePlistPlaceholder(XDocument plist, string placeholder, string value, bool optional)
    {
        var placeholderElements = plist.Descendants("string")
            .Where(element => element.Value == placeholder)
            .ToArray();

        if (placeholderElements.Length == 0)
            throw new InvalidOperationException($"The macOS Info.plist template does not contain {placeholder}.");

        if (!string.IsNullOrWhiteSpace(value))
        {
            foreach (var element in placeholderElements)
                element.Value = value;

            return;
        }

        if (!optional)
            throw new InvalidOperationException($"A value is required for the macOS Info.plist placeholder {placeholder}.");

        foreach (var element in placeholderElements)
        {
            var keyElement = element.ElementsBeforeSelf().LastOrDefault();

            if (keyElement?.Name.LocalName != "key")
            {
                throw new InvalidOperationException(
                    $"The optional macOS Info.plist placeholder {placeholder} is not preceded by a key.");
            }

            keyElement.Remove();
            element.Remove();
        }
    }

    private static string CopyIconComposerAppIcon(string resourcesPath, string currentDirectory, Config configuration)
    {
        var iconPath = ResolveIconComposerAppIconPath(currentDirectory, configuration);

        if (string.IsNullOrEmpty(iconPath))
            return "";

        var iconFileName = Path.GetFileName(iconPath);
        var iconName = Path.GetFileNameWithoutExtension(iconPath);
        CopyDirectory(iconPath, Path.Combine(resourcesPath, iconFileName));
        Console.WriteLine($"Copied macOS Icon Composer app icon: {iconFileName}");

        return iconName;
    }

    private static string CopyAppIcon(string resourcesPath, string currentDirectory, string sourceCodePath, Config configuration)
    {
        var iconPath = ResolveAppIconPath(currentDirectory, sourceCodePath, configuration);

        if (string.IsNullOrEmpty(iconPath))
        {
            Console.WriteLine("No macOS app icon was found. Set MacAppIconPath in config.json to include one.");
            return "";
        }

        var extension = Path.GetExtension(iconPath).ToLowerInvariant();
        var iconFileName = extension == ".icns" ? "Quaver.icns" : $"QuaverIcon{extension}";
        File.Copy(iconPath, Path.Combine(resourcesPath, iconFileName), true);

        return iconFileName;
    }

    private static string CopyDocumentIcon(string resourcesPath, string currentDirectory, string sourceCodePath, Config configuration, string appIconFileName)
    {
        var iconPath = ResolveAppIconPath(currentDirectory, sourceCodePath, configuration);

        if (string.IsNullOrEmpty(iconPath))
            return "";

        var extension = Path.GetExtension(iconPath).ToLowerInvariant();
        var iconFileName = extension == ".icns" ? "QuaverDocument.icns" : $"QuaverDocument{extension}";

        if (iconFileName.Equals(appIconFileName, StringComparison.OrdinalIgnoreCase))
            iconFileName = $"Document{iconFileName}";

        File.Copy(iconPath, Path.Combine(resourcesPath, iconFileName), true);

        return iconFileName;
    }

    private static string ResolveIconComposerAppIconPath(string currentDirectory, Config configuration)
    {
        if (!string.IsNullOrWhiteSpace(configuration.MacAppIconPath))
        {
            var configuredPath = ResolveRelativePath(currentDirectory, configuration.MacAppIconPath);

            if (Directory.Exists(configuredPath) && Path.GetExtension(configuredPath).Equals(".icon", StringComparison.OrdinalIgnoreCase))
                return configuredPath;
        }

        var iconPath = Path.Combine(currentDirectory, "Images", "Quaver.icon");
        return Directory.Exists(iconPath) ? iconPath : "";
    }

    private static string ResolveAppIconPath(string currentDirectory, string sourceCodePath, Config configuration)
    {
        if (!string.IsNullOrWhiteSpace(configuration.MacAppIconPath))
        {
            var configuredPath = ResolveRelativePath(currentDirectory, configuration.MacAppIconPath);

            if (File.Exists(configuredPath))
                return configuredPath;

            Console.WriteLine($"Configured macOS app icon was not found: {configuredPath}");
        }

        var searchRoots = new[]
        {
            Path.Combine(currentDirectory, "Images"),
            sourceCodePath,
            Path.Combine(sourceCodePath, "Quaver"),
            Path.Combine(sourceCodePath, "Quaver", "Assets"),
            Path.Combine(sourceCodePath, "Quaver", "Resources")
        };

        var extensions = new[] { ".icns", ".png", ".ico" };

        foreach (var root in searchRoots.Where(Directory.Exists))
        {
            var paddedIcon = Path.Combine(root, "Quaver.padded.icns");

            if (File.Exists(paddedIcon))
                return paddedIcon;

            var icon = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(path => extensions.Contains(Path.GetExtension(path).ToLowerInvariant()))
                .OrderByDescending(path => Path.GetExtension(path).Equals(".icns", StringComparison.OrdinalIgnoreCase))
                .ThenBy(path => Path.GetFileName(path).Contains("icon", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .FirstOrDefault();

            if (icon != null)
                return icon;
        }

        return "";
    }

    private static string ResolveRelativePath(string currentDirectory, string path)
    {
        if (Path.IsPathRooted(path))
            return path;

        var outputRelativePath = Path.Combine(currentDirectory, path);

        if (File.Exists(outputRelativePath) || Directory.Exists(outputRelativePath))
            return outputRelativePath;

        return Path.Combine(Directory.GetCurrentDirectory(), path);
    }

    private static void ReplaceRuntimeDockIcons(string macAppBuildPath, string currentDirectory)
    {
        var iconImagePath = ResolveRuntimeIconImagePath(currentDirectory);

        if (string.IsNullOrEmpty(iconImagePath))
        {
            Console.WriteLine("No runtime icon image was found in Images. Skipping icon.bmp and Icon.ico replacement.");
            return;
        }

        ConvertAndReplaceRuntimeIcon(macAppBuildPath, currentDirectory, iconImagePath, "icon.bmp", "bmp");
        CopyRuntimeIconIfAvailable(macAppBuildPath, currentDirectory, "Icon.ico");
    }

    private static string ResolveRuntimeIconImagePath(string currentDirectory)
    {
        var imagesPath = Path.Combine(currentDirectory, "Images");

        if (!Directory.Exists(imagesPath))
            return "";

        var preferredFiles = new[]
        {
            Path.Combine(imagesPath, "dock-icon.png"),
            Path.Combine(imagesPath, "Quaver.png")
        };

        foreach (var preferredFile in preferredFiles.Where(File.Exists))
            return preferredFile;

        var iconsetPath = Path.Combine(imagesPath, "Quaver.padded.iconset");

        if (!Directory.Exists(iconsetPath))
            iconsetPath = Path.Combine(imagesPath, "Quaver.iconset");

        if (Directory.Exists(iconsetPath))
        {
            var iconsetPng = Directory.EnumerateFiles(iconsetPath, "*.png", SearchOption.TopDirectoryOnly)
                .OrderByDescending(GetIconsetImageSize)
                .FirstOrDefault();

            if (iconsetPng != null)
                return iconsetPng;
        }

        return Directory.EnumerateFiles(imagesPath, "*.png", SearchOption.TopDirectoryOnly)
            .OrderBy(path => Path.GetFileName(path).Contains("icon", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .FirstOrDefault() ?? "";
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

    private static void ConvertAndReplaceRuntimeIcon(string macAppBuildPath, string currentDirectory, string iconImagePath, string targetFileName, string format)
    {
        var targetPaths = Directory.EnumerateFiles(macAppBuildPath, targetFileName, SearchOption.AllDirectories)
            .Append(Path.Combine(macAppBuildPath, targetFileName))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var targetPath in targetPaths)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath) ?? macAppBuildPath);
            RunCommand("sips", new[] { "-s", "format", format, iconImagePath, "--out", targetPath }, currentDirectory);
            Console.WriteLine($"Replaced macOS runtime icon: {Path.GetRelativePath(macAppBuildPath, targetPath)}");
        }
    }

    private static void CopyRuntimeIconIfAvailable(string macAppBuildPath, string currentDirectory, string targetFileName)
    {
        var iconPath = Path.Combine(currentDirectory, "Images", targetFileName);

        if (!File.Exists(iconPath))
            return;

        var targetPaths = Directory.EnumerateFiles(macAppBuildPath, targetFileName, SearchOption.AllDirectories)
            .Append(Path.Combine(macAppBuildPath, targetFileName))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var targetPath in targetPaths)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath) ?? macAppBuildPath);
            File.Copy(iconPath, targetPath, true);
            Console.WriteLine($"Replaced macOS runtime icon: {Path.GetRelativePath(macAppBuildPath, targetPath)}");
        }
    }

    private static void CopyDirectory(string sourceDirectory, string destinationDirectory)
    {
        if (!Directory.Exists(sourceDirectory))
            throw new DirectoryNotFoundException($"Could not find directory to copy: {sourceDirectory}");

        Directory.CreateDirectory(destinationDirectory);

        foreach (var directory in Directory.GetDirectories(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(sourceDirectory, directory);
            Directory.CreateDirectory(Path.Combine(destinationDirectory, relativePath));
        }

        foreach (var file in Directory.GetFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(sourceDirectory, file);
            File.Copy(file, Path.Combine(destinationDirectory, relativePath), true);
        }
    }

    private static void ValidatePackage(string buildPath, string launcherPath, string runtimeIdentifier,
        string architecture, string currentDirectory)
    {
        var requiredMachOBinaries = new[]
        {
            launcherPath,
            Path.Combine(buildPath, "Quaver"),
            Path.Combine(buildPath, "libhostfxr.dylib"),
            Path.Combine(buildPath, "libhostpolicy.dylib"),
            Path.Combine(buildPath, "libcoreclr.dylib")
        };

        foreach (var path in requiredMachOBinaries)
            RequireMachOArchitecture(path, architecture, currentDirectory);

        RequirePeArchitecture(Path.Combine(buildPath, "Quaver.dll"), architecture);
        RequirePeArchitecture(Path.Combine(buildPath, "System.Private.CoreLib.dll"), architecture);
        RequireRuntimeTarget(Path.Combine(buildPath, "Quaver.deps.json"), runtimeIdentifier);

        foreach (var path in Directory.GetFiles(buildPath, "*", SearchOption.AllDirectories))
        {
            if (!IsMachO(path, currentDirectory))
                continue;

            var architectures = GetArchitectures(path, currentDirectory);

            if (!architectures.Contains(architecture, StringComparer.Ordinal))
            {
                Console.WriteLine(
                    $"Warning: {Path.GetRelativePath(buildPath, path)} does not contain {architecture}. " +
                    $"Architectures: {string.Join(" ", architectures)}.");
            }
        }

        Console.WriteLine($"Validated {runtimeIdentifier} boot architecture.");
    }

    private static void RequireMachOArchitecture(string path, string architecture, string currentDirectory)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Required macOS binary was not found: {path}", path);

        if (!IsMachO(path, currentDirectory))
            throw new InvalidOperationException($"Required macOS binary is not Mach-O: {path}");

        var architectures = GetArchitectures(path, currentDirectory);

        if (!architectures.Contains(architecture, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"{path} does not contain the required {architecture} architecture. " +
                $"Architectures: {string.Join(" ", architectures)}.");
        }
    }

    private static void RequirePeArchitecture(string path, string architecture)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Required .NET runtime file was not found: {path}", path);

        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);

        if (reader.ReadUInt16() != 0x5a4d)
            throw new InvalidOperationException($"{path} does not contain a valid DOS header.");

        stream.Position = 0x3c;
        var peHeaderOffset = reader.ReadInt32();

        if (peHeaderOffset < 0 || peHeaderOffset > stream.Length - 6)
            throw new InvalidOperationException($"{path} contains an invalid PE header offset.");

        stream.Position = peHeaderOffset;

        if (reader.ReadUInt32() != 0x00004550)
            throw new InvalidOperationException($"{path} does not contain a valid PE signature.");

        var machine = reader.ReadUInt16();
        var expectedMachines = architecture == "x86_64"
            ? new ushort[] { 0x8664, 0xc020 }
            : new ushort[] { 0xaa64, 0xec20 };

        if (!expectedMachines.Contains(machine))
            throw new InvalidOperationException(
                $"{path} has PE machine type 0x{machine:x4}, which does not match {architecture}.");
    }

    private static void RequireRuntimeTarget(string depsJsonPath, string runtimeIdentifier)
    {
        if (!File.Exists(depsJsonPath))
            throw new FileNotFoundException($"Required .NET dependency manifest was not found: {depsJsonPath}", depsJsonPath);

        using var document = JsonDocument.Parse(File.ReadAllText(depsJsonPath));

        if (!document.RootElement.TryGetProperty("runtimeTarget", out var runtimeTarget) ||
            !runtimeTarget.TryGetProperty("name", out var runtimeTargetNameElement))
        {
            throw new InvalidOperationException($"{depsJsonPath} does not contain runtimeTarget.name.");
        }

        var runtimeTargetName = runtimeTargetNameElement.GetString() ?? "";

        if (!runtimeTargetName.EndsWith($"/{runtimeIdentifier}", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{depsJsonPath} targets {runtimeTargetName}, but {runtimeIdentifier} is required.");
        }
    }

    private static bool IsMachO(string path, string currentDirectory)
    {
        var output = RunCommandWithOutput("file", new[] { "-b", path }, currentDirectory);
        return output.Contains("Mach-O", StringComparison.Ordinal);
    }

    private static string[] GetArchitectures(string path, string currentDirectory)
    {
        var output = RunCommandWithOutput("lipo", new[] { "-archs", path }, currentDirectory);
        return output
            .Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
            .OrderBy(architecture => architecture, StringComparer.Ordinal)
            .ToArray();
    }

    private static void RunCommand(string command, string[] args, string workingDirectory)
    {
        var processStartInfo = new ProcessStartInfo(command)
        {
            WorkingDirectory = workingDirectory,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        foreach (var arg in args)
            processStartInfo.ArgumentList.Add(arg);

        using var process = Process.Start(processStartInfo);

        if (process == null)
            throw new InvalidOperationException($"Failed to start command: {command}");

        var output = process.StandardOutput.ReadToEnd();
        output += process.StandardError.ReadToEnd();

        process.WaitForExit();

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{command} failed with exit code {process.ExitCode}: {output}");
    }

    private static string RunCommandWithOutput(string command, string[] args, string workingDirectory)
    {
        var processStartInfo = new ProcessStartInfo(command)
        {
            WorkingDirectory = workingDirectory,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        foreach (var arg in args)
            processStartInfo.ArgumentList.Add(arg);

        using var process = Process.Start(processStartInfo);

        if (process == null)
            throw new InvalidOperationException($"Failed to start command: {command}");

        var output = process.StandardOutput.ReadToEnd();
        output += process.StandardError.ReadToEnd();

        process.WaitForExit();

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{command} failed with exit code {process.ExitCode}: {output}");

        return output;
    }
}
