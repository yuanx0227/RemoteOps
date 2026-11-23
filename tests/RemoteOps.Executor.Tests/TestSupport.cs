using System.Diagnostics;
using System.Text.Json.Nodes;
using RemoteOps.Executor;

namespace RemoteOps.Executor.Tests;

/// <summary>测试用的临时目录，测试结束后删除。</summary>
public sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "remoteops-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Dir(string relative)
    {
        string full = System.IO.Path.Combine(Path, relative);
        Directory.CreateDirectory(full);
        return full;
    }

    public string File(string relative, string content = "hello")
    {
        string full = System.IO.Path.Combine(Path, relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        System.IO.File.WriteAllText(full, content);
        return full;
    }

    public void Dispose()
    {
        try
        {
            // 先删链接本身，避免顺着链接删到目标目录。
            foreach (string dir in Directory.EnumerateDirectories(Path, "*", SearchOption.AllDirectories)
                         .Where(d => new DirectoryInfo(d).LinkTarget is not null)
                         .ToList())
            {
                Directory.Delete(dir);
            }

            Directory.Delete(Path, recursive: true);
        }
        catch
        {
            // 清理失败不影响测试结果。
        }
    }
}

public static class Links
{
    /// <summary>
    /// 创建目录链接：Linux 用符号链接；Windows 先试符号链接（需要管理员或开发者模式），不行就用 junction（不需要权限）。
    /// </summary>
    public static void CreateDirectoryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        catch (Exception) when (OperatingSystem.IsWindows())
        {
        }

        var psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (string arg in new[] { "/c", "mklink", "/J", link, target })
        {
            psi.ArgumentList.Add(arg);
        }

        using Process p = Process.Start(psi)!;
        p.WaitForExit();
        if (!Directory.Exists(link))
        {
            throw new InvalidOperationException($"无法创建 junction：{link}");
        }
    }

    /// <summary>创建文件符号链接；Windows 上没有权限时跳过测试。</summary>
    public static void CreateFileLinkOrSkip(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows())
        {
            throw new SkipException($"当前账号不能创建文件符号链接（需要管理员或开发者模式）：{ex.Message}");
        }
    }
}

public static class Ctx
{
    public static ExecutorContext Create(IEnumerable<string>? readDirs = null, IEnumerable<Device>? devices = null)
    {
        var options = new ExecutorOptions { AllowedReadDirs = readDirs?.ToList() ?? new List<string>() };
        var inventory = new Inventory { Devices = devices?.ToList() ?? new List<Device>() };
        return new ExecutorContext(options, inventory);
    }

    public static JsonObject Args(object values) => (JsonObject)JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(values))!;
}
