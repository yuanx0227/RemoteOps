using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RemoteOps.Cloud.Data;

namespace RemoteOps.Cloud.Code;

/// <summary>某个站点现场版本的一份代码快照。</summary>
/// <param name="Root">快照所在的本地目录。</param>
/// <param name="Ref">实际读取的标签或分支（svn 为路径）。</param>
/// <param name="MatchesSiteVersion">是否找到了和现场版本对应的标签。</param>
/// <param name="Note">给 agent 看的一句话版本说明。</param>
public sealed record CodeSnapshot(string Root, string Ref, bool MatchesSiteVersion, string Note);

public sealed class CodeException(string message) : Exception(message);

/// <summary>
/// 按现场版本从 Gitea（git）或 SVN 拉取代码快照并缓存（docs/adr/0006）。
/// git 用浅克隆、svn 用 export，只取一个版本、不带历史。标签对应的快照不会变，分支快照定期刷新，长期不用的快照自动清理。
/// </summary>
public sealed class CodeSnapshotService
{
    private const string MetaFile = ".remoteops-snapshot.json";

    private readonly CodeOptions _options;
    private readonly string _cacheDir;
    private readonly ILogger<CodeSnapshotService> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public CodeSnapshotService(CloudOptions options, string contentRoot, ILogger<CodeSnapshotService> logger)
    {
        _options = options.Code;
        _cacheDir = Path.IsPathRooted(_options.CacheDir) ? _options.CacheDir : Path.Combine(contentRoot, _options.CacheDir);
        _logger = logger;
    }

    public int MaxFileBytes => _options.MaxFileKb * 1024;

    public async Task<CodeSnapshot> GetAsync(Site site, string? productVersion, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(site.RepoUrl))
        {
            throw new CodeException("这个站点没有配置产品代码仓库。");
        }

        bool svn = string.Equals(site.RepoType, "svn", StringComparison.OrdinalIgnoreCase);
        string url = site.RepoUrl.Trim().TrimEnd('/');
        string branch = string.IsNullOrWhiteSpace(site.RepoBranch) ? (svn ? "trunk" : "") : site.RepoBranch.Trim().Trim('/');

        string? tag = null;
        if (!string.IsNullOrWhiteSpace(productVersion))
        {
            string pattern = string.IsNullOrWhiteSpace(site.TagPattern) ? (svn ? "tags/{version}" : "v{version}") : site.TagPattern.Trim();
            tag = pattern.Replace("{version}", productVersion.Trim());
            if (!await RefExistsAsync(svn, url, tag, ct))
            {
                tag = null;
            }
        }

