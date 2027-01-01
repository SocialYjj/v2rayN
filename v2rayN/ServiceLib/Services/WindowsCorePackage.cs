using System.IO.Compression;
using System.Reflection.PortableExecutable;
using CliWrap;

namespace ServiceLib.Services;

public static class WindowsCorePackage
{
    // Fixed-port processes can still be using the previous image. Never truncate a live binary.
    public static async Task InstallAsync(ECoreType core, string archivePath, string directory, string? activeConfiguration)
    {
        var arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        var executable = core switch
        {
            ECoreType.sing_box => "sing-box.exe",
            ECoreType.mihomo => arm ? "mihomo-windows-arm64.exe" : "mihomo-windows-amd64-v1.exe",
            _ => throw new ArgumentOutOfRangeException(nameof(core)),
        };
        using var zip = ZipFile.OpenRead(archivePath);
        var files = zip.Entries.Where(entry => entry.Name == executable ||
            (core == ECoreType.sing_box && entry.Name is "wintun.dll" or "libcronet.dll")).ToList();
        if (!files.Any(entry => entry.Name == executable) || files.Count != files.DistinctBy(entry => entry.Name).Count()
            || files.Sum(entry => entry.Length) > 512L * 1024 * 1024)
        {
            throw new InvalidDataException($"安装包中缺少或包含重复的 {executable} 或配套文件。");
        }

        var staging = Directory.CreateDirectory(Path.Combine(directory, $".upgrade-{Guid.NewGuid():N}"));
        var replaced = new Stack<(string Path, string? Backup)>();
        try
        {
            foreach (var entry in files)
            {
                var path = Path.Combine(staging.FullName, entry.Name);
                entry.ExtractToFile(path);
                using var pe = new PEReader(File.OpenRead(path));
                if (pe.PEHeaders.CoffHeader.Machine != (arm ? Machine.Arm64 : Machine.Amd64))
                {
                    throw new InvalidDataException($"内核文件架构不匹配：{entry.Name}");
                }
            }
            if (activeConfiguration != null)
            {
                var candidate = Path.Combine(staging.FullName, executable);
                var compatible = core == ECoreType.mihomo
                    ? await CoreConfigMihomoService.AcceptsConfig(candidate, activeConfiguration)
                    : await SingBoxAcceptsConfig(candidate, activeConfiguration);
                if (!compatible)
                {
                    throw new InvalidDataException("目标版本不支持当前主节点配置，已保留原内核。请先切换到兼容的节点。");
                }
            }
            foreach (var entry in files.OrderBy(e => e.Name == executable))
            {
                var target = Path.Combine(directory, entry.Name);
                if (entry.Name == "sing-box.exe" && File.Exists(Path.Combine(directory, "sing-box-client.exe")))
                {
                    target = Path.Combine(directory, "sing-box-client.exe");
                }
                var backup = File.Exists(target) ? Path.Combine(staging.FullName, entry.Name + ".previous") : null;
                if (backup != null)
                {
                    File.Move(target, backup);
                }
                replaced.Push((target, backup));
                File.Move(Path.Combine(staging.FullName, entry.Name), target);
            }
        }
        catch
        {
            while (replaced.TryPeek(out var file))
            {
                if (file.Backup != null)
                {
                    File.Move(file.Backup, file.Path, true);
                }
                else
                {
                    File.Delete(file.Path);
                }
                replaced.Pop();
            }
            RemoveStaging(staging, archivePath);
            throw;
        }
        RemoveStaging(staging, archivePath);
    }

    private static async Task<bool> SingBoxAcceptsConfig(string executable, string configuration)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var check = await Cli.Wrap(executable)
            .WithWorkingDirectory(Utils.GetBinConfigPath())
            .WithArguments(["check", "-c", "stdin"])
            .WithStandardInputPipe(PipeSource.FromString(configuration))
            .WithValidation(CommandResultValidation.None)
            .ExecuteAsync(timeout.Token);
        return check.ExitCode == 0;
    }

    private static void RemoveStaging(DirectoryInfo staging, string archivePath)
    {
        try
        {
            foreach (var backup in staging.EnumerateFiles("*.previous"))
            {
                try
                {
                    backup.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A fixed-port process may still own this image. Only after commit can guiTemps cleanup take it.
                    backup.MoveTo($"{archivePath}.{Guid.NewGuid():N}.{backup.Name}");
                }
            }
            staging.Delete(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logging.SaveLog(nameof(WindowsCorePackage), ex);
        }
    }
}
