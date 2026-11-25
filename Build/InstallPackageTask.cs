using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using Cake.Core;
using Cake.Core.Diagnostics;
using Cake.Frosting;

[TaskName("InstallPackage")]
[IsDependentOn(typeof(PublishTask))]
public sealed class InstallPackageTask : FrostingTask<BuildContext>
{
    private const string WebView2Url = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";
    private const string WebView2FileName = "MicrosoftEdgeWebview2Setup.exe";

    public override void Run(BuildContext context)
    {
        var windows = context.TargetRuntime switch
        {
            "win-x64" when OperatingSystem.IsWindows() => true,
            "osx-arm64" when OperatingSystem.IsMacOS() => false,
            _ => throw new PlatformNotSupportedException(
                "InstallPackage requires --runtime=win-x64 on Windows or --runtime=osx-arm64 on macOS.")
        };
        VerifyPublishLayout(context.OutputDir, windows);

        var fileName = context.PackageName + (windows ? "-Setup.exe" : ".dmg");
        var staging = Directory.CreateTempSubdirectory("alcoler-package-");
        try
        {
            var stagedPackage = Path.Combine(staging.FullName, fileName);
            if (windows)
                CreateWindowsInstaller(context, staging.FullName, stagedPackage);
            else
                CreateDiskImage(context, staging.FullName, stagedPackage);

            string checksum;
            using (var package = File.OpenRead(stagedPackage))
            {
                if (package.Length == 0)
                    throw new InvalidDataException($"The package is empty: {stagedPackage}");
                checksum = Convert.ToHexStringLower(SHA256.HashData(package));
            }

            Directory.CreateDirectory(context.PackageDir);
            var destination = Path.Combine(context.PackageDir, fileName);
            File.Move(stagedPackage, destination, overwrite: true);
            File.WriteAllText(destination + ".sha256", $"{checksum}  {fileName}\n");
            context.Log.Information($"Created {destination}");
        }
        finally
        {
            staging.Delete(recursive: true);
        }
    }

    private static void VerifyPublishLayout(string publishDir, bool windows)
    {
        string[] required = windows
            ? ["Alcoler.exe", "alco_grep.dll", "tools/ripgrep/rg.exe"]
            : ["Alcoler", "libalco_grep.dylib", "tools/ripgrep/rg"];
        foreach (var relativePath in required)
        {
            var path = Path.Combine(publishDir, relativePath);
            var file = new FileInfo(path);
            if (!file.Exists || file.Length == 0)
                throw new InvalidDataException($"Required publish file is missing or empty: {path}");
        }
    }

    private static void CreateWindowsInstaller(BuildContext context, string staging, string outputPath)
    {
        var bootstrapper = Path.Combine(staging, WebView2FileName);
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(1) };
        context.Log.Information("Downloading the Microsoft WebView2 Evergreen bootstrapper");
        File.WriteAllBytes(bootstrapper, client.GetByteArrayAsync(WebView2Url).GetAwaiter().GetResult());

        var powershell = new ProcessStartInfo("powershell.exe");
        powershell.Environment["ALCOLER_WEBVIEW2_BOOTSTRAPPER"] = bootstrapper;
        Run(powershell, "-NoProfile", "-NonInteractive", "-Command", """
            $ErrorActionPreference = 'Stop'
            $signature = Get-AuthenticodeSignature -LiteralPath $env:ALCOLER_WEBVIEW2_BOOTSTRAPPER
            if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.GetNameInfo('SimpleName', $false) -ne 'Microsoft Corporation') {
                throw "Invalid Microsoft WebView2 bootstrapper signature: $($signature.StatusMessage)"
            }
            """);

        var installedCompiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "Inno Setup 6", "ISCC.exe");
        var compiler = context.Arguments.GetArgument("iscc")
            ?? (File.Exists(installedCompiler) ? installedCompiler : "ISCC.exe");
        var script = Path.Combine(context.RepoRoot, "Build", "Packaging", "Alcoler.iss");
        var icon = Path.Combine(context.RepoRoot, "src", "Alcoler", "Assets", "Icons", "Alcoler.ico");
        Run(new ProcessStartInfo(compiler),
            $"/DAppVersion={context.Version}",
            $"/DPublishDir={context.OutputDir}",
            $"/DOutputDir={staging}",
            $"/DOutputBaseFilename={Path.GetFileNameWithoutExtension(outputPath)}",
            $"/DAppIcon={icon}",
            $"/DWebView2Bootstrapper={bootstrapper}",
            script);
    }

    private static void CreateDiskImage(BuildContext context, string staging, string outputPath)
    {
        var imageRoot = Path.Combine(staging, "image");
        var bundle = PackageFiles.StageMacAppBundle(context, imageRoot);
        var executables = Path.Combine(bundle, "Contents", "MacOS");
        Run(new ProcessStartInfo("/bin/chmod"), "a+x", Path.Combine(executables, "Alcoler"),
            Path.Combine(executables, "tools", "ripgrep", "rg"));
        Directory.CreateSymbolicLink(Path.Combine(imageRoot, "Applications"), "/Applications");
        Run(new ProcessStartInfo("/usr/bin/hdiutil"), "create", "-srcfolder", imageRoot,
            "-volname", "Alcoler", "-fs", "HFS+", "-format", "UDZO", outputPath);
    }

    private static void Run(ProcessStartInfo startInfo, params string[] arguments)
    {
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {startInfo.FileName}.");
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{startInfo.FileName} exited with code {process.ExitCode}.");
    }
}