        string reference = tag ?? branch;
        string label = reference.Length == 0 ? "默认分支" : reference;
        string note = tag is not null
            ? $"代码版本：{label}（与现场版本 {productVersion} 一致）"
            : productVersion is null
                ? $"注意：现场没有上报产品版本，读的是 {label} 的最新代码，可能和现场不一致"
                : $"注意：没有找到现场版本 {productVersion} 对应的标签，读的是 {label} 的最新代码，可能和现场不一致";

        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url + "|" + reference)))[..16].ToLowerInvariant();
        string dir = Path.Combine(_cacheDir, $"{Sanitize(site.SiteId)}-{key}");
        SemaphoreSlim gate = _locks.GetOrAdd(dir, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!IsFresh(dir, immutable: tag is not null))
            {
                await FetchAsync(svn, url, reference, dir, ct);
            }

            Touch(dir);
        }
        finally
        {
            gate.Release();
        }

        CleanupOld();
        return new CodeSnapshot(dir, label, tag is not null, note);
    }

    private bool IsFresh(string dir, bool immutable)
    {
        string meta = Path.Combine(dir, MetaFile);
        if (!File.Exists(meta))
        {
            return false;
        }

        if (immutable)
        {
            return true;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(meta));
            DateTime fetchedAt = doc.RootElement.GetProperty("fetchedAt").GetDateTime().ToUniversalTime();
            return DateTime.UtcNow - fetchedAt < TimeSpan.FromMinutes(_options.BranchRefreshMinutes);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or IOException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    private async Task FetchAsync(bool svn, string url, string reference, string dir, CancellationToken ct)
    {
        Directory.CreateDirectory(_cacheDir);
        string temp = dir + ".tmp-" + Guid.NewGuid().ToString("N")[..6];
        _logger.LogInformation("拉取代码快照 {Url} {Ref}", url, reference);
        try
        {
            if (svn)
            {
                await RunSvnAsync(new[] { "export", "--force", $"{url}/{reference}", temp }, ct, TimeSpan.FromMinutes(10));
            }
            else
            {
                var args = new List<string> { "-c", "core.longpaths=true", "clone", "--depth", "1", "--single-branch", "--no-tags" };
                if (reference.Length > 0)
                {
                    args.Add("--branch");
                    args.Add(reference);
                }

                args.Add(url);
                args.Add(temp);
                await RunGitAsync(args, ct, TimeSpan.FromMinutes(10));
            }

            File.WriteAllText(Path.Combine(temp, MetaFile), JsonSerializer.Serialize(new { fetchedAt = DateTime.UtcNow, url, reference }));
            if (Directory.Exists(dir))
            {
                DeleteDirectory(dir);
            }

            Directory.Move(temp, dir);
        }
        catch
        {
            TryDeleteDirectory(temp);
            throw;
        }
    }

    private async Task<bool> RefExistsAsync(bool svn, string url, string reference, CancellationToken ct)
    {
        try
        {
            if (svn)
            {
                await RunSvnAsync(new[] { "info", $"{url}/{reference}" }, ct, TimeSpan.FromSeconds(60));
                return true;
            }

            string output = await RunGitAsync(new[] { "ls-remote", "--tags", url, $"refs/tags/{reference}" }, ct, TimeSpan.FromSeconds(60));
            return output.Trim().Length > 0;
        }
        catch (CodeException ex) when (svn)
        {
            // svn info 对不存在的路径返回非零退出码；其他错误（网络、权限）也按"找不到标签"处理，并记录日志。
            _logger.LogInformation("svn 标签 {Ref} 不可用：{Message}", reference, ex.Message);
            return false;
        }
    }

    /// <summary>git 的认证头通过环境变量传入（GIT_CONFIG_*），不出现在命令行参数里。</summary>
    private Task<string> RunGitAsync(IEnumerable<string> args, CancellationToken ct, TimeSpan timeout)
    {
        var env = new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0" };
        string? token = Environment.GetEnvironmentVariable(_options.GitTokenEnv);
        if (!string.IsNullOrEmpty(token))
        {
            string user = string.IsNullOrWhiteSpace(_options.GitUsername) ? "remoteops" : _options.GitUsername;
            string basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{token}"));
            env["GIT_CONFIG_COUNT"] = "1";
            env["GIT_CONFIG_KEY_0"] = "http.extraHeader";
            env["GIT_CONFIG_VALUE_0"] = $"Authorization: Basic {basic}";
        }

        return RunAsync("git", args, env, stdin: null, ct, timeout);
    }

    /// <summary>svn 的密码通过标准输入传入（--password-from-stdin），不出现在命令行参数里。</summary>
    private Task<string> RunSvnAsync(IEnumerable<string> args, CancellationToken ct, TimeSpan timeout)
    {
        var all = new List<string> { "--non-interactive", "--no-auth-cache" };
        string? password = Environment.GetEnvironmentVariable(_options.SvnPasswordEnv);
        if (!string.IsNullOrWhiteSpace(_options.SvnUsername))
        {
            all.Add("--username");
            all.Add(_options.SvnUsername);
            if (!string.IsNullOrEmpty(password))
            {
                all.Add("--password-from-stdin");
            }
        }

        all.AddRange(args);
        return RunAsync("svn", all, new Dictionary<string, string>(), password, ct, timeout);
    }

    private static async Task<string> RunAsync(
        string file, IEnumerable<string> args, Dictionary<string, string> env, string? stdin, CancellationToken ct, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin is not null,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string a in args)
        {
            psi.ArgumentList.Add(a);
        }

        foreach ((string k, string v) in env)
        {
            psi.Environment[k] = v;
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new CodeException($"无法运行 {file}（云端服务器上需要安装 {file} 命令行）：{ex.Message}");
        }

        if (stdin is not null)
        {
            await process.StandardInput.WriteLineAsync(stdin);
            process.StandardInput.Close();
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
        Task<string> stderr = process.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // 已经退出。
            }

            if (ct.IsCancellationRequested)
            {
                throw;
            }

            throw new CodeException($"{file} 执行超时（{timeout.TotalSeconds:F0} 秒）。");
        }

        string output = await stdout;
        string error = await stderr;
        if (process.ExitCode != 0)
        {
            throw new CodeException($"{file} 失败（退出码 {process.ExitCode}）：{error.Trim()}");
        }

        return output;
    }

    private static void Touch(string dir)
    {
        try
        {
            Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow);
        }
        catch (IOException)
        {
            // 只影响清理时机。
        }
    }

    /// <summary>删除长期没用的快照（只删缓存目录下本服务创建的快照目录）。</summary>
    private void CleanupOld()
    {
        if (!Directory.Exists(_cacheDir))
        {
            return;
        }

        DateTime threshold = DateTime.UtcNow.AddDays(-_options.CacheDays);
        foreach (string dir in Directory.EnumerateDirectories(_cacheDir))
        {
            bool isSnapshot = File.Exists(Path.Combine(dir, MetaFile)) || Path.GetFileName(dir).Contains(".tmp-");
            if (isSnapshot && Directory.GetLastWriteTimeUtc(dir) < threshold && !_locks.ContainsKey(dir))
            {
                TryDeleteDirectory(dir);
            }
        }
    }

    private void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                DeleteDirectory(dir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("清理代码快照失败 {Dir}：{Message}", dir, ex.Message);
        }
    }

    /// <summary>git 的对象文件是只读的，删除前先去掉只读属性。不跟随符号链接。</summary>
    private static void DeleteDirectory(string dir)
    {
        foreach (string file in Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(dir, recursive: true);
    }

    private static string Sanitize(string s) =>
        new(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
}
