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
}
