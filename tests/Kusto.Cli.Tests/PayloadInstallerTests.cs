using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kusto.Cli.Tests;

public sealed class PayloadInstallerTests(PayloadInstallerTests.FakeKustoExecutable fakeKusto)
    : IClassFixture<PayloadInstallerTests.FakeKustoExecutable>
{
    [Fact]
    public void ValidateManifest_AcceptsExactPayload()
    {
        using var fixture = new PayloadFixture();

        var files = PayloadInstaller.ValidateManifest(fixture.Root);

        Assert.Contains(AppIdentity.GetExecutableFileName(), files);
    }

    [Fact]
    public void ValidateManifest_AcceptsAddedPayloadFiles()
    {
        using var fixture = new PayloadFixture("future-sidecar.dll", "data/future-format.json");

        var files = PayloadInstaller.ValidateManifest(fixture.Root);

        Assert.Contains("future-sidecar.dll", files);
        Assert.Contains(
            Path.Combine("data", "future-format.json"),
            files,
            StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateManifest_AcceptsPayloadWithoutPreviousSidecars()
    {
        using var fixture = new PayloadFixture();

        var files = PayloadInstaller.ValidateManifest(fixture.Root);

        Assert.Equal([AppIdentity.GetExecutableFileName()], files);
    }

    [Fact]
    public void ValidateManifest_RejectsUndeclaredFile()
    {
        using var fixture = new PayloadFixture();
        File.WriteAllText(Path.Combine(fixture.Root, "unexpected.txt"), "unexpected");

        var exception = Assert.Throws<UserFacingException>(
            () => PayloadInstaller.ValidateManifest(fixture.Root));

        Assert.Contains("undeclared", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateManifest_RejectsPathTraversal()
    {
        using var fixture = new PayloadFixture();
        var manifest = new PayloadManifest { Files = ["../outside"] };
        File.WriteAllText(
            Path.Combine(fixture.Root, "payload-manifest.json"),
            JsonSerializer.Serialize(
                manifest,
                KustoJsonSerializerContext.Default.PayloadManifest));

        var exception = Assert.Throws<UserFacingException>(
            () => PayloadInstaller.ValidateManifest(fixture.Root));

        Assert.Contains("outside", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateManifest_RejectsMissingExecutable()
    {
        using var fixture = new PayloadFixture("future.dat");
        File.Delete(Path.Combine(fixture.Root, AppIdentity.GetExecutableFileName()));
        fixture.WriteManifest(["future.dat"]);

        var exception = Assert.Throws<UserFacingException>(
            () => PayloadInstaller.ValidateManifest(fixture.Root));

        Assert.Contains(AppIdentity.GetExecutableFileName(), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WindowsInstall_ReplacesRunningFilesAndRemovesRetiredFiles()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fixture = new WindowsInstallFixture();
        var oldKusto = fakeKusto.Create("old");
        var newKusto = fakeKusto.Create("new");
        fixture.WritePayload(fixture.InstallDirectory, ("kusto.exe", oldKusto));
        WriteFile(fixture.InstallDirectory, "conpty.dll", "retired");
        WriteFile(fixture.InstallDirectory, "kusto-completions.ps1", "completions");
        fixture.WritePayload(
            fixture.StagedDirectory,
            ("kusto.exe", newKusto),
            ("LICENSE", "license"u8.ToArray()));
        var staleBackup = Path.Combine(fixture.Root, $".bin.old-{Guid.NewGuid():N}");
        WriteFile(staleBackup, "conpty.dll", "stale");
        WriteFile(fixture.Root, "update-check", "2.0.0");
        fixture.StartRunning(Path.Combine(fixture.InstallDirectory, "kusto.exe"));

        Assert.Equal(0, await fixture.InstallAsync());

        Assert.Equal(newKusto, File.ReadAllBytes(Path.Combine(fixture.InstallDirectory, "kusto.exe")));
        Assert.True(File.Exists(Path.Combine(fixture.InstallDirectory, "LICENSE")));
        Assert.False(File.Exists(Path.Combine(fixture.InstallDirectory, "conpty.dll")));
        Assert.True(File.Exists(Path.Combine(fixture.InstallDirectory, "kusto-completions.ps1")));
        // The old executable is still running, so it stays in the backup until a later update removes it.
        Assert.Equal(oldKusto, File.ReadAllBytes(Path.Combine(fixture.BackupDirectory, "kusto.exe")));
        Assert.False(Directory.Exists(fixture.StagedDirectory));
        Assert.False(Directory.Exists(staleBackup));
        Assert.False(File.Exists(fixture.StatePath));
        Assert.False(File.Exists(fixture.CheckPath));
        var result = fixture.ReadResult();
        Assert.True(result.GetProperty("success").GetBoolean());
        Assert.Equal("2.0.0", result.GetProperty("version").GetString());
    }

    [Fact]
    public async Task WindowsInstall_RestoresRunningFilesWhenNewPayloadFails()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fixture = new WindowsInstallFixture();
        var oldKusto = fakeKusto.Create("old");
        fixture.WritePayload(fixture.InstallDirectory, ("kusto.exe", oldKusto));
        WriteFile(fixture.InstallDirectory, "conpty.dll", "retired");
        var oldManifest = File.ReadAllText(Path.Combine(fixture.InstallDirectory, "payload-manifest.json"));
        fixture.WritePayload(
            fixture.StagedDirectory,
            ("kusto.exe", "not an executable"u8.ToArray()),
            ("LICENSE", "license"u8.ToArray()));
        fixture.StartRunning(Path.Combine(fixture.InstallDirectory, "kusto.exe"));

        Assert.Equal(1, await fixture.InstallAsync());

        Assert.Equal(oldKusto, File.ReadAllBytes(Path.Combine(fixture.InstallDirectory, "kusto.exe")));
        Assert.Equal("retired", File.ReadAllText(Path.Combine(fixture.InstallDirectory, "conpty.dll")));
        Assert.Equal(
            oldManifest,
            File.ReadAllText(Path.Combine(fixture.InstallDirectory, "payload-manifest.json")));
        Assert.False(File.Exists(Path.Combine(fixture.InstallDirectory, "LICENSE")));
        Assert.False(Directory.Exists(fixture.BackupDirectory));
        Assert.False(Directory.Exists(fixture.StagedDirectory));
        var state = fixture.LoadState();
        Assert.Equal(UpdateStatus.Failed, state.Status);
        Assert.False(string.IsNullOrWhiteSpace(state.ErrorMessage));
        Assert.DoesNotContain("could not be restored", state.ErrorMessage, StringComparison.Ordinal);
        var result = fixture.ReadResult();
        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.Equal("2.0.0", result.GetProperty("version").GetString());
        Assert.Equal(state.ErrorMessage, result.GetProperty("error").GetString());
    }

    [Fact]
    public async Task WindowsInstall_ReportsWhichFileCouldNotBeReplaced()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fixture = new WindowsInstallFixture();
        var oldKusto = fakeKusto.Create("old");
        fixture.WritePayload(
            fixture.InstallDirectory,
            ("kusto.exe", oldKusto),
            ("THIRD-PARTY-NOTICES.md", "old notices"u8.ToArray()));
        fixture.WritePayload(
            fixture.StagedDirectory,
            ("kusto.exe", fakeKusto.Create("new")),
            ("THIRD-PARTY-NOTICES.md", "new notices"u8.ToArray()));
        // Without delete sharing, Windows blocks renaming the file as well as deleting it.
        using var held = new FileStream(
            Path.Combine(fixture.InstallDirectory, "THIRD-PARTY-NOTICES.md"),
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read);

        Assert.Equal(1, await fixture.InstallAsync());

        var result = fixture.ReadResult();
        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.Equal("2.0.0", result.GetProperty("version").GetString());
        var error = result.GetProperty("error").GetString();
        Assert.Contains("'THIRD-PARTY-NOTICES.md'", error, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception calling", error, StringComparison.Ordinal);
        Assert.Equal(oldKusto, File.ReadAllBytes(Path.Combine(fixture.InstallDirectory, "kusto.exe")));
        Assert.Equal(
            "old notices",
            File.ReadAllText(Path.Combine(fixture.InstallDirectory, "THIRD-PARTY-NOTICES.md")));
        Assert.False(Directory.Exists(fixture.StagedDirectory));
    }

    private static void WriteFile(string directory, string name, string content)
        => WriteFile(directory, name, Encoding.UTF8.GetBytes(content));

    private static void WriteFile(string directory, string name, byte[] content)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, name), content);
    }

    public sealed class FakeKustoExecutable : IDisposable
    {
        private const string Source = """
            using System;
            using System.IO;
            using System.Threading;

            public static class Program
            {
                public static int Main(string[] args)
                {
                    if (args.Length == 1 && args[0] == "sleep")
                    {
                        Thread.Sleep(Timeout.Infinite);
                    }

                    if (args.Length == 4 && args[0] == "_diag" && args[1] == "chart-self-test" && args[2] == "--output")
                    {
                        File.WriteAllText(args[3], "chart");
                        return 0;
                    }

                    return 1;
                }
            }
            """;

        private readonly string _directory = Path.Combine(
            Path.GetTempPath(),
            $"kusto-fake-exe-{Guid.NewGuid():N}");
        private readonly Lazy<byte[]> _image;

        public FakeKustoExecutable()
        {
            _image = new Lazy<byte[]>(Compile);
        }

        // The update script runs kusto.exe, so tests need a real executable that can stay running (in use) and
        // pass the packaged chart check. The marker makes each copy distinguishable.
        public byte[] Create(string marker)
            => [.. _image.Value, .. Encoding.ASCII.GetBytes(marker)];

        private byte[] Compile()
        {
            Directory.CreateDirectory(_directory);
            File.WriteAllText(Path.Combine(_directory, "fake.cs"), Source);
            var startInfo = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = _directory
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add(
                "Add-Type -Path fake.cs -OutputAssembly fake.exe -OutputType ConsoleApplication");
            using var process = Process.Start(startInfo)!;
            var error = process.StandardError.ReadToEndAsync();
            _ = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            var executablePath = Path.Combine(_directory, "fake.exe");
            if (process.ExitCode != 0 || !File.Exists(executablePath))
            {
                throw new InvalidOperationException($"Could not compile the fake kusto.exe: {error.Result}");
            }

            return File.ReadAllBytes(executablePath);
        }

        public void Dispose()
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
    }

    private sealed class WindowsInstallFixture : IDisposable
    {
        private readonly List<Process> _processes = [];

        public WindowsInstallFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), $"kusto-install-test-{Guid.NewGuid():N}");
            InstallDirectory = Path.Combine(Root, "bin");
            StagedDirectory = Path.Combine(Root, $".bin.new-{Guid.NewGuid():N}");
            BackupDirectory = Path.Combine(Root, $".bin.old-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }
        public string InstallDirectory { get; }
        public string StagedDirectory { get; }
        public string BackupDirectory { get; }
        public string StatePath => Path.Combine(Root, "update-state.json");
        public string CheckPath => Path.Combine(Root, "update-check");
        private string LockPath => Path.Combine(Root, ".update-lock");
        private string ResultPath => Path.Combine(Root, "update-result.json");

        public void WritePayload(string directory, params (string Name, byte[] Content)[] files)
        {
            foreach (var (name, content) in files)
            {
                WriteFile(directory, name, content);
            }

            var manifest = new PayloadManifest { Files = [.. files.Select(file => file.Name)] };
            File.WriteAllText(
                Path.Combine(directory, "payload-manifest.json"),
                JsonSerializer.Serialize(manifest, KustoJsonSerializerContext.Default.PayloadManifest));
        }

        public void StartRunning(string executablePath)
        {
            var startInfo = new ProcessStartInfo(executablePath, "sleep")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            _processes.Add(Process.Start(startInfo)!);
        }

        public async Task<int> InstallAsync()
        {
            // Pass a parent that has already exited. Holding its handle stops Windows from reusing its process ID.
            using var parent = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c exit 0")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            })!;
            await parent.WaitForExitAsync();

            var state = new UpdateState
            {
                Status = UpdateStatus.Staged,
                AvailableVersion = "2.0.0",
                ReleaseTag = "v2.0.0",
                StagedDirectory = StagedDirectory,
                InstallDirectory = InstallDirectory,
                BackupDirectory = BackupDirectory
            };
            using var installer = PayloadInstaller.StartWindowsInstall(
                state,
                CreateStateStore(),
                parent.Id,
                ResultPath,
                CheckPath);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                await installer.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                installer.Kill(entireProcessTree: true);
                throw;
            }

            return installer.ExitCode;
        }

        public UpdateState LoadState() => CreateStateStore().Load();

        public JsonElement ReadResult()
        {
            using var document = JsonDocument.Parse(File.ReadAllText(ResultPath));
            return document.RootElement.Clone();
        }

        private UpdateStateStore CreateStateStore()
            => new(NullLogger<UpdateStateStore>.Instance, StatePath, LockPath);

        public void Dispose()
        {
            foreach (var process in _processes)
            {
                if (!process.HasExited)
                {
                    process.Kill();
                }

                process.WaitForExit();
                process.Dispose();
            }

            // A killed process can hold its executable open briefly after it exits.
            for (var attempt = 1; Directory.Exists(Root); attempt++)
            {
                try
                {
                    Directory.Delete(Root, recursive: true);
                }
                catch (Exception ex) when (attempt < 20 && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(100);
                }
            }
        }
    }

    private sealed class PayloadFixture : IDisposable
    {
        public PayloadFixture(params string[] additionalFiles)
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                $"kusto-payload-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
            var files = new[] { AppIdentity.GetExecutableFileName() }
                .Concat(additionalFiles)
                .ToArray();
            foreach (var file in files)
            {
                var path = Path.Combine(Root, file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, file);
            }

            WriteManifest(files);
        }

        public void WriteManifest(IEnumerable<string> files)
        {
            var manifest = new PayloadManifest
            {
                Files =
                [
                    .. files
                        .Select(path => path.Replace('\\', '/'))
                        .Order(StringComparer.Ordinal)
                ]
            };
            File.WriteAllText(
                Path.Combine(Root, "payload-manifest.json"),
                JsonSerializer.Serialize(
                    manifest,
                    KustoJsonSerializerContext.Default.PayloadManifest));
        }

        public string Root { get; }

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}
