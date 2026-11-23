using Microsoft.EntityFrameworkCore;
using RemoteOps.Cloud.Data;

namespace RemoteOps.Cloud;

/// <summary>启动时：升级数据库结构；没有账号时创建管理员；没有站点时导入旧配置文件里的站点。</summary>
public static class Bootstrap
{
    public static async Task RunAsync(IServiceProvider services, CloudOptions options)
    {
        var dbFactory = services.GetRequiredService<IDbContextFactory<AppDb>>();
        await using AppDb db = await dbFactory.CreateDbContextAsync();
        await db.Database.MigrateAsync();

        if (!await db.Users.AnyAsync())
        {
            string password = string.IsNullOrWhiteSpace(options.InitialAdminPassword) ? Secrets.NewPassword() : options.InitialAdminPassword;
            db.Users.Add(new User
            {
                Username = "admin",
                DisplayName = "管理员",
                PasswordHash = Secrets.HashPassword(password),
                IsAdmin = true,
            });
            await db.SaveChangesAsync();
            Console.WriteLine("==================================================");
            Console.WriteLine("已创建管理员账号 admin");
            if (string.IsNullOrWhiteSpace(options.InitialAdminPassword))
            {
                Console.WriteLine($"初始密码：{password}");
            }

            Console.WriteLine("请登录 Web 端后立即修改密码。");
            Console.WriteLine("==================================================");
        }

        if (!await db.Sites.AnyAsync() && options.Sites.Count > 0)
        {
            foreach (LegacySite s in options.Sites.Where(s => s.SiteId.Length > 0))
            {
                db.Sites.Add(new Site
                {
                    SiteId = s.SiteId,
                    Name = s.Name.Length > 0 ? s.Name : s.SiteId,
                    Aliases = s.Aliases,
                    Description = s.Description,
                    TokenHash = Secrets.HashToken(s.Token),
                });
            }

            await db.SaveChangesAsync();
            Console.WriteLine($"已从配置文件导入 {options.Sites.Count} 个站点。之后请在 Web 端的「站点管理」里维护，并重置令牌。");
        }
    }

    /// <summary>
    /// 重置 admin 的密码（随机生成并打印），同时解除禁用、恢复管理员权限。
    /// 只能在服务器上通过命令行执行，能运行它的人本来就能改数据库，所以不需要旧密码。
    /// </summary>
    public static async Task<int> ResetAdminPasswordAsync(IServiceProvider services)
    {
        var dbFactory = services.GetRequiredService<IDbContextFactory<AppDb>>();
        await using AppDb db = await dbFactory.CreateDbContextAsync();
        User? admin = await db.Users.FirstOrDefaultAsync(u => u.Username == "admin");
        if (admin is null)
        {
            Console.WriteLine("没有 admin 账号。");
            return 1;
        }

        string password = Secrets.NewPassword();
        admin.PasswordHash = Secrets.HashPassword(password);
        admin.Disabled = false;
        admin.IsAdmin = true;
        await db.SaveChangesAsync();
        Console.WriteLine("==================================================");
        Console.WriteLine($"已重置 admin 的密码：{password}");
        Console.WriteLine("请登录 Web 端后立即修改密码。");
        Console.WriteLine("==================================================");
        return 0;
    }
}
