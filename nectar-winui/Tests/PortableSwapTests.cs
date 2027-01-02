using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class PortableSwapTests
{
    [Fact]
    public void RecheckPackageAndRewindBeforeInstall()
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "verified");
            string digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
            using (var stream = ReliabilityHelpers.OpenVerifiedUpdate(file, digest))
            {
                Assert.Equal(0, stream.Position);
                Assert.Equal((int)'v', stream.ReadByte());
            }
            File.WriteAllText(file, "changed");
            Assert.Throws<InvalidDataException>(() => ReliabilityHelpers.OpenVerifiedUpdate(file, digest));
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("Nectar-winui3-x64-portable-unsigned-dev.zip")]
    [InlineData("../Nectar-winui3-x64.zip")]
    [InlineData(@"C:\Nectar-winui-x64.exe")]
    public void DoNotSelectTestOrPathAssets(string asset) =>
        Assert.False(ReliabilityHelpers.IsEligibleWinUiX64Asset(asset));

    [Fact]
    public void LocalBuilderTargetsFreshOutputNotRunningBin()
    {
        string args = LocalBuilderService.BuildArguments(@"C:\Temp\Nectar stage");
        Assert.EndsWith(@"--output ""C:\Temp\Nectar stage""", args);
        Assert.Contains("--self-contained true", args);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunProductionSwapWithAndWithoutLockedRuntime(bool locked)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("Nectar user's test ");
        string old = root.CreateSubdirectory("existing").FullName;
        string stage = root.CreateSubdirectory("incoming").FullName;
        try
        {
            File.WriteAllText(Path.Combine(old, "Nectar.exe"), "old");
            File.WriteAllText(Path.Combine(old, "personal.txt"), "keep");
            var runtime = Path.Combine(old, "z-runtime.dll");
            File.WriteAllText(runtime, "old library");
            File.WriteAllText(Path.Combine(stage, "Nectar.exe"), "new");
            File.WriteAllText(Path.Combine(stage, "added.dll"), "new file");
            File.WriteAllText(Path.Combine(stage, "z-runtime.dll"), "new library");
            string log = Path.Combine(root.FullName, "swap.log");
            string script = Path.Combine(root.FullName, "swap.ps1");
            // Only substitute the final launch. Copying, retries, locks and restore run on the real filesystem.
            var launchRecorder = """
                function Start-Process($FilePath, $WorkingDirectory) {
                    [IO.File]::WriteAllText((Join-Path $WorkingDirectory 'launched.txt'), [IO.File]::ReadAllText($FilePath))
                }
                """;
            File.WriteAllText(script, launchRecorder + Environment.NewLine +
                ReliabilityHelpers.BuildLocalBuilderSwapScript(stage, old, int.MaxValue, log, removeSourceAfterSwap: true), Encoding.UTF8);
            using var guard = locked ? File.Open(runtime, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
            foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script })
                info.ArgumentList.Add(arg);
            info.Environment["TEMP"] = root.FullName;
            using var process = Process.Start(info)!;
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45)); }
            catch (TimeoutException) { process.Kill(true); throw; }
            string report = File.ReadAllText(log);
            Assert.True(process.ExitCode == 0, report);
            if (!report.Contains(locked ? "Rollback succeeded" : "Copied binaries on attempt 1"))
                throw new Xunit.Sdk.XunitException(report);
            Assert.Empty(Directory.GetFiles(old, ".nectar-*.tmp"));
            Assert.Equal(locked ? "old" : "new", File.ReadAllText(Path.Combine(old, "launched.txt")));
            Assert.Equal(locked ? "old library" : "new library", File.ReadAllText(runtime));
            Assert.Equal(!locked, File.Exists(Path.Combine(old, "added.dll")));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(old, "personal.txt")));
            Assert.Empty(root.GetDirectories("nectar-swap-backup-*"));
            Assert.False(Directory.Exists(stage));
        }
        finally { root.Delete(true); }
    }
}
