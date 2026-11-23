using System.Security.Cryptography;
using System.Text.Json.Nodes;
using RemoteOps.Protocol;

namespace RemoteOps.Cloud;

/// <summary>
/// 云端的审批私钥：运维确认变更后，用它给下发的调用签名，执行器用本地配置的公钥验签（docs/adr/0010）。
/// </summary>
public sealed class ApprovalSigner : IDisposable
{
    /// <summary>签名的有效期。执行器最多认 10 分钟，这里取 5 分钟。</summary>
    public static readonly TimeSpan Validity = TimeSpan.FromMinutes(5);

    private readonly ECDsa _key;

    public ApprovalSigner(ECDsa key)
    {
        _key = key;
        PublicKey = ApprovalCrypto.ExportPublicKey(key);
        Fingerprint = ApprovalCrypto.Fingerprint(key);
    }

    /// <summary>公钥（Base64），填进执行器配置的 changes.approvalPublicKey。</summary>
    public string PublicKey { get; }

    public string Fingerprint { get; }

    /// <summary>读取私钥文件；不存在就生成一把新的并保存（Linux 上权限设为只有自己能读写）。</summary>
    public static ApprovalSigner LoadOrCreate(string path, ILogger logger)
    {
        var key = ECDsa.Create();
        if (File.Exists(path))
        {
            key.ImportFromPem(File.ReadAllText(path));
            if (key.KeySize != 256)
            {
                throw new InvalidOperationException($"审批私钥 {path} 不是 ECDSA P-256");
            }
        }
        else
        {
            key.GenerateKey(ECCurve.NamedCurves.nistP256);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path, key.ExportPkcs8PrivateKeyPem());
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            logger.LogWarning("已生成新的审批密钥 {Path}。请备份它，并把「站点管理」里的审批公钥配置到各执行器", path);
        }

        return new ApprovalSigner(key);
    }

    public Approval Sign(string siteId, string callId, long caseId, string tool, JsonObject args, string approvedBy, DateTimeOffset now)
    {
        var approval = new Approval
        {
            SiteId = siteId,
            CallId = callId,
            CaseId = caseId,
            Tool = tool,
            Args = args.ToJsonString(),
            By = approvedBy,
            At = now,
            ExpiresAt = now + Validity,
        };
        ApprovalCrypto.Sign(approval, _key);
        return approval;
    }

    public void Dispose() => _key.Dispose();
}
